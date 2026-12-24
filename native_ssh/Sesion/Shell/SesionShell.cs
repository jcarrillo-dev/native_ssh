using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Seguridad;

namespace NativeSsh.Sesion.Shell
{
    // Un shell PTY persistente por destino. Bucle async que ejecuta la cola FIFO y un hilo de lectura por canal.
    // Las herramientas de solo lectura usan canales exec sobre la misma conexión TCP, fuera de la cola (EjecutarExecAsync).
    //
    // Conexión compartida: _conexion solo se crea o se sustituye bajo _candadoConexion (ObtenerConexionAsync), tanto
    // desde el bucle como desde los canales exec, así que nunca hay dos TCP a la vez para el destino y ambos pasan por
    // el mismo LimitadorConexiones. Se lee sin candado (volatile) en el camino rápido. Solo se libera una conexión que ya
    // no está conectada (se sustituye) o al cerrar la sesión (DisposeAsync, también bajo el candado); un canal exec que
    // aún la estuviera usando falla con error y no deja nada a medias.
    // El canal del shell queda ligado a la conexión que lo abrió (_conexionDelCanal): al sustituirla se cierra (SSH.NET
    // no siempre lo cierra cuando cae el TCP) y AsegurarShellAsync solo da por bueno un canal de la conexión vigente.
    // Además el adaptador lo cierra en cuanto SSH.NET avisa de la caída (CanalShellSshNet): el comando en curso termina
    // al momento como ShellPerdido y la cola no queda bloqueada hasta su plazo.
    // Tras conectar, SSH.NET no abandona ninguna espera mientras la conexión viva (ConexionSshNet): la apertura del canal
    // del shell se hace fuera del bucle y cada comando la espera solo hasta su propio límite (ObtenerCanalShellAsync).
    // Una escritura al shell que el servidor no acepta (no lee de la conexión y el envío TCP se llena, o la ventana del
    // canal está agotada) no atiende ningún token: solo termina cuando el servidor acepta los datos o cuando se libera la
    // conexión. Liberarla la desbloquea (SSH.NET parcheado en externo/SSH.NET: Session.Dispose no espera más de 1 s al
    // candado de escritura que retiene ese envío y cierra el socket, lo que hace fallar el Send bloqueado), y DisposeAsync
    // lo hace si el bucle no termina al cerrar la sesión. Mientras tanto ssh_input no espera sin límite a ese candado
    // (EnviarEntrada) y el comando en curso avisa de la escritura atascada (SegundosEnEscritura). Si la escritura atascada
    // es la de una entrada, ssh_cancel tampoco espera sin límite: la petición termina como cancelada sin enviar Ctrl+C,
    // diciendo que el proceso sigue (InterrumpirAsync), y la cancelación nunca corre en el hilo de quien la pide
    // (Peticion.SolicitarCancelacion). Ese canal no se vuelve a usar (AbandonarCanal): el candado de escritura, el búfer y
    // la marca de la escritura en curso son de cada canal (ShellAbierto), así que el siguiente comando abre un shell nuevo
    // sin esperar a esa entrada, y el viejo se cierra cuando ella termina.
    // La cola de cada comando y la línea de recuperación tras Ctrl+C comprueban que las ejecuta el bash de la sesión ($$,
    // $PPID y el testigo aleatorio del canal, IdentidadShell): si las ejecuta otro (un shell interactivo anidado que dejó el
    // comando y que Ctrl+C no termina: sudo -i, su -, ssh a otra máquina, bash -i; o uno que sustituyó al de la sesión con
    // exec), el canal se cierra y se dice, para que los comandos siguientes no se ejecuten dentro de él como otro usuario
    // o en otra máquina. Un 'exec bash' o 'exec sh' del usuario también cierra el canal (lado seguro: el testigo no pasa al
    // programa del exec).
    // Un canal exec cuenta para el cupo (MaxCanalesExecSimultaneos) hasta que el servidor lo cierra de verdad (o cae la
    // conexión), aunque la operación ya haya fallado por su plazo local, su tope o una cancelación: cerrar un canal espera
    // el CLOSE del servidor (ConexionSshNet), y OpenSSH no lo envía, ni libera la plaza de su MaxSessions, hasta que
    // termina el proceso de la sesión (uno que no escribe vive hasta su plazo remoto, N s y 2 más si ignora TERM).
    public sealed partial class SesionShell : IAsyncDisposable
    {
        public const int TamanoBloqueLectura = 16 * 1024;
        public const int CodigoCanalCerrado = int.MinValue;

