using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Integracion.Conexion
{
    // SEC, punto 2: una clave privada que pueden leer el grupo u otros se rechaza, como hace OpenSSH, con un mensaje que nombra
    // el archivo y dice 'chmod 600'; native_ssh no le cambia los permisos. En cuanto se arregla, la conexión siguiente la usa
    // (sin reiniciar), y si una clave ya abierta deja de estar protegida, deja de usarse.
    [Collection(ColeccionSshd.Nombre)]
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class PermisosClaveIntegracionTests(SshdLocal sshd) : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_permclave_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private string Clave(UnixFileMode modo)
        {
            string ruta = Path.Combine(_directorio, "clave_" + Guid.NewGuid().ToString("N")[..8]);
            File.Copy(sshd.RutaClave, ruta);
            File.SetUnixFileMode(ruta, modo);
            return ruta;
        }

        [Fact]
        public async Task Clave600_SeUsa()
        {
            // Arrange
            string clave = Clave(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using FabricaConexionSsh fabrica = sshd.Fabrica(sshd.Opciones() with { RutasIdentidad = [clave] });

            // Act
            using IConexionSsh conexion = await fabrica.ConectarAsync(sshd.Destino, CancellationToken.None);

            // Assert
            _ = conexion.IsConectada.Should().BeTrue();
        }

        [Theory]
        [InlineData(0x1A0, "0640")]
        [InlineData(0x1A4, "0644")]
        [InlineData(0x1FF, "0777")]
        [InlineData(0x190, "0620")]
        public async Task ClaveQueOtrosPuedenLeer_SeRechazaSinTocarla(int modo, string octal)
        {
            // Arrange
            string clave = Clave((UnixFileMode)modo);
            using FabricaConexionSsh fabrica = sshd.Fabrica(sshd.Opciones() with { RutasIdentidad = [clave] });

            // Act
            Func<Task> conectar = () => fabrica.ConectarAsync(sshd.Destino, CancellationToken.None);

            // Assert
            NativeSshException error = (await conectar.Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain($"La clave {clave} no se pudo cargar").And.Contain($"permisos {octal}").And.Contain($"chmod 600 {clave}");
            _ = ((int)File.GetUnixFileMode(clave)).Should().Be(modo, "native_ssh no cambia los permisos");
        }

        // Arreglarla basta: la conexión siguiente la usa. Y una clave ya abierta que pasa a 0644 deja de usarse.
        [Fact]
        public async Task SeArreglaOSeAbre_LaConexionSiguienteLoTieneEnCuenta()
        {
            // Arrange
            string clave = Clave(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            using FabricaConexionSsh fabrica = sshd.Fabrica(sshd.Opciones() with { RutasIdentidad = [clave] });
            Func<Task> conectar = async () =>
            {
                using IConexionSsh conexion = await fabrica.ConectarAsync(sshd.Destino, CancellationToken.None);
            };
            _ = await conectar.Should().ThrowAsync<NativeSshException>();

            // Act
            File.SetUnixFileMode(clave, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await conectar();
            File.SetUnixFileMode(clave, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

            // Assert
            _ = (await conectar.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("permisos 0604");
        }

        // Una clave a la que se llega por un enlace cuenta por los permisos del archivo, no del enlace (0777 siempre).
        [Fact]
        public async Task ClavePorEnlace_CuentanLosPermisosDelArchivo()
        {
            // Arrange
            string clave = Clave(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            string enlace = Path.Combine(_directorio, "enlace");
            _ = File.CreateSymbolicLink(enlace, clave);
            using FabricaConexionSsh fabrica = sshd.Fabrica(sshd.Opciones() with { RutasIdentidad = [enlace] });

            // Act
            using IConexionSsh conexion = await fabrica.ConectarAsync(sshd.Destino, CancellationToken.None);

            // Assert
            _ = conexion.IsConectada.Should().BeTrue();
        }
    }
}
