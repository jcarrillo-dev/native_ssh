using NativeSsh.Comun;
using NativeSsh.Configuracion;

namespace NativeSsh.Sesion.Shell
{
    public sealed partial class SesionShell
    {
        // Lo que DisposeAsync espera al bucle antes de liberar la conexión para sacarlo de una escritura que el servidor no
        // acepta (sin ConnectionInfo.Timeout, SSH.NET espera ahí a que responda o caiga la conexión).
        private static readonly TimeSpan EsperaFinBucleAlCerrar = TimeSpan.FromSeconds(2);

        public void SolicitarReset() => _ = SolicitarResetConLimpieza();

        // Los shells de esta sesión se abren sin perfil (IsSinPerfil, ComandoSinPerfil).
        public bool IsSinPerfil => _isSinPerfil;

        // Los ssh_reset_shell que aún no han terminado (el cierre del canal, con su confirmación acotada por
        // EsperaCierreCanalShell, y su borrado de guardarSalida, acotado), unidos. Bajo _candadoProceso, con _isResetSolicitado:
        // toda apertura del shell lo espera (AsegurarShellAsync), no solo la de la petición que ve la marca: si esa se corta
        // mientras espera, la siguiente también espera. El cierre del canal despierta al bucle antes de que el servidor lo
        // confirme y antes de que el reset lance el borrado: con MaxSessions 1, el shell nuevo le quitaba la sesión a uno de
        // los dos (medido: el comando encolado, rechazado al abrir su shell por el anterior sin confirmar, o el borrado, con su
        // aviso en el reset siguiente). La espera atiende el token de la petición: otro reset, su plazo o el cierre de la sesión
        // la cortan.
        private Task _resetsEnCurso = Task.CompletedTask;

        // El instante en que llegó el último ssh_reset_shell con vaciarCola=true de esta sesión (InstantesLlamadas; 0 si ninguno),
        // bajo _candadoProceso: lo que llegó antes ya no entra en la cola (Encolar).
        private long _vaciadaEn;

        public long VaciadaEn => Interlocked.Read(ref _vaciadaEn);

        // Lo que dice una petición de una llamada que empezó antes de un ssh_reset_shell con vaciarCola=true y que aún no había
        // entrado en la cola (SesionShell.Encolar): lo que esperaba a un ssh_set_cwd, el segundo paso de una herramienta, la
        // colocación de una subida o de una escritura grande, la apertura del shell para medir el $HOME.
        internal const string AvisoParadaPorElReset = "Cancelada antes de empezar: la llamada empezó antes de un ssh_reset_shell con vaciarCola=true, que no deja llegar al shell nada de lo que ya estaba en marcha en este destino (salvo el borrado de los temporales que deja native_ssh); no se envió nada al servidor.";

        // Lo que dice cada petición que ssh_reset_shell con vaciarCola=true quita de la cola.
        internal const string AvisoQuitadaDeLaCola = "Cancelada antes de empezar: ssh_reset_shell con vaciarCola=true la quitó de la cola sin enviar nada al servidor.";

        // Lo que dice la petición que tenía el shell cuando ssh_reset_shell lo cerró, ya enviada: solo lo que hizo native_ssh. Lo
        // que bash haga después con la línea es de bash (la excepción, en la descripción de ssh_reset_shell).
        internal const string AvisoCerradoPorReset = "Cancelado: ssh_reset_shell cerró el shell de este comando, sin Ctrl+C, como al cerrar el terminal.";

        // Lo que dice la que el bucle ya había tomado y aún no había empezado a enviar (Peticion.IsEnvioIniciado, que se decide
        // bajo el mismo candado que el reset): su comando no llegó al servidor, así que no hay efectos suyos que buscar y se
        // puede repetir. Dice «el comando», no «nada»: si la orden abría el shell, su inicialización ya pudo escribirse y el
        // login correr. Antes decía lo mismo que la enviada, «cerró el shell de este comando».
        internal const string AvisoNoEnviadaPorReset = "Cancelado sin enviarse: ssh_reset_shell cerró el shell antes de enviarle este comando, que no llegó al servidor; se puede repetir.";

