using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Comun;
using NativeSsh.Sistema;

// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
#pragma warning disable CA1416

namespace NativeSsh.Ssh
{
    // Lo de Linux de 'ssh -G': los archivos que lee ssh sin -F y si se pueden leer.
    public sealed partial class ResolutorConfiguracionSsh
    {
        // Como ssh, con el directorio personal de la base de usuarios y no con $HOME.
        static partial void ArchivosPorDefectoDelSistema(ref string[] archivos) => archivos = ArchivosDe(InteropLinux.DirectorioPersonal());

        // Sin él (el usuario no está en la base, o no respondió) no se sabe qué archivo mirar, y ssh puede haberlo leído.
        internal static string[] ArchivosDe(string? personal) => personal is not null
            ? [$"{personal}/.ssh/config", "/etc/ssh/ssh_config"]
            : throw new NativeSshException($"{SinDirectorioPersonal}: no se puede saber qué configuración lee ssh (para el modo solo lectura). Si no se usa, NATIVE_SSH_CONFIG_SSH=none.") { ConfiguracionIlegible = SinDirectorioPersonal };

        private const string SinDirectorioPersonal = "la base de usuarios del sistema no da el directorio personal de quien ejecuta native_ssh";

        // Un archivo regular se abre, como hará ssh: sus permisos no lo dicen todo (una ACL, SELinux, un NFS). Lo que no lo es no se abre
        // para mirarlo: '/dev/null' vale como configuración vacía, y a quien escribe en una FIFO se le cerraría el otro lado.
        static partial void MotivoIlegibleDelSistema(string archivo, ref string? motivo)
        {
            if (!InteropLinux.TryLeerEstadoRuta(archivo, out InteropLinux.Estado estado, out int error, isSeguirEnlace: true))
            {
                bool isAusente = error is InteropLinux.ErrorNoExiste or InteropLinux.ErrorNoDirectorio;
                motivo = !isAusente ? NoSePuedeLeer(error)
                    : IsEnlaceRoto(archivo) ? "es un enlace roto"
                    : Path.GetDirectoryName(archivo) is { Length: > 0 } directorio && IsEnlaceRoto(directorio) ? "está en un directorio que es un enlace roto"
                    : null;
                return;
            }

            int tipo = estado.Modo & InteropLinux.TipoMascara;
            if (tipo == InteropLinux.TipoDirectorio)
                motivo = "es un directorio";
            else if (tipo == InteropLinux.TipoFichero)
            {
                using SafeFileHandle abierto = InteropLinux.Abrir(archivo, out int errorAlAbrir);
                motivo = abierto.IsInvalid ? NoSePuedeLeer(errorAlAbrir) : null;
            }
        }

        static partial void VersionDelSistema(string archivo, ref string version) => version = InteropLinux.LeerVersionRuta(archivo).ToString();

        private static string NoSePuedeLeer(int error) => $"no se puede leer ({(error == 0 ? "el núcleo no da su tipo" : Marshal.GetPInvokeErrorMessage(error))})";

        // Un enlace que está, y lo que hay al otro lado, no.
        private static bool IsEnlaceRoto(string ruta) =>
            InteropLinux.TryLeerEstadoRuta(ruta, out InteropLinux.Estado estado, out _)
            && (estado.Modo & InteropLinux.TipoMascara) == InteropLinux.TipoEnlace
            && !InteropLinux.TryLeerEstadoRuta(ruta, out _, out _, isSeguirEnlace: true);
    }
}
