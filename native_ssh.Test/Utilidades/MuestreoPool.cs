using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace NativeSsh.Test.Utilidades
{
    // Diagnóstico de las intermitentes por carga, solo con NATIVE_SSH_MUESTREO_POOL=<archivo>: un hilo propio (no del grupo)
    // escribe cada 100 ms una línea con el instante, los hilos y el trabajo pendiente del grupo de hilos, lo que tardó en
    // empezar el último trabajo encolado en él (su latencia), lo que se pasó el propio hilo de su espera de 100 ms (si el
    // proceso entero se para, también él) y, del cgroup del proceso, las veces y el tiempo que lo frenó la cuota de CPU y la
    // presión de CPU. Anotar deja además, con su instante, lo que bloquea un hilo (p. ej. sshd-local.sh iniciar: cuánto y en
    // qué clase de hilo). Sin la variable no hace nada. Los fallos del hilo se escriben en el archivo y lo terminan: nunca
    // salen del hilo (una excepción sin capturar abortaría el proceso de pruebas).
    internal static class MuestreoPool
    {
        private const string Variable = "NATIVE_SSH_MUESTREO_POOL";
        private static readonly Stopwatch Reloj = Stopwatch.StartNew();
        private static readonly Lock Candado = new();
        private static StreamWriter? _salida;
        // En ticks de Stopwatch (Stopwatch.Frequency por segundo), no de TimeSpan.
        private static long _latenciaUltimaTicks = -1;

        [ModuleInitializer]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "El muestreo empieza con el proceso, antes de la primera prueba: lo que se mide es el arranque de la suite.")]
        internal static void Instalar()
        {
            string? ruta = Environment.GetEnvironmentVariable(Variable);
            if (string.IsNullOrEmpty(ruta))
                return;

            _salida = new StreamWriter(new FileStream($"{ruta}.{Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}", FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
            Escribir($"inicio pid={Environment.ProcessId} cpus={Environment.ProcessorCount} cgroup={RutaCgroup() ?? "-"}");
            Thread hilo = new(Muestrear) { IsBackground = true, Name = "muestreo-pool" };
            hilo.Start();
        }

        // Lo que bloquea un hilo, con su duración y si era del grupo (sin la variable no hace nada).
        internal static void Anotar(string que, TimeSpan duracion)
        {
            if (_salida is not null)
                Escribir($"anota {que} ms={duracion.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)} pool={Thread.CurrentThread.IsThreadPoolThread} hilo={Environment.CurrentManagedThreadId}");
        }

        private static void Muestrear()
        {
            try
            {
                string? cgroup = RutaCgroup();
                TimeSpan previo = Reloj.Elapsed;
                while (true)
                {
                    long encolado = Reloj.ElapsedTicks;
                    _ = ThreadPool.UnsafeQueueUserWorkItem(_ => Volatile.Write(ref _latenciaUltimaTicks, Reloj.ElapsedTicks - encolado), null);
                    Thread.Sleep(100);
                    TimeSpan ahora = Reloj.Elapsed;
                    double exceso = (ahora - previo).TotalMilliseconds - 100;
                    previo = ahora;
                    long latencia = Volatile.Read(ref _latenciaUltimaTicks);
                    Escribir(string.Join(' ',
                        $"hilos={ThreadPool.ThreadCount.ToString(CultureInfo.InvariantCulture)}",
                        $"pendientes={ThreadPool.PendingWorkItemCount.ToString(CultureInfo.InvariantCulture)}",
                        $"latencia_ms={(latencia < 0 ? "-" : (latencia * 1000.0 / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture))}",
                        $"exceso_sueno_ms={exceso.ToString("F1", CultureInfo.InvariantCulture)}",
                        $"cpu_stat={Cgroup(cgroup, "cpu.stat", "nr_throttled", "throttled_usec")}",
                        $"cpu_presion={Cgroup(cgroup, "cpu.pressure", "some")}"));
                    Volatile.Write(ref _latenciaUltimaTicks, -1);
                }
            }
            catch (Exception ex)
            {
                // El hilo de diagnóstico no puede tirar el proceso de pruebas: el fallo queda en el archivo.
                Escribir($"fallo {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void Escribir(string linea)
        {
            lock (Candado)
                _salida?.WriteLine($"{Reloj.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)} {DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} {linea}");
        }

        // El directorio del cgroup v2 del proceso (/proc/self/cgroup: «0::<ruta>»).
        private static string? RutaCgroup()
        {
            foreach (string linea in File.ReadLines("/proc/self/cgroup"))
                if (linea.StartsWith("0::", StringComparison.Ordinal))
                    return Path.Combine("/sys/fs/cgroup", linea[3..].TrimStart('/'));
            return null;
        }

        // Las claves pedidas de un fichero del cgroup («clave valor» por línea, o «some avg10=… total=…»), en una sola palabra.
        private static string Cgroup(string? cgroup, string fichero, params string[] claves)
        {
            if (cgroup is null)
                return "-";
            string ruta = Path.Combine(cgroup, fichero);
            if (!File.Exists(ruta))
                return "-";
            List<string> partes = [];
            foreach (string linea in File.ReadLines(ruta))
                foreach (string clave in claves)
                    if (linea.StartsWith(clave + " ", StringComparison.Ordinal))
                        partes.Add(linea.Replace(' ', ':'));
            return partes.Count == 0 ? "-" : string.Join(',', partes);
        }
    }
}
