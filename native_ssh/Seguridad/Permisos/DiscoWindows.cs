namespace NativeSsh.Seguridad.Permisos
{
    // En WSL2, si una ruta está en un montaje del disco de Windows (9p de drvfs, o drvfs), con o sin la opción 'metadata'. Ahí
    // los permisos de Linux no protegen frente a los demás usuarios de Windows (sin 'metadata' son ficticios; con ella valen
    // dentro de WSL, pero no cambian la ACL de Windows), y native_ssh no deja ahí lo suyo: el archivo de la passphrase o del
    // token (FicheroSecreto) y la bandeja de las transferencias. Decisión: rechazarlo con el motivo y no
    // leer su ACL como con las claves. Las claves se comparten de verdad con Windows (su OpenSSH) y su ACL se comprueba
    // (PermisosArchivo); estos archivos son solo de native_ssh, su ruta la elige quien lo configura, y desde Windows se llega
    // al sistema de archivos de Linux por \\wsl.localhost\<distribución>\…: comprobar su ACL costaría PowerShell (un segundo
    // o más), una carrera entre la ACL por ruta y el archivo ya abierto, y la semántica de las ACL de un directorio para la
    // bandeja, para un caso que no hace falta. Lo de cada sistema, en DiscoWindows.<Sistema>.cs (fuera de Linux, nunca).
    internal static partial class DiscoWindows
    {
        // Para las pruebas: sustituye la detección en el flujo asíncrono de la prueba (AsyncLocal: no afecta a otras).
        internal static readonly AsyncLocal<Func<string, bool>?> SustitutoParaPruebas = new();

        public static bool IsDiscoWindows(string ruta) => SustitutoParaPruebas.Value is { } sustituto ? sustituto(ruta) : IsDiscoWindowsDelSistema(ruta);

        private static partial bool IsDiscoWindowsDelSistema(string ruta);

        // El final de los mensajes: por qué no se usa y qué hacer. que: «el fichero de la passphrase», «la bandeja»…
        public static string Motivo(string que, string ruta, string arreglo) =>
            $"{que} ({ruta}) está en el disco de Windows (WSL2): ahí, con o sin la opción metadata, sus permisos de Linux no lo protegen frente a los demás usuarios de Windows (cuenta su ACL), y native_ssh no lo usa. {arreglo}; desde Windows se llega al sistema de archivos de Linux por \\\\wsl.localhost\\<distribución>\\….";
    }
}
