using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Herramientas
{
    // Una orden de una herramienta que ya llegó al shell y acaba por su propia causa (otro shell leía de su terminal y se perdió el
    // de la sesión, o un error interno) a la vez que vence el plazo de la herramienta o quien llama la cancela: el error dice esa
    // causa, no solo que venció el plazo o que se canceló. Un plazo o una cancelación que paran la orden terminan en TiempoAgotado o
    // en Cancelado: con cualquier otro final no la pararon ellos. Las cuatro órdenes por el shell que pasan por
    // EjecutarHerramientaAsync: la lectura de ssh_replace_file_content y, de ssh_set_cwd, la validación, la fijación y la vuelta a
    // $HOME. La coincidencia se fuerza con un gancho entre que la orden acaba y que la sesión publica su final, sin esperas por
    // tiempo. Lo mismo si la orden no llegó a enviarse porque un ssh_disconnect descartó su sesión: el error dice eso.
    public sealed class FinalPropioConPlazoOCancelacionTests
    {
        private const string Destino = "ana@127.0.0.1";
        private const string FalloInterno = "fallo puesto por la prueba";

        // El aviso que la sesión registra al ver que la última línea de la orden la ejecutó otro shell, justo antes de publicar el
        // final de la petición (Registro.ShellAnidadoDetectado).
        private const int EventoShellAnidado = 63;

        [Theory]
        [InlineData("lectura_replace", "shell_perdido", "plazo")]
        [InlineData("lectura_replace", "shell_perdido", "cancelacion")]
        [InlineData("lectura_replace", "error", "plazo")]
        [InlineData("lectura_replace", "error", "cancelacion")]
        [InlineData("validacion", "shell_perdido", "plazo")]
        [InlineData("validacion", "shell_perdido", "cancelacion")]
        [InlineData("validacion", "error", "plazo")]
        [InlineData("validacion", "error", "cancelacion")]
        [InlineData("fijacion", "shell_perdido", "plazo")]
        [InlineData("fijacion", "shell_perdido", "cancelacion")]
        [InlineData("fijacion", "error", "plazo")]
        [InlineData("fijacion", "error", "cancelacion")]
        [InlineData("vuelta_home", "shell_perdido", "plazo")]
        [InlineData("vuelta_home", "shell_perdido", "cancelacion")]
        [InlineData("vuelta_home", "error", "plazo")]
        [InlineData("vuelta_home", "error", "cancelacion")]
        public async Task OrdenEnviadaQueAcabaPorSuPropiaCausa_ConPlazoOCancelacionALaVez_ElErrorDiceLaCausa(string orden, string causa, string interrupcion)
        {
            // Arrange
            TaskCompletionSource acabada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using FabricaLogsConGancho logs = new(EventoShellAnidado, () =>
            {
                _ = acabada.TrySetResult();
                _ = soltar.Task.Wait(EsperasPrueba.LimiteShell);
                if (causa == "error")
                    throw new InvalidOperationException(FalloInterno);
            });
            FabricaFalsa fabrica = new(comando => Responder(comando, orden));
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            RegistroPeticiones registro = new(opciones, TimeProvider.System);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), registro, opciones, TimeProvider.System, logs);
            // La espera de la herramienta, con un reloj manual: vence cuando la prueba lo avanza. 1 h de plazo: el de la petición en
            // la sesión (reloj real) no vence durante la prueba.
            RelojManual reloj = new();
            HerramientasSsh herramientas = new(gestor, opciones) { TimeoutForzado = TimeSpan.FromHours(1), RelojPlazosPrueba = reloj };
            using CancellationTokenSource cancelacion = new();

            // Act
            Task accion = orden == "lectura_replace"
                ? herramientas.ReemplazarContenidoArchivoAsync(Destino, "/srv/a.txt", "viejo", "nuevo", cancellationToken: cancelacion.Token)
                : herramientas.FijarDirectorioAsync(Destino, orden == "vuelta_home" ? string.Empty : "/srv/app", cancelacion.Token);
            await acabada.Task.WaitAsync(EsperasPrueba.LimiteShell);
            if (interrupcion == "cancelacion")
                cancelacion.Cancel();
            await EsperasPrueba.EsperarHastaAsync(
                () =>
                {
                    if (interrupcion == "plazo")
                        reloj.Avanzar(TimeSpan.FromHours(2));
                    return registro.ListarRecientes().Any(static p => p.IsCancelacionSolicitada);
                },
                EsperasPrueba.LimiteShell);
            soltar.SetResult();
            Exception? error = await Record.ExceptionAsync(() => accion.WaitAsync(EsperasPrueba.LimiteShell));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>("la orden acabó por su propia causa, no por el plazo ni por la cancelación");
            _ = error!.Message.Should().Contain(causa == "error" ? $"Error interno: {FalloInterno}" : "no la ejecutó el shell de la sesión de ssh_exec sino otro shell")
                .And.Contain($"(estado: {(causa == "error" ? "Error" : "ShellPerdido")}; petición ")
                .And.Contain(orden == "lectura_replace" ? "No se ha modificado '/srv/a.txt'." : "El directorio de trabajo sigue siendo $HOME (~).", "la consecuencia no se pierde")
                .And.NotContain("La operación no terminó")
                .And.NotContain("Se canceló la operación");
        }

        // Una orden que acaba bien a la vez: con el plazo de la herramienta vale su resultado, y con la cancelación de quien llama
        // la respuesta sigue siendo la cancelación. La coincidencia se fuerza en el reloj de la sesión, que la petición lee al
        // publicar su final: con el código puesto y el estado aún sin cambiar, vence el plazo o se cancela.
        [Theory]
        [InlineData("plazo")]
        [InlineData("cancelacion")]
        public async Task OrdenQueAcabaBien_ConPlazoOCancelacionALaVez_ValeSuResultadoSalvoSiSeCancela(string interrupcion)
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            RegistroPeticiones registro = new(opciones, TimeProvider.System);
            RelojManual espera = new();
            using CancellationTokenSource cancelacion = new();
            int interrumpidas = 0;
            RelojConGancho reloj = new(() =>
            {
                if (!registro.ListarRecientes().Any(static p => p is { Comando: ConexionFalsa.ComandoFijacion, Estado: EstadoPeticionEnum.Ejecutando, CodigoSalida: 0 }) || Interlocked.Exchange(ref interrumpidas, 1) != 0)
                    return;
                if (interrupcion == "plazo")
                    espera.Avanzar(TimeSpan.FromHours(2));
                else
                    cancelacion.Cancel();
            });
            await using GestorSesiones gestor = new(new FabricaFalsa(static _ => new RespuestaFalsa(string.Empty)), new LimitadorConexiones(opciones, TimeProvider.System), registro, opciones, reloj, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones) { TimeoutForzado = TimeSpan.FromHours(1), RelojPlazosPrueba = espera };

            // Act
            Task accion = herramientas.FijarDirectorioAsync(Destino, string.Empty, cancelacion.Token);
            Exception? error = await Record.ExceptionAsync(() => accion.WaitAsync(EsperasPrueba.LimiteShell));

            // Assert
            using AssertionScope condiciones = new();
            _ = interrumpidas.Should().Be(1, "la orden acabó con la interrupción a la vez");
            _ = registro.ListarRecientes().Should().ContainSingle(static p => p.Comando == ConexionFalsa.ComandoFijacion).Which.Estado.Should().Be(EstadoPeticionEnum.Completado);
            if (interrupcion == "plazo")
                _ = error.Should().BeNull("la orden acabó bien, y su resultado vale aunque el plazo venciera a la vez");
            else
                _ = error.Should().BeAssignableTo<OperationCanceledException>("quien llamó ya no la espera").Which.Message.Should().StartWith("Se canceló la operación (petición ");
        }

        // Un ssh_disconnect descarta la sesión de la llamada mientras aún se conecta, a la vez que vence el plazo de la herramienta o que
        // quien llama la cancela: el error dice que se descartó sin enviar nada y que se puede repetir, no que venció el plazo o que se
        // canceló. La coincidencia se fuerza en el reloj de la sesión, como en la de arriba.
        [Theory]
        [InlineData("ssh_set_cwd", "plazo")]
        [InlineData("ssh_set_cwd", "cancelacion")]
        [InlineData("ssh_replace_file_content", "plazo")]
        [InlineData("ssh_replace_file_content", "cancelacion")]
        public async Task SesionDescartadaAlConectarse_ConPlazoOCancelacionALaVez_ElErrorDiceQueSeDescarto(string herramienta, string interrupcion)
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            RegistroPeticiones registro = new(opciones, TimeProvider.System);
            RelojManual espera = new();
            using CancellationTokenSource cancelacion = new();
            int interrumpidas = 0;
            RelojConGancho reloj = new(() =>
            {
                if (!registro.ListarRecientes().Any(static p => p.IsTerminadaPorDescarte) || Interlocked.Exchange(ref interrumpidas, 1) != 0)
                    return;
                if (interrupcion == "plazo")
                    espera.Avanzar(TimeSpan.FromHours(2));
                else
                    cancelacion.Cancel();
            });
            FabricaQueNoConecta fabrica = new();
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), registro, opciones, reloj, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones) { TimeoutForzado = TimeSpan.FromHours(1), RelojPlazosPrueba = espera };

            // Act
            Task accion = herramienta == "ssh_set_cwd"
                ? herramientas.FijarDirectorioAsync(Destino, "/srv/app", cancelacion.Token)
                : herramientas.ReemplazarContenidoArchivoAsync(Destino, "/srv/a.txt", "viejo", "nuevo", cancellationToken: cancelacion.Token);
            await fabrica.Conectando.WaitAsync(EsperasPrueba.LimiteShell);
            _ = await gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino(Destino)).WaitAsync(EsperasPrueba.LimiteShell);
            Exception? error = await Record.ExceptionAsync(() => accion.WaitAsync(EsperasPrueba.LimiteShell));

            // Assert
            using AssertionScope condiciones = new();
            _ = interrumpidas.Should().Be(1, "la petición terminó por el descarte con la interrupción a la vez");
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be($"No se ha hecho: un ssh_disconnect de {Destino}:22 descartó la sesión de esta llamada antes de que terminara de conectarse, así que no se ha enviado nada. Repite la llamada si aún la quieres: irá a una conexión nueva, en $HOME.");
        }

        // La orden que se mira acaba con su última línea ejecutada por otro shell; la validación que va delante de la fijación
        // resuelve el directorio, y lo demás termina bien.
        private static RespuestaFalsa Responder(string comando, string orden)
        {
            const string MarcaValidacion = "__NS_CWD_%s__ %s\\n' ";
            int marca = comando.IndexOf(MarcaValidacion, StringComparison.Ordinal);
            bool isBuscada = orden switch
            {
                "lectura_replace" => comando.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal),
                "validacion" => marca >= 0,
                _ => comando == ConexionFalsa.ComandoFijacion
            };
            return isBuscada ? new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.TerminaEnShellAnidado)
                : marca >= 0 ? new RespuestaFalsa($"__NS_CWD_{comando.Substring(marca + MarcaValidacion.Length, 32)}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes("/srv/app"))}\n")
                : new RespuestaFalsa(string.Empty);
        }

        // Una conexión que no termina hasta que se cancela.
        private sealed class FabricaQueNoConecta : IFabricaConexion
        {
            private readonly TaskCompletionSource _conectando = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task Conectando => _conectando.Task;

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken)
            {
                _ = _conectando.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("La conexión de la prueba no termina: solo se cancela.");
            }
        }

        // El reloj del sistema, que antes de dar la hora hace lo que le dan, en el flujo de quien la pide.
        private sealed class RelojConGancho(Action gancho) : TimeProvider
        {
            public override long GetTimestamp()
            {
                gancho();
                return base.GetTimestamp();
            }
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
