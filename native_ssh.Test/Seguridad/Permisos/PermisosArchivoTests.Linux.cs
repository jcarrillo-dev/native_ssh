using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Seguridad.Permisos;
using NativeSsh.Sistema;

namespace NativeSsh.Test.Seguridad.Permisos
{
    // SEC, punto 2, en Linux: una clave que el grupo u otros pueden leer o cambiar (máscara 0077) se rechaza, con el archivo,
    // sus permisos y 'chmod 600'; por un enlace cuentan los permisos del archivo.
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class PermisosArchivoTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_permisos_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private string Archivo(int modo)
        {
            string ruta = Path.Combine(_directorio, $"clave_{modo:x}");
            File.WriteAllText(ruta, "clave");
            File.SetUnixFileMode(ruta, (UnixFileMode)modo);
            return ruta;
        }

        [Theory]
        [InlineData(0x180, null)]
        [InlineData(0x100, null)]
        [InlineData(0x1C0, null)]
        [InlineData(0x1A0, "0640")]
        [InlineData(0x1A4, "0644")]
        [InlineData(0x1FF, "0777")]
        [InlineData(0x181, "0601")]
        [InlineData(0x190, "0620")]
        public void Clave_SoloSeAdmiteSinPermisosParaGrupoNiOtros(int modo, string? octal)
        {
            // Arrange
            string ruta = Archivo(modo);

            // Act
            string? motivo = new PermisosArchivo().DescribirClaveAbierta(ruta);

            // Assert
            _ = octal is null
                ? motivo.Should().BeNull()
                : motivo.Should().Contain($"permisos {octal}").And.Contain($"chmod 600 {ruta}").And.Contain("UNPROTECTED PRIVATE KEY FILE");
        }

        [Fact]
        public void ClavePorEnlace_CuentanLosDelArchivo()
        {
            // Arrange
            string ruta = Archivo(0x180);
            string enlace = Path.Combine(_directorio, "enlace");
            _ = File.CreateSymbolicLink(enlace, ruta);

            // Act
            string? motivo = new PermisosArchivo().DescribirClaveAbierta(enlace);

            // Assert
            _ = motivo.Should().BeNull("el enlace es 0777, pero el archivo es 0600");
        }

        [Fact]
        public void ClaveQueNoExiste_NoSeRechazaAqui()
        {
            // Act
            string? motivo = new PermisosArchivo().DescribirClaveAbierta(Path.Combine(_directorio, "no_existe"));

            // Assert
            _ = motivo.Should().BeNull("al abrirla, SSH.NET da su propio motivo");
        }

        // SEC, punto 3: un known_hosts que el grupo u otros pueden modificar (0022) no se rechaza: queda un aviso con el texto
        // aprobado mientras siga así, y al log solo la primera vez.
        [Theory]
        [InlineData(0x180, false)]
        [InlineData(0x1A4, false)]
        [InlineData(0x1B4, true)]
        [InlineData(0x1A6, true)]
        [InlineData(0x1B6, true)]
        public void KnownHosts_SoloAvisaSiOtrosPuedenModificarlo(int modo, bool isAviso)
        {
            // Arrange
            string ruta = Archivo(modo);
            PermisosArchivo permisos = new();

            // Act
            permisos.RevisarKnownHosts([ruta], null);

            // Assert
            string[]? avisos = permisos.Avisos.Listar();
            _ = (avisos?.Length ?? 0).Should().Be(isAviso ? 1 : 0);
            if (isAviso)
                _ = avisos![0].Should().Contain($"El known_hosts {ruta} lo pueden modificar otros usuarios").And.Contain("no significa que esté comprometido, pero podría estarlo; con chmod 600 se corrige");
        }

        [Fact]
        public void KnownHosts_ElAvisoSeQuitaAlArreglarloYAlLogVaUnaVez()
        {
            // Arrange
            string ruta = Archivo(0x1B6);
            PermisosArchivo permisos = new();
            LoggerContador logger = new();

            // Act
            permisos.RevisarKnownHosts([ruta, Path.Combine(_directorio, "no_existe")], logger);
            permisos.RevisarKnownHosts([ruta], logger);
            string[]? antes = permisos.Avisos.Listar();
            File.SetUnixFileMode(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            permisos.RevisarKnownHosts([ruta], logger);

            // Assert
            _ = antes.Should().ContainSingle();
            _ = permisos.Avisos.Listar().Should().BeNull();
            _ = logger.Avisos.Should().Be(1);
        }

        private sealed class LoggerContador : Microsoft.Extensions.Logging.ILogger
        {
            public int Avisos { get; private set; }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Avisos++;
        }

        // Un known_hosts de otro usuario (que no es el que ejecuta native_ssh ni root) lo puede modificar su dueño aunque sea
        // 0644: aviso, como con los permisos (medido: uno 0644 de otro uid no avisaba). Uno de root no avisa: /etc/passwd, que es de
        // root en el anfitrión; en un espacio de nombres de usuario sin el uid 0 mapeado sale con el de desbordamiento (65534), que
        // no es root, y entonces sí avisa (antes la prueba daba por hecho que era de root y fallaba allí).
        [Fact]
        public void KnownHostsDeOtroUsuario_Avisa()
        {
            // Arrange
            string ruta = Archivo(0x1A4);
            PermisosArchivo permisos = new() { UsuarioEfectivo = InteropLinux.UsuarioEfectivo() + 1 };

            // Act
            permisos.RevisarKnownHosts([ruta], null);
            string[]? avisos = permisos.Avisos.Listar();
            PermisosArchivo propios = new();
            propios.RevisarKnownHosts([ruta], null);
            _ = InteropLinux.TryLeerEstadoRuta("/etc/passwd", out InteropLinux.Estado passwd, out int error, isSeguirEnlace: true).Should().BeTrue($"error {error}");
            PermisosArchivo deRoot = new();
            deRoot.RevisarKnownHosts(["/etc/passwd"], null);

            // Assert
            _ = avisos.Should().ContainSingle().Which.Should().Contain($"El known_hosts {ruta} lo pueden modificar otros usuarios (es del usuario con uid {InteropLinux.UsuarioEfectivo()}");
            _ = propios.Avisos.Listar().Should().BeNull("el propio 0644 no avisa");
            if (passwd.Dueno == 0)
                _ = deRoot.Avisos.Listar().Should().BeNull("el de root no avisa");
            else
                _ = deRoot.Avisos.Listar().Should().ContainSingle().Which.Should().Contain($"(es del usuario con uid {passwd.Dueno},", "sin el uid 0 mapeado, /etc/passwd no es de root en este espacio de nombres");
        }
    }
}