        // Canales exec simultáneos por conexión (más el canal del shell): muy por debajo del MaxSessions 10 de OpenSSH
        // y de SSH.NET. Los que pasen del cupo esperan su turno dentro de su timeout, salvo los de una interrupción (_cupoInterrupcion).
        public const int MaxCanalesExecSimultaneos = 4;

        // __NS_CWD viaja en base64 en la línea de captura del TTY (ConstructorComando.EscribirCapturaPath; máximo 4095 bytes por línea).
        public const int MaxBytesDirectorioTrabajo = 1024;

        private static readonly TimeSpan MargenLimiteLocalExec = TimeSpan.FromSeconds(3);

        // Base64 del PATH del login: muy por encima de cualquier PATH real.
        private const int MaxBytesCapturaPath = 16 * 1024;

        // Sin respuesta a la inicialización en este tiempo, se reenvía una vez (un login lento pudo consumir la línea);
        // cuenta dentro de TimeoutInicializacionShell, como la sincronización que sigue al reenvío (ver AbrirShellAsync).
        private static readonly TimeSpan ReenvioInicializacion = TimeSpan.FromSeconds(2);

        // Lo que quien cierra el canal del shell espera a que el servidor confirme el cierre (lo que hacía SSH.NET con su
        // ChannelCloseTimeout por defecto); después el cierre sigue en segundo plano.
        private static readonly TimeSpan EsperaCierreCanalShell = TimeSpan.FromSeconds(1);

        // Lo que ssh_input espera a que termine la escritura en curso en el shell (otra entrada o el envío de un comando)
        // antes de rechazar la suya, y cada cuánto comprueba su token y el cierre de la sesión mientras tanto.
        private static readonly TimeSpan EsperaMaxCandadoEntrada = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan IntervaloCandadoEntrada = TimeSpan.FromMilliseconds(50);

        // Lo que ejecuta el shell sin perfil (ssh_reset_shell con sinPerfil=true, RC1) con una petición 'exec' sobre el
        // pseudoterminal: el servidor lo pasa al shell del usuario con '-c' (sin login, así que sin .profile), y el bash que
        // queda no lee .bashrc. El resto es igual que con el shell de login: la misma inicialización (su 'exec bash' sustituye
        // este bash por otro igual), cola, centinela, comprobación del modo solo lectura y guardarSalida. Límites: un
        // ForceCommand del servidor sustituye el comando (el shell es entonces el de siempre, con su perfil), y un bash
        // compilado con SSH_SOURCE_BASHRC (medido en Debian 13, CentOS Stream 10 y UBI 9) lee .bashrc al ejecutar el '-c' que
        // lanza sshd, como en los canales exec de las herramientas de lectura: lo que el .bashrc haga antes de su comprobación
        // de shell interactivo (en Debian) o entero (en la familia Red Hat, cuyo .bashrc de serie no la tiene) también se
        // ejecuta aquí; un 'exit' ahí cierra este shell y los canales exec, y no se puede reparar desde native_ssh con ese
        // usuario.
        // 'env -u ENV', como el 'exec' de la inicialización (ConstructorComando.EscribirInicializacion): con POSIXLY_CORRECT
        // y ENV en el entorno que llega sin login (SetEnv de sshd, ~/.ssh/environment, PAM, o lo que exporte ese .bashrc),
        // este bash, que es interactivo, arrancaría en modo POSIX y leería el archivo de $ENV: sus alias alcanzan las líneas
        // de la apertura, que este bash lee antes de sustituirse (con 'exec' y 'unset' sustituidos no se abría: medido).
        public const string ComandoSinPerfil = "exec env -u ENV bash --noediting --norc --noprofile";

        private readonly IFabricaConexion _fabrica;
        private readonly LimitadorConexiones _limitador;
        private readonly OpcionesNativeSsh _opciones;
        private readonly ILogger _logger;
        private readonly Channel<Peticion> _cola = Channel.CreateUnbounded<Peticion>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource _cierre = new();
        private readonly Lock _candadoProceso = new();
        private readonly EscanerMarcador _escaner = new(TamanoBloqueLectura);
        private readonly Task _bucle;
        private readonly SemaphoreSlim _candadoConexion = new(1, 1);
        private readonly SemaphoreSlim _cupoExec = new(MaxCanalesExecSimultaneos, MaxCanalesExecSimultaneos);

