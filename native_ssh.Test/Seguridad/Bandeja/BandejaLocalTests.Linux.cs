using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Seguridad.Bandeja
{
    // Bandejas locales de ssh_upload_file y ssh_download_file en Linux: directorios solo del usuario (0700 y dueño
    // comprobados con statx sin seguir enlaces), nombres relativos sin salir de la bandeja, sin enlaces intermedios, y el
    // archivo de la subida abierto con O_NOFOLLOW y comprobado en el descriptor.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class BandejaLocalTests : IDisposable
    {
        private const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_bandeja_{Guid.NewGuid():N}")).FullName;

        public void Dispose()
        {
            _ = BashLocal.Ejecutar($"chmod -R u+rwx '{_directorio}' 2>/dev/null; true");
            try
            {
                Directory.Delete(_directorio, recursive: true);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _ = SudoSimulado.ComoRoot("rm -rf -- \"$1\"", _directorio);
            }
        }

        private BandejaLocal Bandeja(string nombre = "bandeja") => BandejaLocal.Crear(Path.Combine(_directorio, nombre), Path.GetTempPath(), Environment.UserName);

        [Fact]
        public void Asegurar_CreaLaBaseYSendYRecvSoloDelUsuario()
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();

            // Act
            bandeja.Asegurar();

            // Assert
            foreach (string ruta in (string[])[bandeja.Raiz, bandeja.Envio, bandeja.Recepcion])
                _ = File.GetUnixFileMode(ruta).Should().Be(SoloDueno, ruta);
        }

        [Fact]
        public void PorDefecto_EsElTemporalDelSistemaConElUsuario()
        {
            // Act
            BandejaLocal bandeja = BandejaLocal.Crear(null, "/tmp/x", "ana");

            // Assert
            _ = bandeja.Raiz.Should().Be("/tmp/x/native_ssh-ana");
            _ = bandeja.IsPorDefecto.Should().BeTrue();
        }

        [Theory]
        [InlineData("relativa/bandeja")]
        public void Variable_ConRutaRelativa_EsUnError(string valor)
        {
            // Act
            Action crear = () => BandejaLocal.Crear(valor, "/tmp", "ana");

            // Assert
            _ = crear.Should().Throw<NativeSshException>().WithMessage("*no es una ruta absoluta*");
        }

        [Theory]
        [InlineData("")]
        [InlineData("..")]
        [InlineData("a/b")]
        public void PorDefecto_ConUnUsuarioQueNoSirveDeNombre_EsUnError(string usuario)
        {
            // Act
            Action crear = () => BandejaLocal.Crear(null, "/tmp", usuario);

            // Assert
            _ = crear.Should().Throw<NativeSshException>().WithMessage("*no sirve para el directorio de la bandeja*");
        }

        [Fact]
        public void Asegurar_ConLaBaseYaExistenteSinSer0700_NoLaUsaNiLaCambia()
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();
            _ = Directory.CreateDirectory(bandeja.Raiz);
            File.SetUnixFileMode(bandeja.Raiz, SoloDueno | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            // Act
            Action asegurar = bandeja.Asegurar;

            // Assert
            _ = asegurar.Should().Throw<NativeSshException>().WithMessage("*permisos 0755, no 0700*chmod 700*");
            _ = File.GetUnixFileMode(bandeja.Raiz).Should().NotBe(SoloDueno);
        }

        [Fact]
        public void Asegurar_ConLaBaseEnlazadaAOtroDirectorio_NoLaUsa()
        {
            // Arrange
            string real = Directory.CreateDirectory(Path.Combine(_directorio, "real")).FullName;
            File.SetUnixFileMode(real, SoloDueno);
            BandejaLocal bandeja = Bandeja("enlace");
            _ = File.CreateSymbolicLink(bandeja.Raiz, real);

            // Act
            Action asegurar = bandeja.Asegurar;

            // Assert
            _ = asegurar.Should().Throw<NativeSshException>().WithMessage("*es un enlace simbólico*");
            _ = Directory.Exists(Path.Combine(real, "send")).Should().BeFalse();
        }

        [Fact]
        public void Asegurar_ConLaBaseDeOtroUsuario_NoLaUsa()
        {
            SudoSimulado.ExigirOtrosUsuarios();

            // Arrange: un directorio 0700 de otro uid (el "root" de la simulación lo crea y se lo da al uid 1 del espacio).
            BandejaLocal bandeja = Bandeja();
            _ = SudoSimulado.ComoRoot("mkdir -m 700 -- \"$1\" && chown 1:1 -- \"$1\"", bandeja.Raiz);

            // Act
            Action asegurar = bandeja.Asegurar;

            // Assert
            _ = asegurar.Should().Throw<NativeSshException>().WithMessage("*es del usuario con uid*no del que ejecuta native_ssh*");
        }

        [Fact]
        public void Asegurar_PorDefecto_ConUnTemporalAjenoSinStickyYEscribiblePorTodos_NoLoUsa()
        {
            SudoSimulado.ExigirOtrosUsuarios();

            // Arrange
            string temporal = Path.Combine(_directorio, "tmp_ajeno");
            _ = SudoSimulado.ComoRoot("mkdir -m 777 -- \"$1\" && chown 1:1 -- \"$1\" && chmod 777 -- \"$1\"", temporal);
            BandejaLocal bandeja = BandejaLocal.Crear(null, temporal, Environment.UserName);

            // Act
            Action asegurar = bandeja.Asegurar;

            // Assert
            _ = asegurar.Should().Throw<NativeSshException>().WithMessage("*no tiene el bit sticky ni es tuyo*");
        }

        [Theory]
        [InlineData("a.bin", "a.bin")]
        [InlineData("sub/../a.bin", "a.bin")]
        [InlineData("./sub/./b.bin", "sub/b.bin")]
        public void Resolver_ResuelvePuntosSinSalir(string nombre, string esperado)
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();
            bandeja.Asegurar();

            // Act
            string ruta = bandeja.Resolver(bandeja.Recepcion, nombre, "nombreLocal", isCrearDirectorios: true);

            // Assert
            _ = ruta.Should().Be(Path.Combine(bandeja.Recepcion, esperado));
        }

        [Theory]
        [InlineData("../a.bin", "*sale de la bandeja*")]
        [InlineData("sub/../../send/a.bin", "*sale de la bandeja*")]
        [InlineData("..", "*sale de la bandeja*")]
        [InlineData(".", "*es la propia bandeja*")]
        [InlineData("sub/..", "*es la propia bandeja*")]
        [InlineData("../recv", "*es la propia bandeja*")]
        [InlineData("/etc/passwd", "*ruta absoluta*")]
        [InlineData("sub/", "*termina en un separador*")]
        [InlineData("", "*está vacío*")]
        [InlineData("a\0b", "*NUL*")]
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
        public void Resolver_ConUnDirectorioIntermedioEnlazado_NoLoSigue()
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();
            bandeja.Asegurar();
            string fuera = Directory.CreateDirectory(Path.Combine(_directorio, "fuera")).FullName;
            _ = File.CreateSymbolicLink(Path.Combine(bandeja.Recepcion, "atajo"), fuera);

            // Act
            Action resolver = () => bandeja.Resolver(bandeja.Recepcion, "atajo/x.bin", "nombreLocal", isCrearDirectorios: true);

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().WithMessage("*enlace simbólico*");
        }

        [Fact]
        public void Resolver_CreaLosIntermediosSoloDelUsuario_OSiNoSePideCrearlos_EsUnError()
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();
            bandeja.Asegurar();

            // Act
            string creada = bandeja.Resolver(bandeja.Recepcion, "a/b/c.bin", "nombreLocal", isCrearDirectorios: true);
            Action sinCrear = () => bandeja.Resolver(bandeja.Envio, "x/y.bin", "nombreLocal", isCrearDirectorios: false);

            // Assert
            _ = File.GetUnixFileMode(Path.GetDirectoryName(creada)!).Should().Be(SoloDueno);
            _ = File.GetUnixFileMode(Path.Combine(bandeja.Recepcion, "a")).Should().Be(SoloDueno);
            _ = sinCrear.Should().Throw<NativeSshException>().WithMessage("*no existe*");
        }

        [Fact]
        public void AbrirParaLeer_UnArchivoRegular_DaSuTamano()
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();
            bandeja.Asegurar();
            string ruta = Path.Combine(bandeja.Envio, "a.bin");
            File.WriteAllBytes(ruta, new byte[1234]);

            // Act
            using Microsoft.Win32.SafeHandles.SafeFileHandle descriptor = BandejaLocal.AbrirParaLeer(ruta, "a.bin", out long tamano);

            // Assert
            _ = tamano.Should().Be(1234);
        }

        [Theory]
        [InlineData("enlace", "*enlace simbólico*")]
        [InlineData("fifo", "*no es un archivo regular*")]
        [InlineData("directorio", "*no es un archivo regular*")]
        [InlineData("falta", "*No existe*")]
        public void AbrirParaLeer_LoQueNoEsUnArchivoRegularPropio_EsUnError(string tipo, string mensaje)
        {
            // Arrange
            BandejaLocal bandeja = Bandeja();
            bandeja.Asegurar();
            string ruta = Path.Combine(bandeja.Envio, "x");
            string fuera = Path.Combine(_directorio, "secreto");
            File.WriteAllText(fuera, "secreto");
            switch (tipo)
            {
                case "enlace":
                    _ = File.CreateSymbolicLink(ruta, fuera);
                    break;
                case "fifo":
                    _ = BashLocal.Ejecutar($"mkfifo -m 600 '{ruta}'");
                    break;
                case "directorio":
                    _ = Directory.CreateDirectory(ruta);
                    break;
                default:
                    break;
            }

            // Act
            Action abrir = () => BandejaLocal.AbrirParaLeer(ruta, "x", out _).Dispose();

            // Assert
            _ = abrir.Should().Throw<NativeSshException>().WithMessage(mensaje);
        }
    }
}
