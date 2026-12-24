using System.Threading.Channels;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Seguridad;

namespace NativeSsh.Sesion.Shell
{
    public sealed partial class SesionShell
    {
        private const string DetalleComandoNoEnviado = "el comando no llegó a enviarse.";
        private const string AvisoAperturaShellPendiente = "El servidor aún no ha respondido a la apertura del shell: el siguiente comando esperará a esa misma apertura en lugar de abrir otro canal.";

        // La versión del directorio se anota y la petición entra en la cola bajo el mismo candado que FijarDirectorio: así la
        // cola queda en el orden de las versiones y ningún cambio de directorio, ni otra petición, se cuela entre las dos
        // cosas. La cola no tiene límite y no ejecuta al lector dentro de TryWrite (continuaciones asíncronas), así que bajo
        // el candado no se espera nada ni corre código ajeno. Una petición con la instantánea de su llamada
        // (Peticion.Instantanea) anota esa, que puede ser de una versión anterior a la de lo ya encolado: lleva su directorio
        // delante y el comando siguiente vuelve a llevar el suyo (TryEnviarComando, TryAlinearConElExport). Una petición atada
        // a otra sesión (su instantánea o su Peticion.SesionEsperada) ya la rechaza GestorSesiones sin crear esta; si aun así
        // llegara aquí, se rechaza igual sin encolarla (fallo cerrado): las versiones son de cada sesión, esta empieza en su
        // propio directorio y lo que la petición necesita (p. ej. el temporal de una subida) está en aquella. Las referencias
        // no cambian: no hace falta el candado.
        public void Encolar(Peticion peticion)
        {
            if (peticion.Instantanea is { } deOtra && !ReferenceEquals(deOtra.Sesion, this))
            {
                _ = peticion.TryRechazarOtraSesion(AvisoOtraSesion(deOtra.Sesion.Destino.Clave));
                return;
            }

            if (peticion.SesionEsperada is { } esperada && !ReferenceEquals(esperada, this))
            {
                _ = peticion.TryRechazarOtraSesion(AvisoOtraSesionDeLaLlamada(esperada.Destino.Clave));
                return;
            }

            bool isParada;
            bool isTerminada;
            lock (_candadoDirectorio)
            {
                if (peticion.Instantanea is { } instantanea)
                    peticion.AnotarDirectorio(instantanea.Version, instantanea.Directorio);
                else
                    peticion.AnotarDirectorio(_versionDirectorio, _directorioTrabajo);
                // Una petición de una llamada que llegó antes que un ssh_reset_shell con vaciarCola=true no entra: bajo el candado
                // con que ese reset vacía la cola (SolicitarResetConLimpieza), así que o la quitó él o no llega a entrar. La que
                // esperaba su turno pasa de esa lista a la cola en este mismo paso (el reset la ve en una de las dos); si terminó
                // mientras lo esperaba (la paró ese reset, que la nombró, o un ssh_cancel), no entra: ni el bucle la tomaría ni
                // ssh_status debe contarla en comandosEnCola.
                lock (_candadoProceso)
                {
                    _ = _enEsperaDeTurno.Remove(peticion);
                    isTerminada = peticion.Estado.IsFinal();
                    isParada = !isTerminada && IsDeUnaLlamadaAnterior(peticion, Interlocked.Read(ref _vaciadaEn));
                    if (!isParada && !isTerminada)
                        _encoladas.Add(peticion);
                }

                if (!isParada && !isTerminada)
                {
                    _ = Interlocked.Increment(ref _comandosEnCola);
                    if (!IsCerrando && _cola.Writer.TryWrite(peticion))
                        return;
                }
            }

            if (isTerminada)
                return;

            if (isParada)
            {
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Cancelado, 130, AvisoParadaPorElReset, isPorVaciarCola: true);
                return;
            }

            lock (_candadoProceso)
                _ = _encoladas.Remove(peticion);
            _ = Interlocked.Decrement(ref _comandosEnCola);
            _ = FinalizarSinEnviarAlCerrar(peticion, EstadoPeticionEnum.Error, -1, $"La sesión con {Destino.Clave} está cerrada; vuelve a lanzar el comando, pero {AvisoSesionNueva}.");
        }

        // Las peticiones que esperan en la cola del shell (encoladas y aún sin tomar por el bucle), para ssh_reset_shell con
        // vaciarCola=true. Bajo _candadoProceso.
        private readonly List<Peticion> _encoladas = [];

        // Las que esperan su turno para entrar en la cola (por stdio: GestorSesiones.EncolarEnSuTurno), ya registradas, con su
        // id, y fuera de la cola. Bajo _candadoProceso, como _encoladas: cada una viva está en una de las dos listas, nunca en
        // las dos ni en ninguna, así que ssh_reset_shell con vaciarCola=true la ve, la para y la nombra (VaciarColaBajoCandado).
        private readonly List<Peticion> _enEsperaDeTurno = [];