        // ssh_reset_shell: cierra al momento el canal del shell, sin Ctrl+C, haya o no un comando en marcha, como
        // al cerrar el terminal: bash y lo que lanzó sin setsid reciben SIGHUP (con nohup, ignorada, si el programa no restablece sus
        // señales al arrancar, como node), y no sigue nada de la línea, salvo lo que decide bash: con una orden que espera algo del terminal (un read, o un programa que lo lee, como head o un bash -c
        // read), parte de lo que va detrás aún puede correr (medido con el read: sin carga, la orden interna de
        // justo detrás si bash no es líder de su sesión; con el servidor cargado, también órdenes externas, siendo o no líder;
        // ResetCierraAlMomentoTests; con head y bash -c read, también sin carga si bash no es líder). Antes
        // cancelaba la petición con Ctrl+C y cerraba el canal en el comando siguiente: bash podía seguir con el resto de la
        // línea, y el shell seguía ocupando su sesión del servidor (MaxSessions) hasta entonces.
        // - La petición que muere es la que el bucle tiene tomada al cerrar (_peticionActual), si su marcador final aún no ha
        //   llegado. Las de la cola no se tocan y van al shell nuevo (AsegurarShellAsync ve _isResetSolicitado), salvo con
        //   isVaciarCola: entonces se quitan aquí, bajo el mismo candado y antes de cerrar, con la cancelación de una encolada
        //   de ssh_cancel.
        // - La fase de la petición se decide bajo _candadoProceso, el mismo con que el bucle decide enviarla
        //   (TryEnviarComando) y la bomba anota su marcador final (Peticion.IsFinRecibido), y con el candado de escritura del
        //   canal tomado (TomarCandadoParaReset), así que ninguna escritura está a medias:
        //   - con el marcador final ya recibido, el bucle tiene su resultado y la termina él, con su código;
        //   - si no, el reset se queda con su final (Peticion.TryReservarFinal): Cancelado. Si el envío no había empezado, ya
        //     no empieza (no llega nada a ningún canal y «no se llegó a ejecutar» es verdad), y su aviso lo dice
        //     (AvisoNoEnviadaPorReset); si había empezado, llegó entero al shell viejo (el reset esperó a la escritura), la
        //     petición lo dice (IsEnvioIniciado) y su aviso es AvisoCerradoPorReset.
        // - Orden: con la fase decidida, el canal deja de ser el vigente en ese mismo paso (quien escribe en él lo comprueba con
        //   su candado de escritura tomado: el comando, Ctrl+C, la recuperación y la entrada de ssh_input ya no le llegan), se
        //   suelta el candado de escritura, se cierra el canal y la apertura del shell que hubiera
        //   en curso o sin recoger (su canal ocupaba otra sesión: con MaxSessions 1, la de la receta), y solo entonces se
        //   publica el final de la petición (quien la espera no despierta antes) y se despierta al bucle
        //   (Peticion.Interrumpir), por si esperaba sin canal (la conexión, la apertura de un shell).
        // - _isResetSolicitado y la petición, bajo _candadoProceso, como los lee AsegurarShellAsync: o el bucle vio el reset
        //   antes de tomar el shell (y abre uno nuevo), o el reset ve su petición y decide su fase.
        // - El cierre va antes que el borrado de guardarSalida: con MaxSessions 1 su canal exec necesita la sesión del shell. El
        //   reset responde cuando su borrado termina (acotado), y el shell que abra la cola mientras tanto espera al reset
        //   (_resetsEnCurso).
        // Devuelve los archivos de guardarSalida cuyo borrado lanza (los de todos los shells de la sesión, el actual y los
        // anteriores, que se borran ya; el shell nuevo usará otro directorio) y si el borrado de un ssh_reset_shell anterior
        // no se completó (sus shells están entre estos). isSinPerfil: el shell nuevo, y los siguientes hasta otro reset sin
        // la opción, sin perfil.
        // instante: el de la llamada de ssh_reset_shell (InstantesLlamadas); sin él (las pruebas), uno nuevo.
        // cancellationToken: el de la llamada. Al cancelarse, el reset deja de esperar (el candado de escritura, la confirmación del
        // cierre del canal, la apertura descartada y el borrado), pero no se salta ningún paso: lo decidido, el final de la
        // petición, el despertar del bucle y el lanzamiento del borrado ocurren igual. Antes esperaba todo eso en síncrono sin
        // token (hasta unos 5 s con un servidor que no responde), y al cerrarse native_ssh retenía la parada del host.
        public LimpiezaGuardados SolicitarResetConLimpieza(bool isSinPerfil = false, bool isVaciarCola = false, long? instante = null, CancellationToken cancellationToken = default)
        {
            long instanteReset = instante ?? InstantesLlamadas.Siguiente();
            Peticion? enCurso = null;
            ShellAbierto? canal = null;
            TaskCompletionSource<int>? espera = null;
            Task<ICanalShell>? apertura = null;
            bool isReservada = false;
            bool isEnviadaAlReservar = false;
            string[] quitadas = [];
            TaskCompletionSource fin = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ShellAbierto? conCandado = null;
            try
            {
                for (int intento = 0; ; intento++)
                {
                    ShellAbierto? visto;
                    lock (_candadoProceso)
                        visto = _canal;
                    if (visto is not null && intento < MaxIntentosCandadoReset && TomarCandadoParaReset(visto, cancellationToken))
                        conCandado = visto;

                    lock (_candadoProceso)
                    {
                        // El canal cuyo candado de escritura se tiene sigue siendo el vigente (o no había ninguno y sigue sin
                        // haberlo): se decide aquí. Si cambió entre medias, otra vuelta; tras MaxIntentosCandadoReset, o con una
                        // escritura que no termina en EsperaMaxCandadoEntrada (el servidor no la acepta), se decide sin él: el
                        // canal se cierra con esa escritura dentro (SSH.NET ya no envía nada tras el cierre) y la petición, si
                        // estaba en envío, dice que pudo ejecutarse.
                        if (ReferenceEquals(_canal, conCandado) || intento >= MaxIntentosCandadoReset || (conCandado is null && visto is not null))
                        {
                            _isSinPerfil = isSinPerfil;
                            _isResetSolicitado = true;
                            enCurso = _peticionActual;
                            canal = _canal;
                            if (isVaciarCola)
                            {
                                // Desde aquí, lo que llegó antes que este reset no entra en la cola (Encolar), bajo el mismo
                                // candado con que se vacía: o ya estaba en ella y se quita, o llega después y se rechaza.
                                _ = Interlocked.Exchange(ref _vaciadaEn, Math.Max(Interlocked.Read(ref _vaciadaEn), instanteReset));
                                quitadas = VaciarColaBajoCandado(instanteReset);
                            }
                            apertura = TomarAperturaBajoCandado();
                            _resetsEnCurso = _resetsEnCurso.IsCompleted ? fin.Task : Task.WhenAll(_resetsEnCurso, fin.Task);
                            isEnviadaAlReservar = enCurso is { IsEnvioIniciado: true };
                            isReservada = enCurso is not null && !enCurso.IsFinRecibido && enCurso.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, isEnviadaAlReservar ? AvisoCerradoPorReset : AvisoNoEnviadaPorReset, isPorVaciarCola: isVaciarCola);
                            // Con vaciarCola, la que el bucle ya había tomado y aún no había enviado también se para sin llegar al
                            // servidor: la respuesta la nombra, delante de las de la cola (su envío se decide bajo este candado, así
                            // que ya no empieza). La que ya se envió es el comando en ejecución, que la descripción ya dice que
                            // termina Cancelado; el borrado de los temporales no lo lanzó el modelo y no se nombra.
                            if (isVaciarCola && isReservada && enCurso is { IsEnvioIniciado: false, IsSinReabrir: false } tomada)
                                quitadas = [tomada.IdTexto, .. quitadas];
                            // La que el reset se queda deja de ser la del bucle (ssh_status ya no la enseña en curso).
                            if (isReservada)
                                _peticionActual = null;
                            if (canal is not null)
                                espera = DesvincularCanalBajoCandado();
                            break;
                        }
                    }

                    if (conCandado is not null)
                        SoltarCandadoEscritura(conCandado);
                    conCandado = null;
                }
            }
            finally
            {
                if (conCandado is not null)
                    SoltarCandadoEscritura(conCandado);
            }

