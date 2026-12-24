using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion
{
    // Lo que ssh_status calcula de una transferencia en curso (velocidad de los últimos 5 s y
    // tiempo restante) y el plazo de colocación que crece con el tamaño, con un reloj manual.
    public sealed class EstadoTransferenciaTests
    {
        private static (EstadoTransferencia Estado, RelojFalso Reloj) Nuevo(long total)
        {
            RelojFalso reloj = new();
            // Como un reloj real, lejos del origen: la primera muestra se toma (su intervalo cuenta desde 0).
            reloj.Avanzar(TimeSpan.FromSeconds(10));
            EstadoTransferencia estado = new("ssh_upload_file", "a", "b", reloj);
            estado.FijarTotal(total);
            return (estado, reloj);
        }

        // 1000 bytes en t=0 y otros 1000 en t=1 s; a los 2 s: la reciente, desde la primera muestra de la ventana (1000 B en 2 s),
        // la media (2000 B en 2 s) y lo que queda (3000 B) a la reciente.
        [Fact]
        public void VelocidadRecienteYTiempoRestante_DeLasMuestrasDeLaVentana()
        {
            // Arrange
            (EstadoTransferencia estado, RelojFalso reloj) = Nuevo(5000);
            estado.Sumar(1000);
            reloj.Avanzar(TimeSpan.FromSeconds(1));
            estado.Sumar(1000);
            reloj.Avanzar(TimeSpan.FromSeconds(1));

            // Act
            double? reciente = estado.BytesPorSegundoReciente;
            double? media = estado.BytesPorSegundoMedia;
            double? restantes = estado.SegundosRestantes;

            // Assert
            _ = reciente.Should().Be(500);
            _ = media.Should().Be(1000);
            _ = restantes.Should().Be(6);
            _ = estado.Describir().Should().Contain("500 B/s").And.Contain("quedan unos 6 s");
        }

        // Sin muestras en los últimos 5 s (parada), la reciente no hay y el tiempo restante va a la media.
        [Fact]
        public void SinMuestrasRecientes_ElTiempoRestanteVaALaMedia()
        {
            // Arrange
            (EstadoTransferencia estado, RelojFalso reloj) = Nuevo(5000);
            estado.Sumar(2000);
            reloj.Avanzar(TimeSpan.FromSeconds(8));

            // Act
            double? reciente = estado.BytesPorSegundoReciente;
            double? restantes = estado.SegundosRestantes;

            // Assert
            _ = reciente.Should().BeNull();
            _ = restantes.Should().Be(12);
        }

        // Con menos de 0,2 s desde la muestra, no hay velocidad reciente (sería ruido); sin total, no hay tiempo restante.
        [Fact]
        public void MuestraDemasiadoReciente_OSinTotal_SinValor()
        {
            // Arrange
            (EstadoTransferencia estado, RelojFalso reloj) = Nuevo(-1);
            estado.Sumar(1000);
            reloj.Avanzar(TimeSpan.FromMilliseconds(100));

            // Act
            double? reciente = estado.BytesPorSegundoReciente;
            double? restantes = estado.SegundosRestantes;

            // Assert
            _ = reciente.Should().BeNull();
            _ = restantes.Should().BeNull();
        }

        // El plazo de colocar lo subido: 60 s, más 1 s por cada 20 MiB, hasta 1 h.
        [Theory]
        [InlineData(0L, 60)]
        [InlineData((20L * 1024 * 1024) - 1, 60)]
        [InlineData(20L * 1024 * 1024, 61)]
        [InlineData(512L * 1024 * 1024, 85)]
        [InlineData(long.MaxValue, 3600)]
        public void PlazoDeColocacion_CreceConElTamano(long total, int esperado) =>
            _ = HerramientasSsh.PlazoColocacionSegundos(total).Should().Be(esperado);
    }
}
