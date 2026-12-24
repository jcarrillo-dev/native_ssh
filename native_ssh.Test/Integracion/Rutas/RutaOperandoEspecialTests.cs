using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Rutas
{
    // Una ruta relativa que una utilidad del servidor trata de forma especial aunque vaya tras '--' es el archivo o el
    // directorio que se llama así: '-' es la entrada estándar para tail, head, wc y stat, y $OLDPWD para cd. ssh_read_file,
    // ssh_stat, ssh_list_dir y ssh_find leen, describen, listan y buscan ese, o fallan con un error cierto: nunca datos de
    // otra cosa como si fueran suyos. El CDPATH, en RutaConCdpathTests.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class RutaOperandoEspecialTests(ITestOutputHelper salida) : IAsyncLifetime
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

        private async Task PrepararAsync(HerramientasSsh herramientas, string destino, string script)
        {
            ResultadoComando preparado = await herramientas.EjecutarAsync(destino, script, esperarSegundos: 10).ComoComando();
            _ = preparado.CodigoSalida.Should().Be(0, preparado.Salida);
        }

        private static string Texto(CallToolResult resultado) => string.Concat(resultado.Content.OfType<TextContentBlock>().Select(b => b.Text));

        // Un archivo llamado '-': ssh_stat lo describe a él (no a /dev/null ni a la entrada estándar) y ssh_read_file lo lee,
        // por rango (head), por el final (tail) y, sin salto final, contando su última línea (tail -c 1).
        [Fact]
        public async Task ArchivoGuion_StatYLecturaSonDeEseArchivo()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await PrepararAsync(herramientas, destino, "mkdir -p ra rc && printf 'contenido-guion\\n' > ra/- && chmod 640 ra/- && printf 'sin-salto' > rc/-");
            _ = await herramientas.FijarDirectorioAsync(destino, "ra");

            // Act
            string stat = Texto(await herramientas.ConsultarMetadatosHerramientaAsync(destino, "-"));
            string leido = await herramientas.LeerArchivoAsync(destino, "-");
            string ultimas = await herramientas.LeerArchivoAsync(destino, "-", -1);
            _ = await herramientas.FijarDirectorioAsync(destino, "../rc");
            string sinSalto = await herramientas.LeerArchivoAsync(destino, "-");
            salida.WriteLine($"stat: {stat}\nleído: {leido}\núltimas: {ultimas}\nsin salto: {sinSalto}");

            // Assert
            _ = stat.Should().Contain("\"tamanoBytes\":16").And.Contain("\"permisos\":\"640\"").And.NotContain("nobody");
            _ = leido.Should().Contain("[Líneas 1-1 de 1]").And.Contain("contenido-guion");
            _ = ultimas.Should().Contain("[Líneas 1-1 de 1]").And.Contain("contenido-guion");
            _ = sinSalto.Should().Contain("[Líneas 1-1 de 1]").And.Contain("sin-salto");
        }

        // Un directorio llamado '-': ssh_list_dir y ssh_find recorren ese, no $OLDPWD ni el home.
        [Fact]
        public async Task DirectorioGuion_ListadoYBusquedaSonDeEseDirectorio()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await PrepararAsync(herramientas, destino, "mkdir -p rb/-/sub && printf 'x\\n' > rb/-/dentro.txt && printf 'y\\n' > fuera_del_guion.txt");
            _ = await herramientas.FijarDirectorioAsync(destino, "rb");

            // Act
            string listado = await herramientas.ListarDirectoriosAsync(destino, "-", incluirArchivos: true);
            string encontrados = await herramientas.BuscarPorNombreAsync(destino, "*.txt", "-");
            salida.WriteLine($"listado: {listado}\nencontrados: {encontrados}");

            // Assert
            _ = listado.Should().Contain("dentro.txt").And.Contain("sub").And.NotContain("fuera_del_guion").And.NotContain(_sshd.Sshd.HomePruebas);
            _ = encontrados.Should().Contain("dentro.txt").And.NotContain("fuera_del_guion").And.NotContain(_sshd.Sshd.HomePruebas);
        }
    }
}