            DepuracionInterna.Escribir($"destino={Destino.Clave} isSinPerfil={isSinPerfil} isVaciarCola={isVaciarCola} peticionActual={enCurso?.IdTexto ?? "-"} isConShell={canal is not null} isReservada={isReservada} isConApertura={apertura is not null}");
            if (canal is not null)
                TrasDesvincularCanalPrueba?.Invoke();
            try
            {
                // Lo hecho en el shell, para la respuesta de un reset cuya sesión cerró en medio un ssh_disconnect: el shell que cerró, el
                // comando que corría en él y la orden que paró sin enviarla (la de vaciarCola ya va entre las quitadas).
                Peticion? delModelo = isReservada && enCurso is { IsSinReabrir: false } ? enCurso : null;
                return CerrarParaReset(enCurso, isReservada, canal, espera, apertura, cancellationToken) with
                {
                    QuitadasDeLaCola = quitadas,
                    IsShellCerrado = canal is not null,
                    CortadaEnElShell = isEnviadaAlReservar ? delModelo?.IdTexto : null,
                    ParadaSinEnviar = !isEnviadaAlReservar && !isVaciarCola ? delModelo?.IdTexto : null
                };
            }
            finally
            {
                fin.SetResult();
            }
        }

        // Solo para pruebas: se llama en ssh_reset_shell con el canal del shell ya desvinculado y antes de cerrarlo (lo que en
        // producción es un instante sin E/S, en que otro canal pudo ser rechazado).
        internal Action? TrasDesvincularCanalPrueba { get; set; }

