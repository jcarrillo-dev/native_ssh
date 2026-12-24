using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion.Shell;
using NativeSsh.Transporte;

namespace NativeSsh.Sesion
{
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El CancellationTokenSource no tiene temporizador: no retiene recursos y nunca se cancela uno ya liberado.")]
    public sealed class Peticion
    {
        private readonly Lock _candado = new();
        private readonly TaskCompletionSource _finalizacion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<long> _inicioVisto = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Sin temporizador asociado: no hace falta Dispose y así nunca se cancela un CTS ya liberado.
        private readonly CancellationTokenSource _interrupcion = new();
        private readonly TimeProvider _reloj;
        private int _estado;
        private long _inicioTimestamp;
        private long _finTimestamp;
        private volatile bool _isCancelacionSolicitada;
        private volatile bool _isComandoEnviado;
        private volatile bool _isErrorInterno;
        private volatile bool _isInicioRechazado;
        private volatile bool _isRechazadaSoloLectura;
        private volatile bool _isRechazoSinComprobar;
        private volatile bool _isRechazadaOtraSesion;
        private volatile bool _isEnvioIniciado;
        private volatile bool _isFinRecibido;
        private volatile bool _isFinalReservado;
        private volatile bool _isParadaPorVaciarCola;
        private volatile bool _isTerminadaPorDescarte;
        private EstadoPeticionEnum _estadoReservado;
        private int _codigoReservado;
        private string? _avisoReservado;
        // El aviso reservado ya se tapó con los secretos de la sesión al sellarla (SellarBajoCandado): al publicarlo no se vuelve a
        // tapar. Bajo _candado.
        private bool _isAvisoReservadoTapado;
        private volatile bool _isNoEjecutada;
        private volatile string? _mensajeSinSudo;
        private int _isAvisoTecleadoTomado;
        private int _lineasTecleadoDescartadas;
        private volatile string? _idComandoQueNoLeyo;
        private volatile Peticion? _anteriorConTecleadoDescartado;
        private int _codigoSalida = -1;
        private long _ticksPlazoVencido;
        private string? _aviso;
        private Func<string?>? _avisoEnCurso;
        private bool _isSellada;

        // marcaGuardado: con ssh_exec y guardarSalida=true (MarcaGuardado).
        // script: el de una herramienta, con sus argumentos y sus datos (solo lo pasan las herramientas, aparte de 'comando'):
        // Comando es entonces el script (código, sin valores del usuario ni el contenido), para mostrarla y para los avisos; los
        // argumentos y los datos van en bytes que se ponen a cero al escribirlos al terminal o al terminar. Antes se separaban
        // de 'comando' por unas marcas, también del texto de ssh_exec: un comando con ellas corría por el lanzador.
        public Peticion(DestinoSsh destino, string comando, TimeSpan timeout, int maxBytesSalida, TimeProvider reloj, Guid? marcaGuardado = null, NativeSsh.Protocolo.Comando.ScriptHerramienta? script = null)
        {
            Id = Guid.NewGuid();
            IdTexto = Id.ToString("N");
            Destino = destino;
            ScriptHerramienta = script;
            Comando = script?.Script ?? comando;
            Timeout = timeout;
            _reloj = reloj;
            Salida = new BufferSalida(maxBytesSalida, reloj);
            CreadoTimestamp = reloj.GetTimestamp();
            MarcaGuardado = marcaGuardado;
            FiltroGuardado = marcaGuardado is { } marca ? new FiltroMarcasGuardado(marca, Salida) : null;
            ContextoDepuracionInterna.Capturar(ref ContextoTraza);
        }

        // Solo para pruebas: quién la creó (lo que devuelva CapturaEtiquetaPrueba al crearla; el guardián de la gramática del
        // terminal la usa para saber a qué prueba pertenece una escritura, que el bucle de la sesión hace sin el contexto de
        // quien la pidió). null fuera de las pruebas.
        internal static Func<object?>? CapturaEtiquetaPrueba { get; set; }

        internal object? EtiquetaPrueba { get; } = CapturaEtiquetaPrueba?.Invoke();

        // Con la traza interna: la petición MCP y el destino de la llamada que la creó, que el bucle de comandos fija al
        // ejecutarla (ContextoDepuracionInterna.Instantanea). Sin la traza, vacío.
        internal ContextoDepuracionInterna.Instantanea ContextoTraza;

        public Guid Id { get; }

        // La herramienta que la lanzó por el shell (ssh_write_file, ssh_replace_file_content, ssh_set_cwd), o null en ssh_exec.
        // Su id sale en ssh_status y en los errores de la herramienta, para ssh_cancel, pero ninguna otra herramienta devuelve
        // su salida: ssh_output, ssh_input y ssh_cancel dicen de qué herramienta es (HerramientasSsh.MensajePeticionInterna).
        // La propia herramienta solo la da en su error, y de la lectura de ssh_replace_file_content (el archivo en base64)
        // nunca nada: su error lo construye native_ssh con el código y la ruta (HerramientasSsh.MensajeErrorLecturaReplace). Los avisos de otras respuestas no citan su id
        // (HerramientasSsh.Resultado, SesionShell.EjecutarAsync).
        public string? Herramienta { get; init; }

        public bool IsHerramienta => Herramienta is not null;

        // El script de una herramienta por el shell, con sus argumentos y sus datos (null: el texto de ssh_exec u otra orden).
        // SesionShell lo manda por el lanzador (ConstructorComando.LANZADOR) y pone a cero sus bytes al escribirlo.
        public NativeSsh.Protocolo.Comando.ScriptHerramienta? ScriptHerramienta { get; }

        // Con ssh_upload_file y ssh_download_file: la petición es la transferencia entera (no va por el shell; su colocación
        // con el script de escritura es otra petición interna del mismo grupo). Su progreso sale en ssh_status y su resultado
        // en su salida, que ssh_output sí da (HerramientasSsh.LeerSalidaAsync), como la de un comando.
        public EstadoTransferencia? Transferencia { get; init; }

        // Con ssh_exec y guardarSalida=true: el nonce de las marcas que el envoltorio deja en el terminal (SalidaGuardada). La
        // sesión envuelve el comando al enviarlo; Comando sigue siendo el que pidió el cliente (ssh_status, avisos de antipatrón).
        public Guid? MarcaGuardado { get; }

        // Con MarcaGuardado: el filtro que quita sus marcas del terminal antes del búfer y guarda lo que dicen (su Informe).
        public FiltroMarcasGuardado? FiltroGuardado { get; }

        public InformeGuardado? InformeGuardado => FiltroGuardado?.Informe;

