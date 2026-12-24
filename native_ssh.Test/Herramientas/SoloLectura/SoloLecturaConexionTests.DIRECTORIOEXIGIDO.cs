using System.Net;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // La comprobación del directorio de trabajo que hacen la escritura volcada y la subida con una ruta relativa (un canal exec
    // que entra en él) es un canal de una herramienta que escribe: comprueba la dirección de la conexión antes de abrirse. Con
    // el nombre resolviendo aún a una dirección escribible y la conexión rehecha a una de solo lectura, ese canal no se abre.
    public sealed partial class SoloLecturaConexionTests
    {
        // ssh_set_cwd en la conexión escribible, que cae; el nombre sigue resolviendo a la escribible, pero la conexión que se
        // rehaga irá a la protegida. La escritura comprueba el modo con la conexión que tenía la sesión (escribible) y el primer
        // canal que abre (la comprobación del directorio) es el que reconecta.
        private async Task<HerramientasSsh> ConDirectorioYConexionCaidaAsync()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _ = (await herramientas.FijarDirectorioAsync("ventana.ejemplo", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _fabrica.Ultima!.Caer();
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            return herramientas;
        }

        [Fact]
        public async Task EscrituraVolcadaRelativa_ConexionRehechaALaProtegida_NoAbreElCanalDelDirectorio()
        {
            // Arrange
            HerramientasSsh herramientas = await ConDirectorioYConexionCaidaAsync();
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("solo lectura");
            _ = _fabrica.Conexiones.Should().Be(2, "la comprobación del directorio rehízo la conexión");
            _ = _fabrica.Ultima!.DireccionRemota.Should().Be(IPAddress.Parse("10.0.0.5"));
            _ = _fabrica.Ultima.ComandosExec.Should().BeEmpty("en la conexión protegida no se abre ningún canal: ni el del directorio ni la subida");
            _ = ComandosEnviados("rel.txt").Should().Be(0);
        }
    }
}