        // Cuántas veces vuelve a tomar el candado de escritura el reset si el canal vigente cambia mientras lo espera (una apertura
        // del shell que termina entre medias); después decide sin él.
        private const int MaxIntentosCandadoReset = 3;

        // El candado de escritura del canal, para que el reset no decida con una escritura a medias: acotado, porque la puede
        // retener una que el servidor no acepta (false: se decide sin él).
        private bool TomarCandadoParaReset(ShellAbierto canal, CancellationToken cancellationToken)
        {
            if (canal.CandadoEscritura.TryEnter())
                return true;

            _opciones.ResetEsperandoEscrituraPrueba?.Invoke();
            return TryTomarCandadoEscritura(canal, cancellationToken);
        }

        // Con _candadoProceso tomado: quita las peticiones que esperan en la cola (las que el bucle aún no ha tomado) con la
        // cancelación de una encolada de ssh_cancel, y para las que esperan su turno para entrar en ella (con el aviso de lo que
        // no llega a entrar), y devuelve sus ids, primero las de la cola: la respuesta del reset las nombra todas, cada una una
        // vez (cada petición está en una sola de las dos listas). Las que ya terminaron (p. ej. un ssh_cancel) no cuentan. Antes
        // la que esperaba su turno se paraba al entrar, sin nombrarla, y el modelo, que tenía su id con «Encolado», la daba por
        // viva.
        private string[] VaciarColaBajoCandado(long instanteReset)
        {
            List<string> ids = [];
            int quedan = 0;
            for (int i = 0; i < _encoladas.Count; i++)
            {
                Peticion encolada = _encoladas[i];
                if (!IsQueVaciaElReset(encolada, instanteReset))
                    _encoladas[quedan++] = encolada;
                else if (encolada.SolicitarCancelacion(plazo: null, AvisoQuitadaDeLaCola, isPorVaciarCola: true))
                    ids.Add(encolada.IdTexto);
            }

            _encoladas.RemoveRange(quedan, _encoladas.Count - quedan);
            quedan = 0;
            for (int i = 0; i < _enEsperaDeTurno.Count; i++)
            {
                Peticion enEspera = _enEsperaDeTurno[i];
                if (!IsQueVaciaElReset(enEspera, instanteReset))
                    _enEsperaDeTurno[quedan++] = enEspera;
                else if (enEspera.SolicitarCancelacion(plazo: null, AvisoParadaPorElReset, isPorVaciarCola: true))
                    ids.Add(enEspera.IdTexto);
            }

            _enEsperaDeTurno.RemoveRange(quedan, _enEsperaDeTurno.Count - quedan);
            return [.. ids];
        }

