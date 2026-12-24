using System.Linq;
using System.Net;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Lo que falla en el cierre de una sesión con secretos, y lo que se registra en su nombre fuera de ella, va al log de esa
    // sesión (con ella abierta, tapado; ya liberada, con su tipo y la marca), y lo que sale del cierre hacia quien lo espera
    // (ssh_disconnect y, por él, el SDK, que lo registra; el cierre de native_ssh y, por él, la parada del host) sale sin la
    // excepción de dentro. El fallo se inyecta en la conexión falsa (su Dispose lanza con el secreto en el mensaje): hoy no se
    // conoce un camino real en la biblioteca. También los tres que registran en nombre de una sesión (GestorSesiones.RegistroDe).
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class FalloDelCierreTests
    {
        private const string Secreto = "Wv8Qz-Lk3Rt-9Xp";

        // ssh_disconnect cuyo cierre falla: el error que sale (al SDK, que lo registra entero) no lleva la excepción de dentro ni
        // el secreto, y el fallo queda en el log de la sesión, tapado. Antes salía la original.
        [Fact]
        public async Task Desconectar_ElCierreFalla_LoQueSaleYElLog_SinElSecreto()
        {
            // Arrange
            await using Entorno e = await Entorno.ConectadaAsync(alLiberarConexion: () => throw new InvalidOperationException($"fallo al liberar el transporte con rastro {Secreto}"));

            // Act
            Exception? error = await Record.ExceptionAsync(() => e.Gestor.DesconectarAsync("ana@servidor"));

            // Assert
            using (new AssertionScope())
            {
                _ = error.Should().NotBeNull("precondición: el cierre falla");
                _ = error!.InnerException.Should().BeNull("sin la excepción de dentro");
                _ = error.Should().NotBeAssignableTo<McpException>("al modelo le llega el error genérico del SDK, como antes");
                _ = error.ToString().Should().NotContain(Secreto);
                _ = e.Log().Should().Contain("InvalidOperationException", "precondición: el fallo queda en el log").And.NotContain(Secreto);
            }
        }

        // ssh_disconnect cancelado mientras el cierre sigue, y el cierre falla después: el fallo va al log de la sesión (con ella
        // aún abierta, tapado). Antes lo registraba el log del gestor con la sesión ya liberada, y salía en claro.
        [Fact]
        public async Task DesconectarCancelado_ElCierreFallaDespues_SuLogSinElSecreto()
        {
            // Arrange
            using ManualResetEventSlim enDispose = new(false);
            using ManualResetEventSlim soltarDispose = new(false);
            await using Entorno e = await Entorno.ConectadaAsync(alLiberarConexion: () =>
            {
                enDispose.Set();
                _ = soltarDispose.Wait(Limite);
                throw new InvalidOperationException($"fallo al liberar el transporte con rastro {Secreto}");
            });
            using CancellationTokenSource llamada = new();

            // Act
            Task<SesionCerrada[]> desconexion = Task.Run(() => e.Gestor.DesconectarConLimpiezaAsync(e.Gestor.ParsearDestino("ana@servidor"), llamada.Token));
            _ = enDispose.Wait(Limite).Should().BeTrue("precondición: el cierre llega a liberar la conexión");
            await llamada.CancelAsync();
            Exception? cancelada = await Record.ExceptionAsync(() => desconexion);
            soltarDispose.Set();
            await EsperasPrueba.EsperarHastaAsync(() => e.Log().Contains("InvalidOperationException", StringComparison.Ordinal), Limite);

            // Assert
            using (new AssertionScope())
            {
                _ = cancelada.Should().BeAssignableTo<OperationCanceledException>("precondición: ssh_disconnect se canceló");
                _ = e.Log().Should().NotContain(Secreto);
            }
        }

        // El cierre de native_ssh con el cierre de una sesión que falla: lo que sale de GestorSesiones.DisposeAsync (por stdio,
        // hacia la parada del host, que lo escribe sin pasar por el log si nadie lo atrapa) no lleva la excepción de dentro ni el
        // secreto, y el fallo queda en el log de la sesión, tapado. Antes salía la original.
        [Fact]
        public async Task CierreDelProceso_ElCierreFalla_LoQueSaleYElLog_SinElSecreto()
        {
            // Arrange
            await using Entorno e = await Entorno.ConectadaAsync(alLiberarConexion: () => throw new InvalidOperationException($"fallo al liberar el transporte con rastro {Secreto}"));

            // Act
            Exception? error = await Record.ExceptionAsync(() => e.Gestor.DisposeAsync().AsTask());

            // Assert
            using (new AssertionScope())
            {
                _ = error.Should().NotBeNull("precondición: el cierre falla");
                _ = error!.InnerException.Should().BeNull("sin la excepción de dentro");
                _ = error.ToString().Should().NotContain(Secreto);
                _ = e.Log().Should().Contain("InvalidOperationException", "precondición: el fallo queda en el log").And.NotContain(Secreto);
            }
        }

        // El cierre de native_ssh cuyo cierre de una sesión falla después de su tope (el servidor no responde y, cuando lo hace,
        // falla), con la sesión ya liberada y sin nadie que lo espere: el fallo va al log de la sesión, que falla cerrado. Antes
        // quedaba sin observar y sin registrar.
        [Fact]
        public async Task CierreDelProceso_ElCierreFallaTrasElTope_SuLogSinElSecreto()
        {
            // Arrange
            using ManualResetEventSlim enDispose = new(false);
            using ManualResetEventSlim soltarDispose = new(false);
            RelojManual reloj = new();
            await using Entorno e = await Entorno.ConectadaAsync(alLiberarConexion: () =>
            {
                enDispose.Set();
                _ = soltarDispose.Wait(Limite);
                throw new InvalidOperationException($"fallo al liberar el transporte con rastro {Secreto}");
            }, reloj);

            // Act
            Task cierre = Task.Run(() => e.Gestor.DisposeAsync().AsTask());
            _ = enDispose.Wait(Limite).Should().BeTrue("precondición: el cierre llega a liberar la conexión");
            reloj.Avanzar(GestorSesiones.TopeCierreProceso);
            await cierre.WaitAsync(Limite);
            soltarDispose.Set();
            await EsperasPrueba.EsperarHastaAsync(() => e.Log().Contains("InvalidOperationException", StringComparison.Ordinal), Limite);

            // Assert
            using (new AssertionScope())
            {
                _ = e.Sesion.Secretos.IsLiberado.Should().BeTrue("precondición: el tope liberó la sesión antes del fallo");
                _ = e.Log().Should().NotContain(Secreto);
            }
        }

        // Una petición que espera su turno en la cola (por stdio, detrás de otra llamada) y cuyo turno falla de forma imprevista,
        // con la sesión ya liberada: el error va al log de esa sesión (GestorSesiones.RegistroDe), que falla cerrado.
        [Fact]
        public async Task EsperaDeTurno_ErrorInesperadoTrasLiberar_SuLogSinElSecreto()
        {
            // Arrange
            await using Entorno e = new();
            LlegadaFalsa llegada = new();
            InstantesLlamadas.FijarLlegada(llegada);
            Peticion peticion = e.Gestor.Ejecutar("ana@servidor", "echo hola", TimeSpan.FromSeconds(30));
            e.Sesion.Secretos.Liberar();

            // Act
            llegada.Turno.SetException(new InvalidOperationException($"turno roto con rastro {Secreto}"));
            await EsperasPrueba.EsperarHastaAsync(() => peticion.Finalizacion.IsCompleted, Limite);

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.IsErrorInterno.Should().BeTrue("precondición: terminó por el error inesperado");
                _ = e.Log().Should().Contain("InvalidOperationException", "precondición: el error queda en el log").And.NotContain(Secreto);
            }
        }

        // El fallo interno al terminar una transferencia o una escritura volcada (su catch falla antes de publicar el final), con
        // la sesión ya liberada: va al log de esa sesión, que falla cerrado, y la petición termina con su error.
        [Fact]
        public async Task FalloInternoAlTerminarUnaTransferencia_TrasLiberar_SuLogSinElSecreto()
        {
            // Arrange
            await using Entorno e = new();
            SesionDeLlamada llamada = e.Gestor.Atar("ana@servidor");
            EstadoTransferencia transferencia = new("ssh_upload_file", "/tmp/local.bin", "/srv/remoto.bin", TimeProvider.System);
            Peticion peticion = e.Gestor.RegistrarTransferencia(llamada, transferencia, TimeSpan.FromSeconds(30), Guid.NewGuid());
            e.Sesion.Secretos.Liberar();

            // Act
            e.H.FalloInternoAlTerminar(peticion, new InvalidOperationException($"fallo interno con rastro {Secreto}"), "ssh_upload_file", temporalLocal: null);

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error, "precondición: termina con su error");
                _ = e.Log().Should().Contain("ssh_upload_file", "precondición: el fallo queda en el log").And.NotContain(Secreto);
                _ = transferencia.Resultado.Should().NotContain(Secreto);
                _ = (peticion.Aviso ?? string.Empty).Should().NotContain(Secreto);
            }
        }

        // Lo mismo con la sesión abierta y sin el contexto de ninguna llamada (el final se compone fuera de ella): el texto de
        // la excepción se tapa con los secretos de la sesión de la petición antes de escaparse. El secreto lleva una comilla y
        // un separador de línea: escapado no es ninguna de sus formas, y tapado después ya no se reconocía.
        [Fact]
        public async Task FalloInternoAlTerminarUnaTransferencia_ConLaSesionAbierta_ElResultadoSaleTapado()
        {
            // Arrange
            const string Escapable = "Qx7v\"Wz\u2028n-k9";
            await using Entorno e = new();
            _ = e.Sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Escapable));
            SesionDeLlamada llamada = e.Gestor.Atar("ana@servidor");
            EstadoTransferencia transferencia = new("ssh_download_file", "/tmp/local.bin", "/srv/remoto.bin", TimeProvider.System);
            Peticion peticion = e.Gestor.RegistrarTransferencia(llamada, transferencia, TimeSpan.FromSeconds(30), Guid.NewGuid());

            // Act
            e.H.FalloInternoAlTerminar(peticion, new InvalidOperationException($"fallo interno con {Escapable} y {Secreto}"), "ssh_download_file", temporalLocal: null);

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error, "precondición: termina con su error");
                _ = transferencia.Resultado.Should().Contain("Error interno de native_ssh al terminar la bajada").And.Contain(NativeSsh.Buffers.TapadoSecretos.Marca);
                _ = transferencia.Resultado.Should().NotContain("Qx7v").And.NotContain("n-k9").And.NotContain(Secreto);
            }
        }

        // Una orden que espera su turno en la cola cuando su sesión se cierra deja de esperarlo; si ese turno falla después, su
        // fallo tiene quien lo observe (TareasAbandonadas). Antes quedaba como una excepción de tarea sin observar.
        [Fact]
        public async Task EsperaDeTurno_LaSesionSeCierraYElTurnoFallaDespues_SuFalloSeObserva()
        {
            // Arrange
            await using Entorno e = new();
            LlegadaFalsa llegada = new();
            InvalidOperationException fallo = new("el turno falló después de cerrarse la sesión");
            TaskCompletionSource<string> observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void AlObservar(string que, Exception ex)
            {
                if (ReferenceEquals(ex, fallo) || (ex is AggregateException agregada && agregada.Flatten().InnerExceptions.Any(i => ReferenceEquals(i, fallo))))
                    _ = observado.TrySetResult(que);
            }

            TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
            try
            {
                InstantesLlamadas.FijarLlegada(llegada);
                Peticion peticion = e.Gestor.Ejecutar(e.Gestor.Atar("ana@servidor"), "echo hola", TimeSpan.FromSeconds(30));
                _ = await e.Gestor.DesconectarAsync("ana@servidor");
                await EsperasPrueba.EsperarHastaAsync(() => peticion.Finalizacion.IsCompleted, Limite);

                // Act
                llegada.Turno.SetException(fallo);
                string que = await observado.Task.WaitAsync(Limite);

                // Assert
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Cancelado, "precondición: el cierre la terminó sin enviarla");
                _ = que.Should().NotBeNullOrEmpty();
            }
            finally
            {
                TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
            }
        }

        // Con varias sesiones (el mismo usuario@servidor:puerto con otras claves), cada una con su secreto, y el cierre de cada una
        // en su propia tarea (GestorSesiones, Task.Run): si el de una falla con su secreto en el texto (la espera a sus llamadas en
        // curso lanza en la primera sesión que llega a ella), por ssh_disconnect y al cerrarse native_ssh, el fallo queda en el log
        // una vez, con su EventId (124, CierreDeSesionFallido) y tapado; lo que recibe quien espera el cierre es
        // CierreFallidoException, sin la excepción de dentro ni el secreto; y las tres se cierran, sellan lo que guardan sus
        // peticiones y ponen sus secretos a cero (también las dos cuyo cierre no falló).
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task VariasSesiones_ElCierreDeUnaFalla_SuLogTapadoConElEventId_LoQueSaleSinLaDeDentro_YLasDemasSeCierran(bool isDesconexion)
        {
            // Arrange
            string[] claves = ["/claves/id_a", "/claves/id_b", "/claves/id_c"];
            string[] secretos = ["Rb4Nq-Tz7Wk-Mc2", "Hj6Pv-Xd3Ls-Fe9", "Gu5Ky-Qa8Zr-Vo1"];
            LogConEventos log = new();
            using ProveedorLogsTapado proveedor = new(log);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            ResolutorConClaves resolutor = new();
            FabricaFalsa fabrica = new(comando => new RespuestaFalsa($"eco:{comando}\n", 0));
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, new FabricaLog(proveedor), resolutor);
            HerramientasSsh h = new(gestor, opciones);
            List<(string Clave, SesionShell Sesion, ConexionFalsa Conexion, Peticion Peticion)> abiertas = [];
            int fallos = 0;
            for (int i = 0; i < claves.Length; i++)
            {
                resolutor.Claves = [claves[i]];
                ResultadoComando comando = await h.EjecutarAsync("ana@servidor", "antes", esperarSegundos: 10).ComoComando();
                _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado, comando.Salida);
                DestinoSsh resuelto = gestor.ParsearDestino("ana@servidor");
                SesionShell sesion = gestor.ListarSesiones().Single(s => s.Destino.ClaveSesion == resuelto.ClaveSesion);
                string secreto = secretos[i];
                _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(secreto)).Should().NotBeNull();
                sesion.Secretos.ConsultaPrueba = consulta =>
                {
                    if (consulta == "esperar" && Interlocked.Exchange(ref fallos, 1) == 0)
                        throw new InvalidOperationException($"fallo de prueba en el cierre con rastro {secreto}");
                };
                abiertas.Add((claves[i], sesion, fabrica.Ultima!, gestor.ListarPeticiones().Single(p => p.IdTexto == comando.Id)));
            }

            // Act
            Exception? error = await Record.ExceptionAsync(() => (isDesconexion ? gestor.DesconectarAsync("ana@servidor") : gestor.DisposeAsync().AsTask()).WaitAsync(Limite));

            // Assert
            (EventId Id, LogLevel Nivel, string Texto)[] lineas = log.Lineas();
            (EventId Id, LogLevel Nivel, string Texto)[] delCierre = [.. lineas.Where(l => l.Id.Id == 124)];
            string todo = string.Join("\n---\n", lineas.Select(l => l.Texto));
            using AssertionScope condiciones = new();
            _ = Volatile.Read(ref fallos).Should().Be(1, "precondición: el cierre de una sesión falló");
            _ = error.Should().BeOfType<CierreFallidoException>("el cierre de una sesión falló y el fallo sale después").Which.Message.Should().Contain(nameof(InvalidOperationException));
            _ = error!.InnerException.Should().BeNull("sin la excepción de dentro");
            _ = delCierre.Should().ContainSingle($"el fallo del cierre, una vez y con su EventId; el log:\n{todo}").Which.Nivel.Should().Be(LogLevel.Error);
            _ = delCierre.FirstOrDefault().Texto.Should().Contain(nameof(InvalidOperationException), "la línea lleva el fallo, tapado");
            foreach (string secreto in secretos)
            {
                _ = error.ToString().Should().NotContain(secreto);
                _ = todo.Should().NotContain(secreto, "ninguna línea del log lleva un secreto");
            }

            foreach ((string clave, SesionShell sesion, ConexionFalsa conexion, Peticion peticion) in abiertas)
            {
                _ = conexion.IsDispuesta.Should().BeTrue($"la sesión de {clave} se cerró");
                _ = peticion.Salida.Leer(0, []).IsSellada.Should().BeTrue($"la sesión de {clave} selló lo que guardan sus peticiones");
                _ = sesion.Secretos.IsLiberado.Should().BeTrue($"la sesión de {clave} puso sus secretos a cero");
            }
        }

        // Ningún cierre deja una excepción de tarea sin observar: ni ssh_disconnect cancelado con el cierre que falla después (antes
        // quedaba sin observar el Task.WhenAll de todos los cierres) ni el cierre de native_ssh que falla después de su tope (la
        // tarea que abandona la espera acotada). El fallo sigue en el log de la sesión, una vez. Se cuentan las
        // TaskScheduler.UnobservedTaskException de una CierreFallidoException de este destino tras forzar el recolector.
        [Theory]
        [InlineData("desconexion_cancelada")]
        [InlineData("cierre_tras_el_tope")]
        public async Task ElCierreQueFalla_NoDejaExcepcionesDeTareaSinObservar(string caso)
        {
            // Arrange
            string servidor = $"sinobservar-{caso.Replace('_', '-')}";
            List<string> sinObservar = [];
            void AlNoObservarse(object? origen, UnobservedTaskExceptionEventArgs evento)
            {
                if (evento.Exception.Flatten().InnerExceptions.Any(x => x is CierreFallidoException && x.Message.Contains(servidor, StringComparison.Ordinal)))
                    lock (sinObservar)
                        sinObservar.Add(evento.Exception.ToString());
            }

            TaskScheduler.UnobservedTaskException += AlNoObservarse;
            try
            {
                // Act
                for (int n = 0; n < 3; n++)
                {
                    string log = caso == "desconexion_cancelada" ? await DesconexionCanceladaQueFallaAsync(servidor) : await CierreQueFallaTrasElTopeAsync(servidor);
                    _ = Veces(log, "El cierre de la sesión con").Should().Be(1, $"el fallo, una vez en el log de la sesión: {log}");
                    _ = log.Should().NotContain(Secreto);
                }

                for (int g = 0; g < 6; g++)
                {
                    await Task.Yield();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }

                // Assert
                lock (sinObservar)
                    _ = sinObservar.Should().BeEmpty();
            }
            finally
            {
                TaskScheduler.UnobservedTaskException -= AlNoObservarse;
            }
        }

        private static int Veces(string texto, string buscado)
        {
            int veces = 0;
            for (int i = texto.IndexOf(buscado, StringComparison.Ordinal); i >= 0; i = texto.IndexOf(buscado, i + 1, StringComparison.Ordinal))
                veces++;
            return veces;
        }

        // ssh_disconnect cancelado mientras el cierre sigue, y el cierre falla después; devuelve el log. Sin inlining: al volver no
        // queda ninguna referencia a sus tareas, que el recolector puede finalizar.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static async Task<string> DesconexionCanceladaQueFallaAsync(string servidor)
        {
            using ManualResetEventSlim enDispose = new(false);
            using ManualResetEventSlim soltarDispose = new(false);
            await using Entorno e = await Entorno.ConectadaAsync(alLiberarConexion: () =>
            {
                enDispose.Set();
                _ = soltarDispose.Wait(Limite);
                throw new InvalidOperationException($"fallo al liberar el transporte con rastro {Secreto}");
            }, servidor: servidor);
            using CancellationTokenSource llamada = new();
            Task<SesionCerrada[]> desconexion = Task.Run(() => e.Gestor.DesconectarConLimpiezaAsync(e.Gestor.ParsearDestino(e.Destino), llamada.Token));
            _ = enDispose.Wait(Limite).Should().BeTrue("precondición: el cierre llega a liberar la conexión");
            await llamada.CancelAsync();
            _ = await Record.ExceptionAsync(() => desconexion);
            soltarDispose.Set();
            await EsperasPrueba.EsperarHastaAsync(() => e.Log().Contains("InvalidOperationException", StringComparison.Ordinal) && e.Sesion.Secretos.IsLiberado, Limite);
            return e.Log();
        }

        // El cierre de native_ssh cuyo cierre de una sesión falla después de su tope; devuelve el log. Sin inlining, como arriba.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static async Task<string> CierreQueFallaTrasElTopeAsync(string servidor)
        {
            using ManualResetEventSlim enDispose = new(false);
            using ManualResetEventSlim soltarDispose = new(false);
            RelojManual reloj = new();
            await using Entorno e = await Entorno.ConectadaAsync(alLiberarConexion: () =>
            {
                enDispose.Set();
                _ = soltarDispose.Wait(Limite);
                throw new InvalidOperationException($"fallo al liberar el transporte con rastro {Secreto}");
            }, reloj, servidor);
            Task cierre = Task.Run(() => e.Gestor.DisposeAsync().AsTask());
            _ = enDispose.Wait(Limite).Should().BeTrue("precondición: el cierre llega a liberar la conexión");
            reloj.Avanzar(GestorSesiones.TopeCierreProceso);
            await cierre.WaitAsync(Limite);
            soltarDispose.Set();
            await EsperasPrueba.EsperarHastaAsync(() => e.Log().Contains("InvalidOperationException", StringComparison.Ordinal), Limite);
            return e.Log();
        }

        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(20);

        // Un gestor con el log capturado (por el proveedor que tapa, como en producción) y la sesión de 'ana@servidor' con un
        // secreto; con ConectadaAsync, conectada a una conexión falsa cuyo Dispose hace 'alLiberarConexion'.
        private sealed class Entorno : IAsyncDisposable
        {
            private readonly Captura _captura = new();
            private readonly ProveedorLogsTapado _proveedor;

            public Entorno(IFabricaConexion? fabrica = null, TimeProvider? reloj = null, string servidor = "servidor")
            {
                Destino = $"ana@{servidor}";
                _proveedor = new ProveedorLogsTapado(_captura);
                OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
                Gestor = new GestorSesiones(fabrica ?? new FabricaFalsa(_ => new RespuestaFalsa("ok\n", 0)), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, reloj ?? TimeProvider.System, new FabricaLog(_proveedor));
                H = new HerramientasSsh(Gestor, opciones);
                Sesion = Gestor.ObtenerSesion(Destino);
                _ = Sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            }

            public string Destino { get; }

            public GestorSesiones Gestor { get; }

            public HerramientasSsh H { get; }

            public SesionShell Sesion { get; }

            public static async Task<Entorno> ConectadaAsync(Action alLiberarConexion, TimeProvider? reloj = null, string servidor = "servidor")
            {
                Entorno e = new(new FabricaQueFallaAlLiberar(alLiberarConexion), reloj, servidor);
                _ = await e.Sesion.ObtenerConexionAsync(CancellationToken.None);
                return e;
            }

            public string Log()
            {
                lock (_captura.Lineas)
                    return string.Join("\n---\n", _captura.Lineas);
            }

            public async ValueTask DisposeAsync()
            {
                _ = await Record.ExceptionAsync(() => Gestor.DisposeAsync().AsTask());
                _proveedor.Dispose();
            }
        }

        private sealed class Captura : ILoggerProvider
        {
            public List<string> Lineas { get; } = [];

            public ILogger CreateLogger(string categoryName) => new Registrador(Lineas);

            public void Dispose()
            {
            }

            private sealed class Registrador(List<string> lineas) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lock (lineas)
                        lineas.Add(formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception));
                }
            }
        }

        private sealed class FabricaLog(ILoggerProvider proveedor) : ILoggerFactory
        {
            public void AddProvider(ILoggerProvider provider)
            {
            }

            public ILogger CreateLogger(string categoryName) => proveedor.CreateLogger(categoryName);

            public void Dispose()
            {
            }
        }

        // Resuelve el destino con las claves que diga la prueba en cada momento: el mismo usuario@servidor:puerto con otras
        // claves es otra sesión.
        private sealed class ResolutorConClaves : IResolutorDestino
        {
            public string[] Claves { get; set; } = ["/claves/id_a"];

            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) =>
                DestinoSsh.Resuelto(destino.Usuario, destino.Servidor, destino.Puerto, Claves, alias: null);

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => null;
        }

        // Las líneas del log con su EventId y su nivel, como las escribe el proveedor que tapa.
        private sealed class LogConEventos : ILoggerProvider
        {
            private readonly List<(EventId Id, LogLevel Nivel, string Texto)> _lineas = [];

            public (EventId Id, LogLevel Nivel, string Texto)[] Lineas()
            {
                lock (_lineas)
                    return [.. _lineas];
            }

            public ILogger CreateLogger(string categoryName) => new Registrador(_lineas);

            public void Dispose()
            {
            }

            private sealed class Registrador(List<(EventId Id, LogLevel Nivel, string Texto)> lineas) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lock (lineas)
                        lineas.Add((eventId, logLevel, formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception)));
                }
            }
        }

        // Una conexión que solo se conecta y se libera: su Dispose hace 'alLiberar' (lanzar el fallo).
        private sealed class FabricaQueFallaAlLiberar(Action alLiberar) : IFabricaConexion
        {
            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) => Task.FromResult<IConexionSsh>(new Conexion(alLiberar));

            private sealed class Conexion(Action alLiberar) : IConexionSsh
            {
                public bool IsConectada { get; private set; } = true;

                public IPAddress? DireccionRemota => IPAddress.Loopback;

                public bool IsServidorWindows => false;

                public ICanalShell AbrirShell(bool isSinPerfil) => throw new NotSupportedException();

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) => throw new NotSupportedException();

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) => throw new NotSupportedException();

                public ICanalSftp AbrirSftp() => throw new NotSupportedException();

                public void Dispose()
                {
                    IsConectada = false;
                    alLiberar();
                }
            }
        }

        // La llegada de una llamada por stdio cuya orden tiene que esperar su turno en la cola (Turno, que la prueba resuelve).
        private sealed class LlegadaFalsa : ILlegadaLlamada
        {
            public TaskCompletionSource Turno { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public long Secuencia => 1;

            public long InstanteLectura => 1;

            public void MarcarCambioRegistrado()
            {
            }

            public Task? TurnoEnLaCola() => Turno.Task;

            public void PasoEnLaCola(bool isUltimoPaso, bool isAplazada)
            {
            }

            public void AnotarPeticion(Peticion peticion)
            {
            }
        }
    }
}
