using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    // El reparto de los trozos de una transferencia entre canales: de 1 a CanalesTransferencia canales a la vez,
    // dentro del cupo de canales de la sesión. Por sftp, cada canal abierto atiende trozos de la cola hasta vaciarla; por la
    // vía de reserva (servidor sin sftp), cada trozo es un canal exec con 'dd'. El primer canal sftp se abre solo: si el
    // servidor no tiene sftp (SubsistemaRechazadoException, y solo entonces) se pasa a la vía exec; si lo tiene, se abren
    // los demás. Un canal que el servidor rechaza (MaxSessions) no es un error si otro sigue trabajando: se sigue con menos.
    // Un trozo cuyo sha256 no cuadra (bajada) vuelve a la cola una vez; lo demás que falle corta la transferencia.
    public sealed partial class HerramientasSsh
    {
        private const int MaxIntentosTrozo = 2;
        private const string ViaSftp = "sftp";

        // Solo para pruebas (HerramientasSsh.TrozosPrueba): por la vía exec, AlRechazarseExec se llama (y se espera) cuando el
        // servidor rechazó el canal de un trozo, antes de devolverlo a la cola; AlVerColaVacia, cuando un trabajador la
        // encuentra vacía; TrasAbrirseElPrimero se espera cuando el primer canal sftp se abrió (o falló), antes de que el
        // reparto siga (en producción, esa continuación va al grupo de hilos y puede tardar mientras el canal ya mueve trozos).
        // Colocan ahí lo que en producción solo coincide por una carrera.
        internal sealed record GanchosTrozosPrueba(Func<Task>? AlRechazarseExec, Action? AlVerColaVacia, Func<Task>? TrasAbrirseElPrimero = null);

        // Solo para pruebas: los ganchos de los trabajadores de trozos (GanchosTrozosPrueba).
        internal GanchosTrozosPrueba? TrozosPrueba { get; init; }

        // Lo que necesita el reparto de una transferencia.
        private sealed class TrabajoTrozos(SesionShell sesion, EstadoTransferencia estado, EscrituraPedida? escritura, int tamanoTrozo, long total, TimeSpan timeoutTrozo)
        {
            public SesionShell Sesion { get; } = sesion;
            public EstadoTransferencia Estado { get; } = estado;
            public EscrituraPedida? Escritura { get; } = escritura;
            public int TamanoTrozo { get; } = tamanoTrozo;
            public long Total { get; } = total;
            public TimeSpan TimeoutTrozo { get; } = timeoutTrozo;
            public ConcurrentQueue<int> Cola { get; } = new();
            public ConcurrentDictionary<int, int> Intentos { get; } = new();

            // Solo para pruebas (HerramientasSsh.PausaEntreTrozos y EnvolverOrigenPrueba): una pausa antes de cada trozo y un
            // envoltorio del origen de cada trozo subido (p. ej. lecturas cortas e irregulares).
            public TimeSpan Pausa { get; init; }
            public Func<Stream, Stream>? Envolver { get; init; }

            // Solo para pruebas (HerramientasSsh.EnvolverDestinoPrueba): envoltorio del destino local de cada trozo bajado.
            public Func<Stream, Stream>? EnvolverDestino { get; init; }

            // Solo para pruebas (HerramientasSsh.TrozosPrueba).
            public GanchosTrozosPrueba? Ganchos { get; init; }

            // Por sftp: la operación de un trozo con el canal abierto; por exec, con la sesión. Devuelven false si el trozo
            // no cuadró y debe repetirse.
            public required Func<ICanalSftp, int, bool> PorSftp { get; init; }
            public required Func<int, CancellationToken, Task<bool>> PorExec { get; init; }
        }

        private static async Task TransferirTrozosAsync(TrabajoTrozos trabajo, int[] pendientes, int maxCanales, CancellationToken token)
        {
            DepuracionInterna.Escribir($"destino={trabajo.Sesion.Destino.Clave} pendientes={pendientes.Length} maxCanales={maxCanales} total={trabajo.Total} tamanoTrozo={trabajo.TamanoTrozo}");
            if (pendientes.Length == 0)
                return;

            foreach (int indice in pendientes)
                trabajo.Cola.Enqueue(indice);

            int canales = Math.Clamp(Math.Min(maxCanales, pendientes.Length), 1, 3);
            bool isExec = trabajo.Sesion.IsSinSftpConocido;
            List<Task> tareas = [];
            if (!isExec)
            {
                TaskCompletionSource abierto = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Task primero = TrabajadorSftpAsync(trabajo, abierto, isSoloConPlazaLibre: false, token);
                _ = await Task.WhenAny(abierto.Task, primero).ConfigureAwait(false);
                if (trabajo.Ganchos?.TrasAbrirseElPrimero is { } trasAbrirse)
                    await trasAbrirse().ConfigureAwait(false);
                if (primero.IsFaulted && primero.Exception?.InnerException is SubsistemaRechazadoException)
                    isExec = true;
                else
                {
                    trabajo.Estado.Via = ViaSftp;
                    tareas.Add(primero);
                    // Si el primero ya vació la cola (esta continuación va al grupo de hilos y puede llegar tarde), los de más no
                    // tendrían ningún trozo: no se abren.
                    for (int i = 1; i < canales && !primero.IsFaulted && !trabajo.Cola.IsEmpty; i++)
                        tareas.Add(TrabajadorSftpAsync(trabajo, new TaskCompletionSource(), isSoloConPlazaLibre: true, token));
                }
            }

            if (isExec)
            {
                trabajo.Estado.Via = "exec (sin sftp en el servidor: dd por canales exec)";
                for (int i = 0; i < canales; i++)
                    tareas.Add(TrabajadorExecAsync(trabajo, token));
            }

            // Por exec, un trabajador cuyo canal rechaza el servidor devuelve su trozo a la cola y se retira; otro que termina
            // el suyo y encuentra la cola vacía antes de esa devolución también se retira, y el trozo quedaba sin nadie que lo
            // subiera (la transferencia fallaba diciendo que el servidor rechazó todos los canales, con un trozo ya subido y el
            // canal libre). Si en una ronda algún trabajador terminó sin rechazo, el servidor sí admitía su canal, que ya está
            // libre: los trozos que quedan van en otra ronda con tantos trabajadores como terminaron. Termina: cada ronda sube
            // algún trozo o tiene menos trabajadores que la anterior (los que se retiraron por rechazo no vuelven).
            while (true)
            {
                try
                {
                    await Task.WhenAll(tareas).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // Flujo normal: WhenAll lanza solo la primera excepción; abajo se mira cada trabajador (la primera que no sea
                    // un canal rechazado es el error; si todos se retiraron por canal rechazado y quedan trozos, el error lo dice).
                    DepuracionInterna.Escribir($"algún trabajador de la transferencia falló: {ex.GetType().Name}: {ex.Message}");
                }

                // Un trabajador que terminó con un fallo real de la conexión (la clave del host, la autenticación, el plazo o el rechazo
                // de solo lectura: SesionShell.IsFalloRealDeLaConexion) da el final, aunque la transferencia se esté cancelando o la
                // sesión cerrando y aunque otro trabajador terminara antes con otro error: ese fallo ya pasó. Antes se miraba primero la
                // cancelación, y un ssh_disconnect que llegaba tras el rechazo lo tapaba con «se cerró (ssh_disconnect)» (el aviso de
                // la clave del host, perdido). Un trabajador que solo se canceló no cuenta.
                foreach (Task tarea in tareas)
                    if (tarea.Exception?.InnerException is { } falloReal && SesionShell.IsFalloRealDeLaConexion(falloReal))
                        throw falloReal;

                token.ThrowIfCancellationRequested();
                Exception? primerError = null;
                int terminados = 0;
                foreach (Task tarea in tareas)
                    if (tarea.Exception?.InnerException is { } error and not CanalRechazadoException)
                    {
                        primerError = error;
                        break;
                    }
                    else if (tarea.IsCompletedSuccessfully)
                        terminados++;

                // El fallo de un trozo que no es de native_ssh (el del canal sftp, el del flujo local o uno imprevisto) puede traer
                // texto del servidor en su mensaje: tapado con los secretos de la sesión, acotado y escapado (EscaparMensajeExcepcion).
                if (primerError is not null)
                    throw primerError is NativeSshException or OperationCanceledException ? primerError : new NativeSshException($"Falló la transferencia de un trozo: {EscaparMensajeExcepcion(primerError, trabajo.Sesion.Secretos)}", primerError);

                if (trabajo.Cola.IsEmpty)
                    return;

                if (!isExec || terminados == 0)
                {
                    // Con la causa (el canal rechazado) dentro: ssh_write_file con un contenido volcado sigue entonces por el shell.
                    string mensaje = $"El servidor {trabajo.Sesion.Destino.Clave} rechazó todos los canales de la transferencia (su límite de sesiones por conexión, MaxSessions, está ocupado por otras operaciones): reintenta cuando terminen.";
                    Exception? rechazo = null;
                    foreach (Task tarea in tareas)
                        rechazo ??= tarea.Exception?.InnerException as CanalRechazadoException;
                    throw new NativeSshException(mensaje, rechazo ?? new CanalRechazadoException(mensaje));
                }

                DepuracionInterna.Escribir($"quedan trozos devueltos por canales rechazados: otra ronda con {terminados} trabajador(es) exec");
                tareas = new List<Task>(terminados);
                for (int i = 0; i < terminados; i++)
                    tareas.Add(TrabajadorExecAsync(trabajo, token));
            }
        }

        // Sin 'finally' que complete 'abierto': si la apertura falla, la tarea termina fallida y quien espera la ve así
        // (TransferirTrozosAsync decide la vía por ella); completarlo antes de que la tarea se marque fallida daría sftp por
        // bueno con un servidor que no lo tiene.
        // Los canales de más (isSoloConPlazaLibre) solo se abren si hay plaza libre en el cupo de la sesión en ese momento.
        // La comprobación de la escritura antes de cada trozo (ExigirEscrituraVigenteAsync) va dentro de la operación del canal, en
        // su hilo: la que está en curso se le da a UsarSftpAsync (comprobacionEnCurso), que, si su espera sale por la cancelación,
        // la espera a ella y da su fallo real de la conexión.
        private static Task<int> TrabajadorSftpAsync(TrabajoTrozos trabajo, TaskCompletionSource abierto, bool isSoloConPlazaLibre, CancellationToken token)
        {
            Task<Exception?>? comprobacion = null;
            return trabajo.Sesion.UsarSftpAsync(trabajo.Escritura, canal =>
            {
                // La vía, antes del primer trozo: el reparto la fija también, pero en otra continuación que puede llegar
                // cuando este canal ya ha movido bytes, y ssh_status los enseñaría sin vía.
                trabajo.Estado.Via = ViaSftp;
                _ = abierto.TrySetResult();
                while (!token.IsCancellationRequested && trabajo.Cola.TryDequeue(out int indice))
                {
                    if (trabajo.Pausa > TimeSpan.Zero && token.WaitHandle.WaitOne(trabajo.Pausa))
                    {
                        trabajo.Cola.Enqueue(indice);
                        break;
                    }

                    // Este hilo es de la operación (UsarSftpAsync): esperar aquí no retiene el pool. La comprobación queda anotada
                    // antes de empezar: puede decidir (y cortarla el cierre) sin haber devuelto aún su tarea. Termina con su fallo
                    // como resultado, no como tarea fallida: si nadie la espera (la espera de la operación no salió por la
                    // cancelación), no queda una excepción sin observar.
                    TaskCompletionSource<Exception?> enCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    Volatile.Write(ref comprobacion, enCurso.Task);
                    try
                    {
                        trabajo.Sesion.ExigirEscrituraVigenteAsync(trabajo.Escritura, token).GetAwaiter().GetResult();
                        _ = enCurso.TrySetResult(null);
                    }
                    catch (Exception ex)
                    {
                        // Flujo normal: el fallo sigue hacia el reparto; la comprobación anotada termina con él (UsarSftpAsync).
                        _ = enCurso.TrySetResult(ex);
                        throw;
                    }
                    if (!trabajo.PorSftp(canal, indice))
                        Reencolar(trabajo, indice);
                }

                return 0;
            }, token, isSoloConPlazaLibre, () => Volatile.Read(ref comprobacion));
        }

        private static async Task TrabajadorExecAsync(TrabajoTrozos trabajo, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                if (!trabajo.Cola.TryDequeue(out int indice))
                {
                    trabajo.Ganchos?.AlVerColaVacia?.Invoke();
                    return;
                }

                if (trabajo.Pausa > TimeSpan.Zero)
                    await Task.Delay(trabajo.Pausa, token).ConfigureAwait(false);

                bool isBien;
                try
                {
                    isBien = await trabajo.PorExec(indice, token).ConfigureAwait(false);
                }
                catch (NativeSshException ex) when (ex.InnerException is CanalRechazadoException)
                {
                    // Sin canal libre: el trozo vuelve a la cola para otro trabajador y este se retira.
                    DepuracionInterna.Escribir($"trozo {indice} sin canal exec libre, vuelve a la cola: {ex.Message}");
                    if (trabajo.Ganchos?.AlRechazarseExec is { } alRechazarse)
                        await alRechazarse().ConfigureAwait(false);
                    trabajo.Cola.Enqueue(indice);
                    throw new CanalRechazadoException(ex.Message, ex);
                }

                if (!isBien)
                    Reencolar(trabajo, indice);
            }
        }

        private static void Reencolar(TrabajoTrozos trabajo, int indice)
        {
            int intentos = trabajo.Intentos.AddOrUpdate(indice, 2, static (_, n) => n + 1);
            DepuracionInterna.Escribir($"trozo {indice} no cuadró con su sha256: intento {intentos}");
            if (intentos > MaxIntentosTrozo)
                throw new NativeSshException($"El trozo {indice} (desde el byte {TrozosTransferencia.Desde(indice, trabajo.TamanoTrozo)}) no cuadró con su sha256 en {MaxIntentosTrozo} intentos: el archivo de origen está cambiando mientras se transfiere.");

            trabajo.Cola.Enqueue(indice);
        }

        // El error de un canal exec de trozo (código distinto de 0): su stderr o el código.
        private static string ErrorExec(ResultadoCanalExec resultado, SecretosSesion secretos, string contexto)
        {
            ErroresCanal errores = DepurarErrores(resultado, secretos);
            return errores.Texto.Length > 0 ? $"{contexto}: {errores.Citado}" : $"{contexto} (código {resultado.CodigoSalida?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "sin código"}).";
        }

        // Subida de un trozo: lo que se lee del archivo local se escribe en su posición del temporal remoto; el sha256 de lo
        // leído debe ser el que se calculó al empezar (si no, el archivo local cambió: error, no se reintenta).
        private static bool SubirTrozoSftp(ICanalSftp canal, SafeFileHandle local, HuellaArchivo huella, string parcial, int indice, TrabajoTrozos trabajo)
        {
            long desde = TrozosTransferencia.Desde(indice, trabajo.TamanoTrozo);
            long longitud = TrozosTransferencia.Longitud(indice, trabajo.Total, trabajo.TamanoTrozo);
            DepuracionInterna.Escribir($"trozo {indice}: desde={desde} longitud={longitud}");
            using FlujoTramoLocal origen = new(local, desde, longitud, trabajo.Estado.Sumar);
            using Stream enviado = trabajo.Envolver?.Invoke(origen) ?? origen;
            canal.Escribir(parcial, desde, enviado);
            ComprobarTrozoLeido(origen, huella, indice, longitud);
            return true;
        }

        private static async Task<bool> SubirTrozoExecAsync(SafeFileHandle local, HuellaArchivo huella, string parcial, int indice, TrabajoTrozos trabajo, CancellationToken token)
        {
            long desde = TrozosTransferencia.Desde(indice, trabajo.TamanoTrozo);
            long longitud = TrozosTransferencia.Longitud(indice, trabajo.Total, trabajo.TamanoTrozo);
            DepuracionInterna.Escribir($"trozo {indice}: desde={desde} longitud={longitud}");
            using FlujoTramoLocal origen = new(local, desde, longitud, trabajo.Estado.Sumar);
            using Stream enviado = trabajo.Envolver?.Invoke(origen) ?? origen;
            ResultadoCanalExec resultado = await trabajo.Sesion.EjecutarExecConFlujoAsync(ConstruirScriptEscribirTrozo(parcial, desde), enviado, null, static _ => { }, trabajo.TimeoutTrozo, trabajo.Escritura, token).ConfigureAwait(false);
            // De lo que dio el canal solo sale el texto del error: a cero después.
            try
            {
                if (resultado.CodigoSalida != 0)
                    throw new NativeSshException(ErrorExec(resultado, trabajo.Sesion.Secretos, $"No se pudo escribir el trozo {indice} en el temporal de subida {RutaVisible(parcial)}"));
            }
            finally
            {
                resultado.Borrar();
            }

            ComprobarTrozoLeido(origen, huella, indice, longitud);
            return true;
        }

        private static void ComprobarTrozoLeido(FlujoTramoLocal origen, HuellaArchivo huella, int indice, long longitud)
        {
            if (origen.Leidos != longitud)
                throw new NativeSshException($"El canal no consumió el trozo {indice} entero ({origen.Leidos} de {longitud} bytes).");
            // El sha256 de lo enviado solo sirve para esta comparación: a cero después.
            byte[] enviado = origen.Sha256();
            bool isIgual = enviado.AsSpan().SequenceEqual(huella.Trozos[indice]);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(enviado);
            if (!isIgual)
                throw new NativeSshException("El archivo local cambió mientras se subía (el sha256 de un trozo ya no es el que se calculó al empezar): no se ha colocado nada. Vuelve a lanzar la subida cuando no cambie; lo que ya está en el servidor y cuadre se reaprovecha.");
        }

        // Bajada de un trozo: lo que llega se escribe en su posición del temporal local. Si se conoce el sha256 del trozo en el
        // servidor y no cuadra (o llegó de más o de menos), se descuenta y vuelve a la cola.
        private static bool BajarTrozoSftp(ICanalSftp canal, SafeFileHandle local, string rutaRemota, IReadOnlyDictionary<int, (long Bytes, byte[] Sha256)> remotos, int indice, TrabajoTrozos trabajo)
        {
            long desde = TrozosTransferencia.Desde(indice, trabajo.TamanoTrozo);
            long longitud = TrozosTransferencia.Longitud(indice, trabajo.Total, trabajo.TamanoTrozo);
            DepuracionInterna.Escribir($"trozo {indice}: desde={desde} longitud={longitud}");
            using FlujoEscrituraLocal destino = new(local, desde, longitud, trabajo.Estado.Sumar);
            using Stream recibido = trabajo.EnvolverDestino?.Invoke(destino) ?? destino;
            _ = canal.Leer(rutaRemota, desde, longitud, recibido, static _ => { });
            return CuadraTrozoBajado(destino, remotos, indice, longitud, trabajo.Estado);
        }

        private static async Task<bool> BajarTrozoExecAsync(SafeFileHandle local, string rutaRemota, IReadOnlyDictionary<int, (long Bytes, byte[] Sha256)> remotos, int indice, TrabajoTrozos trabajo, CancellationToken token)
        {
            long desde = TrozosTransferencia.Desde(indice, trabajo.TamanoTrozo);
            long longitud = TrozosTransferencia.Longitud(indice, trabajo.Total, trabajo.TamanoTrozo);
            DepuracionInterna.Escribir($"trozo {indice}: desde={desde} longitud={longitud}");
            using FlujoEscrituraLocal destino = new(local, desde, longitud, trabajo.Estado.Sumar);
            using Stream recibido = trabajo.EnvolverDestino?.Invoke(destino) ?? destino;
            ResultadoCanalExec resultado = await trabajo.Sesion.EjecutarExecConFlujoAsync(ConstruirScriptLeerTrozo(rutaRemota, desde, longitud), null, recibido, static _ => { }, trabajo.TimeoutTrozo, null, token).ConfigureAwait(false);
            // De lo que dio el canal solo sale el texto del error: a cero después.
            try
            {
                if (resultado.CodigoSalida != 0)
                    throw new NativeSshException(ErrorExec(resultado, trabajo.Sesion.Secretos, $"No se pudo leer el trozo {indice} de {RutaVisible(rutaRemota)}"));
            }
            finally
            {
                resultado.Borrar();
            }

            // Un perfil que mete stderr en lo bajado ya lo dice SesionShell (la marca de stderr de la llamada en el flujo): un
            // trozo que no cuadra es un archivo que cambia. Antes se suponía la mezcla cuando la marca de stderr no llegaba por
            // stderr, y con un perfil que solo tira stderr ('exec 2>/dev/null') la causa era falsa.
            return CuadraTrozoBajado(destino, remotos, indice, longitud, trabajo.Estado);
        }

        private static bool CuadraTrozoBajado(FlujoEscrituraLocal destino, IReadOnlyDictionary<int, (long Bytes, byte[] Sha256)> remotos, int indice, long longitud, EstadoTransferencia estado)
        {
            bool isCuadra = destino.Escritos == longitud && !destino.HasExcedido
                && (!remotos.TryGetValue(indice, out (long Bytes, byte[] Sha256) remoto) || (remoto.Bytes == longitud && remoto.Sha256.AsSpan().SequenceEqual(destino.Sha256())));
            if (!isCuadra)
                estado.Descontar(destino.Escritos);
            return isCuadra;
        }
    }
}