        // Con guardarSalida: si ssh_reset_shell o ssh_disconnect ya mandaron borrar los archivos de guardarSalida del shell al que
        // se envió (lo fija la sesión al enviarla). La respuesta de un comando terminado no anuncia entonces su archivo para
        // leerlo (HerramientasSsh.ConSalidaGuardada).
        private volatile Func<bool>? _isBorradoGuardadoPedido;

        public bool IsBorradoGuardadoPedido => _isBorradoGuardadoPedido?.Invoke() == true;

        public void FijarBorradoGuardadoPedido(Func<bool> consulta) => _isBorradoGuardadoPedido = consulta;
        public string IdTexto { get; }
        public DestinoSsh Destino { get; }

        // Lo que se envía al shell: el comando del cliente (ssh_exec) o el script interno de una herramienta, sin sus
        // argumentos ni el contenido (ScriptHerramienta). Nunca se muestra: ver Descripcion.
        // Terminada la petición se queda solo su principio (MaxCaracteresRetenidos): el registro conserva hasta 64 peticiones
        // terminadas y lo que queda ya solo sirve para mostrarla y para los avisos de antipatrón.
        public string Comando { get; private set; }

        public const int MaxCaracteresRetenidos = 64 * 1024;

        // Lo que se muestra de la petición (ssh_status, el «comando en curso» de las pistas): el comando del cliente en ssh_exec y,
        // en las herramientas, «[herramienta] ruta», sin el script ni el contenido.
        // Sin descripción, el comando (en una herramienta, ya sin sus argumentos ni sus datos: nunca el texto entero). Sellada la
        // petición (Sellar), tapada con los secretos de su sesión: lo sellado sustituye a lo de antes, que deja de ser una
        // referencia viva (antes quedaba al lado, sin tapar, mientras el registro conservaba la petición).
        [AllowNull]
        public string Descripcion
        {
            get => Volatile.Read(ref _descripcion) ?? Comando;
            init => _descripcion = value;
        }

        private string? _descripcion;

        // La descripción para citarla (ssh_status, el «comando en curso» de las pistas, el error de una petición interna) y la
        // sesión con que taparla, leídas a la vez bajo el candado del sello: sellada, el texto sellado y ninguna (ya está tapada
        // con sus secretos, que tras liberarlos no se pueden buscar); sin sellar, el texto y su sesión, que el tapado busca en la
        // misma toma en que mira si se liberó (si se liberó entre medias, sale como la marca: FiltroTapado.TaparCon). Antes se
        // leía la descripción y después se miraba la sesión: si el sello y la liberación caían entre las dos, salía sin tapar.
        internal (string Texto, SecretosSesion? Sesion) DescripcionParaCitar()
        {
            lock (_candado)
                return _isSellada ? (Descripcion, null) : (Descripcion, SecretosSesion);
        }

        // Las peticiones de una misma llamada a una herramienta (lectura y escritura de ssh_replace_file_content; validación y
        // export de ssh_set_cwd) comparten grupo: ssh_status las muestra como una sola entrada. null en ssh_exec.
        public Guid? Grupo { get; init; }

        // La herramienta que la lanzó si el modo solo lectura la rechaza (ssh_exec, ssh_write_file, ssh_replace_file_content,
        // también su lectura previa, y ssh_set_cwd), o null: antes de abrir el shell para ella y antes de enviarla, la sesión
        // comprueba el modo solo lectura con la dirección de la conexión (DestinosSoloLectura.ComprobarConexionAsync).
        public string? HerramientaEscritura { get; init; }

        // La versión del directorio de trabajo de la sesión y el directorio de C# cuando se encoló (SesionShell.Encolar): si
        // el shell tiene otra versión al enviarla, el comando lleva antes este directorio.
        public long VersionDirectorio { get; private set; }
        public string? DirectorioAlEncolar { get; private set; }

        public void AnotarDirectorio(long version, string? directorio) => (VersionDirectorio, DirectorioAlEncolar) = (version, directorio);

        // El directorio de trabajo de cuando empezó la llamada que la lanza (lectura y escritura de ssh_replace_file_content,
        // colocación de una escritura volcada, con ruta relativa), o null: se anota ese en lugar del vigente y, si es de otra
        // sesión, la petición se rechaza sin enviarla (SesionShell.Encolar).
        public InstantaneaDirectorio? Instantanea { get; init; }

        // La sesión en la que tiene que correr, la de la llamada que la lanza (las órdenes de una escritura volcada: su
        // temporal está en esa sesión), o null: si el destino lleva ya a otra, se rechaza sin enviarla ni crear otra sesión
        // (IsRechazadaOtraSesion). A diferencia de Instantanea, no fija el directorio: se anota el vigente.
        public SesionShell? SesionEsperada { get; init; }

        // No exige el directorio de trabajo: el shell no entra en __NS_CWD antes de ejecutarla, así que se ejecuta aunque ese
        // directorio ya no exista (ConstructorComando.EscribirComando). Las órdenes que no dependen de él: el export y la
        // vuelta a $HOME de ssh_set_cwd, y lo que solo usa rutas absolutas (la validación de ssh_set_cwd, las escrituras, la
        // lectura previa de ssh_replace_file_content y las colocaciones con ruta absoluta, y las órdenes de native_ssh sobre sus
        // temporales). Depender del directorio es propiedad de la orden, no de la herramienta: con el directorio perdido, una
        // escritura con ruta absoluta se hace y una relativa no.
        public bool IsDirectorioLibre { get; init; }

        // Solo abre el shell de la sesión (y con él la captura de su $HOME: LectorCapturaHome) si aún no está abierto: no se
        // envía nada al shell y termina Completado en cuanto lo está. El aviso del shell recién abierto (recreado, sin perfil)
        // queda para la petición siguiente, que es la que lo da en su respuesta (HerramientasSsh.DirectorioDeLasRelativasAsync).
        public bool IsSoloApertura { get; init; }

        // El directorio de partida con que la herramienta resolvió la ruta ('~', o una relativa sin ssh_set_cwd: lo anota
        // SesionDeLlamada.HomeExigido). Solo se envía si el shell que la recibe tiene ese mismo directorio de partida: si otro
        // shell lo midió después (ssh_reset_shell, una reconexión) y no lo tiene o tiene otro, no se ejecuta.
        public string? HomeExigido { get; init; }

        // El borrado de un temporal por el shell: solo va al shell ya abierto en la conexión viva de su sesión. Si la conexión
        // cayó o el shell se perdió, no se envía: native_ssh no vuelve a conectar ni abre otro shell para borrar (la conexión
        // nueva podría ir a otra máquina, también a una de solo lectura). El temporal queda y lo dice quien la lanza.
        public bool IsSinReabrir { get; init; }

