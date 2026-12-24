using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Sistema;

// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
#pragma warning disable CA1416

namespace NativeSsh.Herramientas.Transferencia
{
    // Linux: lo libre con statvfs (DriveInfo admite cualquier ruta, no solo la raíz de un montaje, y da f_bavail × f_bsize: sin
    // lo reservado para root) y lo asignado con statx (stx_blocks), que cuenta lo reservado con FALLOC_FL_KEEP_SIZE (lo que
    // hace preallocationSize de .NET) aunque el tamaño no llegue ahí.
    internal static partial class EspacioLocal
    {
        public static partial long? Libres(string directorio)
        {
            DriveInfo disco = new(directorio);
            return disco.TotalSize == 0 ? null : disco.AvailableFreeSpace;
        }

        public static partial long? Asignados(SafeFileHandle archivo) => InteropLinux.TryLeerAsignados(archivo, out long bytes, out int error)
            ? bytes
            : error == 0 ? null : throw new IOException($"statx no pudo leer los bloques del archivo: {Marshal.GetPInvokeErrorMessage(error)}");
    }
}
