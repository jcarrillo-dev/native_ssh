using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using Renci.SshNet.Common;

namespace NativeSsh.Test.Herramientas.Comun
{
    // El fallo real de la conexión lo decide quien intentó conectar, con lo que pasó en su intento, no con cómo estaba la sesión
    // antes de esperar su turno: una orden de la cola que tiene que reconectar (la conexión cayó mientras esperaba a un
    // ssh_reset_shell en curso, o otra orden la rehízo y volvió a caer) y cuya reconexión falla de verdad mientras un
    // ssh_disconnect cierra la sesión termina con el diagnóstico de ese fallo (el aviso de la clave del host), no con el texto
    // del cierre («se puede repetir»). Y el plazo de la conexión cuenta como fallo real, en la cola y en los canales aparte.
    // Las ventanas se fuerzan con ganchos (la lectura del estado de la conexión, el registro del fallo), sin esperas por tiempo.
    public sealed partial class DescartadaSigueALaCausaTests
    {
        // La conexión estaba viva cuando la cola tomó la orden, que espera a que termine un ssh_reset_shell en
        // curso (su cierre del canal, retenido); la conexión cae mientras tanto, la orden reconecta al seguir y la reconexión
        // falla por la clave del host mientras un ssh_disconnect cierra la sesión.
        [Fact]
        public async Task ReconexionTrasCaerMientrasEsperabaAlReset_ElDisconnectNoTapaElFalloDeLaConexion()
        {
            // Arrange
            Task? desconexion = null;
            TaskCompletionSource leida = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int tomadas = 0;
            OpcionesNativeSsh opciones = _opciones with
            {
                // La segunda orden: lo siguiente que lee el bucle es el estado de la conexión (aún viva); avisa entonces.
                TrasTomarPeticionPrueba = _ =>
                {
                    if (Interlocked.Increment(ref tomadas) == 2)
                        _fabrica.Ultima!.AlConsultarConexion = () => leida.TrySetResult();
                    return Task.CompletedTask;
                }
            };
            FabricaQueFallaTrasDescartar fabrica = new(async () =>
            {
                SesionShell sesion = _gestor.ListarSesiones().Single();
                desconexion = _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino));
                await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada, EsperasPrueba.LimiteShell).ConfigureAwait(false);
            }, new NativeSshException(Suplantacion, new SshConnectionException("Key exchange negotiation failed.")), primeras: _fabrica, cuantasPrimeras: 1);
            await _gestor.DisposeAsync();
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            ResultadoComando primero = await h.EjecutarAsync(Destino, "echo uno", esperarSegundos: 10).ComoComando();
            using ManualResetEventSlim confirmacionCierre = new(false);
            ConexionFalsa conexion = _fabrica.Ultima!;
            CanalFalso canal = conexion.CanalActual!;
            canal.RetenerCierre(confirmacionCierre);
            Task<ResultadoAccion> reinicio = Task.Run(() => h.ReiniciarShell(Destino));
            await EsperasPrueba.EsperarHastaAsync(() => canal.IsDispuesto, EsperasPrueba.LimiteShell);

            // Act
            Task<string> segundo = LlamarAsync(h, "ssh_exec");
            await leida.Task.WaitAsync(EsperasPrueba.LimiteShell);
            conexion.Caer();
            confirmacionCierre.Set();
            _ = await reinicio.WaitAsync(EsperasPrueba.LimiteShell);
            string texto = await segundo.WaitAsync(EsperasPrueba.LimiteShell);
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.Completado, "precondición: la sesión se conectó");
            _ = fabrica.Llamadas.Should().Be(2, "precondición: la segunda orden reconectó");
            _ = texto.Should().Contain("Posible suplantación: no se ha conectado. Díselo al usuario", "la reconexión de esta orden falló por la clave del host")
                .And.NotContain("La sesión se cerró antes de enviar el comando");
        }

        // La conexión ya había caído cuando la cola tomó la orden, que espera al reset; mientras tanto un canal aparte
        // (una lectura) la rehace y la nueva cae en cuanto se cuenta. La orden tiene que reconectar ella misma y su reconexión
        // falla por la clave del host mientras un ssh_disconnect cierra la sesión: que otro conectara entre medias no cambia de
        // quién es el fallo.
        [Fact]
        public async Task OtroCanalConectaYCaeMientrasLaOrdenEspera_ElDisconnectNoTapaElFalloDeSuReconexion()
        {
            // Arrange
            Task? desconexion = null;
            TaskCompletionSource leida = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int tomadas = 0;
            OpcionesNativeSsh opciones = _opciones with
            {
                TrasTomarPeticionPrueba = _ =>
                {
                    if (Interlocked.Increment(ref tomadas) == 2)
                        _fabrica.Ultima!.AlConsultarConexion = () => leida.TrySetResult();
                    return Task.CompletedTask;
                }
            };
            FabricaQueFallaTrasDescartar fabrica = new(async () =>
            {
                SesionShell sesion = _gestor.ListarSesiones().Single();
                desconexion = _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino));
                await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada, EsperasPrueba.LimiteShell).ConfigureAwait(false);
            }, new NativeSshException(Suplantacion, new SshConnectionException("Key exchange negotiation failed.")), primeras: _fabrica, cuantasPrimeras: 2);
            await _gestor.DisposeAsync();
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            ResultadoComando primero = await h.EjecutarAsync(Destino, "echo uno", esperarSegundos: 10).ComoComando();
            using ManualResetEventSlim confirmacionCierre = new(false);
            ConexionFalsa conexion = _fabrica.Ultima!;
            CanalFalso canal = conexion.CanalActual!;
            canal.RetenerCierre(confirmacionCierre);
            Task<ResultadoAccion> reinicio = Task.Run(() => h.ReiniciarShell(Destino));
            await EsperasPrueba.EsperarHastaAsync(() => canal.IsDispuesto, EsperasPrueba.LimiteShell);
            conexion.Caer();

            // Act
            Task<string> segundo = LlamarAsync(h, "ssh_exec");
            await leida.Task.WaitAsync(EsperasPrueba.LimiteShell);
            _fabrica.AlContarConexion = () => _fabrica.Ultima!.Caer();
            SesionDeLlamada lectura = _gestor.Atar(_gestor.Entrar(Destino));
            _ = await Record.ExceptionAsync(() => lectura.Sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None));
            int conexionesDelCanal = _fabrica.Conexiones;
            confirmacionCierre.Set();
            _ = await reinicio.WaitAsync(EsperasPrueba.LimiteShell);
            string texto = await segundo.WaitAsync(EsperasPrueba.LimiteShell);
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.Completado, "precondición: la sesión se conectó");
            _ = conexionesDelCanal.Should().Be(2, "precondición: el canal aparte rehízo la conexión mientras la orden esperaba");
            _ = fabrica.Llamadas.Should().Be(3, "precondición: la orden reconectó ella misma después");
            _ = texto.Should().Contain("Posible suplantación: no se ha conectado. Díselo al usuario", "la reconexión de esta orden falló por la clave del host")
                .And.NotContain("La sesión se cerró antes de enviar el comando");
        }

        // El plazo de la conexión vence y, ya decidido el plazo (al registrar el fallo, EventId 15), un ssh_disconnect cierra la
        // sesión antes de que el error llegue a quien la pidió: el error es el del plazo, no el de la sesión descartada ni el de la
        // cerrada durante la operación. En la cola del shell, en un canal exec y en sftp.
        [Theory]
        [InlineData("ssh_exec")]
        [InlineData("canal")]
        [InlineData("sftp")]
        public async Task PlazoDeLaConexionVenceYElCorteLlegaDespues_ElErrorEsElDelPlazo(string via)
        {
            // Arrange
            Task? desconexion = null;
            bool isCerradaEnElGancho = false;
            FabricaLogsConGancho logs = new(15, () =>
            {
                SesionShell sesion = _gestor.ListarSesiones().Single();
                desconexion = _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino));
                // Cerrada y con su token cancelado: el sftp mira además el token de la operación, que lleva el del cierre.
                isCerradaEnElGancho = SpinWait.SpinUntil(() => sesion.IsCerrada && sesion.TokenCierre.IsCancellationRequested, EsperasPrueba.LimiteShell);
            });
            // El plazo propio de la conexión (no la cancelación de quien la pidió): una OperationCanceledException sin su token.
            FabricaQueFallaTrasDescartar fabrica = new(() => Task.CompletedTask, new OperationCanceledException());
            await _gestor.DisposeAsync();
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, logs);

            // Act
            string texto;
            if (via == "ssh_exec")
                texto = await LlamarAsync(new HerramientasSsh(_gestor, _opciones), "ssh_exec");
            else
            {
                SesionDeLlamada llamada = _gestor.Atar(_gestor.Entrar(Destino));
                Exception? error = via == "canal"
                    ? await Record.ExceptionAsync(() => llamada.Sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None))
                    : await Record.ExceptionAsync(() => llamada.Sesion.UsarSftpAsync(null, _ => 0, CancellationToken.None));
                texto = error?.Message ?? "SIN ERROR";
            }

            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = isCerradaEnElGancho.Should().BeTrue("precondición: la sesión se cerraba ya decidido el plazo");
            _ = texto.Should().Contain("Tiempo agotado conectando a ana@uno:22", "la conexión venció su plazo antes del corte")
                .And.NotContain(FraseDescartada)
                .And.NotContain("se cerró (ssh_disconnect)");
        }

        // Qué cuenta como fallo real de la conexión con la sesión cerrándose (la cola lo decide con la marca; los canales exec en
        // su conexión y el sftp, con este predicado): el del propio intento de conexión, marcado por quien lo hizo, y el rechazo de
        // solo lectura de la conexión, que es una decisión tomada. Una excepción de native_ssh con una causa dentro pero sin la marca
        // (lo que falla en el canal o en la operación mientras el cierre lo corta) no lo es: sale como cerrada o descartada.
        [Fact]
        public void FalloRealDeLaConexion_LoDecideLaMarcaNoLaCausaDentro()
        {
            // Arrange
            NativeSshException marcado = new("Tiempo agotado conectando a ana@uno:22 (15 s).") { IsFalloAlConectar = true };
            NativeSshException soloLectura = new("La conexión va a un destino de solo lectura.", new ConexionSoloLecturaException(false));
            NativeSshException conCausaSinMarca = new("Error del canal sftp.", new IOException("Channel was closed."));

            // Act y Assert
            using AssertionScope condiciones = new();
            _ = SesionShell.IsFalloRealDeLaConexion(marcado).Should().BeTrue();
            _ = SesionShell.IsFalloRealDeLaConexion(soloLectura).Should().BeTrue();
            _ = SesionShell.IsFalloRealDeLaConexion(conCausaSinMarca).Should().BeFalse("una causa dentro no dice que fallara la conexión");
            _ = SesionShell.IsFalloRealDeLaConexion(new NativeSshException("La sesión con ana@uno:22 está cerrada.")).Should().BeFalse();
            _ = SesionShell.IsFalloRealDeLaConexion(new OperationCanceledException()).Should().BeFalse();
        }

        // Los registros de las sesiones: el del EventId 'evento' hace lo que le dan, una vez, en el flujo de quien lo registra.
        private sealed class FabricaLogsConGancho(int evento, Action gancho) : ILoggerFactory
        {
            private readonly int _evento = evento;
            private Action? _gancho = gancho;

            public ILogger CreateLogger(string categoryName) => new Registro(this);

            public void AddProvider(ILoggerProvider provider)
            {
            }

            public void Dispose()
            {
            }

            private sealed class Registro(FabricaLogsConGancho fabrica) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    if (eventId.Id == fabrica._evento)
                        Interlocked.Exchange(ref fabrica._gancho, null)?.Invoke();
                }
            }
        }
    }
}
