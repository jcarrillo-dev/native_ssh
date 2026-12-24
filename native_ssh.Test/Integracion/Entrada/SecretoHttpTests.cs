using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // El secreto de ssh_input por HTTP, de extremo a extremo con el binario en --http. Por HTTP lo
    // aparta FiltroEntradaHttp del cuerpo antes de que el SDK lo lea y lo ata a su petición (ActualHttp); hasta ahora solo se
    // probaba por stdio (SecretoEnMemoriaTests). El comando recibe el secreto entero y, tras 20 llamadas más, solo queda en la
    // memoria del proceso la copia fijada con que su sesión lo tapa (UTF-8); tras ssh_disconnect y otras 20, en ninguna forma. Sin el apartado del transporte, FiltroSecretos rechaza la llamada
    // (MensajeSinApartar) y esta prueba falla.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class SecretoHttpTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Token = "token-http-de-prueba-secreto-4b8e1d";
        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
        private ServidorHttpBinario? _servidor;
        private int _siguienteId;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            _http.Dispose();
            try
            {
                if (_servidor is not null)
                    await _servidor.DisposeAsync();
            }
            finally
            {
                _sshd.Dispose();
            }
        }

        private async Task<int> ArrancarAsync()
        {
            _servidor = await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(new Dictionary<string, string>
            {
                [TokenHttp.VariableToken] = Token,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1",
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            });
            return _servidor.Puerto;
        }

        // tools/call por HTTP (modo sin estado: cada POST es una petición completa); la respuesta llega como SSE o como JSON.
        private async Task<(bool IsError, string Texto)> LlamarAsync(int puerto, string herramienta, JsonObject argumentos)
        {
            string cuerpo = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = Interlocked.Increment(ref _siguienteId),
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = herramienta, ["arguments"] = argumentos }
            }.ToJsonString();
            using HttpRequestMessage peticion = new(HttpMethod.Post, $"http://127.0.0.1:{puerto}/mcp") { Content = new StringContent(cuerpo, Encoding.UTF8, "application/json") };
            peticion.Headers.Accept.ParseAdd("application/json");
            peticion.Headers.Accept.ParseAdd("text/event-stream");
            _ = peticion.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Token}");
            using HttpResponseMessage respuesta = await _servidor!.EnviarAsync(_http, peticion);
            string texto = await respuesta.Content.ReadAsStringAsync();
            string json = texto.Split('\n').FirstOrDefault(l => l.StartsWith("data: ", StringComparison.Ordinal)) is { } dato ? dato["data: ".Length..] : texto;
            JsonNode resultado = JsonNode.Parse(json)!["result"] ?? throw new InvalidOperationException($"Respuesta sin 'result' ({(int)respuesta.StatusCode}): {texto}");
            string bloques = string.Join('\n', resultado["content"]!.AsArray().Select(b => b!["text"]?.GetValue<string>() ?? string.Empty));
            return (resultado["isError"]?.GetValue<bool>() ?? false, bloques);
        }

        [Theory]
        [InlineData("QZH{0}SECRETOK")]
        [InlineData("QZñé{0}ÜSECRETÓ€")]
        public async Task SshInputConSecretoPorHttp_LlegaEnteroYNoQuedaEnMemoria(string plantilla)
        {
            // Arrange
            string secreto = string.Format(CultureInfo.InvariantCulture, plantilla, Random.Shared.Next(10_000_000, 99_999_999));
            string destino = _sshd.Sshd.Destino.Clave;
            int puerto = await ArrancarAsync();
            (bool _, string exec) = await LlamarAsync(puerto, "ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs x; printf 'bytes=%s\\n' \"$(printf %s \"$x\" | wc -c)\"; unset x", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await LlamarAsync(puerto, herramienta, argumentos)).Texto, id, "listo");

            // Act
            (bool isError, string entrada) = await LlamarAsync(puerto, "ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            for (int i = 0; i < 20; i++)
                _ = await LlamarAsync(puerto, "ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> apariciones = EscanerMemoria.Buscar(_servidor!.Pid, secreto);
            (bool isErrorDesconexion, string desconexion) = await LlamarAsync(puerto, "ssh_disconnect", new JsonObject { ["destino"] = destino });
            for (int i = 0; i < 20; i++)
                _ = await LlamarAsync(puerto, "ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> trasDesconectar = EscanerMemoria.Buscar(_servidor!.Pid, secreto);
            foreach (string aparicion in apariciones)
                salida.WriteLine($"en reposo: {aparicion}");
            foreach (string aparicion in trasDesconectar)
                salida.WriteLine($"tras ssh_disconnect: {aparicion}");

            // Assert
            _ = isError.Should().BeFalse(entrada);
            _ = isErrorDesconexion.Should().BeFalse(desconexion);
            _ = entrada.Should().Contain($"bytes={Encoding.UTF8.GetByteCount(secreto)}", "el comando recibió el secreto entero");
            _ = apariciones.Should().ContainSingle("solo queda la copia fijada con que la sesión lo tapa").Which.Should().StartWith("utf8 en ");
            _ = trasDesconectar.Should().BeEmpty("ssh_disconnect pone a cero la copia de la sesión");
        }
    }
}
