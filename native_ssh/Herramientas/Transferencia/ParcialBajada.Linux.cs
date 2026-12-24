using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Sistema;

// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
#pragma warning disable CA1416

namespace NativeSsh.Herramientas.Transferencia
{
    // Linux: FileShare.None es un bloqueo consultivo (flock) que .NET pone al abrir y que sigue en el archivo (no en su nombre)
    // tras renombrarlo; si otro lo tiene, abrir falla con EWOULDBLOCK. Los nombres distinguen mayúsculas.
    internal static partial class ParcialBajada
    {
        private const int ArchivoBloqueado = 11; // EWOULDBLOCK

        // Justo antes de renombrarlo, el nombre tiene que seguir siendo el archivo abierto (TemporalAjenoException). Queda la ventana
        // entre mirarlo y renombrarlo (dos llamadas al sistema): rename no puede exigir un inodo.
        public static partial void Colocar(SafeFileHandle local, string parcial, string rutaLocal, bool isSobrescribir)
        {
            try
            {
                AntesDeRenombrarPrueba.Value?.Invoke(parcial);
                if (!IsMismoArchivo(local, parcial))
                    throw new TemporalAjenoException(parcial);
                File.Move(parcial, rutaLocal, isSobrescribir);
            }
            finally
            {
                local.Dispose();
            }
        }

        // Lo mismo antes de borrarlo: si el nombre ya es otro archivo (el de otra bajada, tras el borrado por nombre de .NET y otra
        // que lo creó), no se borra; lo de esta bajada ya no tiene nombre y desaparece al cerrarlo. Queda la misma ventana.
        public static partial void Borrar(SafeFileHandle local, string parcial)
        {
            try
            {
                AntesDeBorrarPrueba.Value?.Invoke(parcial);
                if (IsMismoArchivo(local, parcial))
                    File.Delete(parcial);
            }
            finally
            {
                local.Dispose();
            }
        }

        public static partial bool IsEnUso(IOException ex) => ex.HResult == ArchivoBloqueado;

        public static partial string NombreComparable(string nombre) => nombre;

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

        public static partial bool IsMismoArchivo(SafeFileHandle local, string parcial) =>
            !InteropLinux.TryLeerIdentidad(local, out InteropLinux.Identidad abierto, out int error)
                ? throw new IOException($"No se pudo leer el inodo del temporal abierto '{parcial}' (statx): {DescribirError(error)}.")
                : InteropLinux.TryLeerIdentidadRuta(parcial, out InteropLinux.Identidad nombrado, out error) ? abierto == nombrado
                : error != InteropLinux.ErrorNoExiste ? throw new IOException($"No se pudo leer el inodo de '{parcial}' (statx): {DescribirError(error)}.")
                : false;

        private static string DescribirError(int error) => error == 0 ? "el núcleo no lo dio" : Marshal.GetPInvokeErrorMessage(error);
    }
}
