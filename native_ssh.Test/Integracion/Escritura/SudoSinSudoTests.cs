using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Integracion.Escritura
{
    // sudo=true en un servidor sin sudo (docs/herramientas.md: «sin ninguna, la herramienta falla sin ejecutar nada»): la sesión
    // busca sudo en un directorio de stubs de las pruebas que no lo tiene, así que no lo mide. La escritura con sudo=true falla
    // con el mensaje propio (ConstructorComando.MensajeSinSudo) y el reemplazo también, sin tocar el
    // archivo, y sin sudo siguen funcionando. Antes de esta prueba, mandar los datos también sin sudo (el lanzador salía con 79, «no recibió entero») no
    // lo veía ninguna. Con sshd propio (bash real).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class SudoSinSudoTests : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_sinsudo_{Guid.NewGuid():N}")).FullName;
        // Un directorio de stubs (bajo ArnesProgramas.Raiz, como admite la plantilla de la apertura) sin ningún sudo dentro.
        private readonly string _sinSudo = Directory.CreateDirectory(Path.Combine(ArnesProgramas.Raiz, Guid.NewGuid().ToString("N"))).FullName;
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;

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
                Directory.Delete(_sinSudo, recursive: true);
            }
        }

        private HerramientasSsh Herramientas()
        {
            _sshd = new SshdPropio(string.Empty);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { ProgramasPrueba = new ProgramasPrueba([Path.Combine(_sinSudo, "sudo")]) };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones) { TimeoutForzado = TimeSpan.FromSeconds(20) };
        }

        [Fact]
        public async Task SudoTrueSinSudoEnElServidor_FallaConSuMensajeYNoTocaNada()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd!.Sshd.Destino.Clave;
            string nuevo = Path.Combine(_directorio, "nuevo.txt");
            string existente = Path.Combine(_directorio, "existente.txt");
            await File.WriteAllTextAsync(existente, "x=VIEJO\n");

            // Act
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(destino, nuevo, "contenido\n", sudo: true));
            Exception? reemplazo = await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(destino, existente, "VIEJO", "NUEVO", sudo: true));
            Exception? sinSudo = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(destino, Path.Combine(_directorio, "sin_sudo.txt"), "otro\n"));

            // Assert
            _ = escritura.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(ConstructorComando.MensajeSinSudo);
            // El reemplazo falla en su lectura, cuya salida no se enseña (podría ser el archivo): que no hay sudo lo sabe la
            // sesión al enviarla, y el error es el mismo que el de la escritura (no culpa a la contraseña).
            _ = reemplazo.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(ConstructorComando.MensajeSinSudo);
            _ = File.Exists(nuevo).Should().BeFalse("sin sudo no se ejecuta nada");
            _ = (await File.ReadAllTextAsync(existente)).Should().Be("x=VIEJO\n");
            _ = sinSudo.Should().BeNull("sin sudo=true la escritura va");
        }
    }
}
