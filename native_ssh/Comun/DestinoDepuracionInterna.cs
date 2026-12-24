using System.Text;

namespace NativeSsh.Comun
{
    // Adónde va la traza interna, resuelto una sola vez y de forma perezosa (CanalDepuracionInterna, bajo su SpinLock): el
    // archivo de NATIVE_SSH_TRAZA_INTERNA con el sufijo '.<pid>' (un archivo por proceso: dos procesos con la misma variable
    // no se pisan) si está definida; si no, stderr, por Console.Error (FlujoConsoleError: el escritor del log de consola,
    // SalidaErrores, para que una línea de la traza no corte una entrada del log y no espere a que se lea stderr). Nunca stdout,
    // que es el canal de MCP por stdio. Cada línea, con su salto, en una sola llamada de escritura.
    // La traza nunca rompe el programa: si el archivo no se puede abrir, o una escritura falla, se pasa a stderr una vez,
    // con una línea [DEBUG-INTERNAL] que lo dice, y se sigue; si tampoco se puede escribir en stderr, la línea se pierde.
    internal static class DestinoDepuracionInterna
    {
        private static readonly CanalDepuracionInterna Canal = new(
            static () => AbrirConAviso(ResolverRuta(Environment.GetEnvironmentVariable, Environment.ProcessId)),
            static () => new FlujoConsoleError());

        public static void Escribir(string linea) => Canal.Escribir(linea);

        // La ruta del archivo (la de NATIVE_SSH_TRAZA_INTERNA con '.<pid>'), o null para stderr.
        internal static string? ResolverRuta(Func<string, string?> entorno, int pid) =>
            entorno("NATIVE_SSH_TRAZA_INTERNA") is { Length: > 0 } traza ? $"{traza}.{pid}" : null;

        // El flujo del destino, o stderr si no se puede abrir (con el motivo en aviso).
        internal static Stream Abrir(string? ruta, out string? aviso)
        {
            aviso = null;
            if (ruta is null)
                return new FlujoConsoleError();

            try
            {
                return new FileStream(ruta, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // Flujo normal: la traza no puede romper el programa; se dice en stderr y se sigue allí.
                aviso = $"no se pudo abrir el archivo de la traza interna {ruta} ({ex.Message}); va a stderr";
                return new FlujoConsoleError();
            }
        }

        // El destino abierto y si es stderr (sin variable, o con un archivo que no se pudo abrir); con el aviso escrito en
        // stderr si no se pudo abrir. Lo llama CanalDepuracionInterna con su candado tomado.
        private static (Stream Flujo, bool IsStderr) AbrirConAviso(string? ruta)
        {
            Stream destino = Abrir(ruta, out string? aviso);
            if (aviso is not null)
                EscribirAviso(destino, FormatoDepuracionInterna.Linea(aviso, nameof(Abrir), nameof(DestinoDepuracionInterna) + ".cs", 0));
            return (destino, ruta is null || aviso is not null);
        }

        private static void EscribirAviso(Stream stderr, string linea)
        {
            try
            {
                stderr.Write(Encoding.UTF8.GetBytes(linea + "\n"));
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException or UnauthorizedAccessException)
            {
                // Flujo normal: stderr cerrado o de solo lectura (EBADF llega como UnauthorizedAccessException); la traza no rompe
                // el programa y el aviso se pierde.
            }
        }
    }
}
