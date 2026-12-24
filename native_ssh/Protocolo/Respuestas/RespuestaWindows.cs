namespace NativeSsh.Protocolo.Respuestas
{
    // Windows como destino no está soportado, tenga el shell que tenga: native_ssh necesita bash y sus herramientas
    // suponen la semántica de Linux (permisos, stat, renombrado atómico, sha256sum, rutas, el modo solo lectura). Se reconoce en
    // tres capas, todas antes de ejecutar la orden pedida o nada del usuario (en la 2 y la 3 sí corren el shell de login del
    // servidor con su perfil y la comprobación de native_ssh: hay que hacerla en un bash del servidor):
    // 1. la versión que anuncia el servidor al conectar (IsVersionWindows: "SSH-2.0-OpenSSH_for_Windows_9.5"), medida con
    //    Windows Server 2025 y DefaultShell cmd, PowerShell 5.1 y Git Bash: con ella no se abre ningún canal (ni el del shell,
    //    ni exec, ni sftp), así que no corre ni el perfil de login;
    // 2. en el programa de cada canal exec (ConstructorComandoExec), un bash de Git Bash, MSYS2 o Cygwin por OSTYPE (msys,
    //    cygwin) o por 'uname -s' (MINGW*, MSYS*, CYGWIN*: OSTYPE puede venir del entorno), para un sshd de Cygwin o MSYS2 que
    //    no anuncia esa versión;
    // 3. lo mismo en la captura del shell persistente (ConstructorComando.MarcaIdentidadWindows), antes del primer comando.
    // Por decisión del usuario no se miran rutas como /mnt/c o /c/Windows (el bash de WSL en un Linux es un Linux).
    public static class RespuestaWindows
    {
        // La versión del servidor de OpenSSH for Windows (el port de Microsoft, el de Windows Server y Windows 10/11).
        public const string MarcaVersionServidor = "OpenSSH_for_Windows";

        // Solo el campo de versión del software de la identificación del protocolo ("SSH-<protocolo>-<software> <comentarios>",
        // RFC 4253 4.2): ni un comentario ni el VersionAddendum de otro sshd cuentan.
        public static bool IsVersionWindows(string? versionServidor)
        {
            if (versionServidor is null || !versionServidor.StartsWith("SSH-", StringComparison.Ordinal))
                return false;

            int guion = versionServidor.IndexOf('-', 4);
            return guion > 0 && versionServidor.AsSpan(guion + 1).StartsWith(MarcaVersionServidor, StringComparison.Ordinal);
        }

        // Texto fijo de los mensajes, para reconocerlos donde solo llega el texto.
        public const string MarcaMensaje = "Windows como destino no está soportado";

        public static bool IsMensajeWindows(string? mensaje) => mensaje?.Contains(MarcaMensaje, StringComparison.Ordinal) == true;

        private const string NoSoportado = $"{MarcaMensaje}, tampoco con bash (Git Bash, MSYS2, Cygwin o el de WSL): las herramientas de native_ssh suponen la semántica de Linux (permisos, stat, renombrado atómico, sha256sum, rutas, el modo solo lectura).";

        // Primera capa: el servidor anunció OpenSSH for Windows; no se abre ningún canal (shell, exec ni sftp).
        public static string DescribirServidor(string destino) =>
            $"El servidor {destino} es Windows (OpenSSH for Windows) y {NoSoportado} No se ejecutó nada.";

        // Segunda y tercera capa: el bash del programa de un canal exec o del shell persistente es de Git Bash, MSYS2 o Cygwin. El
        // shell de login del servidor (y su perfil) sí corrió, y el preámbulo de native_ssh que lo comprueba (el del programa del
        // canal exec o la inicialización y la captura del shell): hay que comprobarlo en un bash del servidor.
        public static string DescribirBash(string destino) =>
            $"El servidor {destino} es Windows: su bash es de Git Bash, MSYS2 o Cygwin (OSTYPE cygwin o msys, o uname -s MINGW, MSYS o CYGWIN); {NoSoportado} No se ejecutó la orden pedida ni nada del usuario: solo el shell del servidor que la lanza (con la parte de su perfil que ese shell lea) y la comprobación de native_ssh, que hay que hacer en el bash del servidor para saberlo.";
    }
}
