using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using Renci.SshNet.Common;

namespace NativeSsh.Test.Sesion.Shell
{
    // Un canal exec que termina sin resultado con su apertura ya pedida (aquí, la conexión cae a mitad) lo dice
    // (NativeSshException.IsOrdenPedidaSinResultado): la orden pudo llegar al servidor y ejecutarse, o no, y el borrado de un
    // temporal no puede darse por no hecho. Uno que el servidor rechazó (MaxSessions) no se ejecutó.
    public sealed class CanalExecSinResultadoTests
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);
        private static readonly DestinoSsh Destino = CrearDestino();

        private static DestinoSsh CrearDestino()
        {
            _ = DestinoSsh.TryParse("prueba@servidor", "x", out DestinoSsh destino);
            return destino;
        }

        [Fact]
        public async Task LaConexionCaeConLaOrdenPedida_PudoEjecutarse()
        {
            // Arrange
            SshConnectionException caida = new("Client not connected.");
            await using SesionShell sesion = Crear(caida);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", Limite, CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.IsOrdenPedidaSinResultado.Should().BeTrue("la apertura ya se había pedido: la orden pudo llegar al servidor");
            _ = error.InnerException.Should().BeSameAs(caida);
        }

        [Fact]
        public async Task ElServidorRechazaElCanal_NoSeEjecuto()
        {
            // Arrange
            await using SesionShell sesion = Crear(new CanalRechazadoException("MaxSessions 1 alcanzado."));

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", Limite, CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.IsOrdenPedidaSinResultado.Should().BeFalse("el servidor rechazó el canal: la orden no se ejecutó");
        }

        private static SesionShell Crear(Exception errorExec)
        {
            OpcionesNativeSsh opciones = new() { TimeoutConexion = TimeSpan.FromSeconds(5) };
            return new SesionShell(Destino, new FabricaExecQueFalla(new FabricaFalsa(static c => new RespuestaFalsa($"eco:{c}\n")), errorExec), new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);
        }

        // Cada canal exec falla con 'error' una vez pedida su apertura.
        private sealed class FabricaExecQueFalla(FabricaFalsa interna, Exception error) : IFabricaConexion
        {
            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new Conexion(await interna.ConectarAsync(destino, cancellationToken), error);

            private sealed class Conexion(IConexionSsh conexion, Exception error) : IConexionSsh
            {
                public bool IsConectada => conexion.IsConectada;
                public IPAddress? DireccionRemota => conexion.DireccionRemota;
                public bool IsServidorWindows => conexion.IsServidorWindows;
                public string? HuellaHost => conexion.HuellaHost;
                public string? DescripcionSsh => conexion.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil) => conexion.AbrirShell(isSinPerfil);

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    Task.FromException<ResultadoCanalExec>(error);

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    Task.FromException<ResultadoCanalExec>(error);

                public ICanalSftp AbrirSftp() => conexion.AbrirSftp();

                public void Dispose() => conexion.Dispose();
            }
        }
    }
}
