using System.Security.Cryptography;
using Renci.SshNet;
using Renci.SshNet.Common;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;

namespace NativeSsh.Ssh
{
    // Canal exec con SshCommand de SSH.NET 2026.0.2-prerelease (el fork de externo/SSH.NET; CreateCommand + ExecuteAsync):
    // - ExecuteAsync abre el canal de forma síncrona (Open espera la confirmación y el semáforo de MaxSessions; el
    //   semáforo atiende el token de ExecuteAsync, que aquí no se usa, y ambas esperan como mucho ConnectionInfo.Timeout,
    //   que tras conectar es infinito: ConexionSshNet quita ConnectionInfo.Timeout para que SSH.NET no dé por
    //   fallida una apertura que el servidor confirmará después, lo que dejaba el canal abierto en el servidor sin que
    //   nadie lo cerrara): se invoca en el pool (Task.Factory.StartNew) y se espera después la tarea que devuelve. Si el
    //   token se cancela durante la apertura, esta tarea espera a que termine (confirmación, rechazo o caída de la
    //   conexión) y cierra el canal: solo acaba con el canal cerrado (contrato de IConexionSsh), y SesionShell falla la
    //   operación al momento sin liberar su cupo hasta entonces. Si se abre tarde, el comando llega a arrancar y lo acota
    //   su plazo remoto.
    // - OutputStream y ExtendedOutputStream son PipeStream sin límite: SSH.NET encola todo lo que llega aunque nadie
    //   lea. Se leen a la vez (lectura bloqueante, un hilo dedicado por flujo) contando los bytes de ambos; al superar
    //   el tope se aborta en lugar de seguir acumulando.
    // - stdout se recorta hasta la marca de inicio del programa (FiltroMarcaInicio) según llega, antes de guardarlo, de
    //   copiarlo al flujo de salida y de contarlo contra el tope: lo de delante es del shell de login (un 'echo' del perfil)
    //   y no llega ni al archivo de una bajada. Sin la marca, stdout se descarta entero (el resultado lo dice con
    //   IsMarcaSalida=false y SesionShell decide con la marca de stderr).
    // - Abortar (tope, plazo local, token del llamante o cierre de la sesión) no envía señales: se deja de leer y se
    //   cierra el canal con SshCommand.Dispose (EOF si procede y CLOSE, bajo el candado del canal), que también cierra
    //   los flujos y despierta a los lectores. Ese Dispose vuelve cuando llega el CLOSE del servidor (ChannelCloseTimeout
    //   infinito, ConexionSshNet), que OpenSSH no envía hasta que termina el proceso de la sesión: hasta N+2 s con el plazo
    //   remoto de N s si el proceso no escribe (uno que escribe muere enseguida por SIGPIPE). Se hace en un hilo propio
    //   para no retener un hilo del pool, y la tarea de esta operación no termina hasta entonces, así que el cupo del
    //   canal en SesionShell sigue ocupado mientras el servidor mantiene su sesión.
    //   Hasta entonces una lectura abortada retiene 3 hilos dedicados: el del Dispose y los dos lectores, que siguen en
    //   PipeStream.Read porque SshCommand.Dispose no cierra los flujos hasta después de cerrar el canal. Se acepta: el
    //   cupo lo limita a 3 × MaxCanalesExecSimultaneos (12) y son hilos bloqueados, sin trabajo. Liberar antes los
    //   lectores exigiría cerrar los flujos antes que el canal, y el hilo de mensajes de SSH.NET escribiría en un
    //   PipeStream ya liberado (ObjectDisposedException por cada paquete de datos que llegara hasta el CLOSE).
    //   SshCommand.CancelAsync enviaba antes una petición 'signal', y SSH.NET 2026.0.0 podía sacarla después del CLOSE
    //   (Channel.Close envía CHANNEL_CLOSE antes de marcar IsOpen=false y SendMessage comprobaba IsOpen sin candado): si
    //   el servidor ya había cerrado su lado, OpenSSH corta la conexión entera al llegar la señal ("server_input_channel_req:
    //   unknown channel N"). Corregido en externo/SSH.NET ("Do not send channel messages after SSH_MSG_CHANNEL_CLOSE"),
    //   pero la señal sigue sin enviarse porque no sirve de barrera (ver más abajo).
    //   El Dispose nunca va en el callback del token: Close espera el CLOSE del servidor (hasta el plazo remoto) y el
    //   callback corre en el hilo de quien cancela, que quedaría bloqueado todo ese tiempo.
    // - Tras nuestro CLOSE, SSH.NET solo puede enviar por este canal un WINDOW_ADJUST (al recibir datos; con la ventana
    //   local de 2 GiB de SSH.NET no llega a ocurrir) o un CHANNEL_FAILURE (respuesta a una petición con want_reply), y
    //   OpenSSH 10.5 los descarta con un aviso en su log si el canal ya no existe. Los mensajes que sí cortan la
    //   conexión (DATA, EOF, CLOSE y peticiones) no pueden seguir al CLOSE: un canal exec no escribe en stdin, el EOF
    //   solo sale dentro de Close (antes del CLOSE), el CLOSE una sola vez y la única petición es el exec al abrir.
    // - Cerrar el canal no termina un proceso que no escribe (uno que escriba recibe SIGPIPE), y la señal tampoco servía
    //   de barrera (comprobado con OpenSSH 10.5): sin ForceCommand, OpenSSH la aplica con killpg al grupo de procesos de
    //   la sesión (el del shell de login que ejecuta el comando) y con ForceCommand la rechaza ("refusing to send
    //   signal"). Aplicada, tampoco llega al script si está en otro grupo, que es lo habitual: 'timeout' se pone en el
    //   suyo con setpgid (salvo que sea el líder de la sesión, si el shell de login hace exec del comando) y el watchdog
    //   lo ejecuta como trabajo en otro grupo (set -m). La barrera real es el plazo remoto del propio script ('timeout
    //   -k' o el watchdog, ConstructorComandoExec): tras abortar, el proceso remoto vive hasta ese plazo.
    // - Con el token de ExecuteAsync SSH.NET llamaría a CancelAsync (señal y espera síncrona de 500 ms): no se usa.
    // - Si el servidor rechaza abrir el canal (MaxSessions de sshd), Open lanza SshChannelOpenRejectedException
    //   (externo/SSH.NET) con la conexión intacta: se reintenta unas pocas veces con otro comando (AperturaCanal: OpenSSH
    //   puede no haber liberado aún la sesión del canal que acabamos de cerrar) y, si las rechaza todas, se lanza
    //   CanalRechazadoException y SesionShell lo explica con lo que sabe de las sesiones ocupadas. Si rechaza la petición exec,
    //   SshExecRequestRejectedException al momento.
    internal static class CanalExecSshNet
    {
        private const int TamanoBloque = 16 * 1024;

