using FluentAssertions;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // El guardián del home real, sobre un directorio temporal que hace de home (nunca sobre el real): detecta lo que la suite
    // puede dejar en el primer nivel y cualquier cambio del historial, sin poner el contenido del historial en el mensaje, y
    // no salta con lo que crea o borra el usuario mientras tanto.
    [Trait("Categoria", "SoloLinux")]
    public sealed class GuardianHomeRealTests : IDisposable
    {
        private const string ContenidoHistorial = "linea_privada_del_usuario\n";

        private readonly string _home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_guardian_{Guid.NewGuid():N}")).FullName;

        public GuardianHomeRealTests()
        {
            File.WriteAllText(Historial, ContenidoHistorial);
            File.WriteAllText(Path.Combine(_home, ".profile"), "x\n");
            _ = Directory.CreateDirectory(Path.Combine(_home, ".config"));
        }

        private string Historial => Path.Combine(_home, ".bash_history");

        public void Dispose() => Directory.Delete(_home, recursive: true);

        private GuardianHomeReal Guardian() => new(_home, Historial);

        [Fact]
        public void SinCambios_NoFalla()
        {
            // Arrange
            GuardianHomeReal guardian = Guardian();

            // Act
            Action comprobar = guardian.Comprobar;

            // Assert
            _ = guardian.Cambios().Should().BeNull();
            _ = comprobar.Should().NotThrow();
        }

        // Los nombres que dejaban en el home real las pruebas de escrituras relativas y con '~' sin directorio fijado cuando
        // una regresión las dejaba escribir, con los nombres de prueba de ahora (prefijo ns_), un temporal del producto y una
        // subida a medias.
        [Theory]
        [InlineData("ns_relativo.txt")]
        [InlineData("ns_vuelta.txt")]
        [InlineData("ns_hu_til_84bd729431c34b97baf56cf25374543f.txt")]
        [InlineData(".ns_relativo.txt.tmp.Ab12Cd")]
        [InlineData(".ns_escritura.XyZ123")]
        [InlineData(".a.bin.3f2a.parcial")]
        [InlineData("NativeSsh-salidas")]
        public void ArchivoNuevoDeLaSuite_Falla(string nombre)
        {
            // Arrange
            GuardianHomeReal guardian = Guardian();
            File.WriteAllText(Path.Combine(_home, nombre), "x\n");

            // Act
            Action comprobar = guardian.Comprobar;

            // Assert
            _ = comprobar.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(nombre);
        }

        [Fact]
        public void DirectorioDeLaSuiteQueDesaparece_Falla()
        {
            // Arrange
            string previo = Directory.CreateDirectory(Path.Combine(_home, "ns_previo")).FullName;
            GuardianHomeReal guardian = Guardian();
            Directory.Delete(previo);

            // Act
            string? cambios = guardian.Cambios();

            // Assert
            _ = cambios.Should().Contain("desaparecidos").And.Contain("ns_previo");
        }

        // Lo que hace el usuario mientras corre la suite (un temporal de su editor, un archivo nuevo de otra herramienta, uno
        // que borra) no es de la suite.
        [Fact]
        public void CambiosAjenosALaSuite_NoFallan()
        {
            // Arrange
            GuardianHomeReal guardian = Guardian();
            File.WriteAllText(Path.Combine(_home, ".viminfo.tmp"), "x\n");
            File.WriteAllText(Path.Combine(_home, ".lesshst"), "x\n");
            File.Delete(Path.Combine(_home, ".profile"));

            // Act
            string? cambios = guardian.Cambios();

            // Assert
            _ = cambios.Should().BeNull();
        }

        [Theory]
        [InlineData("anexado")]
        [InlineData("recortado")]
        [InlineData("mismo tamaño")]
        [InlineData("borrado")]
        public void HistorialQueCambia_FallaSinPonerSuContenido(string caso)
        {
            // Arrange
            GuardianHomeReal guardian = Guardian();
            switch (caso)
            {
                case "anexado":
                    File.AppendAllText(Historial, "__ns_rc=0\n");
                    break;
                case "recortado":
                    File.WriteAllText(Historial, ContenidoHistorial[..4]);
                    break;
                case "mismo tamaño":
                    File.WriteAllText(Historial, new string('z', ContenidoHistorial.Length - 1) + "\n");
                    break;
                default:
                    File.Delete(Historial);
                    break;
            }

            // Act
            Action comprobar = guardian.Comprobar;

            // Assert
            string mensaje = comprobar.Should().Throw<InvalidOperationException>().Which.Message;
            _ = mensaje.Should().Contain(".bash_history cambió").And.NotContain("linea_privada").And.NotContain("__ns_rc");
        }

        [Fact]
        public void HistorialQueAparece_Falla()
        {
            // Arrange
            File.Delete(Historial);
            GuardianHomeReal guardian = Guardian();
            File.WriteAllText(Historial, "#centinela\n");

            // Act
            string? cambios = guardian.Cambios();

            // Assert
            _ = cambios.Should().Contain("antes no existe").And.NotContain("centinela");
        }

        // Con un HOME temporal (como en las tandas, env -i HOME=…), el guardián del usuario vigila también el home de su cuenta
        // en passwd, que es adonde va lo que se salta la biblioteca de los homes de prueba (medido aparte con getent).
        [Fact]
        public void DelUsuario_VigilaTambienElHomeDePasswd()
        {
            // Arrange
            System.Diagnostics.ProcessStartInfo inicio = new("/usr/bin/getent", ["passwd", Environment.UserName]) { RedirectStandardOutput = true };
            using System.Diagnostics.Process getent = System.Diagnostics.Process.Start(inicio)!;
            string passwd = getent.StandardOutput.ReadToEnd().Trim().Split(':')[5];
            getent.WaitForExit();

            // Act
            IReadOnlyList<string> vigilados = GuardianHomeReal.DelUsuario().Directorios;

            // Assert
            _ = vigilados.Should().Contain(passwd).And.Contain(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).And.OnlyHaveUniqueItems();
        }

        // Con dos homes, un cambio en el segundo también se ve.
        [Fact]
        public void DosHomes_UnNombreNuevoEnElSegundo_LoDice()
        {
            // Arrange
            string segundo = Directory.CreateDirectory(Path.Combine(_home, "segundo")).FullName;
            GuardianHomeReal guardian = new([_home, segundo]);
            File.WriteAllText(Path.Combine(segundo, "ns_dejado"), "x");

            // Act
            string? cambios = guardian.Cambios();

            // Assert
            _ = cambios.Should().Contain($"nuevos en {segundo}: ns_dejado");
        }
    }
}
