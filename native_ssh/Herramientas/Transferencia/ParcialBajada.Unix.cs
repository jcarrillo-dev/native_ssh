using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NativeSsh.Herramientas.Transferencia
{
    // macOS y los demás Unix: como en Linux, FileShare.None es un flock que sigue en el archivo tras renombrarlo (EWOULDBLOCK, que
    // en macOS es 35, si otro lo tiene). Los nombres, sin distinguir mayúsculas: lo que viene de serie en macOS (APFS); en un
    // sistema que sí las distingue, dos bajadas a 'A.bin' y 'a.bin' a la vez se rechazan como si fueran la misma, sin daño.
    internal static partial class ParcialBajada
    {
        private const int ArchivoBloqueado = 35; // EWOULDBLOCK (EAGAIN) en macOS

        public static partial void Colocar(SafeFileHandle local, string parcial, string rutaLocal, bool isSobrescribir)
        {
            try
            {
                AntesDeRenombrarPrueba.Value?.Invoke(parcial);
                File.Move(parcial, rutaLocal, isSobrescribir);
            }
            finally
            {
                local.Dispose();
            }
        }

        public static partial void Borrar(SafeFileHandle local, string parcial)
        {
            try
            {
                AntesDeBorrarPrueba.Value?.Invoke(parcial);
                File.Delete(parcial);
            }
            finally
            {
                local.Dispose();
            }
        }

        private const int BloqueoExclusivo = 2; // LOCK_EX
        private const int SinEsperar = 4; // LOCK_NB

        public static partial string? TomarBloqueo(SafeFileHandle local, string parcial)
        {
            int error;
            if (ErrorBloqueoPrueba.Value is { } simulado)
                error = simulado;
            else
            {
                bool isAnadido = false;
                try
                {
                    local.DangerousAddRef(ref isAnadido);
                    error = Flock((int)local.DangerousGetHandle(), BloqueoExclusivo | SinEsperar) == 0 ? 0 : Marshal.GetLastPInvokeError();
                }
                finally
                {
                    if (isAnadido)
                        local.DangerousRelease();
                }
            }

            return error == 0 ? null
                : error == ArchivoBloqueado ? throw new IOException($"El temporal '{parcial}' lo tiene abierto otro (flock: {Marshal.GetPInvokeErrorMessage(error)}).", ArchivoBloqueado)
                : $"flock: {Marshal.GetPInvokeErrorMessage(error)}";
        }

        [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static partial int Flock(int descriptor, int operacion);

        // Límite: en macOS no se compara el inodo (no hay statx, y stat y fstat cambian de disposición entre arquitecturas; sin
        // una máquina con macOS para comprobarlo): la ventana entre el open y el flock de .NET sigue abierta ahí.
        public static partial bool IsMismoArchivo(SafeFileHandle local, string parcial) => true;

        public static partial bool IsEnUso(IOException ex) => ex.HResult == ArchivoBloqueado;

        public static partial string NombreComparable(string nombre) => nombre.ToUpperInvariant();
    }
}