        // El instante en que llegó la llamada que la lanza (SesionDeLlamada.InstanteAlEntrar), o null si no la lanza una
        // llamada atada. Tras un ssh_reset_shell con vaciarCola=true que llegó después, ya no entra en la cola: termina sin
        // enviarse (SesionShell.Encolar).
        public long? InstanteDeLaLlamada { get; init; }

        // Terminó en Error sin enviarse porque la conexión de la sesión es de un destino de solo lectura (el aviso lo dice).
        public bool IsRechazadaSoloLectura => _isRechazadaSoloLectura;

        // El rechazo fue porque no se pudo comprobar si el destino es de solo lectura, no porque conste que lo es.
        public bool IsRechazoSinComprobar => _isRechazoSinComprobar;

        // Terminó en Error sin enviarse porque su instantánea (o su SesionEsperada) es de otra sesión del destino, que se
        // cerró o cambió desde que empezó la llamada (SesionShell.Encolar): quien llama da el error con su ruta.
        public bool IsRechazadaOtraSesion => _isRechazadaOtraSesion;
        public TimeSpan Timeout { get; }
        public BufferSalida Salida { get; }

        // El primer byte de la salida que aún no dio ninguna respuesta de esta petición (el mayor 'siguienteByte' de una página
        // pedida desde aquí o antes: un salto hacia delante con desdeByte no lo mueve, HerramientasSsh.Resultado). La
        // respuesta de ssh_input y la de ssh_output sin desdeByte empiezan aquí: lo que no llegó a darse (la respuesta anterior
        // acabó antes, o retuvo lo que podía ser el principio de un secreto) va en la siguiente, entero (antes, ssh_input
        // empezaba en el envío, y una página dentro de un secreto partido daba su final), y lo ya dado no se repite (salvo lo
        // que dio un salto hacia delante, que va detrás de lo saltado).
        public long SiguienteSinDar => Interlocked.Read(ref _siguienteSinDar);

        private long _siguienteSinDar;

        public void AnotarDado(long siguiente)
        {
            long actual = Interlocked.Read(ref _siguienteSinDar);
            while (siguiente > actual)
            {
                long visto = Interlocked.CompareExchange(ref _siguienteSinDar, siguiente, actual);
                if (visto == actual)
                    return;
                actual = visto;
            }
        }

        // Los secretos de ssh_input de la sesión en que corre (SecretosSesion): ssh_input registra en ellos los suyos y las
        // respuestas que componen texto de su salida tapan con ellos. null si no tiene sesión (rechazada sin enviarla). Lo fija
        // GestorSesiones antes de encolarla; con isTaparEnLaSalida (los comandos de ssh_exec y el resultado de una
        // transferencia), su salida también los tapa al escribirse. La de una herramienta por el shell no: native_ssh la
        // interpreta.
        public SecretosSesion? SecretosSesion { get; private set; }

        // El contexto de tapado de lo que la cola del shell compone de esta petición fuera de toda llamada: con los secretos de
        // su sesión (ContextoTapado.DeLaCola).
        internal ContextoTapado? TapadoDeLaCola { get; private set; }

        // Una que nace en una sesión que ya liberó sus secretos (la llamada la crea después de que ssh_disconnect la cerrara)
        // nace sellada: lo que guarda (su descripción, con lo que dio el servidor) ya no se puede tapar con ellos y sale como la
        // marca. Antes no la sellaba nadie y se citaba en claro durante los 30 min que se conserva.
        public void UsarSecretosSesion(SecretosSesion secretos, bool isTaparEnLaSalida)
        {
            SecretosSesion = secretos;
            TapadoDeLaCola = ContextoTapado.DeLaCola(secretos);
            if (isTaparEnLaSalida)
                Salida.UsarSecretosSesion(secretos);
            if (secretos.IsLiberado)
                Sellar();
        }
        public long CreadoTimestamp { get; }

        // Se escriben antes que el estado final (Volatile.Write): quien lee primero Estado ve valores coherentes.
        public int CodigoSalida => Volatile.Read(ref _codigoSalida);
        // Mientras no termina, el aviso es el de la fuente fijada con FijarAvisoEnCurso (p. ej. una escritura al shell que el
        // servidor no acepta); al terminar, el del estado final.
        public string? Aviso => AvisoSegun(Estado);

        // El aviso que va con 'estado', ya leído: el del final si es final y, si no, el de la fuente en curso (que se suelta al
        // terminar). Así una respuesta no junta el estado de antes de terminar con el aviso del final, si termina entre las dos
        // lecturas (antes, Aviso volvía a mirar el estado y salía «Ejecutando» con «Cancelado: …»). El aviso final se escribe
        // antes que el estado (FinalizarBajoCandado): con un estado final ya leído, está. El final se cita tal como se guardó: solo
        // se guarda tapado con la sesión (TaparAviso; con ella ya liberada, como la marca) o sellado (SellarBajoCandado), así que
        // no lleva nada en claro y, tapado mientras la sesión vivía, sigue diciendo lo que decía. El de en curso se compone al
        // leerlo: se cita con la sesión (SesionParaCitar).
        public string? AvisoSegun(EstadoPeticionEnum estado)
        {
            if (estado.IsFinal())
                return Volatile.Read(ref _aviso);

            SecretosSesion? sesion = SesionParaCitar();
            return CitarEnJson(Volatile.Read(ref _avisoEnCurso)?.Invoke(), sesion);
        }

        // La sesión con que se tapa lo que una respuesta cita de la petición y no se guardó tapado (el aviso de en curso, las rutas,
        // la verificación y el resultado de su transferencia, el informe de guardarSalida, su comando): ninguna si está sellada (lo guardado ya se tapó con sus
        // secretos, que tras liberarlos no se pueden buscar), o la suya. Se toma antes de leer lo que se cita: si se sella
        // después, lo leído ya está sellado; si su sesión se libera sin sellarla, la búsqueda con ella lo dice en su misma toma y
        // el texto sale como la marca (FiltroTapado.TaparSinTransformar). Así lo citado falla cerrado aunque el registro tenga una petición
        // liberada sin sellar (la carrera con el sello): antes se citaba tal cual, la llamada no anota una sesión ya liberada
        // (ContextoTapado.Anotar) y salía en claro.
        internal SecretosSesion? SesionParaCitar()
        {
            lock (_candado)
                return _isSellada ? null : SecretosSesion;
        }

        // 'texto', leído después de SesionParaCitar, para citarlo tal cual: tapado con 'sesion' (y con las de la llamada), como la
        // salida de su sesión, sin las demás abiertas (FiltroTapado.TaparSinTransformar).
        [return: NotNullIfNotNull(nameof(texto))]
        internal static string? Citar(string? texto, SecretosSesion? sesion) => texto is null ? null : FiltroTapado.TaparSinTransformar(texto, sesion);

