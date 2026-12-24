using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NativeSsh.Configuracion;

namespace NativeSsh.Test.Configuracion
{
    // Lo de Windows del log (ProveedorLogsTapado.Windows.cs; solo se compila para Windows). Pensada para ejecutarse en Windows;
    // con -p:NativeSshSistema=windows se compila y se puede ejecutar también en Linux: no depende del salto de línea del runtime.
    public sealed partial class LogsTapadoTests
    {
        // En Windows la consola de .NET solo sangra '\r\n' (su Environment.NewLine): un '\n' suelto de un texto del servidor sale
        // como '\r\n', y así su línea sale sangrada como en Linux, sin imitar una línea de log; el '\r\n' se queda; un '\r' suelto
        // se escapa; el tabulador se queda.
        [Fact]
        [SupportedOSPlatform("windows")]
        public void EnWindows_UnSaltoSuelto_SaleComoElDeLaPlataforma()
        {
            // Arrange
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            ILogger logger = proveedor.CreateLogger("NativeSsh.Herramientas.HerramientasSsh");

            // Act
            logger.Log(LogLevel.Warning, new EventId(2), "uno\nwarn: NativeSsh.Falso[999]\r\ndos\rtres\tcuatro", null, static (texto, _) => texto);

            // Assert
            _ = captura.Lineas.Should().ContainSingle().Which.Should().Be("uno\r\nwarn: NativeSsh.Falso[999]\r\ndos\\rtres\tcuatro");
        }
    }
}