        // La plaza de más de los canales de una interrupción (EjecutarExecDeInterrupcionAsync). Una sola: la sesión interrumpe una orden cada vez, y
        // esos canales van uno detrás de otro.
        private readonly SemaphoreSlim _cupoInterrupcion = new(1, 1);

        private ShellAbierto? _canal;
        private IConexionSsh? _conexionDelCanal;
        private BufferSalida? _salidaActual;

        // El filtro de las marcas de guardarSalida del comando en curso (Peticion.FiltroGuardado): solo se usa mientras su
        // salida sea _salidaActual.
        private FiltroMarcasGuardado? _filtroActual;
        private TaskCompletionSource<int>? _esperaMarcador;

        // La de InterrumpirAsync, tras el Ctrl+C: hasta que consta que la orden interrumpida ya no lee el terminal
        // (EscanerMarcador.IsTerminalLibre). Bajo _candadoProceso.
        private TaskCompletionSource? _esperaTerminalLibre;
        private HomeDeConexion? _homeConexion;
        private readonly Lock _candadoHome = new();
        private bool _isInterrumpiendo;

        // Salida del comando que estaba en curso cuando se cerró el canal del shell: hasta que el bucle lo da por perdido,
        // su entrada se rechaza diciendo por qué.
        private BufferSalida? _salidaConCanalCerrado;

        private volatile IConexionSsh? _conexion;
        private volatile bool _hasConectado;

        // ssh_disconnect la sacó del gestor (GestorSesiones.DesconectarConLimpiezaAsync, bajo su candado, en la misma toma):
        // IsDescartadaPorDisconnect.
        private volatile bool _isRetiradaPorDesconexion;
        private bool _isShellInicializadoAlgunaVez;

        // Apertura del canal del shell aún en curso (la de un comando que venció antes) y su conexión. Bajo _candadoProceso: la
        // usa el bucle y la descartan ssh_reset_shell y DisposeAsync.
        private Task<ICanalShell>? _aperturaShell;
        private IConexionSsh? _conexionAperturaShell;
        private bool _isAperturaSinPerfil;

        private volatile Peticion? _peticionActual;
        private volatile bool _isResetSolicitado;

        // Los shells siguientes se abren sin perfil (ssh_reset_shell con sinPerfil=true): hasta otro ssh_reset_shell sin la
        // opción o el cierre de la sesión (ssh_disconnect), también los que se reabren solos.
        private volatile bool _isSinPerfil;
        private int _comandosEnCola;
        private long _comandosEjecutados;
        private int _conexionesAbiertas;
        private int _canalesExecActivos;

        // Canales exec cuya apertura sigue sin confirmar por el servidor (cuentan para el cupo y no tienen plazo conocido).
        private int _aperturasExecSinConfirmar;

        // Id de una línea de recuperación reenviada (InterrumpirAsync): si se ejecutaron las dos, el marcador de la segunda
        // puede llegar durante el comando siguiente, que lo descarta. Bajo _candadoProceso.
        private Guid? _idRecuperacionReenviada;

        // Última petición terminada con líneas tecleadas descartadas (solo el bucle): las siguientes la enlazan para dar el aviso
        // si ninguna respuesta lo ha dado aún (Peticion.AnteriorConTecleadoDescartado). Se queda hasta que una respuesta lo da
        // (o la sustituye otra que trae su propio aviso y la enlaza a su vez): las respuestas de las herramientas de archivo y
        // de ssh_set_cwd no dan avisos, así que enlazarla solo con la petición siguiente lo perdía si esa era una de ellas.
        // Antes de cada enlace, la cadena se compacta (Peticion.CompactarAvisosTecleadoPendientes): solo las pendientes.
        private Peticion? _ultimaConTecleadoDescartado;

        // Los avisos pendientes que la compactación soltó por el tope (AvisosTecleadoOmitidos): los resume la primera respuesta.
        private readonly AvisosTecleadoOmitidos _avisosTecleadoOmitidos = new();

