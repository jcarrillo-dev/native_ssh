using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Renci.SshNet;

namespace NativeSsh.Test.Integracion.Conexion
{
    // Lo que el terminal mandó y nadie llegó a leer (la salida de un comando cuando el shell se cierra a mitad: ssh_reset_shell,
    // ssh_disconnect, un shell perdido) no se queda en el búfer del ShellStream de SSH.NET al cerrar el canal del shell:
    // ShellStream.Dispose lo deja legible; el adaptador lo cierra borrándolo. Con el sshd local y la conexión real.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd se libera en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class CanalShellSinLeerTests : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd.Dispose();
            return Task.CompletedTask;
        }

        [Fact]
        public async Task Dispose_ConSalidaSinLeer_NoLaDejaEnElFlujo()
        {
            // Arrange
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            using FabricaConexionSsh fabrica = _sshd.Sshd.Fabrica(opciones);
            using IConexionSsh conexion = await fabrica.ConectarAsync(_sshd.Sshd.Destino, CancellationToken.None).WaitAsync(EsperasPrueba.LimiteShell);
            ICanalShell canal = conexion.AbrirShell(isSinPerfil: true);
            FieldInfo campo = typeof(CanalShellSshNet).GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Single(c => c.FieldType == typeof(ShellStream));
            ShellStream flujo = (ShellStream)campo.GetValue(canal)!;
            canal.Escribir("printf 'CLAVE_SIN_LEER=%s\\n' 4711\n"u8);
            await EsperasPrueba.EsperarHastaAsync(() => flujo.DataAvailable, EsperasPrueba.LimiteShell);

            // Act
            canal.Dispose();
            byte[] leido = new byte[4096];
            int leidos = flujo.Read(leido, 0, leido.Length);

            // Assert
            _ = leidos.Should().Be(0, "lo que nadie leyó se borra al cerrar el canal del shell");
        }
    }
}
