using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NativeSsh.Configuracion;

namespace NativeSsh.Test.Configuracion
{
    // Lo de Linux del log (ProveedorLogsTapado.Linux.cs; solo se compila para Linux): el salto de línea del sistema es '\n'.
    public sealed partial class LogsTapadoTests
    {
        // En Linux el salto de línea es solo '\n': un '\r' delante de él (el CRLF de un texto del servidor) se escapa como otro
        // cualquiera, y el '\n' y el tabulador se quedan.
        [Fact]
        [SupportedOSPlatform("linux")]
        [Trait("Categoria", "SoloLinux")]
        public void EnLinux_UnRetornoDeCarroAntesDeUnSalto_SeEscapa()
        {
            // Arrange
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            ILogger logger = proveedor.CreateLogger("NativeSsh.Herramientas.HerramientasSsh");

            // Act
            logger.Log(LogLevel.Warning, new EventId(2), "línea del servidor\r\nwarn: NativeSsh.Falso[999]\nsigue\tcon tabulador", null, static (texto, _) => texto);

            // Assert
            _ = captura.Lineas.Should().ContainSingle().Which.Should().Be("línea del servidor\\r\nwarn: NativeSsh.Falso[999]\nsigue\tcon tabulador");
        }
    }
}
