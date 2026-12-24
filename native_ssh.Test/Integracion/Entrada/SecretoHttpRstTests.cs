using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Peticiones HTTP cortadas antes de completar Content-Length (con FIN o con RST, con y sin token): una vez cerrados los
    // sockets en el servidor, ningún bloque del pool de Kestrel conserva copias del secreto en reposo en la memoria del proceso.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class SecretoHttpRstTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Token = "token-http-de-prueba-rst-8f31c2";

        // Lo que puede tardar Kestrel, con el socket ya cerrado, en soltar los bloques de su conexión, que es cuando se borran:
        // medido con la máquina cargada, menos de un segundo.
        private static readonly TimeSpan LimiteBorrado = TimeSpan.FromSeconds(10);

        private ServidorHttpBinario? _servidor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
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

        private static int ContarSockets(int pid)
        {
            int cuenta = 0;
            foreach (string entrada in Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd"))
                try
                {
                    if (File.ResolveLinkTarget(entrada, returnFinalTarget: false)?.Name.StartsWith("socket:", StringComparison.Ordinal) == true)
                        cuenta++;
                }
                catch (IOException)
                {
                    // El descriptor pudo cerrarse entre enumerarlo y leer su destino.
                }

            return cuenta;
        }

        private async Task<HttpStatusCode> EnviarInitializeValidoAsync(int puerto)
        {
            using HttpClient cliente = new() { Timeout = TimeSpan.FromSeconds(15) };
            const string Cuerpo = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"p","version":"1"}}}""";
            using HttpRequestMessage peticion = new(HttpMethod.Post, $"http://127.0.0.1:{puerto}/mcp")
            {
                Content = new StringContent(Cuerpo, Encoding.UTF8, "application/json")
            };
            peticion.Headers.Accept.ParseAdd("application/json");
            peticion.Headers.Accept.ParseAdd("text/event-stream");
            _ = peticion.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Token}");
            using HttpResponseMessage respuesta = await _servidor!.EnviarAsync(cliente, peticion);
            _ = await respuesta.Content.ReadAsStringAsync();
            return respuesta.StatusCode;
        }

        // Una petición cortada a propósito, cruda por un socket (por el emisor de las pruebas, que la pasa por la guarda de sudo).
        private void EnviarCuerpoCortado(string secreto, bool isConToken, bool isRst)
        {
            byte[] cuerpo = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"abcd","texto":"__SEC__","secreto":true}}}""".Replace("__SEC__", secreto, StringComparison.Ordinal));
            string autorizacion = isConToken ? $"Authorization: Bearer {Token}\r\n" : string.Empty;
            byte[] cabeceras = Encoding.ASCII.GetBytes($"POST /mcp HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nAccept: application/json, text/event-stream\r\n{autorizacion}Content-Length: {cuerpo.Length + 500}\r\n\r\n");
            _servidor!.EnviarCrudo(cabeceras, cuerpo, isRst);
        }

        // Las copias de los secretos que hay ahora en la memoria del servidor.
        private static List<string> Copias(int pid, List<string> secretos)
        {
            List<string> copias = [];
            foreach (string secreto in secretos)
                foreach (string aparicion in EscanerMemoria.Buscar(pid, secreto))
                    copias.Add($"{secreto}: {aparicion}");
            return copias;
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task CuerpoCortadoPorFinORst_ConOSinToken_NoDejaCopiasDelSecretoEnReposo(bool isConToken, bool isRst)
        {
            // Arrange
            int puerto = await ArrancarAsync();
            _ = (await EnviarInitializeValidoAsync(puerto)).Should().Be(HttpStatusCode.OK);
            _ = (await EnviarInitializeValidoAsync(puerto)).Should().Be(HttpStatusCode.OK);
            int pid = _servidor!.Pid;
            int socketsBase = ContarSockets(pid);
            string etiqueta = $"{(isConToken ? "TOK" : "SIN")}{(isRst ? "RST" : "FIN")}";
            List<string> secretos = [];

            // Act
            for (int i = 0; i < 5; i++)
            {
                string secreto = $"QZRST{etiqueta}{i}N{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
                secretos.Add(secreto);
                EnviarCuerpoCortado(secreto, isConToken, isRst);
            }

            await EsperasPrueba.EsperarHastaAsync(() => ContarSockets(pid) <= socketsBase, TimeSpan.FromSeconds(15));

            // El socket se cierra antes de que se borren los bloques de su conexión: se mira hasta que no queda ninguna copia. Una
            // que nadie borra sigue ahí al acabar el plazo (en reposo no se escribe en esa memoria), y es la que se enseña.
            Stopwatch reloj = Stopwatch.StartNew();
            List<string> hallazgos = Copias(pid, secretos);
            while (hallazgos.Count > 0 && reloj.Elapsed < LimiteBorrado)
                hallazgos = Copias(pid, secretos);

            foreach (string hallazgo in hallazgos)
                salida.WriteLine(hallazgo);

            HttpStatusCode estadoPosterior = await EnviarInitializeValidoAsync(puerto);
            string errores = _servidor.Errores;

            // Assert
            _ = estadoPosterior.Should().Be(HttpStatusCode.OK);
            foreach (string secreto in secretos)
                _ = errores.Should().NotContain(secreto);
            _ = errores.Should().NotContain("Unhandled exception");
            _ = hallazgos.Should().BeEmpty("en reposo tras cerrarse los sockets no debe quedar ninguna copia del secreto en los bloques del servidor HTTP");
        }
    }
}
