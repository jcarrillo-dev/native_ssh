using Microsoft.Win32.SafeHandles;

namespace NativeSsh.Herramientas.Transferencia
{
    // El espacio del disco de la bandeja local en ssh_download_file: lo libre para el usuario en el sistema de archivos de un
    // directorio y lo que el sistema tiene asignado a un archivo abierto (también lo reservado más allá de su tamaño, que su
    // tamaño no muestra). Lo de cada sistema, en EspacioLocal.Linux.cs, .Unix.cs y .Windows.cs. null cuando el sistema no lo dice.
    internal static partial class EspacioLocal
    {
        // Bytes libres para el usuario del proceso en el sistema de archivos de 'directorio' (sin los reservados para root; en
        // Windows, con su cuota de disco). null si el sistema de archivos no dice su tamaño (ramfs y otros dan 0 de total y 0
        // libres): no hay con qué comparar. Un error al leerlo se lanza (IOException).
        public static partial long? Libres(string directorio);

        // Bytes que el sistema de archivos tiene asignados al archivo abierto, también lo reservado más allá de su tamaño. null si
        // este sistema no lo dice (macOS y los demás Unix: .NET no da los bloques de un archivo). Un error al leerlo se lanza.
        public static partial long? Asignados(SafeFileHandle archivo);
    }
}