        // GestorSesiones, al aplazar su entrada hasta su turno, antes de que la llamada responda con ella. Si su llamada llegó
        // antes que un ssh_reset_shell con vaciarCola=true que ya pasó, termina aquí con su aviso, y la respuesta de la llamada
        // lo dice (ese reset ya respondió sin verla).
        internal void AnotarEnEsperaDeTurno(Peticion peticion)
        {
            bool isParada;
            lock (_candadoProceso)
            {
                isParada = IsDeUnaLlamadaAnterior(peticion, Interlocked.Read(ref _vaciadaEn));
                if (!isParada)
                    _enEsperaDeTurno.Add(peticion);
            }

            if (isParada)
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Cancelado, 130, AvisoParadaPorElReset, isPorVaciarCola: true);
        }

        // GestorSesiones, al acabar la espera de su turno: la que no entró en la cola (terminó antes, se agotó su tope, se cerró
        // la sesión) sale de la lista.
        internal void QuitarDeEsperaDeTurno(Peticion peticion)
        {
            lock (_candadoProceso)
                _ = _enEsperaDeTurno.Remove(peticion);
        }

        // El aviso de una petición rechazada porque su instantánea es de otra sesión (Peticion.IsRechazadaOtraSesion).
        internal static string AvisoOtraSesion(string clave) =>
            $"No se ha enviado: la sesión con {clave} en la que empezó la llamada se cerró o cambió, y la nueva empieza en su propio directorio de trabajo, donde una ruta relativa podría ser otro archivo.";

        // El aviso de una petición rechazada porque está atada a otra sesión (Peticion.SesionEsperada) sin depender del
        // directorio: lo que necesita de la llamada (el temporal de su subida) está en aquella.
        internal static string AvisoOtraSesionDeLaLlamada(string clave) =>
            $"No se ha enviado: la sesión con {clave} en la que empezó la llamada se cerró o cambió, y lo que esta orden necesita (el temporal de su subida) está en aquella.";

        // Lo que pasó cuando la sesión de una llamada ya no es la de su destino: ssh_disconnect la cerró o la configuración de
        // ssh lleva el destino a otra conexión (GestorSesiones.IsVigente). La llamada no sigue en otra sesión.
        internal static string LlamadaSinSesion(string clave) =>
            $"la sesión con {clave} en la que empezó la llamada se cerró o cambió (ssh_disconnect, o el destino lleva ahora a otra conexión) y la llamada no sigue en otra sesión";

        // El aviso de una petición rechazada por eso, sin temporal ni directorio de por medio (Peticion.IsRechazadaOtraSesion).
        internal static string AvisoLlamadaSinSesion(string clave) => $"No se ha enviado: {LlamadaSinSesion(clave)}.";

        // Lo que dicen los errores que piden volver a lanzar algo cuya sesión se cerró: la siguiente herramienta abrirá una
        // sesión nueva, que empieza en $HOME sin el directorio de ssh_set_cwd, así que repetirla tal cual con una ruta relativa
        // (o un comando que dependa del directorio) iría a otro sitio. Antes pedían repetir la llamada sin más.
        internal const string AvisoSesionNueva = "la sesión nueva empezará en $HOME (el directorio fijado con ssh_set_cwd se olvidó con la anterior): si dependía de él (una ruta relativa o un comando), fíjalo antes con ssh_set_cwd o usa rutas absolutas";

        // El final de la orden que el bucle ya había tomado y aún no había empezado a enviar (Peticion.IsEnvioIniciado) cuando
        // se cerró la sesión (ssh_disconnect, o el cierre de native_ssh): su comando no llegó al servidor, así que se puede
        // repetir, en la sesión nueva (AvisoSesionNueva), como dice el del reset (AvisoNoEnviadaPorReset); «el comando», no
        // «nada», por lo mismo. Antes decía, como el de una enviada, «La sesión se cerró durante la ejecución.».
        internal const string AvisoNoEnviadaPorCierre = "La sesión se cerró antes de enviar el comando, que no llegó al servidor; se puede repetir, pero " + AvisoSesionNueva + ".";

        // El final de una orden que no llegó a entrar en el bucle cuando se cerró la sesión: la que esperaba en la cola, o su turno
        // para entrar en ella (GestorSesiones).
        internal const string AvisoCerradaAntesDeEjecutar = "La sesión se cerró antes de ejecutar el comando.";

        // Termina sin enviarla una orden porque esta sesión se cerró, con el aviso 'deSiempre', salvo si no llegó a conectarse y la
        // descartó un ssh_disconnect (IsDescartadaPorDisconnect, leído una vez): entonces con el de la sesión descartada, el mismo
        // que da ssh_set_cwd, que no la llama cerrada y dice que no se envió nada y que se puede repetir, y marcada así
        // (Peticion.IsTerminadaPorDescarte): quien la lanzó dice esa causa por la marca, decidida aquí, al terminar, y no por cómo
        // está la sesión cuando compone su error (una petición que terminó antes por otra causa conserva su diagnóstico aunque su
        // sesión se descarte después). Antes cada sitio daba su aviso, y las herramientas miraban la sesión al componer.
        internal bool FinalizarSinEnviarAlCerrar(Peticion peticion, EstadoPeticionEnum estado, int codigo, string deSiempre)
        {
            bool isDescartada = IsDescartadaPorDisconnect;
            return peticion.TryFinalizar(estado, codigo, isDescartada ? MensajeDescartadaSinConectar(Destino.Clave) : deSiempre, isPorDescarte: isDescartada);
        }

        // Un fallo real al conectar (o al comprobar la conexión: el destino de solo lectura), que no causó el cierre de la sesión:
        // el del propio intento de conexión, marcado por quien lo hizo (NativeSshException.IsFalloAlConectar: la clave del host,
        // la autenticación, el plazo, sin credenciales, retenida), o el rechazo de solo lectura de la conexión
        // (ConexionSoloLecturaException), una decisión ya tomada. Lo decide lo que pasó, no la forma de la excepción: antes
        // contaba cualquier NativeSshException con una causa dentro, también la de un canal o una operación que fallaban porque el
        // cierre los cortaba, y el plazo, sin causa dentro, no contaba. Lo que corta el propio cierre no lo es: la espera de la
        // conexión se cancela con su token (OperationCanceledException) y la sesión ya cerrada al pedirla da su texto sin marca
        // (MensajeCerrada). Lo usan los que atribuyen al cierre lo que falla con la sesión cerrándose (los canales exec en su
        // conexión y el sftp; la cola mira solo la marca, porque comprueba la solo lectura sin excepción), para no tapar con «la
        // sesión se cerró» o «la descartó un ssh_disconnect» un fallo que pasó: la clave del host distinta llegaba al modelo como
        // «Repite la llamada» (medido con el binario).
        internal static bool IsFalloRealDeLaConexion(Exception ex) => ex is NativeSshException { IsFalloAlConectar: true } or NativeSshException { InnerException: ConexionSoloLecturaException };

        // El error de un paso por canal exec (una lectura, el $HOME de '~') que no se hace por eso. «Desde entonces»: si la llamada
        // no había enviado nada antes, «nada más» daba a entender que sí.
        internal static string MensajeLlamadaSinSesion(string clave) => $"No se ha hecho: {LlamadaSinSesion(clave)}, así que desde entonces no se ha enviado nada. Repite la llamada, pero {AvisoSesionNueva}.";

        // El error de lo que no se hace porque la sesión de la llamada ya no es la de su destino (GestorSesiones.IsVigente), con la
        // causa del momento en que se decide: si no llegó a conectarse y la descartó un ssh_disconnect, el de la sesión descartada
        // (MensajeDescartadaSinConectar); si no, el de la sesión cerrada o cambiada (MensajeLlamadaSinSesion), que daba también a
        // una sesión que nunca se conectó.
        internal static string MensajeSinLaSesion(SesionShell sesion) =>
            sesion.IsDescartadaPorDisconnect ? MensajeDescartadaSinConectar(sesion.Destino.Clave) : MensajeLlamadaSinSesion(sesion.Destino.Clave);

        // La llamada no tenía sesión al entrar y, mientras esperaba para atarse a una (GestorSesiones.Atar), otra llamada abrió
        // una y ssh_disconnect la cerró: no se abre otra después de ese ssh_disconnect (con ella, la llamada seguía en $HOME lo
        // que otra llamada había empezado en otro directorio), ni se sigue en otra que se haya abierto después.
        internal static string MensajeSesionCerradaAntesDeAtar(string clave) =>
            $"No se ha hecho: al empezar la llamada no había sesión con {clave}; mientras esperaba, otra llamada abrió una y ssh_disconnect la cerró, y la llamada no sigue en ninguna sesión abierta después de ese cierre, así que no se ha enviado nada. Repite la llamada.";

        // La llamada llegó antes que un ssh_disconnect de su destino que ya cortó (GestorSesiones, _cortes) y aún no se había atado a
        // ninguna sesión: no abre ni usa una después de ese corte, que es para lo que llegó detrás de él, haya o no sesión.
        internal static string MensajeLlegadaAntesDelCorte(string clave) =>
            $"No se ha hecho: un ssh_disconnect de {clave} lanzado después de esta llamada cortó ese destino antes de que esta llamada se conectara, y lo lanzado antes de un ssh_disconnect no abre ni usa ninguna conexión después de él, así que no se ha enviado nada ni se ha abierto ninguna conexión. Repite la llamada si aún la quieres: irá a una conexión nueva.";

        // La sesión de la llamada no llegó a conectarse y un ssh_disconnect la descartó antes de enviarle nada (la orden se rechazó
        // al encolarla, o se canceló mientras se conectaba): no se envió nada y se puede repetir, como tras el corte. Antes salía
        // el texto de lo no enviado, con causas que no pasaron (la conexión, el inicio de sesión o la inicialización), o «la sesión
        // se cerró» de una que no llegó a conectarse, y no decía que se podía repetir.
        internal static string MensajeDescartadaSinConectar(string clave) =>
            $"No se ha hecho: un ssh_disconnect de {clave} descartó la sesión de esta llamada antes de que terminara de conectarse, así que no se ha enviado nada. Repite la llamada si aún la quieres: irá a una conexión nueva, en $HOME.";

        // ssh_reset_shell llegó antes que un ssh_disconnect de su destino que ya cortó, y aún no había tomado ninguna sesión: no crea
        // (con sinPerfil) ni reinicia ninguna después de ese corte, también la que haya abierto lo de detrás. Si ya la había tomado
        // y ese ssh_disconnect la cerró en medio, tampoco, y su respuesta dice lo que hizo en ella
        // (GestorSesiones.ReiniciarShellConLimpieza, ResultadoReinicio.IsCortado). El de MensajeLlegadaAntesDelCorte habla de
        // conectarse, que un reset no hace.
        internal static string MensajeResetAntesDelCorte(string clave) =>
            $"No se ha hecho: un ssh_disconnect de {clave} lanzado después de este ssh_reset_shell cortó ese destino antes de que este ssh_reset_shell tomara ninguna sesión, y lo lanzado antes de un ssh_disconnect no crea ni reinicia ninguna sesión después de él, así que no se ha cambiado nada. Repite la llamada si aún la quieres: se aplicará a la sesión que haya entonces.";

        // La llamada no tenía sesión al entrar y, mientras esperaba para atarse a una (GestorSesiones.Atar), la configuración de
        // ssh pasó a llevar el destino a otra conexión: no se crea la del destino viejo ni se sigue en la nueva.
        internal static string MensajeDestinoCambiado(string clave) =>
            $"No se ha hecho: al empezar la llamada el destino llevaba a {clave} y ahora lleva a otra conexión (la configuración de ssh cambió durante la llamada), y la llamada no sigue en otra, así que no se ha enviado nada. Repite la llamada.";

        // Lo que no se envía para borrar lo que native_ssh dejó en el servidor cuando la conexión de la sesión cayó (o, por el
        // shell, cuando el shell se perdió): native_ssh no vuelve a conectar ni abre otro shell para eso.
        internal string SinReconectarParaBorrar => $"No se ha enviado: la conexión de la sesión con {Destino.Clave} cayó y native_ssh no vuelve a conectar para borrar lo que dejó en el servidor.";

        internal string SinReabrirParaBorrar => $"No se ha enviado: la conexión o el shell de la sesión con {Destino.Clave} ya no están y native_ssh no vuelve a conectar ni abre otro shell para borrar lo que dejó en el servidor.";

        private async Task BucleComandosAsync()
        {
            try
            {
                // Como ReadAllAsync: lo que ya está en el canal se lee aunque el token esté cancelado (el lote interno no lo mira);
                // la espera siguiente sí. Entre las dos, el gancho de las pruebas (TrasVaciarColaPrueba).
                ChannelReader<Peticion> lector = _cola.Reader;
                while (await lector.WaitToReadAsync(_cierre.Token).ConfigureAwait(false))
                {
                    while (lector.TryRead(out Peticion? peticion))
                    {
                        _ = Interlocked.Decrement(ref _comandosEnCola);
                        // Bajo el candado con que ssh_reset_shell vacía la cola (SolicitarResetConLimpieza): cada petición está o en
                        // _encoladas o en _peticionActual, nunca entre medias.
                        bool isTomada;
                        lock (_candadoProceso)
                        {
                            _ = _encoladas.Remove(peticion);
                            isTomada = peticion.TryMarcarEjecutando();
                            if (isTomada)
                                _peticionActual = peticion;
                        }

                        if (!isTomada)
                            continue;

                        if (_opciones.TrasTomarPeticionPrueba is { } trasTomar)
                            await trasTomar(peticion).ConfigureAwait(false);
                        ContextoDepuracionInterna.Restaurar(peticion.ContextoTraza);
                        // El bucle corre sin el contexto de ninguna llamada: lo que compone de la petición (lo que cita del servidor en
                        // su aviso) se tapa con los secretos de su sesión antes de transformarse.
                        ContextoTapado.Actual = peticion.TapadoDeLaCola;
                        peticion.FijarAvisoEnCurso(() => DescribirEscrituraBloqueada(peticion));
                        _ultimaConTecleadoDescartado = Peticion.CompactarAvisosTecleadoPendientes(_ultimaConTecleadoDescartado, _avisosTecleadoOmitidos);
                        peticion.FijarAnteriorConTecleadoDescartado(_ultimaConTecleadoDescartado);
                        peticion.FijarAvisosTecleadoOmitidos(_avisosTecleadoOmitidos);
                        try
                        {
                            await EjecutarAsync(peticion).ConfigureAwait(false);
                        }
                        catch (NativeSshException ex) when (IsCerrando && !peticion.IsEnvioIniciado && ex.IsFalloAlConectar)
                        {
                            // El intento de conexión de esta petición falló de verdad (la clave del host, la autenticación, el puerto
                            // cerrado, el plazo, sin credenciales, retenida) cuando la sesión ya se cerraba (un ssh_disconnect la
                            // descartaba, o la cerraba mientras reconectaba): la petición termina por ese fallo y con su diagnóstico,
                            // como sin el cierre. Lo decide la marca que pone quien intentó conectar (NativeSshException.
                            // IsFalloAlConectar, SesionShell.ObtenerConexionAsync), con lo que pasó en su intento: antes se deducía del
                            // estado de la sesión tomado antes de que la petición esperara su turno (si había conexión viva y cuántas
                            // se habían abierto), y una conexión que caía mientras la petición esperaba a un ssh_reset_shell en curso,
                            // o que otro canal rehacía y volvía a caer, tapaba la clave del host con el texto del cierre. Antes aún
                            // terminaba como descartada o cerrada, y el aviso de la clave del host («Posible suplantación… Díselo al
                            // usuario») no llegaba (medido con el binario). Lo que corta el propio cierre no lleva la marca: la espera de
                            // la conexión se cancela con su token, y la sesión ya cerrada al pedirla da su texto
                            // (SesionShell.MensajeCerrada); y con la conexión hecha, lo que falle es de la apertura del shell, que el
                            // cierre sí corta. Todo eso sigue en el 'catch' de abajo.
                            DepuracionInterna.Escribir($"petición {peticion.IdTexto} sin conexión, con la sesión cerrándose: {ex.GetType().Name}: {ex.Message}");
                            _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, ex.Message);
                        }
                        catch (Exception ex) when (IsCerrando)
                        {
                            // La sesión se cierra: la petición termina como cancelada (el log lo dice). Si su envío no había empezado
                            // (IsEnvioIniciado, definitivo aquí: EjecutarAsync ya salió, y solo él lo empieza), su final dice que no se
                            // envió nada.
                            DepuracionInterna.Escribir($"petición {peticion.IdTexto} interrumpida por el cierre: {ex.GetType().Name}: {ex.Message}");
                            _logger.ComandoInterrumpidoPorCierre(ex, Destino.Clave);
                            _ = peticion.IsEnvioIniciado
                                ? peticion.TryFinalizar(EstadoPeticionEnum.Cancelado, 130, "La sesión se cerró durante la ejecución.")
                                : FinalizarSinEnviarAlCerrar(peticion, EstadoPeticionEnum.Cancelado, 130, AvisoNoEnviadaPorCierre);
                        }
                        catch (Exception ex)
                        {
                            // Un fallo no previsto no tumba el bucle: la petición termina con el error visible y el log lo guarda. Su
                            // mensaje, imprevisto, puede traer texto del servidor: sale escapado como el texto del servidor en los
                            // errores, con los secretos de la sesión tapados antes (EscaparMensajeExcepcion con los de este shell, sin
                            // depender del contexto de arriba, que sale de los de la petición), como el final interno de una
                            // transferencia (HerramientasSsh.TextoErrorInterno).
                            DepuracionInterna.Escribir($"petición {peticion.IdTexto} con error inesperado: {ex.GetType().Name}: {ex.Message}");
                            _logger.ErrorInesperado(ex, Destino.Clave);
                            _ = peticion.TryFinalizarErrorInterno($"Error interno: {NativeSsh.Herramientas.HerramientasSsh.EscaparMensajeExcepcion(ex, Secretos)}");
                        }
                        finally
                        {
                            lock (_candadoProceso)
                            {
                                _isInterrumpiendo = false;
                                if (ReferenceEquals(_salidaActual, peticion.Salida))
                                    _salidaActual = null;
                            }

                            _peticionActual = null;
                            ContextoDepuracionInterna.Restaurar(default);
                            ContextoTapado.Actual = null;
                        }
                    }

                    if (_opciones.TrasVaciarColaPrueba is { } trasVaciar)
                        await trasVaciar().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex) when (_cierre.IsCancellationRequested)
            {
                // Flujo normal: cierre ordenado de la sesión.
                DepuracionInterna.Escribir($"bucle de comandos terminado por el cierre: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                while (_cola.Reader.TryRead(out Peticion? pendiente))
                    _ = FinalizarSinEnviarAlCerrar(pendiente, EstadoPeticionEnum.Cancelado, 130, AvisoCerradaAntesDeEjecutar);
            }
        }

        // El aviso de un shell recién abierto por una petición que solo lo abría (Peticion.IsSoloApertura), para la siguiente
        // que se envíe. Solo el bucle.
        private string? _avisoShellPendiente;

        private async Task EjecutarAsync(Peticion peticion)
        {
            // El comando entero solo en el ssh_exec del usuario (Herramienta null); el de una herramienta (una escritura, su
            // edición, ssh_set_cwd) puede llevar el contenido de un archivo en base64, que no entra en la traza: su longitud.
            DepuracionInterna.Escribir($"destino={Destino.Clave} peticion={peticion.IdTexto} herramienta={peticion.Herramienta ?? "-"} escritura={peticion.HerramientaEscritura ?? "-"} timeout={peticion.Timeout} {(peticion.Herramienta is null ? $"comando={ParametroTraza.Acotar(peticion.Comando)}" : $"longitudComando={peticion.Comando.Length}")}");
            using CancellationTokenSource limite = new(peticion.Timeout);
            using CancellationTokenSource enlazado = CancellationTokenSource.CreateLinkedTokenSource(limite.Token, peticion.TokenInterrupcion, _cierre.Token);
            CancellationToken token = enlazado.Token;

            string? avisoShell;
            try
            {
                // Una escritura (y ssh_set_cwd) no abre el shell si la conexión va a un destino de solo lectura: AsegurarShellAsync
                // comprueba su dirección antes de cada login. Con el shell ya abierto basta la comprobación de abajo, justo antes
                // de enviar.
                (avisoShell, RechazoSoloLectura? antesDelShell) = await AsegurarShellAsync(peticion, token).ConfigureAwait(false);
                if (antesDelShell is { } rechazoAntes)
                {
                    _ = peticion.TryRechazarSoloLectura(rechazoAntes.Mensaje, rechazoAntes.IsSinComprobar);
                    return;
                }

                // Lo que solo abría el shell: hecho, sin enviarle nada. El aviso del shell nuevo lo lleva la petición siguiente.
                avisoShell = Unir(_avisoShellPendiente, avisoShell);
                _avisoShellPendiente = null;
                if (peticion.IsSoloApertura && !token.IsCancellationRequested)
                {
                    _avisoShellPendiente = avisoShell;
                    _ = peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
                    return;
                }
            }
            catch (OperationCanceledException ex) when (!IsCerrando)
            {
                // Plazo, cancelación o Ctrl+C antes de tener shell: la petición termina interrumpida y lo dice.
                DepuracionInterna.Escribir($"petición {peticion.IdTexto} interrumpida abriendo el shell (plazo={limite.IsCancellationRequested}): {ex.GetType().Name}: {ex.Message}");
                FinalizarInterrumpida(peticion, limite.IsCancellationRequested, DetalleComandoNoEnviado, IsAperturaPendiente ? AvisoAperturaShellPendiente : null);
                return;
            }
            catch (NativeSshException ex) when (!IsCerrando)
            {
                // No se pudo abrir el shell: la petición termina con ese error.
                DepuracionInterna.Escribir($"petición {peticion.IdTexto} sin shell: {ex.GetType().Name}: {ex.Message}");
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, ex.Message);
                return;
            }

            if (token.IsCancellationRequested)
            {
                if (IsCerrando)
                    throw new OperationCanceledException(token);
                FinalizarInterrumpida(peticion, limite.IsCancellationRequested, DetalleComandoNoEnviado, avisoShell);
                return;
            }

            TaskCompletionSource<int> espera = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ShellAbierto? canal;
            IConexionSsh? conexionDelCanal;
            lock (_candadoProceso)
            {
                canal = _canal;
                conexionDelCanal = _conexionDelCanal;
                _salidaConCanalCerrado = null;
            }

            // Una escritura solo se envía si la conexión de este canal no va a un destino de solo lectura (la herramienta ya lo
            // comprobó, pero el shell pudo abrirse o reabrirse después, con el nombre resolviendo a otra máquina).
            if (peticion.HerramientaEscritura is { } herramienta && _opciones.HasSoloLectura && conexionDelCanal is not null)
            {
                RechazoSoloLectura? rechazo;
                try
                {
                    rechazo = await DestinosSoloLectura.RechazoAsync(_opciones, peticion.Destino, new ExtremoConectado(conexionDelCanal.DireccionRemota), herramienta, ComprobacionEnum.AntesDeEnviar, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!IsCerrando)
                {
                    // Interrumpida mientras se comprobaba el modo solo lectura: la petición termina interrumpida sin enviar nada.
                    DepuracionInterna.Escribir($"petición {peticion.IdTexto} interrumpida comprobando solo lectura (plazo={limite.IsCancellationRequested}): {ex.GetType().Name}: {ex.Message}");
                    FinalizarInterrumpida(peticion, limite.IsCancellationRequested, DetalleComandoNoEnviado, avisoShell);
                    return;
                }

                if (rechazo is { } rechazada)
                {
                    _ = peticion.TryRechazarSoloLectura(Unir(avisoShell, rechazada.Mensaje), rechazada.IsSinComprobar);
                    return;
                }
            }

            // Una ruta resuelta con el directorio de partida ('~', o relativa sin ssh_set_cwd) solo va a un shell que tenga ese
            // mismo: si otro shell lo volvió a medir después y no lo tiene, o tiene otro, no se ejecuta.
            if (peticion.HomeExigido is { } exigido && canal is not null && HomeDelShell(canal) is var homeDelShell && !string.Equals(homeDelShell?.Directorio, exigido, StringComparison.Ordinal))
            {
                peticion.MarcarNoEjecutada();
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, Unir(avisoShell, MensajeHomeCambiado(exigido, homeDelShell)));
                return;
            }

            // Un comando que depende del directorio de trabajo, sin ninguno fijado con ssh_set_cwd y sin directorio de partida
            // en la conexión: no se envía (no se sabe en qué directorio lo esperaría el modelo).
            if (canal is not null && !peticion.IsDirectorioLibre && peticion.DirectorioAlEncolar is null && HomeDelShell(canal)?.Directorio is null)
            {
                peticion.MarcarNoEjecutada();
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, Unir(avisoShell, MensajeSinDirectorioInicial(HomeDelShell(canal))));
                return;
            }

            EnvioComandoEnum envio = canal is null ? EnvioComandoEnum.CanalNoVigente : TryEnviarComando(canal, peticion, espera);
            // ssh_reset_shell ya la terminó o se quedó con su final (lo publica él, tras cerrar el canal): no se envió nada y no
            // hay que cerrar ningún canal (el de ahora puede ser el shell nuevo que se abrió después del reset).
            if (envio == EnvioComandoEnum.Terminada)
                return;

            if (envio != EnvioComandoEnum.Enviado || canal is null)
            {
                if (canal is not null)
                    CerrarCanal(canal);

                // DisposeAsync liberó la conexión para sacar al bucle de la escritura.
                if (IsCerrando)
                    throw new OperationCanceledException(token);

                string motivo = conexionDelCanal is { IsConectada: true }
                    ? "No se pudo enviar el comando: el canal del shell se cerró. El siguiente comando abrirá uno nuevo."
                    : $"No se pudo enviar el comando: se perdió la conexión SSH con {Destino.Clave}. El siguiente comando reconectará y abrirá un shell nuevo.";
                _ = peticion.TryFinalizar(EstadoPeticionEnum.ShellPerdido, -1, Unir(avisoShell, motivo));
                return;
            }

            peticion.MarcarComandoEnviado();
            _ = Interlocked.Increment(ref _comandosEjecutados);
            // El comando anterior de este canal: el que no leyó lo que la cola anterior descarte al llegar este envío. El id de
            // una herramienta no se cita (Peticion.IsHerramienta).
            string? idAnterior = canal.UltimoComando;
            canal.UltimoComando = peticion.IsHerramienta ? null : peticion.IdTexto;
            int codigo;
            try
            {
                codigo = await espera.Task.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!IsCerrando)
            {
                // Plazo, ssh_cancel o el Ctrl+C de una herramienta con el comando ya enviado: se interrumpe el shell, salvo
                // que el comando acabe antes de que se le mande el Ctrl+C (entonces vale su código).
                DepuracionInterna.Escribir($"petición {peticion.IdTexto} interrumpida en ejecución (plazo={limite.IsCancellationRequested}, terminada={espera.Task.IsCompletedSuccessfully}): {ex.GetType().Name}: {ex.Message}");
                if (await InterrumpirAsync(canal, peticion, espera).ConfigureAwait(false) is { } interrumpida)
                {
                    TerminarGuardado(peticion);
                    if (IsCerrando)
                        throw new OperationCanceledException(token);
                    // Lo descartado antes de este comando llega en su marcador (ignorado durante la interrupción si llegó
                    // tarde) o, si no llegó a imprimirse, en el de la recuperación (EscanerMarcador.LineasDescartadas).
                    FijarTecleadoDescartado(peticion, idAnterior);
                    FinalizarInterrumpida(peticion, limite.IsCancellationRequested, interrumpida.Detalle, Unir(avisoShell, interrumpida.Aviso));
                    return;
                }

                codigo = await espera.Task.ConfigureAwait(false);
            }

            TerminarGuardado(peticion);
            if (codigo == MarcadorFin.CodigoShellAnidado)
            {
                // Defensa en profundidad: la cola del comando solo la ejecuta otro shell si había otro leyendo del terminal (la
                // interrupción ya cierra el canal cuando lo detecta). No se sabe qué parte del comando ejecutó cada uno.
                _logger.ShellAnidadoDetectado(Destino.Clave);
                string cierre = DescribirCierreTrasShellAjeno(TryCerrarCanal(canal));
                _ = peticion.TryFinalizar(EstadoPeticionEnum.ShellPerdido, -1, Unir(avisoShell, $"La última línea del comando, la que da su código, no la ejecutó el shell de la sesión de ssh_exec sino otro shell que leía de su terminal (uno interactivo anidado: sudo -i, su -, ssh a otra máquina, bash -i; o uno que sustituyó al de la sesión con exec): puede que el comando se ejecutara, entero o en parte, en ese otro shell, quizá como otro usuario o en otra máquina, así que su salida y su código no son fiables. {Mayuscula(cierre)}. {DescribirShellNuevoTrasCierre(conexionDelCanal)}"));
                return;
            }

            // El shell se cerró tras dar la marca de inicio con una causa (el comando no se ejecutó): con 'set -e' de un comando
            // anterior, el rechazo de la comprobación termina la línea con error y bash sale. Se dice la causa, no «shell
            // perdido»; el comando siguiente abre otro shell.
            int? inicioAntesDelCierre;
            lock (_candadoProceso)
                inicioAntesDelCierre = _escaner.CodigoInicio;
            if (codigo == CodigoCanalCerrado && inicioAntesDelCierre is > 0 and var causa)
                codigo = causa;

            if (codigo == CodigoCanalCerrado)
            {
                _ = peticion.TryFinalizar(EstadoPeticionEnum.ShellPerdido, -1, Unir(avisoShell, DescribirShellPerdido(conexionDelCanal, peticion.IsHerramienta)));
                return;
            }

            // Bash abandonó la línea del comando después de empezarlo (la red volvió al prompt tras la marca de inicio, sin
            // marcador final: un error aritmético al asignar a una variable entera, sin procesos para lanzar la cola): el comando
            // empezó y su código no se conoce; lo tecleado que no leyó lo descartó la red, sin ejecutarlo. El shell sigue.
            if (codigo == MarcadorFin.CodigoLineaAbandonada)
            {
                FijarTecleadoDescartado(peticion, idAnterior);
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, Unir(avisoShell, MensajeLineaAbandonada));
                return;
            }

            // La marca de inicio dice si el comando llegó a ejecutarse: sin ella, E no imprimió nada que evaluar (el envío no
            // llegó entero o no lo leyó el shell de la sesión); con un código, la causa por la que no se ejecutó. El marcador
            // final trae entonces el código de V o 0, que no es el del comando.
            int? inicio;
            lock (_candadoProceso)
                inicio = _escaner.CodigoInicio;
            // Sin marca de inicio y con un código distinto de 0: el 'eval' del shell no evaluó lo que dio E ('enable -n eval': no
            // se encuentra); con 0, E no dio nada que evaluar (el envío no llegó entero o no lo leyó el shell de la sesión) o
            // una función 'eval' del usuario no lo evaluó.
            if (inicio is not 0)
                codigo = inicio ?? (codigo != 0 ? MarcadorFin.CodigoEvalNoFiable : MarcadorFin.CodigoEnvioIncompleto);

            // Lo que decodificó el shell no era el comando enviado (ConstructorComando.EscribirComando): no se ejecutó nada. El
            // shell sigue, pero la causa (un lector del terminal, una traza, una función) puede seguir ahí.
            if (codigo == MarcadorFin.CodigoEnvioIncompleto)
            {
                FijarTecleadoDescartado(peticion, idAnterior);
                peticion.MarcarNoEjecutada();
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, Unir(avisoShell, MensajeEnvioIncompleto));
                return;
            }

            // El shell no pudo entrar en el directorio de trabajo justo antes del comando: no se ejecutó. 
            if (codigo is MarcadorFin.CodigoDirectorioInexistente or MarcadorFin.CodigoDirectorioSinPaso)
            {
                FijarTecleadoDescartado(peticion, idAnterior);
                peticion.MarcarRechazoDirectorio(codigo);
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, Unir(avisoShell, MensajeDirectorioPerdido(peticion.DirectorioAlEncolar, codigo == MarcadorFin.CodigoDirectorioInexistente, isComando: true, home: HomeDelShell(canal)?.Directorio)));
                return;
            }

            // El shell no quedó en el directorio de trabajo aunque existe y se puede atravesar ('cd' desactivado o sustituido), o
            // 'command eval' no es el de bash: no se ejecutó. Sin ConfirmarDirectorio: el siguiente lo vuelve a comprobar.
            if (codigo is MarcadorFin.CodigoFueraDelDirectorio or MarcadorFin.CodigoEvalNoFiable)
            {
                FijarTecleadoDescartado(peticion, idAnterior);
                if (codigo == MarcadorFin.CodigoFueraDelDirectorio)
                    peticion.MarcarRechazoDirectorio(codigo);
                else
                    peticion.MarcarNoEjecutada();
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, Unir(avisoShell, codigo == MarcadorFin.CodigoEvalNoFiable ? MensajeEvalNoFiable : MensajeFueraDelDirectorio(peticion.DirectorioAlEncolar, HomeDelShell(canal)?.Directorio)));
                return;
            }

            // Una marca de inicio con un código que V no da (otro proceso que la imita, o una versión del protocolo que no es
            // esta): el comando no se ejecutó, y no se da por completado con ese código.
            if (inicio is not (null or 0))
            {
                FijarTecleadoDescartado(peticion, idAnterior);
                peticion.MarcarNoEjecutada();
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, Unir(avisoShell, MensajeEnvioIncompleto));
                return;
            }

            FijarTecleadoDescartado(peticion, idAnterior);

            // guardarSalida: si el archivo no se pudo preparar, el envoltorio no ejecutó el comando y dejó el motivo (la marca E);
            // si no dejó ni el motivo ni la ruta (la preparación no llegó a correr o murió, o su marca se perdió), no se sabe si lo
            // ejecutó; si terminó, la vista previa se lee antes de dar el comando por terminado.
            if (peticion.FiltroGuardado is { } filtro)
            {
                InformeGuardado informe = filtro.Informe;
                string? errorGuardado = SalidaGuardada.ErrorVisible(informe, peticion.SecretosSesion) ?? (informe.Archivo is null ? SalidaGuardada.DescribirSinMarcas(_opciones.PrefijoGuardado, canal.IdGuardado, peticion.IdTexto) : null);
                if (errorGuardado is not null)
                {
                    _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, Unir(avisoShell, errorGuardado));
                    return;
                }

                if (informe.IsTerminado)
                {
                    if (_opciones.AntesDeVistaPreviaPrueba is { } antesDeVistaPrevia)
                        await antesDeVistaPrevia(peticion).ConfigureAwait(false);
                    await LeerVistaPreviaAsync(peticion, filtro, informe, canal).ConfigureAwait(false);
                }
            }

            _ = peticion.TryFinalizar(EstadoPeticionEnum.Completado, codigo, avisoShell);
        }

        // El 997 solo dice que lo decodificado no era lo enviado (ConstructorComando.EscribirComando), no por qué, así que el
        // mensaje no afirma una causa: enumera las medidas. Un lector del terminal que se come parte del envío; 'set -x' con
        // BASH_XTRACEFD en la salida estándar, que mete la traza en la decodificación. Una función o un alias 'printf',
        // 'base64', 'eval' o 'unset' no llegan aquí: el protocolo los llama con 'command'. El único remedio es un shell nuevo: el
        // comando que intentara deshacer el cambio (set +x, unset -f, unalias) viaja por el mismo envío y tampoco se ejecuta
        // (medido), así que el mensaje no lo propone. Si 'set -x' y BASH_XTRACEFD llegan
        // exportados del perfil (SHELLOPTS), ssh_reset_shell no basta: el bash nuevo los hereda (medido en Debian 13); el shell
        // sin perfil sí, si están en ~/.profile, y no si están en la parte de ~/.bashrc que se lee en los comandos de sshd.
        internal const string MensajeEnvioIncompleto = "El comando NO se ejecutó: el texto que recibió el shell no coincidió con el enviado y el shell no ejecuta un comando distinto del pedido. Causas posibles: otro proceso que lee del terminal (p. ej. uno lanzado en segundo plano con '&' que lee la entrada) se comió parte del envío; o un comando anterior o el perfil definió una función 'eval' que no evalúa lo que recibe. Mientras siga así, ningún comando se ejecutará, TAMPOCO uno que intente deshacer el cambio o terminar ese proceso: usa ssh_reset_shell (abre un shell nuevo y cierra el anterior con lo que dejó) y repite la llamada. Si vuelve a pasar en el primer comando del shell nuevo, viene del perfil y un shell nuevo no basta: si está en ~/.profile o ~/.bash_profile, ssh_reset_shell con sinPerfil=true abre un shell que no los lee, para repararlo con ssh_write_file o ssh_replace_file_content; si está en la parte de ~/.bashrc que bash lee también en los comandos de sshd (entero en la familia Red Hat; en Debian, lo que va antes de su comprobación de interactivo), tampoco ese sirve: repáralo por otra vía (otro usuario con permisos o la consola del servidor). Las herramientas de lectura (ssh_read_file, ssh_search) sirven para encontrarlo.";

        // El directorio de trabajo de ssh_set_cwd ya no existe, o existe pero no se puede atravesar (no es un directorio o falta el
        // permiso de paso), al ir a ejecutar algo que depende de él. isInexistente ('[ -e ]' falso) no distingue un directorio
        // borrado de uno al que no se llega porque un directorio de encima perdió el permiso de paso (medido con bash): el texto
        // dice las dos, para no afirmar que no existe uno que sí existe: no se ejecuta en otro directorio (una ruta relativa sería
        // otro archivo). isComando: un comando del shell (ssh_exec y las escrituras); si no, una lectura por un canal aparte.
        // ssh_set_cwd con una ruta absoluta, o con "" para volver a $HOME, no depende de él y sirve para salir. Sin directorio en
        // C# (un comando cambió __NS_CWD a mano), dice eso en lugar de nombrar uno. El directorio de partida lo dio el servidor:
        // va saneado entre «» (Citar), como en DescribirSinHome.
        internal static string MensajeDirectorioPerdido(string? directorio, bool isInexistente, bool isComando, string? home = null) =>
            $"{(isComando ? "El comando NO se ejecutó" : "No se ha hecho")}: {(string.IsNullOrEmpty(directorio) ? $"el directorio de partida de la conexión (el de la cuenta en passwd, {Citar(home)}), donde empiezan los comandos sin ssh_set_cwd," : $"el directorio de trabajo fijado con ssh_set_cwd ({NativeSsh.Herramientas.HerramientasSsh.DirectorioVisible(directorio)})")} {(isInexistente ? "ya no existe en el servidor, o no se puede llegar hasta él (falta el permiso de paso en un directorio de encima)" : "existe, pero no se puede entrar en él (no es un directorio, o falta el permiso de paso)")}, y native_ssh no ejecuta nada que dependa de él en otro directorio (una ruta relativa sería otro archivo). {(string.IsNullOrEmpty(directorio) ? "Fija un directorio con ssh_set_cwd (con una ruta absoluta)" : "Fija otro con ssh_set_cwd (con una ruta absoluta) o vuelve a $HOME con ssh_set_cwd(\"\")")} y repite la llamada.";

        // El 993: el directorio de trabajo existe (y, si es uno de ssh_set_cwd, es un directorio y se puede atravesar: lo
        // comprueba el shell), pero el directorio físico del shell no es él tras el 'cd' de la entrada. No se sabe
        // por qué; la causa medida es 'enable -n cd' (con el /usr/bin/cd de la familia Red Hat sale con 0 sin mover el shell).
        // No se nombra como la causa ni se dice «no se puede entrar» (el 994), que con un directorio así sería falso. ssh_set_cwd
        // no puede llevarlo a otro directorio (su validación tampoco entra; al directorio en que ya está, sí); un shell nuevo
        // trae 'cd' de nuevo ('enable -n' no pasa a otro proceso). El directorio de partida, saneado entre «» (Citar).
        internal static string MensajeFueraDelDirectorio(string? directorio, string? home = null) =>
            $"El comando NO se ejecutó: el shell no quedó en el directorio de trabajo de native_ssh ({(string.IsNullOrEmpty(directorio) ? $"el directorio de partida de la conexión, {Citar(home)}" : NativeSsh.Herramientas.HerramientasSsh.DirectorioVisible(directorio))}) aunque existe, y native_ssh no ejecuta nada que dependa de él en otro directorio (una ruta relativa sería otro archivo). No se sabe por qué; p. ej. un comando anterior desactivó o sustituyó 'cd' ('enable -n cd', con un 'cd' externo como el /usr/bin/cd de la familia Red Hat). Mientras siga así, nada que dependa del directorio de trabajo se ejecutará en este shell, y ssh_set_cwd no puede llevarlo a otro directorio: usa ssh_reset_shell (abre un shell nuevo y cierra el anterior con lo que dejó) y repite la llamada.";

        // El 992: una asignación de prueba hecha con 'command eval' no quedó en el shell, así que el 'eval' con que el protocolo
        // ejecuta cada comando no es el de bash. La causa medida es 'enable -n eval' (sin 'eval' externo, la búsqueda da 127).
        // Afecta a todo envío, también a ssh_set_cwd y a las escrituras.
        // El 991: un comando que depende del directorio de trabajo, sin ninguno fijado con ssh_set_cwd, en una conexión que no
        // tiene directorio de partida (HomeDeLaConexion, con su causa: DescribirSinHome). No se sabe en qué directorio lo
        // esperaría el modelo, así que no se ejecuta en ninguno; con un directorio fijado sí.
        // La ruta se resolvió con un directorio de partida que el shell que la iba a ejecutar ya no tiene (Peticion.HomeExigido).
        internal static string MensajeHomeCambiado(string exigido, CapturaHome? actual) =>
            $"El comando NO se ejecutó: la ruta se resolvió con el directorio de partida de la conexión ({Citar(exigido)}), y el shell que la iba a ejecutar ya no lo tiene: {(actual?.Directorio is { } otro ? $"su directorio de partida es otro ({Citar(otro)})" : DescribirSinHome(actual))}. Repite la llamada (con la ruta absoluta, si sigue sin directorio de partida).{(actual?.Directorio is null ? RecuperacionSinHome(actual) : string.Empty)}";

        internal static string MensajeSinDirectorioInicial(CapturaHome? home) =>
            $"El comando NO se ejecutó: no hay directorio de trabajo fijado con ssh_set_cwd y {DescribirSinHome(home)}, así que native_ssh no sabe en qué directorio ejecutarlo. Fija uno con ssh_set_cwd (con una ruta absoluta) y repite la llamada.{RecuperacionSinHome(home)}";

        // Una medida sin directorio es pegajosa (FijarHomeDeLaConexion): la conexión sigue sin él aunque se corrija la
        // causa, y ni otro shell (ssh_reset_shell, con o sin perfil) ni una medida válida posterior lo restauran; solo otra
        // conexión lo vuelve a medir (los textos lo dicen). Con home null no hay medida (no se pudo medir): nada que decir.
        internal const string TextoRecuperacionSinHome = "La conexión sigue sin directorio de partida aunque se corrija la causa (ni ssh_reset_shell ni otra medida lo restauran): ssh_disconnect abre otra conexión, que lo vuelve a medir.";

        internal static string RecuperacionSinHome(CapturaHome? home) => home is null ? string.Empty : " " + TextoRecuperacionSinHome;

        // Por qué la conexión no tiene directorio de partida: la causa que midió el fragmento de la captura
        // (ConstructorComando.EscribirHomeCuenta), en el shell o en un canal exec, y no otra. Los valores del servidor van
        // saneados y entre «» (pueden traer controles o saltos de línea).
        internal static string DescribirSinHome(CapturaHome? home)
        {
            if (home is null)
                return "no se sabe cuál es el directorio de la cuenta (no se pudo medir)";

            string cuenta = Citar(home.HomeCuenta);
            string quien = home.IsDelCanal ? "el perfil que leen los comandos sin terminal (p. ej. ~/.bashrc o BASH_ENV)" : "el perfil del login";
            return home.Causa switch
            {
                CapturaHome.CausaSinPasswd => $"la cuenta no tiene directorio en passwd ({cuenta} no se expande: no está en passwd o no se pudo consultar)",
                CapturaHome.CausaNoExiste => $"el directorio de la cuenta en passwd ({cuenta}) no existe (sshd abre entonces la sesión en /)",
                CapturaHome.CausaNoEsDirectorio => $"el directorio de la cuenta en passwd ({cuenta}) no es un directorio",
                CapturaHome.CausaSinPaso => $"no se puede entrar en el directorio de la cuenta en passwd ({cuenta})",
                CapturaHome.CausaOtroHome => $"{quien} o sshd (p. ej. con SetEnv) cambió $HOME ({Citar(home.HomeLogin)}), que no es el directorio de la cuenta en passwd ({cuenta}), y native_ssh no elige entre los dos",
                CapturaHome.CausaDistintos => $"{QuienesMidieron(home)} dieron dos directorios distintos para la cuenta ({Citar(home.DirectorioPrevio)} y {Citar(home.DirectorioMedido)}; en passwd: {cuenta})",
                _ => home.IsDelCanal ? "el canal que mide el directorio de la cuenta no dijo cuál es" : "el shell no dijo en qué $HOME empezó"
            };
        }

        // Quiénes dieron los dos directorios de CausaDistintos: dos shells de la conexión (uno tras ssh_reset_shell o recreado),
        // dos canales exec, o un shell y un canal.
        private static string QuienesMidieron(CapturaHome home) => (home.IsPreviaDelCanal, home.IsDelCanal) switch
        {
            (false, false) => "dos shells de la misma conexión",
            (true, true) => "dos canales aparte de la misma conexión",
            _ => "el shell y un canal aparte"
        };

        private static string Citar(string? valor) => valor is null ? "desconocido" : valor.Length == 0 ? "vacío" : $"«{NativeSsh.Herramientas.HerramientasSsh.Sanear(valor)}»";

        // MarcadorFin.CodigoLineaAbandonada: bash dejó la línea del comando a medias y volvió al prompt (medido: un error
        // aritmético al asignar a una variable entera, 'declare -i n; n=08' o 'n=12:30', un índice de array mal formado, o
        // sin procesos para lanzar la cola, 'ulimit -u'), también dentro de 'eval' y de una función. El comando empezó (llegó su
        // marca de inicio) y lo que quedara de él no se ejecutó; la red del prompt descartó lo tecleado.
        internal const string MensajeLineaAbandonada = "El comando empezó, pero bash abandonó su línea antes de terminarla (p. ej. un error aritmético al asignar a una variable entera, como 'declare -i n; n=08', un índice de array mal formado, o sin procesos libres que luego vuelve a haber): el resto del comando NO se ejecutó y su código de salida no se conoce (su salida está arriba). Lo enviado con ssh_input que el comando no leyó NO se ha ejecutado. El shell sigue abierto.";

        internal const string MensajeEvalNoFiable = "El comando NO se ejecutó: el shell no ejecutó con su 'eval' lo que native_ssh le envió (un comando anterior lo desactivó, 'enable -n eval', o lo sustituyó por una función que lo ejecuta en otro proceso), y native_ssh no ejecuta un comando que no correría tal cual. Mientras siga así, ningún comando se ejecutará en este shell, TAMPOCO ssh_set_cwd ni las escrituras: usa ssh_reset_shell (abre un shell nuevo y cierra el anterior con lo que dejó) y repite la llamada.";

        // Las líneas que la cola anterior descartó al llegar el envío de este comando (EscanerMarcador.LineasDescartadas desde
        // que se envió) se fijan en la petición antes de su estado final. Su aviso no va en el aviso del estado final: lo añade
        // una sola vez la primera respuesta que lo da, la de este comando o la del siguiente (Peticion.TryTomarAvisoTecleado,
        // HerramientasSsh.Resultado). Solo el bucle.
        private void FijarTecleadoDescartado(Peticion peticion, string? idAnterior)
        {
            int descartadas;
            lock (_candadoProceso)
                descartadas = _escaner.LineasDescartadas;
            peticion.FijarLineasTecleadoDescartadas(descartadas, idAnterior);
            if (descartadas > 0)
                _ultimaConTecleadoDescartado = peticion;
        }

        // Lo tecleado con ssh_input que ningún comando leyó: la cola que esperaba el envío de este comando lo descartó sin
        // ejecutarlo (la cola del protocolo: ConstructorComando.Cola). Sin su contenido: puede ser un secreto.
        internal static string? DescribirTecleadoDescartado(int lineas, string? idAnterior) => lineas <= 0
            ? null
            : $"El comando anterior de este shell{(idAnterior is null ? "" : $" ({idAnterior})")} no leyó {DescribirLineas(lineas)} de entrada tecleada con ssh_input (enviada cuando ya no la leía, o de más): se descartaron sin ejecutarse al llegar este comando (ninguna se ejecutó como orden). Envía la entrada solo cuando el comando la pida (mira su salida con ssh_output) y una línea por llamada.";

        internal static string DescribirLineas(int lineas) => lineas >= MarcadorFin.MaxLineasDescartadas
            ? $"{lineas} o más líneas"
            : lineas == 1 ? "1 línea" : $"{lineas} líneas";

        // Lo que pasó con el envío de un comando (TryEnviarComando).
        private enum EnvioComandoEnum
        {
            Enviado,
            // El canal ya no es el vigente o la escritura falló: el comando no llegó entero.
            CanalNoVigente,
            Fallido,
            // La petición ya había terminado o ssh_reset_shell se había quedado con su final: no se escribió nada.
            Terminada
        }

        // Con el candado de escritura del canal tomado. La decisión de enviar va en un solo paso bajo _candadoProceso, el mismo
        // con que ssh_reset_shell decide la fase de la petición (SolicitarResetConLimpieza): la petición no ha terminado ni
        // tiene su final reservado, el canal sigue siendo el vigente, el envío queda marcado como iniciado y el comando se lee
        // entero (terminarla lo recorta a MaxCaracteresRetenidos: leído después, se enviaba recortado). O el reset la terminó
        // antes y no llega nada a ningún canal, o el reset la ve en envío y espera a que termine esta escritura (toma el mismo
        // candado de escritura) antes de cerrar el canal.
        private EnvioComandoEnum TryEnviarComando(ShellAbierto canal, Peticion peticion, TaskCompletionSource<int> espera)
        {
            canal.CandadoEscritura.Enter();
            try
            {
                string pedido;
                lock (_candadoProceso)
                {
                    if (peticion.IsTerminadaOReservada)
                        return EnvioComandoEnum.Terminada;

                    if (!ReferenceEquals(_canal, canal))
                        return EnvioComandoEnum.CanalNoVigente;

                    _escaner.Reiniciar(peticion.Id, _idRecuperacionReenviada, canal.UltimaCola, canal.IdRed);
                    _idRecuperacionReenviada = null;
                    _salidaActual = peticion.Salida;
                    _filtroActual = peticion.FiltroGuardado;
                    if (_filtroActual is not null)
                    {
                        Guid idShell = canal.IdGuardado;
                        _filtroActual.AlCrearArchivo = () => ContarArchivoGuardado(idShell);
                        MarcaBorradoGuardado borrado = canal.BorradoGuardado;
                        peticion.FijarBorradoGuardadoPedido(() => borrado.IsPedido);
                    }

                    _esperaMarcador = espera;
                    peticion.MarcarEnvioIniciado();
                    pedido = peticion.Comando;
                }

                _opciones.TrasDecidirEnvioPrueba?.Invoke(peticion);
                string comando = pedido;
                if (peticion.MarcaGuardado is { } marca)
                {
                    bool isSinCupoShells = IsSinCupoShells(canal);
                    comando = isSinCupoShells
                        ? SalidaGuardada.EnvolverSinCupoShells(marca, _opciones.MaxShellsConGuardado, canal.Rutas!, PathProcesosLimpios)
                        : SalidaGuardada.Envolver(comando, marca, canal.IdGuardado, peticion.IdTexto, _opciones.PrefijoGuardado, canal.Rutas!, PathProcesosLimpios);
                    if (!isSinCupoShells)
                        AnotarShellConGuardado(canal);
                }

                // El directorio en que tiene que correr, el de native_ssh: el de la petición o, sin él, el directorio de partida
                // de la conexión de este shell (null: no tiene, y el comando no se ejecuta). El shell solo se comprueba contra él.
                string? esperado = peticion.IsDirectorioLibre ? null : peticion.DirectorioAlEncolar ?? HomeDelShell(canal)?.Directorio;
                // El script de una herramienta va por el lanzador (ConstructorComando.LANZADOR), con el PATH del login
                // (PathProcesosLimpios) y el directorio de partida medidos al abrir; sus bytes (argumentos y datos) quedan a cero
                // tras escribirlos.
                ScriptHerramienta? script = peticion.ScriptHerramienta;
                EntornoHerramienta? entorno = script is null ? null : new EntornoHerramienta(PathProcesosLimpios, HomeDelShell(canal)?.Directorio ?? "/");
                if (script is not null && ConstructorComando.IsSinSudo(canal.Rutas!, script))
                    peticion.MarcarSinSudoEnElServidor(ConstructorComando.MensajeSinSudoPara(canal.Rutas!));

                Componer(canal, EscrituraEnum.Comando, peticion.Id, comando, esperado, peticion.IsHerramienta ? null : pedido, peticion.IsHerramienta, script, entorno);
                script?.Borrar();
                _opciones.AntesDeEnviarComandoPrueba?.Invoke(peticion);
                return TryEnviarBajoCandado(canal) ? EnvioComandoEnum.Enviado : EnvioComandoEnum.Fallido;
            }
            finally
            {
                SoltarCandadoEscritura(canal);
            }
        }

        // Con la conexión perdida (el adaptador la marca así antes de cerrar el canal) se dice explícitamente. No se afirma
        // que el comando llegara a ejecutarse: el canal pudo cerrarse antes de que el shell lo leyera. Una herramienta no lanza
        // ningún programa que pregunte algo.
        private string DescribirShellPerdido(IConexionSsh? conexion, bool isHerramienta)
        {
            string perdido = conexion is { IsConectada: true }
                ? "El canal del shell se cerró antes de que terminara el comando (exit o cierre desde el servidor), así que puede que no llegara a ejecutarse o que se interrumpiera a medias. El siguiente comando abrirá un shell nuevo y las variables exportadas se perderán."
                : $"Se perdió la conexión SSH con {Destino.Clave} antes de que terminara el comando, así que puede que no llegara a ejecutarse o que se interrumpiera a medias: el shell remoto se cerró y las variables exportadas se perdieron. El siguiente comando reconectará y abrirá un shell nuevo.";
            return isHerramienta ? perdido : $"{perdido} {RecibeElFinDeLaEntrada}";
        }

        private static string Mayuscula(string texto) => string.Concat(char.ToUpperInvariant(texto[0]).ToString(), texto.AsSpan(1));
    }
}