        // Lo mismo para lo que va a un JSON (las rutas, la verificación y el resultado de una transferencia en ssh_status, el aviso
        // y el archivo de una respuesta): el JSON escapa controles y comillas después de tapar, así que se tapa con 'sesion',
        // con las de la llamada y con todas las sesiones abiertas en una sola búsqueda (FiltroTapado.TaparCon).
        [return: NotNullIfNotNull(nameof(texto))]
        internal static string? CitarEnJson(string? texto, SecretosSesion? sesion) => texto is null ? null : FiltroTapado.TaparCon(texto, sesion);

        // El informe de guardarSalida para citarlo (SesionParaCitar): el archivo, la vista previa, el motivo sin ella y el error
        // los dio el servidor. Archivo, Error y MotivoSinVistaPrevia van a JSON (CitarEnJson, con todas las sesiones abiertas);
        // VistaPrevia va tal cual (Citar, solo con su sesión).
        internal InformeGuardado? InformeParaCitar()
        {
            SecretosSesion? sesion = SesionParaCitar();
            InformeGuardado? informe = FiltroGuardado?.Informe;
            return informe is null || (sesion is not { HasRegistrado: true } && !SecretosVivos.HasVivosEnAmbito(sesion is null ? null : [sesion])) ? informe
                : informe with { Archivo = CitarEnJson(informe.Archivo, sesion), VistaPrevia = Citar(informe.VistaPrevia, sesion), Error = CitarEnJson(informe.Error, sesion), MotivoSinVistaPrevia = CitarEnJson(informe.MotivoSinVistaPrevia, sesion) };
        }

        public EstadoPeticionEnum Estado => (EstadoPeticionEnum)Volatile.Read(ref _estado);
        public bool IsFinalizada => Estado.IsFinal();
        public bool IsCancelacionSolicitada => _isCancelacionSolicitada;

        // La interrupción solicitada (IsCancelacionSolicitada) es la del plazo de quien la lanzó, con ese plazo
        // (SolicitarCancelacion con plazo): si termina interrumpida, es TiempoAgotado (SesionShell.FinalizarInterrumpida). Se
        // escribe bajo el candado de la petición y lo lee el bucle de la sesión sin él: en ticks, de una vez (0: ninguno).
        public TimeSpan? PlazoVencido => Volatile.Read(ref _ticksPlazoVencido) is var ticks and not 0 ? TimeSpan.FromTicks(ticks) : null;

        // true en cuanto el comando entero se escribió en el canal del shell (SesionShell.EjecutarAsync). Si la petición
        // termina sin él, el comando no llegó al shell: no se ejecutó nada (falló la conexión, la apertura o la
        // inicialización del shell, p. ej. un servidor sin bash, o se canceló antes); si la escritura falló a medias, el
        // estado es ShellPerdido, o Cancelado si la cortó el cierre de la sesión (ssh_disconnect): IsEnvioIniciado.
        public bool IsComandoEnviado => _isComandoEnviado;

        // La terminó un fallo interno de native_ssh en el bucle de la cola (TryFinalizarErrorInterno), no el comando ni el shell.
        public bool IsErrorInterno => _isErrorInterno;

        // Terminó en Error porque el shell recibió el envío y lo rechazó en la puerta del protocolo, antes de ejecutar el
        // comando (MarcadorFin 992 a 997: 'command eval' no es el de bash, el shell no quedó en el directorio de trabajo, ese
        // directorio no existe o no se puede atravesar, el shell no pudo fijarlo, o lo recibido no era lo enviado; el aviso dice
        // cuál): el comando no se ejecutó, con certeza, aunque
        // IsComandoEnviado sea true. Quien explica el fallo lo lee para no decir que pudo interrumpirse a medias. Se escribe
        // antes que el estado final.
        public bool IsNoEjecutada => _isNoEjecutada;

        // true desde que la sesión decide enviar el comando al canal del shell (antes de IsComandoEnviado): si la petición
        // termina con esta señal y sin la otra, la escritura se quedó a medias o la cortó el cierre del canal, y no se sabe qué
        // llegó al shell. Se marca bajo el candado del proceso de la sesión, el mismo con que ssh_reset_shell decide la fase de
        // la petición: sin ella, ssh_reset_shell la termina antes de que nada llegue a ningún canal.
        public bool IsEnvioIniciado => _isEnvioIniciado;

        // La paró ssh_reset_shell con vaciarCola=true: la quitó de la cola, la paró en espera de su turno o al entrar en ella
        // (TryFinalizar y SolicitarCancelacion con isPorVaciarCola), o se quedó con su final cuando la tenía el bucle
        // (TryReservarFinal con isPorVaciarCola). Se marca bajo el candado, con el final que la termina y solo si es ese el que la
        // termina, así que quien ve su final lo ve. Quien la lanzó lo da como causa: un ssh_set_cwd, en su rastro
        // (CambioDirectorio.MarcarParadoPorElReset), para lo que lo esperaba.
        public bool IsParadaPorVaciarCola => _isParadaPorVaciarCola;

        // La terminó, sin enviarla, el descarte de su sesión: no llegó a conectarse y la sacó un ssh_disconnect
        // (SesionShell.IsDescartadaPorDisconnect). Se marca como IsParadaPorVaciarCola, bajo el candado, con el final que la
        // termina y solo si es ese (TryFinalizar y TryRechazarOtraSesion con isPorDescarte). Quien la lanzó da entonces el texto
        // de la sesión descartada (SesionShell.MensajeDescartadaSinConectar); si terminó por otra causa (la conexión falló, la
        // clave del host, ssh_cancel, vaciarCola) y su sesión se descartó después, da esa causa. Antes las herramientas miraban la
        // sesión al componer el error, y un ssh_disconnect posterior tapaba el aviso de la clave del host.
        public bool IsTerminadaPorDescarte => _isTerminadaPorDescarte;

        // La bomba recibió el marcador final del envío en curso de esta petición (su comando, o la línea de recuperación tras
        // un Ctrl+C), bajo el candado del proceso de la sesión: el bucle ya tiene con qué terminarla, y ssh_reset_shell no la
        // termina desde fuera (se queda con su resultado y su código).
        public bool IsFinRecibido => _isFinRecibido;

        public void MarcarFinRecibido() => _isFinRecibido = true;

