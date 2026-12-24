using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Ssh;

namespace NativeSsh.Test.Integracion.Sesion
{
    public partial class SesionShellIntegracionTests
    {
        [Fact]
        public async Task HostDesconocido_SeRechazaYPideAlUsuarioQueGuardeLaHuella()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            string vacio = Path.Combine(sshd.DirectorioEstado, "known_hosts_vacio");
            File.WriteAllText(vacio, "");
            using FabricaConexionSsh fabrica = sshd.Fabrica(opciones, vacio);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => fabrica.ConectarAsync(sshd.Destino, CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("native_ssh no acepta claves de host nuevas").And.Contain($"conectándose una vez a mano con 'ssh -p {sshd.Puerto} ")
                .And.Contain("no desactives la comprobación de la clave del host").And.NotContain("ssh-keyscan");
            _ = error.Message.Should().Contain("SHA256:");
        }

        [Fact]
        public async Task ClaveDeHostDistinta_SeRechaza()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            string falso = Path.Combine(sshd.DirectorioEstado, "known_hosts_falso");
            File.WriteAllText(falso, $"[127.0.0.1]:{sshd.Puerto} ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n");
            using FabricaConexionSsh fabrica = sshd.Fabrica(opciones, falso);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => fabrica.ConectarAsync(sshd.Destino, CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("NO coincide");
        }
    }
}
