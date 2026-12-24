using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Descripciones
{
    public sealed partial class DescripcionesContratoTests
    {
        // La escritura de un contenido grande sigue por el shell también cuando el servidor
        // rechaza el canal por tener todas sus sesiones ocupadas, no solo con MaxSessions 1.
        [Fact]
        public void Escritura_DiceQueSiguePorElShellSiElServidorNoAdmiteOtroCanal()
        {
            // Act
            string escritura = Descripcion("ssh_write_file");

            // Assert
            _ = escritura.Should().Contain("por encima de 320 KiB native_ssh sube el contenido por un canal aparte antes de colocarlo, con las mismas garantías");
            _ = HerramientasSsh.Guia("escritura").Should().Contain("si el servidor no admite otro canal (por ejemplo, MaxSessions 1 o todos ocupados)");
        }
    }
}
