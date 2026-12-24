using System.Net;
using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    public sealed partial class ColocacionInterrumpidaTests
    {
        // Una escritura volcada cuya sesión no llegó a conectarse y que un ssh_disconnect descarta mientras la subida se conecta: el
        // error es el de la sesión descartada, solo (no se envió nada y se puede repetir), no el «Error al escribir… mientras se
        // subía el contenido» de una subida que nunca empezó, con «la sesión se cerró» dentro.
        [Fact]
        public async Task EscrituraVolcada_LaDescartaUnDisconnectMientrasSeConecta_DiceQueLaDescarto()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            using SemaphoreSlim bloqueo = new(0, 1);
            _fabrica.BloqueoConexion = bloqueo;
            using ContenidoVolcado volcado = Volcar(4000, out RequestContext<CallToolRequestParams> contexto);
            Task<ResultadoEscritura> escritura = herramientas.EscribirArchivoAsync("ventana.ejemplo", "/tmp/descartada.txt", volcado.Marca, overwrite: true, contexto: contexto);
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.ConexionesRetenidas == 1, Limite);

            // Act
            _ = await herramientas.DesconectarAsync("ventana.ejemplo");
            NativeSshException ex = (await FluentActions.Awaiting(() => escritura.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            using AssertionScope condiciones = new();
            _ = ex.Message.Should().StartWith("No se ha hecho: un ssh_disconnect de ana@ventana.ejemplo:22 descartó la sesión de esta llamada antes de que terminara de conectarse, así que no se ha enviado nada.");
            _ = ex.Message.Should().NotContain("Error al escribir").And.NotContain("se cerró (ssh_disconnect)");
            _ = _fabrica.Conexiones.Should().Be(0, "la sesión no llegó a conectarse");
        }
    }
}
