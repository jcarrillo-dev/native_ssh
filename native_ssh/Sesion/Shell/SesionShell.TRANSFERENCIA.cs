using System.Runtime.ExceptionServices;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Seguridad;

namespace NativeSsh.Sesion.Shell
{
    // Una escritura pedida por una herramienta que no va por el shell (ssh_upload_file): el destino tal como se pidió (con su
    // alias, que cuenta para el modo solo lectura) y el nombre de la herramienta para el rechazo.
    public readonly record struct EscrituraPedida(DestinoSsh Destino, string Herramienta);

    // Un trozo de subida que ssh_upload_file dejó en el servidor (en el directorio de trozos de la sesión) sin colocar: por un
    // corte, un plazo o un fallo (ssh_cancel lo borra). Lo lista ssh_status; Bytes: lo que ocupaba al saberse.
    public sealed record ParcialRemoto(string Ruta, string Destino, long Bytes, DateTimeOffset Visto);

    // ssh_upload_file y ssh_download_file: sus canales usan la conexión de la sesión y el cupo de canales exec de
    // las lecturas (MaxCanalesExecSimultaneos), igual que ellas: un canal sftp o exec de una transferencia es una sesión más
    // del MaxSessions del servidor mientras está abierto y no se libera hasta que el servidor lo cierra.
    public sealed partial class SesionShell
    {
        // Lo que la apertura de un canal sftp puede tardar (cupo, conexión, apertura y arranque del subsistema): un
        // ForceCommand que no es sftp y no cierra el canal dejaría la apertura esperando sin fin al intercambio de versión.
        public static readonly TimeSpan PlazoAperturaSftp = TimeSpan.FromSeconds(30);

        // Los trozos de subida que siguen en el servidor según lo que esta sesión sabe.
        public ParcialRemoto[] ParcialesRemotos
        {
            get
            {
                ICollection<ParcialRemoto> valores = _parcialesRemotos.Values;
                ParcialRemoto[] parciales = new ParcialRemoto[valores.Count];
                valores.CopyTo(parciales, 0);
                Array.Sort(parciales, static (a, b) => string.CompareOrdinal(a.Ruta, b.Ruta));
                return parciales;
            }
        }

        public void AnotarParcialRemoto(ParcialRemoto parcial) => _parcialesRemotos[parcial.Ruta] = parcial;

        public string? DestinoDeParcial(string ruta) => _parcialesRemotos.TryGetValue(ruta, out ParcialRemoto? parcial) ? parcial.Destino : null;

        // true la primera vez por sesión: la primera subida barre los temporales viejos del servidor (no al abrir la sesión:
        // eso lo hacen también las lecturas y los destinos de solo lectura, donde borrar sería escribir).
        public bool TryMarcarParcialesBarridos() => Interlocked.Exchange(ref _isParcialesBarridos, 1) == 0;

        public void OlvidarParcialRemoto(string ruta) => _parcialesRemotos.TryRemove(ruta, out _);

        // true si la conexión vigente ya dijo que no tiene sftp (la transferencia va directamente por la vía exec).
        public bool IsSinSftpConocido
        {
            get
            {
                IConexionSsh? sinSftp = Volatile.Read(ref _conexionSinSftp);
                return sinSftp is not null && ReferenceEquals(sinSftp, _conexion) && sinSftp.IsConectada;
            }
        }

