using System.Security.AccessControl;
using System.Security.Principal;
using NativeSsh.Comun;

// Este archivo solo se compila para Windows (NativeSshSistema, Directory.Build.props).
#pragma warning disable CA1416

namespace NativeSsh.Seguridad.Permisos
{
    // Lo de Windows: la ACL del archivo, con el criterio de la bandeja de T (AclPropia): dueño el usuario, SYSTEM o
    // Administradores, y ningún permiso para nadie más. Se comparan SID, no nombres (en un Windows en español los grupos se
    // llaman de otra forma), y el mensaje da la orden de icacls con SID.
    public sealed partial class PermisosArchivo
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "La de Linux usa la instancia (WSL2): las tres implementan el mismo método parcial.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Solo la de Linux lanza procesos (WSL2) que el token pueda cortar.")]
        private partial string? DescribirClaveAbiertaDelSistema(string ruta, CancellationToken token)
        {
            FileSecurity seguridad;
            try
            {
                seguridad = new FileInfo(ruta).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Una clave que no existe se salta en silencio (FabricaConexionSsh.CargarClaves), como en Linux.
                DepuracionInterna.Escribir($"sin ACL de la clave {ruta} (no existe): {ex.GetType().Name}: {ex.Message}");
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PrivilegeNotHeldException)
            {
                // Sin poder leer la ACL no se sabe quién más puede leerla: no se usa (falla cerrado; se mira en cada conexión).
                DepuracionInterna.Escribir($"sin ACL de la clave {ruta}: {ex.GetType().Name}: {ex.Message}");
                return $"no se ha podido leer su ACL de Windows ({ex.GetType().Name}: {ex.Message}). native_ssh no usa una clave sin saber quién más puede leerla (lo vuelve a intentar en cada conexión): díselo al usuario, que puede revisar sus permisos (p. ej. icacls \"{ruta}\").";
            }

            using WindowsIdentity identidad = WindowsIdentity.GetCurrent();
            return identidad.User is { } usuario && AclPropia.BuscarAccesoAjeno(seguridad, usuario) is { } ajeno
                ? $"{AclPropia.DescribirAccesoAjeno(seguridad, usuario)}: otros usuarios de la máquina podrían leerla. native_ssh no la usa ni le cambia los permisos: díselo al usuario, que puede dejarla solo para él (p. ej. {OrdenIcacls(ruta, usuario.Value, ajeno.Sid, ajeno.IsDueno)}, con el SID y no el nombre)."
                : null;
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "La de Linux usa la instancia (WSL2): las tres implementan el mismo método parcial.")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Solo la de Linux lanza procesos (WSL2) que el token pueda cortar.")]
        private partial string? DescribirKnownHostsAbiertoDelSistema(string ruta, CancellationToken token)
        {
            FileSecurity seguridad;
            try
            {
                seguridad = new FileInfo(ruta).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Se borró entre el File.Exists de RevisarKnownHosts y aquí: no hay nada que avisar.
                DepuracionInterna.Escribir($"sin ACL de {ruta} (no existe): {ex.GetType().Name}: {ex.Message}");
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PrivilegeNotHeldException)
            {
                // Sin poder leer la ACL no se sabe si otros lo pueden modificar: se sigue usando y se avisa (ssh_status y log).
                DepuracionInterna.Escribir($"sin ACL de {ruta}: {ex.GetType().Name}: {ex.Message}");
                return $"No se ha podido leer la ACL de Windows del known_hosts {ruta} ({ex.GetType().Name}: {ex.Message}): no se sabe si otros usuarios lo pueden modificar. native_ssh lo sigue usando: díselo al usuario.";
            }

            using WindowsIdentity identidad = WindowsIdentity.GetCurrent();
            return identidad.User is { } usuario && AclPropia.BuscarAccesoAjeno(seguridad, usuario, AclPropia.DerechosEscritura) is { } ajeno
                ? AvisoKnownHosts(ruta, AclPropia.DescribirAccesoAjeno(seguridad, usuario, AclPropia.DerechosEscritura)!, $"se corrige dejándolo solo para el usuario (p. ej. {OrdenIcacls(ruta, usuario.Value, ajeno.Sid, ajeno.IsDueno)}, con el SID y no el nombre)")
                : null;
        }
    }
}
