using System.Diagnostics;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sistema;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Ssh
{
    // Una configuración de ssh que está y ssh no puede leer: sin -F se la salta sin avisar, sale con 0 y 'prod' queda como 'prod'. Una
    // entrada de solo lectura que era ese alias dejaba de proteger a su HostName. Aquí ssh es el del sistema detrás de un envoltorio
    // que hace lo mismo con un archivo de la prueba, porque sin -F leería el ~/.ssh/config de quien la ejecuta.
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ResolutorConfiguracionIlegibleTests : IDisposable
    {
        private const string RealDeProd = "10.0.0.5";

        private readonly string _personal = Directory.CreateTempSubdirectory("ns_ilegible_").FullName;

        private string Configuracion => Path.Combine(_personal, ".ssh", "config");

        private string DelSistema => Path.Combine(_personal, "ssh_config");

        private string Programa => Path.Combine(_personal, "ssh");

        public ResolutorConfiguracionIlegibleTests()
        {
            _ = Directory.CreateDirectory(Path.Combine(_personal, ".ssh"));
            File.WriteAllText(Configuracion, $"Host prod\n  HostName {RealDeProd}\n");
            InstalarSsh(":", ":");
        }

        // antesDeLeer y despues: lo que le pasa al archivo ('$c') mientras ssh lo lee; '$g' es otro archivo.
        private void InstalarSsh(string antesDeLeer, string despues)
        {
            File.WriteAllText(Programa, $"#!/bin/sh\nc='{Configuracion}' g='{_personal}/guardada' s='{DelSistema}'\n{antesDeLeer}\nf=$c\n[ -r \"$c\" ] && [ ! -d \"$c\" ] || f=/dev/null\nssh -F \"$f\" \"$@\"\nr=$?\n{despues}\nexit $r\n");
            ArchivoEjecutable.Reinstalar(Programa, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose()
        {
            Preparar("chmod -R u+rwX .");
            Directory.Delete(_personal, recursive: true);
        }

        // Una orden en el directorio personal de la prueba.
        private void Preparar(string orden)
        {
            using Process proceso = Process.Start(new ProcessStartInfo("bash", ["-ec", orden]) { WorkingDirectory = _personal })!;
            proceso.WaitForExit();
            _ = proceso.ExitCode.Should().Be(0, orden);
        }

        // configuracion: como NATIVE_SSH_CONFIG_SSH; vacía, sin -F.
        private ResolutorConfiguracionSsh Resolutor(string configuracion = "", bool isConEnvoltorio = false) =>
            new(new OpcionesNativeSsh { UsuarioPorDefecto = "ana", ConfiguracionSsh = configuracion, BinarioSsh = configuracion.Length == 0 || isConEnvoltorio ? Programa : "ssh" }, NullLogger<ResolutorConfiguracionSsh>.Instance)
            {
                ArchivosPorDefectoPrueba = [Configuracion, DelSistema]
            };

        [Theory]
        [InlineData("chmod 000 .ssh/config", "no se puede leer (")]
        [InlineData("chmod 000 .ssh", "no se puede leer (")]
        [InlineData("ln -sf config .ssh/config", "no se puede leer (")]
        [InlineData("ln -sf no-esta .ssh/config", "es un enlace roto")]
        [InlineData("mv .ssh guardada; ln -s no-esta .ssh", "está en un directorio que es un enlace roto")]
        [InlineData("rm .ssh/config; mkdir .ssh/config", "es un directorio")]
        public void SshSeSaltaElArchivo_LaEntradaDaErrorYElDestinoVaComoConSsh(string preparar, string motivo)
        {
            // Arrange
            Preparar(preparar);
            ResolutorConfiguracionSsh resolutor = Resolutor();
            _ = DestinoSsh.TryParse("prod", "ana", out DestinoSsh destino).Should().BeTrue();

            // Act
            NativeSshException error = Assert.Throws<NativeSshException>(() => resolutor.HostNameDeEntrada(null, "prod", null));
            DestinoSsh resuelto = resolutor.Resolver(destino, isUsuarioExplicito: false, isPuertoExplicito: false);

            // Assert
            _ = error.Message.Should().StartWith($"'{Configuracion}' {motivo}").And.Contain("si 'prod' es un alias").And.Contain("NATIVE_SSH_CONFIG_SSH=none");
            _ = error.ConfiguracionIlegible.Should().StartWith($"'{Configuracion}' {motivo}");
            _ = resuelto.Servidor.Should().Be("prod");
        }

        [Theory]
        [InlineData(":", RealDeProd)]
        [InlineData("mv .ssh/config dotfiles; ln -s ../dotfiles .ssh/config", RealDeProd)]
        [InlineData("mv .ssh guardada; ln -s guardada .ssh", RealDeProd)]
        [InlineData(": > .ssh/config", null)]
        [InlineData("rm .ssh/config", null)]
        [InlineData("rm -r .ssh", null)]
        [InlineData("rm -r .ssh; : > .ssh", null)]
        public void SeLeeONoHayArchivo_LaEntradaValeComoSiempre(string preparar, string? esperado)
        {
            // Arrange
            Preparar(preparar);

            // Act
            string? hostName = Resolutor().HostNameDeEntrada(null, "prod", null);

            // Assert
            _ = hostName.Should().Be(esperado);
        }

        // ssh lee el archivo cuando no se puede, está vacío o no está, y al acabar vuelve a estar como antes: mirado después, todo está bien.
        // El ssh de la prueba espera primero a que el reloj del sistema de archivos pase de la hora de ese archivo, porque hasta el núcleo
        // 6.12 dos cambios del mismo tic no se distinguen.
        [Theory]
        [InlineData("chmod 000 \"$c\"", "chmod 600 \"$c\"")]
        [InlineData("cat \"$c\" > \"$g\"; : > \"$c\"", "cat \"$g\" > \"$c\"")]
        [InlineData("mv \"$c\" \"$g\"", "mv \"$g\" \"$c\"")]
        public void ElArchivoCambiaMientrasSshLoLee_LaEntradaDaErrorYLaSiguienteVale(string antesDeLeer, string despues)
        {
            // Arrange
            InstalarSsh("until : > \"$g\" && [ \"$g\" -nt \"$c\" ]; do :; done\n" + antesDeLeer, despues);
            ResolutorConfiguracionSsh resolutor = Resolutor();

            // Act
            NativeSshException error = Assert.Throws<NativeSshException>(() => resolutor.HostNameDeEntrada(null, "prod", null));
            InstalarSsh(":", ":");
            string? siguiente = resolutor.HostNameDeEntrada(null, "prod", null);

            // Assert
            _ = error.Message.Should().Be($"'{Configuracion}' ha cambiado mientras ssh lo leía: no se puede saber si 'prod' es un alias de la configuración de ssh ni a qué servidor lleva (para el modo solo lectura). Repite la llamada. Si vuelve a pasar, díselo al usuario: algo cambia ese archivo cada vez que ssh lo lee.");
            _ = error.ConfiguracionIlegible.Should().Be($"'{Configuracion}' ha cambiado mientras ssh lo leía");
            _ = siguiente.Should().Be(RealDeProd);
        }

        // Cualquiera de los que se miran: uno que aparece o que desaparece (hay editores que borran el archivo y lo escriben otra vez), aquel al que
        // lleva un enlace, el del sistema y el de -F.
        [Theory]
        [InlineData("mv .ssh/config guardada", "mv \"$g\" \"$c\"", ".ssh/config", false)]
        [InlineData(":", "mv \"$c\" \"$g\"", ".ssh/config", false)]
        [InlineData("mv .ssh/config dotfiles; ln -s ../dotfiles .ssh/config", "echo >> \"$c\"", ".ssh/config", false)]
        [InlineData(": > ssh_config", "echo >> \"$s\"", "ssh_config", false)]
        [InlineData(":", "echo >> \"$c\"", ".ssh/config", true)]
        public void CambiaCualquieraDeLosQueSeMiran_LaEntradaDaError(string preparar, string mientras, string archivo, bool isConF)
        {
            // Arrange
            Preparar(preparar);
            InstalarSsh(mientras, ":");
            ResolutorConfiguracionSsh resolutor = Resolutor(isConF ? Configuracion : "", isConEnvoltorio: true);

            // Act
            Action leer = () => resolutor.HostNameDeEntrada(null, "prod", null);

            // Assert
            _ = leer.Should().Throw<NativeSshException>().Which.ConfiguracionIlegible.Should().Be($"'{Path.Combine(_personal, archivo)}' ha cambiado mientras ssh lo leía");
        }

        // Si además se queda ilegible, primero se dice que ha cambiado, que es lo que se arregla solo, y al repetir, por qué no se puede leer.
        [Fact]
        public void ElArchivoCambiaYSeQuedaIlegible_ElMotivoSaleAlRepetir()
        {
            // Arrange
            InstalarSsh("chmod 000 \"$c\"", ":");
            ResolutorConfiguracionSsh resolutor = Resolutor();

            // Act
            NativeSshException primero = Assert.Throws<NativeSshException>(() => resolutor.HostNameDeEntrada(null, "prod", null));
            InstalarSsh(":", ":");
            NativeSshException siguiente = Assert.Throws<NativeSshException>(() => resolutor.HostNameDeEntrada(null, "prod", null));

            // Assert
            _ = primero.ConfiguracionIlegible.Should().Be($"'{Configuracion}' ha cambiado mientras ssh lo leía");
            _ = siguiente.ConfiguracionIlegible.Should().StartWith($"'{Configuracion}' no se puede leer (");
        }

        // Quitarle los permisos y devolvérselos dentro de un tic del reloj del núcleo no cambia sus horas, pero mientras los tiene quitados sí se ve. De
        // lo que no es un archivo regular, lo mismo.
        [Theory]
        [InlineData("mkfifo x")]
        [InlineData("mkdir x")]
        public void VersionDeLoQueNoEsUnArchivo_CambiaConSusPermisos(string crear)
        {
            // Arrange
            string ruta = Path.Combine(_personal, "x");
            Preparar(crear + "; chmod 700 x");

            // Act
            string antes = ResolutorConfiguracionSsh.VersionDe(ruta);
            Preparar("chmod 500 x");
            string despues = ResolutorConfiguracionSsh.VersionDe(ruta);

            // Assert
            _ = despues.Should().NotBe(antes);
        }

        // Los campos de struct statx de que sale la versión: el tamaño y las horas, solo de un archivo regular. Un statx simulado, con todos distintos.
        [Theory]
        [InlineData(0x8180, 77L, 88L, 99u)]
        [InlineData(0x1180, 0L, 0L, 0u)]
        public void VersionDeUnStatx_CadaDatoDeSuCampo(int modo, long longitud, long segundos, uint nanosegundos)
        {
            // Arrange
            byte[] statx = new byte[256];
            _ = BitConverter.TryWriteBytes(statx.AsSpan(20), 1234u);
            _ = BitConverter.TryWriteBytes(statx.AsSpan(24), 5678u);
            _ = BitConverter.TryWriteBytes(statx.AsSpan(28), (ushort)modo);
            _ = BitConverter.TryWriteBytes(statx.AsSpan(40), 77L);
            _ = BitConverter.TryWriteBytes(statx.AsSpan(96), 88L);
            _ = BitConverter.TryWriteBytes(statx.AsSpan(104), 99u);

            // Act
            InteropLinux.Version version = InteropLinux.InterpretarVersion(statx);

            // Assert
            _ = version.Should().Be(new InteropLinux.Version(version.Archivo, (ushort)modo, 1234, 5678, longitud, segundos, nanosegundos));
        }

        // A una FIFO le cambia las horas quien escribe en ella, y hay quien da así su configuración a ssh en cada lectura.
        [Fact]
        public void VersionDeUnaFifo_NoCambiaAlEscribirEnElla()
        {
            // Arrange
            string fifo = Path.Combine(_personal, "fifo");
            Preparar("mkfifo fifo");

            // Act
            string antes = ResolutorConfiguracionSsh.VersionDe(fifo);
            Preparar("exec 3<> fifo; echo Host prod >&3");
            string despues = ResolutorConfiguracionSsh.VersionDe(fifo);

            // Assert
            _ = despues.Should().Be(antes);
        }

        // El segundo archivo que lee ssh sin -F, el del sistema, también puede tener alias.
        [Fact]
        public void SshSeSaltaElArchivoDelSistema_LaEntradaDaError()
        {
            // Arrange
            Preparar(": > ssh_config; chmod 000 ssh_config");

            // Act
            Action leer = () => Resolutor().HostNameDeEntrada(null, "prod", null);

            // Assert
            _ = leer.Should().Throw<NativeSshException>().Which.Message.Should().StartWith($"'{DelSistema}' no se puede leer (");
        }

        // Con -F, ssh falla si no puede abrirlo, pero un directorio lo lee como un archivo vacío. '/dev/null' es otra forma de no usar
        // ninguna configuración. Los archivos de sin -F no cuentan: aquí el del usuario no se puede leer.
        [Fact]
        public void ConF_UnDirectorioDaErrorYDevNullNo()
        {
            // Arrange
            Preparar("chmod 000 .ssh/config");

            // Act
            Action directorio = () => Resolutor(_personal).HostNameDeEntrada(null, "prod", null);
            string? vacia = Resolutor("/dev/null").HostNameDeEntrada(null, "prod", null);

            // Assert
            _ = directorio.Should().Throw<NativeSshException>().Which.Message.Should().StartWith($"'{_personal}' es un directorio");
            _ = vacia.Should().BeNull();
        }
    }

    // Cambia $HOME, que es de todo el proceso: sin paralelismo con otras pruebas.
    [Collection(ColeccionEntornoProceso.Nombre)]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ArchivosPorDefectoDeSshTests
    {
        // ssh toma el directorio personal de la base de usuarios: con otro $HOME, el que se mira sigue siendo el suyo.
        [Fact]
        public void ConOtroHome_LosDelUsuarioEnLaBaseDeUsuariosYDelSistema()
        {
            // Arrange
            using Process getent = Process.Start(new ProcessStartInfo("getent", ["passwd", InteropLinux.UsuarioEfectivo().ToString(System.Globalization.CultureInfo.InvariantCulture)]) { RedirectStandardOutput = true })!;
            string personal = getent.StandardOutput.ReadToEnd().Split(':')[5];
            getent.WaitForExit();
            string? home = Environment.GetEnvironmentVariable("HOME");
            string[] archivos;

            // Act
            try
            {
                Environment.SetEnvironmentVariable("HOME", "/otro-home");
                archivos = ResolutorConfiguracionSsh.ArchivosPorDefecto();
            }
            finally
            {
                Environment.SetEnvironmentVariable("HOME", home);
            }

            // Assert
            _ = archivos.Should().Equal($"{personal}/.ssh/config", "/etc/ssh/ssh_config");
        }

        // Sin directorio personal en la base de usuarios no se sabe qué archivo mirar: mirar solo el del sistema daría por buena una configuración
        // que ssh pudo leer a medias.
        [Fact]
        public void SinDirectorioPersonalEnLaBaseDeUsuarios_DaError()
        {
            // Act
            Action leer = () => ResolutorConfiguracionSsh.ArchivosDe(null);

            // Assert
            NativeSshException error = leer.Should().Throw<NativeSshException>().Which;
            _ = error.ConfiguracionIlegible.Should().Be("la base de usuarios del sistema no da el directorio personal de quien ejecuta native_ssh");
            _ = error.Message.Should().StartWith(error.ConfiguracionIlegible).And.EndWith("NATIVE_SSH_CONFIG_SSH=none.");
        }
    }
}
