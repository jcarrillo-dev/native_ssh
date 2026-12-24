using System.Net;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    // Un canal del shell que se cierra (el vigente, que ssh_reset_shell deja de usar, o el de una apertura descartada que
    // termina de abrirse) sigue ocupando una sesión del servidor hasta que este confirma el cierre, y el diagnóstico de un canal
    // rechazado lo cuenta desde que deja de ser el shell o la apertura hasta que se cierra: no hay un instante en que, abierto,
    // no cuente en nada. Antes pasaba a contar en _shellsCerrandose desde el hilo que lo cierra, y entre medias el rechazo decía
    // «ningún shell ni canal aparte en curso». La ventana se ensancha con el log de antes de ese hilo (LoggerPrueba).
    public sealed class CierreShellContadoTests
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);
        private static readonly DestinoSsh Destino = CrearDestino();

        // EventId de Registro.CanalShellCerrado y Registro.AperturaShellAbandonada.
        private const int EventoCanalShellCerrado = 43;
        private const int EventoAperturaShellAbandonada = 41;

        private static DestinoSsh CrearDestino()
        {
            _ = DestinoSsh.TryParse("prueba@servidor", "x", out DestinoSsh destino);
            return destino;
        }

        private static OpcionesNativeSsh Opciones() => new() { TimeoutConexion = TimeSpan.FromSeconds(5), TimeoutInicializacionShell = TimeSpan.FromSeconds(5) };

        private static RespuestaFalsa Guion(string comando) => new($"eco:{comando}\n");

        [Fact]
        public async Task ElShellQueCierraElReset_CuentaHastaCerrarse()
        {
            // Arrange
            using LoggerPrueba logger = new() { EventoBloqueante = EventoCanalShellCerrado };
            FabricaMaxUno fabrica = new(new FabricaFalsa(Guion));
            OpcionesNativeSsh opciones = Opciones();
            await using SesionShell sesion = new(Destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, logger);
            Peticion comando = new(Destino, "hola", TimeSpan.FromSeconds(10), 1 << 20, TimeProvider.System);
            sesion.Encolar(comando);
            await comando.Finalizacion.WaitAsync(Limite);

            // Act: el reset deja de usar el canal del shell y se detiene en el log de antes de cerrarlo.
            Task reset = Task.Run(() => sesion.SolicitarResetConLimpieza());
            await logger.Bloqueado.WaitAsync(Limite);
            string rechazo = await RechazoAsync(sesion);
            logger.Liberar();
            await reset.WaitAsync(Limite);

            // Assert
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = rechazo.Should().Contain("1 shell(s) anterior(es) cuyo cierre el servidor aún no ha confirmado").And.NotContain("ningún shell ni canal aparte", "el canal del shell sigue abierto mientras se cierra");
        }

        // Entre que el reset deja de usar el canal (bajo el candado del proceso) y empieza a cerrarlo hay un instante sin E/S
        // (TrasDesvincularCanalPrueba lo ensancha): el canal, abierto, ya cuenta.
        [Fact]
        public async Task ElShellQueDesvinculaElReset_CuentaAntesDeEmpezarACerrarse()
        {
            // Arrange
            FabricaMaxUno fabrica = new(new FabricaFalsa(Guion));
            OpcionesNativeSsh opciones = Opciones();
            await using SesionShell sesion = new(Destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Peticion comando = new(Destino, "hola", TimeSpan.FromSeconds(10), 1 << 20, TimeProvider.System);
            sesion.Encolar(comando);
            await comando.Finalizacion.WaitAsync(Limite);
            string? rechazo = null;
            sesion.TrasDesvincularCanalPrueba = () => rechazo = RechazoAsync(sesion).GetAwaiter().GetResult();

            // Act
            _ = await Task.Run(() => sesion.SolicitarResetConLimpieza()).WaitAsync(Limite);

            // Assert
            _ = rechazo.Should().Contain("1 shell(s) anterior(es) cuyo cierre el servidor aún no ha confirmado").And.NotContain("ningún shell ni canal aparte", "el canal del shell sigue abierto");
        }

        [Fact]
        public async Task LaAperturaDescartadaQueTerminaDeAbrirse_CuentaHastaCerrarse()
        {
            // Arrange
            using LoggerPrueba logger = new() { EventoBloqueante = EventoAperturaShellAbandonada };
            using SemaphoreSlim apertura = new(0);
            FabricaFalsa interna = new(Guion) { BloqueoAperturaShell = apertura };
            FabricaMaxUno fabrica = new(interna);
            OpcionesNativeSsh opciones = Opciones();
            await using SesionShell sesion = new(Destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, logger);
            Peticion comando = new(Destino, "hola", TimeSpan.FromSeconds(10), 1 << 20, TimeProvider.System);
            sesion.Encolar(comando);
            await EsperasPrueba.EsperarHastaAsync(() => interna.Ultima?.AperturasShellRetenidas == 1, Limite);

            // Act: el reset descarta la apertura en curso; al terminar de abrirse, su cierre se detiene en el log de antes de cerrarla.
            _ = await Task.Run(() => sesion.SolicitarResetConLimpieza(isVaciarCola: true)).WaitAsync(Limite);
            _ = apertura.Release();
            await logger.Bloqueado.WaitAsync(Limite);
            string rechazo = await RechazoAsync(sesion);
            logger.Liberar();
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.SesionesActivas == 0, Limite);

            // Assert
            _ = rechazo.Should().Contain("1 shell(s) anterior(es) cuyo cierre el servidor aún no ha confirmado").And.NotContain("ningún shell ni canal aparte", "el canal de la apertura sigue abierto mientras se cierra");
        }

        // Los reintentos de la apertura del shell (AperturaCanal) atienden el cierre de la sesión, no al comando que la pide (el
        // siguiente puede recoger esa apertura): la apertura recibe el token del cierre.
        [Fact]
        public async Task LaAperturaDelShell_RecibeElTokenDelCierreDeLaSesion()
        {
            // Arrange
            FabricaMaxUno fabrica = new(new FabricaFalsa(Guion));
            OpcionesNativeSsh opciones = Opciones();
            SesionShell sesion = new(Destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            Peticion comando = new(Destino, "hola", TimeSpan.FromSeconds(10), 1 << 20, TimeProvider.System);
            sesion.Encolar(comando);
            await comando.Finalizacion.WaitAsync(Limite);
            bool isCanceladoAbierta = fabrica.TokenApertura.IsCancellationRequested;

            // Act
            await sesion.DisposeAsync();

            // Assert
            _ = isCanceladoAbierta.Should().BeFalse();
            _ = fabrica.TokenApertura.IsCancellationRequested.Should().BeTrue("cerrada la sesión, los reintentos de la apertura lo ven");
        }

        private static async Task<string> RechazoAsync(SesionShell sesion) =>
            (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", Limite, CancellationToken.None)).Should().ThrowAsync<NativeSshException>()).Which.Message;

        // Un servidor con MaxSessions 1: nunca más de un canal abierto a la vez en la conexión (el shell o uno exec).
        private sealed class FabricaMaxUno(FabricaFalsa interna) : IFabricaConexion
        {
            private int _sesionesActivas;

            public int SesionesActivas => Volatile.Read(ref _sesionesActivas);
            public CancellationToken TokenApertura { get; private set; }

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new Conexion(await interna.ConectarAsync(destino, cancellationToken), this);

            private bool TryTomar()
            {
                if (Interlocked.Increment(ref _sesionesActivas) <= 1)
                    return true;

                _ = Interlocked.Decrement(ref _sesionesActivas);
                return false;
            }

            private void Soltar() => _ = Interlocked.Decrement(ref _sesionesActivas);

            private sealed class Conexion(IConexionSsh conexion, FabricaMaxUno dueno) : IConexionSsh
            {
                public bool IsConectada => conexion.IsConectada;
                public IPAddress? DireccionRemota => conexion.DireccionRemota;
                public bool IsServidorWindows => conexion.IsServidorWindows;
                public string? HuellaHost => conexion.HuellaHost;
                public string? DescripcionSsh => conexion.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil, CancellationToken cancelacion)
                {
                    dueno.TokenApertura = cancelacion;
                    return AbrirShell(isSinPerfil);
                }

                public ICanalShell AbrirShell(bool isSinPerfil)
                {
                    ICanalShell canal = conexion.AbrirShell(isSinPerfil);
                    if (dueno.TryTomar())
                        return new CanalContado(canal, dueno);

                    canal.Dispose();
                    throw new CanalRechazadoException("MaxSessions 1 alcanzado.");
                }

                public async Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    if (!dueno.TryTomar())
                        throw new CanalRechazadoException("MaxSessions 1 alcanzado.");

                    try
                    {
                        return await conexion.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);
                    }
                    finally
                    {
                        dueno.Soltar();
                    }
                }

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    conexion.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

                public ICanalSftp AbrirSftp() => throw new CanalRechazadoException("MaxSessions 1 alcanzado.");

                public void Dispose() => conexion.Dispose();
            }

            private sealed class CanalContado(ICanalShell interno, FabricaMaxUno dueno) : ICanalShell
            {
                private int _isCerrado;

                public int Leer(Span<byte> destino) => interno.Leer(destino);

                public void Escribir(ReadOnlySpan<byte> datos) => interno.Escribir(datos);

                public void Dispose()
                {
                    try
                    {
                        interno.Dispose();
                    }
                    finally
                    {
                        if (Interlocked.Exchange(ref _isCerrado, 1) == 0)
                            dueno.Soltar();
                    }
                }
            }
        }
    }
}
