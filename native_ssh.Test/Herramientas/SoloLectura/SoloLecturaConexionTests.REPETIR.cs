using System.Linq;
using System.Net;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Un error que pide repetir la llamada tras cerrarse o cambiar la sesión en medio: la sesión nueva empieza en $HOME (el
    // directorio fijado con ssh_set_cwd se olvidó con la otra), así que repetirla tal cual con una ruta relativa iría a otro
    // archivo. El error lo dice y da la ruta absoluta con la que repetirla.
    public sealed partial class SoloLecturaConexionTests
    {
        // ssh_disconnect entre la lectura y la escritura de un reemplazo relativo: el error da la ruta absoluta y avisa de $HOME;
        // repetida con esa ruta, la sesión nueva edita el archivo pedido y no el de $HOME.
        [Fact]
        public async Task ReemplazoRelativo_DisconnectEnMedio_ElErrorDaLaRutaAbsolutaYRepetidaConEllaVaAlArchivoPedido()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh? herramientas = null;
            bool isPrimera = true;
            herramientas = Crear("10.0.0.5", isConConfiguracion: false, antesDeEncolarReemplazo: async fase =>
            {
                if (fase == "escritura" && isPrimera)
                {
                    isPrimera = false;
                    _ = await herramientas!.DesconectarAsync("ventana.ejemplo");
                }
            });
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync("ventana.ejemplo", "rel.txt", "hola", "adios")).Should().ThrowAsync<NativeSshException>()).Which;
            _ = await Record.ExceptionAsync(() => herramientas.ReemplazarContenidoArchivoAsync("ventana.ejemplo", "/proyecto/a/rel.txt", "hola", "adios"));

            // Assert
            _ = error.Message.Should().Contain("Repite la llamada con la ruta '/proyecto/a/rel.txt'").And.Contain("$HOME");
            _ = _fabrica.Ultima!.Comandos.Where(c => c.Contains("rel.txt", StringComparison.Ordinal)).Should().NotBeEmpty()
                .And.OnlyContain(c => c.Contains("/proyecto/a/rel.txt", StringComparison.Ordinal), "repetida con la ruta del error, la sesión nueva va al archivo pedido");
        }

        // El atado con la sesión de la entrada cerrada por ssh_disconnect: el error avisa de que la sesión nueva empieza en
        // $HOME y de cómo repetir una llamada con ruta relativa.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task Atar_SesionCerrada_ElErrorAvisaDeQueLaNuevaEmpiezaEnHome()
        {
            // Arrange
            HerramientasSsh herramientas = await CrearConEsperaAntesDeAtarAsync();
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _antesDeAtar = async () => _ = await _gestor!.DesconectarAsync("web");

            // Act
            NativeSshException cerrada = (await FluentActions.Awaiting(() => LlamarHerramienta(HerramientasConEsperaAntesDeAtar(), "ssh_exec")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = cerrada.Message.Should().Contain("$HOME").And.Contain("ssh_set_cwd").And.NotEndWith("Repite la llamada.");
        }
    }
}
