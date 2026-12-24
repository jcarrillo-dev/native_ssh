using System.Linq;
using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    // La apertura de un canal sftp (SSH.NET la hace síncrona, en un hilo propio) cuyo resultado no llega a quien la pidió:
    // quien la esperaba se cancela y la apertura termina justo después, antes de que el 'finally' de UsarSftpAsync decida
    // quién la cierra (el gancho AntesDeSoltarAperturaSftpPrueba la termina ahí, lo que en producción solo coincide por una
    // carrera: medido por el AOT con un sftp-server que tarda 80 ms en arrancar). Su canal se cierra, su plaza del cupo
    // (y su cuenta en CanalesExecActivos) se suelta después del cierre, y un fallo tardío de la apertura se registra.
    public sealed class AperturaSftpAbandonadaTests
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);
        private static readonly DestinoSsh Destino = CrearDestino();

        private static DestinoSsh CrearDestino()
        {
            _ = DestinoSsh.TryParse("prueba@servidor", "x", out DestinoSsh destino);
            return destino;
        }

        private static OpcionesNativeSsh Opciones() => new() { TimeoutConexion = TimeSpan.FromSeconds(5) };

        [Fact]
        public async Task CanceladaAlTerminarDeAbrirse_SuCanalSeCierraYLaPlazaSeSueltaDespues()
        {
            // Arrange
            FabricaSftpRetenida fabrica = new(new FabricaFalsa(static c => new RespuestaFalsa($"eco:{c}\n")));
            OpcionesNativeSsh opciones = Opciones();
            await using SesionShell sesion = new(Destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);
            sesion.AntesDeSoltarAperturaSftpPrueba = TerminarLaApertura(fabrica);
            using CancellationTokenSource cancelacion = new();
            Task<int> uso = sesion.UsarSftpAsync<int>(null, static _ => 1, cancelacion.Token);
            await fabrica.AperturaEmpezada.Task.WaitAsync(Limite);

            // Act
            await cancelacion.CancelAsync();
            Exception? cancelada = await Record.ExceptionAsync(() => uso);
            bool isCierreEmpezado = await Empezo(fabrica.CierreEmpezado.Task);
            int canalesDuranteElCierre = sesion.CanalesExecActivos;
            string rechazo = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", Limite, CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which.Message;
            _ = fabrica.LiberarCierre.Release();
            await EsperasPrueba.EsperarHastaAsync(() => sesion.CanalesExecActivos == 0, Limite);

            // Assert
            _ = cancelada.Should().BeAssignableTo<OperationCanceledException>();
            _ = isCierreEmpezado.Should().BeTrue("el canal que se abrió sin que nadie lo recogiera se cierra");
            _ = canalesDuranteElCierre.Should().Be(1, "la plaza del canal sigue contada hasta que el servidor confirma el cierre");
            _ = rechazo.Should().Contain("1 canal(es) aparte del shell").And.NotContain("ningún shell ni canal aparte", "con el canal sftp aún abierto, el diagnóstico lo cuenta");
            _ = fabrica.CanalesCerrados.Should().Be(1);
        }

        // Como en un canal exec (SesionShellTests.CanalExec_CogeElSitioYaCancelada_NoSePideNingunCanal): el sitio puede llegar a la vez
        // que la cancelación.
        [Fact]
        public async Task CogeElSitioYaCancelada_NoSePideNingunaApertura()
        {
            // Arrange
            FabricaSftpRetenida fabrica = new(new FabricaFalsa(static c => new RespuestaFalsa($"eco:{c}\n")));
            OpcionesNativeSsh opciones = Opciones();
            await using SesionShell sesion = new(Destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);
            // Con la conexión ya abierta: si no, la corta antes la espera de la conexión.
            _ = await sesion.EjecutarExecAsync("true", Limite, CancellationToken.None);
            using CancellationTokenSource cancelacion = new();
            sesion.AlTomarCupoExecPrueba = cancelacion.Cancel;
            bool isFinal = false;
            Task? pedida = null;
            sesion.AntesDeSoltarAperturaSftpPrueba = apertura => (isFinal, pedida) = (true, apertura);
            _ = fabrica.LiberarApertura.Release();

            // Act
            Exception? cancelada = await Record.ExceptionAsync(() => sesion.UsarSftpAsync<int>(null, static _ => 1, cancelacion.Token).WaitAsync(Limite));

            // Assert
            _ = cancelada.Should().BeAssignableTo<OperationCanceledException>();
            _ = isFinal.Should().BeTrue("precondición: pasó por el final");
            _ = pedida.Should().BeNull("lo ya cancelado no abre ningún canal");
            _ = sesion.CanalesExecActivos.Should().Be(0);
        }

        // Y el sitio que cogió se devuelve: detrás caben otra vez todos los que admite el cupo.
        [Fact]
        public async Task CogeElSitioYaCancelada_LoDevuelve()
        {
            // Arrange
            const string Colgar = "colgar-canal";
            FabricaFalsa interna = new(static c => c.EndsWith("\n" + Colgar, StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado) : new RespuestaFalsa($"eco:{c}\n"));
            OpcionesNativeSsh opciones = Opciones();
            await using SesionShell sesion = new(Destino, new FabricaSftpRetenida(interna), new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);
            _ = await sesion.EjecutarExecAsync("true", Limite, CancellationToken.None);
            using CancellationTokenSource cancelacion = new();
            sesion.AlTomarCupoExecPrueba = cancelacion.Cancel;
            Exception? cancelada = await Record.ExceptionAsync(() => sesion.UsarSftpAsync<int>(null, static _ => 1, cancelacion.Token).WaitAsync(Limite));
            sesion.AlTomarCupoExecPrueba = null;

            // Act
            Task[] ocupados = [.. Enumerable.Range(0, SesionShell.MaxCanalesExecSimultaneos).Select(_ => (Task)sesion.EjecutarExecAsync(Colgar, TimeSpan.FromSeconds(60), CancellationToken.None))];
            Exception? sinSitio = await Record.ExceptionAsync(() => EsperasPrueba.EsperarHastaAsync(() => interna.Ultima?.ExecActivos == SesionShell.MaxCanalesExecSimultaneos, EsperasPrueba.LimiteShell));
            await sesion.CerrarAsync();
            foreach (Task ocupado in ocupados)
                _ = await Record.ExceptionAsync(() => ocupado.WaitAsync(Limite));

            // Assert
            _ = cancelada.Should().BeAssignableTo<OperationCanceledException>();
            _ = sinSitio.Should().BeNull("caben todos los que admite el cupo");
        }

        [Fact]
        public async Task CanceladaYLaAperturaFallaDespues_SuFalloSeRegistraYLaPlazaSeSuelta()
        {
            // Arrange
            FabricaSftpRetenida fabrica = new(new FabricaFalsa(static c => new RespuestaFalsa($"eco:{c}\n"))) { ErrorApertura = new InvalidOperationException("fallo tardío de la apertura") };
            OpcionesNativeSsh opciones = Opciones();
            using LoggerPrueba logger = new();
            await using SesionShell sesion = new(Destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, logger);
            sesion.AntesDeSoltarAperturaSftpPrueba = TerminarLaApertura(fabrica);
            using CancellationTokenSource cancelacion = new();
            Task<int> uso = sesion.UsarSftpAsync<int>(null, static _ => 1, cancelacion.Token);
            await fabrica.AperturaEmpezada.Task.WaitAsync(Limite);

            // Act
            await cancelacion.CancelAsync();
            Exception? cancelada = await Record.ExceptionAsync(() => uso);
            bool isRegistrado = await Cumplida(() => logger.Entradas.Any(static e => e.Evento == EventoCanalAbandonado));

            // Assert
            _ = cancelada.Should().BeAssignableTo<OperationCanceledException>();
            _ = isRegistrado.Should().BeTrue("el fallo de una apertura que nadie recogió se observa y se registra");
            _ = sesion.CanalesExecActivos.Should().Be(0);
        }

        [Fact]
        public async Task SinCancelar_ElFalloDeLaAperturaLoRecibeQuienLaPidioYNoSeRegistraComoAbandonado()
        {
            // Arrange
            FabricaSftpRetenida fabrica = new(new FabricaFalsa(static c => new RespuestaFalsa($"eco:{c}\n"))) { ErrorApertura = new CanalRechazadoException("MaxSessions 1 alcanzado.") };
            OpcionesNativeSsh opciones = Opciones();
            using LoggerPrueba logger = new();
            await using SesionShell sesion = new(Destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, logger);
            _ = fabrica.LiberarApertura.Release();

            // Act
            Exception? fallo = await Record.ExceptionAsync(() => sesion.UsarSftpAsync<int>(null, static _ => 1, CancellationToken.None));

            // Assert
            _ = fallo.Should().BeOfType<CanalRechazadoException>();
            _ = sesion.CanalesExecActivos.Should().Be(0);
            _ = logger.Entradas.Should().NotContain(static e => e.Evento == EventoCanalAbandonado, "un fallo que ya recibió quien pidió la apertura no se registra otra vez como de un canal abandonado");
        }

        // Los reintentos de la apertura (AperturaCanal) atienden la cancelación de quien la pide: la apertura recibe su token.
        [Fact]
        public async Task LaApertura_RecibeElTokenDeQuienLaPide()
        {
            // Arrange
            FabricaSftpRetenida fabrica = new(new FabricaFalsa(static c => new RespuestaFalsa($"eco:{c}\n")));
            OpcionesNativeSsh opciones = Opciones();
            await using SesionShell sesion = new(Destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);
            sesion.AntesDeSoltarAperturaSftpPrueba = TerminarLaApertura(fabrica);
            using CancellationTokenSource cancelacion = new();
            Task<int> uso = sesion.UsarSftpAsync<int>(null, static _ => 1, cancelacion.Token);
            await fabrica.AperturaEmpezada.Task.WaitAsync(Limite);

            // Act
            await cancelacion.CancelAsync();
            _ = await Record.ExceptionAsync(() => uso);
            _ = fabrica.LiberarCierre.Release();

            // Assert
            _ = fabrica.TokenApertura.IsCancellationRequested.Should().BeTrue("cancelada la llamada, los reintentos de la apertura lo ven");
        }

        // EventId de Registro.CanalExecCerradoTrasAbandonarlo.
        private const int EventoCanalAbandonado = 30;

        // El gancho del 'finally': deja terminar la apertura retenida y espera a que su tarea termine (en producción, la carrera).
        private static Action<Task<ICanalSftp>?> TerminarLaApertura(FabricaSftpRetenida fabrica) => apertura =>
        {
            if (apertura is null)
                return;

            _ = fabrica.LiberarApertura.Release();
            _ = SpinWait.SpinUntil(() => apertura.IsCompleted, Limite);
        };

        private static async Task<bool> Cumplida(Func<bool> condicion)
        {
            try
            {
                await EsperasPrueba.EsperarHastaAsync(condicion, Limite);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        private static async Task<bool> Empezo(Task tarea)
        {
            try
            {
                await tarea.WaitAsync(Limite);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        // Una fábrica cuya apertura de sftp espera a LiberarApertura sin atender ningún token (como la de SSH.NET con el
        // servidor arrancando el subsistema) y cuyo canal tarda en cerrarse hasta LiberarCierre (el CLOSE del servidor). Con
        // un canal sftp abierto, rechaza los canales exec (MaxSessions 1).
        private sealed class FabricaSftpRetenida(FabricaFalsa interna) : IFabricaConexion
        {
            private int _sftpAbiertos;
            private int _canalesCerrados;

            public SemaphoreSlim LiberarApertura { get; } = new(0);
            public SemaphoreSlim LiberarCierre { get; } = new(0);
            public TaskCompletionSource AperturaEmpezada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource CierreEmpezado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public Exception? ErrorApertura { get; init; }
            public int CanalesCerrados => Volatile.Read(ref _canalesCerrados);
            public CancellationToken TokenApertura { get; private set; }
            private bool IsSftpAbierto => Volatile.Read(ref _sftpAbiertos) > 0;

            private void AnotarAbierto() => _ = Interlocked.Increment(ref _sftpAbiertos);

            private void AnotarCerrado()
            {
                _ = Interlocked.Decrement(ref _sftpAbiertos);
                _ = Interlocked.Increment(ref _canalesCerrados);
            }

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new Conexion(await interna.ConectarAsync(destino, cancellationToken), this);

            private sealed class Conexion(IConexionSsh conexion, FabricaSftpRetenida dueno) : IConexionSsh
            {
                public bool IsConectada => conexion.IsConectada;
                public IPAddress? DireccionRemota => conexion.DireccionRemota;
                public bool IsServidorWindows => conexion.IsServidorWindows;
                public string? HuellaHost => conexion.HuellaHost;
                public string? DescripcionSsh => conexion.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil) => conexion.AbrirShell(isSinPerfil);

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    dueno.IsSftpAbierto
                        ? throw new CanalRechazadoException("MaxSessions 1 alcanzado.")
                        : conexion.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    conexion.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

                public ICanalSftp AbrirSftp(CancellationToken cancelacion)
                {
                    dueno.TokenApertura = cancelacion;
                    return AbrirSftp();
                }

                public ICanalSftp AbrirSftp()
                {
                    _ = dueno.AperturaEmpezada.TrySetResult();
                    if (!dueno.LiberarApertura.Wait(Limite))
                        throw new TimeoutException("la prueba no liberó la apertura del canal sftp");
                    if (dueno.ErrorApertura is { } error)
                        throw error;

                    dueno.AnotarAbierto();
                    return new Canal(dueno);
                }

                public void Dispose() => conexion.Dispose();
            }

            private sealed class Canal(FabricaSftpRetenida dueno) : ICanalSftp
            {
                private int _isCerrado;

                public void Escribir(string ruta, long desplazamiento, Stream origen) => throw new NotSupportedException();

                public long Leer(string ruta, long desplazamiento, long longitud, Stream destino, Action<long> alAvanzar) => throw new NotSupportedException();

                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _isCerrado, 1) != 0)
                        return;

                    _ = dueno.CierreEmpezado.TrySetResult();
                    _ = dueno.LiberarCierre.Wait(Limite);
                    dueno.AnotarCerrado();
                }
            }
        }
    }
}