        // Shells de esta sesión (el actual y los anteriores) a los que se envió algún comando con guardarSalida y cuyo
        // directorio (/tmp/native_ssh-<usuario>/<IdGuardado>) no se ha borrado aún, con los archivos que se crearon en cada
        // uno: se borran por un canal exec SOLO con ssh_reset_shell y al cerrar la sesión (ssh_disconnect o fin del proceso).
        // Un shell nuevo que se abre solo (tras un plazo agotado o una cancelación que cerró el canal, o una caída del shell o
        // de la conexión) no los borra: el aviso de esos comandos remite al archivo, que debe seguir ahí. Lo que quede (el
        // proceso murió sin limpiar) lo barre el envoltorio pasadas 24 h sin cambios (SalidaGuardada).
        private readonly Lock _candadoGuardados = new();
        private readonly Dictionary<Guid, int> _shellsConGuardado = [];

        // Un borrado de ssh_reset_shell (cuyo resultado no lee) que no se completó: sus shells volvieron a la lista y lo dice el
        // ssh_reset_shell siguiente (ssh_disconnect cuenta por su cuenta). Con el número de salidas que quedaron, si se supo.
        // Bajo _candadoGuardados.
        private bool _isBorradoAnteriorFallido;
        private bool _isBorradoAnteriorSinComprobar;
        private bool _isBorradoAnteriorSoloLectura;
        private int? _archivosSinBorrarAnterior;

        // Los borrados de ssh_reset_shell en curso: el cierre los espera (acotado) antes de tomar la lista, para que un shell
        // que vuelve a ella por un borrado fallido no llegue después de que el cierre la haya vaciado. Bajo _candadoGuardados,
        // el mismo en que el reset vacía la lista y registra aquí su borrado (SolicitarResetConLimpieza).
        private Task _borradosEnCurso = Task.CompletedTask;

        // Para las pruebas: los borrados de ssh_reset_shell que siguen en curso.
        internal Task BorradosGuardadosEnCurso
        {
            get
            {
                lock (_candadoGuardados)
                    return _borradosEnCurso;
            }
        }

        // Canales del shell abandonados (AbandonarCanal) que aún no se han cerrado.
        private int _shellsAbandonados;

        // Canales del shell ya descartados (cerrados o de una apertura abandonada) cuyo cierre sigue esperando la confirmación
        // del servidor: hasta entonces su sesión sigue ocupando una plaza del MaxSessions del servidor.
        private int _shellsCerrandose;

        // Canales con una escritura en curso, el vigente o uno anterior (cerrado o abandonado), para AvisoEscrituraBloqueada.
        // Bajo _candadoProceso.
        private readonly List<ShellAbierto> _canalesEscribiendo = [];
        private int _isDispuesto;
        private volatile string? _directorioTrabajo;
        private volatile string? _pathLogin;

        public SesionShell(DestinoSsh destino, IFabricaConexion fabrica, LimitadorConexiones limitador, OpcionesNativeSsh opciones, ILogger logger)
        {
            Destino = destino;
            _fabrica = fabrica;
            _limitador = limitador;
            _opciones = opciones;
            // Lo que registran sus tareas, también después de que su cierre libere los secretos (LoggerSesionTapado).
            _logger = new LoggerSesionTapado(logger, Secretos);
            // El bucle atiende las peticiones de todas las llamadas a este destino: no hereda el contexto de la que abrió la sesión
            // (el AsyncLocal de la traza pasaba de una llamada a otra); cada petición trae el suyo (Peticion.ContextoTraza).
            using (ExecutionContext.SuppressFlow())
                _bucle = Task.Run(BucleComandosAsync, CancellationToken.None);
        }

        public DestinoSsh Destino { get; }

        // Los secretos de ssh_input de esta sesión (SecretosSesion): se tapan en toda respuesta posterior de la sesión y se
        // ponen a cero al cerrarla (DisposeAsync), no con ssh_reset_shell.
        public SecretosSesion Secretos { get; } = new();

        public bool IsConectada => _conexion?.IsConectada ?? false;

        // Llegó a conectarse alguna vez. No, en una sesión que ssh_reset_shell con sinPerfil=true creó sin conectar (o cuya
        // conexión falló siempre): ssh_disconnect no dice que cerró una conexión.
        public bool HasConectado => _hasConectado;

