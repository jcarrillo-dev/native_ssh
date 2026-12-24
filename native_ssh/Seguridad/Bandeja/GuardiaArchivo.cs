namespace NativeSsh.Seguridad.Bandeja
{
    // La guardia de los archivos locales de ssh_logs y el barrido que la respeta, con un bloqueo
    // propio y no el de .NET (que solo falla con EWOULDBLOCK, ignora los demás errores de flock y se puede desactivar con
    // DOTNET_SYSTEM_IO_DISABLEFILELOCKING): lo de cada sistema, en GuardiaArchivo.Linux.cs, .Unix.cs y .Windows.cs.
    // - AbrirGuardia: el archivo abierto para leer, con un bloqueo compartido mientras la sesión lo tenga.
    // - BorrarSiLibre: lo borra solo si consigue un bloqueo exclusivo sin esperar; ante cualquier error, no lo borra.
    internal static partial class GuardiaArchivo
    {
        public static partial FileStream AbrirGuardia(string ruta);

        public static partial bool BorrarSiLibre(string ruta);
    }
}
