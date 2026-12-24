using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Lo mismo que SecretoFueraDeSitioTests, por HTTP (el binario con --http): cada variante se rechaza en FiltroEntradaHttp
    // con 400 y su error JSON-RPC, antes de que el SDK lea el cuerpo, y tras una llamada más el secreto no está en la
    // memoria del proceso ni en su log.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class SecretoFueraDeSitioHttpTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Token = "token-http-de-prueba-fuera-de-sitio-7c2a";
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
        private ServidorHttpBinario? _servidor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            _http.Dispose();
            if (_servidor is not null)
                await _servidor.DisposeAsync();
        }

        private async Task<int> ArrancarAsync()
        {
            _servidor = await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(new Dictionary<string, string>
            {
                [TokenHttp.VariableToken] = Token,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            });
            return _servidor.Puerto;
        }

        private async Task<(HttpStatusCode Estado, string Texto)> EnviarAsync(int puerto, string cuerpo)
        {
            using HttpRequestMessage peticion = new(HttpMethod.Post, $"http://127.0.0.1:{puerto}/mcp") { Content = new StringContent(cuerpo, Encoding.UTF8, "application/json") };
            peticion.Headers.Accept.ParseAdd("application/json");
            peticion.Headers.Accept.ParseAdd("text/event-stream");
            _ = peticion.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Token}");
            using HttpResponseMessage respuesta = await _servidor!.EnviarAsync(_http, peticion);
            string texto = await respuesta.Content.ReadAsStringAsync();
            string json = texto.Split('\n').FirstOrDefault(l => l.StartsWith("data: ", StringComparison.Ordinal)) is { } dato ? dato["data: ".Length..] : texto;
            return (respuesta.StatusCode, json);
        }

        // Los argumentos de ssh_input en su sitio con otra grafía (ID, Texto, SECRETO): llegan a la herramienta, que no los toma,
        // y el secreto no queda en memoria ni en la respuesta (de punta a punta, como SecretoFueraDeSitioTests.Controles por
        // stdio; el apartado del transporte lo fijan las de SecretosEntrantesTests).
        [Fact]
        public async Task GrafiaEnSuSitioPorHttp_NoDejaCopias()
        {
            // Arrange
            string secreto = $"QZHgrafia{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            int puerto = await ArrancarAsync();

            // Act
            (HttpStatusCode estado, string texto) = await EnviarAsync(puerto, """{"jsonrpc":"2.0","id":904,"method":"tools/call","params":{"name":"ssh_input","arguments":{"ID":"noexiste","Texto":"__SEC__","SECRETO":true}}}""".Replace("__SEC__", secreto, StringComparison.Ordinal));
            List<string> apariciones = EscanerMemoria.Buscar(_servidor!.Pid, secreto);
            foreach (string aparicion in apariciones)
                salida.WriteLine(aparicion);
            string errores = _servidor.Errores;

            // Assert
            salida.WriteLine($"{(int)estado} {texto}");
            _ = estado.Should().Be(HttpStatusCode.OK);
            JsonNode respuesta = JsonNode.Parse(texto)!;
            _ = respuesta["error"].Should().BeNull();
            _ = (respuesta["result"]?["isError"]?.GetValue<bool>()).Should().BeTrue();
            _ = texto.Should().NotContain(secreto);
            _ = errores.Should().NotContain(secreto);
            _ = apariciones.Should().BeEmpty("el secreto con otra grafía no debe quedar en la memoria de native_ssh");
        }

        // Por HTTP, lo que no es JSON para el SDK da el error de cuerpo no válido (-32600), no el de análisis de stdio.
        private const string MensajeCuerpoNoValido = "Bad Request: The POST body did not contain a valid JSON-RPC message.";

        public static TheoryData<string, string, bool> NoAdmitidas() => SecretoFueraDeSitioTests.NoAdmitidas();

        [Theory]
        [MemberData(nameof(NoAdmitidas))]
        public async Task NoAdmitidoPorElSdkPorHttp_SeRechazaSinDejarCopias(string variante, string plantilla, bool isRepetido)
        {
            // Arrange
            string secreto = $"QZM{variante}{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            int puerto = await ArrancarAsync();

            // Act
            (HttpStatusCode estado, string texto) = await EnviarAsync(puerto, plantilla.Replace("__SEC__", secreto, StringComparison.Ordinal));
            (HttpStatusCode estadoLista, _) = await EnviarAsync(puerto, """{"jsonrpc":"2.0","id":903,"method":"tools/list","params":{}}""");
            List<string> apariciones = EscanerMemoria.Buscar(_servidor!.Pid, secreto);
            foreach (string aparicion in apariciones)
                salida.WriteLine(aparicion);
            string errores = _servidor.Errores;

            // Assert
            salida.WriteLine($"{(int)estado} {texto}");
            _ = estadoLista.Should().Be(HttpStatusCode.OK);
            _ = estado.Should().Be(HttpStatusCode.BadRequest);
            JsonNode respuesta = JsonNode.Parse(texto)!;
            _ = respuesta["result"].Should().BeNull();
            _ = (respuesta["error"]?["code"]?.GetValue<int>()).Should().Be(-32600);
            _ = (respuesta["error"]?["message"]?.GetValue<string>()).Should().Be(isRepetido ? SecretoFueraDeSitioTests.MensajeRepetido : MensajeCuerpoNoValido);
            _ = texto.Should().NotContain(secreto);
            _ = errores.Should().NotContain(secreto);
            _ = apariciones.Should().BeEmpty("lo rechazado en el transporte no debe dejar el secreto en la memoria de native_ssh");
        }

        public static TheoryData<string, string, string> Variantes() => SecretoFueraDeSitioTests.Variantes();

        [Theory]
        [MemberData(nameof(Variantes))]
        public async Task SecretoFueraDeSuSitioPorHttp_SeRechazaEnElTransporteSinDejarCopias(string variante, string plantilla, string esperado)
        {
            // Arrange
            string secreto = $"QZH{variante}{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            int puerto = await ArrancarAsync();

            // Act
            (HttpStatusCode estado, string texto) = await EnviarAsync(puerto, plantilla.Replace("__SEC__", secreto, StringComparison.Ordinal));
            (HttpStatusCode estadoLista, _) = await EnviarAsync(puerto, """{"jsonrpc":"2.0","id":903,"method":"tools/list","params":{}}""");
            List<string> apariciones = EscanerMemoria.Buscar(_servidor!.Pid, secreto);
            foreach (string aparicion in apariciones)
                salida.WriteLine(aparicion);
            string errores = _servidor.Errores;

            // Assert
            salida.WriteLine($"{(int)estado} {texto}");
            _ = estadoLista.Should().Be(HttpStatusCode.OK);
            _ = estado.Should().Be(HttpStatusCode.BadRequest);
            JsonNode respuesta = JsonNode.Parse(texto)!;
            _ = (respuesta["error"]?["code"]?.GetValue<int>()).Should().Be(-32600);
            _ = (respuesta["error"]?["message"]?.GetValue<string>()).Should().Be(esperado);
            _ = texto.Should().NotContain(secreto);
            _ = errores.Should().NotContain(secreto);
            _ = apariciones.Should().BeEmpty("lo rechazado en el transporte no debe dejar el secreto en la memoria de native_ssh");
        }

        // Las mismas variantes como notificación (sin 'id'): por HTTP no se descartan sin rastro, como por stdio antes de su aviso
        // en el log, porque cada POST tiene respuesta: 400 con el error y id null. El secreto no queda en memoria, en la
        // respuesta ni en el log.
        [Theory]
        [MemberData(nameof(Variantes))]
        public async Task SecretoFueraDeSuSitioPorHttp_ComoNotificacion_SeRespondeConElErrorSinDejarCopias(string variante, string plantilla, string esperado)
        {
            // Arrange
            string secreto = $"QZK{variante}{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string notificacion = plantilla.Replace("\"id\":901,", string.Empty, StringComparison.Ordinal).Replace("__SEC__", secreto, StringComparison.Ordinal);
            int puerto = await ArrancarAsync();

            // Act
            (HttpStatusCode estado, string texto) = await EnviarAsync(puerto, notificacion);
            (HttpStatusCode estadoLista, _) = await EnviarAsync(puerto, """{"jsonrpc":"2.0","id":903,"method":"tools/list","params":{}}""");
            List<string> apariciones = EscanerMemoria.Buscar(_servidor!.Pid, secreto);
            foreach (string aparicion in apariciones)
                salida.WriteLine(aparicion);
            string errores = _servidor.Errores;

            // Assert
            salida.WriteLine($"{(int)estado} {texto}");
            _ = notificacion.Should().NotContain("\"id\":901");
            _ = estadoLista.Should().Be(HttpStatusCode.OK);
            _ = estado.Should().Be(HttpStatusCode.BadRequest);
            JsonNode respuesta = JsonNode.Parse(texto)!;
            _ = respuesta.AsObject().ContainsKey("id").Should().BeTrue();
            _ = respuesta["id"].Should().BeNull();
            _ = (respuesta["error"]?["code"]?.GetValue<int>()).Should().Be(-32600);
            _ = (respuesta["error"]?["message"]?.GetValue<string>()).Should().Be(esperado);
            _ = texto.Should().NotContain(secreto);
            _ = errores.Should().NotContain(secreto);
            _ = apariciones.Should().BeEmpty("lo rechazado en el transporte no debe dejar el secreto en la memoria de native_ssh");
        }

        public static TheoryData<string, string, string> NombresQueNoSonSshInput() => SecretoFueraDeSitioTests.NombresQueNoSonSshInput();

        [Theory]
        [MemberData(nameof(NombresQueNoSonSshInput))]
        public async Task SecretoConOtroNombrePorHttp_LaLlamadaSigueSinElSecretoYNoEjecutaNada(string variante, string nombre, string esperado)
        {
            // Arrange
            string secreto = $"QZP{variante}{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            int puerto = await ArrancarAsync();

            // Act
            (HttpStatusCode estado, string texto) = await EnviarAsync(puerto, SecretoFueraDeSitioTests.LlamadaConOtroNombre(906, nombre, secreto));
            (HttpStatusCode estadoLista, _) = await EnviarAsync(puerto, """{"jsonrpc":"2.0","id":903,"method":"tools/list","params":{}}""");
            List<string> apariciones = EscanerMemoria.Buscar(_servidor!.Pid, secreto);
            foreach (string aparicion in apariciones)
                salida.WriteLine(aparicion);
            string errores = _servidor.Errores;

            // Assert
            salida.WriteLine($"RESPUESTA {variante}: {(int)estado} {texto}");
            _ = estado.Should().Be(HttpStatusCode.OK);
            _ = SecretoFueraDeSitioTests.Respuesta(JsonNode.Parse(texto)!).Should().Be(esperado);
            _ = estadoLista.Should().Be(HttpStatusCode.OK);
            _ = texto.Should().NotContain(secreto);
            _ = errores.Should().NotContain(secreto);
            _ = apariciones.Should().BeEmpty("el texto sale del mensaje sea cual sea 'name'");
        }
    }
}
