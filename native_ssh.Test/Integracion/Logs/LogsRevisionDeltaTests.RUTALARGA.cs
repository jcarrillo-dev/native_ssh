using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Logs
{
    // En solo lectura, el cuerpo de docker compara la ruta real que aprobó la cabecera con la del
    // canal. Esa ruta llegaba recortada a 200 caracteres (la que se muestra) y una ruta real más larga daba siempre el código
    // 91 («el docker comprobado no es el que se ejecutaría»).
    public sealed partial class LogsRevisionDeltaTests
    {
        [Fact]
        public async Task DockerEnSoloLectura_RutaRealDeMasDe200Caracteres_LeeLosLogs()
        {
            // Arrange
            string bin = Path.Combine(Dir("bin"), new string('l', 120), new string('m', 100));
            foreach (string parte in new[] { Path.GetDirectoryName(bin)!, bin })
            {
                _ = Directory.CreateDirectory(parte);
                File.SetUnixFileMode(parte, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            CrearElfDocker(Path.Combine(bin, "docker"));
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket}");

            // Act
            string texto = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));

            // Assert
            salida.WriteLine(texto);
            _ = Path.Combine(bin, "docker").Length.Should().BeGreaterThan(200);
            _ = texto.Should().NotStartWith("ERROR");
        }
    }
}
