using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;
using Renci.SshNet.Common;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // El fallo real de la conexión (la clave del host, el plazo, el rechazo de solo lectura) que un trabajador de una
    // transferencia ya tuvo conserva su diagnóstico aunque un ssh_disconnect cierre la sesión justo después: el final es ese
    // fallo y no «se cerró (ssh_disconnect)», en la subida, la bajada y la escritura de un contenido volcado, por sftp y por
    // exec. Antes, el reparto miraba la cancelación antes que los errores ya recogidos, y la espera de la operación sftp salía
    // por la cancelación con la comprobación de la escritura (la del trozo siguiente) ya decidida dentro.
    // Cómo se coloca, sin esperas por tiempo: la conexión cae antes del reparto; por exec, la reconexión del primer trabajador
    // falla y la del segundo se queda esperando hasta que el ssh_disconnect la cancela; por sftp, el primer canal falla al
    // reconectar y el ssh_disconnect llega en TrasAbrirseElPrimero, antes de que el reparto mire nada. El rechazo de solo
    // lectura se decide con la sesión ya cerrándose (el ssh_disconnect, al leer la dirección de la conexión para comprobarlo).
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed partial class FalloRealEnLaTransferenciaTests : IAsyncLifetime
    {
        private const int Trozo = 64 * 1024;
        private const string Destino = "ana@127.0.0.1";
        private const string SeCerro = "se cerró (ssh_disconnect)";
        private static readonly TimeSpan Limite = EsperasPrueba.LimiteShell;
        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);
        private static readonly string Suplantacion = FabricaConexionSsh.DescribirRechazo(DestinoSsh.Resuelto("ana", "127.0.0.1", DestinoSsh.PuertoPorDefecto, identidades: null, alias: null), ResultadoHostEnum.ClaveDistinta, "ssh-ed25519", "AAAAhuellaFalloReal", ["/prueba/known_hosts"]);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_falloreal_{Guid.NewGuid():N}")).FullName;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        // La reconexión de un trabajador falla de verdad (la clave del host o el plazo) y, ya decidido ese fallo, un
        // ssh_disconnect cierra la sesión antes de que el reparto mire a sus trabajadores.
        [Theory]
        [InlineData("subida", true, "clave")]
        [InlineData("subida", false, "clave")]
        [InlineData("bajada", true, "clave")]
        [InlineData("bajada", false, "clave")]
        [InlineData("volcado", true, "clave")]
        [InlineData("volcado", false, "clave")]
        [InlineData("subida", true, "plazo")]
        [InlineData("subida", false, "plazo")]
        [InlineData("bajada", true, "plazo")]
        [InlineData("bajada", false, "plazo")]
        [InlineData("volcado", true, "plazo")]
        [InlineData("volcado", false, "plazo")]
        public async Task ReconexionQueFallaYDisconnectDespues_ElFinalEsElFalloDeLaConexion(string herramienta, bool isSftp, string causa)
        {
            // Arrange
            Escenario e = new(_directorio, $"{herramienta}_{(isSftp ? "sftp" : "exec")}_{causa}", canales: 2);
            // El plazo propio de la conexión (no la cancelación de quien la pidió) es una OperationCanceledException sin su token.
            Exception fallo = causa == "clave"
                ? new NativeSshException(Suplantacion, new SshConnectionException("Key exchange negotiation failed."))
                : new OperationCanceledException();
            string esperado = causa == "clave" ? "Posible suplantación: no se ha conectado. Díselo al usuario" : "Tiempo agotado conectando a ana@127.0.0.1:22";
            e.Fabrica = new FabricaQueCae(e.Datos, isConSftp: isSftp, isCaeTrasPreparar: isSftp, async (n, token) =>
            {
                if (n == 2)
                    throw fallo;

                // Por exec, el segundo trabajador se queda en su reconexión hasta que el ssh_disconnect la cancela.
                await e.DesconectarAsync().ConfigureAwait(false);
                await Task.Delay(Limite, token).ConfigureAwait(false);
                throw new InvalidOperationException("inalcanzable");
            });
            HerramientasSsh h = e.Herramientas(trasAbrirseElPrimero: async () =>
            {
                if (isSftp)
                    await e.DesconectarAsync().ConfigureAwait(false);
                else
                    e.Fabrica.Primera!.Caer();
            });

            // Act
            string texto = await EjecutarAsync(h, e, herramienta);
            await e.EsperarDesconexionAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = e.Fabrica.Conexiones.Should().Be(isSftp ? 2 : 3, "precondición: la conexión cayó antes del reparto y los trabajadores reconectaron");
            _ = e.IsCerradaEnLaVentana.Should().BeTrue("precondición: el ssh_disconnect cerró la sesión con el fallo ya decidido");
            _ = texto.Should().Contain(esperado, "la reconexión de un trabajador falló de verdad antes del cierre").And.NotContain(SeCerro);
        }

        // El rechazo de solo lectura de la conexión (ssh_set_readonly a mitad de la transferencia) que un trabajador ya tuvo:
        // por sftp, el primer canal al reconectar; por exec, el trabajador antes de su trozo. Tampoco invita a reanudar.
        [Theory]
        [InlineData("subida", true)]
        [InlineData("subida", false)]
        [InlineData("volcado", true)]
        [InlineData("volcado", false)]
        public async Task RechazoDeSoloLecturaYDisconnect_ElFinalEsElRechazo(string herramienta, bool isSftp)
        {
            // Arrange
            Escenario e = new(_directorio, $"ro_{herramienta}_{(isSftp ? "sftp" : "exec")}", canales: 1);
            e.Fabrica = new FabricaQueCae(e.Datos, isConSftp: isSftp, isCaeTrasPreparar: isSftp, async (n, token) =>
            {
                await e.ActivarSoloLecturaAsync().ConfigureAwait(false);
                return new ConexionViva(e);
            });
            e.AlLeerDireccionConSoloLectura = e.DesconectarYEsperar;
            HerramientasSsh h = e.Herramientas(trasAbrirseElPrimero: async () =>
            {
                if (!isSftp)
                    await e.ActivarSoloLecturaAsync().ConfigureAwait(false);
            });

            // Act
            string texto = await EjecutarAsync(h, e, herramienta);
            await e.EsperarDesconexionAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = e.IsCerradaEnLaVentana.Should().BeTrue("precondición: el ssh_disconnect cerró la sesión mientras se comprobaba la conexión");
            _ = texto.Should().Contain("se detuvo a medias sin colocar nada", "la conexión va a un destino de solo lectura").And.NotContain(SeCerro).And.NotContain("para reanudar");
        }

        // Por sftp, el trabajador comprueba la escritura antes de cada trozo dentro de la operación del canal (en su hilo): si el
        // ssh_disconnect llega con ese rechazo de solo lectura ya decidido allí, la espera de la operación no sale por la
        // cancelación con el «se cerró».
        [Fact]
        public async Task RechazoDeSoloLecturaDentroDeLaOperacionSftpYDisconnect_ElFinalEsElRechazo()
        {
            // Arrange
            Escenario e = new(_directorio, "ro_operacion", canales: 1);
            bool isSftpAbierto = false;
            e.Fabrica = new FabricaQueCae(e.Datos, isConSftp: true, isCaeTrasPreparar: false, (_, _) => throw new InvalidOperationException("no reconecta"))
            {
                AlAbrirSftp = () =>
                {
                    e.ActivarSoloLecturaAsync().GetAwaiter().GetResult();
                    isSftpAbierto = true;
                }
            };
            e.AlLeerDireccionConSoloLectura = e.DesconectarYEsperar;
            HerramientasSsh h = e.Herramientas(trasAbrirseElPrimero: null);

            // Act
            string texto = await EjecutarAsync(h, e, "subida");
            await e.EsperarDesconexionAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = isSftpAbierto.Should().BeTrue("precondición: la operación sftp empezó");
            _ = e.Fabrica.Conexiones.Should().Be(1, "precondición: la conexión no cayó");
            _ = e.IsCerradaEnLaVentana.Should().BeTrue("precondición: el ssh_disconnect cerró la sesión mientras se comprobaba la conexión");
            _ = texto.Should().Contain("se detuvo a medias sin colocar nada").And.NotContain(SeCerro).And.NotContain("para reanudar");
        }

        // El rechazo de solo lectura dentro de la operación sftp sin ssh_disconnect (ssh_set_readonly a mitad de la subida): el
        // final es el rechazo, y la comprobación anotada para UsarSftpAsync no queda como una tarea fallida sin observar (nadie la
        // espera si la espera de la operación no sale por la cancelación).
        [Fact]
        public async Task RechazoDeSoloLecturaDentroDeLaOperacionSftpSinDisconnect_NoDejaTareasSinObservar()
        {
            // Arrange
            Escenario e = new(_directorio, "ro_operacion_sin_corte", canales: 1);
            e.Fabrica = new FabricaQueCae(e.Datos, isConSftp: true, isCaeTrasPreparar: false, (_, _) => throw new InvalidOperationException("no reconecta"))
            {
                AlAbrirSftp = () => e.ActivarSoloLecturaAsync().GetAwaiter().GetResult()
            };
            HerramientasSsh h = e.Herramientas(trasAbrirseElPrimero: null);
            ConcurrentBag<Exception> sinObservar = [];
            void AlNoObservar(object? _, UnobservedTaskExceptionEventArgs a)
            {
                if (a.Exception.Flatten().InnerExceptions.Any(static i => i.InnerException is ConexionSoloLecturaException))
                {
                    sinObservar.Add(a.Exception);
                    a.SetObserved();
                }
            }

            TaskScheduler.UnobservedTaskException += AlNoObservar;
            try
            {
                // Act
                string texto = await EjecutarConGcAsync(h, e);
                await e.EsperarDesconexionAsync();
                _ = await Record.ExceptionAsync(() => EsperasPrueba.EsperarHastaAsync(() =>
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    return !sinObservar.IsEmpty;
                }, TimeSpan.FromSeconds(3)));

                // Assert
                _ = texto.Should().Contain("se detuvo a medias sin colocar nada", "precondición: el rechazo de solo lectura dio el final");
                _ = sinObservar.Should().BeEmpty("la comprobación de la escritura no deja una tarea fallida sin observar");
            }
            finally
            {
                TaskScheduler.UnobservedTaskException -= AlNoObservar;
            }
        }

        // La subida en un método aparte, para que nada de ella siga vivo en este marco cuando se recoge la memoria.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static Task<string> EjecutarConGcAsync(HerramientasSsh h, Escenario e) => EjecutarAsync(h, e, "subida");

        // El texto del servidor sftp que cita el error de un trozo acaba en su frase: entre él y lo que sigue de native_ssh va
        // un punto (antes: «…de un trozo: Permission denied Lo subido se conserva…»).
        [Theory]
        [InlineData("subida", "Permission denied. Lo subido se conserva")]
        [InlineData("volcado", "Permission denied. No se ha modificado")]
        public async Task ErrorSftpDeUnTrozo_AcabaEnSuFraseAntesDeLoQueSigue(string herramienta, string esperado)
        {
            // Arrange
            Escenario e = new(_directorio, $"punto_{herramienta}", canales: 1);
            e.Fabrica = new FabricaQueCae(e.Datos, isConSftp: true, isCaeTrasPreparar: false, (_, _) => throw new InvalidOperationException("no reconecta"))
            {
                NuevoCanal = static () => new CanalSftpQueFalla()
            };
            HerramientasSsh h = e.Herramientas(trasAbrirseElPrimero: null);

            // Act
            string texto = await EjecutarAsync(h, e, herramienta);
            await e.EsperarDesconexionAsync();

            // Assert
            _ = texto.Should().Contain(esperado);
        }

        // Cortada por ssh_disconnect, una subida o una bajada (su ruta ya es absoluta, y su final dice cómo reanudar con ella) no
        // aconseja rutas absolutas ni fijar el directorio: dice que la sesión se cerró durante la transferencia, por sftp y por
        // exec.
        [Theory]
        [InlineData("subida", true)]
        [InlineData("subida", false)]
        [InlineData("bajada", true)]
        [InlineData("bajada", false)]
        public async Task CortadaPorDisconnect_DiceQueSeCerroDuranteLaTransferencia(string herramienta, bool isSftp)
        {
            // Arrange
            Escenario e = new(_directorio, $"corte_{herramienta}_{(isSftp ? "sftp" : "exec")}", canales: 1);
            e.Fabrica = new FabricaQueCae(e.Datos, isConSftp: isSftp, isCaeTrasPreparar: false, (_, _) => throw new InvalidOperationException("no reconecta"))
            {
                NuevoCanal = static () => new CanalSftpQueEspera()
            };
            HerramientasSsh h = e.Herramientas(trasAbrirseElPrimero: e.DesconectarAsync);

            // Act
            string texto = await EjecutarAsync(h, e, herramienta);
            await e.EsperarDesconexionAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = e.IsCerradaEnLaVentana.Should().BeTrue("precondición: el ssh_disconnect cerró la sesión durante la transferencia");
            _ = texto.Should().Contain("se cerró (ssh_disconnect) durante la transferencia").And.NotContain("usa rutas absolutas").And.NotContain("fíjalo antes con ssh_set_cwd");
        }

        // Por exec, con un trozo en curso cuando ssh_disconnect cierra la sesión: su canal falla por el cierre con el texto de una
        // operación (SesionShell.MensajeCerradaDuranteLaOperacion, que aconseja fijar el directorio o usar rutas absolutas), y el
        // final de la transferencia lo cambia por el de una transferencia (CortadaPorElCierre): su ruta ya es absoluta. En la
        // prueba de arriba, por exec, el corte llega antes de abrir el canal del trozo y el texto sale por otro camino.
        [Theory]
        [InlineData("subida")]
        [InlineData("bajada")]
        public async Task CortadaPorDisconnectConUnTrozoPorExecEnCurso_DiceQueSeCerroDuranteLaTransferencia(string herramienta)
        {
            // Arrange
            Escenario e = new(_directorio, $"corte_trozo_{herramienta}", canales: 1);
            TaskCompletionSource enCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            e.Fabrica = new FabricaQueCae(e.Datos, isConSftp: false, isCaeTrasPreparar: false, (_, _) => throw new InvalidOperationException("no reconecta"))
            {
                EsperaEnElTrozo = async token =>
                {
                    _ = enCurso.TrySetResult();
                    await Task.Delay(Limite, token).ConfigureAwait(false);
                }
            };
            HerramientasSsh h = e.Herramientas(trasAbrirseElPrimero: null);

            // Act
            Task<string> texto = EjecutarAsync(h, e, herramienta);
            await enCurso.Task.WaitAsync(Limite);
            await e.DesconectarAsync();
            string final = await texto.WaitAsync(Limite);
            await e.EsperarDesconexionAsync();

            // Assert
            using AssertionScope condiciones = new();
            _ = e.IsCerradaEnLaVentana.Should().BeTrue("precondición: el ssh_disconnect cerró la sesión con el trozo en curso");
            _ = final.Should().Contain("se cerró (ssh_disconnect) durante la transferencia").And.NotContain("durante la operación").And.NotContain("usa rutas absolutas");
        }

        private static async Task<string> EjecutarAsync(HerramientasSsh h, Escenario e, string herramienta)
        {
            if (herramienta == "bajada")
                return (await Record.ExceptionAsync(() => h.BajarArchivoAsync(Destino, "/srv/origen.bin", "destino.bin", esperarSegundos: 30).ComoComando()))?.Message ?? "SIN ERROR";

            if (herramienta == "subida")
            {
                BandejaLocal bandeja = BandejaLocal.Crear(e.Opciones.RutaBandeja, e.Directorio, "ana");
                bandeja.Asegurar();
                File.WriteAllBytes(Path.Combine(e.Opciones.RutaBandeja!, "send", "origen.bin"), e.Datos);
                return (await Record.ExceptionAsync(() => h.SubirArchivoAsync(Destino, "origen.bin", "/srv/destino.bin", overwrite: true, esperarSegundos: 30).ComoComando()))?.Message ?? "SIN ERROR";
            }

            ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(e.Opciones.RutaBandeja, e.Directorio, "ana"), 1024);
            string textoGrande = new('A', e.Datos.Length);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":77,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"{Destino}\",\"ruta\":\"/srv/volcado.txt\",\"contenido\":{JsonSerializer.Serialize(textoGrande)}}}}}}}");
            int longitud = mensaje.Length;
            using ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(77), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(77));
            return (await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, "/srv/volcado.txt", volcado.Marca, overwrite: true, contexto: contexto)))?.Message ?? "SIN ERROR";
        }

        // Lo de una prueba: sus opciones, su fábrica, su gestor y el ssh_disconnect que lanza dentro de la ventana.
        private sealed class Escenario
        {
            private readonly Lock _candado = new();
            private readonly TaskCompletionSource _ventanaHecha = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private Task? _desconexion;
            private int _soloLecturaActiva;
            private int _direccionLeida;

            public Escenario(string raiz, string nombre, int canales)
            {
                Directorio = Directory.CreateDirectory(Path.Combine(raiz, nombre)).FullName;
                Datos = new byte[2 * Trozo];
                Random.Shared.NextBytes(Datos);
                Opciones = new OpcionesNativeSsh
                {
                    UsuarioPorDefecto = "ana",
                    RutaBandeja = Path.Combine(Directorio, "bandeja"),
                    PrefijoParciales = Path.Combine(Directorio, "parciales", "ns"),
                    TamanoTrozoTransferencia = Trozo,
                    CanalesTransferencia = canales
                };
                _ = Directory.CreateDirectory(Path.GetDirectoryName(Opciones.PrefijoParciales)!);
            }

            public string Directorio { get; }
            public byte[] Datos { get; }
            public OpcionesNativeSsh Opciones { get; }
            public FabricaQueCae Fabrica { get; set; } = null!;
            public GestorSesiones Gestor { get; private set; } = null!;
            public HerramientasSsh H { get; private set; } = null!;
            public bool IsCerradaEnLaVentana { get; private set; }

            // Se llama (una vez) cuando native_ssh lee la dirección de una conexión con el modo solo lectura ya activo: para
            // comprobar si la escritura va a un destino de solo lectura.
            public Action? AlLeerDireccionConSoloLectura { get; set; }

            // El reloj del limitador de conexiones avanza una hora en cada lectura: las reconexiones de la prueba no quedan
            // retenidas por la espera tras un fallo (no es lo que se prueba).
            public HerramientasSsh Herramientas(Func<Task>? trasAbrirseElPrimero)
            {
                Fabrica.Escenario = this;
                Gestor = new GestorSesiones(Fabrica, new LimitadorConexiones(Opciones, new RelojQueAvanza()), new RegistroPeticiones(Opciones, TimeProvider.System), Opciones, TimeProvider.System, NullLoggerFactory.Instance);
                H = new HerramientasSsh(Gestor, Opciones)
                {
                    TrozosPrueba = trasAbrirseElPrimero is null ? null : new HerramientasSsh.GanchosTrozosPrueba(null, null, trasAbrirseElPrimero)
                };
                return H;
            }

            public async Task ActivarSoloLecturaAsync()
            {
                _ = await H.ActivarSoloLectura("127.0.0.1").ConfigureAwait(false);
                Volatile.Write(ref _soloLecturaActiva, 1);
            }

            public void LeerDireccion()
            {
                if (Volatile.Read(ref _soloLecturaActiva) != 0 && Interlocked.Exchange(ref _direccionLeida, 1) == 0)
                    AlLeerDireccionConSoloLectura?.Invoke();
            }

            // Lanza el ssh_disconnect y espera a que la sesión esté cerrada y su token cancelado (los de las operaciones lo
            // llevan dentro). Quien lo lanza desde dentro de una operación puede seguir esperando cuando la herramienta ya ha
            // respondido: EsperarDesconexionAsync espera también a que termine esto.
            public async Task DesconectarAsync()
            {
                try
                {
                    SesionShell sesion = Gestor.ListarSesiones().Single();
                    lock (_candado)
                        _desconexion ??= Gestor.DesconectarConLimpiezaAsync(Gestor.ParsearDestino(Destino));
                    await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada && sesion.TokenCierre.IsCancellationRequested, Limite).ConfigureAwait(false);
                    IsCerradaEnLaVentana = true;
                }
                finally
                {
                    _ = _ventanaHecha.TrySetResult();
                }
            }

            public void DesconectarYEsperar() => DesconectarAsync().GetAwaiter().GetResult();

            public async Task EsperarDesconexionAsync()
            {
                Task? desconexion;
                lock (_candado)
                    desconexion = _desconexion;
                if (desconexion is not null)
                {
                    await desconexion.WaitAsync(Limite).ConfigureAwait(false);
                    await _ventanaHecha.Task.WaitAsync(Limite).ConfigureAwait(false);
                }
                await Gestor.DisposeAsync().ConfigureAwait(false);
            }
        }

        private sealed class RelojQueAvanza : TimeProvider
        {
            private long _ticks = 1;

            public override long TimestampFrequency => TimeSpan.TicksPerSecond;

            public override long GetTimestamp() => Interlocked.Add(ref _ticks, TimeSpan.TicksPerHour);
        }

        // La primera conexión responde a los scripts de preparación (subida y escritura volcada) y de comprobación (bajada);
        // tras ellos cae si isCaeTrasPreparar. Sin sftp (isConSftp false), el primer canal sftp se rechaza y la transferencia
        // sigue por exec. Las siguientes las da 'reconectar' (con su número, desde 2).
        private sealed class FabricaQueCae(byte[] datos, bool isConSftp, bool isCaeTrasPreparar, Func<int, CancellationToken, Task<IConexionSsh>> reconectar) : IFabricaConexion
        {
            private int _conexiones;

            public int Conexiones => Volatile.Read(ref _conexiones);
            public ConexionPrimera? Primera { get; private set; }
            public Action? AlAbrirSftp { get; init; }
            public Func<ICanalSftp>? NuevoCanal { get; init; }
            public Escenario? Escenario { get; set; }

            // Por exec, lo que hace cada trozo (canal con flujo) antes de responder, con el token de su canal.
            public Func<CancellationToken, Task>? EsperaEnElTrozo { get; init; }

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken)
            {
                int n = Interlocked.Increment(ref _conexiones);
                return n == 1 ? Primera = new ConexionPrimera(this) : await reconectar(n, cancellationToken).ConfigureAwait(false);
            }

            public sealed class ConexionPrimera(FabricaQueCae dueno) : IConexionSsh
            {
                private int _caida;

                public bool IsConectada => Volatile.Read(ref _caida) == 0;
                public IPAddress? DireccionRemota
                {
                    get
                    {
                        dueno.Escenario?.LeerDireccion();
                        return IPAddress.Loopback;
                    }
                }

                public bool IsServidorWindows => false;
                public string? HuellaHost => "SHA256:prueba";
                public string? DescripcionSsh => "prueba";

                public void Caer() => _ = Interlocked.Exchange(ref _caida, 1);

                public ICanalShell AbrirShell(bool isSinPerfil) => throw new NotSupportedException();

                public ICanalSftp AbrirSftp()
                {
                    if (!dueno.IsConSftp)
                        throw new SubsistemaRechazadoException("Sin sftp.", new InvalidOperationException("sin sftp"));
                    dueno.AlAbrirSftp?.Invoke();
                    return dueno.NuevoCanal?.Invoke() ?? new CanalSftpQueEscribe();
                }

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    alConfirmarseApertura();
                    byte[] salida = Respuesta(comando, dueno.Datos);
                    if (dueno.IsCaeTrasPreparar)
                        Caer();
                    return Task.FromResult(ResultadoExec(comando, salida));
                }

                public async Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    alConfirmarseApertura();
                    if (dueno.EsperaEnElTrozo is { } espera)
                        await espera(cancellationToken).ConfigureAwait(false);
                    byte[] bytes = Respuesta(comando, dueno.Datos);
                    salida?.Write(bytes);
                    alAvanzar(bytes.Length);
                    if (dueno.IsCaeTrasPreparar)
                        Caer();
                    return ResultadoFlujo(comando, bytes.Length);
                }

                public void Dispose() => Caer();
            }

            private byte[] Datos => datos;
            private bool IsConSftp => isConSftp;
            private bool IsCaeTrasPreparar => isCaeTrasPreparar;
        }

        // Una conexión rehecha, viva: su dirección se lee al comprobar el modo solo lectura (Escenario.LeerDireccion).
        private sealed class ConexionViva(Escenario escenario) : IConexionSsh
        {
            public bool IsConectada => true;

            public IPAddress? DireccionRemota
            {
                get
                {
                    escenario.LeerDireccion();
                    return IPAddress.Loopback;
                }
            }

            public bool IsServidorWindows => false;

            public ICanalShell AbrirShell(bool isSinPerfil) => throw new NotSupportedException();

            public ICanalSftp AbrirSftp() => new CanalSftpQueEscribe();

            public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                throw new NotSupportedException("la prueba no llega a abrir canales en la conexión rehecha");

            public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                throw new NotSupportedException("la prueba no llega a abrir canales en la conexión rehecha");

            public void Dispose()
            {
            }
        }

        private sealed class CanalSftpQueEscribe : ICanalSftp
        {
            public void Escribir(string ruta, long desplazamiento, Stream origen) => origen.CopyTo(Stream.Null);

            public long Leer(string ruta, long desplazamiento, long longitud, Stream destino, Action<long> alAvanzar) => throw new NotSupportedException();

            public void Dispose()
            {
            }
        }

        // El servidor sftp rechaza la escritura del trozo con su mensaje de estado.
        private sealed class CanalSftpQueFalla : ICanalSftp
        {
            public void Escribir(string ruta, long desplazamiento, Stream origen) => throw new ErrorSftpException(TipoErrorSftpEnum.Otro, "Permission denied");

            public long Leer(string ruta, long desplazamiento, long longitud, Stream destino, Action<long> alAvanzar) => throw new ErrorSftpException(TipoErrorSftpEnum.Otro, "Permission denied");

            public void Dispose()
            {
            }
        }

        // Un canal sftp cuyas operaciones no terminan hasta que se cierra (como cuando el cierre de la sesión lo suelta).
        private sealed class CanalSftpQueEspera : ICanalSftp
        {
            private readonly TaskCompletionSource _cerrado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Escribir(string ruta, long desplazamiento, Stream origen)
            {
                _ = _cerrado.Task.Wait(Limite);
                throw new ErrorSftpException(TipoErrorSftpEnum.Otro, "Channel was closed.");
            }

            public long Leer(string ruta, long desplazamiento, long longitud, Stream destino, Action<long> alAvanzar)
            {
                _ = _cerrado.Task.Wait(Limite);
                throw new ErrorSftpException(TipoErrorSftpEnum.Otro, "Channel was closed.");
            }

            public void Dispose() => _ = _cerrado.TrySetResult();
        }

        // La preparación de una subida (y de una escritura volcada) da su directorio de temporales; la comprobación de una
        // bajada, el tamaño y el sha256 del archivo remoto.
        private static byte[] Respuesta(string comando, byte[] datos)
        {
            string script = ScriptExec.Decodificar(comando);
            const string AgujaSubida = "printf 'D %s %s\\n' '";
            int pos = script.IndexOf(AgujaSubida, StringComparison.Ordinal);
            return pos >= 0
                ? Encoding.UTF8.GetBytes($"D {script.Substring(pos + AgujaSubida.Length, 32)} /var/tmp/ns-ana/subidas\nH sha256sum\n")
                : Encoding.UTF8.GetBytes($"H sha256sum\nS {datos.Length}\nW {Convert.ToHexStringLower(SHA256.HashData(datos))}\n");
        }

        private static ResultadoCanalExec ResultadoExec(string comando, byte[] salida)
        {
            string nonce = ScriptExec.Nonce(comando);
            return new ResultadoCanalExec(0, null, salida, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(nonce) + ConstructorComandoExec.LineaFinErrores(nonce)), false, true)
            {
                NonceInicio = nonce,
                Fin = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin(nonce, 0, salida.Length))
            };
        }

        private static ResultadoCanalExec ResultadoFlujo(string comando, int bytes)
        {
            string nonce = ScriptExec.Nonce(comando);
            return new ResultadoCanalExec(0, null, ReadOnlyMemory<byte>.Empty, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(nonce) + ConstructorComandoExec.LineaFinErrores(nonce)), false, true)
            {
                NonceInicio = nonce,
                Fin = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin(nonce, 0, bytes)),
                BytesFlujo = bytes
            };
        }
    }
}
