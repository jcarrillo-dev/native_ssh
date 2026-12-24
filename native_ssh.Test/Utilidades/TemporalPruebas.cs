using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace NativeSsh.Test.Utilidades
{
    // El temporal de las pruebas (TMPDIR), propio si quien las lanza no da uno: sin TMPDIR, o con /tmp, el proceso de pruebas
    // usa /tmp/nst_<8 hex> (0755, como un TMPDIR propio: la cuenta de pruebas tiene que atravesarlo) y, al salir, lo borra si
    // quedó vacío; si no, lo dice. Las sesiones del sshd confinado de las pruebas tienen su propio /tmp y de él solo ven lo
    // que se les muestra al arrancar (TMPDIR entre ello; pruebas/sshd-local.sh): lo que una prueba prepara para ellas en el
    // temporal tiene que estar en un directorio que exista antes del sshd, no suelto en /tmp. Con él, además, la bandeja local
    // de serie del producto en el proceso de pruebas (<temporal>/native_ssh-<usuario>) no es la de quien las pasa. Lo hereda
    // todo lo que lanzan las pruebas. Ningún otro inicializador del módulo usa el temporal (el orden entre ellos no se fija).
    internal static class TemporalPruebas
    {
        private const UnixFileMode Modo755 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        [ModuleInitializer]
        [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "El temporal de las pruebas tiene que estar fijado antes de que ninguna lo use.")]
        internal static void Fijar()
        {
            if (!OperatingSystem.IsLinux())
                return;

            string? actual = Environment.GetEnvironmentVariable("TMPDIR");
            if (actual is { Length: > 0 } && Path.TrimEndingDirectorySeparator(Path.GetFullPath(actual)) != "/tmp")
                return;

            _original = actual;
            _isPropio = true;

            DirectoryInfo propio = Directory.CreateDirectory(Path.Combine("/tmp", $"nst_{Guid.NewGuid().ToString("N")[..8]}"));
            propio.UnixFileMode = Modo755;
            Environment.SetEnvironmentVariable("TMPDIR", propio.FullName);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Borrar(propio.FullName);
        }

        private static string? _original;
        private static bool _isPropio;

        // Lo que no es de las pruebas y guarda en TMPDIR su propio estado lleva el TMPDIR con que se lanzaron (o ninguno), no el
        // temporal propio: podman, sin /run/user/<uid> (sin sesión de logind), deja ahí storage-run-<uid>, y dentro del propio
        // impedía borrarlo al salir. Con un TMPDIR dado por quien lanza las pruebas, no cambia nada.
        internal static void ConElTemporalDeQuienLanza(ProcessStartInfo inicio)
        {
            if (!_isPropio)
                return;
            if (_original is { Length: > 0 } original)
                inicio.Environment["TMPDIR"] = original;
            else
                _ = inicio.Environment.Remove("TMPDIR");
        }

        // Solo si quedó vacío: lo que haya dentro lo dejó una prueba y se dice, no se borra a ciegas.
        private static void Borrar(string ruta)
        {
            try
            {
                Directory.Delete(ruta);
            }
            catch (IOException ex)
            {
                Console.Error.WriteLine($"El temporal propio de las pruebas {ruta} no quedó vacío y no se borra: {ex.Message}");
            }
        }
    }
}
