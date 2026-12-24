using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.SetCwd
{
    // __NS_CWD en el entorno del servidor (SetEnv hace de perfil): lo heredado no decide adónde van las rutas relativas, ni en
    // el shell persistente ni en los canales exec. HOME es de la prueba (nada toca el del usuario que las lanza) y no es el de
    // la cuenta, en el que sshd abre la sesión: sin ssh_set_cwd no hay directorio en que resolver una relativa y nada relativo
    // se hace (antes iba a ese HOME). Con ssh_set_cwd, el directorio fijado manda.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class DirectorioHeredadoTests : IAsyncLifetime
    {
        private const string Archivo = "ns_relativo.txt";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_heredado_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;

        private string Home => Path.Combine(_directorio, "home");
        private string Heredado => Path.Combine(_directorio, "heredado");
        private string Fijado => Path.Combine(_directorio, "fijado");
        private string Destino => _sshd!.Sshd.Destino.Clave;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private HerramientasSsh Crear(bool isSoloLectura = false)
        {
            foreach (string directorio in (string[])[Home, Heredado, Fijado])
                _ = Directory.CreateDirectory(directorio);

            _sshd = new SshdPropio($"SetEnv HOME={Home} __NS_CWD={Heredado}");
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            if (isSoloLectura)
            {
                _ = DestinosSoloLectura.TryParsear("127.0.0.1", out DestinosSoloLectura soloLectura, out _).Should().BeTrue();
                opciones = opciones with { SoloLectura = soloLectura };
            }

            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        private void EscribirEnCadaDirectorio()
        {
            foreach (string directorio in (string[])[Home, Heredado, Fijado])
                File.WriteAllText(Path.Combine(directorio, Archivo), $"contenido de {Path.GetFileName(directorio)}\n");
        }

        private async Task<string> PwdDelShellAsync(HerramientasSsh herramientas)
        {
            ResultadoComando resultado = await herramientas.EjecutarAsync(Destino, "pwd", 30, 30).ComoComando();
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Completado, resultado.Aviso);
            return resultado.Salida.Trim();
        }

        [Fact]
        public async Task SinDirectorioFijado_NiLaEscrituraRelativaNiElComandoSeHacen()
        {
            // Arrange
            HerramientasSsh herramientas = Crear();

            // Act
            Exception? escritura = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(Destino, Archivo, "nuevo\n"));
            ResultadoComando pwd = await herramientas.EjecutarAsync(Destino, "pwd", 30, 30).ComoComando();

            // Assert
            _ = escritura.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain($"cambió $HOME («{Home}»)");
            _ = File.Exists(Path.Combine(Heredado, Archivo)).Should().BeFalse();
            _ = File.Exists(Path.Combine(Home, Archivo)).Should().BeFalse();
            _ = pwd.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = pwd.Aviso.Should().StartWith("El comando NO se ejecutó: no hay directorio de trabajo fijado con ssh_set_cwd");
        }

        [Fact]
        public async Task SinDirectorioFijado_ElReemplazoRelativoNoSeHace()
        {
            // Arrange
            EscribirEnCadaDirectorioTrasCrear(out HerramientasSsh herramientas);

            // Act
            Exception? reemplazo = await Record.ExceptionAsync(() => herramientas.ReemplazarContenidoArchivoAsync(Destino, Archivo, "contenido", "cambiado"));

            // Assert
            _ = reemplazo.Should().BeOfType<NativeSshException>();
            _ = File.ReadAllText(Path.Combine(Home, Archivo)).Should().Be("contenido de home\n");
            _ = File.ReadAllText(Path.Combine(Heredado, Archivo)).Should().Be("contenido de heredado\n");
        }

        private void EscribirEnCadaDirectorioTrasCrear(out HerramientasSsh herramientas, bool isSoloLectura = false)
        {
            herramientas = Crear(isSoloLectura);
            EscribirEnCadaDirectorio();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SinDirectorioFijado_LasLecturasRelativasNoSeHacen(bool isSoloLectura)
        {
            // Arrange
            EscribirEnCadaDirectorioTrasCrear(out HerramientasSsh herramientas, isSoloLectura);

            // Act
            Exception? leido = await Record.ExceptionAsync(() => herramientas.LeerArchivoAsync(Destino, Archivo));
            Exception? buscado = await Record.ExceptionAsync(() => herramientas.BuscarAsync(Destino, "contenido", Archivo));

            // Assert
            _ = leido.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha hecho: la ruta es relativa").And.NotContain(Heredado);
            _ = buscado.Should().BeOfType<NativeSshException>().Which.Message.Should().NotContain("de heredado").And.NotContain(Heredado);
        }

        [Fact]
        public async Task ConDirectorioFijado_LasRutasRelativas_SiguenYendoAEl_TambienConOtroShell()
        {
            // Arrange
            EscribirEnCadaDirectorioTrasCrear(out HerramientasSsh herramientas);
            _ = await herramientas.FijarDirectorioAsync(Destino, Fijado);

            // Act
            _ = await herramientas.EscribirArchivoAsync(Destino, "ns_uno.txt", "1\n");
            string leido = await herramientas.LeerArchivoAsync(Destino, Archivo);
            _ = herramientas.ReiniciarShell(Destino);
            _ = await herramientas.EscribirArchivoAsync(Destino, "ns_dos.txt", "2\n");

            // Assert
            _ = File.Exists(Path.Combine(Fijado, "ns_uno.txt")).Should().BeTrue();
            _ = File.Exists(Path.Combine(Fijado, "ns_dos.txt")).Should().BeTrue();
            _ = leido.Should().Contain("contenido de fijado");
            _ = (await PwdDelShellAsync(herramientas)).Should().Be(Fijado);
        }

        // Sin $HOME en que empezar, la vuelta a $HOME no se hace: native_ssh sigue en el fijado, y lo relativo va a él.
        [Fact]
        public async Task AlRestablecerElDirectorio_SinHomeDeLaCuenta_FallaYSigueEnElFijado()
        {
            // Arrange
            HerramientasSsh herramientas = Crear();
            _ = await herramientas.FijarDirectorioAsync(Destino, Fijado);

            // Act
            Exception? vuelta = await Record.ExceptionAsync(() => herramientas.FijarDirectorioAsync(Destino, string.Empty));
            ResultadoEscritura escritura = await herramientas.EscribirArchivoAsync(Destino, "ns_vuelta.txt", "v\n");

            // Assert
            _ = vuelta.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha restablecido el directorio de trabajo").And.Contain($"sigue siendo {Fijado}");
            _ = escritura.Ruta.Should().Be(Path.Combine(Fijado, "ns_vuelta.txt"));
            _ = File.Exists(Path.Combine(Home, "ns_vuelta.txt")).Should().BeFalse();
            _ = (await PwdDelShellAsync(herramientas)).Should().Be(Fijado);
        }
    }
}