        // Canal exec con los bytes conectados a flujos (IConexionSsh.EjecutarExecConFlujoAsync). Con 'entrada', el comando la
        // recibe por su entrada estándar (ConstructorComandoExec con isConEntrada). Con la cancelación o el plazo se vuelve sin
        // esperar al canal, cuyo lector de stdout puede seguir escribiendo en 'salida' (lo retenido al cerrarse el canal, o el
        // bloque que ya había dado por bueno): escribe en un envoltorio (SalidaSoltable) que se suelta antes de volver, así que
        // nada llega a 'salida' cuando quien la pidió ya puede soltarla (cerrar el archivo, devolver el búfer al pool).
        public async Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string script, Stream? entrada, Stream? salida, Action<long> alAvanzar, TimeSpan timeout, EscrituraPedida? escritura, CancellationToken cancellationToken)
        {
            string nonce = ConstructorComandoExec.CrearNonce();
            DepuracionInterna.Escribir($"destino={Destino.Clave} timeout={timeout} nonce={nonce} directorio={_directorioTrabajo ?? "-"} conEntrada={entrada is not null} conSalida={salida is not null} escritura={escritura is not null} script={ParametroTraza.Acotar(script)}");
            string comando = ConstructorComandoExec.Construir(script, _directorioTrabajo, timeout, nonce, _pathLogin, isConEntrada: entrada is not null);
            SalidaSoltable? soltable = salida is null ? null : new SalidaSoltable(salida);
            try
            {
                // Sin el stderr en la traza: estos canales llevan el contenido de los archivos (subidas y bajadas por trozos).
                return await EjecutarCanalExecAsync(comando, nonce, timeout, escritura, isErroresEnTraza: false, (conexion, confirmar, token) => conexion.EjecutarExecConFlujoAsync(comando, entrada, soltable, MaxBytesErroresFlujo, alAvanzar, confirmar, token), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                soltable?.Soltar();
            }
        }

        private const int MaxBytesErroresFlujo = 16 * 1024;

        // Abre un canal sftp (con su plaza del cupo), ejecuta 'operacion' con él en un hilo propio y lo cierra. Cancelar el
        // token libera el canal, lo que corta la operación en curso; la plaza del cupo se suelta cuando el servidor confirma el
        // cierre. Lanza SubsistemaRechazadoException si el servidor no tiene sftp (y lo recuerda para esta conexión: ver
        // IsSinSftpConocido) y CanalRechazadoException si rechaza el canal (MaxSessions): quien reparte trozos entre varios
        // canales sigue con menos. Con 'escritura', comprueba antes el modo solo lectura con la dirección de la conexión.
        // isSoloConPlazaLibre (los canales de más de una transferencia): sin plaza libre en el cupo en ese momento no espera,
        // lanza CanalRechazadoException y quien reparte sigue con los canales que ya tiene; esperar la plaza ocupada por
        // otra transferencia o por lecturas haría fallar la transferencia al vencer el plazo de apertura.
        // comprobacionEnCurso: la comprobación de la conexión que la operación hace dentro (ExigirEscrituraVigenteAsync) y que
        // está en curso o fue la última, con su fallo como resultado (null si no falló); si la espera de la operación sale por la cancelación, se espera a ella (atiende el mismo
        // token, así que termina enseguida) y, si falló de verdad la conexión (IsFalloRealDeLaConexion), sale ese fallo y no la
        // cancelación: el rechazo ya decidido dentro llegaba tarde a la espera, que daba «se cerró» con un ssh_disconnect a la
        // vez. Sin esperar a la operación (puede seguir en el servidor hasta que se suelte el canal).
        public async Task<T> UsarSftpAsync<T>(EscrituraPedida? escritura, Func<ICanalSftp, T> operacion, CancellationToken cancellationToken, bool isSoloConPlazaLibre = false, Func<Task<Exception?>?>? comprobacionEnCurso = null)
        {
            DepuracionInterna.Escribir($"destino={Destino.Clave} escritura={escritura?.Herramienta ?? "-"} isSoloConPlazaLibre={isSoloConPlazaLibre} activos={_canalesExecActivos}");
            if (IsCerrando)
                throw new NativeSshException(MensajeCerrada);

            using CancellationTokenSource enlazado = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cierre.Token);
            CancellationToken token = enlazado.Token;
            bool isCupoTomado = false;
            bool isCanalContado = false;
            ICanalSftp? canal = null;
            Task<ICanalSftp>? apertura = null;
            // La espera de la apertura: si terminó sin cancelarse, quien la pidió recibió su resultado (el canal o su fallo).
            Task<ICanalSftp>? espera = null;
            Task<T>? trabajo = null;
            CierreUnico? cierre = null;
            try
            {
                using (CancellationTokenSource plazo = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    plazo.CancelAfter(PlazoAperturaSftp);
                    try
                    {
                        if (isSoloConPlazaLibre)
                            isCupoTomado = _cupoExec.Wait(0, CancellationToken.None) ? true : throw new CanalRechazadoException($"Sin plaza libre en el cupo de {MaxCanalesExecSimultaneos} canales de {Destino.Clave}.");
                        else
                        {
                            await _cupoExec.WaitAsync(plazo.Token).ConfigureAwait(false);
                            isCupoTomado = true;
                            AlTomarCupoExecPrueba?.Invoke();
                            // Como en EjecutarCanalExecAsync: el sitio pudo llegar a la vez que la cancelación.
                            plazo.Token.ThrowIfCancellationRequested();
                        }

                        IConexionSsh conexion = await ObtenerConexionAsync(plazo.Token).ConfigureAwait(false);
                        ExigirServidorNoWindows(conexion);
                        if (escritura is { } pedida)
                            await ExigirConexionEscribibleAsync(conexion, pedida, plazo.Token).ConfigureAwait(false);

                        _ = Interlocked.Increment(ref _canalesExecActivos);
                        isCanalContado = true;
                        // Sus reintentos (AperturaCanal) atienden la cancelación de quien la pide: el token, tomado antes, porque la
                        // fuente se libera al salir de este bloque y la apertura puede seguir después.
                        CancellationToken tokenApertura = plazo.Token;
                        apertura = Task.Factory.StartNew(() => conexion.AbrirSftp(tokenApertura), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                        try
                        {
                            espera = apertura.WaitAsync(plazo.Token);
                            canal = await espera.ConfigureAwait(false);
                        }
                        catch (SubsistemaRechazadoException ex)
                        {
                            // Se recuerda que esta conexión no tiene sftp (IsSinSftpConocido) y se relanza: quien llama sigue sin él.
                            DepuracionInterna.Escribir($"sin subsistema sftp: {ex.GetType().Name}: {ex.Message}");
                            Volatile.Write(ref _conexionSinSftp, conexion);
                            throw;
                        }
                    }
                    catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
                    {
                        DepuracionInterna.Escribir($"plazo de apertura del canal sftp agotado ({PlazoAperturaSftp}, cupo={isCupoTomado}): {ex.GetType().Name}: {ex.Message}");
                        throw new NativeSshException($"No se pudo abrir un canal sftp con {Destino.Clave} en {PlazoAperturaSftp.TotalSeconds:0} s (cupo de canales ocupado, conexión lenta o un servidor que acepta el subsistema sin responder al protocolo sftp, p. ej. por un ForceCommand).");
                    }
                }

                // La operación es síncrona y no atiende el token: cancelar libera el canal (lo que la despierta: externo/SSH.NET,
                // "Wake the operations waiting on a subsystem channel when it is disconnected") y la espera de aquí sí atiende
                // el token, así que quien cancela no depende de que la operación termine; el canal y su plaza se sueltan
                // cuando la operación ha terminado y el canal está cerrado (CerrarSftpAsync).
                ICanalSftp abierto = canal;
                cierre = new CierreUnico(abierto.Dispose);
                trabajo = Task.Factory.StartNew(() => operacion(abierto), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                using (token.Register(static c => _ = ((CierreUnico)c!).CerrarAsync(), cierre))
                {
                    try
                    {
                        return await trabajo.WaitAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (comprobacionEnCurso?.Invoke() is { } comprobacion)
                    {
                        if (await comprobacion.ConfigureAwait(false) is { } falloReal && IsFalloRealDeLaConexion(falloReal))
                            ExceptionDispatchInfo.Throw(falloReal);
                        throw;
                    }
                }
            }
            // El cierre de la sesión. Quien llama pasa un token que también lleva el de su cierre (sesion.TokenCierre), pero al
            // cancelarse _cierre no se cancelan los dos a la vez: corre un registro tras otro, y se midió que el de 'enlazado'
            // (creado aquí, después) cancela 'token' antes de que se cancele 'cancellationToken', y la espera de arriba termina
            // en ese hueco.
            // Sin este 'catch' el trabajador terminaba cancelado sin excepción, TransferirTrozosAsync aún no veía su token
            // cancelado y el error decía que el servidor rechazó todos los canales (MaxSessions) tras un ssh_disconnect (medido
            // por sftp con sshd real, quitándolo).
            catch (Exception ex) when (token.IsCancellationRequested && !cancellationToken.IsCancellationRequested && IsCerrando && !IsFalloRealDeLaConexion(ex))
            {
                DepuracionInterna.Escribir($"la sesión se cerró durante la transferencia sftp: {ex.GetType().Name}: {ex.Message}");
                throw new NativeSshException(MensajeCerradaDuranteLaTransferencia);
            }
            catch (ErrorSftpException ex) when (cancellationToken.IsCancellationRequested)
            {
                // Cancelar libera el canal y la operación falla con «Channel was closed»: es la cancelación, no un error de sftp.
                DepuracionInterna.Escribir($"error de sftp por la cancelación: {ex.GetType().Name}: {ex.Message}");
                throw new OperationCanceledException(cancellationToken);
            }
            finally
            {
                AntesDeSoltarAperturaSftpPrueba?.Invoke(apertura);
                if (canal is not null)
                    _ = CerrarSftpAsync(cierre ?? new CierreUnico(canal.Dispose), trabajo, isCupoTomado, isCanalContado);
                // Una apertura cuyo resultado no llegó a quien la pidió (su espera se canceló), haya terminado ya o no: su canal se
                // cierra y su fallo se registra, y la plaza se suelta después. Mirar solo si aún no había terminado dejaba, cuando
                // terminaba entre la cancelación y este punto, el canal abierto en el servidor sin cerrarlo nunca y su plaza suelta:
                // con MaxSessions 1, todo lo de después rechazado hasta ssh_disconnect, con un diagnóstico que no lo contaba
                // (medido por el AOT, con un sftp-server que tarda 80 ms en arrancar y ssh_cancel en ese instante).
                else if (apertura is not null && espera is not { IsCompleted: true, IsCanceled: false })
                    _ = CerrarSftpAlAbrirseAsync(apertura);
                else
                    LiberarCanalExec(isCupoTomado, isCanalContado);
            }
        }

        // Solo para pruebas: se llama al empezar el 'finally' de UsarSftpAsync con la apertura del canal (null si no llegó a
        // pedirse), para terminarla ahí (lo que en producción solo coincide por una carrera).
        internal Action<Task<ICanalSftp>?>? AntesDeSoltarAperturaSftpPrueba { get; set; }

        // Cierra el canal (una sola vez, aunque la cancelación lo pida a la vez: CierreUnico; espera el CLOSE del servidor),
        // espera SIEMPRE a que termine la operación que lo usaba (liberar el canal la despierta; su fallo se observa aquí),
        // aunque el cierre haya fallado, y solo después suelta su plaza del cupo.
        private async Task CerrarSftpAsync(CierreUnico cierre, Task? trabajo, bool isCupoTomado, bool isCanalContado)
        {
            try
            {
                await cierre.CerrarAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Flujo normal: el cierre del canal falló; se sigue para esperar la operación y soltar la plaza (queda en el log).
                DepuracionInterna.Escribir($"error al cerrar el canal sftp: {ex.GetType().Name}: {ex.Message}");
                _logger.CanalExecCerradoTrasAbandonarlo(ex, Destino.Clave);
            }

            try
            {
                if (trabajo is not null)
                {
                    await trabajo.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    // Su fallo ya lo vio quien esperaba la operación, salvo si se canceló antes: aquí solo se registra.
                    if (trabajo.Exception is { } fallo)
                        DepuracionInterna.Escribir($"la operación sftp terminó con error tras cerrar el canal: {fallo.InnerException?.GetType().Name}: {fallo.InnerException?.Message}");
                }
            }
            finally
            {
                LiberarCanalExec(isCupoTomado, isCanalContado);
            }
        }

        // Una apertura cuyo resultado no llegó a quien la pidió (su espera se canceló o venció su plazo): si abre el canal, se
        // cierra; si falla, se registra; la plaza sigue ocupada hasta entonces.
        private async Task CerrarSftpAlAbrirseAsync(Task<ICanalSftp> apertura)
        {
            ICanalSftp? canal = null;
            try
            {
                canal = await apertura.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Flujo normal: la apertura que nadie recogió terminó fallando; no hay canal que cerrar (queda en el log).
                DepuracionInterna.Escribir($"la apertura sftp que nadie recogió falló: {ex.GetType().Name}: {ex.Message}");
                _logger.CanalExecCerradoTrasAbandonarlo(ex, Destino.Clave);
            }

            if (canal is not null)
                await CerrarSftpAsync(new CierreUnico(canal.Dispose), trabajo: null, isCupoTomado: true, isCanalContado: true).ConfigureAwait(false);
            else
                LiberarCanalExec(isCupoTomado: true, isCanalContado: true);
        }

        // Antes de cada trozo de una subida por sftp, como hace cada canal exec: ssh_set_readonly pudo llegar con el canal ya
        // abierto. Sin modo solo lectura no cuesta nada.
        public async Task ExigirEscrituraVigenteAsync(EscrituraPedida? escritura, CancellationToken token)
        {
            if (escritura is { } pedida && _opciones.HasSoloLectura)
                await ExigirConexionEscribibleAsync(await ObtenerConexionAsync(token).ConfigureAwait(false), pedida, token).ConfigureAwait(false);
        }

        // La escritura solo se hace si la conexión no va a un destino de solo lectura (la herramienta ya lo comprobó, pero la
        // conexión pudo abrirse después, con el nombre resolviendo a otra máquina, o ssh_set_readonly pudo llegar después):
        // las dos listas, la configurada y la activada en esta sesión, como el shell antes de enviar una escritura.
        private async Task ExigirConexionEscribibleAsync(IConexionSsh conexion, EscrituraPedida escritura, CancellationToken token)
        {
            if (!_opciones.HasSoloLectura)
                return;

            if (await DestinosSoloLectura.RechazoAsync(_opciones, escritura.Destino, new ExtremoConectado(conexion.DireccionRemota), escritura.Herramienta, ComprobacionEnum.AntesDeEnviar, token).ConfigureAwait(false) is { } rechazo)
                throw new NativeSshException(rechazo.Mensaje, new ConexionSoloLecturaException(rechazo.IsSinComprobar));
        }
    }
}