        // No llegó a conectarse y la sacó del gestor un ssh_disconnect: la «sesión descartada» de sus textos
        // (MensajeDescartadaSinConectar). Por la marca que pone ssh_disconnect al sacarla, no por estar cerrada: su cierre empieza
        // después, en otra tarea, y una orden rechazada entre las dos cosas daba el texto de una sesión conectada que se cerró
        // (medido con el binario: 3 de 180 turnos); y una sesión cerrada sin conectar por otra causa (el cierre de native_ssh) no
        // es la que descartó un ssh_disconnect.
        public bool IsDescartadaPorDisconnect => !_hasConectado && _isRetiradaPorDesconexion;

        // Bajo el candado del gestor, al sacarla del gestor en ssh_disconnect.
        internal void MarcarRetiradaPorDesconexion() => _isRetiradaPorDesconexion = true;

        // La conexión vigente, si está conectada, con la dirección a la que va su socket (modo solo lectura).
        public ExtremoConectado? Extremo => _conexion is { IsConectada: true } conexion ? new ExtremoConectado(conexion.DireccionRemota) : null;
        public long ComandosEjecutados => Interlocked.Read(ref _comandosEjecutados);
        public int ConexionesAbiertas => Volatile.Read(ref _conexionesAbiertas);
        public int ComandosEnCola => Volatile.Read(ref _comandosEnCola);
        public Peticion? PeticionActual => _peticionActual;
        public int CanalesExecActivos => Volatile.Read(ref _canalesExecActivos);

        // PATH del shell de login, capturado por el shell PTY al (re)inicializarse. Hasta la primera inicialización es
        // null y los canales exec usan el PATH por defecto de sshd (no se abre un PTY solo para averiguarlo).
        public string? PathLogin => _pathLogin;

        // El directorio de partida de la conexión vigente: el de la cuenta en passwd (LectorCapturaHome), el único con que se
        // resuelven, sin ssh_set_cwd, las rutas relativas y '~' de todas las herramientas (lecturas, escrituras, transferencias,
        // ssh_set_cwd, el comando de ssh_exec) y el $HOME que da ssh_info. Lo mide el primero que llega en la conexión: la
        // captura del shell al abrirse o un canal exec (HomeDeLaConexionAsync, sin shell: con MaxSessions 1 y el shell abierto
        // no hace falta, ya lo midió el shell). Cada medida posterior tiene que coincidir (FijarHomeDeLaConexion): un $HOME
        // del perfil que no es ese directorio, en el shell o en los canales exec, deja la conexión sin directorio de partida.
        // Antes había dos: el que capturaba el shell (para las escrituras) y el $HOME de cada canal exec (para lecturas, '~',
        // ssh_info y solo lectura), y con un ~/.bashrc que exportaba otro HOME la misma ruta relativa leía un archivo y
        // escribía otro (medido con sshd real). Ligado a la conexión (no al shell: ssh_reset_shell no lo cambia); con otra
        // conexión (una reconexión, quizá a otra máquina) se vuelve a medir. null: aún no se ha medido en esta conexión.
        public CapturaHome? HomeDeLaConexion => Volatile.Read(ref _homeConexion) is { } medido && _conexion is { IsConectada: true } conexion && ReferenceEquals(medido.Conexion, conexion)
            ? medido.Captura
            : null;

        private sealed record HomeDeConexion(CapturaHome Captura, IConexionSsh Conexion);

        // El directorio de partida de un shell: el de la conexión por la que se abrió, si ya lo midió y sigue siendo el de
        // esa conexión; si no, ninguno (no se ejecuta nada que dependa de él). Se deriva en cada uso: antes el shell guardaba
        // su propia copia y, si otra medida dejaba la conexión sin directorio, seguía ejecutando en el que capturó al abrirse.
        private CapturaHome? HomeDelShell(ShellAbierto canal) =>
            canal.IsHomeMedido && canal.Conexion is { } conexion && Volatile.Read(ref _homeConexion) is { } medido && ReferenceEquals(medido.Conexion, conexion)
                ? medido.Captura
                : null;