        // Terminada, o con su final ya reservado por ssh_reset_shell (TryReservarFinal), que lo publica tras cerrar su canal: en
        // los dos casos su comando ya no se envía.
        public bool IsTerminadaOReservada => _isFinalReservado || IsFinalizada;
        // Líneas tecleadas con ssh_input que ningún comando leyó y que la cola anterior descartó al llegar el envío de este
        // comando (la cola del protocolo: ConstructorComando.Cola): las que no leyó el comando anterior del mismo shell. Se fija antes del
        // estado final, que lo avisa.
        public int LineasTecleadoDescartadas => Volatile.Read(ref _lineasTecleadoDescartadas);

        // Id del comando anterior del mismo shell (el que no leyó esas líneas), si se conoce.
        public string? IdComandoQueNoLeyo => _idComandoQueNoLeyo;

        // La última petición del mismo shell que trajo líneas tecleadas descartadas y cuyo aviso no había dado aún ninguna
        // respuesta cuando empezó esta (su final no se ha leído, o es la de una herramienta, cuya respuesta no da avisos): si
        // sigue sin darlo, lo da la de esta (HerramientasSsh.Resultado), junto con el de las anteriores enlazadas igual.
        public Peticion? AnteriorConTecleadoDescartado => _anteriorConTecleadoDescartado;

        public Task Finalizacion => _finalizacion.Task;
        public CancellationToken TokenInterrupcion => _interrupcion.Token;
        public long FinTimestamp => Volatile.Read(ref _finTimestamp);

        public TimeSpan TiempoEjecucion
        {
            get
            {
                long inicio = Volatile.Read(ref _inicioTimestamp);
                if (inicio == 0)
                    return TimeSpan.Zero;

                long fin = FinTimestamp;
                return _reloj.GetElapsedTime(inicio, fin == 0 ? _reloj.GetTimestamp() : fin);
            }
        }

        public TimeSpan? TiempoSinSalida
        {
            get
            {
                if (Estado != EstadoPeticionEnum.Ejecutando)
                    return null;

                long referencia = Math.Max(Salida.UltimaEscritura, Volatile.Read(ref _inicioTimestamp));
                return _reloj.GetElapsedTime(referencia);
            }
        }

        public bool TryMarcarEjecutando()
        {
            lock (_candado)
            {
                if (Estado != EstadoPeticionEnum.Encolado)
                    return false;

                Volatile.Write(ref _inicioTimestamp, _reloj.GetTimestamp());
                Volatile.Write(ref _estado, (int)EstadoPeticionEnum.Ejecutando);
                return true;
            }
        }

        public void FijarAvisoEnCurso(Func<string?> fuente) => Volatile.Write(ref _avisoEnCurso, fuente);

        // El resultado de una transferencia (Transferencia): el mismo texto a la salida, antes del estado final (ssh_output,
        // ssh_cancel y la respuesta directa), y al resultado que la transferencia guarda para ssh_status. Cita lo que dio el
        // servidor (su error, el stderr de un script, el sha256 que calculó) y vive lo que la petición, también tras
        // ssh_disconnect: se tapa una vez, con los secretos de su sesión y los de todas las abiertas. Antes la salida lo tapaba
        // por su cuenta al escribirse, solo con los de su sesión, y el secreto de otra sesión abierta que ssh_status tapaba salía
        // en claro en las demás respuestas. Queda una diferencia: el paginador vuelve a mirar el final de la salida con los secretos
        // de la sesión (PaginadorSalida.SinTrozoEnLosExtremos), así que si el texto acaba en lo que puede ser el principio de uno
        // (su punto final, con un secreto que empieza por '.'), ssh_output, ssh_cancel y la respuesta directa dan ahí la marca,
        // que tapa de más, y ssh_status, el texto. Llegado después de sellar la petición (una transferencia que no publicó su final
        // en la espera de ssh_disconnect: Sellar), lo que cita del servidor ya no se puede tapar: va en su lugar lo que dice la
        // transferencia tras el cierre (EstadoTransferencia.TextoTrasCierre), sin nada del servidor salvo su ruta, que se tapó al
        // sellarla. Bajo el candado de la petición, como Sellar: el final entra antes o después del sello, nunca entre medias.
        public bool TryFinalizarConTexto(EstadoPeticionEnum estado, int codigo, string texto, string? aviso)
        {
            lock (_candado)
            {
                if (IsFinalizada || _isFinalReservado)
                    return false;

                // La sesión ya liberó sus secretos sin sellar esta petición (nació o se registró a la vez que el cierre): se sella
                // ahora, sin ellos, y el final va por lo que dice tras el cierre. Antes se guardaba el texto sin tapar.
                if (SecretosSesion is { HasRegistrado: true, IsLiberado: true })
                    SellarBajoCandado();

                string resultado = _isSellada ? Transferencia?.TextoTrasCierre(estado) ?? TapadoSecretos.Marca : TaparConLaSesion(texto);
                Transferencia?.FijarResultado(resultado);
                Salida.EscribirPropio(System.Text.Encoding.UTF8.GetBytes(resultado));
                FinalizarBajoCandado(estado, codigo, aviso);
            }

            _ = _finalizacion.TrySetResult();
            return true;
        }

        // Justo antes de que su sesión libere sus secretos (GestorSesiones.LiberarSecretos, al cerrarla): todo lo que guarda la
        // petición y puede citar una respuesta (su salida, su descripción, sus avisos, su transferencia y la vista previa de
        // guardarSalida) queda tapado con ellos, llegara antes o después de enviarlos: tras cerrar la sesión sale igual que con
        // ella abierta, sin buscar nada. Lo que llegue después ya no se puede tapar: su salida lo tapa entero y el final de una
        // transferencia sale con lo que dice tras el cierre (TryFinalizarConTexto). El orden de los candados es el de
        // TryFinalizarConTexto: la petición, su salida y la sesión. Una sesión sin ningún secreto no se sella: no hay nada que
        // tapar, y lo que llegue después (el final de una transferencia rezagada) se guarda con lo que dijo el servidor. Antes
        // se sellaba igual y ese final perdía su motivo por el texto del rezagado, con la marca.
        internal void Sellar()
        {
            lock (_candado)
                SellarBajoCandado();
        }

        // Bajo _candado.
        private void SellarBajoCandado()
        {
            // Una vez: la segunda pasada del cierre (GestorSesiones.LiberarSecretos), con la sesión ya liberada, taparía otra vez
            // lo sellado y lo dejaría entero como la marca.
            if (_isSellada || SecretosSesion is not { HasRegistrado: true } secretos)
                return;

            if (ReferenceEquals(Salida.SecretosDeSesion, secretos))
                NativeSsh.Herramientas.Core.PaginadorSalida.Sellar(Salida);
            // La descripción y el comando (en una transferencia, los dos son «[herramienta] origen -> destino», con la ruta que
            // resolvió el servidor), sustituidos por lo sellado. Con los secretos de la sesión y los de las demás abiertas
            // (SellarTexto).
            Volatile.Write(ref _descripcion, SellarTexto(_descripcion ?? Comando));
            Comando = SellarTexto(Comando);
            Volatile.Write(ref _aviso, SellarTexto(Volatile.Read(ref _aviso)));
            _avisoReservado = SellarTexto(_avisoReservado);
            _isAvisoReservadoTapado = true;
            Transferencia?.Tapar(SellarTexto);
            FiltroGuardado?.TaparInforme(SellarTexto);
            _isSellada = true;
        }

