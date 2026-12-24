using System.Collections.Concurrent;
using NativeSsh.Comun;

namespace NativeSsh.Sesion.Shell
{
    // Lo que se borró de los archivos locales de ssh_logs al cerrar una sesión: cuántos había y cuántos no se pudieron borrar.
    public sealed record LimpiezaLogsLocales(int Archivos, int SinBorrar);

    // Los archivos locales de ssh_logs (guardarLocal) de la sesión: se registran antes de escribirlos y se borran al cerrarla
    // (ssh_disconnect o el cierre de native_ssh). EnUso (de todas las sesiones vivas) protege del barrido de restos de 24 h los
    // de una sesión que dure más. Un archivo cuyo guardado sigue en curso es de ese guardado hasta que lo entrega
    // (CompletarLogLocal): el cierre no lo borra ni lo cuenta (lo borra el guardado, que ya no puede entregarlo); antes el
    // cierre lo borraba en medio, y el guardado fallaba con el FileNotFoundException del archivo, respondía con la ruta de uno
    // que ya no existía o dejaba su guardia abierta en una sesión cerrada, y ssh_disconnect contaba como borrado un archivo
    // que ssh_logs no llegó a entregar.
    public sealed partial class SesionShell
    {
        private static readonly ConcurrentDictionary<string, byte> LogsLocalesEnUso = new(StringComparer.Ordinal);

        public static bool IsLogLocalEnUso(string ruta) => LogsLocalesEnUso.ContainsKey(ruta);

        // Lo que quedó al cerrar (null hasta entonces, o si la sesión no tuvo ninguno).
        public LimpiezaLogsLocales? LimpiezaLogsLocalesAlCerrar { get; private set; }

        // Cuántos archivos tiene la sesión y cuántos bytes ocupan.
        public (int Archivos, long Bytes) LogsLocales
        {
            get
            {
                lock (_candadoLogsLocales)
                {
                    long bytes = 0;
                    foreach (long tamano in _logsLocales.Values)
                        bytes += tamano;
                    return (_logsLocales.Count, bytes);
                }
            }
        }

        // Reserva sitio para un archivo nuevo: hasta 'maximo' bytes, sin pasar de 'maxArchivos' ni de 'maxBytes' contando lo
        // ya guardado y lo reservado por otros guardados en curso. Devuelve lo reservado (0 si no cabe nada); el archivo queda
        // registrado con esa cifra hasta que CompletarLogLocal ponga la real (o QuitarLogLocal lo quite).
        public long ReservarLogLocal(string ruta, long maximo, int maxArchivos, long maxBytes)
        {
            long reservado;
            lock (_candadoLogsLocales)
            {
                long usado = 0;
                foreach (long tamano in _logsLocales.Values)
                    usado += tamano;
                reservado = _logsLocales.Count >= maxArchivos ? 0 : Math.Min(maximo, maxBytes - usado);
                if (reservado > 0)
                {
                    _logsLocales[ruta] = reservado;
                    _ = _logsLocalesEnCurso.Add(ruta);
                }
            }

            DepuracionInterna.Escribir($"destino={Destino.Clave} ruta={ruta} reservado={reservado}");
            if (reservado > 0)
                LogsLocalesEnUso[ruta] = 0;
            return Math.Max(0, reservado);
        }

        // Pone los bytes de un archivo ya entregado, sin guardia y sin mirar si la sesión se cerró (las pruebas llenan así el
        // cupo); un guardado entrega el suyo con CompletarLogLocal.
        public void RegistrarLogLocal(string ruta, long bytes)
        {
            DepuracionInterna.Escribir($"destino={Destino.Clave} ruta={ruta} bytes={bytes}");
            lock (_candadoLogsLocales)
                _logsLocales[ruta] = bytes;
            LogsLocalesEnUso[ruta] = 0;
        }

        // Entrega a la sesión el archivo ya escrito, con sus bytes y su guardia (la cierra la sesión antes de borrarlo), en una
        // sola toma del candado. false si la sesión ya se cerró: no se entrega, la guardia se cierra aquí y el archivo lo borra
        // quien lo escribió.
        public bool CompletarLogLocal(string ruta, long bytes, FileStream guardia)
        {
            DepuracionInterna.Escribir($"destino={Destino.Clave} ruta={ruta} bytes={bytes}");
            lock (_candadoLogsLocales)
                if (!_isLogsLocalesCerrados)
                {
                    _ = _logsLocalesEnCurso.Remove(ruta);
                    _logsLocales[ruta] = bytes;
                    _guardiasLogsLocales[ruta] = guardia;
                    LogsLocalesEnUso[ruta] = 0;
                    return true;
                }

            guardia.Dispose();
            return false;
        }

        // Quita uno de la sesión (ya borrado por quien lo creó, p. ej. tras un fallo).
        public void QuitarLogLocal(string ruta)
        {
            FileStream? guardia;
            lock (_candadoLogsLocales)
            {
                _ = _logsLocales.Remove(ruta);
                _ = _logsLocalesEnCurso.Remove(ruta);
                _ = _guardiasLogsLocales.Remove(ruta, out guardia);
            }

            guardia?.Dispose();
            _ = LogsLocalesEnUso.TryRemove(ruta, out _);
        }

        private void BorrarLogsLocales()
        {
            string[] archivos;
            FileStream[] guardias;
            lock (_candadoLogsLocales)
            {
                _isLogsLocalesCerrados = true;
                List<string> entregados = new(_logsLocales.Count);
                foreach (string ruta in _logsLocales.Keys)
                    if (!_logsLocalesEnCurso.Contains(ruta))
                        entregados.Add(ruta);
                archivos = [.. entregados];
                _logsLocales.Clear();
                _logsLocalesEnCurso.Clear();
                guardias = new FileStream[_guardiasLogsLocales.Count];
                _guardiasLogsLocales.Values.CopyTo(guardias, 0);
                _guardiasLogsLocales.Clear();
            }

            foreach (FileStream guardia in guardias)
                guardia.Dispose();

            if (archivos.Length == 0)
                return;

            int sinBorrar = 0;
            foreach (string ruta in archivos)
            {
                try
                {
                    File.Delete(ruta);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Se cuenta y se dice en ssh_disconnect; el barrido de 24 h lo intenta otra vez.
                    DepuracionInterna.Escribir($"no se pudo borrar el log local {ruta}: {ex.GetType().Name}: {ex.Message}");
                    sinBorrar++;
                }

                _ = LogsLocalesEnUso.TryRemove(ruta, out _);
            }

            LimpiezaLogsLocalesAlCerrar = new LimpiezaLogsLocales(archivos.Length, sinBorrar);
        }
    }
}
