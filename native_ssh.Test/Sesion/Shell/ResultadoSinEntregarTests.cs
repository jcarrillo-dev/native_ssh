using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    // El resultado de un canal exec que la sesión no llega a entregar se pone a cero: nadie más lo tiene. Con un adaptador falso
    // cuyo canal termina cuando lo dice la prueba, y el gancho del 'finally' de SesionShell.EjecutarCanalExecAsync
    // (AntesDeLiberarCanalExecPrueba), para colocar ahí lo que en producción solo coincide por una carrera:
    // - la espera vence (o se cancela) justo cuando el canal termina bien: el 'finally' ve el canal terminado;
    // - la sesión se cierra (ssh_disconnect) y el canal termina con su entrada sin leer entera (EntradaSinLeerException);
    // - el canal abandonado termina después así, cuando ya nadie espera su resultado.
    public sealed class ResultadoSinEntregarTests
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(30);

        public enum DesenlaceEnum
        {
            TerminaAlVencer,
            EntradaSinLeerAlCerrarse,
            EntradaSinLeerTrasAbandonarlo
        }

        [Theory]
        [InlineData(DesenlaceEnum.TerminaAlVencer)]
        [InlineData(DesenlaceEnum.EntradaSinLeerAlCerrarse)]
        [InlineData(DesenlaceEnum.EntradaSinLeerTrasAbandonarlo)]
        public async Task CanalQueTerminaSinEntregarse_SuResultadoQuedaACero(DesenlaceEnum desenlace)
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            ConexionControlada conexion = new();
            _ = DestinoSsh.TryParse("ana@servidor", "x", out DestinoSsh destino);
            SesionShell sesion = new(destino, new FabricaDe(conexion), new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);
            byte[] canario = "CLAVE_SECRETA=valor-de-prueba"u8.ToArray();
            ResultadoCanalExec resultado = new ResultadoCanalExec(0, null, canario, ReadOnlyMemory<byte>.Empty, false).ConBuferes();
            using CancellationTokenSource corte = new();
            Task? cierre = null;
            sesion.AntesDeLiberarCanalExecPrueba = () =>
            {
                if (desenlace == DesenlaceEnum.TerminaAlVencer)
                    _ = conexion.Canal.TrySetResult(resultado);
                else if (desenlace == DesenlaceEnum.EntradaSinLeerAlCerrarse)
                    _ = conexion.Canal.TrySetException(new EntradaSinLeerException("El comando terminó con código 0 sin leer toda la entrada.", resultado, new IOException("cerrado")));
            };
            try
            {
                Task<ResultadoCanalExec> operacion = sesion.EjecutarExecConFlujoAsync("cat >/dev/null", new MemoryStream([1, 2, 3]), null, static _ => { }, TimeSpan.FromSeconds(30), null, corte.Token);
                await conexion.Abierto.WaitAsync(Limite);

                // Act: la operación deja de esperar al canal (se cancela, o se cierra la sesión) y el canal termina sin entregarse.
                if (desenlace == DesenlaceEnum.EntradaSinLeerAlCerrarse)
                    cierre = sesion.DisposeAsync().AsTask();
                else
                    await corte.CancelAsync();
                _ = await Record.ExceptionAsync(() => operacion);
                if (desenlace == DesenlaceEnum.EntradaSinLeerTrasAbandonarlo)
                    _ = conexion.Canal.TrySetException(new EntradaSinLeerException("El comando terminó con código 0 sin leer toda la entrada.", resultado, new IOException("cerrado")));
                await EsperasPrueba.EsperarHastaAsync(() => sesion.CanalesExecActivos == 0, Limite);

                // Assert
                _ = canario.Should().OnlyContain(b => b == 0, "el resultado que no se entrega a nadie se pone a cero");
            }
            finally
            {
                _ = conexion.Canal.TrySetCanceled();
                await (cierre ?? sesion.DisposeAsync().AsTask());
            }
        }

        private sealed class FabricaDe(IConexionSsh conexion) : IFabricaConexion
        {
            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) => Task.FromResult(conexion);
        }

        // Conexión cuyo canal exec con flujos termina cuando lo decide la prueba (Canal); Abierto, cuando la sesión lo ha pedido.
        private sealed class ConexionControlada : IConexionSsh
        {
            private readonly TaskCompletionSource _abierto = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource<ResultadoCanalExec> Canal { get; } = new();
            public Task Abierto => _abierto.Task;
            public bool IsConectada => true;
            public IPAddress? DireccionRemota => null;
            public bool IsServidorWindows => false;

            public ICanalShell AbrirShell(bool isSinPerfil) => throw new NotSupportedException();

            public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
            {
                alConfirmarseApertura();
                _ = _abierto.TrySetResult();
                return Canal.Task;
            }

            public ICanalSftp AbrirSftp() => throw new NotSupportedException();

            public void Dispose()
            {
            }
        }
    }
}