        // 'texto' sellado (FiltroTapado.TaparAlSellar): con los secretos de su sesión y los de las demás abiertas en ese momento,
        // en una sola búsqueda (null, null). La salida del comando, en bytes, se sella solo con los de su sesión
        // (PaginadorSalida.Sellar), como se tapa mientras está abierta.
        [return: NotNullIfNotNull(nameof(texto))]
        private string? SellarTexto(string? texto) =>
            texto is null || (SecretosSesion is not { HasRegistrado: true } && !SecretosVivos.HasVivosEnAmbito(SecretosSesion is null ? null : [SecretosSesion])) ? texto : FiltroTapado.TaparAlSellar(texto, SecretosSesion);

        // 'texto' con los secretos de su sesión y los de todas las sesiones abiertas tapados (null, null), viéndolos a través de
        // un control o de una secuencia de escape: el aviso final y el resultado de una transferencia se citan tal como se guardan
        // en el JSON de las respuestas, que escapa controles y comillas.
        [return: NotNullIfNotNull(nameof(texto))]
        private string? TaparConLaSesion(string? texto) =>
            texto is null || (SecretosSesion is not { HasRegistrado: true } && !SecretosVivos.HasVivosEnAmbito(SecretosSesion is null ? null : [SecretosSesion])) ? texto : FiltroTapado.TaparAlSellar(texto, SecretosSesion);

        public void MarcarComandoEnviado() => _isComandoEnviado = true;

        // El shell confirmó que empezó el comando (su marca de inicio, EscanerMarcador): desde aquí admite ssh_input.
        public bool IsInicioVisto => _inicioVisto.Task.IsCompletedSuccessfully;

        // Cuándo llegó esa marca (Stopwatch.GetTimestamp): el Ctrl+C de una interrupción espera a que pase un poco desde ella
        // (SesionShell.EsperarElInicioAsync).
        public Task<long> InicioVisto => _inicioVisto.Task;

        public void MarcarInicioVisto() => _ = _inicioVisto.TrySetResult(Stopwatch.GetTimestamp());

        // El shell respondió a la línea del comando con su marca de inicio y un código: no lo va a ejecutar (la petición termina
        // enseguida con su causa). Nunca admitirá ssh_input.
        public bool IsInicioRechazado => _isInicioRechazado;

        public void MarcarInicioRechazado() => _isInicioRechazado = true;

        public void MarcarEnvioIniciado() => _isEnvioIniciado = true;

        // El script de esta petición pedía sudo y el shell que lo recibió no tiene (RutasShell.Sudo vacía): el lanzador sale
        // sin ejecutar nada (ConstructorComando.IsSinSudo). Lo marca la sesión al componer el envío, con la misma condición
        // con que el lanzador decide; quien explica el fallo no tiene que deducirlo del código ni de una salida que no enseña.
        public bool IsSinSudoEnElServidor => _mensajeSinSudo is not null;

        // El error que dice por qué (ConstructorComando.MensajeSinSudoPara: no está, o está y no se puede ejecutar).
        public string? MensajeSinSudoEnElServidor => _mensajeSinSudo;

        public void MarcarSinSudoEnElServidor(string mensaje) => _mensajeSinSudo = mensaje;

        public void MarcarNoEjecutada() => _isNoEjecutada = true;

        // V rechazó el envío con este código (MarcadorFin.CodigoDirectorio*, CodigoFueraDelDirectorio): no se ejecutó. ssh_set_cwd
        // lo usa para dar su propio error (su petición no es un comando del usuario).
        public int? CodigoRechazoDirectorio { get; private set; }

        public void MarcarRechazoDirectorio(int codigo)
        {
            _isNoEjecutada = true;
            CodigoRechazoDirectorio = codigo;
        }

        // true una sola vez, y solo si hay líneas descartadas: quien lo recibe da el aviso (el final de esta petición o la
        // respuesta del comando siguiente, lo que llegue antes); nadie más lo repite.
        public bool IsAvisoTecleadoTomado => Volatile.Read(ref _isAvisoTecleadoTomado) == 1;

        public bool TryTomarAvisoTecleado() => LineasTecleadoDescartadas > 0 && Interlocked.Exchange(ref _isAvisoTecleadoTomado, 1) == 0;

        public void FijarLineasTecleadoDescartadas(int lineas, string? idComandoQueNoLeyo)
        {
            _idComandoQueNoLeyo = idComandoQueNoLeyo;
            Volatile.Write(ref _lineasTecleadoDescartadas, lineas);
        }

        // Lo fija el bucle de la sesión antes de enviar el comando, y lo rehace al compactar la cadena
        // (CompactarAvisosTecleadoPendientes); lo lee quien construye las respuestas, en otro hilo.
        public void FijarAnteriorConTecleadoDescartado(Peticion? anterior) => _anteriorConTecleadoDescartado = anterior;

        // Lo llama la respuesta que ya recorrió la cadena (HerramientasSsh.Resultado): suelta el enlace solo si sigue siendo el
        // que recorrió, para no pisar el que el bucle fije después.
        public void SoltarAnteriorConTecleadoDescartado(Peticion recorrida) => _ = Interlocked.CompareExchange(ref _anteriorConTecleadoDescartado, null, recorrida);

        // true si trajo líneas tecleadas descartadas y ninguna respuesta ha dado aún su aviso.
        public bool IsAvisoTecleadoPendiente => LineasTecleadoDescartadas > 0 && !IsAvisoTecleadoTomado;

        // Tope de peticiones con el aviso pendiente que se enlazan (CompactarAvisosTecleadoPendientes) y que recorre una
        // respuesta (HerramientasSsh.AvisosTecleadoDeAnteriores). Cada respuesta de ssh_exec, ssh_input y ssh_output da los
        // avisos de las enlazadas, así que con un uso normal quedan una o dos; si se pasara, los avisos más antiguos no se
        // detallan, pero se cuentan (AvisosTecleadoOmitidos) y la respuesta siguiente dice cuántos comandos y cuántas líneas
        // fueron (antes la cadena crecía sin límite y su recorrido recursivo desbordaba la pila del servidor).
        public const int MaxAvisosTecleadoEnlazados = 16;