        // Junta una medida con la que ya tenía la conexión y devuelve la que vale. Falla cerrado y se queda: una medida sin
        // directorio (con su causa, también la que no se pudo leer) o dos directorios que no coinciden (CausaDistintos) dejan la
        // conexión sin directorio de partida hasta que se abre otra; ninguna medida posterior, de un shell (ssh_reset_shell,
        // con o sin perfil, o uno recreado) o de un canal exec, lo restaura. Así el orden de las medidas no decide nada. Con
        // otra conexión, la nueva sustituye a la anterior. Antes, la captura de un shell nuevo sustituía a una medida sin
        // directorio: con un canal exec que medía mal antes que el shell, o con un shell nuevo tras otra medida sin directorio,
        // la conexión volvía a tenerlo, y en el orden contrario no.
        // Una medida de una conexión que ya no es la de la sesión (cayó y otra la sustituyó mientras se medía) no cuenta: null,
        // sin guardarla. Antes se guardaba encima de la de la vigente, que quedaba sin medida, y la siguiente medida de la
        // vigente se tomaba tal cual: deshacía «sin directorio» (una lectura relativa leía en un directorio en vez de fallar).
        internal CapturaHome? FijarHomeDeLaConexion(CapturaHome medida, IConexionSsh conexion)
        {
            lock (_candadoHome)
            {
                if (!ReferenceEquals(_conexion, conexion))
                    return null;

                CapturaHome? previa = _homeConexion is { } guardado && ReferenceEquals(guardado.Conexion, conexion) ? guardado.Captura : null;
                CapturaHome vale = previa is null ? medida
                    : previa.Directorio is null ? previa
                    : medida.Directorio is null ? medida
                    : string.Equals(previa.Directorio, medida.Directorio, StringComparison.Ordinal) ? previa
                    : new CapturaHome(null, medida.HomeLogin, CapturaHome.CausaDistintos, medida.HomeCuenta, medida.IsDelCanal, previa.Directorio, previa.IsDelCanal, medida.Directorio);
                Volatile.Write(ref _homeConexion, new HomeDeConexion(vale, conexion));
                return vale;
            }
        }

        // Segundos que lleva la escritura en curso en el shell vigente (null si no hay ninguna). Una escritura que el servidor
        // no acepta solo termina cuando la acepta o cuando se libera la conexión (ssh_disconnect): ver EnviarEntrada. La de un
        // shell abandonado no cuenta (ya no retiene al comando en curso): ver ShellsAbandonados.
        public double? SegundosEnEscritura => Volatile.Read(ref _canal)?.SegundosEnEscritura;

        // Shells abandonados tras una cancelación sin Ctrl+C que siguen abiertos porque el servidor aún no ha aceptado la
        // entrada que tenían dentro: cada uno ocupa una sesión del servidor y una plaza del cupo de canales exec hasta cerrarse.
        public int ShellsAbandonados => Volatile.Read(ref _shellsAbandonados);

        // El directorio de trabajo de native_ssh (ruta absoluta validada por ssh_set_cwd, o null = $HOME): el shell de la sesión
        // entra en él antes de cada comando que depende de él (el 'cd' de E, que V comprueba) y los canales exec lo reciben
        // literal (__NS_CWD en su propio script). No vive en el shell. Solo cambia con FijarDirectorio.
        public string? DirectorioTrabajo => _directorioTrabajo;

        // Cada cambio del directorio de trabajo (ssh_set_cwd por el shell o sin él) abre una versión nueva. Cada
        // petición anota al encolarse la versión y el directorio de C# de ese momento (Encolar, bajo este candado: la cola
        // queda en el orden de las versiones): lo encolado antes del cambio corre en el anterior y lo de después en el nuevo
        // (es el esperado de E y V en su envío). Versión y directorio, bajo _candadoDirectorio, para que vayan siempre juntos.
        private readonly Lock _candadoDirectorio = new();
        private long _versionDirectorio;

        // Fija el directorio y abre una versión nueva (las peticiones encoladas antes siguen con el suyo: Peticion.AnotarDirectorio).
        public void FijarDirectorio(string? directorio)
        {
            if (directorio is not null && Encoding.UTF8.GetByteCount(directorio) > MaxBytesDirectorioTrabajo)
                throw new NativeSshException($"La ruta del directorio de trabajo supera {MaxBytesDirectorioTrabajo} bytes.");

            lock (_candadoDirectorio)
            {
                _directorioTrabajo = string.IsNullOrEmpty(directorio) ? null : directorio;
                _versionDirectorio++;
            }
        }

        // La versión vigente y su directorio, para las peticiones de una llamada que dependen de él (Peticion.Instantanea).
        public InstantaneaDirectorio TomarInstantaneaDirectorio()
        {
            lock (_candadoDirectorio)
                return new InstantaneaDirectorio(this, _versionDirectorio, _directorioTrabajo);
        }

