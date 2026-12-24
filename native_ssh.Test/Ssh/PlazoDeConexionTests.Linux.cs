using System.Runtime.Versioning;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace NativeSsh.Test.Ssh
{
    // El plazo de la conexión (TimeoutConexion) lo cumple native_ssh (SesionShell.ConectarAsync) y su texto es siempre el suyo,
    // «Tiempo agotado conectando a … (N s).», con la marca del fallo real de la conexión. SSH.NET no tiene otro plazo propio
    // para el handshake que compita con él: antes le daba el mismo (ConnectionInfo.Timeout = TimeoutConexion), sus temporizadores
    // arrancaban casi a la vez y, cuando ganaba el de SSH.NET, salía «No se pudo conectar a …: Connection has timed out.»
    // (3 de 300 por el AOT con un servidor que no contesta). Aquí la fábrica real con el gancho que sustituye la conexión de
    // SSH.NET: si la biblioteca tiene su propio plazo, se comporta como cuando ese plazo gana (SshOperationTimeoutException);
    // si no lo tiene, lo único que corta un handshake que no responde es el plazo de native_ssh, que le llega como cancelación.
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class PlazoDeConexionTests : IDisposable
    {
        private const string ClaveGuardada = "AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_plazo_{Guid.NewGuid():N}")).FullName;

        public void Dispose()
        {
            foreach (string archivo in Directory.GetFiles(_directorio))
                File.Delete(archivo);
            Directory.Delete(_directorio);
        }

        [Fact]
        public async Task HandshakeQueNoResponde_ElTextoEsElPlazoDeNativeSsh()
        {
            // Arrange
            TimeSpan? plazoDeSshNet = null;
            SesionShell sesion = Crear((cliente, token) =>
            {
                plazoDeSshNet = cliente.ConnectionInfo.Timeout;
                if (plazoDeSshNet != Timeout.InfiniteTimeSpan)
                    throw new SshOperationTimeoutException("Connection has timed out.", new OperationCanceledException());
                throw new OperationCanceledException(token);
            });

            // Act
            Exception? error = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(CancellationToken.None));

            // Assert
            using AssertionScope condiciones = new();
            _ = plazoDeSshNet.Should().Be(Timeout.InfiniteTimeSpan, "el plazo del handshake es solo el de native_ssh");
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("Tiempo agotado conectando a prueba@127.0.0.1:1 (").And.NotContain("Connection has timed out");
            _ = ((NativeSshException)error!).IsFalloAlConectar.Should().BeTrue("el plazo es un fallo real de la conexión");
        }

        // Una sesión con la fábrica real, una contraseña (sin claves que abrir) y un known_hosts para el destino; la conexión de
        // SSH.NET la sustituye 'conectar'.
        private SesionShell Crear(Func<SshClient, CancellationToken, Task> conectar)
        {
            string knownHosts = Path.Combine(_directorio, "known_hosts");
            File.WriteAllText(knownHosts, $"[127.0.0.1]:1 ssh-ed25519 {ClaveGuardada}\n");
            File.SetUnixFileMode(knownHosts, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            OpcionesNativeSsh opciones = new() { RutasIdentidad = [], Contrasena = "contrasena-de-prueba", TimeoutConexion = TimeSpan.FromSeconds(30) };
            FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([knownHosts]), NullLogger<FabricaConexionSsh>.Instance)
            {
                ConectarParaPruebas = conectar
            };
            _ = DestinoSsh.TryParse("prueba@127.0.0.1:1", "x", out DestinoSsh destino);
            return new SesionShell(destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);
        }
    }
}
