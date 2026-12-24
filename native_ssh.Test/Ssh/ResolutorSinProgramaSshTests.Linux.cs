using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Ssh
{
    // El programa ssh que falta: del todo, o solo un momento (una actualización de OpenSSH que borra el archivo antes de poner el
    // nuevo). Antes, con que faltara en una sola lectura, native_ssh dejaba de leer la configuración de ssh hasta reiniciar: un alias
    // que existía también en el DNS llevaba a otra máquina, y una entrada de solo lectura que era un alias dejaba de proteger a su
    // HostName. Aquí 'ssh' es un enlace al del sistema, que se quita y se pone.
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ResolutorSinProgramaSshTests : IDisposable
    {
        private const string RealDeWeb = "127.0.0.1";

        private static readonly string SshDelSistema = (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin").Split(':').Select(d => Path.Combine(d, "ssh")).First(File.Exists);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_sinssh_{Guid.NewGuid():N}")).FullName;
        private readonly LoggerPrueba _log = new();
        private readonly string _programa;
        private readonly string _clave;

        public ResolutorSinProgramaSshTests()
        {
            _programa = Path.Combine(_directorio, "ssh");
            _clave = Path.Combine(_directorio, "id_web");
            File.WriteAllText(Path.Combine(_directorio, "config"), $"Host web\n  HostName {RealDeWeb}\n  IdentityFile {_clave}\n");
        }

        public void Dispose()
        {
            _log.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        private void Poner() => File.CreateSymbolicLink(_programa, SshDelSistema);

        private void Quitar() => File.Delete(_programa);

        private ResolutorConfiguracionSsh Resolutor(bool isConConfiguracion = true) =>
            new(new OpcionesNativeSsh
            {
                UsuarioPorDefecto = "ana",
                ConfiguracionSsh = isConConfiguracion ? Path.Combine(_directorio, "config") : null,
                BinarioSsh = _programa,
                TimeoutConfiguracionSsh = TimeSpan.FromSeconds(5)
            }, new LoggerDe<ResolutorConfiguracionSsh>(_log));

        private static DestinoSsh Resolver(ResolutorConfiguracionSsh resolutor)
        {
            _ = DestinoSsh.TryParse("web", "ana", out DestinoSsh destino, out bool isUsuario, out bool isPuerto).Should().BeTrue();
            return resolutor.Resolver(destino, isUsuario, isPuerto);
        }

        // El servidor al que lleva 'web': como destino o como entrada de NATIVE_SSH_SOLO_LECTURA.
        private static string? Servidor(ResolutorConfiguracionSsh resolutor, bool isEntrada) =>
            isEntrada ? resolutor.HostNameDeEntrada(null, "web", null) : Resolver(resolutor).Servidor;

        // isYaUsado: con alguna lectura antes de que falte, o solo visto al arrancar.
        [Theory]
        [InlineData(false, true)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(true, false)]
        public void SshFaltaUnMomento_ErrorEnEsaLlamadaYLaSiguienteLeeLaConfiguracion(bool isEntrada, bool isYaUsado)
        {
            // Arrange
            Poner();
            ResolutorConfiguracionSsh resolutor = Resolutor();
            string? antes = isYaUsado ? Servidor(resolutor, isEntrada) : RealDeWeb;
            Quitar();
            Func<string?> leer = () => Servidor(resolutor, isEntrada);

            // Act
            string mientras = leer.Should().Throw<NativeSshException>().Which.Message;
            Poner();
            string? despues = leer();

            // Assert
            _ = antes.Should().Be(RealDeWeb);
            _ = mientras.Should().Contain("ya no está").And.Contain("de 'web' y no se ha hecho nada. Repite la llamada.");
            _ = despues.Should().Be(RealDeWeb);
            _ = _log.Entradas.Should().NotContain(e => e.Nivel == LogLevel.Warning);
        }

        // Instalado después de arrancar, vale desde la llamada siguiente; y si entonces falta, ya es un error.
        [Fact]
        public void SinSshDesdeElArranque_TalCualHastaQueSeInstala()
        {
            // Arrange
            ResolutorConfiguracionSsh resolutor = Resolutor();
            Func<string?> leer = () => Servidor(resolutor, isEntrada: false);

            // Act
            string?[] sinInstalar = [leer(), leer()];
            Poner();
            string? instalado = leer();
            Quitar();

            // Assert
            _ = sinInstalar.Should().Equal("web", "web");
            _ = instalado.Should().Be(RealDeWeb);
            _ = leer.Should().Throw<NativeSshException>().Which.Message.Should().Contain("ya no está");
            _ = _log.Entradas.Where(e => e.Nivel == LogLevel.Warning).Should().ContainSingle().Which.Mensaje.Should().Contain("sin reiniciar native_ssh").And.Contain("NATIVE_SSH_SOLO_LECTURA");
        }

        // Una entrada de solo lectura no se compara nunca tal cual sin poder leerla, aunque ssh no estuviera al arrancar: puede ser un
        // alias. Sin configuración de ssh no hay nada que leer.
        [Fact]
        public void SinSshDesdeElArranque_UnaEntradaDeSoloLecturaDaError()
        {
            // Arrange
            ResolutorConfiguracionSsh conConfiguracion = Resolutor();
            ResolutorConfiguracionSsh sinConfiguracion = Resolutor(isConConfiguracion: false);

            // Act
            Func<string?> leer = () => Servidor(conConfiguracion, isEntrada: true);
            string? ninguna = Servidor(sinConfiguracion, isEntrada: true);

            // Assert
            _ = leer.Should().Throw<NativeSshException>().Which.Message.Should().StartWith("No está el programa").And.Contain("'web' es un alias").And.Contain("NATIVE_SSH_CONFIG_SSH=none");
            _ = ninguna.Should().BeNull();
        }

        // Cada destino se lee con dos 'ssh -G' (el segundo, 'ssh -G -F none', da las claves por defecto; una vez por proceso). Si ssh
        // falta en el segundo, el destino salía sin su IdentityFile: con otras claves, es decir, en otra sesión. Aquí el primero es un
        // programa que se borra al responder.
        [Fact]
        public void SshFaltaEntreLasDosLecturas_ErrorEnLugarDePerderElIdentityFile()
        {
            // Arrange
            File.WriteAllText(_programa, $"#!/bin/sh\nrm -- \"$0\"\nprintf 'hostname {RealDeWeb}\\nuser ana\\nport 22\\nidentityfile %s\\n' '{_clave}'\n");
            ArchivoEjecutable.Reinstalar(_programa, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ResolutorConfiguracionSsh resolutor = Resolutor();
            Func<DestinoSsh> leer = () => Resolver(resolutor);

            // Act
            string mientras = leer.Should().Throw<NativeSshException>().Which.Message;
            Poner();
            DestinoSsh despues = leer();

            // Assert
            _ = mientras.Should().Contain("la configuración de ssh de 'web'");
            _ = despues.Servidor.Should().Be(RealDeWeb);
            _ = despues.Identidades.Should().Equal(_clave);
        }
    }
}
