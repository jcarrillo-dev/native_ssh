using Microsoft.Win32.SafeHandles;

// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
#pragma warning disable CA1416

namespace NativeSsh.Herramientas.Transferencia
{
    // macOS y los demás Unix: lo libre con statfs/statvfs (DriveInfo admite cualquier ruta); lo asignado no se sabe (.NET no
    // da los bloques de un archivo y struct stat cambia de un sistema a otro): la comprobación del espacio cuenta solo el
    // tamaño del temporal y no se comprueba que la reserva de NATIVE_SSH_RESERVAR_BAJADAS se hiciera.
    internal static partial class EspacioLocal
    {
        public static partial long? Libres(string directorio)
        {
            DriveInfo disco = new(directorio);
            return disco.TotalSize == 0 ? null : disco.AvailableFreeSpace;
        }

        public static partial long? Asignados(SafeFileHandle archivo) => null;
    }
}
