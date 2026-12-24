using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Integracion.Lectura
{
    // Punto 1 de la v2.5 contra un sshd de verdad: '~' es el $HOME que da el servidor al usuario de la conexión (el del
    // usuario que corre las pruebas). Solo se lee y se consulta: nada se escribe en el directorio personal.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class TildeIntegracionTests : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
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
                _sshd.Dispose();
            }
        }

        private HerramientasSsh Herramientas()
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        private string Home => _sshd.Sshd.HomePruebas;

        [Fact]
        public async Task StatDeTilde_EsElHomeDelUsuario()
        {
            // Act
            ResultadoMetadatos r = await Herramientas().ConsultarMetadatosAsync(_sshd.Sshd.Destino.Clave, "~");

            // Assert
            _ = (r.Ruta, r.Existe, r.Tipo).Should().Be((Home, true, "directorio"));
        }

        [Fact]
        public async Task ReadFileConTilde_ElErrorLlevaLaRutaExpandida()
        {
            // Arrange
            string nombre = $".ns_tilde_no_existe_{Guid.NewGuid():N}";

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => Herramientas().LeerArchivoAsync(_sshd.Sshd.Destino.Clave, "~/" + nombre)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"Error: el archivo no existe: {Home}/{nombre}");
        }

        [Fact]
        public async Task SetCwdATilde_FijaElHomeResuelto()
        {
            // Act
            ResultadoDirectorioTrabajo r = await Herramientas().FijarDirectorioAsync(_sshd.Sshd.Destino.Clave, "~");

            // Assert
            _ = r.Directorio.Should().Be(new DirectoryInfo(Home).ResolveLinkTarget(true)?.FullName ?? Home);
        }
    }
}
