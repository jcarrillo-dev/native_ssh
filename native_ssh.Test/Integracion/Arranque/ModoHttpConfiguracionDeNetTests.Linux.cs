using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Arranque
{
    // El modo HTTP solo hace caso a sus argumentos y a las variables NATIVE_SSH_…. Los constructores de ASP.NET Core con valores
    // de serie leen por su cuenta el appsettings.json del directorio desde el que se lanza, que puede ser el de cualquier
    // proyecto web, y las variables de ASP.NET: con ellos --http abría otro puerto, en la dirección que dijeran, y seguía
    // diciendo «solo loopback». Por el binario, desde un directorio propio.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ModoHttpConfiguracionDeNetTests : IDisposable
    {
        private const string Token = "token-configuracion-de-net-7d21f0";
        private readonly DirectoryInfo _directorio = Directory.CreateTempSubdirectory("ns_http_net_");

        public void Dispose() => _directorio.Delete(recursive: true);

        // Lanzado con env -C: su directorio de trabajo es el de la prueba.
        private Task<ServidorHttpBinario> ArrancarAsync(Dictionary<string, string> entorno)
        {
            entorno[TokenHttp.VariableToken] = Token;
            return ServidorHttpBinario.ArrancarEnPuertoLibreAsync(entorno, envoltorio: ["env", "-C", _directorio.FullName]);
        }

        // PUERTO es uno que ya tiene la prueba: si native_ssh intentara escuchar en él, no arrancaría. El último archivo está a
        // medio escribir.
        [Theory]
        [InlineData("""{"Kestrel":{"Endpoints":{"Otra":{"Url":"http://127.0.0.1:PUERTO"}}}}""", null, null)]
        [InlineData(null, "Kestrel__Endpoints__Otra__Url", "http://127.0.0.1:PUERTO")]
        [InlineData("""{"urls":"http://127.0.0.1:PUERTO","preferHostingUrls":true}""", null, null)]
        [InlineData("""{"Kestrel":{"EndpointDefaults":{"Protocols":"Http2"}}}""", null, null)]
        [InlineData("""{"AllowedHosts":"ejemplo.com"}""", null, null)]
        [InlineData("""{"Kestrel":""", null, null)]
        public async Task ConConfiguracionDeNet_EscuchaSoloEnSuPuertoYResponde(string? archivo, string? variable, string? valor)
        {
            // Arrange
            using Socket tomado = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            tomado.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            tomado.Listen();
            string puerto = ((IPEndPoint)tomado.LocalEndPoint!).Port.ToString(CultureInfo.InvariantCulture);
            if (archivo is not null)
                await File.WriteAllTextAsync(Path.Combine(_directorio.FullName, "appsettings.json"), archivo.Replace("PUERTO", puerto, StringComparison.Ordinal));
            Dictionary<string, string> entorno = [];
            if (variable is not null)
                entorno[variable] = valor!.Replace("PUERTO", puerto, StringComparison.Ordinal);

            // Act
            await using ServidorHttpBinario servidor = await ArrancarAsync(entorno);
            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };
            using HttpRequestMessage peticion = new(HttpMethod.Post, $"http://127.0.0.1:{servidor.Puerto}/mcp")
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"pruebas","version":"1"}}}""", Encoding.UTF8, "application/json")
            };
            peticion.Headers.Accept.ParseAdd("application/json");
            peticion.Headers.Accept.ParseAdd("text/event-stream");
            _ = peticion.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Token}");
            using HttpResponseMessage respuesta = await servidor.EnviarAsync(http, peticion);
            string texto = await respuesta.Content.ReadAsStringAsync();

            // Assert
            _ = respuesta.StatusCode.Should().Be(HttpStatusCode.OK, "{0}", texto);
            _ = texto.Should().Contain("serverInfo");
            // Ni como raíz: el log del arranque la dice («Content root path»).
            _ = servidor.Errores.Should().NotContain(_directorio.FullName, "native_ssh no usa para nada la carpeta desde la que se lanza");
        }

        // Vigilaba con inotify el directorio desde el que se lanza y cada uno de los que tiene dentro, por si cambiaba ese
        // appsettings.json: desde el home, decenas de miles de vigilancias del cupo de la cuenta. Con el interruptor de volcados se
        // pueden contar en /proc.
        [Fact]
        public async Task DesdeUnDirectorioConCarpetas_NoLasVigila()
        {
            // Arrange
            for (int i = 0; i < 20; i++)
                _ = _directorio.CreateSubdirectory($"carpeta{i}");
            await using ServidorHttpBinario servidor = await ArrancarAsync(new() { [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1" });

            // Act
            int vigilancias = Directory.GetFiles($"/proc/{servidor.Pid}/fdinfo").Sum(Vigilancias);

            // Assert
            _ = vigilancias.Should().Be(0);
        }

        // Las de un descriptor (cada línea «inotify wd:» de su fdinfo).
        private static int Vigilancias(string fdinfo)
        {
            try
            {
                return File.ReadAllLines(fdinfo).Count(static l => l.StartsWith("inotify wd:", StringComparison.Ordinal));
            }
            catch (IOException)
            {
                // Flujo normal: el descriptor se cerró entre listarlo y leerlo. El de las vigilancias dura lo que el proceso.
                return 0;
            }
        }
    }
}
