using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades.Procesos;
using Renci.SshNet.Common;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // ssh_disconnect cuyo borrado de las salidas de guardarSalida se pidió y su canal terminó sin resultado (aquí, la conexión cae
    // a mitad): pudo borrarlas o no. ssh_disconnect dice que no se pudo comprobar, no que no se borraron. Antes decía «NO se
    // pudieron borrar … sin saber cuántos quedan».
    public sealed partial class GuardarSalidaTests
    {
        [Fact]
        public async Task Disconnect_ConElBorradoPedidoSinResultado_NoAfirmaQueNoSeBorraron()
        {
            // Arrange
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { PrefijoGuardado = Prefijo };
            FabricaLimpiezaSinResultado fabrica = new(_sshd.Sshd.Fabrica(opciones));
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            _ = await GuardarAsync(h, "echo uno");

            // Act
            ResultadoAccion desconexion = await h.DesconectarAsync(Destino);

            // Assert
            salida.WriteLine(desconexion.Mensaje);
            _ = fabrica.Limpiezas.Should().Be(1, "precondición: el borrado se pidió");
            _ = desconexion.Mensaje.Should().Contain("No se pudo comprobar si se borraron del servidor los archivos de salida guardados").And.Contain("la orden de borrado se pidió y no terminó")
                .And.NotContain("NO se pudieron borrar");
        }

        // Decorador de la fábrica real: el canal exec de la limpieza de guardarSalida falla como si la conexión cayera tras pedirlo.
        private sealed class FabricaLimpiezaSinResultado(IFabricaConexion interna) : IFabricaConexion
        {
            private int _limpiezas;

            public int Limpiezas => Volatile.Read(ref _limpiezas);

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new Conexion(await interna.ConectarAsync(destino, cancellationToken), this);

            private bool IsLimpieza(string comando)
            {
                if (!ScriptExec.Decodificar(comando).Contains("__ns_archivos", StringComparison.Ordinal))
                    return false;

                _ = Interlocked.Increment(ref _limpiezas);
                return true;
            }

            private sealed class Conexion(IConexionSsh interna, FabricaLimpiezaSinResultado fabrica) : IConexionSsh
            {
                public bool IsConectada => interna.IsConectada;
                public IPAddress? DireccionRemota => interna.DireccionRemota;
                public bool IsServidorWindows => interna.IsServidorWindows;
                public string? HuellaHost => interna.HuellaHost;
                public string? DescripcionSsh => interna.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil) => interna.AbrirShell(isSinPerfil);

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    fabrica.IsLimpieza(comando)
                        ? Task.FromException<ResultadoCanalExec>(new SshConnectionException("Client not connected."))
                        : interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

                public ICanalSftp AbrirSftp() => interna.AbrirSftp();

                public void Dispose() => interna.Dispose();
            }
        }
    }
}
