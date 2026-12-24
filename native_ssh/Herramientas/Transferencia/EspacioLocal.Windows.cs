using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NativeSsh.Herramientas.Transferencia
{
    // Windows: lo libre con GetDiskFreeSpaceExW sobre el propio directorio (DriveInfo lo reduciría a la raíz de la unidad: no
    // vería un volumen montado en una carpeta ni admite rutas UNC), lo que queda para el usuario con su cuota de disco; lo
    // asignado con GetFileInformationByHandleEx (FILE_STANDARD_INFO.AllocationSize), que cuenta lo reservado con
    // FileAllocationInfo (lo que hace preallocationSize de .NET) y, en una carpeta comprimida, lo que ocupa comprimido.
    internal static partial class EspacioLocal
    {
        private const int InformacionEstandar = 1; // FileStandardInfo

        public static partial long? Libres(string directorio) =>
            GetDiskFreeSpaceEx(Path.EndsInDirectorySeparator(directorio) ? directorio : directorio + Path.DirectorySeparatorChar, out ulong paraElUsuario, out _, out _)
                ? checked((long)paraElUsuario)
                : throw new IOException($"No se pudo leer el espacio libre de {directorio}: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");

        public static partial long? Asignados(SafeFileHandle archivo) =>
            GetFileInformationByHandleEx(archivo, InformacionEstandar, out EstandarArchivo informacion, (uint)Marshal.SizeOf<EstandarArchivo>())
                ? informacion.Asignado
                : throw new IOException($"No se pudo leer lo asignado al archivo: {Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError())}");

        // FILE_STANDARD_INFO: AllocationSize y EndOfFile (LARGE_INTEGER), NumberOfLinks (DWORD), DeletePending y Directory
        // (BOOLEAN, un byte).
        [StructLayout(LayoutKind.Sequential)]
        private struct EstandarArchivo
        {
            public long Asignado;
            public long Fin;
            public uint Enlaces;
            public byte Borrando;
            public byte Directorio;
        }

        [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetDiskFreeSpaceEx(string directorio, out ulong libresParaElUsuario, out ulong total, out ulong libres);

        [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool GetFileInformationByHandleEx(SafeFileHandle archivo, int clase, out EstandarArchivo informacion, uint tamano);
    }
}
