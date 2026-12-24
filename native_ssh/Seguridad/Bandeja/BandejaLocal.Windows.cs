using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Comun;

// Este archivo solo se compila para Windows (NativeSshSistema, Directory.Build.props): las API de Windows que usa no llegan
// nunca a un binario de otro sistema.
#pragma warning disable CA1416

namespace NativeSsh.Seguridad.Bandeja
{
    // Lo de Windows de la bandeja: %TEMP% ya es del perfil del usuario. Los directorios se crean con una ACL protegida (sin
    // heredar la del padre) que da control total solo al usuario; uno que ya exista debe ser suyo (o de Administradores o
    // SYSTEM) y no dar permisos a nadie más que a él, a SYSTEM y a los Administradores (que lo tienen todo de todas formas), además de
    // OWNER RIGHTS, que es el dueño. Una unión o un enlace simbólico
    // (punto de reanálisis) no se usa como directorio ni como archivo. El archivo de la subida se comprueba justo antes de
    // abrirlo: dentro de un directorio solo del usuario, solo él podría cambiarlo entre medias.
    public sealed partial class BandejaLocal
    {
        private static partial void AsegurarDirectorioPropio(string ruta, bool isComprobarPadre)
        {
            DirectoryInfo info = new(ruta);
            if (File.Exists(ruta))
                throw new NativeSshException($"{ruta} existe y no es un directorio: no se puede usar como bandeja.");

            if (!info.Exists)
            {
                try
                {
                    CrearDirectorioPropio(ruta);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Relanza con el motivo.
                    DepuracionInterna.Escribir($"no se pudo crear la bandeja {ruta}: {ex.GetType().Name}: {ex.Message}");
                    throw new NativeSshException($"No se pudo crear el directorio de la bandeja {ruta}: {ex.Message}");
                }

                info.Refresh();
            }

            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new NativeSshException($"El directorio de la bandeja {ruta} es una unión o un enlace simbólico: no se usa. Define {Variable} con otra ruta.");

            using WindowsIdentity identidad = WindowsIdentity.GetCurrent();
            SecurityIdentifier usuario = identidad.User ?? throw new NativeSshException("No se pudo saber el SID del usuario de native_ssh para comprobar la bandeja.");
            DirectorySecurity seguridad = info.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
            // No habla de borrarla: puede tener archivos del usuario y quien lee el error es un modelo. Ni con «rmdir», que en PowerShell es
            // Remove-Item: pregunta, y con Intro borra también lo de dentro (medido en la VM de pruebas).
            const string Arreglo = $" Define {Variable} con otra ruta: si no existe, native_ssh la crea con permisos solo para tu usuario.";
            // Dueño: el usuario o, si es administrador, el grupo Administradores (dueño por defecto de lo que crea un administrador
            // en Windows; medido en la VM de pruebas), o SYSTEM: los dos pueden cambiar la ACL de todas formas.
            if (seguridad.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier dueno || (dueno != usuario && !dueno.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) && !dueno.IsWellKnown(WellKnownSidType.LocalSystemSid)))
                throw new NativeSshException($"El directorio de la bandeja {ruta} no es del usuario de native_ssh: no se usa.{Arreglo}");

            // Las entradas, con el criterio de las claves (AclPropia.IsPropio): el usuario, SYSTEM, Administradores u OWNER RIGHTS
            // (S-1-3-4, el dueño, que ya se ha comprobado; lo lleva p. ej. un directorio temporal creado por Python).
            foreach (FileSystemAccessRule regla in seguridad.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
                if (regla.AccessControlType == AccessControlType.Allow && regla.IdentityReference is SecurityIdentifier sid && !AclPropia.IsPropio(sid, usuario))
                    throw new NativeSshException($"El directorio de la bandeja {ruta} da permisos a {sid.Value}, que no es el usuario de native_ssh: otros usuarios podrían ver o cambiar lo que contiene.{Arreglo}");
        }

        private static partial void CrearDirectorioPropio(string ruta)
        {
            using WindowsIdentity identidad = WindowsIdentity.GetCurrent();
            SecurityIdentifier usuario = identidad.User ?? throw new NativeSshException("No se pudo saber el SID del usuario de native_ssh para crear la bandeja.");
            DirectorySecurity seguridad = new();
            seguridad.SetOwner(usuario);
            seguridad.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            seguridad.AddAccessRule(new FileSystemAccessRule(usuario, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(ruta).Create(seguridad);
        }

        private static partial SafeFileHandle AbrirSinSeguir(string ruta, string nombre, out long tamano)
        {
            FileInfo info = new(ruta);
            if (!info.Exists)
                throw new NativeSshException(Directory.Exists(ruta) ? $"'{nombre}' en la bandeja de envío es un directorio: solo se suben archivos." : $"No existe '{nombre}' en la bandeja de envío ({ruta}). Copia allí el archivo que quieras subir.");
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new NativeSshException($"'{nombre}' en la bandeja de envío es un enlace simbólico o no es un archivo regular: no se siguen enlaces. Copia allí el archivo real.");

            SafeFileHandle descriptor = File.OpenHandle(ruta, FileMode.Open, FileAccess.Read, FileShare.Read);
            tamano = RandomAccess.GetLength(descriptor);
            return descriptor;
        }

        // En Windows no hay FIFOs en el sistema de archivos: basta con que no sea un enlace ni un dispositivo.
        public static partial SafeFileHandle? AbrirBaseBajada(string ruta)
        {
            FileInfo info = new(ruta);
            return !info.Exists || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ? null : File.OpenHandle(ruta, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        public static partial FileStream CrearEfimero(string directorio) => new(Path.Combine(directorio, $".ns_{Guid.NewGuid():N}"), new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.DeleteOnClose,
            BufferSize = 0
        });

        public static partial FileStreamOptions OpcionesArchivoNuevo(FileMode modo) => new()
        {
            Mode = modo,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None
        };
    }
}
