using NativeSsh.Comun;
using NativeSsh.Configuracion;

namespace NativeSsh.Seguridad.Permisos
{
    // Permisos locales de los archivos que native_ssh usa para autenticarse (SEC). Una clave privada (IdentityFile de la
    // configuración de ssh o NATIVE_SSH_IDENTIDADES) que puedan leer otros usuarios de la máquina se rechaza, como hace
    // OpenSSH («UNPROTECTED PRIVATE KEY FILE»: ignora la clave y sigue con las demás); native_ssh no le cambia los permisos.
    // El criterio es el de OpenSSH (ningún permiso para el grupo ni para otros: máscara 0077), pero se aplica sea quien sea
    // su dueño (OpenSSH solo lo mira si el dueño es el usuario): una clave que otros pueden leer no protege nada. En Windows,
    // el de la bandeja de T: solo pueden tener acceso el usuario, SYSTEM y Administradores, comparando SID (AclPropia).
    // Se comprueba en cada conexión (un stat), antes de abrir la clave: si el usuario la arregla, la siguiente conexión ya la
    // usa sin reiniciar native_ssh; si deja de estar protegida, deja de usarse.
    // Límite: se comprueba la ruta y SSH.NET la abre después; solo quien puede escribir en su directorio podría cambiarla
    // entre medias, y ese ya podría sustituir la clave. FabricaConexionSsh compara la firma (fecha, tamaño y permisos) de
    // antes de comprobarla con la de después de abrirla y, si cambió, no la usa en esa conexión.
    // Un known_hosts que otros pueden modificar (máscara 0022, o en Linux de otro dueño que no es root; en Windows, permiso de
    // escritura en la ACL para otro SID) no se rechaza: se avisa en el log la primera vez y en ssh_status mientras siga así (Avisos). Lo que se protege es la lista de
    // claves de servidores en que se confía: quien pudiera escribirla podría añadir la de un servidor falso.
    // Lo de cada sistema, en PermisosArchivo.<Sistema>.cs (solo se compila el del sistema para el que se compila).
    public sealed partial class PermisosArchivo
    {
        // Los avisos que muestra ssh_status ('avisosSeguridad').
        public AvisosSeguridad Avisos { get; } = new();

        // Olvida lo que se guardó de la primera comprobación (en WSL2, las ACL de Windows de cada archivo): la siguiente
        // vuelve a mirarlo. Para ssh_info(refresh: true).
        public void Refrescar() => RefrescarDelSistema();

        // Lo que guarda cada sistema (solo Linux, por WSL2).
        partial void RefrescarDelSistema();

        // Mira cada known_hosts que existe y actualiza su aviso; los avisos nuevos van al log (si hay logger). token: el de la
        // conexión o la llamada (en WSL2, corta un PowerShell que no responde).
        public void RevisarKnownHosts(ReadOnlySpan<string> rutas, ILogger? logger, CancellationToken token = default)
        {
            foreach (string ruta in rutas)
            {
                string? aviso = File.Exists(ruta) ? DescribirKnownHostsAbiertoDelSistema(ruta, token) : OlvidarAvisosDelSistema(ruta);
                if (!Avisos.Poner("known_hosts " + ruta, aviso))
                    continue;

                // Solo cuando hay un aviso nuevo (se revisa en cada conexión: una línea por conexión llenaba la traza).
                DepuracionInterna.Escribir($"aviso nuevo: {aviso}");
                logger?.KnownHostsAbierto(aviso!);
            }
        }

        private partial string? DescribirKnownHostsAbiertoDelSistema(string ruta, CancellationToken token);

        // Un archivo que ya no existe no tiene avisos de su sistema (en WSL2, el de que está en el disco de Windows): se quitan, y
        // no hay aviso de sus permisos (null).
        private string? OlvidarAvisosDelSistema(string ruta)
        {
            OlvidarAvisosDelSistemaDe(ruta);
            return null;
        }

        // Lo de cada sistema (solo Linux, por WSL2).
        partial void OlvidarAvisosDelSistemaDe(string ruta);

        // El texto del aviso, con lo que lo permite y cómo corregirlo.
        internal static string AvisoKnownHosts(string ruta, string detalle, string correccion) =>
            $"El known_hosts {ruta} lo pueden modificar otros usuarios ({detalle}): no significa que esté comprometido, pero podría estarlo; {correccion}. native_ssh lo sigue usando: díselo al usuario.";

        // null si la clave se puede usar; si no, el motivo (una frase que sigue a «La clave <ruta> no se pudo cargar: »).
        // En la traza solo la clave que no se usa (se mira en cada conexión).
        public string? DescribirClaveAbierta(string ruta, CancellationToken token = default)
        {
            string? motivo = DescribirClaveAbiertaDelSistema(ruta, token);
            if (motivo is not null)
                DepuracionInterna.Escribir($"{ruta}: {motivo}");
            return motivo;
        }

        private partial string? DescribirClaveAbiertaDelSistema(string ruta, CancellationToken token);

        // La orden de icacls (con SID, no nombres) para dejar un archivo solo para el usuario: /inheritance:r quita las entradas
        // heredadas, pero no una explícita del SID que sobra, que se quita con /remove:g; si lo que sobra es el dueño, primero
        // /setowner.
        internal static string OrdenIcacls(string ruta, string usuario, string sidAjeno, bool isDueno) => isDueno
            ? $"icacls \"{ruta}\" /setowner \"*{usuario}\" y después icacls \"{ruta}\" /inheritance:r /grant:r \"*{usuario}:F\""
            : $"icacls \"{ruta}\" /remove:g \"*{sidAjeno}\" y después icacls \"{ruta}\" /inheritance:r /grant:r \"*{usuario}:F\"";

        internal static string Octal(int modo) => Convert.ToString(modo & 0xFFF, 8).PadLeft(4, '0');

        internal static string MotivoModoAbierto(string ruta, int modo) =>
            $"tiene permisos {Octal(modo)} y otros usuarios de la máquina pueden leerla o cambiarla (OpenSSH rechaza igual una clave así: «UNPROTECTED PRIVATE KEY FILE»). native_ssh no la usa ni le cambia los permisos: díselo al usuario, que puede dejarla solo para su dueño con 'chmod 600 {ruta}'.";
    }
}
