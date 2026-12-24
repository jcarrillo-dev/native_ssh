using System.Security.AccessControl;
using System.Security.Principal;

// Este archivo solo se compila para Windows (NativeSshSistema, Directory.Build.props).
#pragma warning disable CA1416

namespace NativeSsh.Seguridad
{
    // El criterio de «solo del usuario» de Windows para las claves privadas (SEC), el mismo que comprueba la bandeja de T
    // (BandejaLocal.Windows.cs, con sus propios mensajes): el dueño es el usuario,
    // Administradores (dueño por defecto de lo que crea un administrador; medido en la VM de pruebas) o SYSTEM, y ninguna
    // entrada de la ACL da permisos a nadie más que a ellos (los dos últimos lo pueden todo de todas formas). Se comparan
    // SID, no nombres.
    internal static class AclPropia
    {
        // Los que permiten cambiar un archivo (o su ACL, o borrarlo y crear otro): con ellos, el aviso del known_hosts.
        public const FileSystemRights DerechosEscritura = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes
            | FileSystemRights.WriteAttributes | FileSystemRights.Delete | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership
            | (FileSystemRights)0x40000000 | (FileSystemRights)0x10000000; // GENERIC_WRITE y GENERIC_ALL

        // null si cumple; si no, qué sobra («es de S-1-5-…» o «da permisos a S-1-5-…»). derechos: solo cuentan las entradas
        // que dan alguno de ellos (null: cualquiera).
        public static string? DescribirAccesoAjeno(FileSystemSecurity seguridad, SecurityIdentifier usuario, FileSystemRights? derechos = null) =>
            BuscarAccesoAjeno(seguridad, usuario, derechos) is { } ajeno
                ? ajeno.IsDueno
                    ? $"es de {ajeno.Sid}, que no es el usuario de native_ssh, SYSTEM ni Administradores"
                    : $"da permisos a {ajeno.Sid}, que no es el usuario de native_ssh, SYSTEM ni Administradores"
                : null;

        // Lo primero que sobra: el dueño ("un dueño desconocido" si no se puede leer) o una entrada que da permisos a otro SID.
        public static (string Sid, bool IsDueno)? BuscarAccesoAjeno(FileSystemSecurity seguridad, SecurityIdentifier usuario, FileSystemRights? derechos = null)
        {
            if (seguridad.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier dueno || !IsPropio(dueno, usuario))
                return ((seguridad.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value ?? "un dueño desconocido", true);

            foreach (FileSystemAccessRule regla in seguridad.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
                if (regla.AccessControlType == AccessControlType.Allow && regla.IdentityReference is SecurityIdentifier sid && !IsPropio(sid, usuario)
                    && (derechos is not { } mascara || (regla.FileSystemRights & mascara) != 0))
                    return (sid.Value, false);

            return null;
        }

        // OWNER RIGHTS (S-1-3-4) es el dueño, que ya se ha comprobado que es uno de los tres (medido en la VM: un directorio
        // temporal creado por Python lo lleva en su ACL). También lo usa la bandeja (BandejaLocal.Windows.cs) para sus
        // entradas, después de comprobar el dueño.
        public static bool IsPropio(SecurityIdentifier sid, SecurityIdentifier usuario) =>
            sid == usuario || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.Value == DerechosDelDueno;

        private const string DerechosDelDueno = "S-1-3-4";
    }
}