        // Los avisos omitidos de la sesión de esta petición (los fija el bucle de la sesión al enlazarla): los da la primera
        // respuesta que llega (HerramientasSsh.Resultado).
        public AvisosTecleadoOmitidos? AvisosTecleadoOmitidos { get; private set; }

        public void FijarAvisosTecleadoOmitidos(AvisosTecleadoOmitidos omitidos) => AvisosTecleadoOmitidos = omitidos;

        // Solo el bucle de la sesión, antes de enlazar la petición siguiente a 'ultima'. Deja la cadena que empieza en 'ultima'
        // solo con las peticiones cuyo aviso sigue pendiente, en el mismo orden y como mucho MaxAvisosTecleadoEnlazados, y
        // devuelve su cabeza (null si no queda ninguna): las ya avisadas no se retienen ni se recorren otra vez. Una dada puede
        // tener detrás una pendiente (el error de una herramienta da el aviso suyo sin recorrer los anteriores), por eso no basta
        // con mirar la cabeza. Las pendientes que no caben (las más antiguas) se dan por tomadas y se suman a 'omitidos', que
        // la respuesta siguiente resume: nadie las repite ni se pierden en silencio. Entre dos llamadas solo se añade una
        // cabeza, así que el recorrido es corto (como mucho una de más); el tope de visitas es defensa. Quien recorre a la vez
        // la cadena ve el enlace viejo o el nuevo: los dos llevan a pendientes, y la que se toma aquí ya no la da.
        internal static Peticion? CompactarAvisosTecleadoPendientes(Peticion? ultima, AvisosTecleadoOmitidos? omitidos = null)
        {
            Peticion? cabeza = null;
            Peticion? previa = null;
            int enlazadas = 0;
            for (int visitadas = 0; ultima is not null && visitadas < 4 * MaxAvisosTecleadoEnlazados; visitadas++)
            {
                Peticion actual = ultima;
                ultima = actual.AnteriorConTecleadoDescartado;
                if (!actual.IsAvisoTecleadoPendiente)
                    continue;

                if (enlazadas == MaxAvisosTecleadoEnlazados)
                {
                    if (omitidos is not null && actual.TryTomarAvisoTecleado())
                        omitidos.Sumar(actual.LineasTecleadoDescartadas);
                    continue;
                }

                if (previa is null)
                    cabeza = actual;
                else
                    previa.FijarAnteriorConTecleadoDescartado(actual);
                previa = actual;
                enlazadas++;
            }

            previa?.FijarAnteriorConTecleadoDescartado(null);
            return cabeza;
        }

        // El final del bucle de la cola ante una excepción imprevista: Error con -1 y su aviso («Error interno: …»), y la petición
        // lo recuerda (IsErrorInterno) para que el error de quien la lanzó no culpe a la apertura ni al cierre del shell.
        public bool TryFinalizarErrorInterno(string aviso)
        {
            lock (_candado)
            {
                if (IsFinalizada || _isFinalReservado)
                    return false;

                _isErrorInterno = true;
                FinalizarBajoCandado(EstadoPeticionEnum.Error, -1, aviso);
            }

            _ = _finalizacion.TrySetResult();
            return true;
        }

        public bool TryFinalizar(EstadoPeticionEnum estado, int codigo, string? aviso, bool isPorVaciarCola = false, bool isPorDescarte = false)
        {
            if (!estado.IsFinal())
                throw new ArgumentException($"{estado} no es un estado final.", nameof(estado));

            lock (_candado)
            {
                if (IsFinalizada || _isFinalReservado)
                    return false;

                if (isPorVaciarCola)
                    _isParadaPorVaciarCola = true;
                if (isPorDescarte)
                    _isTerminadaPorDescarte = true;
                FinalizarBajoCandado(estado, codigo, aviso);
            }

            _ = _finalizacion.TrySetResult();
            return true;
        }

        // ssh_reset_shell, bajo el candado del proceso de su sesión: se queda con el final de la petición que tiene el bucle de
        // la cola y lo publica después, con su canal ya cerrado (PublicarFinalReservado), para que quien la espera no despierte
        // antes. Mientras tanto nadie más la termina (TryFinalizar, SolicitarCancelacion y los rechazos no hacen nada: el
        // bucle, al ver el canal cerrado, la daría por shell perdido) y su comando no se envía (IsTerminadaOReservada). false si
        // ya terminó o ya tenía un final reservado.
        public bool TryReservarFinal(EstadoPeticionEnum estado, int codigo, string? aviso, bool isPorVaciarCola = false)
        {
            if (!estado.IsFinal())
                throw new ArgumentException($"{estado} no es un estado final.", nameof(estado));

            lock (_candado)
            {
                if (IsFinalizada || _isFinalReservado)
                    return false;

                if (isPorVaciarCola)
                    _isParadaPorVaciarCola = true;
                (_estadoReservado, _codigoReservado, _avisoReservado) = (estado, codigo, aviso);
                _isAvisoReservadoTapado = false;
                _isFinalReservado = true;
                // Quien la cortó ya pidió su final: desde aquí no admite entrada de ssh_input (SesionShell.IsAdmisibleBajoCandado),
                // y ssh_input dice que se está cancelando, no que el canal se cerró desde el servidor.
                _isCancelacionSolicitada = true;
                return true;
            }
        }

        // El aviso reservado se tapa una sola vez: sellado entre la reserva y la publicación (ssh_disconnect en medio), ya está
        // tapado con los secretos de la sesión y se publica así; si no, lo tapa el final (con la sesión ya liberada, como la marca).
        // Antes el final lo volvía a tapar también sellado: con la sesión liberada, salía entero como la marca y se perdía lo que
        // decía (el aviso de ssh_reset_shell).
        public bool PublicarFinalReservado()
        {
            lock (_candado)
            {
                if (!_isFinalReservado || IsFinalizada)
                    return false;

                FinalizarBajoCandado(_estadoReservado, _codigoReservado, _avisoReservado, isAvisoTapado: _isAvisoReservadoTapado);
                _avisoReservado = null;
            }

            _ = _finalizacion.TrySetResult();
            return true;
        }

        // Sin enviarla: la sesión vio que su conexión va a un destino de solo lectura. Las señales solo si la termina este
        // rechazo (si ya había terminado o tenía un final reservado, no se dice de ella lo que no la terminó).
        public bool TryRechazarSoloLectura(string? mensaje, bool isSinComprobar)
        {
            lock (_candado)
            {
                if (IsFinalizada || _isFinalReservado)
                    return false;

                _isRechazoSinComprobar = isSinComprobar;
                _isRechazadaSoloLectura = true;
                FinalizarBajoCandado(EstadoPeticionEnum.Error, -1, mensaje);
            }

            _ = _finalizacion.TrySetResult();
            return true;
        }