        // Lo que quita un ssh_reset_shell con vaciarCola=true de lo que encuentra en la cola o esperando su turno para entrar en
        // ella: todo, salvo
        // - lo de una llamada que llegó después que el reset (Peticion.InstanteDeLaLlamada): por stdio, 'ssh_reset_shell' y un
        //   'ssh_exec' detrás en el mismo turno se atienden en tareas aparte, y el ssh_exec podía entrar en la cola antes de que
        //   el reset decidiera; se quitaba y no corría. Va al shell nuevo;
        // - el borrado de los temporales que deja native_ssh (Peticion.IsSinReabrir, de GestorSesiones.EjecutarEnSesion), que no
        //   lanzó el modelo. Antes se quitaba si ya esperaba en la cola (y el reset nombraba un id que el modelo no lanzó) y
        //   seguía si aún no había entrado (IsDeUnaLlamadaAnterior). Sigue en los dos casos; solo va a un shell ya abierto.
        // La que no lleva instante y no es ese borrado (GestorSesiones.Ejecutar sin llamada atada, que no usa ninguna
        // herramienta) se quita, como antes: estaba antes de que el reset vaciara.
        private static bool IsQueVaciaElReset(Peticion peticion, long instanteReset) =>
            !peticion.IsSinReabrir && (peticion.InstanteDeLaLlamada is not { } instante || instante <= instanteReset);

        // Lo que llega a la cola o a esperar su turno después de que un ssh_reset_shell con vaciarCola=true la vaciara (Encolar,
        // AnotarEnEsperaDeTurno) se para sin enviarse si su llamada llegó antes que ese reset. El borrado de los temporales no
        // lleva instante (no es de ninguna llamada) y sigue.
        private static bool IsDeUnaLlamadaAnterior(Peticion peticion, long instanteReset) =>
            peticion.InstanteDeLaLlamada is { } instante && instante <= instanteReset;

