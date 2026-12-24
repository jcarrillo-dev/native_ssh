using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using NativeSsh.Comun;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Sesion.Falsos
{
    public enum ComportamientoFalsoEnum
    {
        Normal,
        Colgado,
        IgnoraCtrlC,
        PideEntrada,
        Salir,

        // Abre un shell interactivo anidado (sudo -i, su -, ssh a otra máquina, bash -i): no termina, y Ctrl+C lo recibe el
        // anidado, que sigue vivo; desde entonces las líneas que llegan las ejecuta él (con otro $$ y otro $PPID).
        AbreShellAnidado,

        // Imprime su salida y su marcador desde otro shell (la cola la ejecuta un shell con otro $$ y otro $PPID).
        TerminaEnShellAnidado,

        // Como AbreShellAnidado, pero el shell que recibe Ctrl+C y ejecuta las líneas siguientes tiene el mismo $$ y $PPID
        // que el de la sesión y no tiene su testigo: un shell en un contenedor gemelo (ssh -tt a la otra máquina) o el
        // programa que deja un 'exec bash' (mismo proceso).
        AbreShellSinTestigo,

        // Responde (salida y marcador, el comando termina bien) y después el shell sale y cierra el canal.
        ResponderYSalir,

        // Se queda colgado antes de la marca de inicio (V no llega a imprimirla): el comando está escrito en el shell, pero no
        // consta que lo empezara; Ctrl+C lo interrumpe como a Colgado.
        ColgadoSinInicio,

        // Atrapa el Ctrl+C y acaba bien: la cola imprime entonces su marcador, con Codigo, y espera el centinela.
        AcabaConCtrlC,

        // El Ctrl+C cae justo cuando el shell lanza la cola de la orden: la cola, que ya imprime su marcador, queda viva junto a la red, y
        // las dos se reparten lo que llega. La cola se lleva el primer '##<centinela>' y sale; la red, lo demás.
        ColaVivaJuntoALaRed,

        // El Ctrl+C cae un poco antes: la cola aún no ha empezado. El shell vuelve a su prompt y la cola sigue, huérfana: pasado
        // CanalFalso.RetrasoColaHuerfana imprime su marcador con el código de otro shell (no encuentra al suyo) y desde entonces lee junto a
        // quien espere: se lleva el primer '##<centinela>' y sale.
        ColaHuerfana,

        // Da su salida y bash abandona su línea: vuelve al prompt sin marcador final.
        AbandonaLaLinea,

        // Con el Ctrl+C, el shell de la sesión vuelve a su prompt, pero lo que se escribe después lo ejecuta otro que lee del mismo
        // terminal (uno interactivo en segundo plano).
        OtroShellTrasElPrompt
    }

    // Cómo se comporta el shell de login antes de ejecutar el 'exec bash' de la inicialización.
    public enum LoginFalsoEnum
    {
        // Ejecuta cada línea en cuanto llega.
        Instantaneo,

        // Como bash -l con readline: tarda en arrancar y lee la línea del exec con el TTY en modo crudo.
        // Al volver a modo canónico el núcleo junta todo lo pendiente en una sola "línea", así que el bash
        // nuevo lee de una vez todas las líneas recibidas durante el login y las guarda en su búfer interno:
        // el 'read -r __ns_d' de la primera ya no las ve y consume la siguiente línea que llegue.
        LentoConReadline,

        // El login se traga todo lo recibido mientras arranca (la inicialización completa).
        ComeInicializacion
    }

    // Bytes: stdout exacto de un canal exec (para contenido que no es UTF-8); si es null se usa Salida. BytesErrores: stderr
    // exacto (p. ej. con CRLF); si es null, las líneas de error de Salida.
    // Canal exec: como el programa de ConstructorComandoExec tras el adaptador, el falso escribe primero su marca de inicio en
    // stderr y da la de stdout por vista (IsMarcaSalida; stdout ya va recortado), salvo con BytesErrores (la respuesta cruda
    // del shell de login, sin el programa), si Salida ya trae la marca de stderr (la de stdout sí se da por vista) o la de
    // truncado (ninguna), o con IsSinPrograma: el shell de login respondió (o salió) sin llegar a arrancar el programa.
    // IsSinMarcaErrores: un perfil que cerró o redirigió stderr; solo llega la marca de stdout.
    // IsSinMarcaFin: el stdout del programa no llegó entero (sin su línea de fin); IsSalidaDespues: el shell de login escribió
    // detrás de la línea de fin (un 'trap … EXIT').
    // IsMarcaErroresEnSalida: la marca de stderr de la llamada también en stdout (un 'tee' a las dos salidas).
    // La línea de fin de stderr del programa va detrás de sus errores cuando el falso puso la de inicio (salvo IsSinMarcaErrores,
    // CorteErrores e IsSinFinErrores). IsErroresDespues: esa línea y algo detrás (un 'trap' que escribe en stderr).
    // IsSinFinErrores: los errores del programa llegan enteros, pero no su línea de fin (un perfil que la tira, o el tope del
    // canal con flujo): para la sesión, a stderr pudo faltarle el final.
    // CorteErrores / CorteSalida: un perfil que corta stderr o stdout a los primeros N bytes ('exec 2> >(head -c N >&2)', 'exec >
    // >(head -c N)'), contando las líneas del programa (las de inicio y de fin).
    // IsSinRecuento: el programa no pudo contar los bytes del script (la línea de fin lleva '-').
    // TrasEntrada: con PideEntrada, lo que imprime el programa al recibir la línea, en lugar de «recibido:<línea>».
    // TrasCtrlC: lo que llega a la salida del comando cuando Ctrl+C mata el programa (Colgado, PideEntrada): el salto que escribe
    // bash tras un trabajo muerto por SIGINT y, delante, lo que el programa ya había escrito y aún no había llegado.
    // IsEscritoDurante: otro proceso escribe en stdout mientras corre la orden ('durante-FALSO', en medio de la salida): el
    // programa no lo cuenta en su línea de fin.
    // Y, como el script de una lectura, su marca con el nonce del script (MarcasLecturaFalsas.Marcar), salvo con
    // IsSinPrograma o IsSinMarcaLectura (la respuesta va tal cual).
    public sealed record RespuestaFalsa(string Salida, int Codigo = 0, ComportamientoFalsoEnum Comportamiento = ComportamientoFalsoEnum.Normal, byte[]? Bytes = null, byte[]? BytesErrores = null, bool IsSinPrograma = false, bool IsSinMarcaLectura = false, bool IsSinMarcaErrores = false, bool IsSinMarcaFin = false, bool IsSalidaDespues = false, bool IsMarcaErroresEnSalida = false, bool IsErroresDespues = false, bool IsEscritoDurante = false, int? CorteErrores = null, int? CorteSalida = null, bool IsSinRecuento = false, int CodigoInicio = 0, bool IsSinFinErrores = false, string? TrasEntrada = null, string? TrasCtrlC = null, string? Senal = null);

    // Una herramienta lanzada por el shell falso (ConexionFalsa.Lanzamientos): lo evaluado y el script con sus argumentos.
    public sealed record LanzamientoFalso(string Invocacion, string Comando);

    public sealed class FabricaFalsa(Func<string, RespuestaFalsa> guion, int tamanoTrozo = 7, LoginFalsoEnum login = LoginFalsoEnum.Instantaneo, TimeSpan retrasoLogin = default) : IFabricaConexion
    {
        private int _conexiones;
        private int _conexionesRetenidas;

        public int Conexiones => Volatile.Read(ref _conexiones);

        // Se llama justo al contar una conexión en Conexiones (FabricaFalsaTests: lo contado ya está en Ultima).
        public Action? AlContarConexion { get; set; }

        // Conexiones detenidas ahora mismo en BloqueoConexion.
        public int ConexionesRetenidas => Volatile.Read(ref _conexionesRetenidas);
        public ConexionFalsa? Ultima { get; private set; }
        public Exception? ErrorAlConectar { get; set; }

        // Ensancha la ventana de carrera entre conexiones simultáneas.
        public TimeSpan RetrasoConexion { get; set; }

        // Si no es null, cada conexión espera a que se libere (atendiendo el token): quien conecta retiene mientras tanto
        // el candado de conexión de la sesión.
        public SemaphoreSlim? BloqueoConexion { get; set; }

        // Si no es null, cada canal exec espera a que se libere antes de responder (para medir la concurrencia).
        public SemaphoreSlim? BloqueoExec { get; set; }

        // Si no es null, cada canal exec espera a que se libere ignorando el token, como la apertura síncrona de SSH.NET
        // con un servidor que no responde; después atiende la cancelación.
        public SemaphoreSlim? BloqueoAperturaExec { get; set; }

        // Si no es null, cada apertura del canal del shell espera a que se libere sin atender ningún token, como la de
        // SSH.NET con un servidor que no responde (que solo termina al responder o al caer la conexión).
        public SemaphoreSlim? BloqueoAperturaShell { get; set; }

        // PATH que el shell de login falso exporta (lo que imprime la línea de captura del PATH). BytesPathLogin, si no es
        // null, lo sustituye byte a byte (para un PATH que no es UTF-8).
        public string PathLogin { get; set; } = "/usr/local/bin:/usr/bin:/bin";
        public byte[]? BytesPathLogin { get; set; }

        // El directorio en que empieza la sesión (lo que imprime la captura del $HOME, LectorCapturaHome); null: «sin home»
        // (la captura manda '-'). HomeLogin: el $HOME del login que imprime para el mensaje.
        public string? HomeShell { get; set; } = "/home/ana";
        public string HomeLogin { get; set; } = "/home/ana";

        // Lo que imprime el fragmento del directorio de la cuenta (ConstructorComando.EscribirHomeCuenta), en la captura del shell
        // o en un canal exec: el directorio físico con el salto de 'pwd -P', o '-E' sin él; el $HOME del login y '~usuario'.
        public static string BloqueHome(string id, string? homeShell, string homeLogin) =>
            $"__NSH_{id}_\n{(homeShell is null ? "-E" : Convert.ToBase64String(Encoding.UTF8.GetBytes(homeShell + "\n")))}\n__NSJ_{id}_\n{Convert.ToBase64String(Encoding.UTF8.GetBytes(homeLogin + "\0" + (homeShell ?? homeLogin)))}\n__NSK_{id}_\n";

        // Un canal exec (su orden tal cual) que mide el directorio de partida de la conexión (SesionShell.HomeDeLaConexionAsync).
        public static bool IsMedidaHome(string comandoExec) => IdBloqueHome(NativeSsh.Test.Utilidades.Procesos.ScriptExec.Decodificar(comandoExec)) is not null;

        // El id del fragmento del directorio de la cuenta en un script (el de '__NSH'), o null si no lo lleva.
        public static string? IdBloqueHome(string script)
        {
            const string Marca = "'__NSH' '";
            int inicio = script.IndexOf(Marca, StringComparison.Ordinal);
            return inicio < 0 ? null : script.Substring(inicio + Marca.Length, 32);
        }

        // Salida ajena (de otro proceso que escribe en el terminal) antes y después de la de la línea de captura del PATH.
        public string RuidoAntesCapturaPath { get; set; } = "";

        // Lo que escribe el shell de login al abrirse, tras el saludo (p. ej. el asistente de zsh para usuarios nuevos).
        public string? TextoLogin { get; set; }

        // El shell de login sale nada más abrirse, tras el saludo y TextoLogin, antes de que native_ssh le escriba nada (como
        // un servidor sin bash que responde al abrir y cierra).
        public bool IsSaleAlAbrir { get; set; }

        // La conexión cae justo después de abrir el shell, antes de que native_ssh le escriba nada (el canal se cierra).
        public bool IsCaeTrasAbrirShell { get; set; }
        public string RuidoTrasCapturaPath { get; set; } = "";

        // Lo que la medida de las rutas da como bash y como 'stty -g' (por defecto, los de un servidor normal).
        public string BashMedido { get; set; } = "/usr/bin/bash";
        public string SttyGMedido { get; set; } = CanalFalso.SttyG;

        // La línea de captura no imprime la identidad del bash ($$ y $PPID).
        public bool IsSinIdentidad { get; set; }

        // El bash es de Git Bash, MSYS2 o Cygwin (OSTYPE o uname -s): la captura imprime la cabecera de Windows
        // (ConstructorComando.MarcaIdentidadWindows) en lugar de la normal (la tercera capa contra Windows).
        public bool IsBashDeWindows { get; set; }

        // Dirección remota que tendrá cada conexión (IConexionSsh.DireccionRemota), calculada al conectar: por defecto, la IP
        // si el destino es una, 127.0.0.1 para localhost y, para cualquier otro nombre, 192.0.2.1 (de documentación).
        public Func<DestinoSsh, IPAddress?> DireccionRemota { get; set; } = DireccionPorDefecto;

        public static IPAddress DireccionPorDefecto(DestinoSsh destino) =>
            IPAddress.TryParse(destino.Servidor, out IPAddress? ip) ? ip
            : destino.Servidor == "localhost" ? IPAddress.Loopback
            : IPAddress.Parse("192.0.2.1");

        // Servidor sin bash: el shell de login responde al 'exec bash' de la inicialización con este texto y sale.
        public string? RespuestaSinBash { get; set; }

        // Servidor Windows: la versión que anuncia (IConexionSsh.IsServidorWindows).
        public bool IsServidorWindows { get; set; }

        // La huella de la clave de host de las conexiones siguientes (IConexionSsh.HuellaHost; ssh_info).
        public string? HuellaHost { get; set; }

        // Lo que lanza un canal exec con flujos (ConexionFalsa.EjecutarExecConFlujoAsync), que el falso no simula.
        public Exception? ErrorFlujo { get; set; }

        // Si no es null, un canal exec con flujos termina sin código, con esta señal (el exit-signal del servidor), sin salida ni
        // errores.
        public string? SenalFlujo { get; set; }

        // Los comandos exec más largos que esto los rechaza el servidor (PeticionExecRechazadaException), como OpenSSH for
        // Windows con los que no caben en la línea de órdenes de Windows.
        public int? MaxCaracteresComandoExec { get; set; }

        // Lo que escribe el terminal antes de nada (CanalFalso.RespuestaConPty).
        public string? RespuestaConPty { get; set; }

        public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken)
        {
            if (ErrorAlConectar is { } error)
                throw error;

            if (RetrasoConexion > TimeSpan.Zero)
                await Task.Delay(RetrasoConexion, cancellationToken);

            if (BloqueoConexion is { } bloqueo)
            {
                _ = Interlocked.Increment(ref _conexionesRetenidas);
                try
                {
                    await bloqueo.WaitAsync(cancellationToken);
                }
                finally
                {
                    _ = Interlocked.Decrement(ref _conexionesRetenidas);
                }
            }

            ConexionFalsa conexion = new(guion, tamanoTrozo, login, retrasoLogin)
            {
                DireccionRemota = DireccionRemota(destino),
                BloqueoExec = BloqueoExec,
                BloqueoAperturaExec = BloqueoAperturaExec,
                BloqueoAperturaShell = BloqueoAperturaShell,
                PathLogin = PathLogin,
                BytesPathLogin = BytesPathLogin,
                HomeShell = HomeShell,
                HomeLogin = HomeLogin,
                RuidoAntesCapturaPath = RuidoAntesCapturaPath,
                RuidoTrasCapturaPath = RuidoTrasCapturaPath,
                BashMedido = BashMedido,
                SttyGMedido = SttyGMedido,
                TextoLogin = TextoLogin,
                IsSaleAlAbrir = IsSaleAlAbrir,
                IsCaeTrasAbrirShell = IsCaeTrasAbrirShell,
                IsSinIdentidad = IsSinIdentidad,
                IsBashDeWindows = IsBashDeWindows,
                RespuestaSinBash = RespuestaSinBash,
                IsServidorWindows = IsServidorWindows,
                HuellaHost = HuellaHost,
                ErrorFlujo = ErrorFlujo,
                SenalFlujo = SenalFlujo,
                MaxCaracteresComandoExec = MaxCaracteresComandoExec,
                RespuestaConPty = RespuestaConPty
            };
            Ultima = conexion;
            // Se cuenta en Conexiones con la conexión ya en Ultima, para que quien la vea contada la vea en ella.
            _ = Interlocked.Increment(ref _conexiones);
            AlContarConexion?.Invoke();
            return conexion;
        }
    }

    public sealed class ConexionFalsa(Func<string, RespuestaFalsa> guion, int tamanoTrozo, LoginFalsoEnum login = LoginFalsoEnum.Instantaneo, TimeSpan retrasoLogin = default) : IConexionSsh
    {
        private readonly ManualResetEventSlim _liberada = new(false);
        private int _shellsAbiertos;
        private int _shellsCreados;
        private int _aperturasShell;
        private int _aperturasSinPerfil;
        private int _aperturasShellRetenidas;
        private int _execActivos;
        private int _maxExecSimultaneos;
        private volatile bool _isConectada = true;
        private volatile bool _isCanalHuerfano;
        private volatile bool _isCaidaAlAbrirShell;
        private volatile bool _isDispuesta;
        private Action? _alConsultarConexion;

        // El gancho se ejecuta una vez justo después de leer el estado: simula que la conexión cambia (p. ej. se libera)
        // entre la comprobación y su uso.
        public bool IsConectada
        {
            get
            {
                bool isConectada = _isConectada;
                Interlocked.Exchange(ref _alConsultarConexion, null)?.Invoke();
                return isConectada;
            }
        }

        public IPAddress? DireccionRemota { get; init; }

        public Action? AlConsultarConexion
        {
            get => Volatile.Read(ref _alConsultarConexion);
            set => Volatile.Write(ref _alConsultarConexion, value);
        }

        public int ShellsAbiertos => Volatile.Read(ref _shellsAbiertos);

        // La sesión la liberó (Dispose): lo último de su cierre (SesionShell.CerrarAsync).
        public bool IsDispuesta => _isDispuesta;

        // Se llama justo al contar un shell en ShellsAbiertos (FabricaFalsaTests: lo contado ya es CanalActual).
        public Action? AlContarShell { get; set; }

        public int AperturasShellRetenidas => Volatile.Read(ref _aperturasShellRetenidas);

        // Llamadas a AbrirShell (abran o no el canal).
        public int AperturasShell => Volatile.Read(ref _aperturasShell);

        // Aperturas del shell sin perfil (petición 'exec', ssh_reset_shell con sinPerfil=true).
        public int AperturasSinPerfil => Volatile.Read(ref _aperturasSinPerfil);
        public int SigintsRecibidos => CanalActual?.SigintsRecibidos ?? 0;

        public int EscriturasRecibidas => CanalActual?.EscriturasRecibidas ?? 0;

        // Comandos ejecutados por el shell PTY y scripts de los canales exec (decodificados).
        public ConcurrentQueue<string> Comandos { get; } = new();

        // Los comandos del shell PTY con el directorio en que el protocolo los hace correr (el esperado de E y V), en una
        // primera línea '[en <directorio>]' ('[en -]' si no dependen de él): así comprueban las pruebas en qué directorio corre
        // cada uno (el directorio no vive en el shell, va en cada envío).
        public ConcurrentQueue<string> ComandosConDirectorio { get; } = new();

        // Lo que evalúa el shell en la fijación de ssh_set_cwd (y en su vuelta a $HOME): nada; lo que cuenta es su directorio
        // esperado, en el que E entra y que V comprueba (HerramientasSsh.ComandoFijacion).
        public const string ComandoFijacion = "(( 1 ))";

        // Cada herramienta que lanzó el shell: lo que evaluó (el proceso limpio con el lanzador, sus rutas y su línea de sudo:
        // ConstructorComando.InvocacionLanzador) y el script con sus argumentos que el lanzador leyó del terminal (lo mismo
        // que Comandos), en el orden en que llegaron.
        public ConcurrentQueue<LanzamientoFalso> Lanzamientos { get; } = new();

        // Si 'comando', el script de una herramienta tal como lo registra el shell falso ('<script>\n<argumentos>': los argumentos
        // que el lanzador leyó del terminal van en la última línea, ya entrecomillados por C#), recibe 'ruta' como primer
        // argumento. Antes del lanzador iban en la misma línea, tras 'ns' (el $0 de 'bash -c').
        public static bool IsPrimerArgumento(string comando, string ruta) =>
            comando.Contains($"\n'{ruta}' ", StringComparison.Ordinal) || comando.EndsWith($"\n'{ruta}'", StringComparison.Ordinal);

        // La fijación en 'directorio' tal como la registra ComandosConDirectorio.
        public static string EnvioFijacion(string directorio) => $"[en {directorio}]\n{ComandoFijacion}";

        // Cuántas fijaciones en 'directorio' recibió el shell.
        public int Fijaciones(string directorio) => ComandosConDirectorio.Count(c => c == EnvioFijacion(directorio));

        // Solo los comandos de canal exec, tal cual llegan (sin decodificar).
        public ConcurrentQueue<string> ComandosExec { get; } = new();
        public int ExecActivos => Volatile.Read(ref _execActivos);
        public int MaxExecSimultaneos => Volatile.Read(ref _maxExecSimultaneos);
        public SemaphoreSlim? BloqueoExec { get; init; }
        public SemaphoreSlim? BloqueoAperturaExec { get; init; }
        public SemaphoreSlim? BloqueoAperturaShell { get; init; }
        public string PathLogin { get; init; } = "/usr/local/bin:/usr/bin:/bin";
        public byte[]? BytesPathLogin { get; init; }
        // Se pueden cambiar con la conexión abierta: el shell siguiente (tras ssh_reset_shell) toma los de ese momento.
        public string? HomeShell { get; set; } = "/home/ana";
        public string HomeLogin { get; set; } = "/home/ana";
        public string RuidoAntesCapturaPath { get; init; } = "";
        public string RuidoTrasCapturaPath { get; init; } = "";
        public string BashMedido { get; init; } = "/usr/bin/bash";
        public string SttyGMedido { get; init; } = CanalFalso.SttyG;
        public string? TextoLogin { get; init; }
        public bool IsSaleAlAbrir { get; init; }
        public bool IsCaeTrasAbrirShell { get; init; }
        public bool IsSinIdentidad { get; init; }
        public bool IsBashDeWindows { get; init; }
        public string? RespuestaSinBash { get; init; }
        public bool IsServidorWindows { get; init; }
        public string? HuellaHost { get; init; }
        public Exception? ErrorFlujo { get; init; }
        public string? SenalFlujo { get; init; }
        public int? MaxCaracteresComandoExec { get; init; }
        public string? RespuestaConPty { get; init; }
        public CanalFalso? CanalActual { get; private set; }

        // Desde ahora el servidor rechaza abrir canales (el del shell y los exec) con la conexión intacta: como OpenSSH al
        // alcanzar su MaxSessions.
        public bool IsRechazandoAperturas { get; set; }

        // Las transferencias no se simulan con el bash falso: se prueban contra sshd (Integracion/Transferencia*). Con ErrorFlujo,
        // el canal lanza esa excepción (como el adaptador al fallar).
        // Un ErrorFlujo con resultado (EntradaSinLeerException) lleva, si su stdout trae la marca, el nonce de esta llamada.
        public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
            SenalFlujo is { } senal ? Task.FromResult(new ResultadoCanalExec(null, senal, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, false)) : throw ErrorFlujo switch
            {
                EntradaSinLeerException sinLeer => new EntradaSinLeerException(sinLeer.Message, ConNonce(sinLeer.Resultado, ScriptExec.Nonce(comando)), sinLeer.InnerException!),
                { } otro => otro,
                null => new NotSupportedException("El bash falso no simula canales exec con flujos.")
            };

        // La marca de stderr del programa en las respuestas de las pruebas: el falso la cambia por la de la llamada (con su nonce).
        public const string MarcaErroresPrograma = "__NS_EXEC_ERR__";

        // Lo que escribe otro proceso en medio de la salida (IsEscritoDurante).
        private static ReadOnlySpan<byte> Ajeno => "durante-FALSO\n"u8;

        private static ResultadoCanalExec ConNonce(ResultadoCanalExec resultado, string nonce) => resultado with
        {
            NonceInicio = resultado.IsMarcaSalida ? nonce : null,
            Errores = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(resultado.Errores.Span).Replace(MarcaErroresPrograma + "\n", ConstructorComandoExec.LineaErrores(nonce), StringComparison.Ordinal))
        };

        public ICanalSftp AbrirSftp() => throw new NotSupportedException("El bash falso no simula canales sftp.");

        // Canal exec: el guion recibe el script decodificado. Las líneas de error ("Error:", "grep:", "rg:") van a stderr.
        public async Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
        {
            // Como SshClient tras Dispose.
            ObjectDisposedException.ThrowIf(_isDispuesta, this);
            if (!_isConectada)
                throw new InvalidOperationException("Conexión cerrada.");

            if (IsRechazandoAperturas)
                throw new CanalRechazadoException("Rechazado (MaxSessions).");

            if (comando.Length > MaxCaracteresComandoExec)
            {
                ComandosExec.Enqueue(comando);
                throw new PeticionExecRechazadaException("Rechazada (exec).", new InvalidOperationException("exec request failed"));
            }

            string script = ScriptExec.Decodificar(comando);
            ComandosExec.Enqueue(comando);
            Comandos.Enqueue(script);
            int activos = Interlocked.Increment(ref _execActivos);
            int maximo;
            while (activos > (maximo = Volatile.Read(ref _maxExecSimultaneos)) && Interlocked.CompareExchange(ref _maxExecSimultaneos, activos, maximo) != maximo)
            {
            }

            try
            {
                if (BloqueoAperturaExec is { } apertura)
                {
                    await apertura.WaitAsync(CancellationToken.None);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                alConfirmarseApertura();

                if (BloqueoExec is { } bloqueo)
                {
                    await bloqueo.WaitAsync(cancellationToken);
                    _ = bloqueo.Release();
                }

                // El canal exec que mide el directorio de la cuenta responde como la captura del shell.
                // El canal exec que mide el directorio de la cuenta responde como la captura del shell, salvo que el guion dé una
                // respuesta propia de esa medida (con '__NSH_'), un código distinto de 0 o un shell que no llega al programa: los
                // guiones de las lecturas responden lo mismo a todo.
                RespuestaFalsa respuesta = guion(script);
                // Un canal que el servidor da por terminado con una señal (exit-signal) y sin código: sin salida ni errores.
                if (respuesta.Senal is { } senal)
                    return new ResultadoCanalExec(null, senal, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, false);
                if (FabricaFalsa.IdBloqueHome(script) is { } idHome && respuesta is { Codigo: 0, IsSinPrograma: false } && !respuesta.Salida.Contains("__NSH_", StringComparison.Ordinal))
                    respuesta = new RespuestaFalsa(FabricaFalsa.BloqueHome(idHome, HomeShell, HomeLogin), IsSinMarcaLectura: true);
                if (!respuesta.IsSinPrograma && !respuesta.IsSinMarcaLectura)
                    respuesta = MarcasLecturaFalsas.Marcar(script, respuesta);
                if (respuesta.Comportamiento != ComportamientoFalsoEnum.Normal)
                    await Task.Delay(Timeout.Infinite, cancellationToken);

                StringBuilder salida = new();
                StringBuilder errores = new();
                bool isSinAnadirMarca = respuesta.IsSinPrograma;
                bool isTruncado = false;
                foreach (string linea in respuesta.Salida.Split('\n'))
                {
                    bool isMarca = linea is MarcaErroresPrograma or ConstructorComandoExec.MarcaTruncado;
                    isSinAnadirMarca |= isMarca;
                    isTruncado |= linea is ConstructorComandoExec.MarcaTruncado;
                    bool isError = isMarca || linea.StartsWith("Error:", StringComparison.Ordinal) || linea.StartsWith("grep:", StringComparison.Ordinal) || linea.StartsWith("rg:", StringComparison.Ordinal)
                        || linea.StartsWith("ash:", StringComparison.Ordinal);
                    _ = (isError ? errores : salida).Append(linea).Append('\n');
                }

                bool isMarcaSalida = !respuesta.IsSinPrograma && !isTruncado && respuesta.BytesErrores is null;
                if (!isSinAnadirMarca && !respuesta.IsSinMarcaErrores)
                    _ = errores.Insert(0, MarcaErroresPrograma + "\n");

                string nonce = ScriptExec.Nonce(comando);
                byte[] bytesSalida = respuesta.Bytes ?? Encoding.UTF8.GetBytes(salida.ToString(0, Math.Max(0, salida.Length - 1)) + (respuesta.IsMarcaErroresEnSalida ? "\n" + ConstructorComandoExec.LineaErrores(nonce) : ""));
                _ = errores.Replace(MarcaErroresPrograma + "\n", ConstructorComandoExec.LineaErrores(nonce));
                if (respuesta.IsErroresDespues)
                    _ = errores.Append(ConstructorComandoExec.LineaFinErrores(nonce)).Append("adios\n");
                // Como el programa, la línea de fin de stderr detrás de lo que escribió, si el falso puso la de inicio y el perfil
                // no corta stderr (CorteErrores la añade antes de cortar): sin ella, stderr llegó incompleto
                // (ResultadoCanalExec.IsErroresIncompletos) y su cita termina en « […]».
                else if (!isSinAnadirMarca && !respuesta.IsSinMarcaErrores && respuesta.CorteErrores is null && !respuesta.IsSinFinErrores)
                    _ = errores.Append(ConstructorComandoExec.LineaFinErrores(nonce));
                byte[] bytesErrores = respuesta.BytesErrores ?? Encoding.UTF8.GetBytes(errores.ToString());
                // Como el adaptador con el programa de verdad: el nonce de la línea de inicio y la línea de fin con el código, que
                // no está en Salida (salvo IsSinMarcaFin, un stdout que no llegó entero, o IsSalidaDespues, algo detrás).
                // Con los bytes que escribió el script en su stdout, que no incluyen lo que otro proceso escribió en medio.
                long bytesScript = bytesSalida.Length;
                if (respuesta.IsEscritoDurante)
                    bytesSalida = [.. bytesSalida.AsSpan(0, bytesSalida.Length / 2), .. Ajeno, .. bytesSalida.AsSpan(bytesSalida.Length / 2)];
                byte[] fin = !isMarcaSalida || respuesta.IsSinMarcaFin ? [] : Encoding.ASCII.GetBytes((respuesta.IsSinRecuento ? ConstructorComandoExec.LineaFin(nonce, respuesta.Codigo, 0).Replace(":0\n", ":-\n", StringComparison.Ordinal) : ConstructorComandoExec.LineaFin(nonce, respuesta.Codigo, bytesScript)) + (respuesta.IsSalidaDespues ? "adios\n" : ""));
                byte[] recortado = [];
                if (respuesta.CorteErrores is int corteErrores)
                {
                    byte[] completos = [.. bytesErrores, .. Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFinErrores(nonce))];
                    bytesErrores = completos[..Math.Min(corteErrores, completos.Length)];
                }

                if (respuesta.CorteSalida is int corteSalida)
                {
                    // Como el adaptador: sin la línea de inicio entera, lo que llegó va a Recortado; con ella, lo de detrás hasta la
                    // línea de fin a Salida y desde ella a Fin.
                    byte[] inicio = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaInicio(nonce));
                    byte[] completa = [.. inicio, .. bytesSalida, .. fin];
                    byte[] cortada = completa[..Math.Min(corteSalida, completa.Length)];
                    isMarcaSalida = cortada.Length >= inicio.Length;
                    byte[] resto = isMarcaSalida ? cortada[inicio.Length..] : [];
                    int posicionFin = ConstructorComandoExec.BuscarFin(resto, nonce);
                    bytesSalida = posicionFin < 0 ? resto : resto[..posicionFin];
                    fin = posicionFin < 0 ? [] : resto[posicionFin..];
                    recortado = isMarcaSalida ? [] : cortada;
                }

                return bytesSalida.Length + bytesErrores.Length > maxBytesSalida
                    ? new ResultadoCanalExec(null, null, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, true, isMarcaSalida)
                    : new ResultadoCanalExec(respuesta.Codigo, null, isMarcaSalida ? bytesSalida : ReadOnlyMemory<byte>.Empty, bytesErrores, false, isMarcaSalida) { NonceInicio = isMarcaSalida ? nonce : null, Fin = fin, Recortado = recortado };
            }
            finally
            {
                _ = Interlocked.Decrement(ref _execActivos);
            }
        }

        public ICanalShell AbrirShell(bool isSinPerfil)
        {
            _ = Interlocked.Increment(ref _aperturasShell);
            if (isSinPerfil)
                _ = Interlocked.Increment(ref _aperturasSinPerfil);
            if (!_isConectada)
                throw new InvalidOperationException("Conexión cerrada.");

            // Lo que llega de SSH.NET cuando la conexión cae a mitad de abrir el shell (Session_Disconnected libera el
            // canal mientras se abre, y la espera falla como en un canal liberado); el adaptador da entonces la conexión
            // por perdida.
            if (_isCaidaAlAbrirShell)
            {
                _isConectada = false;
                throw new ObjectDisposedException("Renci.SshNet.Channels.ChannelSession");
            }

            if (IsRechazandoAperturas)
                throw new CanalRechazadoException("Rechazado (MaxSessions).");

            if (BloqueoAperturaShell is { } apertura)
            {
                _ = Interlocked.Increment(ref _aperturasShellRetenidas);
                try
                {
                    if (!apertura.Wait(EsperasPrueba.LimiteShell))
                        throw new TimeoutException("La prueba no soltó la apertura del shell retenida.");
                }
                finally
                {
                    _ = Interlocked.Decrement(ref _aperturasShellRetenidas);
                }

                // Como SSH.NET: si la conexión se liberó o cayó mientras tanto, la apertura falla.
                if (_isDispuesta || !_isConectada)
                    throw new InvalidOperationException("Conexión cerrada.");
            }

            // Cada shell es un bash distinto: otro $$, mismo padre (el sshd de la conexión). Se cuenta en ShellsAbiertos con su canal
            // ya puesto, para que quien lo vea contado lo vea con él: contado antes, una prueba que esperaba al recuento y leía
            // CanalActual lo leía vacío. El número del $$ sale de otro contador, el de los shells creados.
            int abiertos = Interlocked.Increment(ref _shellsCreados);
            CanalActual = new CanalFalso(guion, tamanoTrozo, Comandos, login, retrasoLogin, TextoLogin, IsSaleAlAbrir, ComandosConDirectorio, Lanzamientos)
            {
                PathLogin = PathLogin,
                BytesPathLogin = BytesPathLogin,
                HomeShell = HomeShell,
                HomeLogin = HomeLogin,
                RuidoAntesCapturaPath = RuidoAntesCapturaPath,
                RuidoTrasCapturaPath = RuidoTrasCapturaPath,
                BashMedido = BashMedido,
                SttyGMedido = SttyGMedido,
                Pid = 4232 + (abiertos * 10),
                IsSinIdentidad = IsSinIdentidad,
                IsBashDeWindows = IsBashDeWindows,
                RespuestaSinBash = RespuestaSinBash,
                RespuestaConPty = RespuestaConPty
            };
            _ = Interlocked.Increment(ref _shellsAbiertos);
            AlContarShell?.Invoke();
            if (IsCaeTrasAbrirShell)
                Caer();
            return CanalActual;
        }

        // Desde ahora escribir en el canal del shell no vuelve hasta que se libera la conexión, y entonces falla: como
        // SSH.NET (parcheado en externo/SSH.NET) con el envío TCP lleno porque el servidor no lee, la ventana del canal
        // agotada o una renegociación de claves sin respuesta. Cerrar solo el canal no la desbloquea, y el propio cierre
        // espera hasta entonces (Channel.Close necesita el candado de escritura de la sesión para enviar EOF y CLOSE).
        public void ColgarEscrituras() => CanalActual?.ColgarEscrituras(_liberada);

        // La siguiente apertura del shell falla porque la conexión cae a mitad.
        public void CaerAlAbrirShell() => _isCaidaAlAbrirShell = true;

        // Simula una caída de red: la conexión deja de estar activa y el canal se cierra.
        public void Caer()
        {
            _isConectada = false;
            CanalActual?.Cerrar();
        }

        // Caída como la de SSH.NET con un TCP muerto: la conexión deja de estar activa, pero el canal del shell no se
        // entera (Leer sigue bloqueado y nunca devuelve 0) y escribir en él falla. Ni liberar la conexión lo cierra:
        // solo SesionShell puede descartarlo.
        public void CaerSinCerrarCanal()
        {
            _isCanalHuerfano = true;
            _isConectada = false;
            CanalActual?.Zombificar();
        }

        public void Dispose()
        {
            _isDispuesta = true;
            if (_isCanalHuerfano)
                _isConectada = false;
            else
                Caer();
            _liberada.Set();
        }
    }

    public sealed class CanalFalso : ICanalShell
    {
        private readonly BlockingCollection<byte[]> _salida = [];
        private string? _marcadorRecuperacionPendiente;
        private string? _marcadorReenvioPendiente;
        private int _marcadoresReenvioEmitidos;
        private readonly Lock _candado = new();
        private readonly List<byte> _linea = [];
        private readonly Func<string, RespuestaFalsa> _guion;
        private readonly int _tamanoTrozo;
        private readonly ConcurrentQueue<string> _comandos;
        private readonly ConcurrentQueue<string>? _comandosConDirectorio;
        private readonly ConcurrentQueue<LanzamientoFalso>? _lanzamientos;
        private readonly Queue<string> _bufferInterno = new();
        private readonly LoginFalsoEnum _login;
        private readonly Timer? _finLogin;
        private byte[]? _trozoActual;
        private int _desplazamiento;
        private RespuestaFalsa? _enCurso;
        private string? _idEnCurso;
        private int _sigints;
        private int _marcadoresInicializacion;
        private int _sincronizaciones;
        private bool _isEnLogin;
        private bool _isReadPendiente;
        private volatile bool _isZombi;
        private volatile bool _isDispuesto;
        private int _escriturasColgadas;
        private int _escriturasTrasCerrar;
        private int _escriturasEnCurso;
        private int _escriturasRetenidas;
        private int _cierresConEscrituraEnCurso;
        private int _ctrlCConOtrosBytes;
        private TimeSpan _ventanaTragarTrasCtrlC;
        private Timer? _finTragarTrasCtrlC;
        private bool _isTragando;
        private int _lineasTragadas;
        private int _isComerBase64;
        private bool _isRetencionArmada;
        private bool _isRetencionHastaCtrlC;
        private List<string>? _salidaRetenida;
        private int _emisionesRetenidas;
        private int _lineasRecibidas;
        private volatile bool _isEscrituraRechazada;
        private ManualResetEventSlim? _liberacionEscrituras;
        private ManualResetEventSlim? _retencionEscrituras;
        private ManualResetEventSlim? _confirmacionCierre;
        private string? _identidadActual;
        private string _testigo = "";
        private int _lineasEnShellAjeno;

        // Centinela del canal ('#' y 32 hexadecimales), tomado de la primera cola que lo lleva; las líneas que llegan mientras
        // un comando que no lee está en curso (lo que el terminal guarda), las que cuenta la cola que espera el centinela y
        // el recuento que imprimirá la cola al terminar.
        private string? _centinela;
        private bool _isLecturaUnica;
        private readonly Queue<string> _pendientesTerminal = new();
        private int _contadasEnEspera;
        private bool _isVaciaPendiente;
        private int _lineasDescartadas;

        // La cola (T) que espera: el id de su línea (su recuento sale con él) y el nonce de su envío (las líneas de la carga y
        // de los datos que nadie leyó no se cuentan).
        private string? _idEspera;
        private string? _nonceEspera;

        // La red del prompt (G): fijada con la línea de la red; en cada vuelta al prompt (tras cada cola que termina, tras una línea que
        // el Ctrl+C aborta) imprime su marca y descarta hasta '##<centinela>'.
        private bool _isRed;
        private string _idRed = "";
        // El id de la orden cuya cola quedó viva y lee junto a quien espere.
        private string? _idColaViva;
        private bool _isRedPendiente;
        private int _contadasRed;
        private bool _isVaciaRed;

        // El envío de un comando cuya carga (y directorio y datos) se está leyendo tras su línea principal.
        private EnvioFalso? _envio;

        private sealed class EnvioFalso(string linea, string id, string nonce, int longitud)
        {
            public string Linea { get; } = linea;
            public string Id { get; } = id;
            public string Nonce { get; } = nonce;
            public int Longitud { get; } = longitud;
            public StringBuilder Base64 { get; } = new();
            public int Fase { get; set; }
            public string? Esperado { get; set; }
            public string? Texto { get; set; }
            public bool IsConDatos { get; set; }
            public StringBuilder Datos { get; } = new();
            public StringBuilder Script { get; } = new();
            public StringBuilder Argumentos { get; } = new();
        }

        public CanalFalso(Func<string, RespuestaFalsa> guion, int tamanoTrozo, ConcurrentQueue<string> comandos, LoginFalsoEnum login = LoginFalsoEnum.Instantaneo, TimeSpan retrasoLogin = default, string? textoLogin = null, bool isSaleAlAbrir = false, ConcurrentQueue<string>? comandosConDirectorio = null, ConcurrentQueue<LanzamientoFalso>? lanzamientos = null)
        {
            _comandosConDirectorio = comandosConDirectorio;
            _lanzamientos = lanzamientos;
            _guion = guion;
            _tamanoTrozo = tamanoTrozo;
            _comandos = comandos;
            _login = login;
            Emitir("Bienvenido al servidor de pruebas\r\n");
            if (textoLogin is not null)
                Emitir(textoLogin);
            if (isSaleAlAbrir)
            {
                Cerrar();
                return;
            }

            if (login == LoginFalsoEnum.Instantaneo)
                return;

            _isEnLogin = true;
            _finLogin = new Timer(_ => TerminarLogin(), null, retrasoLogin, Timeout.InfiniteTimeSpan);
        }

        public int MarcadoresInicializacion => Volatile.Read(ref _marcadoresInicializacion);
        public string PathLogin { get; init; } = "/usr/local/bin:/usr/bin:/bin";
        public byte[]? BytesPathLogin { get; init; }
        public string? HomeShell { get; init; } = "/home/ana";
        public string HomeLogin { get; init; } = "/home/ana";
        public string RuidoAntesCapturaPath { get; init; } = "";
        public string RuidoTrasCapturaPath { get; init; } = "";
        public string BashMedido { get; init; } = "/usr/bin/bash";
        public string SttyGMedido { get; init; } = SttyG;

        // $$ y $PPID del bash del canal (los que imprime la captura) y si la imprime (un shell que no la entiende).
        public int Pid { get; init; } = 4242;
        public int PidPadre { get; init; } = 4200;
        public bool IsSinIdentidad { get; init; }
        public bool IsBashDeWindows { get; init; }
        public string? RespuestaSinBash { get; init; }

        // Un bash cuyo terminal o perfil escribe RespuestaConPty al recibir lo primero (secuencias de ConPTY, una cabecera como
        // la de cmd o PowerShell...) y después se comporta como bash: sin falsos positivos de Windows.
        public string? RespuestaConPty { get; init; }
        private int _isConPtyEmitido;

        // Lo que imprimiría "$$ $PPID ${__NS_TESTIGO-}" en el shell que ejecuta ahora las líneas: el del canal (con el
        // testigo que guardó la captura) o otro.
        public string IdentidadActual => Volatile.Read(ref _identidadActual) ?? $"{Pid} {PidPadre} {Volatile.Read(ref _testigo)}";

        // Líneas cuya comprobación de identidad no coincidió con el shell que las ejecutó.
        public int LineasEnShellAjeno => Volatile.Read(ref _lineasEnShellAjeno);

        // Líneas que las colas leyeron y descartaron mientras esperaban el centinela (sin ejecutarlas).
        public int LineasDescartadas => Volatile.Read(ref _lineasDescartadas);
        public ConcurrentQueue<string> Inicializaciones { get; } = new();

        // Líneas de captura que ejecutó el shell (llevan el resto de la preparación y el directorio de trabajo).
        public ConcurrentQueue<string> Capturas { get; } = new();

        // El directorio que llevaba delante cada comando que depende de él (ConstructorComando.EscribirComando), en orden.
        public ConcurrentQueue<string> DirectoriosEsperados { get; } = new();

        // Los datos que leyó el lector de cada escritura por el shell (los que van detrás de la carga), en orden.
        public ConcurrentQueue<byte[]> DatosRecibidos { get; } = new();

        // El estado del terminal que da 'stty -g' en la línea de las rutas.
        public const string SttyG = "500:5:bf:8a3b:3:1c:7f:15:4:0:1:0:11:13:1a:0:12:f:17:16:0:0:0";
        public int Sincronizaciones => Volatile.Read(ref _sincronizaciones);

        public bool IsCerrado => _salida.IsAddingCompleted;
        public bool IsDispuesto => _isDispuesto;
        public int SigintsRecibidos => Volatile.Read(ref _sigints);
        public int EscriturasColgadas => Volatile.Read(ref _escriturasColgadas);

        // Intentos de escribir con el canal ya cerrado.
        public int EscriturasTrasCerrar => Volatile.Read(ref _escriturasTrasCerrar);

        // Lo que tarda en empezar la cola de ColaHuerfana desde el Ctrl+C.
        public TimeSpan RetrasoColaHuerfana { get; set; } = TimeSpan.FromMilliseconds(60);

        // Las que ya han empezado a leer.
        public int ColasHuerfanasLeyendo => Volatile.Read(ref _colasHuerfanasLeyendo);

        private int _colasHuerfanasLeyendo;

        // Lo que tarda en salir el marcador de una línea de recuperación, que el shell ya ha ejecutado (un servidor lento).
        public TimeSpan RetrasoMarcadorRecuperacion { get; set; }

        // Servidor lento tras Ctrl+C, con el orden fijado por los mensajes y no por un retraso: el marcador de la primera línea
        // de recuperación sale cuando llega la segunda (el reenvío), y el del reenvío, justo después del primer texto que
        // contenga DisparoMarcadorReenvio (p. ej. la pregunta del comando siguiente).
        public bool IsMarcadoresRecuperacionEnOrden { get; set; }
        public string DisparoMarcadorReenvio { get; set; } = string.Empty;

        // Marcadores de reenvío ya emitidos tras su disparo.
        public int MarcadoresReenvioEmitidos => Volatile.Read(ref _marcadoresReenvioEmitidos);

        // Trozos de salida que el lector aún no ha tomado.
        public int TrozosSalidaPendientes => _salida.Count;

        // Líneas completas recibidas por el canal (las tragadas también cuentan).
        public int LineasRecibidas => Volatile.Read(ref _lineasRecibidas);

        // Líneas que se tragó un proceso que tardaba en morir tras el Ctrl+C (TragarTrasCtrlCDurante).
        public int LineasTragadas => Volatile.Read(ref _lineasTragadas);

        // Escrituras que llevaban Ctrl+C junto a otros bytes.
        public int CtrlCConOtrosBytes => Volatile.Read(ref _ctrlCConOtrosBytes);

        // Escrituras retenidas por RetenerEscrituras (cuentan aunque ya se hayan soltado).
        public int EscriturasRetenidas => Volatile.Read(ref _escriturasRetenidas);

        // Veces que se empezó a cerrar el canal con una escritura aún dentro: con SSH.NET, los datos de esa escritura
        // podrían salir después del CLOSE y OpenSSH cortaría la conexión.
        public int CierresConEscrituraEnCurso => Volatile.Read(ref _cierresConEscrituraEnCurso);

        // La próxima lectura que tenga algo que leer deja estos datos en el destino y lanza este error, como un canal que cae a
        // mitad de una lectura; antes llama a AlFallar en el hilo que lee (el lector del shell, que no hereda el contexto de la
        // prueba: p. ej. para poner allí una captura del pool).
        public sealed record FalloLectura(byte[] Datos, Exception Error, Action AlFallar);

        private FalloLectura? _falloSiguienteLectura;

        public FalloLectura? FalloSiguienteLectura
        {
            get => Volatile.Read(ref _falloSiguienteLectura);
            set => Volatile.Write(ref _falloSiguienteLectura, value);
        }

        public int Leer(Span<byte> destino)
        {
            if (_trozoActual is null)
            {
                if (!_salida.TryTake(out byte[]? trozo, Timeout.Infinite))
                    return 0;

                _trozoActual = trozo;
                _desplazamiento = 0;
            }

            if (Interlocked.Exchange(ref _falloSiguienteLectura, null) is { } fallo)
            {
                fallo.AlFallar();
                fallo.Datos.AsSpan(0, Math.Min(fallo.Datos.Length, destino.Length)).CopyTo(destino);
                throw fallo.Error;
            }

            int cantidad = Math.Min(destino.Length, _trozoActual.Length - _desplazamiento);
            _trozoActual.AsSpan(_desplazamiento, cantidad).CopyTo(destino);
            _desplazamiento += cantidad;
            if (_desplazamiento == _trozoActual.Length)
                _trozoActual = null;
            return cantidad;
        }

        // Escrituras que recibió el canal (comandos, entradas, Ctrl+C...), aceptadas o no.
        public int EscriturasRecibidas => Volatile.Read(ref _escriturasRecibidas);

        private int _escriturasRecibidas;

        public void Escribir(ReadOnlySpan<byte> datos)
        {
            _ = Interlocked.Increment(ref _escriturasRecibidas);
            _ = Interlocked.Increment(ref _escriturasEnCurso);
            try
            {
                EscribirEnCurso(datos);
            }
            finally
            {
                _ = Interlocked.Decrement(ref _escriturasEnCurso);
            }
        }

        private void EscribirEnCurso(ReadOnlySpan<byte> datos)
        {
            if (Volatile.Read(ref _liberacionEscrituras) is { } liberacion)
            {
                _ = Interlocked.Increment(ref _escriturasColgadas);
                if (!liberacion.Wait(EsperasPrueba.LimiteShell))
                    throw new TimeoutException("La prueba no soltó la escritura colgada.");
                throw new InvalidOperationException("Client not connected.");
            }

            if (Volatile.Read(ref _retencionEscrituras) is { } retencion)
            {
                _ = Interlocked.Increment(ref _escriturasRetenidas);
                if (!retencion.Wait(EsperasPrueba.LimiteShell))
                    throw new TimeoutException("La prueba no soltó la escritura retenida.");
            }

            if (_isEscrituraRechazada)
                throw new InvalidOperationException("The channel is closed.");

            if (RespuestaConPty is { } conPty && Interlocked.Exchange(ref _isConPtyEmitido, 1) == 0)
                Emitir(conPty);

            lock (_candado)
            {
                if (IsCerrado)
                {
                    _ = Interlocked.Increment(ref _escriturasTrasCerrar);
                    throw new InvalidOperationException("Canal cerrado.");
                }

                if (_isZombi)
                    throw new InvalidOperationException("La conexión del canal se cayó.");

                if (datos.Length > 1 && datos.Contains((byte)0x03))
                    _ = Interlocked.Increment(ref _ctrlCConOtrosBytes);

                foreach (byte actual in datos)
                {
                    if (IsCerrado)
                        return;

                    if (actual == 0x03)
                    {
                        _ = Interlocked.Increment(ref _sigints);
                        if (_isRetencionHastaCtrlC)
                            SoltarSalidaRetenida();
                        if (_enCurso is not null && _ventanaTragarTrasCtrlC > TimeSpan.Zero)
                        {
                            _isTragando = true;
                            _finTragarTrasCtrlC = new Timer(_ => MorirTrasTragar(), null, _ventanaTragarTrasCtrlC, Timeout.InfiniteTimeSpan);
                        }
                        else
                            CtrlC();
                    }
                    else if (actual == (byte)'\n')
                    {
                        ProcesarLinea(Encoding.UTF8.GetString(CollectionsMarshal.AsSpan(_linea)));
                        _linea.Clear();
                    }
                    else
                        _linea.Add(actual);
                }
            }
        }

        public void Zombificar() => _isZombi = true;

        public void ColgarEscrituras(ManualResetEventSlim liberacion) => Volatile.Write(ref _liberacionEscrituras, liberacion);

        // Desde ahora escribir no vuelve hasta que se suelta la retención y entonces la escritura se completa: como SSH.NET
        // con un servidor que deja de leer un rato (congelado y luego reanudado, o un proceso con el terminal en modo raw
        // que tarda en leer) y después acepta los datos.
        public void RetenerEscrituras(ManualResetEventSlim retencion) => Volatile.Write(ref _retencionEscrituras, retencion);

        // Desde ahora escribir falla sin que la lectura se entere y con la conexión viva: el servidor cerró el canal y la
        // bomba aún no ha visto el cierre (ShellStream ya liberado al escribir, Read aún sin devolver 0).
        public void RechazarEscrituras() => _isEscrituraRechazada = true;

        // Desde ahora, tras un Ctrl+C el proceso en curso tarda 'ventana' en morir y se traga todo lo que llegue mientras tanto: como
        // 'sudo <cmd>' con use_pty, que reenvía al hijo lo que llega mientras termina, o 'sudo' pidiendo la contraseña con
        // pam_faildelay (CentOS Stream 10: tarda en salir hasta unos 2,8 s, medido), que lo toma por contraseñas. El shell vuelve a su
        // prompt cuando el proceso muere.
        public void TragarTrasCtrlCDurante(TimeSpan ventana)
        {
            lock (_candado)
                _ventanaTragarTrasCtrlC = ventana;
        }

        private void MorirTrasTragar()
        {
            lock (_candado)
            {
                _isTragando = false;
                CtrlC();
            }
        }

        // Otro proceso que lee del terminal se come la próxima línea de la carga de un envío ("#<nonce>:…").
        public void ComerSiguienteLineaDelBase64() => Volatile.Write(ref _isComerBase64, 1);

        // Desde el próximo envío (la línea del centinela que lo abre), lo que imprime el shell no le llega a native_ssh hasta
        // que el canal recibe Ctrl+C, y entonces le llega entero y en orden, antes de procesar el Ctrl+C: como un servidor
        // lento o una red que retrasa la salida, con el que la cancelación de ese envío llega a la sesión antes que el
        // recuento de la cola anterior y su marca de inicio (sin esperas ni carreras en la prueba).
        public void RetenerSalidaDesdeElSiguienteEnvioHastaCtrlC()
        {
            lock (_candado)
                _isRetencionArmada = _isRetencionHastaCtrlC = true;
        }

        // Lo mismo, hasta que la prueba la suelta (SoltarSalida), llegue o no un Ctrl+C.
        public void RetenerSalidaDesdeElSiguienteEnvio()
        {
            lock (_candado)
                _isRetencionArmada = true;
        }

        // El comando en curso acaba ahora, con este código, sin que nadie le haya escrito nada.
        public void AcabarElComandoEnCurso(int codigo)
        {
            lock (_candado)
            {
                string id = _idEnCurso ?? throw new InvalidOperationException("No hay ningún comando en curso.");
                _enCurso = null;
                _idEnCurso = null;
                EmitirConMarcador("", id, codigo, nonce: _nonceEspera);
            }
        }

        public void SoltarSalida()
        {
            lock (_candado)
                SoltarSalidaRetenida();
        }

        // Trozos de salida retenidos desde el siguiente envío (cuentan aunque ya se hayan soltado).
        public int EmisionesRetenidas => Volatile.Read(ref _emisionesRetenidas);

        // Con el candado del canal.
        private void SoltarSalidaRetenida()
        {
            if (_salidaRetenida is not { } retenida)
                return;

            _salidaRetenida = null;
            foreach (string texto in retenida)
                Emitir(texto);
        }

        // Desde ahora Dispose no vuelve hasta la confirmación: como SSH.NET esperando el CLOSE de un servidor cuyo bash no
        // muere al perder el terminal.
        public void RetenerCierre(ManualResetEventSlim confirmacion) => Volatile.Write(ref _confirmacionCierre, confirmacion);

        public void Cerrar()
        {
            lock (_candado)
                if (!IsCerrado)
                    _salida.CompleteAdding();
        }

        public void Dispose()
        {
            if (Volatile.Read(ref _escriturasEnCurso) > 0)
                _ = Interlocked.Increment(ref _cierresConEscrituraEnCurso);
            _isDispuesto = true;
            // Con tope: una prueba que falla antes de soltarlas dejaba el cierre del canal esperando para siempre.
            if (Volatile.Read(ref _liberacionEscrituras) is { } liberacion && EscriturasColgadas > 0 && !liberacion.Wait(EsperasPrueba.LimiteShell))
                throw new TimeoutException("La prueba no soltó las escrituras colgadas antes de cerrar el canal.");
            if (Volatile.Read(ref _confirmacionCierre) is { } confirmacion && !confirmacion.Wait(EsperasPrueba.LimiteShell))
                throw new TimeoutException("La prueba no confirmó el cierre del canal retenido.");
            _finLogin?.Dispose();
            _finTragarTrasCtrlC?.Dispose();
            Cerrar();
        }

        private void TerminarLogin()
        {
            lock (_candado)
            {
                if (IsCerrado || !_isEnLogin)
                    return;

                _isEnLogin = false;
                if (_login == LoginFalsoEnum.ComeInicializacion)
                {
                    _bufferInterno.Clear();
                    return;
                }

                // readline del login lee y ejecuta la línea del exec; el resto queda en el búfer del bash nuevo.
                _ = _bufferInterno.TryDequeue(out _);
                Drenar();
            }
        }

        // Ejecuta lo que bash ya tiene en su búfer interno mientras ningún 'read' ni comando espere entrada.
        private void Drenar()
        {
            while (!_isReadPendiente && !_isRedPendiente && _enCurso is null && _bufferInterno.TryDequeue(out string? linea))
                EjecutarLinea(linea);
        }

        // Cuándo llegó el último Ctrl+C (Stopwatch.GetTimestamp).
        public long InstanteCtrlC => Volatile.Read(ref _instanteCtrlC);

        private long _instanteCtrlC;

        private void CtrlC()
        {
            Volatile.Write(ref _instanteCtrlC, Stopwatch.GetTimestamp());
            // El núcleo vacía la entrada pendiente del terminal al convertir Ctrl+C en SIGINT (sin 'stty noflsh').
            _pendientesTerminal.Clear();
            if (_enCurso is null && (_isReadPendiente || _isRedPendiente))
            {
                // Ctrl+C aborta la cola o la red que esperaba el centinela: no da recuento, y el shell vuelve a su prompt.
                _isReadPendiente = false;
                _isRedPendiente = false;
                if (_isRed)
                    IniciarRed();
                return;
            }

            if (_enCurso is not { } enCurso || enCurso.Comportamiento == ComportamientoFalsoEnum.IgnoraCtrlC)
                return;

            string id = _idEnCurso!;
            _enCurso = null;
            _idEnCurso = null;
            if (enCurso.TrasCtrlC is { } tras)
                Emitir(tras);
            switch (enCurso.Comportamiento)
            {
                // El Ctrl+C lo recibe el shell anidado, que vuelve a su propio prompt: el de la sesión no imprime nada.
                case ComportamientoFalsoEnum.AbreShellAnidado:
                    Volatile.Write(ref _identidadActual, $"{Pid + 1000} {Pid + 999} ");
                    break;
                case ComportamientoFalsoEnum.AbreShellSinTestigo:
                    Volatile.Write(ref _identidadActual, $"{Pid} {PidPadre} ");
                    break;
                case ComportamientoFalsoEnum.AcabaConCtrlC:
                    EmitirConMarcador("", id, enCurso.Codigo, nonce: _nonceEspera);
                    break;
                case ComportamientoFalsoEnum.OtroShellTrasElPrompt:
                    IniciarRed();
                    Volatile.Write(ref _identidadActual, $"{Pid + 1000} {Pid + 999} ");
                    break;
                case ComportamientoFalsoEnum.ColaVivaJuntoALaRed:
                    Emitir($"__NSX_{id}_{enCurso.Codigo}__\n");
                    _idColaViva = id;
                    IniciarRed();
                    break;
                case ComportamientoFalsoEnum.ColaHuerfana:
                    IniciarRed();
                    _ = Task.Delay(RetrasoColaHuerfana).ContinueWith(tarea =>
                    {
                        lock (_candado)
                        {
                            Emitir($"__NSX_{id}_{MarcadorFin.CodigoShellAnidado}__\n");
                            _idColaViva = id;
                        }

                        _ = Interlocked.Increment(ref _colasHuerfanasLeyendo);
                    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                    break;
                // Muere y bash abandona la línea: el shell vuelve a su prompt.
                case ComportamientoFalsoEnum.Colgado:
                case ComportamientoFalsoEnum.ColgadoSinInicio:
                case ComportamientoFalsoEnum.PideEntrada:
                case ComportamientoFalsoEnum.Normal:
                case ComportamientoFalsoEnum.IgnoraCtrlC:
                case ComportamientoFalsoEnum.Salir:
                case ComportamientoFalsoEnum.TerminaEnShellAnidado:
                case ComportamientoFalsoEnum.ResponderYSalir:
                case ComportamientoFalsoEnum.AbandonaLaLinea:
                default:
                    if (_isRed)
                        IniciarRed();
                    break;
            }
        }

        // Línea recibida por el canal (lo que el TTY entrega al shell).
        private void ProcesarLinea(string linea)
        {
            _ = Interlocked.Increment(ref _lineasRecibidas);
            if (_isRetencionArmada && _centinela is { } abre && linea == abre)
            {
                _isRetencionArmada = false;
                _salidaRetenida = [];
            }

            if (_isTragando)
            {
                _ = Interlocked.Increment(ref _lineasTragadas);
                return;
            }

            // Otro proceso que lee del terminal se come una línea de la carga de un envío.
            if (IsLineaCarga(linea, ':') && Interlocked.Exchange(ref _isComerBase64, 0) == 1)
                return;

            if (_isEnLogin)
            {
                _bufferInterno.Enqueue(linea);
                return;
            }

            if (_enCurso is not null)
            {
                if (_enCurso.Comportamiento == ComportamientoFalsoEnum.PideEntrada)
                {
                    string respuestaEntrada = _enCurso.TrasEntrada ?? $"recibido:{linea}\n";
                    _enCurso = null;
                    EmitirConMarcador(respuestaEntrada, _idEnCurso!, 0);
                    _idEnCurso = null;
                }
                else
                    // Un comando que no lee: la línea se queda en el terminal hasta que alguien la lea.
                    _pendientesTerminal.Enqueue(linea);

                Drenar();
                return;
            }

            // Se la lleva la cola que quedó viva, que sale con ella: quien esperaba sigue esperando.
            if (_idColaViva is { } viva && _centinela is { } suyo && linea == "#" + suyo)
            {
                _idColaViva = null;
                Emitir($"__NSN_{viva}_0__\n");
                return;
            }

            // Cada marcador va seguido de la espera del centinela (la cola, T): las líneas hasta él son datos, no órdenes.
            if (_isReadPendiente)
            {
                LeerEnEspera(linea);
                Drenar();
                return;
            }

            // Después, en el prompt, la red (G) descarta hasta '##<centinela>'.
            if (_isRedPendiente)
            {
                LeerEnRed(linea);
                Drenar();
                return;
            }

            _bufferInterno.Enqueue(linea);
            Drenar();
        }

        // '#<nonce>' y el carácter de la línea de la carga (':'), de su fin ('.'), del directorio ('/'), de los datos ('=') o
        // de su fin ('!').
        private static bool IsLineaCarga(string linea, char tipo) =>
            linea.Length > MarcadorFin.LongitudId + 1 && linea[0] == '#' && linea[MarcadorFin.LongitudId + 1] == tipo && char.IsAsciiHexDigitLower(linea[1]);

        private void EjecutarLinea(string linea)
        {
            if (_envio is not null)
            {
                LeerCarga(linea);
                return;
            }

            // Una línea que empieza por '#' (el centinela sin ninguna cola esperándolo) es un comentario: no hace nada.
            AnotarCentinela(linea);
            if (RespuestaSinBash is { } respuesta && linea.TrimStart(' ').StartsWith("exec ", StringComparison.Ordinal) && linea.Contains(" bash --noediting", StringComparison.Ordinal))
            {
                // El eco del terminal (aún sin 'stty -echo') y la respuesta del shell de login, que sale.
                Emitir($"{linea}\r\n{respuesta}\r\n");
                Cerrar();
            }
            else if (linea.StartsWith("PS1=", StringComparison.Ordinal))
            {
                Inicializaciones.Enqueue(linea);
                _ = Interlocked.Increment(ref _marcadoresInicializacion);
                EmitirConMarcador("", ExtraerId(linea), 0, isLecturaUnica: true);
            }
            else if (linea.StartsWith("command printf '%s_%s_%d__\\n' '__NSX'", StringComparison.Ordinal) && linea.Contains("command read -r __ns_d", StringComparison.Ordinal))
            {
                // La sincronización: su marcador y una sola línea leída.
                _ = Interlocked.Increment(ref _sincronizaciones);
                EmitirConMarcador("", ExtraerId(linea), 0, isLecturaUnica: true);
            }
            else if (linea.Contains("\"$PATH\" | command base64", StringComparison.Ordinal))
            {
                // Lo que bash imprime para la línea: el base64 entre los marcadores de la captura, o a secas si la línea
                // no los pide (formato anterior). Sin cola: lo siguiente es la línea de las rutas.
                Capturas.Enqueue(linea);
                string id = ExtraerId(linea);
                string base64 = Convert.ToBase64String(BytesPathLogin ?? Encoding.UTF8.GetBytes(PathLogin));
                string captura = linea.Contains("'__NSP'", StringComparison.Ordinal) ? $"__NSP_{id}_\n{base64}\n__NSQ_{id}_\n" : $"{base64}\n";
                // La captura guarda el testigo del canal y solo entonces imprime la identidad.
                const string Asignacion = "declare -r -a __NS_TESTIGO=('";
                int inicioTestigo = linea.IndexOf(Asignacion, StringComparison.Ordinal);
                if (inicioTestigo >= 0)
                {
                    inicioTestigo += Asignacion.Length;
                    Volatile.Write(ref _testigo, linea[inicioTestigo..linea.IndexOf('\'', inicioTestigo)]);
                }

                string identidad = linea.Contains("'__NSI'", StringComparison.Ordinal) && !IsSinIdentidad && inicioTestigo >= 0 ? $"__NSI{(IsBashDeWindows ? "WINDOWS" : string.Empty)}_{id}_{Pid}_{PidPadre}__\n" : "";
                // El $HOME en que empezó (con el salto de línea de 'pwd -P'), o '-' sin él, y el $HOME del login.
                string home = linea.Contains("'__NSH'", StringComparison.Ordinal) ? FabricaFalsa.BloqueHome(id, HomeShell, HomeLogin) : "";
                Emitir($"{RuidoAntesCapturaPath}{identidad}{captura}{home}{RuidoTrasCapturaPath}__NSX_{id}_0__\n");
            }
            else if (linea.Contains("__ns_r=; [[ ${BASH-}", StringComparison.Ordinal))
            {
                // Las rutas de los procesos limpios y el estado del terminal; sin cola. Sudo, el primero de los candidatos que
                // trae la línea (en las pruebas, el stub de ArnesProgramas): como si existiera.
                string id = ExtraerId(linea);
                Emitir($"__NSE_{id}_\n{BashMedido}\n/usr/bin/env\n/usr/bin/base64\n/usr/bin/stty\n{SttyGMedido}\n{PrimeraCandidataSudo(linea)}\nana\n\n__NSF_{id}_\n__NSX_{id}_0__\n");
            }
            else if (linea.StartsWith("( PROMPT_COMMAND= ) 2>/dev/null && PROMPT_COMMAND=(", StringComparison.Ordinal))
            {
                // La red: queda fijada y su comprobación da 0; al volver al prompt, G imprime su marca y espera '##<centinela>'.
                int marca = linea.IndexOf("__NSR ", StringComparison.Ordinal) + "__NSR ".Length;
                _idRed = linea.Substring(marca + linea.AsSpan(marca).IndexOfAny(Hexadecimales), MarcadorFin.LongitudId);
                _isRed = true;
                Emitir($"__NSX_{ExtraerId(linea)}_0__\n");
                IniciarRed();
            }
            else if (linea.StartsWith("\"trap\" - DEBUG; \"eval\" \"$(", StringComparison.Ordinal))
            {
                // La línea principal de un envío: E leerá la carga de las líneas siguientes.
                const string Longitud = "(( ${#p} == ";
                int inicio = linea.IndexOf(Longitud, StringComparison.Ordinal) + Longitud.Length;
                int longitud = int.Parse(linea.AsSpan(inicio, linea.IndexOf(' ', inicio) - inicio), System.Globalization.CultureInfo.InvariantCulture);
                const string Fin = "'\\''#";
                int nonce = linea.IndexOf(Fin, StringComparison.Ordinal) + Fin.Length;
                _envio = new EnvioFalso(linea, ExtraerId(linea), linea.Substring(nonce, MarcadorFin.LongitudId), longitud);
            }
            else if (linea.StartsWith("\"trap\" - DEBUG; ( ", StringComparison.Ordinal))
            {
                // La recuperación: una cola con 130 (999 en otro shell).
                int codigo = CodigoCola(linea, 130);
                string id = ExtraerId(linea);
                if (RetrasoMarcadorRecuperacion > TimeSpan.Zero)
                {
                    _isLecturaUnica = false;
                    IniciarEspera(id, null);
                    _ = Task.Delay(RetrasoMarcadorRecuperacion).ContinueWith(_ =>
                    {
                        lock (_candado)
                            Emitir($"__NSX_{id}_{codigo}__\n");
                    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                }
                else if (!IsMarcadoresRecuperacionEnOrden)
                    EmitirConMarcador("", id, codigo);
                else
                {
                    // bash ya espera el centinela; lo que llega tarde es la salida del marcador.
                    string marcador = $"__NSX_{id}_{codigo}__\n";
                    _isLecturaUnica = false;
                    IniciarEspera(id, null);
                    if (_marcadorRecuperacionPendiente is { } primero)
                    {
                        _marcadorRecuperacionPendiente = null;
                        _marcadorReenvioPendiente = marcador;
                        Emitir(primero);
                    }
                    else
                        _marcadorRecuperacionPendiente = marcador;
                }
            }
        }

        // Una línea tras la principal de un envío: la carga ('#<nonce>:' hasta '#<nonce>.'), que lee E; el directorio
        // ('#<nonce>/'), que lee V; y los datos ('#<nonce>=' hasta '#<nonce>!'), que lee el lector del script. Si algo no
        // cuadra, E no imprime nada: sin marca de inicio, nada se ejecuta y la cola da su marcador.
        private void LeerCarga(string linea)
        {
            EnvioFalso envio = _envio!;
            string prefijo = "#" + envio.Nonce;
            switch (envio.Fase)
            {
                case 0 when linea == prefijo + ".":
                    envio.Fase = 1;
                    if (!TryLeerCarga(envio))
                    {
                        Incompleto(envio);
                        return;
                    }

                    if (envio.Esperado is null)
                        envio.Fase = 2;
                    break;
                case 0 when linea.StartsWith(prefijo + ":", StringComparison.Ordinal):
                    _ = envio.Base64.Append(linea, prefijo.Length + 1, linea.Length - prefijo.Length - 1);
                    return;
                case 0:
                    // Otra línea en medio de la carga (se comió alguna): E sale sin imprimir nada.
                    Incompleto(envio);
                    _isReadPendiente = true;
                    LeerEnEspera(linea);
                    return;
                case 1:
                    envio.Fase = 2;
                    if (linea.StartsWith(prefijo + "/", StringComparison.Ordinal))
                        envio.Esperado = Encoding.UTF8.GetString(Convert.FromBase64String(linea[(prefijo.Length + 1)..]));
                    break;
                case 2 when linea.StartsWith(prefijo + "=", StringComparison.Ordinal):
                    _ = envio.Datos.Append(linea, prefijo.Length + 1, linea.Length - prefijo.Length - 1);
                    return;
                case 2 when linea.StartsWith(prefijo + "%", StringComparison.Ordinal):
                    _ = envio.Script.Append(linea, prefijo.Length + 1, linea.Length - prefijo.Length - 1);
                    return;
                case 2 when linea.StartsWith(prefijo + "&", StringComparison.Ordinal):
                    _ = envio.Argumentos.Append(linea, prefijo.Length + 1, linea.Length - prefijo.Length - 1);
                    return;
                case 2 when linea == prefijo + "!":
                    envio.IsConDatos = false;
                    break;
                default:
                    break;
            }

            if (envio.Fase == 2 && !envio.IsConDatos)
                Completar(envio);
        }

        // La carga entera: '<directorio>\n<nonce>\n<texto>\n<nonce>' en base64 con la longitud de la línea principal.
        private static bool TryLeerCarga(EnvioFalso envio)
        {
            string base64 = envio.Base64.ToString();
            if (base64.Length != envio.Longitud)
                return false;

            string carga = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            string separador = $"\n{envio.Nonce}\n";
            int posicion = carga.IndexOf(separador, StringComparison.Ordinal);
            if (posicion < 0 || !carga.EndsWith("\n" + envio.Nonce, StringComparison.Ordinal))
                return false;

            envio.Esperado = posicion == 0 ? null : carga[..posicion];
            envio.Texto = carga[(posicion + separador.Length)..^(envio.Nonce.Length + 1)];
            // El lanzador de una herramienta va en el texto del comando: lee detrás el script, sus argumentos y sus datos.
            envio.IsConDatos = envio.Texto.Contains(LanzadorFalso, StringComparison.Ordinal);
            return true;
        }

        private void Incompleto(EnvioFalso envio)
        {
            _envio = null;
            EmitirConMarcador("", envio.Id, CodigoCola(envio.Linea, 0), nonce: envio.Nonce);
        }

        // E imprimió el texto: si lo ejecuta el shell del canal (su identidad), la marca de inicio y el comando (con su
        // directorio esperado en ComandosConDirectorio y en DirectorioEnCurso para el guion); si no, nada y la cola da 999.
        private void Completar(EnvioFalso envio)
        {
            _envio = null;
            if (envio.Datos.Length > 0)
                DatosRecibidos.Enqueue(Convert.FromBase64String(envio.Datos.ToString()));
            if (Identidad(envio.Linea, "\"$1 $2 $3\" == '\\''") != IdentidadActual)
            {
                _ = Interlocked.Increment(ref _lineasEnShellAjeno);
                EmitirConMarcador("", envio.Id, CodigoCola(envio.Linea, 0), nonce: envio.Nonce);
                return;
            }

            string texto = envio.Texto!;
            const string Eval = " && \"eval\" '";
            string comando = Desescapar(texto[(texto.LastIndexOf(Eval, StringComparison.Ordinal) + Eval.Length)..^1]);
            // Una herramienta: lo que se "ejecuta" es su script con sus argumentos (los guiones de las pruebas los reconocen así).
            if (comando.Contains(LanzadorFalso, StringComparison.Ordinal))
            {
                string invocacion = comando;
                comando = $"{Encoding.UTF8.GetString(Convert.FromBase64String(envio.Script.ToString()))}\n{Encoding.UTF8.GetString(Convert.FromBase64String(envio.Argumentos.ToString()))}";
                _lanzamientos?.Enqueue(new LanzamientoFalso(invocacion, comando));
            }
            if (envio.Esperado is { } esperado)
                DirectoriosEsperados.Enqueue(esperado);
            _nonceEspera = envio.Nonce;
            _comandosConDirectorio?.Enqueue($"[en {envio.Esperado ?? "-"}]\n{comando}");
            Ejecutar(comando, envio.Id, envio.Linea, envio.Esperado);
        }

        // El directorio esperado del envío cuyo comando está respondiendo el guion en este hilo (null si no depende de él o
        // fuera de un guion): la fijación de ssh_set_cwd es siempre '(( 1 ))' y solo su directorio la distingue. Lo
        // fija Ejecutar justo alrededor de la llamada al guion, que es síncrona: el guion lo lee en el mismo hilo, sin mezclarlo
        // con el de otro canal ni con el de otra prueba.
        [field: ThreadStatic]
        public static string? DirectorioEnCurso { get; private set; }

        // El principio del lanzador de las herramientas (ConstructorComando.LANZADOR).
        private const string LanzadorFalso = "LC_ALL=C; IFS=; n=$1; s=; a=; p=;";

        private static string Desescapar(string texto) => texto.Replace("'\\''", "'", StringComparison.Ordinal);

        private void Ejecutar(string comando, string id, string linea, string? esperado)
        {
            _comandos.Enqueue(comando);
            RespuestaFalsa respuesta;
            DirectorioEnCurso = esperado;
            try
            {
                respuesta = _guion(comando);
            }
            finally
            {
                DirectorioEnCurso = null;
            }

            // La marca de inicio (V): con un código (RespuestaFalsa.CodigoInicio), el comando no se ejecuta; V sale con 1 y,
            // si el shell tiene 'set -e' (Comportamiento Salir), bash lo cierra sin marcador final.
            if (respuesta.CodigoInicio != 0)
            {
                Emitir($"__NSS_{id}_{respuesta.CodigoInicio}__\n");
                if (respuesta.Comportamiento == ComportamientoFalsoEnum.Salir)
                    Cerrar();
                else
                    EmitirConMarcador("", id, CodigoCola(linea, 1), nonce: _nonceEspera);
                return;
            }

            if (respuesta.Comportamiento == ComportamientoFalsoEnum.ColgadoSinInicio)
            {
                _enCurso = respuesta with { Comportamiento = ComportamientoFalsoEnum.Colgado };
                _idEnCurso = id;
                return;
            }

            Emitir($"__NSS_{id}__\n");
            switch (respuesta.Comportamiento)
            {
                case ComportamientoFalsoEnum.Normal:
                    EmitirConMarcador(respuesta.Salida, id, CodigoCola(linea, respuesta.Codigo), nonce: _nonceEspera);
                    break;
                case ComportamientoFalsoEnum.TerminaEnShellAnidado:
                    Volatile.Write(ref _identidadActual, $"{Pid + 1000} {Pid + 999} ");
                    EmitirConMarcador(respuesta.Salida, id, CodigoCola(linea, respuesta.Codigo), nonce: _nonceEspera);
                    break;
                case ComportamientoFalsoEnum.Salir:
                    Cerrar();
                    break;
                case ComportamientoFalsoEnum.ResponderYSalir:
                    EmitirConMarcador(respuesta.Salida, id, respuesta.Codigo);
                    Cerrar();
                    break;
                case ComportamientoFalsoEnum.AbandonaLaLinea:
                    Emitir(respuesta.Salida);
                    IniciarRed();
                    break;
                case ComportamientoFalsoEnum.Colgado:
                case ComportamientoFalsoEnum.ColgadoSinInicio:
                case ComportamientoFalsoEnum.IgnoraCtrlC:
                case ComportamientoFalsoEnum.PideEntrada:
                case ComportamientoFalsoEnum.AbreShellAnidado:
                case ComportamientoFalsoEnum.AbreShellSinTestigo:
                case ComportamientoFalsoEnum.AcabaConCtrlC:
                case ComportamientoFalsoEnum.ColaVivaJuntoALaRed:
                case ComportamientoFalsoEnum.ColaHuerfana:
                case ComportamientoFalsoEnum.OtroShellTrasElPrompt:
                    _enCurso = respuesta;
                    _idEnCurso = id;
                    Emitir(respuesta.Salida);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(comando), respuesta.Comportamiento, null);
            }
        }

        private void EmitirConMarcador(string salida, string id, int codigo, bool isLecturaUnica = false, string? nonce = null)
        {
            _isLecturaUnica = isLecturaUnica;
            Emitir($"{salida}__NSX_{id}_{codigo}__\n");
            IniciarEspera(id, nonce);
        }

        // Tras el marcador, la cola espera el centinela, leyendo primero lo que el terminal ya tenía.
        private void IniciarEspera(string id, string? nonce)
        {
            _idEspera = id;
            _nonceEspera = nonce;
            _contadasEnEspera = 0;
            _isVaciaPendiente = false;
            _isReadPendiente = true;
            while (_isReadPendiente && _pendientesTerminal.TryDequeue(out string? pendiente))
                LeerEnEspera(pendiente);
        }

        // Una línea leída por la cola que espera el centinela: si termina en él, la espera acaba sin contarla (es el centinela o
        // una línea del protocolo que llegó tras un centinela comido) y la cola imprime su recuento; si es de la carga o de los
        // datos de su envío (lleva su nonce), se salta; si no, se descarta y se cuenta, salvo una línea vacía, que se cuenta
        // solo si llega otra línea que no es el centinela (la vacía justo antes de él la deja el salto que lo precede).
        private void LeerEnEspera(string linea)
        {
            // La cola de la línea de inicialización y de la sincronización consume una sola línea, sea cual sea.
            if (_isLecturaUnica)
            {
                _isReadPendiente = false;
                return;
            }

            if (_centinela is { } centinela && linea.EndsWith(centinela, StringComparison.Ordinal))
            {
                _isReadPendiente = false;
                Emitir($"__NSN_{_idEspera}_{_contadasEnEspera}__\n");
                if (_isRed)
                    IniciarRed();
                return;
            }

            if (_nonceEspera is { } nonce && linea.StartsWith("#" + nonce, StringComparison.Ordinal))
                return;

            if (_isVaciaPendiente)
            {
                _contadasEnEspera++;
                _ = Interlocked.Increment(ref _lineasDescartadas);
            }

            _isVaciaPendiente = linea.Length == 0;
            if (_isVaciaPendiente)
                return;

            _contadasEnEspera++;
            _ = Interlocked.Increment(ref _lineasDescartadas);
        }

        private void IniciarRed()
        {
            _contadasRed = 0;
            _isVaciaRed = false;
            _isRedPendiente = true;
            Emitir($"__NSR_{_idRed}__\n");
        }

        // Una línea leída por la red (G) en el prompt: '##<centinela>' la termina (y da su recuento con el id de ceros si
        // descartó algo); la que termina en el centinela se salta; las demás se descartan y se cuentan como en la cola.
        private void LeerEnRed(string linea)
        {
            if (_centinela is { } centinela && linea == "#" + centinela)
            {
                _isRedPendiente = false;
                if (_contadasRed > 0)
                    Emitir($"__NSN_{ConstructorComando.IdRecuentoRed}_{_contadasRed}__\n");
                return;
            }

            if (_centinela is { } fin && linea.EndsWith(fin, StringComparison.Ordinal))
                return;

            if (_isVaciaRed)
            {
                _contadasRed++;
                _ = Interlocked.Increment(ref _lineasDescartadas);
            }

            _isVaciaRed = linea.Length == 0;
            if (_isVaciaRed)
                return;

            _contadasRed++;
            _ = Interlocked.Increment(ref _lineasDescartadas);
        }

        private static readonly System.Buffers.SearchValues<char> Hexadecimales = System.Buffers.SearchValues.Create("0123456789abcdef");

        // El centinela del canal ('#' y 32 hexadecimales): la primera línea que lo es.
        private void AnotarCentinela(string linea)
        {
            if (_centinela is null && linea.Length == ConstructorComando.LongitudLineaCentinela && linea[0] == '#' && linea.AsSpan(1).IndexOfAnyExcept(Hexadecimales) < 0)
                _centinela = linea;
        }

        private void Emitir(string texto)
        {
            if (_salidaRetenida is { } retenida)
            {
                retenida.Add(texto);
                _ = Interlocked.Increment(ref _emisionesRetenidas);
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(texto);
            for (int i = 0; i < bytes.Length && !IsCerrado; i += _tamanoTrozo)
                _salida.Add(bytes[i..Math.Min(bytes.Length, i + _tamanoTrozo)]);
            if (_marcadorReenvioPendiente is { } reenvio && DisparoMarcadorReenvio.Length > 0 && texto.Contains(DisparoMarcadorReenvio, StringComparison.Ordinal))
            {
                _marcadorReenvioPendiente = null;
                Emitir(reenvio);
                _ = Interlocked.Increment(ref _marcadoresReenvioEmitidos);
            }
        }

        // La identidad literal con que compara la línea ('<pid> <ppid> <testigo>' tras 'prefijo'), o null.
        private static string? Identidad(string linea, string prefijo)
        {
            int inicio = linea.IndexOf(prefijo, StringComparison.Ordinal);
            if (inicio < 0)
                return null;

            inicio += prefijo.Length;
            return linea[inicio..linea.IndexOf('\'', inicio)];
        }

        // Lo que hace la cola de la línea (T): si la identidad con que compara no es la del shell que la ejecuta, su marcador
        // lleva 999.
        private int CodigoCola(string linea, int codigo)
        {
            if (Identidad(linea, "\"$2 $3 $4\" == '\\''") is not { } esperada || esperada == IdentidadActual)
                return codigo;

            _ = Interlocked.Increment(ref _lineasEnShellAjeno);
            return 999;
        }

        // El id del marcador de la línea: "'__NSX' '<id>'" en las de la apertura; "__NSX '\''<id>'\''" en las de los procesos
        // limpios (la cola y la comprobación de la red, entre comillas).
        private static string ExtraerId(string linea)
        {
            const string Apertura = "'__NSX' '";
            const string Limpio = "__NSX '\\''";
            int inicio = linea.IndexOf(Apertura, StringComparison.Ordinal);
            return inicio >= 0 ? linea.Substring(inicio + Apertura.Length, 32) : linea.Substring(linea.IndexOf(Limpio, StringComparison.Ordinal) + Limpio.Length, 32);
        }

        // El primer candidato de sudo de la línea de las rutas ("__ns_sudo=; for __ns_p in '<ruta>' ..."), sin su grafía.
        private static string PrimeraCandidataSudo(string linea)
        {
            const string Bucle = "__ns_sudo=; for __ns_p in '";
            int inicio = linea.IndexOf(Bucle, StringComparison.Ordinal) + Bucle.Length;
            string ruta = linea[inicio..linea.IndexOf('\'', inicio)];
            string anterior;
            do
            {
                anterior = ruta;
                ruta = ruta.Replace("/./", "/", StringComparison.Ordinal).Replace("//", "/", StringComparison.Ordinal);
            }
            while (!string.Equals(anterior, ruta, StringComparison.Ordinal));
            return ruta;
        }
    }
}