        // Sin enviarla: la instantánea es de otra sesión del destino (IsRechazadaOtraSesion). Como TryRechazarSoloLectura.
        // isPorDescarte: esa sesión no llegó a conectarse y la descartó un ssh_disconnect (IsTerminadaPorDescarte).
        public bool TryRechazarOtraSesion(string mensaje, bool isPorDescarte = false)
        {
            lock (_candado)
            {
                if (IsFinalizada || _isFinalReservado)
                    return false;

                _isRechazadaOtraSesion = true;
                if (isPorDescarte)
                    _isTerminadaPorDescarte = true;
                FinalizarBajoCandado(EstadoPeticionEnum.Error, -1, mensaje);
            }

            _ = _finalizacion.TrySetResult();
            return true;
        }

        // plazo: la interrumpe el plazo de quien la lanzó (una herramienta que la esperó ese tiempo), no una cancelación: termina
        // en TiempoAgotado con ese plazo (PlazoVencido), no en Cancelado. Antes se presentaba como «Cancelado», y nadie la había
        // cancelado.
        public bool SolicitarCancelacion() => SolicitarCancelacion(null);

        // ssh_reset_shell (SesionShell.SolicitarResetConLimpieza), tras terminarla y cerrar el canal de su shell: despierta al
        // bucle que la ejecutaba (también si espera la apertura de un shell), que ya no tiene canal al que mandar Ctrl+C ni el
        // comando. Como SolicitarCancelacion, en el pool y fuera de quien llama.
        public void Interrumpir() => _ = ThreadPool.UnsafeQueueUserWorkItem(static interrupcion => interrupcion.Cancel(), _interrupcion, preferLocal: false);

        public bool SolicitarCancelacion(TimeSpan? plazo) => SolicitarCancelacion(plazo, avisoEncolada: null);

        // avisoEncolada: el aviso con que termina si aún estaba en la cola (sin plazo); null, el de ssh_cancel. ssh_reset_shell con
        // vaciarCola=true usa esta misma cancelación con el suyo (SesionShell.SolicitarResetConLimpieza), e isPorVaciarCola: si la
        // termina aquí, la marca (IsParadaPorVaciarCola). false si ya terminó o su final ya lo reservó otro (el reset que la
        // cortó, que la publica con su canal cerrado y ya pidió su cancelación): antes, una reservada aún en la cola la terminaba
        // aquí con otro final, y con isPorVaciarCola la marcaba aunque no fuera ese el final que la terminaba.
        public bool SolicitarCancelacion(TimeSpan? plazo, string? avisoEncolada, bool isPorVaciarCola = false)
        {
            lock (_candado)
            {
                if (IsFinalizada || _isFinalReservado)
                    return false;

                if (Estado == EstadoPeticionEnum.Encolado)
                {
                    if (plazo is { } vencido)
                        FinalizarBajoCandado(EstadoPeticionEnum.TiempoAgotado, 130, $"Tiempo agotado ({vencido.TotalSeconds:0.#} s): el comando no llegó a enviarse.");
                    else
                    {
                        if (isPorVaciarCola)
                            _isParadaPorVaciarCola = true;
                        FinalizarBajoCandado(EstadoPeticionEnum.Cancelado, 130, avisoEncolada ?? "Cancelada antes de empezar.");
                    }
                    _ = _finalizacion.TrySetResult();
                    return true;
                }

                if (plazo is { } plazoEnCurso && !_isCancelacionSolicitada)
                    Volatile.Write(ref _ticksPlazoVencido, Math.Max(plazoEnCurso.Ticks, 1));
                _isCancelacionSolicitada = true;
            }

            // Fuera del candado y en el pool: Cancel ejecuta de forma síncrona los callbacks registrados, y con ellos la
            // continuación del bucle que interrumpe el comando, que espera (acotado) al candado de escritura del shell si lo
            // retiene una entrada atascada en un envío que el servidor no acepta: quien cancela (ssh_cancel, ssh_reset_shell)
            // no debe quedarse dentro.
            _ = ThreadPool.UnsafeQueueUserWorkItem(static interrupcion => interrupcion.Cancel(), _interrupcion, preferLocal: false);
            return true;
        }

        // El aviso final cita a veces lo que dio el servidor (su $HOME, un directorio, el motivo de guardarSalida, el mensaje
        // de una excepción) y se conserva con la petición, también tras ssh_disconnect, cuando la sesión cerrada ya no se tapa
        // en la respuesta: se guarda tapado con los secretos de su sesión, como su salida. Con la sesión ya liberada (un final
        // que llega tras el sello), sale como la marca: la búsqueda lo dice en su misma toma (TaparConLaSesion). Antes, con la
        // sesión liberada no se buscaba y se guardaba en claro, sobre lo sellado.
        private string? TaparAviso(string? aviso) => TaparConLaSesion(aviso);

        // La salida se cierra antes de publicar el estado final: quien ve el estado final lee ya la salida sin nada retenido
        // por si era el principio de un secreto (BufferSalida.Cerrar). Los argumentos y los datos del script de una herramienta,
        // a cero en toda salida: también si terminó sin enviarse (cancelada en la cola, rechazada por solo lectura o por otra
        // sesión, plazo al abrir el shell…), que antes los dejaba en claro en el registro de peticiones terminadas.
        // Ligada con la sesión abierta y liberada sin sellarla (nació o se registró a la vez que el cierre), se sella antes, sin los
        // secretos, como en TryFinalizarConTexto: antes solo lo hacía el final con texto de una transferencia, y los demás finales
        // la dejaban en el registro 30 min con su descripción y su comando en claro.
        // isAvisoTapado: 'aviso' ya está tapado con los secretos de la sesión (el reservado, sellado antes de publicarlo).
        private void FinalizarBajoCandado(EstadoPeticionEnum estado, int codigo, string? aviso, bool isAvisoTapado = false)
        {
            if (SecretosSesion is { HasRegistrado: true, IsLiberado: true })
                SellarBajoCandado();
            ScriptHerramienta?.Borrar();
            Salida.Cerrar();
            if (Comando.Length > MaxCaracteresRetenidos)
                Comando = Comando[..CorteUtf16.SinPartirPar(Comando, MaxCaracteresRetenidos)];
            Volatile.Write(ref _codigoSalida, codigo);
            Volatile.Write(ref _aviso, isAvisoTapado ? aviso : TaparAviso(aviso));
            Volatile.Write(ref _avisoEnCurso, null);
            Volatile.Write(ref _finTimestamp, _reloj.GetTimestamp());
            Volatile.Write(ref _estado, (int)estado);
        }
    }
}