        // Un canal cuya conexión ya se perdió no cuenta como shell activo aunque aún no se haya cerrado: ssh_status nunca
        // muestra un shell activo sin conexión (IsConectada se lee antes que este valor).
        public bool IsShellActivo
        {
            get
            {
                lock (_candadoProceso)
                    return _canal is not null && _conexionDelCanal is { IsConectada: true };
            }
        }

        // El shell activo (IsShellActivo) ya terminó de inicializarse: un comando en ejecución que aún no se le ha enviado
        // está a punto de enviarse, no esperando a la inicialización (HerramientasSsh.MensajeEntradaNoEnviada).
        public bool IsShellInicializado
        {
            get
            {
                lock (_candadoProceso)
                    return _canal is { IsInicializado: true } && _conexionDelCanal is { IsConectada: true };
            }
        }

        // Cierre en curso o terminado. DisposeAsync lo marca antes de cancelar _cierre: es el único criterio para decidir
        // si un fallo se debe al cierre (un comando en curso termina como Cancelado, nunca como Error).
        private bool IsCerrando => Volatile.Read(ref _isDispuesto) != 0;

        // La sesión está cerrada o cerrándose (ssh_disconnect, el cierre de native_ssh): no vuelve a conectar ni acepta nada.
        public bool IsCerrada => IsCerrando;

        // Se cancela al cerrarse la sesión: las transferencias registradas en ella lo enlazan a su token, para que el cierre
        // las interrumpa también entre una orden y otra (GestorSesiones.RegistrarTransferencia).
        public CancellationToken TokenCierre => _cierre.Token;

        // El error de una operación de la sesión que cortó su cierre. Si la sesión no llegó a conectarse y la descartó un
        // ssh_disconnect, el de la sesión descartada (MensajeDescartadaSinConectar): la operación no envió nada, y «se cerró»
        // llamaba cerrada a una sesión que nunca se abrió.
        public string MensajeCerradaDuranteLaOperacion => IsDescartadaPorDisconnect ? MensajeDescartadaSinConectar(Destino.Clave) : $"La sesión con {Destino.Clave} se cerró (ssh_disconnect) durante la operación; vuelve a lanzarla, pero {AvisoSesionNueva}.";

        // Como MensajeCerradaDuranteLaOperacion, para lo que ve la sesión ya cerrada al empezar (una lectura o una transferencia
        // por un canal aparte, la conexión que se pide para ellas).
        internal string MensajeCerrada => IsDescartadaPorDisconnect ? MensajeDescartadaSinConectar(Destino.Clave) : $"La sesión con {Destino.Clave} está cerrada; vuelve a lanzar la operación, pero {AvisoSesionNueva}.";

        // Como MensajeCerradaDuranteLaOperacion, para una transferencia sftp que cortó el cierre.
        internal string MensajeCerradaDuranteLaTransferencia => IsDescartadaPorDisconnect ? MensajeDescartadaSinConectar(Destino.Clave) : $"La sesión con {Destino.Clave} se cerró (ssh_disconnect) durante la transferencia.";

        private readonly ConcurrentDictionary<string, ParcialRemoto> _parcialesRemotos = new(StringComparer.Ordinal);

        // La conexión en la que abrir sftp falló porque el servidor no lo tiene: con ella se usa directamente la vía exec.
        private IConexionSsh? _conexionSinSftp;

        // Los archivos locales de ssh_logs con guardarLocal de esta sesión (SesionShell.LOGSLOCALES): ruta y bytes.
        private readonly Lock _candadoLogsLocales = new();
        private readonly Dictionary<string, long> _logsLocales = new(StringComparer.Ordinal);

        // La guardia de cada uno: el archivo abierto para leer con FileShare.Read, que en Linux toma un flock compartido; el
        // barrido de otro proceso native_ssh pide uno exclusivo y, mientras la sesión lo tenga, no lo borra.
        private readonly Dictionary<string, FileStream> _guardiasLogsLocales = new(StringComparer.Ordinal);

        // Los reservados que su guardado aún no ha entregado (CompletarLogLocal) y si la sesión ya borró los suyos al cerrarse
        // (BorrarLogsLocales): desde entonces no se entrega ninguno más. Con _candadoLogsLocales.
        private readonly HashSet<string> _logsLocalesEnCurso = new(StringComparer.Ordinal);
        private bool _isLogsLocalesCerrados;

        private int _isParcialesBarridos;
    }
}