        // El cuerpo de SolicitarResetConLimpieza, con lo que decidió bajo _candadoProceso: la petición del bucle (y si se quedó
        // con su final), el canal ya desvinculado con la espera de su marcador, y la apertura del shell que había.
        private LimpiezaGuardados CerrarParaReset(Peticion? enCurso, bool isReservada, ShellAbierto? canal, TaskCompletionSource<int>? espera, Task<ICanalShell>? apertura, CancellationToken cancellationToken)
        {
            if (canal is not null)
            {
                CierreCanalEnum cierre = CerrarDesvinculado(canal, espera, cancellationToken);
                DepuracionInterna.Escribir($"reset: cierre del canal del shell {cierre}");
            }

            // La apertura en curso o sin recoger: su canal se cierra en cuanto el servidor responda (si ya respondió, ahora),
            // con la misma espera acotada que el del shell. Mientras no se cierre, DescribirSesionesOcupadas la cuenta.
            if (apertura is not null && !EsperarAcotado(CerrarAperturaDescartadaAsync(apertura), EsperaCierreCanalShell, cancellationToken))
                DepuracionInterna.Escribir("reset: la apertura del shell descartada sigue sin cerrarse al responder");

            if (isReservada)
            {
                _ = enCurso!.PublicarFinalReservado();
                InterrumpirTrasReset(enCurso);
            }

            // La lista, el aviso del borrado anterior y el borrado en curso, juntos: los shells de ese borrado están en lo que se
            // toma, y el cierre (BorrarGuardadosAlCerrarAsync), que toma la lista bajo el mismo candado, o ve estos shells en ella
            // o ve su borrado en curso y lo espera. El borrado se lanza en otro hilo (Task.Run): su parte síncrona llega hasta
            // abrir el canal exec y no debe correr bajo el candado.
            KeyValuePair<Guid, int>[] shells;
            Task? borrado = null;
            bool isAnteriorFallido;
            bool isAnteriorSinComprobar;
            bool isAnteriorSoloLectura;
            int? sinBorrarAnterior;
            lock (_candadoGuardados)
            {
                shells = VaciarShellsConGuardado();
                isAnteriorFallido = _isBorradoAnteriorFallido;
                isAnteriorSinComprobar = _isBorradoAnteriorSinComprobar;
                isAnteriorSoloLectura = _isBorradoAnteriorSoloLectura;
                sinBorrarAnterior = _archivosSinBorrarAnterior;
                _isBorradoAnteriorFallido = false;
                _isBorradoAnteriorSinComprobar = false;
                _isBorradoAnteriorSoloLectura = false;
                _archivosSinBorrarAnterior = null;
                if (shells.Length > 0)
                {
                    // Sin el token de la llamada: el borrado se lanza aunque el reset deje de esperarlo.
                    borrado = Task.Run(() => BorrarGuardadosAsync(shells), CancellationToken.None);
                    _borradosEnCurso = _borradosEnCurso.IsCompleted ? borrado : Task.WhenAll(_borradosEnCurso, borrado);
                }
            }

            // El reset responde cuando su borrado termina (acotado por PlazoLimpiezaGuardados): su canal exec necesita una sesión
            // y, con MaxSessions 1, lo que se pida justo después (la transferencia de la receta, una lectura, el shell nuevo) se
            // la disputaba (medido: la transferencia de la receta, rechazada). Si falla, lo dice el reset siguiente.
            if (borrado is not null && !EsperarAcotado(borrado, PlazoLimpiezaGuardados + EsperaCierreCanalShell, cancellationToken))
                DepuracionInterna.Escribir("reset: el borrado de guardarSalida sigue en curso al responder");

            return new LimpiezaGuardados(Sumar(shells), null, false) { IsAnteriorFallido = isAnteriorFallido, IsAnteriorSinComprobar = isAnteriorSinComprobar, IsAnteriorSoloLectura = isAnteriorSoloLectura, SinBorrarAnterior = sinBorrarAnterior };
        }

        // Espera síncrona a 'tarea' como mucho 'plazo', o hasta que se cancele 'cancellationToken' (sin lanzar: quien espera sigue
        // con lo suyo). true si terminó.
        private static bool EsperarAcotado(Task tarea, TimeSpan plazo, CancellationToken cancellationToken)
        {
            try
            {
                return tarea.Wait(plazo, cancellationToken);
            }
            catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
            {
                // Flujo normal: la llamada se canceló; se deja de esperar.
                DepuracionInterna.Escribir($"espera cortada al cancelarse la llamada: {ex.Message}");
                return false;
            }
        }

        // Despierta al bucle de la petición que terminó el reset (Peticion.Interrumpir). En las pruebas, tras lo que diga
        // AntesDeInterrumpirTrasResetPrueba.
        private void InterrumpirTrasReset(Peticion peticion)
        {
            if (_opciones.AntesDeInterrumpirTrasResetPrueba is { } antes)
            {
                _ = InterrumpirTrasEsperarAsync(antes, peticion);
                return;
            }

            peticion.Interrumpir();
        }