        public static async Task<ResultadoCanalExec> EjecutarAsync(SshClient cliente, string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
        {
            DepuracionInterna.Escribir($"longitudComando={comando.Length} maxBytesSalida={maxBytesSalida}");
            SshCommand? orden = null;
            try
            {
                Task ejecucion;
                try
                {
                    (orden, ejecucion) = await Task.Factory.StartNew(() => AperturaCanal.Abrir(() => Lanzar(cliente, comando), cancellationToken), cancellationToken, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).ConfigureAwait(false);
                }
                catch (SshExecRequestRejectedException ex)
                {
                    // El canal se abrió, pero el servidor no aceptó ejecutar el comando (externo/SSH.NET lo dice al momento).
                    DepuracionInterna.Escribir($"el servidor rechazó la petición exec: {ex.GetType().Name}: {ex.Message}");
                    throw new PeticionExecRechazadaException("El servidor rechazó la petición exec.", ex);
                }
                catch (SshChannelOpenRejectedException ex) when (IsConectado(cliente))
                {
                    DepuracionInterna.Escribir($"el servidor rechazó abrir el canal exec (con la conexión viva): {ex.GetType().Name}: {ex.Message}");
                    throw new CanalRechazadoException("El servidor rechazó abrir el canal exec.", ex);
                }

                // ExecuteAsync vuelve cuando el servidor ha confirmado la apertura del canal y respondido a la petición exec.
                alConfirmarseApertura();
                return await LeerAsync(orden, ejecucion, maxBytesSalida, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (TextoServidorSshNet.Traducida(ex) is { } traducida)
            {
                // La conexión la cerró el servidor con una descripción: sale con ella tal como llegó (TextoServidorSshNet).
                DepuracionInterna.Escribir($"canal exec fallido con texto del servidor: {ex.GetType().Name}: {ex.Message}");
                throw traducida;
            }
            finally
            {
                orden?.Dispose();
            }
        }

        // Crea el comando y lo lanza: abre el canal y envía la petición exec. Si falla, lo libera: el de una apertura rechazada
        // ya no sirve para otra (SshCommand se queda con su operación a medias) y AperturaCanal reintenta con uno nuevo.
        private static (SshCommand Orden, Task Ejecucion) Lanzar(SshClient cliente, string comando)
        {
            SshCommand orden = cliente.CreateCommand(comando);
            try
            {
                return (orden, orden.ExecuteAsync(CancellationToken.None));
            }
            catch
            {
                orden.Dispose();
                throw;
            }
        }

        private static async Task<ResultadoCanalExec> LeerAsync(SshCommand orden, Task ejecucion, int maxBytesSalida, CancellationToken cancellationToken)
        {
            ControlLectura control = new(maxBytesSalida);
            Task<LecturaFlujo> salida = Task.Factory.StartNew(() => Leer(orden.OutputStream, control, isSalida: true), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task<LecturaFlujo> errores = Task.Factory.StartNew(() => Leer(orden.ExtendedOutputStream, control, isSalida: false), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task lecturas = Task.WhenAll(salida, errores);
            // Lo leído solo sale de aquí en el resultado: si no se entrega (el tope, la cancelación, un fallo del canal), se pone a
            // cero. Antes se abandonaba al recolector, con hasta el tope de bytes de lo que el comando escribió.
            bool isEntregado = false;
            bool isLecturasEsperadas = false;
            try
            {
                using (cancellationToken.Register(static estado => ((ControlLectura)estado!).Abortar(), control))
                    _ = await Task.WhenAny(lecturas, control.Aborto).ConfigureAwait(false);

                if (control.IsAbortado)
                {
                    await Task.Factory.StartNew(orden.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
                    try
                    {
                        await ejecucion.ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException ex)
                    {
                        // Flujo normal: SshCommand.Dispose la deja fallida con ObjectDisposedException si no había terminado.
                        DepuracionInterna.Escribir($"canal abortado ({MotivoAborto(control)}) sin terminar el comando: {ex.GetType().Name}: {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        // Terminó con otro fallo antes del Dispose (la conexión cayó: SshConnectionException, o un error del canal)
                        // mientras se abortaba: el resultado ya lo decide el aborto (tope, plazo, token o cierre); la caída la ve
                        // la conexión (ConexionSshNet) en la siguiente operación. Se registra para no perderla.
                        DepuracionInterna.Escribir($"canal abortado ({MotivoAborto(control)}) y el comando terminó con otro fallo: {ex.GetType().Name}: {ex.Message}");
                    }
                }
                else
                    // Los lectores solo terminan sin abortar cuando SSH.NET da el comando por terminado: propaga sus errores
                    // (por ejemplo, la caída de la conexión).
                    await ejecucion.ConfigureAwait(false);

                await lecturas.ConfigureAwait(false);
                isLecturasEsperadas = true;
                cancellationToken.ThrowIfCancellationRequested();
                LecturaFlujo leidaSalida = await salida.ConfigureAwait(false);
                FlujoBorrable bytesErrores = (await errores.ConfigureAwait(false)).Bytes;
                if (control.HasExcedido)
                    return new ResultadoCanalExec(null, null, ReadOnlyMemory<byte>.Empty, ReadOnlyMemory<byte>.Empty, true, leidaSalida.IsMarcaVista);

                // La línea de fin del programa (y lo que viniera detrás) sale de Salida a Fin.
                ReadOnlyMemory<byte> todo = leidaSalida.Bytes.Escrito;
                int fin = leidaSalida.Nonce is null ? -1 : ConstructorComandoExec.BuscarFin(todo.Span, leidaSalida.Nonce);
                ResultadoCanalExec resultado = new(orden.ExitStatus, orden.ExitSignal, fin < 0 ? todo : todo[..fin], bytesErrores.Escrito, false, leidaSalida.IsMarcaVista)
                {
                    IsMarcaErroresDelante = leidaSalida.IsErroresDelante,
                    NonceInicio = leidaSalida.Nonce,
                    Fin = fin < 0 ? ReadOnlyMemory<byte>.Empty : todo[fin..],
                    Recortado = leidaSalida.Recortado,
                    Buferes = [leidaSalida.Recortado],
                    Flujos = [leidaSalida.Bytes, bytesErrores]
                };
                isEntregado = true;
                return resultado;
            }
            finally
            {
                if (!isEntregado)
                {
                    // Los lectores que no se llegaron a esperar (el comando terminó con un fallo, p. ej. la conexión cayó): si fallan,
                    // su fallo se observa (TareasAbandonadas, EventId 17). El WhenAll observa a los de dentro, pero no a sí mismo.
                    if (!isLecturasEsperadas)
                        TareasAbandonadas.Observar(lecturas, "las lecturas de un canal exec que no se entregó", null);
                    BorrarAlTerminar(salida);
                    BorrarAlTerminar(errores);
                }
            }
        }

        // Lo que leyó un lector cuyo resultado no se entrega, a cero en cuanto el lector termine (si aún lee, cuando el cierre del
        // comando lo despierte).
        private static void BorrarAlTerminar(Task<LecturaFlujo> lectura) =>
            _ = lectura.ContinueWith(static terminada => terminada.Result.Borrar(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        private static void BorrarAlTerminar(Task<FlujoBorrable> lectura) =>
            _ = lectura.ContinueWith(static terminada => terminada.Result.Borrar(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        private static void BorrarAlTerminar(Task<Recepcion> recepcion) =>
            _ = recepcion.ContinueWith(static terminada => terminada.Result.Borrar(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        // Lo que leyó un lector de EjecutarAsync: los bytes (desde la marca de inicio, si era stdout) y lo que vio el filtro.
        private sealed record LecturaFlujo(FlujoBorrable Bytes, bool IsMarcaVista, bool IsErroresDelante, string? Nonce, byte[] Recortado)
        {
            public void Borrar()
            {
                Bytes.Borrar();
                CryptographicOperations.ZeroMemory(Recortado);
            }
        }

        // Canal exec con los bytes conectados a flujos (IConexionSsh.EjecutarExecConFlujoAsync): la apertura, el aborto y el
        // cierre son los de EjecutarAsync. 'entrada' se copia a la entrada del comando y se cierra (EOF); stdout se copia
        // entero a 'salida' (o se descarta); de stderr se conservan los primeros 'maxBytesErrores'. Los tres a la vez, cada uno
        // en su hilo dedicado: un comando que deja de leer su entrada mientras escribe no bloquea a nadie. Si el comando
        // termina sin leer toda la entrada (p. ej. falla y sale), el envío falla: no es un error de la operación, que da el
        // código del comando; solo con código 0 y la entrada sin enviar entera se lanza. Un fallo al escribir en 'salida' (el
        // archivo local o el tope de la transferencia) aborta el canal y se lanza tal cual.
        public static async Task<ResultadoCanalExec> EjecutarConFlujoAsync(SshClient cliente, string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
        {
            DepuracionInterna.Escribir($"longitudComando={comando.Length} conEntrada={entrada is not null} conSalida={salida is not null} maxBytesErrores={maxBytesErrores}");
            SshCommand? orden = null;
            try
            {
                Task ejecucion;
                try
                {
                    (orden, ejecucion) = await Task.Factory.StartNew(() => AperturaCanal.Abrir(() => Lanzar(cliente, comando), cancellationToken), cancellationToken, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).ConfigureAwait(false);
                }
                catch (SshExecRequestRejectedException ex)
                {
                    DepuracionInterna.Escribir($"el servidor rechazó la petición exec: {ex.GetType().Name}: {ex.Message}");
                    throw new PeticionExecRechazadaException("El servidor rechazó la petición exec.", ex);
                }
                catch (SshChannelOpenRejectedException ex) when (IsConectado(cliente))
                {
                    DepuracionInterna.Escribir($"el servidor rechazó abrir el canal exec (con la conexión viva): {ex.GetType().Name}: {ex.Message}");
                    throw new CanalRechazadoException("El servidor rechazó abrir el canal exec.", ex);
                }

                alConfirmarseApertura();
                return await CopiarAsync(orden, ejecucion, entrada, salida, maxBytesErrores, alAvanzar, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (TextoServidorSshNet.Traducida(ex) is { } traducida)
            {
                // Como en EjecutarAsync.
                DepuracionInterna.Escribir($"canal exec con flujo fallido con texto del servidor: {ex.GetType().Name}: {ex.Message}");
                throw traducida;
            }
            finally
            {
                orden?.Dispose();
            }
        }

        private static async Task<ResultadoCanalExec> CopiarAsync(SshCommand orden, Task ejecucion, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, CancellationToken cancellationToken)
        {
            ControlLectura control = new(int.MaxValue);
            Task<Exception?> envio = entrada is null
                ? Task.FromResult<Exception?>(null)
                : Task.Factory.StartNew(() => Enviar(orden, entrada, alAvanzar), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task<Recepcion> recepcion = Task.Factory.StartNew(() => Recibir(orden.OutputStream, salida, entrada is null ? alAvanzar : null, control), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task<FlujoBorrable> errores = Task.Factory.StartNew(() => LeerAcotado(orden.ExtendedOutputStream, maxBytesErrores), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Task todas = Task.WhenAll(envio, recepcion, errores);
            EnCopiaPrueba.Value?.Invoke(EtapaCopiaEnum.LectoresArrancados, recepcion);
            // Como en LeerAsync: lo que no sale en el resultado (o en la excepción que lo lleva) se pone a cero.
            bool isEntregado = false;
            bool isCopiasEsperadas = false;
            try
            {
                using (cancellationToken.Register(static estado => ((ControlLectura)estado!).Abortar(), control))
                    _ = await Task.WhenAny(todas, control.Aborto).ConfigureAwait(false);

                if (control.IsAbortado)
                {
                    await Task.Factory.StartNew(orden.Dispose, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
                    try
                    {
                        await ejecucion.ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException ex)
                    {
                        // Flujo normal: SshCommand.Dispose la deja fallida con ObjectDisposedException si no había terminado.
                        DepuracionInterna.Escribir($"canal abortado ({MotivoAborto(control)}) sin terminar el comando: {ex.GetType().Name}: {ex.Message}");
                    }
                    catch (Exception ex)
                    {
                        // Terminó con otro fallo antes del Dispose (la conexión cayó: SshConnectionException, o un error del canal)
                        // mientras se abortaba: el resultado ya lo decide el aborto (tope, plazo, token o cierre); la caída la ve
                        // la conexión (ConexionSshNet) en la siguiente operación. Se registra para no perderla.
                        DepuracionInterna.Escribir($"canal abortado ({MotivoAborto(control)}) y el comando terminó con otro fallo: {ex.GetType().Name}: {ex.Message}");
                    }
                }
                else
                    await ejecucion.ConfigureAwait(false);

                await todas.ConfigureAwait(false);
                isCopiasEsperadas = true;
                cancellationToken.ThrowIfCancellationRequested();
                Recepcion recibido = await recepcion.ConfigureAwait(false);
                if (recibido.Error is not null)
                    throw recibido.Error;

                FlujoBorrable bytesErrores = await errores.ConfigureAwait(false);
                Exception? errorEnvio = await envio.ConfigureAwait(false);
                ResultadoCanalExec resultado = new(orden.ExitStatus, orden.ExitSignal, ReadOnlyMemory<byte>.Empty, bytesErrores.Escrito, false, recibido.IsMarcaVista)
                {
                    IsMarcaErroresDelante = recibido.IsErroresDelante,
                    IsMarcaErroresEnFlujo = recibido.IsErroresEnFlujo,
                    Recortado = recibido.Recortado ?? ReadOnlyMemory<byte>.Empty,
                    NonceInicio = recibido.Nonce,
                    Fin = recibido.Fin,
                    BytesFlujo = recibido.Recibidos,
                    Buferes = [recibido.Fin, recibido.Recortado ?? []],
                    Flujos = [bytesErrores]
                };
                isEntregado = true;
                return errorEnvio is not null && orden.ExitStatus == 0
                    ? throw new EntradaSinLeerException("El comando terminó con código 0 sin leer toda la entrada.", resultado, TextoServidorSshNet.Traducida(errorEnvio) ?? errorEnvio)
                    : resultado;
            }
            finally
            {
                if (!isEntregado)
                {
                    // Como en LeerAsync: el envío y los lectores que no se llegaron a esperar quedan observados.
                    if (!isCopiasEsperadas)
                        TareasAbandonadas.Observar(todas, "el envío y las lecturas de un canal exec que no se entregó", null);
                    BorrarAlTerminar(recepcion);
                    BorrarAlTerminar(errores);
                }
            }
        }

        // Copia la entrada al comando y la cierra (EOF). Devuelve el fallo del envío, si lo hubo (el comando dejó de leer).
        private static Exception? Enviar(SshCommand orden, Stream entrada, Action<long> alAvanzar)
        {
            try
            {
                using Stream remota = orden.CreateInputStream();
                CopiarEntrada(entrada, remota, alAvanzar);
                return null;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or SshException)
            {
                // Flujo normal: el comando dejó de leer su entrada (terminó o cerró el canal); quien llama decide con su código.
                DepuracionInterna.Escribir($"el envío de la entrada se cortó: {ex.GetType().Name}: {ex.Message}");
                return ex;
            }
        }

        // Copia 'entrada' entera a 'remota' por un bloque fijado que vuelve a cero a su pool, como en Leer: tuvo lo que se envía
        // (un trozo de una subida).
        internal static void CopiarEntrada(Stream entrada, Stream remota, Action<long> alAvanzar)
        {
            byte[] bloque = PoolFijado.Alquilar(TamanoBloque);
            try
            {
                long enviados = 0;
                int leidos;
                while ((leidos = entrada.Read(bloque, 0, TamanoBloque)) > 0)
                {
                    remota.Write(bloque, 0, leidos);
                    enviados += leidos;
                    alAvanzar(enviados);
                }
            }
            finally
            {
                PoolFijado.Devolver(bloque);
            }
        }

        private sealed record Recepcion(Exception? Error, bool IsMarcaVista, bool IsErroresDelante, string? Nonce, byte[] Fin, bool IsErroresEnFlujo = false, byte[]? Recortado = null, long Recibidos = 0)
        {
            public void Borrar()
            {
                CryptographicOperations.ZeroMemory(Fin);
                if (Recortado is not null)
                    CryptographicOperations.ZeroMemory(Recortado);
            }
        }

        // Los dos puntos de la copia de stdout a 'salida' en que las pruebas colocan lo que en producción solo coincide por una
        // carrera, en la que el lector escribe en 'salida' después de que la operación volviera a quien la pidió (que la suelta):
        // LectoresArrancados, con los lectores ya arrancados y antes de atar la cancelación al canal, con la tarea del lector de
        // stdout (una cancelación que llega mientras se abre el canal); AntesDeCopiar, con un bloque ya dado por bueno (el aborto
        // comprobado) y antes de copiarlo (una cancelación entre esa comprobación y la copia).
        internal enum EtapaCopiaEnum
        {
            LectoresArrancados,
            AntesDeCopiar
        }

        // Solo para pruebas: se llama en el flujo asíncrono de la operación (también en el hilo del lector de stdout, que lo
        // hereda) en cada EtapaCopiaEnum.
        internal static readonly AsyncLocal<Action<EtapaCopiaEnum, Task?>?> EnCopiaPrueba = new();

        // Lo que se retiene del final de stdout antes de copiarlo a 'salida': la línea de fin del programa no debe llegar al
        // archivo, y con algo de margen se distingue la que va seguida de lo que el shell de login escribió detrás (un 'trap
        // … EXIT') de la que no llegó (SesionShell da causas distintas). Más allá del margen, lo de detrás deja la línea fuera
        // de lo retenido y cuenta como que no llegó (decisión tomada: la bajada falla igual).
        private const int RetencionFin = 1024;

        // Copia stdout, desde la marca de inicio del programa, a 'salida' (o lo descarta), reteniendo los últimos RetencionFin
        // bytes; al terminar copia lo retenido hasta la línea de fin (si está) y devuelve desde ella en Fin. Un fallo al escribir
        // en 'salida' aborta el canal y se devuelve. Lo de delante de la marca no se copia ni cuenta como recibido.
        private static Recepcion Recibir(Stream flujo, Stream? salida, Action<long>? alAvanzar, ControlLectura control)
        {
            byte[] bloque = PoolFijado.Alquilar(TamanoBloque);
            byte[] retenido = PoolFijado.Alquilar(RetencionFin);
            int nRetenido = 0;
            FiltroMarcaInicio filtro = default;
            BuscadorMarcaErrores? buscador = null;
            long recibidos = 0;

            void Copiar(ReadOnlySpan<byte> datos)
            {
                if (datos.IsEmpty)
                    return;
                salida?.Write(datos);
                recibidos += datos.Length;
                alAvanzar?.Invoke(recibidos);
            }

            Recepcion Fallo(Exception ex)
            {
                control.Abortar();
                return new Recepcion(ex, filtro.IsMarcaVista, filtro.IsMarcaErroresDelante, filtro.Nonce, []);
            }

            try
            {
                while (true)
                {
                    int leidos;
                    try
                    {
                        leidos = flujo.Read(bloque, 0, TamanoBloque);
                    }
                    catch (ObjectDisposedException ex)
                    {
                        // Flujo normal: el comando se liberó (aborto) mientras se leía; se da por terminado el flujo.
                        DepuracionInterna.Escribir($"stdout liberado mientras se leía: {ex.GetType().Name}: {ex.Message}");
                        leidos = 0;
                    }

                    if (leidos <= 0)
                        break;

                    // Abortado (la cancelación, el plazo, el cierre de la sesión o un fallo de la salida): se sigue leyendo, para no
                    // dejar lo que llega acumulándose en SSH.NET hasta que el servidor cierre el canal, pero nada va ya a 'salida':
                    // quien llamó puede haberla soltado (con la cancelación, SesionShell vuelve sin esperar a este hilo) y el
                    // resultado no se entrega.
                    if (control.IsAbortado)
                        continue;

                    int desde = filtro.Filtrar(bloque.AsSpan(0, leidos));
                    ReadOnlySpan<byte> datos = bloque.AsSpan(desde, leidos - desde);
                    if (datos.IsEmpty)
                        continue;

                    // La marca de stderr de la llamada en lo que va al archivo: un perfil que repite stderr en stdout.
                    buscador ??= new BuscadorMarcaErrores(filtro.Nonce!);
                    buscador.Buscar(datos);
                    EnCopiaPrueba.Value?.Invoke(EtapaCopiaEnum.AntesDeCopiar, null);

                    try
                    {
                        if (datos.Length >= RetencionFin)
                        {
                            Copiar(retenido.AsSpan(0, nRetenido));
                            Copiar(datos[..^RetencionFin]);
                            datos[^RetencionFin..].CopyTo(retenido);
                            nRetenido = RetencionFin;
                        }
                        else
                        {
                            int sobran = Math.Max(0, nRetenido + datos.Length - RetencionFin);
                            Copiar(retenido.AsSpan(0, sobran));
                            retenido.AsSpan(sobran, nRetenido - sobran).CopyTo(retenido);
                            nRetenido -= sobran;
                            datos.CopyTo(retenido.AsSpan(nRetenido));
                            nRetenido += datos.Length;
                        }
                    }
                    catch (Exception ex)
                    {
                        // Falló la escritura en 'salida' (el archivo local o el tope): aborta el canal y se lanza tal cual.
                        DepuracionInterna.Escribir($"fallo al copiar a la salida tras {recibidos} bytes: {ex.GetType().Name}: {ex.Message}");
                        return Fallo(ex);
                    }
                }

                // Lo retenido tampoco, si se abortó: llega al cerrarse el canal, mucho después de que quien llamó soltara 'salida'.
                if (control.IsAbortado)
                    return new Recepcion(null, filtro.IsMarcaVista, filtro.IsMarcaErroresDelante, filtro.Nonce, []);

                ReadOnlySpan<byte> cola = retenido.AsSpan(0, nRetenido);
                int fin = filtro.Nonce is null ? -1 : ConstructorComandoExec.BuscarFin(cola, filtro.Nonce);
                try
                {
                    Copiar(fin < 0 ? cola : cola[..fin]);
                }
                catch (Exception ex)
                {
                    // Falló la escritura de lo retenido en 'salida': aborta el canal y se lanza tal cual.
                    DepuracionInterna.Escribir($"fallo al copiar lo retenido a la salida tras {recibidos} bytes: {ex.GetType().Name}: {ex.Message}");
                    return Fallo(ex);
                }

                return new Recepcion(null, filtro.IsMarcaVista, filtro.IsMarcaErroresDelante, filtro.Nonce, fin < 0 ? [] : cola[fin..].ToArray(), buscador?.IsVista == true, filtro.Recortado.ToArray(), recibidos);
            }
            finally
            {
                // Tuvieron lo que se bajó: vuelven a cero a su pool, como en Leer; y lo que el filtro guardó de delante de la
                // marca (lo que se devuelve de ello ya es una copia).
                filtro.Borrar();
                PoolFijado.Devolver(retenido);
                PoolFijado.Devolver(bloque);
            }
        }

        // Lee el flujo entero y conserva como mucho 'maximo' bytes (el resto se lee y se descarta, para no frenar el canal). Si lo
        // descartado llega a la línea de fin de stderr de native_ssh (lo último que escribe el programa en stderr; detrás solo
        // escribe el shell de login), esa línea no llega y SesionShell da stderr por incompleto
        // (ResultadoCanalExec.IsErroresIncompletos); si solo tira lo de detrás, lo de delante llegó entero.
        private static FlujoBorrable LeerAcotado(Stream flujo, int maximo)
        {
            FlujoBorrable destino = new();
            byte[] bloque = PoolFijado.Alquilar(TamanoBloque);
            try
            {
                while (true)
                {
                    int leidos = flujo.Read(bloque, 0, TamanoBloque);
                    if (leidos <= 0)
                        break;

                    int caben = (int)Math.Min(leidos, Math.Max(0, maximo - destino.Length));
                    if (caben > 0)
                        destino.Write(bloque, 0, caben);
                }
            }
            catch (ObjectDisposedException ex)
            {
                // Flujo normal: el comando se liberó (aborto) mientras se leía; se devuelve lo leído.
                DepuracionInterna.Escribir($"stderr liberado mientras se leía, tras {destino.Length} bytes: {ex.GetType().Name}: {ex.Message}");
            }
            catch
            {
                // Un fallo de la lectura que no es el cierre del flujo: lo leído no se entrega a nadie.
                destino.Borrar();
                throw;
            }
            finally
            {
                // Tuvo la salida de errores del comando: vuelve a cero a su pool, como en Leer.
                PoolFijado.Devolver(bloque);
            }

            return destino;
        }

        private static bool IsConectado(SshClient cliente)
        {
            try
            {
                return cliente.IsConnected;
            }
            catch (ObjectDisposedException ex)
            {
                // Flujo normal: el cliente ya se liberó (la sesión se cerró): no está conectado.
                DepuracionInterna.Escribir($"cliente liberado: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // Read bloquea hasta que hay datos y devuelve 0 cuando SSH.NET cierra el flujo (fin del comando o Dispose).
        // isSalida (stdout): desde la marca de inicio del programa; lo de delante ni se guarda ni cuenta contra el tope.
        private static LecturaFlujo Leer(Stream flujo, ControlLectura control, bool isSalida)
        {
            FlujoBorrable destino = new();
            byte[] bloque = PoolFijado.Alquilar(TamanoBloque);
            FiltroMarcaInicio filtro = default;
            try
            {
                while (true)
                {
                    int leidos = flujo.Read(bloque, 0, TamanoBloque);
                    if (leidos <= 0)
                        break;

                    int desde = isSalida ? filtro.Filtrar(bloque.AsSpan(0, leidos)) : 0;
                    if (desde == leidos)
                        continue;
                    if (!control.TrySumar(leidos - desde))
                        break;

                    destino.Write(bloque, desde, leidos - desde);
                }
            }
            catch (ObjectDisposedException ex)
            {
                // Flujo normal: el comando se liberó (aborto) mientras se leía; se devuelve lo leído.
                DepuracionInterna.Escribir($"flujo liberado mientras se leía (isSalida={isSalida}), tras {destino.Length} bytes: {ex.GetType().Name}: {ex.Message}");
            }
            catch
            {
                // Un fallo de la lectura que no es el cierre del flujo: lo leído no se entrega a nadie.
                destino.Borrar();
                filtro.Borrar();
                throw;
            }
            finally
            {
                // El bloque es fijado (PoolFijado: el recolector no lo mueve con lo leído dentro) y vuelve entero a cero.
                PoolFijado.Devolver(bloque);
            }

            // Lo que el filtro guardó de delante de la marca sale en una copia y el suyo queda a cero.
            byte[] recortado = filtro.Recortado.ToArray();
            filtro.Borrar();
            return new LecturaFlujo(destino, filtro.IsMarcaVista, filtro.IsMarcaErroresDelante, filtro.Nonce, recortado);
        }

        private static string MotivoAborto(ControlLectura control) => control.HasExcedido ? "tope de bytes" : "plazo, token o cierre";

        // Tope de bytes de stdout+stderr y aviso de aborto. Abortar solo avisa (nunca toca el canal ni lanza): se puede
        // llamar desde los lectores y desde el callback del token.
        private sealed class ControlLectura(int maxBytes)
        {
            private readonly TaskCompletionSource _aborto = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private long _total;
            private volatile bool _hasExcedido;

            public bool HasExcedido => _hasExcedido;
            public bool IsAbortado => _aborto.Task.IsCompleted;
            public Task Aborto => _aborto.Task;

            public bool TrySumar(int bytes)
            {
                if (Interlocked.Add(ref _total, bytes) <= maxBytes)
                    return true;

                _hasExcedido = true;
                Abortar();
                return false;
            }

            public void Abortar() => _ = _aborto.TrySetResult();
        }
    }
}
