using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // El binario que lanza el arnés corre en el anfitrión: sin NATIVE_SSH_BANDEJA, su bandeja local sería
    // <temporal>/native_ssh-<usuario>, que con el temporal de serie es la del usuario que pasa las pruebas (recv, send, logs, los
    // volcados del transporte). El arnés le pone siempre una suya, en el temporal de las pruebas, salvo que la prueba dé la
    // suya, y la borra al cerrarlo. El entorno con que arranca se ve con un envoltorio que lo anota y ejecuta el binario con
    // exec (el mismo proceso y el mismo entorno): el binario se hace no volcable al arrancar (PR_SET_DUMPABLE = 0) y su
    // /proc/<pid>/environ ya no se puede leer.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class BandejaDelBinarioTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_bandeja_binario_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        [Fact]
        public async Task ClienteDelBinario_SinBandejaDeLaPrueba_LlevaUnaDelArnesQueSeBorraAlCerrarlo()
        {
            // Arrange
            string anotacion = Path.Combine(_directorio, "entorno");
            string? bandeja;

            // Act
            await using (ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>(), envoltorio: Envoltorio(anotacion)))
            {
                bandeja = Bandeja(anotacion);
                ExigirBandejaDelArnes(bandeja);
                Usar(bandeja!);
            }

            // Assert
            _ = Directory.Exists(bandeja).Should().BeFalse("el arnés borra su bandeja al cerrar el binario");
        }

        [Fact]
        public async Task ServidorHttpDelBinario_SinBandejaDeLaPrueba_LlevaUnaDelArnesQueSeBorraAlPararlo()
        {
            // Arrange
            string anotacion = Path.Combine(_directorio, "entorno");
            string? bandeja;

            // Act
            await using (ServidorHttpBinario servidor = await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(new Dictionary<string, string> { [TokenHttp.VariableToken] = "token-de-la-bandeja" }, envoltorio: Envoltorio(anotacion)))
            {
                bandeja = Bandeja(anotacion);
                ExigirBandejaDelArnes(bandeja);
                Usar(bandeja!);
            }

            // Assert
            _ = Directory.Exists(bandeja).Should().BeFalse("el arnés borra su bandeja al parar el binario");
        }

        // La que da la prueba, tal cual, y el arnés no la borra: es de la prueba.
        [Fact]
        public async Task ClienteDelBinario_ConBandejaDeLaPrueba_LlevaEsaYNoLaBorra()
        {
            // Arrange
            string anotacion = Path.Combine(_directorio, "entorno");
            string propia = Path.Combine(_directorio, "bandeja_de_la_prueba");
            string? bandeja;

            // Act
            await using (ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { ["NATIVE_SSH_BANDEJA"] = propia }, envoltorio: Envoltorio(anotacion)))
            {
                bandeja = Bandeja(anotacion);
                Usar(propia);
            }

            // Assert
            _ = bandeja.Should().Be(propia);
            _ = Directory.Exists(propia).Should().BeTrue("la bandeja que da la prueba no la borra el arnés");
        }

        // Un envoltorio que anota NATIVE_SSH_BANDEJA ('CON <valor>' o 'SIN') y ejecuta el binario con exec y sus argumentos.
        private static string[] Envoltorio(string anotacion) =>
            ["/bin/sh", "-c", $"if [ -n \"${{NATIVE_SSH_BANDEJA+x}}\" ]; then printf 'CON %s' \"$NATIVE_SSH_BANDEJA\"; else printf SIN; fi > '{anotacion}'; exec \"$0\" \"$@\""];

        // La bandeja anotada (null si el binario arrancó sin la variable).
        private static string? Bandeja(string anotacion)
        {
            string texto = File.ReadAllText(anotacion);
            return texto.StartsWith("CON ", StringComparison.Ordinal) ? texto[4..] : null;
        }

        // Lo que deja el binario en su bandeja cuando la usa: send/ con un archivo.
        private static void Usar(string bandeja) => File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(bandeja, "send")).FullName, "usada"), "x");

        // Una bandeja del arnés: dentro del temporal de las pruebas, y nunca la de serie (<temporal>/native_ssh-<usuario>).
        private static void ExigirBandejaDelArnes(string? bandeja)
        {
            _ = bandeja.Should().NotBeNullOrEmpty("el arnés le pone una bandeja al binario: sin ella usaría la de serie, la del usuario si el temporal es el de serie");
            _ = bandeja.Should().StartWith(Path.GetTempPath()).And.NotContain($"native_ssh-{Environment.UserName}");
        }
    }
}
