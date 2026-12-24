using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Integracion.Lectura
{
    // Punto 3 de la v2.5 contra un sshd y un bash de verdad: ssh_stat con 'rutas' en un solo canal, una entrada por ruta en
    // su orden, con la fecha de modificación, y el error de una (un directorio que no se puede atravesar) sin cortar las
    // demás. Un enlace cuyo destino lleva un salto de línea no descuadra las entradas.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class MetadatosVariosIntegracionTests : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_stat_varios_{Guid.NewGuid():N}")).FullName;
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
                string cerrado = Path.Combine(_dir, "cerrado");
                if (Directory.Exists(cerrado))
                    File.SetUnixFileMode(cerrado, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Directory.Delete(_dir, recursive: true);
            }
        }

        private HerramientasSsh Herramientas()
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        [Fact]
        public async Task VariasRutas_EnOrdenConFechaYElErrorDeUnaSoloEnSuEntrada()
        {
            // Arrange
            File.WriteAllText(Path.Combine(_dir, "a.txt"), "hola\n");
            _ = File.CreateSymbolicLink(Path.Combine(_dir, "enlace"), "destino\ncon salto");
            string cerrado = Directory.CreateDirectory(Path.Combine(_dir, "cerrado")).FullName;
            File.WriteAllText(Path.Combine(cerrado, "dentro.txt"), "x");
            File.SetUnixFileMode(cerrado, UnixFileMode.None);
            string[] rutas = [Path.Combine(_dir, "a.txt"), Path.Combine(cerrado, "dentro.txt"), Path.Combine(_dir, "enlace"), Path.Combine(_dir, "no_existe"), _dir];

            // Act
            CallToolResult respuesta = await Herramientas().ConsultarMetadatosHerramientaAsync(_sshd.Sshd.Destino.Clave, rutas: rutas);

            // Assert
            ResultadoMetadatosVarios varios = JsonSerializer.Deserialize<ResultadoMetadatosVarios>(((TextContentBlock)respuesta.Content.Single()).Text, ContextoJsonNativeSsh.OpcionesHerramientas)!;
            _ = varios.Entradas.Select(e => e.Ruta).Should().Equal(rutas);
            _ = (varios.Entradas[0].Existe, varios.Entradas[0].Tipo, varios.Entradas[0].TamanoBytes).Should().Be((true, "archivo regular", 5L));
            _ = varios.Entradas[0].UltimaModificacion.Should().StartWith(File.GetLastWriteTime(rutas[0]).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
            _ = varios.Entradas[1].Existe.Should().BeNull();
            _ = varios.Entradas[1].Error.Should().Be($"Error: sin permiso para acceder a la ruta: {rutas[1]} (el directorio {cerrado} no se puede atravesar).");
            _ = (varios.Entradas[2].Tipo, varios.Entradas[2].DestinoEnlace).Should().Be(("enlace simbólico", "destino\ncon salto"));
            _ = varios.Entradas[3].Existe.Should().BeFalse();
            _ = varios.Entradas[4].Tipo.Should().Be("directorio");
        }
    }
}