        private static async Task InterrumpirTrasEsperarAsync(Func<Task> antes, Peticion peticion)
        {
            try
            {
                await antes().ConfigureAwait(false);
            }
            finally
            {
                peticion.Interrumpir();
            }
        }

        // El cierre de la sesión, sin liberar sus secretos: quien la cierra (GestorSesiones.CerrarYLiberarAsync) espera antes lo
        // que el cierre corta y tapa lo que guarda la sesión, y los libera después. Hasta entonces el shell, sus canales y la
        // limpieza de sus archivos pueden escribir en salidas que los tapan.
        internal async ValueTask CerrarAsync()
        {
            if (Interlocked.Exchange(ref _isDispuesto, 1) != 0)
                return;

            // Desde aquí cualquier fallo de un comando o de una lectura se atribuye al cierre (IsCerrando), aunque _cierre aún no
            // esté cancelado.
            DepuracionInterna.Escribir($"destino={Destino.Clave} cierre de la sesión");
            _logger.CerrandoSesion(Destino.Clave);
            _ = _cola.Writer.TryComplete();
            // En el mismo paso que la marca: la orden que el bucle ya tomó y aún no ha empezado a enviar ve el cierre y no se envía
            // (su token). Esta parte puede ser síncrona (la cancelación ejecuta lo que la esperaba y, con el bucle ya terminado, la
            // espera del cierre del canal del shell lo es: CerrarDesvinculado); quien cierra varias sesiones lanza cada cierre en su
            // propia tarea (GestorSesiones).
            _cierre.Cancel();

            // Una escritura en el shell que el servidor no acepta (envío TCP lleno, ventana agotada, renegociación de claves sin
            // respuesta) no atiende ningún token: si el bucle sigue dentro, liberar la conexión lo saca (la escritura falla al
            // cerrarse el socket o al terminar la sesión de SSH.NET, y el comando termina como Cancelado).
            if (await Task.WhenAny(_bucle, Task.Delay(EsperaFinBucleAlCerrar)).ConfigureAwait(false) != _bucle)
            {
                _logger.BucleBloqueadoAlCerrar(Destino.Clave);
                await LiberarConexionAsync().ConfigureAwait(false);
            }

            try
            {
                await _bucle.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Flujo normal del cierre: el error del bucle queda en el log y el cierre sigue (canal, guardados, conexión).
                DepuracionInterna.Escribir($"el bucle terminó con error al cerrar: {ex.GetType().Name}: {ex.Message}");
                _logger.BucleTerminadoConError(ex, Destino.Clave);
            }

            CerrarCanalActual();
            DescartarAperturaShell();
            await BorrarGuardadosAlCerrarAsync().ConfigureAwait(false);
            BorrarLogsLocales();
            await LiberarConexionAsync().ConfigureAwait(false);
        }

        // Cerrada sin el gestor (las pruebas que la crean a mano): el cierre y, lo último, también si algo del cierre falla, sus
        // secretos a cero. Sin tapar antes lo que guardan sus peticiones (eso es del gestor): lo que se componga después con
        // ellos se tapa entero.
        public async ValueTask DisposeAsync()
        {
            try
            {
                await CerrarAsync().ConfigureAwait(false);
            }
            finally
            {
                Secretos.Liberar();
            }
        }

        // Un canal exec que estuviera conectando ya vio la sesión cerrada; tras el candado nadie crea otra conexión.
        private async Task LiberarConexionAsync()
        {
            await _candadoConexion.WaitAsync().ConfigureAwait(false);
            try
            {
                _conexion?.Dispose();
                _conexion = null;
            }
            finally
            {
                _ = _candadoConexion.Release();
            }
        }
    }
}
