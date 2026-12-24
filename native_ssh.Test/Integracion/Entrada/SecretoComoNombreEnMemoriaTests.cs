using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Medida a mano (NATIVE_SSH_MEDIR) para docs/seguridad.md: un secreto que el cliente pone como NOMBRE de una propiedad del
    // mensaje (no como valor de 'texto') deja copias en memoria que no se ponen a cero, porque el transporte lee como texto los
    // nombres antes de apartar el secreto. Cuántas, por stdio y por HTTP, según dónde va: 'texto' como objeto con el secreto
    // de nombre (A), un argumento ajeno con el secreto de nombre (B) y un objeto 'extra' anidado (C), los tres en ssh_input;
    // un argumento ajeno en otra herramienta (otra: ssh_status), cuyo error cita su nombre; el control, con el
    // secreto como valor de 'texto' (se aparta: ninguna). Tras el mensaje, otras 20 llamadas (ssh_status), y se busca en
    // /proc/<pid>/mem (UTF-8 y UTF-16). No afirma la cifra (varía con el recolector): la imprime («MEDIDA …»).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class SecretoComoNombreEnMemoriaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Token = "token-http-de-prueba-nombre-en-memoria-4f1d";

        private static readonly Dictionary<string, string> Plantillas = new()
        {
            ["A"] = """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"noexiste","texto":{"__SEC__":1},"secreto":true}}}""",
            ["B"] = """{"jsonrpc":"2.0","id":902,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"noexiste","__SEC__":"x","texto":"y","secreto":true}}}""",
            ["C"] = """{"jsonrpc":"2.0","id":903,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"noexiste","extra":{"__SEC__":1,"secreto":true}}}}""",
            ["otra"] = """{"jsonrpc":"2.0","id":905,"method":"tools/call","params":{"name":"ssh_status","arguments":{"__SEC__":1}}}""",
            ["control"] = """{"jsonrpc":"2.0","id":904,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"noexiste","texto":"__SEC__","secreto":true}}}"""
        };

        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _http.Dispose();
            return Task.CompletedTask;
        }

        [TheoryRequisito(RequisitoEnum.Medida)]
        [InlineData("stdio", "A")]
        [InlineData("stdio", "B")]
        [InlineData("stdio", "C")]
        [InlineData("stdio", "otra")]
        [InlineData("stdio", "control")]
        [InlineData("http", "A")]
        [InlineData("http", "B")]
        [InlineData("http", "C")]
        [InlineData("http", "otra")]
        [InlineData("http", "control")]
        public async Task SecretoComoNombre_CopiasEnMemoria(string transporte, string caso)
        {
            // Arrange
            string secreto = $"QZN{caso}{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string mensaje = Plantillas[caso].Replace("__SEC__", secreto, StringComparison.Ordinal);

            // Act
            (string respuesta, List<string> apariciones) = transporte == "stdio" ? await PorStdioAsync(mensaje, secreto) : await PorHttpAsync(mensaje, secreto);
            salida.WriteLine($"MEDIDA transporte={transporte} caso={caso} binario={ClienteMcpBinario.RutaBinario} utf8={apariciones.Count(a => a.StartsWith("utf8 ", StringComparison.Ordinal))} utf16={apariciones.Count(a => a.StartsWith("utf16 ", StringComparison.Ordinal))} total={apariciones.Count}");
            foreach (string aparicion in apariciones)
                salida.WriteLine(aparicion);
            salida.WriteLine(respuesta);

            // Assert: la precondición (el mensaje tuvo respuesta: la de ssh_input, sin el secreto; la de la otra lo cita, como nombre).
            _ = respuesta.Should().NotBeEmpty();
            _ = respuesta.Contains(secreto, StringComparison.Ordinal).Should().Be(caso == "otra");
        }

        private static async Task<(string Respuesta, List<string> Apariciones)> PorStdioAsync(string mensaje, string secreto)
        {
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1" });
            JsonNode respuesta = await cliente.EnviarLineaAsync(mensaje);
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_status", []);
            List<string> apariciones = EscanerMemoria.Buscar(cliente.Pid, secreto);
            _ = await cliente.TerminarAsync();
            return (respuesta.ToJsonString(), apariciones);
        }

        private async Task<(string Respuesta, List<string> Apariciones)> PorHttpAsync(string mensaje, string secreto)
        {
            await using ServidorHttpBinario servidor = await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(new Dictionary<string, string>
            {
                [TokenHttp.VariableToken] = Token,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            });
            (HttpStatusCode estado, string texto) = await EnviarAsync(servidor, mensaje);
            for (int i = 0; i < 20; i++)
                _ = await EnviarAsync(servidor, "{\"jsonrpc\":\"2.0\",\"id\":" + (1000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"method\":\"tools/call\",\"params\":{\"name\":\"ssh_status\",\"arguments\":{}}}");
            return ($"{(int)estado} {texto}", EscanerMemoria.Buscar(servidor.Pid, secreto));
        }

        private async Task<(HttpStatusCode Estado, string Texto)> EnviarAsync(ServidorHttpBinario servidor, string cuerpo)
        {
            using HttpRequestMessage peticion = new(HttpMethod.Post, $"http://127.0.0.1:{servidor.Puerto}/mcp") { Content = new StringContent(cuerpo, Encoding.UTF8, "application/json") };
            peticion.Headers.Accept.ParseAdd("application/json");
            peticion.Headers.Accept.ParseAdd("text/event-stream");
            _ = peticion.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Token}");
            using HttpResponseMessage respuesta = await servidor.EnviarAsync(_http, peticion);
            return (respuesta.StatusCode, await respuesta.Content.ReadAsStringAsync());
        }
    }
}
