using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Seguridad;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Sesion
{
    // Punto de entrada del núcleo: una SesionShell por destino y claves (DestinoSsh.ClaveSesion), creada bajo demanda. Cada
    // sesión recuerda los alias con los que se abrió o usó (hasta MaxAliasPorSesion), para que ssh_disconnect y ssh_status
    // con un alias la encuentren aunque después cambie el HostName (o las claves) del alias en la configuración de ssh.
    public sealed class GestorSesiones(
        IFabricaConexion fabrica,
        LimitadorConexiones limitador,
        RegistroPeticiones registro,
        OpcionesNativeSsh opciones,
        TimeProvider reloj,
        ILoggerFactory loggerFactory,
        IResolutorDestino? resolutor = null) : IAsyncDisposable
    {
        public static readonly TimeSpan TimeoutMinimo = TimeSpan.FromSeconds(1);

        // Lo que ssh_disconnect espera, además de la espera tras Ctrl+C, a que las transferencias que cortó publiquen su final
        // (EsperarTransferenciasCortadasAsync): el mismo margen que la espera de una herramienta interrumpida.
        private static readonly TimeSpan MargenEsperaTransferenciasCortadas = TimeSpan.FromSeconds(2);
        public static readonly TimeSpan TimeoutMaximo = TimeSpan.FromHours(1);

        // Alias que recuerda cada sesión (docs/configuracion.md; ssh_disconnect y ssh_status lo citan si una sesión llegó al tope sin guardar
        // el alias pedido).
        public const int MaxAliasPorSesion = 64;

        private readonly Lock _candado = new();

        private readonly Dictionary<string, EntradaSesion> _sesiones = new(StringComparer.Ordinal);

        // Sesiones cerradas por ssh_disconnect, por clave de sesión (con _candado), que solo crece: lo anota Entrar y lo mira el
        // atado (DestinoDeLlamada.CierresAlEntrar). Una entrada por clave que se haya desconectado alguna vez.
        private readonly Dictionary<string, long> _cierres = new(StringComparer.Ordinal);

        // Los cortes de ssh_disconnect, con _candado, que solo crecen: el instante (InstantesLlamadas) del último ssh_disconnect de
        // cada destino pedido (_cortes, por su alcance: AlcanceDelCorte) y de cada sesión que cerró (_cortesDeSesiones, por su
        // clave de sesión). Los anota el corte aunque no haya ninguna sesión que cerrar. Lo que llegó antes que ese
        // ssh_disconnect (sin orden de llegada, lo que entró antes de que cortara) y aún no se había atado a una sesión ya no se
        // ata a ninguna (IsCortadaTrasLlegar) si ese ssh_disconnect la cerraría de estar abierta (IsAlcanzada, el mismo criterio
        // con que elige las que cierra) o cerró la de su clave, haya o no sesión entonces. ssh_disconnect no espera a lo que
        // llegó antes (es la vía para abortar), y sin esto, con el gestor vacío, no contaba nada: lo de delante abría la conexión
        // después y lo que llegó detrás del ssh_disconnect corría en ella, con lo que había dejado lo de delante (medido con el
        // binario: 10 de 10); y con sesión, lo de delante que entraba después del cierre abría otra. Antes el corte iba solo por
        // la clave de sesión: ssh_disconnect(usuario@servidor) cierra las de ese destino con cualquier clave, pero lo que entró
        // antes por un alias con su propio IdentityFile (otra clave de sesión) no veía su corte y se conectaba después (medido
        // con el binario: 10 de 10). Una entrada por destino pedido y por clave que se haya desconectado alguna vez, como
        // _cierres.
        private readonly Dictionary<string, (DestinoSsh Pedido, long Instante)> _cortes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _cortesDeSesiones = new(StringComparer.Ordinal);
        private readonly ILogger _logger = loggerFactory.CreateLogger("NativeSsh.Sesion");

        // El log de la sesión, para lo que las herramientas registran (p. ej. un dato raro del servidor que se muestra marcado).
        internal ILogger ObtenerRegistro() => _logger;

        // El log con que se registra lo de una sesión concreta ('secretos', los de su petición), también después de que su cierre
        // los libere (LoggerSesionTapado); sin sesión, el de todas.
        internal ILogger RegistroDe(SecretosSesion? secretos) => secretos is null ? _logger : new LoggerSesionTapado(_logger, secretos);

        // La configuración de ssh. Las entradas de NATIVE_SSH_SOLO_LECTURA que son alias suyos se comparan por su HostName,
        // leído con ella igual que los destinos.
        private readonly IResolutorDestino? _resolutor = UsarConfiguracionEnSoloLectura(opciones.SoloLectura, opciones.SoloLecturaEnSesion, resolutor);
        private bool _isDispuesto;

        // Las sesiones que un ssh_disconnect sacó del gestor y que siguen cerrándose (CerrarYLiberarAsync), con _candado: el cierre
        // de native_ssh las incluye (CerrarAlSalirAsync), aunque ya no estén en _sesiones.
        private readonly Dictionary<SesionShell, SesionDesconectandose> _desconectando = new(ReferenceEqualityComparer.Instance);

        // El cierre de native_ssh (IniciarCierre), una sola vez, con _candado: lo lanza la parada del host y DisposeAsync lo espera.
        private Task? _cierreProceso;

        // Cancelado al empezar el cierre de native_ssh (TokenCierreProceso). Detrás de _resolutor: su inicializador lee ya con la configuración
        // de ssh las entradas de solo lectura.
        private readonly CancellationTokenSource _cerrandoProceso = LeerSoloLecturaAlArrancar(opciones.SoloLectura, resolutor, reloj);
        private int _isDisposeLlamado;

        // Los ssh_set_cwd en curso de cada sesión, que esperan las herramientas que dependen del directorio de trabajo.
        public CambiosDirectorioPendientes CambiosDirectorio { get; } = new();

        // herramienta: la herramienta de archivo o ssh_set_cwd que la lanza por el shell (Peticion.Herramienta), o null.
        // isGuardarSalida: ssh_exec con guardarSalida=true (Peticion.MarcaGuardado, SalidaGuardada).
        // herramientaEscritura: la herramienta de escritura que lo lanza (Peticion.HerramientaEscritura), o null.
        // descripcion y grupo: lo que se muestra de la petición y la llamada a la que pertenece (Peticion.Descripcion, Grupo).
        // En la sesión del destino (la crea si no existe), fuera de una llamada que ya se ató a una (las pruebas): lo que tiene que
        // correr en la sesión de su llamada, con su directorio o su temporal, va por Ejecutar(SesionDeLlamada…), que nunca crea ni
        // conecta otra. Antes esta también aceptaba la instantánea y la sesión esperada, y nadie las pasaba.
        public Peticion Ejecutar(string destinoTexto, string comando, TimeSpan timeout, string? herramienta = null, bool isGuardarSalida = false, string? herramientaEscritura = null, string? descripcion = null, Guid? grupo = null)
        {
            if (string.IsNullOrWhiteSpace(comando))
                throw new NativeSshException("El comando está vacío.");

            DestinoSsh destino = ParsearDestino(destinoTexto);
            SesionShell sesion = ObtenerOCrear(destino, InstantesLlamadas.DeEstaLlamada());
            return Encolar(destino, sesion, sesion, comando, timeout, herramienta, isGuardarSalida, herramientaEscritura, descripcion, grupo, null, null, null);
        }

        // Como Ejecutar, en la sesión de la llamada (Peticion.SesionEsperada, y la instantánea si depende del directorio):
        // nunca crea ni conecta otra. Si se cerró o el destino ya lleva a otra (IsVigente), se rechaza sin enviarla
        // (Peticion.IsRechazadaOtraSesion). isConTemporal: lo que necesita es el temporal que la llamada subió a su sesión
        // (el aviso lo dice).
        // isDirectorioLibre: no exige el directorio de trabajo (Peticion.IsDirectorioLibre).
        // script: el de una herramienta (Peticion.ScriptHerramienta); 'comando' es entonces su script.
        // isUltimoPaso: la última orden por el shell de la llamada (ILlegadaLlamada.PasoEnLaCola).
        public Peticion Ejecutar(SesionDeLlamada llamada, string comando, TimeSpan timeout, string? herramienta = null, bool isGuardarSalida = false, string? herramientaEscritura = null, string? descripcion = null, Guid? grupo = null, InstantaneaDirectorio? instantanea = null, bool isConTemporal = false, bool isDirectorioLibre = false, bool isSoloApertura = false, ScriptHerramienta? script = null, bool isUltimoPaso = false)
        {
            if (string.IsNullOrWhiteSpace(script?.Script ?? comando))
                throw new NativeSshException("El comando está vacío.");

            SesionShell esperada = instantanea?.Sesion ?? llamada.Sesion;
            SesionShell? sesion = SesionSiSigue(ParsearDestino(llamada.Texto), esperada);
            string clave = esperada.Destino.Clave;
            // La de una sesión que no llegó a conectarse y descartó un ssh_disconnect, con su propio aviso (el mismo que da
            // ssh_set_cwd): no se envió nada y se puede repetir. Es la causa aunque la orden dependa del directorio o del temporal
            // de la llamada (una sesión que no se conectó no tiene ni uno ni otro), así que va antes, y la petición queda marcada
            // así (Peticion.IsTerminadaPorDescarte): las herramientas dan ese texto por la marca. Antes iba detrás de los otros
            // dos y una escritura daba «se cerró o cambió…».
            bool isDescartada = sesion is null && esperada.IsDescartadaPorDisconnect;
            string aviso = isDescartada ? SesionShell.MensajeDescartadaSinConectar(clave) : instantanea is not null ? SesionShell.AvisoOtraSesion(clave) : isConTemporal ? SesionShell.AvisoOtraSesionDeLaLlamada(clave) : SesionShell.AvisoLlamadaSinSesion(clave);
            return Encolar(llamada.Destino, sesion, sesion ?? esperada, comando, timeout, herramienta, isGuardarSalida, herramientaEscritura, descripcion, grupo, instantanea, llamada.Sesion, aviso, isDirectorioLibre, isSoloApertura, llamada.HomeExigido, script, llamada.InstanteAlEntrar, isUltimoPaso, isDescartada);
        }

        // La petición en el registro y en la cola de 'sesion'; sin sesión (la de la llamada ya no es la del destino), rechazada
        // con 'avisoOtraSesion'.
        // deLaLlamada: la sesión con que la llamada compuso la petición ('sesion' o, si ya no es la del destino, la que esperaba):
        // la petición queda ligada a sus secretos desde que nace, también la que se rechaza. Su descripción lleva lo que dio esa
        // sesión (su $HOME, su directorio de trabajo), y antes la rechazada se registraba sin los secretos de ninguna: salía en
        // claro con la sesión abierta y, como el sello de ssh_disconnect no la alcanzaba, también después.
        // instanteLlamada: el instante en que llegó la llamada (Peticion.InstanteDeLaLlamada).
        // isRechazoPorDescarte: si se rechaza, es porque la sesión de la llamada no llegó a conectarse y la descartó un
        // ssh_disconnect (Peticion.IsTerminadaPorDescarte).
        private Peticion Encolar(DestinoSsh destino, SesionShell? sesion, SesionShell deLaLlamada, string comando, TimeSpan timeout, string? herramienta, bool isGuardarSalida, string? herramientaEscritura, string? descripcion, Guid? grupo, InstantaneaDirectorio? instantanea, SesionShell? sesionEsperada, string? avisoOtraSesion, bool isDirectorioLibre = false, bool isSoloApertura = false, string? homeExigido = null, ScriptHerramienta? script = null, long? instanteLlamada = null, bool isUltimoPaso = false, bool isRechazoPorDescarte = false)
        {
            Peticion peticion = new(destino, comando, Ajustar(timeout), opciones.MaxBytesSalidaPorPeticion, reloj, isGuardarSalida ? IdentidadShell.NuevoTestigo() : null, script) { Herramienta = herramienta, HerramientaEscritura = herramientaEscritura, Descripcion = descripcion, Grupo = grupo, Instantanea = instantanea, SesionEsperada = sesionEsperada, IsDirectorioLibre = isDirectorioLibre, IsSoloApertura = isSoloApertura, HomeExigido = homeExigido, InstanteDeLaLlamada = instanteLlamada };
            // Los secretos de ssh_input de la sesión, antes de que nada escriba en su salida: la de un comando de ssh_exec los
            // tapa al escribirse; la de una herramienta, al componer lo que de ella llega al modelo.
            LigarYRegistrar(peticion, deLaLlamada.Secretos, isTaparEnLaSalida: herramienta is null);
            InstantesLlamadas.Llegada?.AnotarPeticion(peticion);
            if (sesion is not null)
                EncolarEnSuTurno(sesion, peticion, isUltimoPaso);
            else
                _ = peticion.TryRechazarOtraSesion(avisoOtraSesion!, isRechazoPorDescarte);
            return peticion;
        }

        // Por stdio, la orden de una llamada ordenada (ssh_exec, ssh_write_file, ssh_replace_file_content, ssh_set_cwd y la
        // colocación de ssh_upload_file) entra en la cola de la sesión cuando las llamadas ordenadas que llegaron antes con su
        // mismo texto de destino han dejado allí su último paso (ILlegadaLlamada.TurnoEnLaCola): el SDK atiende cada mensaje en
        // su propia tarea, y lo que llegaba después entraba a veces antes (medido con el binario: cinco ssh_exec del mismo turno
        // fuera de orden 91 de 100). Solo se aplaza la entrada: la petición ya está registrada (su id, ssh_status, ssh_cancel) y
        // la llamada responde en su propia espera. Sin llegada (HTTP), entra al momento.
        private void EncolarEnSuTurno(SesionShell sesion, Peticion peticion, bool isUltimoPaso)
        {
            ILlegadaLlamada? llegada = InstantesLlamadas.Llegada;
            Task? turno = llegada?.TurnoEnLaCola();
            if (turno is null || turno.IsCompletedSuccessfully)
            {
                sesion.Encolar(peticion);
                llegada?.PasoEnLaCola(isUltimoPaso, isAplazada: turno is not null);
                return;
            }

            // Mientras espera su turno, está en la lista de su sesión: ssh_reset_shell con vaciarCola=true la ve, la para y la
            // nombra en su respuesta (SesionShell.VaciarColaBajoCandado).
            sesion.AnotarEnEsperaDeTurno(peticion);
            _ = EncolarCuandoLeToqueAsync(sesion, peticion, turno, llegada!, isUltimoPaso);
        }

        // La orden que espera su turno: entra en la cola en cuanto le toca. Si una llamada anterior no deja su último paso a
        // tiempo, termina sin enviarse, como una encolada cancelada, con el aviso que lo dice; si la sesión se cierra mientras
        // espera, como las que el cierre encuentra en la cola. Una que ya terminó (ssh_cancel, o la paró un ssh_reset_shell con
        // vaciarCola=true) no entra (SesionShell.Encolar). Sale de la lista de su sesión y PasoEnLaCola, una sola vez, pase lo
        // que pase.
        private async Task EncolarCuandoLeToqueAsync(SesionShell sesion, Peticion peticion, Task turno, ILlegadaLlamada llegada, bool isUltimoPaso)
        {
            try
            {
                try
                {
                    await turno.WaitAsync(sesion.TokenCierre).ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    // Flujo normal: una llamada anterior no dejó su último paso en la cola a tiempo; esta no se envía y su aviso lo dice.
                    DepuracionInterna.Escribir($"petición {peticion.IdTexto} sin turno en la cola de {sesion.Destino.Clave}: {ex.Message}");
                    _ = peticion.SolicitarCancelacion(plazo: null, ex.Message);
                }
                catch (OperationCanceledException ex) when (sesion.TokenCierre.IsCancellationRequested)
                {
                    // Flujo normal: la sesión se cierra mientras la petición espera su turno. Si el turno falla después, su fallo
                    // se observa.
                    DepuracionInterna.Escribir($"petición {peticion.IdTexto} sin turno: la sesión con {sesion.Destino.Clave} se cierra: {ex.Message}");
                    TareasAbandonadas.Observar(turno, "el turno en la cola de una orden cuya sesión se cerró", _logger);
                    _ = sesion.FinalizarSinEnviarAlCerrar(peticion, EstadoPeticionEnum.Cancelado, 130, SesionShell.AvisoCerradaAntesDeEjecutar);
                }

                sesion.Encolar(peticion);
            }
            catch (Exception ex)
            {
                // Un fallo no previsto no la deja esperando para siempre: termina sin enviarse, con el error visible, y el log
                // lo guarda. Su mensaje, imprevisto, puede traer texto del servidor: sale como el «Error interno» del bucle de la
                // cola (SesionShell.COLA), escapado y con los secretos de su sesión tapados antes (EscaparMensajeExcepcion, sin depender
                // del contexto de la llamada: esta tarea sigue después de que la llamada responda), y la
                // petición lo recuerda (TryFinalizarErrorInterno, IsErrorInterno) para que el error de quien la lanzó no culpe a
                // la apertura ni al cierre del shell, que no fallaron.
                DepuracionInterna.Escribir($"petición {peticion.IdTexto} sin turno por un error inesperado: {ex.GetType().Name}: {ex.Message}");
                RegistroDe(sesion.Secretos).ErrorInesperado(ex, sesion.Destino.Clave);
                _ = peticion.TryFinalizarErrorInterno($"Error interno: {NativeSsh.Herramientas.HerramientasSsh.EscaparMensajeExcepcion(ex, sesion.Secretos)}");
            }
            finally
            {
                sesion.QuitarDeEsperaDeTurno(peticion);
                llegada.PasoEnLaCola(isUltimoPaso, isAplazada: true);
            }
        }

        // Como Ejecutar, pero en esa sesión aunque el destino ya lleve a otra (el borrado del temporal de una escritura volcada,
        // que está en ella), y solo si sigue abierta: cerrada, se rechaza sin enviarla, sin abrir otra ni volver a conectar
        // (Peticion.IsRechazadaOtraSesion). Abierta, solo va al shell que ya tiene en su conexión viva (Peticion.IsSinReabrir).
        // isDirectorioLibre: no exige el directorio de trabajo (Peticion.IsDirectorioLibre).
        public Peticion EjecutarEnSesion(SesionShell sesion, string comando, TimeSpan timeout, string? herramienta, string? herramientaEscritura, string? descripcion, Guid? grupo, bool isDirectorioLibre = false, ScriptHerramienta? script = null, bool isUltimoPaso = false)
        {
            if (string.IsNullOrWhiteSpace(script?.Script ?? comando))
                throw new NativeSshException("El comando está vacío.");

            bool isAbierta;
            lock (_candado)
            {
                ObjectDisposedException.ThrowIf(_isDispuesto, this);
                isAbierta = _sesiones.TryGetValue(sesion.Destino.ClaveSesion, out EntradaSesion? entrada) && ReferenceEquals(entrada.Sesion, sesion);
            }

            Peticion peticion = new(sesion.Destino, comando, Ajustar(timeout), opciones.MaxBytesSalidaPorPeticion, reloj, script: script) { Herramienta = herramienta, HerramientaEscritura = herramientaEscritura, Descripcion = descripcion, Grupo = grupo, SesionEsperada = sesion, IsSinReabrir = true, IsDirectorioLibre = isDirectorioLibre };
            ContextoTapado.Anotar(sesion.Secretos);
            LigarYRegistrar(peticion, sesion.Secretos, isTaparEnLaSalida: herramienta is null);
            InstantesLlamadas.Llegada?.AnotarPeticion(peticion);
            if (isAbierta)
                EncolarEnSuTurno(sesion, peticion, isUltimoPaso);
            else
                _ = peticion.TryRechazarOtraSesion($"No se ha enviado: la sesión con {sesion.Destino.Clave} ya se cerró.");
            return peticion;
        }

        // ssh_upload_file, ssh_download_file y la escritura volcada: la petición de la transferencia, ya en ejecución y en el
        // registro (ssh_status, ssh_output, ssh_cancel), sin pasar por la cola del shell, en la sesión de la llamada, cuyos
        // canales usa. Si la sesión se cerró o el destino ya lleva a otra (p. ej. mientras esperaba a un ssh_set_cwd), error
        // sin registrar nada. Quien la usa enlaza a su token el del cierre de esa sesión (SesionShell.TokenCierre), para que
        // ssh_disconnect la interrumpa.
        public Peticion RegistrarTransferencia(SesionDeLlamada llamada, EstadoTransferencia transferencia, TimeSpan timeout, Guid grupo)
        {
            ExigirVigente(llamada);
            string descripcion = $"[{transferencia.Herramienta}] {transferencia.Origen} -> {transferencia.Destino}";
            Peticion peticion = new(llamada.Destino, descripcion, Ajustar(timeout), opciones.MaxBytesSalidaPorPeticion, reloj) { Herramienta = transferencia.Herramienta, Descripcion = descripcion, Grupo = grupo, Transferencia = transferencia };
            // Su salida es solo el texto del resultado (Peticion.TryFinalizarConTexto), que puede citar lo que dio el servidor
            // (su error, el stderr de un script) y llega a ella ya tapado, para que ssh_output lo dé tapado también tras
            // ssh_disconnect.
            _ = peticion.TryMarcarEjecutando();
            LigarYRegistrar(peticion, llamada.Sesion.Secretos, isTaparEnLaSalida: true);
            // Mientras la transferencia sigue, quien espera su turno detrás de esta llamada no cuenta su tope (una escritura
            // volcada sube su contenido antes de colocarlo).
            InstantesLlamadas.Llegada?.AnotarPeticion(peticion);
            return peticion;
        }

        // La petición, ligada a los secretos de su sesión y en el registro, sin hueco frente al sello del cierre (LiberarSecretos):
        // aquí se registra y después se mira si la sesión ya se liberó; allí se libera y después se vuelve a sellar lo que hay en
        // el registro, con una barrera en medio en los dos lados. Así uno de los dos ve siempre al otro: la segunda pasada del
        // cierre la encuentra en el registro, o aquí se ve la sesión liberada y se sella (sin los secretos: como la marca).
        // Sellar dos veces no hace nada. Antes solo se miraba al ligarla, antes de registrarla: si las dos pasadas del sello caían
        // entre las dos cosas, quedaba en el registro 30 min sin sellar, con la sesión liberada y lo que guardaba (su
        // descripción, su comando, las rutas de su transferencia) en claro.
        private void LigarYRegistrar(Peticion peticion, SecretosSesion secretos, bool isTaparEnLaSalida)
        {
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida);
            opciones.AntesDeRegistrarPeticionPrueba?.Invoke(peticion);
            registro.Registrar(peticion);
            Interlocked.MemoryBarrier();
            if (secretos.IsLiberado)
                peticion.Sellar();
        }

        // Herramientas de solo lectura: canal exec en la sesión del destino, sin pasar por su cola ni por el registro.
        public Task<ResultadoCanalExec> EjecutarExecAsync(string destinoTexto, string script, TimeSpan timeout, CancellationToken cancellationToken)
        {
            DestinoSsh destino = ParsearDestino(destinoTexto);
            return ObtenerOCrear(destino, InstantesLlamadas.DeEstaLlamada()).EjecutarExecAsync(script, Ajustar(timeout), cancellationToken);
        }

        // Como EjecutarExecAsync, en la sesión de la llamada, solo si sigue siendo la del destino (ExigirVigente).
        // isDirectorioExigido: el script usa una ruta relativa; si el directorio de trabajo ya no existe, no se ejecuta.
        // instantanea: el directorio de trabajo de la llamada (SesionShell.EjecutarExecAsync). escritura: la de una herramienta
        // que escribe, para que el canal (y el que mida antes el directorio de partida) compruebe si la conexión es de solo
        // lectura antes de abrirse.
        public Task<ResultadoCanalExec> EjecutarExecAsync(SesionDeLlamada llamada, string script, TimeSpan timeout, CancellationToken cancellationToken, bool isDirectorioExigido = false, InstantaneaDirectorio? instantanea = null, EscrituraPedida? escritura = null)
        {
            ExigirVigente(llamada);
            return llamada.Sesion.EjecutarExecAsync(script, Ajustar(timeout), cancellationToken, isDirectorioExigido, instantanea, escritura);
        }

        // El directorio de partida de la conexión de la sesión de la llamada (SesionShell.HomeDeLaConexionAsync), solo si sigue
        // siendo la del destino (ExigirVigente).
        // escritura: la de una herramienta que escribe (o que puede escribir, como podman): el canal comprueba antes de abrirse
        // si la conexión es de solo lectura.
        public Task<CapturaHome> HomeDeLaConexionAsync(SesionDeLlamada llamada, TimeSpan timeout, CancellationToken cancellationToken, EscrituraPedida? escritura = null)
        {
            ExigirVigente(llamada);
            return llamada.Sesion.HomeDeLaConexionAsync(Ajustar(timeout), cancellationToken, escritura);
        }

        // La sesión del destino (la crea si no existe, sin conectar), fuera de una herramienta (las pruebas). Las herramientas
        // usan Atar.
        public SesionShell ObtenerSesion(string destinoTexto) => Atar(destinoTexto).Sesion;

        // La única resolución del destino de una llamada que crea su sesión (si no existe, sin conectar), para la herramienta
        // que se ata al entrar, sin ninguna espera antes. La que espera algo antes de atarse anota al entrar (Entrar) y se ata
        // con eso. Si un ssh_disconnect de su destino cortó después de que llegara la llamada, error sin crear ni tocar
        // ninguna (ObtenerOCrear).
        public SesionDeLlamada Atar(string destinoTexto)
        {
            DestinoSsh resuelto = ParsearDestino(destinoTexto);
            (long instante, long lectura) = InstantesLlamadas.DeEstaLlamadaConSuLectura();
            SesionShell sesion = ObtenerOCrear(resuelto, instante);
            return new SesionDeLlamada(destinoTexto, resuelto, sesion) { InstanteAlEntrar = instante, InstanteLectura = lectura };
        }

        // Al entrar una herramienta, antes de su primera espera: el destino resuelto (la única resolución con la que la llamada
        // trabaja) y la sesión que tenía, sin crear nada (un destino de solo lectura rechazado no deja sesión).
        public DestinoDeLlamada Entrar(string destinoTexto)
        {
            DestinoSsh destino = ParsearDestino(destinoTexto);
            lock (_candado)
            {
                ObjectDisposedException.ThrowIf(_isDispuesto, this);
                SesionShell? existente = _sesiones.GetValueOrDefault(destino.ClaveSesion)?.Sesion;
                (long instante, long lectura) = InstantesLlamadas.DeEstaLlamadaConSuLectura();
                return new DestinoDeLlamada(destinoTexto, destino, existente, _cierres.GetValueOrDefault(destino.ClaveSesion)) { InstanteAlEntrar = instante, InstanteLectura = lectura };
            }
        }

        // Tras las esperas de la llamada: la sesión que tenía al entrar, o la del destino (creada si no existe, sin conectar)
        // si no tenía ninguna y ssh_disconnect no cerró ninguna de esa clave desde entonces (si otra llamada la creó sin
        // cierre de por medio, esa). Si la que tenía ya no es la del destino (ssh_disconnect la cerró), si no tenía y
        // se cerró alguna en medio (otra llamada la abrió y ssh_disconnect la cerró), si un ssh_disconnect de su clave cortó
        // después de que llegara la llamada (aunque no hubiera sesión: _cortes) o si el destino lleva ahora a otra conexión (la
        // configuración de ssh cambió), error (con OtraSesionException dentro) sin crear ni tocar ninguna.
        public SesionDeLlamada Atar(DestinoDeLlamada entrada) => AtarSiSigue(entrada, isCrear: true)!;

        // Como Atar(entrada), sin crear la sesión: null si no hay (ssh_set_cwd con "" en un destino de solo lectura, que ya
        // está en $HOME).
        public SesionDeLlamada? AtarSiExiste(DestinoDeLlamada entrada) => AtarSiSigue(entrada, isCrear: false);

        private SesionDeLlamada? AtarSiSigue(DestinoDeLlamada entrada, bool isCrear)
        {
            // Se vuelve a resolver antes de mirar las sesiones: el destino de la entrada solo vale si sigue siendo el de su
            // texto. La comparación va antes de crear nada (antes se creaba la sesión del destino viejo y se comparaba después).
            DestinoSsh ahora = ParsearDestino(entrada.Texto);
            if (!string.Equals(ahora.ClaveSesion, entrada.Destino.ClaveSesion, StringComparison.Ordinal))
                throw new NativeSshException(entrada.Existente is null ? SesionShell.MensajeDestinoCambiado(entrada.Destino.Clave) : SesionShell.MensajeLlamadaSinSesion(entrada.Destino.Clave), new OtraSesionException());

            lock (_candado)
            {
                ObjectDisposedException.ThrowIf(_isDispuesto, this);
                bool hasSesion = _sesiones.TryGetValue(entrada.Destino.ClaveSesion, out EntradaSesion? actual);
                // La causa, en este momento y bajo el candado con que ssh_disconnect la saca: si no llegó a conectarse y la descartó,
                // el texto de la sesión descartada (SesionShell.MensajeSinLaSesion).
                if (entrada.Existente is not null && (!hasSesion || !ReferenceEquals(actual!.Sesion, entrada.Existente)))
                    throw new NativeSshException(SesionShell.MensajeSinLaSesion(entrada.Existente), new OtraSesionException());
                if (entrada.Existente is null && _cierres.GetValueOrDefault(entrada.Destino.ClaveSesion) != entrada.CierresAlEntrar)
                    throw new NativeSshException(SesionShell.MensajeSesionCerradaAntesDeAtar(entrada.Destino.Clave), new OtraSesionException());
                if (IsCortadaTrasLlegar(entrada.Destino, entrada.InstanteAlEntrar))
                    throw new NativeSshException(SesionShell.MensajeLlegadaAntesDelCorte(entrada.Destino.Clave), new OtraSesionException());

                if (!hasSesion)
                {
                    if (!isCrear)
                        return null;

                    actual = new EntradaSesion(new SesionShell(entrada.Destino, fabrica, limitador, opciones, _logger));
                    _sesiones[entrada.Destino.ClaveSesion] = actual;
                }

                // Como ObtenerOCrear: la sesión recuerda el alias con que se usó (ssh_disconnect y ssh_status la encuentran por él).
                RecordarAlias(actual!, entrada.Destino);
                ContextoTapado.Anotar(actual!.Sesion.Secretos);
                return new SesionDeLlamada(entrada.Texto, entrada.Destino, actual!.Sesion) { InstanteAlEntrar = entrada.InstanteAlEntrar, InstanteLectura = entrada.InstanteLectura };
            }
        }

        // ¿Se cerró alguna sesión de la clave de la entrada desde que la llamada entró (ssh_disconnect)? Para decir qué quedó
        // del directorio de trabajo: sin sesión al entrar y sin sesión ahora, «se cerró» solo es verdad si se cerró alguna.
        public bool HasCerradoDesde(DestinoDeLlamada entrada)
        {
            lock (_candado)
                return _cierres.GetValueOrDefault(entrada.Destino.ClaveSesion) != entrada.CierresAlEntrar;
        }

        // ¿El destino de la llamada sigue llevando a su sesión? Resuelve el texto otra vez solo para comprobarlo: nunca crea
        // ni usa otra sesión. false si ssh_disconnect la cerró o la configuración de ssh lleva el destino a otra conexión.
        public bool IsVigente(SesionDeLlamada llamada) => SesionSiSigue(ParsearDestino(llamada.Texto), llamada.Sesion) is not null;

        // Error (con OtraSesionException dentro) si la sesión de la llamada ya no es la del destino (IsVigente); si no llegó a
        // conectarse y la descartó un ssh_disconnect, con el texto de la sesión descartada (SesionShell.MensajeSinLaSesion).
        public void ExigirVigente(SesionDeLlamada llamada)
        {
            if (!IsVigente(llamada))
                throw new NativeSshException(SesionShell.MensajeSinLaSesion(llamada.Sesion), new OtraSesionException());
        }

        // id null: el SDK lo enlaza tal cual (ValidadorArgumentos.IsDelTipo); sin esto, el cliente solo vería el error genérico.
        public Peticion BuscarPeticion(string? id) =>
            id is null
                ? throw new NativeSshException("'id' llegó como null: usa el id que devolvió ssh_exec (ssh_status lista los comandos recientes con el suyo).")
                : Anotada(registro.Buscar(id.Trim()) ?? throw new NativeSshException($"No existe la petición '{id}'. Puede que haya caducado; usa ssh_status para ver las recientes."));

        // La llamada en curso responde con lo de esta petición: los secretos de su sesión se tapan en la respuesta.
        private static Peticion Anotada(Peticion peticion)
        {
            ContextoTapado.Anotar(peticion.SecretosSesion);
            return peticion;
        }

        // utf8: el texto ya en UTF-8 (con secreto=true llega así desde el filtro de mensaje, sin pasar por un string).
        // Con secreto=true, la salida de la petición ya lo enmascara (BufferSalida.RegistrarSecreto, antes de llamar aquí); la
        // sesión borra su copia tras enviarlo, sea o no un secreto.
        public bool EnviarEntrada(Peticion peticion, ReadOnlySpan<byte> utf8, bool isEnviarEnter) =>
            EnviarEntrada(peticion, utf8, isEnviarEnter, generacionSoloLectura: null) == EntradaEnum.Enviada;

        // generacionSoloLectura: la del conjunto de solo lectura de la sesión (DestinosSoloLectura.Generacion) que quien llama
        // anotó antes de comprobarlo; si al ir a enviar ya es otra, no se envía (EntradaEnum.SoloLecturaCambiado).
        // cancellationToken llega a la espera del turno de escritura (antes no: la entrada esperaba sus 2 s aunque la llamada se
        // cancelara).
        public EntradaEnum EnviarEntrada(Peticion peticion, ReadOnlySpan<byte> utf8, bool isEnviarEnter, object? generacionSoloLectura, CancellationToken cancellationToken = default)
        {
            SesionShell? sesion;
            lock (_candado)
                sesion = _sesiones.GetValueOrDefault(peticion.Destino.ClaveSesion)?.Sesion;

            return sesion is null ? EntradaEnum.NoAdmitida : sesion.EnviarEntrada(peticion, utf8, isEnviarEnter, generacionSoloLectura, cancellationToken);
        }

        // La conexión de la sesión que usaría el próximo comando con ese destino (sus claves actuales), si está conectada.
        public ExtremoConectado? ExtremoDe(DestinoSsh destino)
        {
            lock (_candado)
                return _sesiones.GetValueOrDefault(destino.ClaveSesion)?.Sesion.Extremo;
        }

        public SesionShell[] ListarSesiones()
        {
            lock (_candado)
            {
                SesionShell[] sesiones = new SesionShell[_sesiones.Count];
                int i = 0;
                foreach (EntradaSesion entrada in _sesiones.Values)
                {
                    // ssh_status las recorre: lo de cualquiera puede ir en su respuesta.
                    ContextoTapado.Anotar(entrada.Sesion.Secretos);
                    sesiones[i++] = entrada.Sesion;
                }

                return sesiones;
            }
        }

        // La sesión abierta con esa clave (DestinoSsh.ClaveSesion), o null; en la llamada se anota solo ella (lo que la llamada
        // cite de ella se tapa con sus secretos). ssh_input la mira para describir su shell y ssh_set_cwd para leer su
        // directorio: antes recorrían ListarSesiones, que las anota todas, y una llamada que después esperaba en la suya (un
        // ssh_input con esperarSegundos largo, un ssh_set_cwd que conecta) contaba como en curso en todas: ssh_disconnect de
        // cualquier otra con secretos la esperaba hasta su tope.
        public SesionShell? SesionConClave(string claveSesion)
        {
            lock (_candado)
            {
                if (!_sesiones.TryGetValue(claveSesion, out EntradaSesion? entrada))
                    return null;

                ContextoTapado.Anotar(entrada.Sesion.Secretos);
                return entrada.Sesion;
            }
        }

        // Alias con los que se abrió o usó la sesión (vacío si solo se usó con el servidor real).
        public string[] AliasDe(SesionShell sesion)
        {
            lock (_candado)
            {
                if (!_sesiones.TryGetValue(sesion.Destino.ClaveSesion, out EntradaSesion? entrada) || !ReferenceEquals(entrada.Sesion, sesion))
                    return [];

                // CopyTo y no [.. entrada.Alias]: con un HashSet, la expresión de colección se compila a Enumerable.ToArray.
                string[] alias = new string[entrada.Alias.Count];
                entrada.Alias.CopyTo(alias);
                return alias;
            }
        }

        // Las sesiones a las que se refiere un destino ya resuelto (ParsearDestino), para ssh_disconnect y ssh_status:
        // - un alias (Alias != null): las de su usuario y puerto resueltos que son la de su destino y claves actuales o se
        //   abrieron o usaron con ese alias (aunque su HostName o sus claves hayan cambiado después). El alias se compara como
        //   en ssh, distinguiendo mayúsculas ('Host Web' no es 'Host web'), y el usuario y el puerto evitan que un destino
        //   que nunca se usó (root@prod, prod:2223) alcance la sesión de otro (deploy@prod);
        // - el servidor real (usuario@servidor:puerto, o un nombre que la configuración no cambia): todas las de ese
        //   usuario@servidor:puerto, sean de las claves que sean.
        // Lo que la llamada cite de ellas (sus peticiones, transferencias y temporales, que pueden llevar lo que dio el servidor)
        // se tapa con sus secretos: cada una se anota en la llamada (ContextoTapado), como en ListarSesiones. Antes ssh_status
        // con destino, por aquí, no anotaba nada y lo citado salía en claro.
        public SesionShell[] Seleccionar(DestinoSsh destino)
        {
            lock (_candado)
            {
                using PooledListRef<SesionShell> sesiones = new();
                foreach (EntradaSesion entrada in _sesiones.Values)
                    if (IsSeleccionada(destino, entrada))
                    {
                        ContextoTapado.Anotar(entrada.Sesion.Secretos);
                        sesiones.Add(entrada.Sesion);
                    }

                return sesiones.Span.ToArray();
            }
        }

        // ¿La petición es de una sesión a la que se refiere el destino (mismo criterio que Seleccionar)?
        public static bool IsDelDestino(Peticion peticion, DestinoSsh destino) => IsAlcanzada(peticion.Destino, destino);

        // Para ssh_disconnect y ssh_status con un alias, entre las sesiones que no selecciona (Seleccionar): las abiertas con
        // ese alias para otro usuario o puerto (su User o Port cambió con la sesión viva, o se pidió otro), una pista por
        // usuario y puerto, y las que llegaron al tope de alias sin guardar este, una por usuario@servidor:puerto. Cada pista
        // lleva lo que cerraría de verdad cada destino con que se podría cerrar (EvaluarCandidato). Vacía si no es un alias. De
        // esas sesiones, las pistas citan del servidor solo el comando en curso, que Recortar tapa con la sesión de su petición.
        public PistaAlias[] BuscarPistasAlias(DestinoSsh destino)
        {
            if (destino.Alias is not { } alias)
                return [];

            List<List<SesionShell>> otros = [];
            List<List<SesionShell>> enElTope = [];
            lock (_candado)
                foreach (EntradaSesion entrada in _sesiones.Values)
                {
                    DestinoSsh deLaSesion = entrada.Sesion.Destino;
                    if (IsSeleccionada(destino, entrada))
                        continue;

                    bool isMismoUsuarioYPuerto = IsMismoUsuarioYPuerto(deLaSesion, destino);
                    if (entrada.Alias.Contains(alias) && !isMismoUsuarioYPuerto)
                        Agrupar(otros, entrada.Sesion, v => IsMismoUsuarioYPuerto(v.Destino, deLaSesion));
                    else if (entrada.AliasOlvidados.Contains(alias) || (entrada.IsOlvidadosDesbordado && isMismoUsuarioYPuerto))
                        Agrupar(enElTope, entrada.Sesion, v => string.Equals(v.Destino.Clave, deLaSesion.Clave, StringComparison.Ordinal));
                }

            // Fuera del candado: cada candidato pasa por ParsearDestino (ssh -G, hasta su plazo). Los grupos (List, porque
            // crecen a la vez y una lista rentada no puede ir dentro de otra) pasan a arrays al guardarse en su pista.
            PistaAlias[] pistas = new PistaAlias[otros.Count + enElTope.Count];
            int i = 0;
            string servidorAlias = ConCorchetes(alias);
            foreach (List<SesionShell> grupo in otros)
            {
                SesionShell[] viejas = [.. grupo];
                DestinoSsh primera = viejas[0].Destino;
                CandidatoCierre porAlias = EvaluarCandidato($"{primera.Usuario}@{servidorAlias}:{primera.Puerto}", viejas);
                CandidatoCierre[] candidatos = grupo.TrueForAll(v => string.Equals(v.Destino.Clave, primera.Clave, StringComparison.Ordinal))
                    ? [porAlias, EvaluarCandidato(TextoServidorReal(primera), viejas)]
                    : [porAlias];
                pistas[i++] = new PistaAlias(IsEnElTope: false, viejas, candidatos);
            }

            foreach (List<SesionShell> grupo in enElTope)
            {
                SesionShell[] viejas = [.. grupo];
                pistas[i++] = new PistaAlias(IsEnElTope: true, viejas, [EvaluarCandidato(TextoServidorReal(viejas[0].Destino), viejas)]);
            }

            return pistas;
        }

        // usuario@servidor:puerto escrito como destino (DestinoSsh.Clave ya pone una IPv6 entre corchetes).
        private static string TextoServidorReal(DestinoSsh destino) => destino.Clave;

        private static string ConCorchetes(string servidor) => servidor.Contains(':', StringComparison.Ordinal) ? $"[{servidor}]" : servidor;

        private static void Agrupar(List<List<SesionShell>> grupos, SesionShell sesion, Predicate<SesionShell> isDelGrupo)
        {
            foreach (List<SesionShell> grupo in grupos)
                if (isDelGrupo(grupo[0]))
                {
                    grupo.Add(sesion);
                    return;
                }

            grupos.Add([sesion]);
        }

        // Lo que cerraría ssh_disconnect con ese texto, con su mismo criterio (ParsearDestino y Seleccionar): si alcanza todas
        // las viejas y qué más cierra; Error si el destino se rechaza (p. ej. un User de la configuración con '@' o '+').
        private CandidatoCierre EvaluarCandidato(string texto, SesionShell[] viejas)
        {
            DestinoSsh candidato;
            try
            {
                candidato = ParsearDestino(texto);
            }
            catch (NativeSshException ex)
            {
                // El destino se rechaza: el candidato lleva el error (ssh_status lo muestra).
                DepuracionInterna.Escribir($"candidato '{texto}' rechazado: {ex.GetType().Name}: {ex.Message}");
                return new CandidatoCierre(texto, ex.Message, IsAlcanzaTodas: false, []);
            }

            SesionShell[] cerraria = Seleccionar(candidato);
            using PooledListRef<SesionShell> ademas = new();
            foreach (SesionShell sesion in cerraria)
                if (Array.IndexOf(viejas, sesion) < 0)
                    ademas.Add(sesion);
            bool isAlcanzaTodas = Array.TrueForAll(viejas, v => Array.IndexOf(cerraria, v) >= 0);
            return new CandidatoCierre(texto, null, isAlcanzaTodas, ademas.Span.ToArray());
        }

        public Peticion[] ListarPeticiones() => registro.ListarRecientes();

        // Cierra las sesiones a las que se refiere el destino (criterio de Seleccionar) y devuelve los destinos que cerró.
        public Task<DestinoSsh[]> DesconectarAsync(string destinoTexto) => DesconectarAsync(ParsearDestino(destinoTexto));

        public async Task<DestinoSsh[]> DesconectarAsync(DestinoSsh destino)
        {
            SesionCerrada[] cerradas = await DesconectarConLimpiezaAsync(destino).ConfigureAwait(false);
            DestinoSsh[] destinos = new DestinoSsh[cerradas.Length];
            for (int i = 0; i < cerradas.Length; i++)
                destinos[i] = cerradas[i].Destino;

            return destinos;
        }

        // Como DesconectarAsync, y de cada sesión cerrada, los archivos de guardarSalida creados en ella, los que contó el
        // servidor al borrarlos y si la limpieza falló.
        // cancellationToken: el de la llamada. Al cancelarse deja de esperar (OperationCanceledException): las sesiones ya están
        // fuera del gestor y su cierre sigue sin esperarlo, con su tope, y el cierre de native_ssh las incluye. Antes ssh_disconnect
        // no recibía el token: con un servidor que no responde, al cerrarse native_ssh retenía la parada del host (el SDK espera a
        // cada manejador) hasta terminar su cierre entero, y el SIGKILL de los clientes llegaba antes que la limpieza de las demás.
        public async Task<SesionCerrada[]> DesconectarConLimpiezaAsync(DestinoSsh destino, CancellationToken cancellationToken = default)
        {
            // Las elegidas se reúnen en una lista rentada bajo el candado y pasan a un array antes del primer await.
            EntradaSesion[] elegidas;
            SesionShell[] cerradas;
            EntradaSesion?[] sustitutas;
            SesionDesconectandose[] desconectandose;
            lock (_candado)
            {
                // El corte cuenta aunque no haya ninguna sesión que cerrar (_cortes), con el instante de esta llamada.
                long instante = InstantesLlamadas.DeEstaLlamada();
                AnotarCorte(destino, instante);
                using (PooledListRef<EntradaSesion> seleccionadas = new())
                {
                    foreach (EntradaSesion entrada in _sesiones.Values)
                        if (IsSeleccionada(destino, entrada))
                            seleccionadas.Add(entrada);
                    elegidas = seleccionadas.Span.ToArray();
                }

                cerradas = new SesionShell[elegidas.Length];
                sustitutas = new EntradaSesion?[elegidas.Length];
                desconectandose = new SesionDesconectandose[elegidas.Length];
                for (int i = 0; i < elegidas.Length; i++)
                {
                    SesionShell sesion = cerradas[i] = elegidas[i].Sesion;
                    _ = _sesiones.Remove(sesion.Destino.ClaveSesion);
                    sesion.MarcarRetiradaPorDesconexion();
                    _cierres[sesion.Destino.ClaveSesion] = _cierres.GetValueOrDefault(sesion.Destino.ClaveSesion) + 1;
                    _cortesDeSesiones[sesion.Destino.ClaveSesion] = Math.Max(_cortesDeSesiones.GetValueOrDefault(sesion.Destino.ClaveSesion), instante);
                    // En la misma toma del candado en que sale de _sesiones: el cierre de native_ssh la ve en una de las dos.
                    desconectandose[i] = new SesionDesconectandose(sesion);
                    _desconectando[sesion] = desconectandose[i];
                    _logger.Desconectando(sesion.Destino.Clave);
                    sustitutas[i] = DejarSinPerfilSiLoPidioUnResetPosterior(elegidas[i], instante);
                }
            }

            opciones.TrasRetirarSesionesPrueba?.Invoke();

            // Por stdio, desde aquí el cambio está hecho: lo que llegó detrás con su destino es para la conexión nueva y la
            // tiene, aunque esta llamada no termine bien (la cancele el cliente mientras espera el cierre, o el cierre falle).
            InstantesLlamadas.Llegada?.MarcarCambioRegistrado();

            // A la vez, cada una con su tope: antes, una detrás de otra, la respuesta tardaba la suma de sus cierres y sus esperas,
            // y si el de una fallaba, las siguientes (ya fuera del gestor) se quedaban sin cerrar, sellar ni liberar. Cada una en su
            // propia tarea: la parte síncrona del cierre de una sesión (SesionShell.CerrarAsync) no retrasa el arranque del de las
            // demás. Antes se lanzaban en este bucle, en el mismo hilo, y con k servidores que no confirman el cierre del canal del
            // shell (hasta 1 s cada uno) la respuesta crecía 1 s por sesión.
            int[] canalesExec = new int[cerradas.Length];
            Task<string[]>[] cierres = new Task<string[]>[cerradas.Length];
            for (int i = 0; i < cerradas.Length; i++)
            {
                canalesExec[i] = cerradas[i].CanalesExecActivos;
                SesionDesconectandose deEsta = desconectandose[i];
                cierres[i] = Task.Run(() => CerrarYLiberarAsync(deEsta));
            }

            Task<string[][]> todos = Task.WhenAll(cierres);
            string[][] sinTerminar;
            try
            {
                sinTerminar = await todos.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Flujo normal: la llamada se canceló (el cliente, o la parada del host); el cierre sigue sin esperarlo y su fallo,
                // si lo hay, queda en el log.
                for (int i = 0; i < cerradas.Length; i++)
                    _ = RegistrarFalloDelCierreAsync(cierres[i], cerradas[i]);
                ObservarSuFallo(todos);
                throw;
            }
            // La sustituta SIN PERFIL tal como está al responder, no como quedó al retirar la sesión: lo que llegó detrás en el
            // mismo turno (MarcarCambioRegistrado, arriba) pudo conectarla, cerrarla con otro ssh_disconnect o quitarle SIN PERFIL
            // con un ssh_reset_shell mientras se cerraba la anterior.
            bool[] isSustitutaSinCambios = new bool[cerradas.Length];
            lock (_candado)
                for (int i = 0; i < cerradas.Length; i++)
                    isSustitutaSinCambios[i] = sustitutas[i] is { } sustituta
                        && _sesiones.TryGetValue(sustituta.Sesion.Destino.ClaveSesion, out EntradaSesion? vigente) && ReferenceEquals(vigente, sustituta)
                        && sustituta.Sesion.IsSinPerfil && !sustituta.Sesion.IsConectada;

            SesionCerrada[] resultado = new SesionCerrada[cerradas.Length];
            for (int i = 0; i < cerradas.Length; i++)
            {
                SesionShell sesion = cerradas[i];
                resultado[i] = new SesionCerrada(sesion.Destino, sesion.LimpiezaAlCerrar, !sesion.HasConectado, canalesExec[i], sesion.LimpiezaLogsLocalesAlCerrar, sinTerminar[i])
                {
                    IsSustituidaSinPerfil = sustitutas[i] is not null,
                    IsSustitutaCambiada = sustitutas[i] is not null && !isSustitutaSinCambios[i]
                };
            }

            return resultado;
        }

        // Bajo _candado, con la sesión ya fuera de _sesiones: si el último ssh_reset_shell que se le aplicó llegó después que este
        // ssh_disconnect (corte: su instante) y pidió sinPerfil, en su lugar queda una sesión sin conectar SIN PERFIL, con sus alias,
        // como la habría dejado ese reset con el gestor vacío. Por stdio y con el mismo texto el reset no espera al ssh_disconnect
        // (decidido), y el ssh_disconnect resuelve su destino antes de tomar el candado: el reset podía haber respondido ya (o
        // estar respondiendo) que dejaba SIN PERFIL, y el corte lo deshacía (el próximo comando abría con el perfil; medido con el binario: 11 de 20 sin
        // forzar, 6 de 6 forzado, con sesión y sin ella). La sesión de antes se cierra igual: nada lanzado antes del corte se envía
        // después de él. Un reset anterior al corte, o sin sinPerfil, no deja nada (sinPerfil dura hasta ssh_disconnect). La
        // sustituta hereda el reset: otro ssh_disconnect que también llegó antes que él la sustituye otra vez. La sustituta si la
        // dejó; null si no.
        private EntradaSesion? DejarSinPerfilSiLoPidioUnResetPosterior(EntradaSesion cerrada, long corte)
        {
            if (_isDispuesto || cerrada.UltimoReinicio is not { IsSinPerfil: true } reinicio || reinicio.Instante <= corte)
                return null;

            EntradaSesion sustituta = NuevaSinPerfil(cerrada.Sesion.Destino, CancellationToken.None, out _);
            sustituta.UltimoReinicio = reinicio;
            sustituta.Alias.UnionWith(cerrada.Alias);
            sustituta.AliasOlvidados.UnionWith(cerrada.AliasOlvidados);
            sustituta.IsOlvidadosDesbordado = cerrada.IsOlvidadosDesbordado;
            _sesiones[cerrada.Sesion.Destino.ClaveSesion] = sustituta;
            return sustituta;
        }

        // Bajo _candado: una sesión del destino sin conectar cuyos shells se abren SIN PERFIL (ssh_reset_shell con sinPerfil y sin
        // sesión, y lo que deja ssh_disconnect en su lugar). Nadie más la ve hasta soltar el candado: no tiene shell, petición ni
        // guardados que cancelar o borrar.
        private EntradaSesion NuevaSinPerfil(DestinoSsh destino, CancellationToken cancellationToken, out LimpiezaGuardados creada)
        {
            SesionShell nueva = new(destino, fabrica, limitador, opciones, _logger);
            creada = nueva.SolicitarResetConLimpieza(isSinPerfil: true, cancellationToken: cancellationToken);
            return new EntradaSesion(nueva);
        }

        // El cierre de una sesión de ssh_disconnect: se cierra (su shell, sus canales y la limpieza de sus archivos) y, con un
        // tope desde entonces (EsperaTransferenciasCortadas), se espera a lo que su cierre cortó: las transferencias, a que
        // publiquen su final, y las llamadas en curso, a que respondan; y después, antes de responder y también si algo de eso
        // falla, se suelta la salida de sus peticiones internas y lo que guarda la sesión queda tapado con sus secretos, que se
        // ponen a cero (LiberarSecretos), si el cierre de native_ssh no lo hizo ya (agotado su tope, lo hace él: SoltarYLiberar).
        // Antes se liberaban al cerrar la sesión, antes de esperar a sus transferencias, y el final que estas publicaban después
        // salía sin tapar; y no se esperaba a las llamadas, cuya respuesta salía entera como la marca. Devuelve las transferencias
        // que no publicaron su final en el tope.
        private async Task<string[]> CerrarYLiberarAsync(SesionDesconectandose desconectandose)
        {
            SesionShell sesion = desconectandose.Sesion;
            try
            {
                await sesion.CerrarAsync().ConfigureAwait(false);
                using CancellationTokenSource tope = new(EsperaTransferenciasCortadas, reloj);
                string[] sinTerminar = await EsperarTransferenciasCortadasAsync(sesion, tope.Token).ConfigureAwait(false);
                await EsperarLlamadasEnCursoAsync(sesion, tope.Token).ConfigureAwait(false);
                return sinTerminar;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw FalloDelCierre(sesion, ex);
            }
            finally
            {
                try
                {
                    SoltarYLiberar(desconectandose);
                }
                finally
                {
                    lock (_candado)
                        _ = _desconectando.Remove(sesion);
                    _ = desconectandose.Terminada.TrySetResult();
                }
            }
        }

        // Una sola vez por sesión que ssh_disconnect cierra (la de ssh_disconnect o la del cierre de native_ssh, la primera que
        // llegue): sellar dos veces taparía otra vez, con los secretos ya a cero, lo que ya quedó tapado.
        private void SoltarYLiberar(SesionDesconectandose desconectandose)
        {
            if (!desconectandose.TryTomarLiberacion())
                return;

            SoltarSalidasInternas(desconectandose.Sesion);
            LiberarSecretos(desconectandose.Sesion);
        }

        // El fallo de un cierre de ssh_disconnect que ya nadie espera (su llamada se canceló): el de la sesión ya está en su log
        // (FalloDelCierre); cualquier otro, también al log de la sesión (ya liberada: con su tipo y la marca). Antes iba al log
        // del gestor con la excepción tal cual y la sesión ya liberada: un texto del servidor en ella salía en claro.
        private async Task RegistrarFalloDelCierreAsync(Task cierre, SesionShell sesion)
        {
            try
            {
                await cierre.ConfigureAwait(false);
            }
            catch (CierreFallidoException ex)
            {
                DepuracionInterna.Escribir($"destino={sesion.Destino.Clave} el cierre de ssh_disconnect, sin nadie que lo espere, falló (ya en el log de la sesión): {ex.Message}");
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"destino={sesion.Destino.Clave} el cierre de ssh_disconnect, sin nadie que lo espere, falló: {ex.GetType().Name}");
                RegistroDe(sesion.Secretos).ErrorInesperado(ex, sesion.Destino.Clave);
            }
        }

        // Una tarea que ya nadie espera y cuyo fallo, si lo tiene, ya va al log de su sesión (FalloDelCierre, o
        // RegistrarFalloDelCierreAsync con cada cierre): se observa, para que no quede como una excepción de tarea sin observar.
        // Antes quedaban así el Task.WhenAll de los cierres de un ssh_disconnect cancelado y el cierre que el del proceso deja
        // tras su tope.
        private static void ObservarSuFallo(Task tarea) =>
            _ = tarea.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        // El fallo del cierre de una sesión (su shell, sus canales, la limpieza de sus archivos y lo que espera después): al log
        // de esa sesión, con ella aún abierta (sus secretos todavía tapan la línea: RegistroDe), y hacia quien espera el cierre
        // (ssh_disconnect y, por él, el SDK, que lo registra; el cierre de native_ssh y, por él, la parada del host, que lo
        // escribe sin pasar por el log si nadie lo atrapa) otra excepción, sin la de dentro y con un texto de native_ssh. Antes
        // salía la original, y quien la registraba lo hacía con la sesión ya liberada: un texto del servidor en ella salía en
        // claro.
        private CierreFallidoException FalloDelCierre(SesionShell sesion, Exception ex)
        {
            DepuracionInterna.Escribir($"destino={sesion.Destino.Clave} el cierre de la sesión falló: {ex.GetType().Name}");
            RegistroDe(sesion.Secretos).CierreDeSesionFallido(ex, sesion.Destino.Clave);
            return new CierreFallidoException(sesion.Destino.Clave, ex.GetType().Name);
        }

        // Las llamadas en curso que anotaron la sesión (ContextoTapado): el cierre ya cortó lo que esperaban (sus comandos, sus
        // canales, sus transferencias) y componen su respuesta, que se tapa con los secretos de la sesión si llega antes de
        // liberarlos. Hasta 'tope': lo que no haya respondido entonces falla cerrado (su respuesta sale entera como la marca), y
        // ninguna espera al cierre, así que nada espera para siempre. Las que la anotan mientras tanto también se esperan; la que
        // la anote justo después de la última comprobación falla cerrado. Sin secretos no hay nada que tapar con ellos y no se
        // espera.
        private static async Task EsperarLlamadasEnCursoAsync(SesionShell sesion, CancellationToken tope)
        {
            if (!sesion.Secretos.HasRegistrado)
                return;

            try
            {
                for (Task sinLlamadas = sesion.Secretos.SinLlamadas(); !sinLlamadas.IsCompleted; sinLlamadas = sesion.Secretos.SinLlamadas())
                    await sinLlamadas.WaitAsync(tope).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (tope.IsCancellationRequested)
            {
                // Flujo normal (acotado): alguna llamada no respondió en el tope; lo que responda después falla cerrado.
                DepuracionInterna.Escribir($"destino={sesion.Destino.Clave} llamadas en curso sin responder en el tope del cierre: {ex.Message}");
            }
        }

        // Lo que cita una respuesta tras cerrar la sesión (durante los 30 min en que el registro conserva sus peticiones) sale
        // igual que habría salido con ella abierta: lo que guardan sus peticiones (su salida, su descripción, su aviso, su
        // transferencia y la vista previa de guardarSalida) se tapa con sus secretos, llegara antes o después de enviarlos
        // (Peticion.Sellar), y después se ponen a cero. Desde ahí nada busca en ellos. Después, otra pasada: la petición que se
        // registró entre la primera y la liberación (una llamada que la creó a la vez que el cierre) se sella sin ellos, como la
        // marca (Peticion.Sellar con la sesión liberada); la que se registra después la sella quien la registra
        // (LigarYRegistrar), y la que nace después ya nace sellada (Peticion.UsarSecretosSesion). La barrera, la de
        // LigarYRegistrar: la liberación, antes de volver a leer el registro.
        private void LiberarSecretos(SesionShell sesion)
        {
            try
            {
                SellarLasDeLaSesion(sesion);
            }
            finally
            {
                sesion.Secretos.Liberar();
                Interlocked.MemoryBarrier();
                SellarLasDeLaSesion(sesion);
            }
        }

        // Las peticiones de la sesión en el registro y los comandos de guardarSalida que recuerda ssh_search de ella (que duran más
        // que el registro: ComandosGuardados.SellarCon).
        private void SellarLasDeLaSesion(SesionShell sesion)
        {
            foreach (Peticion peticion in registro.ListarRecientes())
                if (ReferenceEquals(peticion.SecretosSesion, sesion.Secretos))
                    peticion.Sellar();
            NativeSsh.Herramientas.HerramientasSsh.SalidasGuardadas.SellarCon(sesion.Secretos);
        }

        // El tope de la espera de ssh_disconnect a lo que corta (las transferencias y las llamadas en curso): la espera tras
        // Ctrl+C más un margen.
        public TimeSpan EsperaTransferenciasCortadas => opciones.EsperaTrasCtrlC + MargenEsperaTransferenciasCortadas;

        // El tope del cierre de native_ssh (IniciarCierre): uno para todas las sesiones, que se cierran a la vez, desde que empieza
        // y para todo su cierre (el shell, los canales, la limpieza de sus archivos y la espera a lo que cortó), en el reloj del
        // gestor. Los clientes de MCP de TypeScript y Python mandan SIGTERM 2 s después de cerrar stdin y SIGKILL 2 s más tarde,
        // y el cierre empieza al pararse el host, que tras el EOF llega como mucho en el tope del transporte (1 s,
        // TransporteStdio.TopeCierre): 4 s, menos ese segundo y medio segundo de margen. Lo que no termine en él falla cerrado:
        // la sesión se sella y sus secretos se ponen a cero igual, y lo que quede de su cierre (la limpieza de guardarSalida en un
        // servidor que no responde) sigue sin esperarlo y se va con el proceso.
        internal static readonly TimeSpan TopeCierreProceso = TimeSpan.FromMilliseconds(2500);

        // Las transferencias de la sesión que cortó el cierre (las corta su token de cierre) y aún no han publicado su final:
        // ssh_disconnect responde cuando lo han publicado, y cada una lo publica después de soltar lo que necesita la llamada
        // siguiente (la reserva de su temporal), así que repetirla en cuanto responde no choca con ella. Antes respondía sin
        // esperarlas, y una repetición en el mismo turno podía chocar con la cortada. Hasta 'tope': devuelve las que no
        // terminaron en él, que la respuesta nombra.
        private async Task<string[]> EsperarTransferenciasCortadasAsync(SesionShell sesion, CancellationToken tope)
        {
            List<Peticion> cortadas = [];
            foreach (Peticion peticion in registro.ListarRecientes())
                if (peticion.Transferencia is not null && !peticion.Finalizacion.IsCompleted && ReferenceEquals(peticion.SecretosSesion, sesion.Secretos))
                    cortadas.Add(peticion);
            if (cortadas.Count == 0)
                return [];

            if (opciones.AntesDeEsperarTransferenciasCortadasPrueba is { } antesDeEsperar)
                await antesDeEsperar().ConfigureAwait(false);
            Task[] finales = new Task[cortadas.Count];
            for (int i = 0; i < finales.Length; i++)
                finales[i] = cortadas[i].Finalizacion;
            try
            {
                await Task.WhenAll(finales).WaitAsync(tope).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (tope.IsCancellationRequested)
            {
                // Flujo normal (acotado): alguna no publicó su final en el tope; la respuesta dice cuáles.
                DepuracionInterna.Escribir($"destino={sesion.Destino.Clave} transferencias cortadas sin final en el tope del cierre: {ex.Message}");
            }

            List<string> sinTerminar = [];
            foreach (Peticion peticion in cortadas)
                if (!peticion.Finalizacion.IsCompleted)
                    sinTerminar.Add(peticion.IdTexto);
            return [.. sinTerminar];
        }

        // Cerrada la sesión, la salida de sus peticiones internas (las de las herramientas por el shell) se suelta y queda a cero:
        // native_ssh la interpreta y no la tapa al escribirse, ssh_output no la da y el registro la conservaba hasta 30 min,
        // también tras ssh_disconnect, con lo que el shell hubiera escrito (un secreto de ssh_input en la traza o en una ruta
        // que diera el servidor). La de los comandos de ssh_exec y la de las transferencias se quedan: ssh_output las da tras
        // ssh_disconnect, tapadas al sellarlas (LiberarSecretos). Una herramienta que aún no la había leído ve que se descartó
        // (LecturaSalida.IsLiberada) y lo dice en su error (HerramientasSsh.PorQueSinSalida).
        private void SoltarSalidasInternas(SesionShell sesion)
        {
            foreach (Peticion peticion in registro.ListarRecientes())
                if (peticion.Herramienta is not null && peticion.Transferencia is null && ReferenceEquals(peticion.SecretosSesion, sesion.Secretos))
                    peticion.Salida.Liberar();
        }

        // Las sesiones del mismo usuario@servidor:puerto que el destino con otras claves (las que no usaría su próximo comando).
        // ssh_reset_shell cita de ellas su comando en curso, que Recortar tapa con la sesión de su petición.
        public SesionShell[] OtrasSesionesDelDestino(DestinoSsh destino)
        {
            using PooledListRef<SesionShell> otras = new();
            lock (_candado)
                foreach (EntradaSesion entrada in _sesiones.Values)
                    if (string.Equals(entrada.Sesion.Destino.Clave, destino.Clave, StringComparison.Ordinal) && !string.Equals(entrada.Sesion.Destino.ClaveSesion, destino.ClaveSesion, StringComparison.Ordinal))
                        otras.Add(entrada.Sesion);

            return otras.Span.ToArray();
        }

        public bool ReiniciarShell(string destinoTexto) => ReiniciarShellConLimpieza(ParsearDestino(destinoTexto), isSinPerfil: false, isVaciarCola: false).Limpieza is not null;

        // Solo la sesión que usaría el próximo comando con ese destino (sus claves actuales). Limpieza null si no había sesión; si
        // no, los archivos de guardarSalida creados en los shells cuyo borrado se lanza (sin recuento del servidor: el reset espera
        // al borrado, acotado, pero no lee su resultado) y si el de un ssh_reset_shell anterior no se completó.
        // isSinPerfil (RC1): el shell nuevo y los siguientes, sin perfil; si no había sesión, se crea (sin conectar) para que
        // el primer shell ya se abra así: con un perfil roto, el primero de todos tampoco termina el login (IsSesionNueva).
        // destino: ya resuelto (ParsearDestino), la única resolución de ssh_reset_shell.
        // Atómico frente a ssh_disconnect y a otra llamada que cree la sesión: la sesión nueva se crea ya sin perfil y se inserta
        // en la misma toma del candado en que se vio que no había ninguna (antes, entre verla vacía y crearla, otra llamada podía
        // abrir un shell con perfil, que el reinicio descartaba diciendo que no había descartado ninguno); y el reinicio de una
        // sesión que había solo vale si sigue siendo la del destino después de aplicarlo (antes, si ssh_disconnect la retiraba
        // en medio, se prometía SIN PERFIL sobre una sesión cerrada y el próximo comando abría otra con el perfil): si no, lo que
        // se hizo en ella va en EnCerradas y se mira otra vez la del destino, con el corte de ssh_disconnect en cada vuelta.
        // instante: el de la llamada de ssh_reset_shell (InstantesLlamadas); con vaciarCola, lo que llegó antes ya no entra en la cola.
        // cancellationToken: el de la llamada (SesionShell.SolicitarResetConLimpieza: deja de esperar, sin saltarse ningún paso).
        public ResultadoReinicio ReiniciarShellConLimpieza(DestinoSsh destino, bool isSinPerfil, bool isVaciarCola, long? instante = null, CancellationToken cancellationToken = default)
        {
            string clave = destino.ClaveSesion;
            List<LimpiezaGuardados>? enCerradas = null;
            while (true)
            {
                SesionShell? sesion;
                LimpiezaGuardados? creada = null;
                lock (_candado)
                {
                    // Lo que llegó antes que un ssh_disconnect que alcanza su destino no crea ni reinicia ninguna sesión después del
                    // corte (IsCortadaTrasLlegar), en ninguna vuelta: ni la crea sin perfil ni reinicia la que abrió lo de detrás. Por
                    // stdio, ssh_disconnect espera al ssh_reset_shell de su mismo texto que llegó antes; con otro texto, o por HTTP,
                    // no. Sin haber tomado ninguna sesión, error sin cambiar nada; si ya tomó una y ese ssh_disconnect la cerró en
                    // medio, lo que hizo en ella (IsCortado). Antes, tras ver la sesión cerrada en medio, la vuelta siguiente ya no
                    // miraba el corte: creaba después del corte una sesión SIN PERFIL (o reiniciaba la que abrió lo de detrás y podía
                    // matar su comando) y respondía que no había sesión (medido con el binario). Si el ssh_disconnect llegó antes que
                    // el reset, no lo corta: se aplica a la que haya ahora, como un reset que llegó después; y si ese ssh_disconnect
                    // corta cuando el reset ya se aplicó, respeta lo que pidió (DejarSinPerfilSiLoPidioUnResetPosterior).
                    if (instante is { } llegada && IsCortadaTrasLlegar(destino, llegada))
                        return enCerradas is null
                            ? throw new NativeSshException(SesionShell.MensajeResetAntesDelCorte(destino.Clave), new OtraSesionException())
                            : new ResultadoReinicio(null, false, [.. enCerradas], IsCortado: true);
                    EntradaSesion? tomada = _sesiones.GetValueOrDefault(clave);
                    sesion = tomada?.Sesion;
                    // Como ObtenerOCrear: la sesión que toma recuerda el alias con que se pidió (ssh_disconnect y ssh_status la
                    // encuentran por él). Antes solo la que creaba sin perfil.
                    if (tomada is not null)
                        RecordarAlias(tomada, destino);
                    if (sesion is null && isSinPerfil)
                    {
                        ObjectDisposedException.ThrowIf(_isDispuesto, this);
                        EntradaSesion entrada = NuevaSinPerfil(destino, cancellationToken, out LimpiezaGuardados nueva);
                        creada = nueva;
                        entrada.UltimoReinicio = instante is { } llegadaDelReset ? (llegadaDelReset, true) : null;
                        _sesiones[clave] = entrada;
                        RecordarAlias(entrada, destino);
                    }
                }

                opciones.ReinicioPrueba?.Invoke();
                if (creada is not null || sesion is null)
                    return new ResultadoReinicio(creada, creada is not null, enCerradas is null ? [] : [.. enCerradas], IsCortado: false);

                LimpiezaGuardados limpieza = sesion.SolicitarResetConLimpieza(isSinPerfil, isVaciarCola, instante, cancellationToken);
                opciones.TrasAplicarReinicioPrueba?.Invoke();
                // También si native_ssh empezó a cerrarse entre medias: el reset se aplicó a esa sesión, que se cierra con él, y no
                // hay otra con que repetirlo.
                lock (_candado)
                {
                    bool isVigente = _sesiones.TryGetValue(clave, out EntradaSesion? vigente) && ReferenceEquals(vigente.Sesion, sesion);
                    // Hecho en la sesión del destino: un ssh_disconnect que llegó antes que este reset y la retire después deja en su
                    // lugar lo que pidió (DejarSinPerfilSiLoPidioUnResetPosterior).
                    if (isVigente && instante is { } aplicado)
                        vigente!.UltimoReinicio = (aplicado, isSinPerfil);
                    if (_isDispuesto || isVigente)
                        return new ResultadoReinicio(limpieza, false, enCerradas is null ? [] : [.. enCerradas], IsCortado: false);
                }

                // Flujo normal de la carrera: ssh_disconnect retiró la sesión entre tomarla y aplicar el reinicio. Lo hecho en ella
                // (los guardados cuyo borrado se lanzó, lo que se quitó de su cola) lo dice la respuesta.
                (enCerradas ??= []).Add(limpieza);
                DepuracionInterna.Escribir($"destino={destino.Clave} la sesión se cerró durante ssh_reset_shell: se mira otra vez la del destino");
            }
        }

        // Con resolutor (la configuración de ssh: alias, HostName, User, Port, IdentityFile), el destino que se devuelve, y
        // con él la clave de la sesión, es el resuelto: un alias y su usuario@HostName:Port comparten sesión si resuelven a
        // las mismas claves.
        public DestinoSsh ParsearDestino(string destinoTexto) =>
            !DestinoSsh.TryParse(destinoTexto, opciones.UsuarioPorDefecto, out DestinoSsh destino, out bool isUsuarioExplicito, out bool isPuertoExplicito, out bool isUsuarioConTrozoVacio)
                ? throw new NativeSshException(MensajeDestinoNoValido(destinoTexto, isUsuarioConTrozoVacio))
                : _resolutor?.Resolver(destino, isUsuarioExplicito, isPuertoExplicito) ?? destino;

        // La regla de la '@' solo si es una de las causas (DestinoSsh.TryParse): con otra sola (un puerto, un espacio, sin
        // servidor) no ayuda y despista.
        private static string MensajeDestinoNoValido(string destinoTexto, bool isUsuarioConTrozoVacio) =>
            $"Destino '{destinoTexto}' no válido. Formato: usuario@servidor[:puerto], o [ipv6]:puerto.{(isUsuarioConTrozoVacio ? " Un usuario con '@' (una cuenta de dominio) no empieza ni acaba por '@' ni lleva '@@'." : string.Empty)}";

        // ssh_set_readonly: el servidor al que lleva el destino con SU usuario y SU puerto (los de la configuración de ssh, como
        // al conectar) y, si es un alias, el alias. Con HostNameDeEntrada y no con Resolver: un alias con ProxyJump o
        // ProxyCommand vale (solo restringe, como en NATIVE_SSH_SOLO_LECTURA), y no hacen falta sus claves.
        public (string Servidor, string? Alias) ResolverParaSoloLectura(string destinoTexto)
        {
            if (!DestinoSsh.TryParse(destinoTexto, opciones.UsuarioPorDefecto, out DestinoSsh destino, out bool isUsuarioExplicito, out bool isPuertoExplicito, out bool isUsuarioConTrozoVacio))
                throw new NativeSshException(MensajeDestinoNoValido(destinoTexto, isUsuarioConTrozoVacio));

            string? hostName = _resolutor?.HostNameDeEntrada(isUsuarioExplicito ? destino.Usuario : null, destino.Servidor, isPuertoExplicito ? destino.Puerto : null);
            return hostName is { Length: > 0 } real && !string.Equals(real, destino.Servidor, StringComparison.OrdinalIgnoreCase) ? (real, destino.Servidor) : (destino.Servidor, null);
        }

        // El conjunto activado en esta sesión (ssh_set_readonly) empieza vacío: se le da la configuración de ssh siempre,
        // para que un alias que se añada después valga también por su HostName, como en la configuración.
        private static IResolutorDestino? UsarConfiguracionEnSoloLectura(DestinosSoloLectura soloLectura, DestinosSoloLectura enSesion, IResolutorDestino? resolutor)
        {
            if (!soloLectura.IsVacio && resolutor is not null)
                soloLectura.UsarConfiguracionSsh(resolutor.HostNameDeEntrada);

            if (resolutor is not null)
                enSesion.UsarConfiguracionSsh(resolutor.HostNameDeEntrada);
            return resolutor;
        }

        // El cierre de native_ssh, recién creado, y la lectura de las entradas de NATIVE_SSH_SOLO_LECTURA, que se repite como mucho hasta él.
        private static CancellationTokenSource LeerSoloLecturaAlArrancar(DestinosSoloLectura soloLectura, IResolutorDestino? resolutor, TimeProvider reloj)
        {
            CancellationTokenSource cerrandoProceso = new();
            if (!soloLectura.IsVacio && resolutor is not null)
                soloLectura.LeerAlArrancar(reloj, cerrandoProceso.Token);
            return cerrandoProceso;
        }

        // Cancelado al empezar el cierre de native_ssh (IniciarCierre): lo que espera por algo que ya nadie leerá deja de esperar
        // (HerramientasSsh.EsperarFinalizacionAsync).
        public CancellationToken TokenCierreProceso => _cerrandoProceso.Token;

        // Empieza el cierre de native_ssh, una vez, y devuelve su tarea (también a quien llama después): desde aquí no se crea ninguna
        // sesión (ObjectDisposedException), y las que hay, y las que un ssh_disconnect en curso ya sacó del gestor, se cierran a la vez
        // con un tope único (TopeCierreProceso). Lo lanza la parada del host (ApplicationStopping, Arranque.CerrarSesionesAlPararse),
        // sin esperar a que terminen los manejadores del SDK, por stdio y por HTTP; DisposeAsync lo espera. No bloquea ni lanza: solo
        // toma la lista bajo el candado y deja el cierre en otra tarea (lo llama el hilo del temporizador del transporte o el de la
        // señal). Antes el cierre solo corría al liberarse los servicios: por stdio, después de que el SDK terminara cada manejador
        // (una llamada que no atendía la cancelación lo retrasaba hasta 7,4 s, tras el SIGKILL de los clientes), y por HTTP nunca.
        public Task IniciarCierre()
        {
            Task cierre;
            lock (_candado)
            {
                if (_cierreProceso is not null)
                    return _cierreProceso;

                _isDispuesto = true;
                SesionShell[] sesiones = new SesionShell[_sesiones.Count];
                int i = 0;
                foreach (EntradaSesion entrada in _sesiones.Values)
                    sesiones[i++] = entrada.Sesion;
                _sesiones.Clear();
                SesionDesconectandose[] desconectandose = new SesionDesconectandose[_desconectando.Count];
                _desconectando.Values.CopyTo(desconectandose, 0);
                cierre = _cierreProceso = Task.Run(() => CerrarAlSalirAsync(sesiones, desconectandose));
            }

            _cerrandoProceso.Cancel();
            return cierre;
        }

        // El cierre de native_ssh (IniciarCierre, si la parada del host no lo lanzó ya) y su espera; su fallo sale aquí, la primera
        // vez (las siguientes vuelven sin esperar, como antes).
        public async ValueTask DisposeAsync()
        {
            Task cierre = IniciarCierre();
            if (Interlocked.Exchange(ref _isDisposeLlamado, 1) == 0)
                await cierre.ConfigureAwait(false);
        }

        // Como ssh_disconnect, pero todas a la vez y con un tope único (TopeCierreProceso): antes, una detrás de otra, cada una con su
        // cierre y su espera enteros, y el cierre del proceso crecía con el número de sesiones. Las que está cerrando un ssh_disconnect
        // se esperan con el mismo tope y, si no terminan, se sellan y liberan igual. El cierre de cada sesión, en su propia tarea
        // (CerrarYLiberarAlSalirAsync): su parte síncrona (SesionShell.CerrarAsync) no retrasa el arranque del de las demás. Antes
        // se lanzaban en este bucle, en el mismo hilo: con k servidores que no confirman el cierre del canal del shell (hasta 1 s
        // cada uno), una sesión sana empezaba a cerrarse a 1+k s y, con k >= 3, su guardarSalida se quedaba en el servidor (medido
        // con el binario). Las que cierra un ssh_disconnect solo se esperan (TerminarDesconexionAlSalirAsync no tiene parte
        // síncrona que espere a nada).
        private async Task CerrarAlSalirAsync(SesionShell[] sesiones, SesionDesconectandose[] desconectandose)
        {
            using CancellationTokenSource tope = new(TopeCierreProceso, reloj);
            CancellationToken hastaElTope = tope.Token;
            Task<bool>[] cierres = new Task<bool>[sesiones.Length + desconectandose.Length];
            for (int i = 0; i < sesiones.Length; i++)
            {
                cierres[i] = CerrarYLiberarAlSalirAsync(sesiones[i], hastaElTope);
            }

            for (int i = 0; i < desconectandose.Length; i++)
                cierres[sesiones.Length + i] = TerminarDesconexionAlSalirAsync(desconectandose[i], tope.Token);
            bool[] terminados = await Task.WhenAll(cierres).ConfigureAwait(false);
            int sinTerminar = 0;
            foreach (bool isTerminado in terminados)
                if (!isTerminado)
                    sinTerminar++;
            _logger.CierreDelProcesoTerminado(cierres.Length, sinTerminar);
        }

        // Una sesión al cerrarse native_ssh: su cierre y la espera a lo que cortó, hasta 'tope' (el de todas); después, también
        // si no terminó o falló, se suelta la salida de sus peticiones internas y se sella y libera, como en ssh_disconnect.
        // Devuelve si terminó antes del tope. El cierre, en su propia tarea: el tope cubre también su parte síncrona
        // (SesionShell.CerrarAsync hasta su primera espera que ceda; con el bucle de la sesión ya terminado, todo el cierre hasta
        // el Dispose de la conexión). Antes se llamaba aquí, y su tarea no existía hasta que esa parte volvía: si se bloqueaba, el
        // tope no se aplicaba y el cierre de native_ssh la esperaba sin él, con la sesión sin sellar ni liberar (FalloDelCierreTests,
        // 7-8 de 30 en un filtro de 4).
        private async Task<bool> CerrarYLiberarAlSalirAsync(SesionShell sesion, CancellationToken tope)
        {
            Task cierre = Task.Run(() => CerrarYEsperarAsync(sesion, tope), CancellationToken.None);
            try
            {
                await cierre.WaitAsync(tope).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException ex) when (tope.IsCancellationRequested)
            {
                // Flujo normal (acotado): lo que quede del cierre de la sesión sigue sin esperarlo; lo que se componga después
                // falla cerrado. Su fallo, si llega, ya va al log de la sesión (FalloDelCierre).
                DepuracionInterna.Escribir($"destino={sesion.Destino.Clave} cierre sin terminar en el tope del cierre de native_ssh: {ex.Message}");
                ObservarSuFallo(cierre);
                return false;
            }
            finally
            {
                SoltarSalidasInternas(sesion);
                LiberarSecretos(sesion);
            }
        }

        // Una sesión que un ssh_disconnect está cerrando al cerrarse native_ssh: se espera a ese cierre hasta 'tope' y, si no
        // termina, se sella y libera aquí (SoltarYLiberar, una sola vez); su cierre sigue sin esperarlo. Su fallo, si lo tiene, lo
        // da ssh_disconnect. Devuelve si terminó antes del tope.
        private async Task<bool> TerminarDesconexionAlSalirAsync(SesionDesconectandose desconectandose, CancellationToken tope)
        {
            try
            {
                await desconectandose.Terminada.Task.WaitAsync(tope).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException ex) when (tope.IsCancellationRequested)
            {
                // Flujo normal (acotado), como en CerrarYLiberarAlSalirAsync.
                DepuracionInterna.Escribir($"destino={desconectandose.Sesion.Destino.Clave} cierre de ssh_disconnect sin terminar en el tope del cierre de native_ssh: {ex.Message}");
                return false;
            }
            finally
            {
                SoltarYLiberar(desconectandose);
            }
        }

        // El cierre de la sesión y la espera a lo que cortó (sus transferencias y, con secretos, sus llamadas en curso), hasta
        // 'tope'.
        // Su fallo, al log de la sesión y sin la excepción de dentro (FalloDelCierre), también si llega después del tope, sin
        // nadie que lo espere.
        private async Task CerrarYEsperarAsync(SesionShell sesion, CancellationToken tope)
        {
            try
            {
                await sesion.CerrarAsync().ConfigureAwait(false);
                _ = await EsperarTransferenciasCortadasAsync(sesion, tope).ConfigureAwait(false);
                await EsperarLlamadasEnCursoAsync(sesion, tope).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw FalloDelCierre(sesion, ex);
            }
        }

        // La sesión del destino si sigue siendo 'esperada' (la de la instantánea de una llamada), o null, sin crear otra.
        private SesionShell? SesionSiSigue(DestinoSsh destino, SesionShell esperada)
        {
            lock (_candado)
            {
                ObjectDisposedException.ThrowIf(_isDispuesto, this);
                return _sesiones.TryGetValue(destino.ClaveSesion, out EntradaSesion? entrada) && ReferenceEquals(entrada.Sesion, esperada) ? esperada : null;
            }
        }

        // instante: el de la llamada (InstantesLlamadas): si un ssh_disconnect de la clave cortó después, error sin crear ni tocar
        // ninguna (_cortes).
        private SesionShell ObtenerOCrear(DestinoSsh destino, long instante)
        {
            string clave = destino.ClaveSesion;
            lock (_candado)
            {
                ObjectDisposedException.ThrowIf(_isDispuesto, this);
                if (IsCortadaTrasLlegar(destino, instante))
                    throw new NativeSshException(SesionShell.MensajeLlegadaAntesDelCorte(destino.Clave), new OtraSesionException());
                if (!_sesiones.TryGetValue(clave, out EntradaSesion? entrada))
                {
                    entrada = new EntradaSesion(new SesionShell(destino, fabrica, limitador, opciones, _logger));
                    _sesiones[clave] = entrada;
                }

                RecordarAlias(entrada, destino);
                ContextoTapado.Anotar(entrada.Sesion.Secretos);
                return entrada.Sesion;
            }
        }

        // Bajo _candado: el corte de un ssh_disconnect de ese destino pedido; de cada alcance cuenta el último (el mayor instante).
        private void AnotarCorte(DestinoSsh pedido, long instante)
        {
            string alcance = AlcanceDelCorte(pedido);
            _cortes[alcance] = (pedido, Math.Max(_cortes.GetValueOrDefault(alcance).Instante, instante));
        }

        // Lo que decide qué alcanza un ssh_disconnect (IsDelDestino): con el servidor real, su usuario@servidor:puerto; con un
        // alias, el alias y su clave de sesión (que lleva su usuario y su puerto). Dos destinos pedidos con el mismo alcance
        // alcanzan lo mismo.
        private static string AlcanceDelCorte(DestinoSsh pedido) => pedido.Alias is { } alias ? $"{alias}\0\0{pedido.ClaveSesion}" : pedido.Clave;

        // Bajo _candado: ¿un ssh_disconnect que alcanza a 'destino' (el de una llamada que aún no se ha atado: lo que cerraría de
        // estar abierta su sesión, o el que cerró la sesión de su clave) cortó después de que llegara la llamada de 'instante'?
        private bool IsCortadaTrasLlegar(DestinoSsh destino, long instante)
        {
            if (_cortesDeSesiones.GetValueOrDefault(destino.ClaveSesion) > instante)
                return true;

            foreach ((DestinoSsh pedido, long corte) in _cortes.Values)
                if (corte > instante && IsAlcanzada(destino, pedido))
                    return true;

            return false;
        }

        // ¿ssh_disconnect('pedido') cerraría la sesión de 'deLaLlamada' si estuviera abierta (el criterio de Seleccionar)? La de una
        // llamada, o la que abriría, recuerda el alias de su destino (RecordarAlias). Lo usan el corte (lo que aún no se ha atado)
        // y ssh_status (las peticiones): una sola definición de lo que alcanza un destino, para que no diverjan.
        private static bool IsAlcanzada(DestinoSsh deLaLlamada, DestinoSsh pedido) =>
            IsDelDestino(deLaLlamada, string.Equals(deLaLlamada.Alias, pedido.Alias, StringComparison.Ordinal), pedido);

        // Bajo _candado: el alias del destino, entre los que recuerda la sesión (hasta MaxAliasPorSesion; después, entre los
        // olvidados, para avisar).
        private static void RecordarAlias(EntradaSesion entrada, DestinoSsh destino)
        {
            if (destino.Alias is { } alias && !entrada.Alias.Contains(alias))
                if (entrada.Alias.Count < MaxAliasPorSesion)
                    _ = entrada.Alias.Add(alias);
                else if (entrada.AliasOlvidados.Count < MaxAliasPorSesion)
                    _ = entrada.AliasOlvidados.Add(alias);
                else
                    entrada.IsOlvidadosDesbordado = true;
        }

        private static bool IsSeleccionada(DestinoSsh destino, EntradaSesion entrada) =>
            IsDelDestino(entrada.Sesion.Destino, destino.Alias is { } alias && entrada.Alias.Contains(alias), destino);

        // El criterio de Seleccionar para una sesión (o petición) con ese destino; isConElAlias: se abrió o usó con el alias
        // pedido. Con un alias, además, el mismo usuario y puerto resueltos.
        private static bool IsDelDestino(DestinoSsh deLaSesion, bool isConElAlias, DestinoSsh pedido) =>
            pedido.Alias is null
                ? string.Equals(deLaSesion.Clave, pedido.Clave, StringComparison.Ordinal)
                : IsMismoUsuarioYPuerto(deLaSesion, pedido) && (isConElAlias || string.Equals(deLaSesion.ClaveSesion, pedido.ClaveSesion, StringComparison.Ordinal));

        // Los usuarios distinguen mayúsculas, como en ssh.
        private static bool IsMismoUsuarioYPuerto(DestinoSsh deLaSesion, DestinoSsh pedido) =>
            deLaSesion.Puerto == pedido.Puerto && string.Equals(deLaSesion.Usuario, pedido.Usuario, StringComparison.Ordinal);

        // Una sesión que ssh_disconnect sacó del gestor y está cerrando: Terminada, cuando ese cierre termina (también si falla);
        // la liberación (sellar y poner sus secretos a cero), una sola vez, la de quien llegue primero.
        private sealed class SesionDesconectandose(SesionShell sesion)
        {
            private int _isLiberacionTomada;

            public SesionShell Sesion { get; } = sesion;

            public TaskCompletionSource Terminada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public bool TryTomarLiberacion() => Interlocked.Exchange(ref _isLiberacionTomada, 1) == 0;
        }

        private sealed class EntradaSesion(SesionShell sesion)
        {
            public SesionShell Sesion { get; } = sesion;

            // Bajo _candado. Ordinal: ssh distingue mayúsculas en los Host.
            public HashSet<string> Alias { get; } = new(StringComparer.Ordinal);

            // Bajo _candado: alias que se usaron con la sesión ya en MaxAliasPorSesion (no se recuerdan para seleccionarla, solo
            // para avisar), también hasta MaxAliasPorSesion; pasado ese tope, IsOlvidadosDesbordado (el aviso pasa a valer para
            // cualquier alias con el mismo usuario y puerto).
            public HashSet<string> AliasOlvidados { get; } = new(StringComparer.Ordinal);

            public bool IsOlvidadosDesbordado { get; set; }

            // Bajo _candado: el instante de llegada (InstantesLlamadas) del último ssh_reset_shell que se aplicó a esta sesión, o que
            // la creó, y si pidió sinPerfil; null si ninguno (o uno sin instante, fuera de una llamada). Lo mira ssh_disconnect al
            // retirarla (DejarSinPerfilSiLoPidioUnResetPosterior).
            public (long Instante, bool IsSinPerfil)? UltimoReinicio { get; set; }
        }

        private static TimeSpan Ajustar(TimeSpan timeout) =>
            timeout < TimeoutMinimo ? TimeoutMinimo : timeout > TimeoutMaximo ? TimeoutMaximo : timeout;
    }

    // Archivos de guardarSalida de una sesión al hacer ssh_reset_shell o ssh_disconnect: Creados, los que se crearon en los
    // shells cuyo directorio se borra (alguno pudo borrarse antes, p. ej. con 'rm'); Contados, las salidas que había en el
    // servidor al borrarlas (solo al desconectar, y null si no se sabe); IsFallida, si la limpieza al desconectar no se hizo
    // o algún directorio no se pudo borrar, y Quedan y Otros, las salidas y las demás entradas que siguen en ellos (null si
    // no se sabe; un directorio que sigue sin nada dentro es que no se pudo quitar, p. ej. el base sin permiso de escritura);
    // IsSinComprobar,
    // si al desconectar no se pudo comprobar nada (no se supo el usuario, o el base no estaba o no era un directorio propio).
    // IsSinMarcaInicio, si al desconectar el canal del borrado no dio ninguna marca de inicio de su programa (no se sabe si
    // borró algo). Al hacer ssh_reset_shell: IsAnteriorFallido, si el borrado de un ssh_reset_shell anterior no se completó
    // (sus shells vuelven a estar entre los que se borran), IsAnteriorSinComprobar, si no se sabe porque su canal no dio
    // ninguna marca de inicio, y SinBorrarAnterior, cuántas salidas quedaron entonces (null si no se sabe). IsEnSoloLectura (al
    // desconectar) e IsAnteriorSoloLectura (el ssh_reset_shell anterior): no se borró nada porque la conexión va a un destino
    // de solo lectura, o no se pudo comprobar si va (IsSoloLecturaSinComprobar, al desconectar).
    // Lo que hizo ssh_reset_shell (GestorSesiones.ReiniciarShellConLimpieza). Limpieza: la de la sesión del destino a que se
    // aplicó, o la de la que creó sin conectar (IsSesionNueva); null si no había ninguna. EnCerradas: lo hecho en las sesiones
    // que tomó y que un ssh_disconnect cerró mientras se aplicaba (los guardados cuyo borrado se lanzó, lo que se quitó de su
    // cola), en orden. IsCortado: el ssh_disconnect que cerró la última llegó después que el reset, que no crea ni reinicia
    // ninguna sesión después de ese corte (Limpieza null).
    public sealed record ResultadoReinicio(LimpiezaGuardados? Limpieza, bool IsSesionNueva, LimpiezaGuardados[] EnCerradas, bool IsCortado);

    public sealed record LimpiezaGuardados(int Creados, int? Contados, bool IsFallida)
    {
        // ssh_reset_shell con vaciarCola=true: los ids de las peticiones que quitó de la cola sin enviarlas.
        public string[] QuitadasDeLaCola { get; init; } = [];

        // ssh_reset_shell: cerró el shell de la sesión (lo tomó vigente y lo cerró él); el id del comando que corría en él y que
        // terminó Cancelado por el reset (CortadaEnElShell) y el de la orden que la cola ya había tomado y el reset paró sin
        // enviarla (ParadaSinEnviar: sin vaciarCola, que la nombra entre las quitadas). Los dice la respuesta cuando un
        // ssh_disconnect cerró esa sesión mientras se aplicaba (ResultadoReinicio.EnCerradas). Ninguno de los dos si era del
        // borrado de los temporales de native_ssh, que no lanzó el modelo.
        public bool IsShellCerrado { get; init; }

        public string? CortadaEnElShell { get; init; }

        public string? ParadaSinEnviar { get; init; }

        public int? Quedan { get; init; }

        public int? Otros { get; init; }

        public bool IsSinComprobar { get; init; }

        public bool IsSinMarcaInicio { get; init; }

        public bool IsAnteriorFallido { get; init; }

        public bool IsAnteriorSinComprobar { get; init; }

        public bool IsAnteriorSoloLectura { get; init; }

        public bool IsEnSoloLectura { get; init; }

        public bool IsSoloLecturaSinComprobar { get; init; }

        public int? SinBorrarAnterior { get; init; }

        // Al desconectar: la orden del borrado se pidió y su canal terminó sin resultado (venció su plazo o cayó la conexión): pudo
        // borrar o no.
        public bool IsPedidaSinResultado { get; init; }
    }

    // Lo que sale del cierre de una sesión que falló (GestorSesiones.FalloDelCierre), en lugar de la excepción que lo hizo
    // fallar, que va al log de la sesión: sin ella dentro y con un texto de native_ssh. No es de MCP: a quien llamó a
    // ssh_disconnect le llega el error genérico del SDK, como antes.
    public sealed class CierreFallidoException(string destino, string tipo) : Exception($"El cierre de la sesión con {destino} falló ({tipo}); el detalle está en el log de native_ssh.");

    // Una sesión cerrada por ssh_disconnect y lo que pasó con sus archivos de guardarSalida.
    // IsSinConectar: la sesión no llegó a conectarse (SesionShell.HasConectado): no se cerró ninguna conexión.
    // CanalesExec: los canales exec que estaban en curso al cerrarla (SesionShell.CanalesExecActivos), que el cierre corta.
    // TransferenciasSinTerminar: los ids de las transferencias que cortó el cierre y no publicaron su final en el tope de su
    // espera (GestorSesiones.EsperaTransferenciasCortadas); null o vacío si no hubo ninguna.
    public sealed record SesionCerrada(DestinoSsh Destino, LimpiezaGuardados Limpieza, bool IsSinConectar = false, int CanalesExec = 0, LimpiezaLogsLocales? LogsLocales = null, string[]? TransferenciasSinTerminar = null)
    {
        // En su lugar quedó una sesión sin conectar SIN PERFIL: la pidió un ssh_reset_shell que llegó después que el ssh_disconnect
        // y ya se había aplicado (GestorSesiones.DejarSinPerfilSiLoPidioUnResetPosterior).
        public bool IsSustituidaSinPerfil { get; init; }

        // La sustituta ya no está como quedó (sin conectar y SIN PERFIL) al responder: una llamada posterior del mismo turno la
        // conectó, la cerró o le quitó SIN PERFIL mientras se cerraba esta.
        public bool IsSustitutaCambiada { get; init; }
    }

    // Ver GestorSesiones.BuscarPistasAlias. Viejas: las sesiones del alias que la pista nombra (no vacía); IsEnElTope: las
    // de una sesión llena que no guardó el alias (si no, abiertas con él para otro usuario o puerto).
    public sealed record PistaAlias(bool IsEnElTope, SesionShell[] Viejas, CandidatoCierre[] Candidatos)
    {
        // El primer candidato que cierra justo las viejas, si hay alguno.
        public CandidatoCierre? Exacto
        {
            get
            {
                foreach (CandidatoCierre candidato in Candidatos)
                    if (candidato.IsExacto)
                        return candidato;

                return null;
            }
        }
    }

    // Un destino con que cerrar las sesiones viejas de una pista: Error (rechazado por ParsearDestino) o, si no, si alcanza
    // todas y qué más cerraría (Ademas).
    public sealed record CandidatoCierre(string Texto, string? Error, bool IsAlcanzaTodas, SesionShell[] Ademas)
    {
        public bool IsExacto => IsAlcanzaTodas && Ademas.Length == 0;
    }
}
