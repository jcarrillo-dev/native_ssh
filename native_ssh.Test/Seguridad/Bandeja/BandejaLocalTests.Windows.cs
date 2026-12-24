using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Seguridad.Bandeja;

namespace NativeSsh.Test.Seguridad.Bandeja
{
    // Lo de Windows de la bandeja (BandejaLocal.Windows.cs; solo se compila para Windows y se ejecuta en Windows): los
    // directorios se crean con una ACL protegida solo del usuario, uno que da permisos a otros no se usa, y no se siguen
    // uniones ni enlaces simbólicos.
    [SupportedOSPlatform("windows")]
    public sealed class BandejaLocalWindowsTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_bandeja_{Guid.NewGuid():N}")).FullName;

        // Una unión se borra sin recorrerla (Directory.Delete recursivo falla sobre ella).
        public void Dispose()
        {
            foreach (string union in Directory.GetDirectories(_directorio))
                if ((File.GetAttributes(union) & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(union);
            Directory.Delete(_directorio, recursive: true);
        }

        private BandejaLocal Bandeja(string nombre = "bandeja") => BandejaLocal.Crear(Path.Combine(_directorio, nombre), Path.GetTempPath(), Environment.UserName);

        private static SecurityIdentifier Usuario()
        {
            using WindowsIdentity identidad = WindowsIdentity.GetCurrent();
            return identidad.User!;
        }

        [Fact]
        public void Asegurar_CreaLosDirectoriosConUnaAclProtegidaSoloDelUsuario()
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();

            // Act
            bandeja.Asegurar();

            // Assert
            foreach (string ruta in (string[])[bandeja.Raiz, bandeja.Envio, bandeja.Recepcion])
            {
                DirectorySecurity seguridad = new DirectoryInfo(ruta).GetAccessControl();
                _ = seguridad.GetOwner(typeof(SecurityIdentifier)).Should().Be(Usuario(), ruta);
                _ = seguridad.AreAccessRulesProtected.Should().BeTrue(ruta);
                foreach (FileSystemAccessRule regla in seguridad.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                    _ = regla.IdentityReference.Should().Be(Usuario(), ruta);
            }
        }

        // OWNER RIGHTS (S-1-3-4) es el dueño: un directorio solo del usuario que además lo lleva (como el de tempfile.mkdtemp
        // de Python) se usa, con el mismo criterio que las claves (AclPropia).
        [Fact]
        public void Asegurar_ConLaBaseSoloDelUsuarioMasOwnerRights_LaUsa()
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();
            DirectorySecurity seguridad = new();
            seguridad.SetOwner(Usuario());
            seguridad.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            seguridad.AddAccessRule(new FileSystemAccessRule(Usuario(), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            seguridad.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-3-4"), FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(bandeja.Raiz).Create(seguridad);

            // Act
            Action asegurar = bandeja.Asegurar;

            // Assert
            _ = asegurar.Should().NotThrow();
        }

        // El error no habla de borrarla: puede ser una carpeta con archivos del usuario.
        [Fact]
        public void Asegurar_ConLaBaseAbiertaATodos_NoLaUsa()
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();
            DirectoryInfo base_ = Directory.CreateDirectory(bandeja.Raiz);
            DirectorySecurity seguridad = base_.GetAccessControl();
            seguridad.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            base_.SetAccessControl(seguridad);

            // Act
            Action asegurar = bandeja.Asegurar;

            // Assert
            string mensaje = asegurar.Should().Throw<NativeSshException>().WithMessage("*da permisos a S-1-1-0*").Which.Message;
            _ = mensaje.Should().Contain($"Define {BandejaLocal.Variable} con otra ruta: si no existe").And.NotContainAny("Bórral", "bórral", "rmdir");
        }

        [Fact]
        public void Asegurar_ConLaBaseComoUnion_NoLaUsa()
        {
            // Arrange: una unión (no exige privilegios, a diferencia de un enlace simbólico).
            string real = Directory.CreateDirectory(Path.Combine(_directorio, "real")).FullName;
            BandejaLocal bandeja = Bandeja("union");
            using System.Diagnostics.Process mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", bandeja.Raiz, real]) { RedirectStandardOutput = true })!;
            mklink.WaitForExit();

            // Act
            Action asegurar = bandeja.Asegurar;

            // Assert
            _ = asegurar.Should().Throw<NativeSshException>().WithMessage("*unión o un enlace simbólico*");
            _ = Directory.Exists(Path.Combine(real, "send")).Should().BeFalse();
        }

        [Theory]
        [InlineData("..\\a.bin", "*sale de la bandeja*")]
        [InlineData("sub\\..\\..\\a.bin", "*sale de la bandeja*")]
        [InlineData(".", "*es la propia bandeja*")]
        [InlineData("sub\\..", "*es la propia bandeja*")]
        [InlineData("C:\\Windows\\win.ini", "*ruta absoluta*")]
        [InlineData("C:a.bin", "*ruta absoluta*")]
        [InlineData("\\\\servidor\\recurso\\a.bin", "*ruta absoluta*")]
        [InlineData("sub\\", "*termina en un separador*")]
        public void Resolver_RechazaLoQueNoEsUnNombreDentroDeLaBandeja(string nombre, string mensaje)
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();
            bandeja.Asegurar();

            // Act
            Action resolver = () => bandeja.Resolver(bandeja.Recepcion, nombre, "nombreLocal", isCrearDirectorios: true);

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().WithMessage(mensaje);
        }

        [Fact]
        public void Resolver_ConSeparadoresDeWindows_ResuelveDentroYCreaLosIntermedios()
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();
            bandeja.Asegurar();

            // Act
            string ruta = bandeja.Resolver(bandeja.Recepcion, "a\\b/..\\c.bin", "nombreLocal", isCrearDirectorios: true);

            // Assert
            _ = ruta.Should().Be(Path.Combine(bandeja.Recepcion, "a", "c.bin"));
            _ = Directory.Exists(Path.Combine(bandeja.Recepcion, "a")).Should().BeTrue();
        }

        [Fact]
        public void AbrirParaLeer_UnArchivoRegular_DaSuTamanoYUnDirectorioEsUnError()
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();
            bandeja.Asegurar();
            File.WriteAllBytes(Path.Combine(bandeja.Envio, "a.bin"), new byte[321]);
            _ = Directory.CreateDirectory(Path.Combine(bandeja.Envio, "d"));

            // Act
            using Microsoft.Win32.SafeHandles.SafeFileHandle descriptor = BandejaLocal.AbrirParaLeer(Path.Combine(bandeja.Envio, "a.bin"), "a.bin", out long tamano);
            Action directorio = () => BandejaLocal.AbrirParaLeer(Path.Combine(bandeja.Envio, "d"), "d", out _).Dispose();

            // Assert
            _ = tamano.Should().Be(321);
            _ = directorio.Should().Throw<NativeSshException>().WithMessage("*es un directorio*");
        }
    }
}
