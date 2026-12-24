using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Seguridad.Permisos;

namespace NativeSsh.Test.Seguridad.Permisos
{
    // SEC, punto 2, en Windows: el criterio de la bandeja de T (por SID): solo el usuario, SYSTEM y Administradores. Una clave
    // con permisos para Usuarios (S-1-5-32-545) o Todos (S-1-1-0) se rechaza y el mensaje nombra el SID y da icacls con SID.
    [SupportedOSPlatform("windows")]
    public sealed class PermisosArchivoTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_permisos_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        // Un archivo con la ACL protegida (sin herencia) y control total para el usuario y, si se pide, lectura para otro SID.
        private string Archivo(string? otro, FileSystemRights derechos = FileSystemRights.Read)
        {
            string ruta = Path.Combine(_directorio, "clave_" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(ruta, "clave");
            using WindowsIdentity identidad = WindowsIdentity.GetCurrent();
            FileSecurity seguridad = new();
            seguridad.SetOwner(identidad.User!);
            seguridad.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            seguridad.AddAccessRule(new FileSystemAccessRule(identidad.User!, FileSystemRights.FullControl, AccessControlType.Allow));
            if (otro is not null)
                seguridad.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(otro), derechos, AccessControlType.Allow));
            new FileInfo(ruta).SetAccessControl(seguridad);
            return ruta;
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("S-1-5-18", false)]
        [InlineData("S-1-5-32-544", false)]
        [InlineData("S-1-3-4", false)]
        [InlineData("S-1-5-32-545", true)]
        [InlineData("S-1-1-0", true)]
        [InlineData("S-1-5-11", true)]
        public void Clave_SoloElUsuarioSystemYAdministradores(string? otro, bool isRechazada)
        {
            // Arrange
            string ruta = Archivo(otro);

            // Act
            string? motivo = new PermisosArchivo().DescribirClaveAbierta(ruta);

            // Assert
            _ = isRechazada
                ? motivo.Should().Contain(otro!).And.Contain("icacls").And.Contain($"/remove:g \"*{otro}\"").And.Contain("/grant:r \"*S-1-5-")
                : motivo.Should().BeNull();
        }

        // SEC, punto 3: del known_hosts solo se avisa, y solo si otro SID puede modificarlo (leerlo no importa).
        [Theory]
        [InlineData(null, FileSystemRights.Read, false)]
        [InlineData("S-1-5-32-545", FileSystemRights.Read, false)]
        [InlineData("S-1-5-32-545", FileSystemRights.Modify, true)]
        [InlineData("S-1-1-0", FileSystemRights.AppendData, true)]
        [InlineData("S-1-5-32-544", FileSystemRights.FullControl, false)]
        [InlineData("S-1-3-4", FileSystemRights.FullControl, false)]
        public void KnownHosts_SoloAvisaSiOtroPuedeModificarlo(string? otro, FileSystemRights derechos, bool isAviso)
        {
            // Arrange
            string ruta = Archivo(otro, derechos);
            PermisosArchivo permisos = new();

            // Act
            permisos.RevisarKnownHosts([ruta], null);

            // Assert
            string[]? avisos = permisos.Avisos.Listar();
            _ = (avisos?.Length ?? 0).Should().Be(isAviso ? 1 : 0);
            if (isAviso)
                _ = avisos![0].Should().Contain($"El known_hosts {ruta} lo pueden modificar otros usuarios").And.Contain(otro!);
        }

        // Un archivo cuya ACL no puede leer el usuario (OWNER RIGHTS, S-1-3-4, sin READ_CONTROL: quita el permiso implícito
        // del dueño). El directorio es del usuario, así que se puede borrar igual.
        internal static string ArchivoSinAclLegible(string directorio)
        {
            string ruta = Path.Combine(directorio, "sinacl_" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(ruta, "clave");
            using WindowsIdentity identidad = WindowsIdentity.GetCurrent();
            FileSecurity seguridad = new();
            seguridad.SetOwner(identidad.User!);
            seguridad.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            seguridad.AddAccessRule(new FileSystemAccessRule(identidad.User!, FileSystemRights.FullControl, AccessControlType.Allow));
            seguridad.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-3-4"), FileSystemRights.ReadPermissions, AccessControlType.Deny));
            new FileInfo(ruta).SetAccessControl(seguridad);
            return ruta;
        }

        // Sin poder leer la ACL de una clave, no se usa (falla cerrado) y el motivo lo dice; una que no existe se salta.
        [FactAclIlegible]
        public void Clave_AclIlegible_SeRechazaConElMotivo_YLaQueNoExisteSeSalta()
        {
            // Arrange
            string ruta = ArchivoSinAclLegible(_directorio);
            PermisosArchivo permisos = new();

            // Act
            string? motivo = permisos.DescribirClaveAbierta(ruta);
            string? inexistente = permisos.DescribirClaveAbierta(Path.Combine(_directorio, "no_existe"));

            // Assert
            _ = motivo.Should().StartWith("no se ha podido leer su ACL de Windows (UnauthorizedAccessException: ")
                .And.EndWith($"). native_ssh no usa una clave sin saber quién más puede leerla (lo vuelve a intentar en cada conexión): díselo al usuario, que puede revisar sus permisos (p. ej. icacls \"{ruta}\").");
            _ = inexistente.Should().BeNull();
        }

        // Sin poder leer la ACL de un known_hosts, se sigue usando y se avisa.
        [FactAclIlegible]
        public void KnownHosts_AclIlegible_Avisa()
        {
            // Arrange
            string ruta = ArchivoSinAclLegible(_directorio);
            PermisosArchivo permisos = new();

            // Act
            permisos.RevisarKnownHosts([ruta], null);

            // Assert
            string[]? avisos = permisos.Avisos.Listar();
            _ = avisos.Should().ContainSingle().Which.Should().StartWith($"No se ha podido leer la ACL de Windows del known_hosts {ruta} (UnauthorizedAccessException: ")
                .And.EndWith("): no se sabe si otros usuarios lo pueden modificar. native_ssh lo sigue usando: díselo al usuario.");
        }
    }

    // Solo si esta sesión no puede leer la ACL que la prueba hace ilegible. Con el privilegio de copia de seguridad se lee
    // cualquiera, diga lo que diga: la de un administrador que entra por ssh lo trae puesto. Se comprueba con un archivo, como el
    // de la prueba; si falla por otra causa, la prueba corre y es ella quien la dice.
    [SupportedOSPlatform("windows")]
    public sealed class FactAclIlegibleAttribute : FactAttribute
    {
        private static readonly Lazy<string?> Motivo = new(() =>
        {
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_acl_{Guid.NewGuid():N}")).FullName;
            try
            {
                _ = new FileInfo(PermisosArchivoTests.ArchivoSinAclLegible(directorio)).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
                return "Esta sesión lee la ACL de un archivo que se la deniega a su dueño (pasa con SeBackupPrivilege, que trae una sesión ssh de administrador): no hay forma de hacer una ACL ilegible con que probar.";
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"la ACL de la comprobación no se pudo leer, que es lo que la prueba necesita: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
            finally
            {
                Directory.Delete(directorio, recursive: true);
            }
        });

        public override string? Skip
        {
            get => base.Skip ?? Motivo.Value;
            set => base.Skip = value;
        }
    }
}
