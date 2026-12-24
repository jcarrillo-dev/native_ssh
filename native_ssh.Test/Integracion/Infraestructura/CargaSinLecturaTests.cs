using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using static NativeSsh.Test.Integracion.Infraestructura.CargaSinLectura;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // La premisa del envío bloqueado en el socket (CargaSinLectura.IsEnvioBloqueadoEnElSocket), sobre muestras fabricadas: solo
    // se cumple con las colas quietas, la escritura sin terminar y ventana en algún canal, durante las muestras pedidas.
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class CargaSinLecturaTests
    {
        private static List<MuestraEnvio> Quietas(int cuantas, double desde = 2) =>
            [.. Enumerable.Range(0, cuantas).Select(i => new MuestraEnvio(3411008, 131072, desde + (i * 0.02), HasVentana: true))];

        [Fact]
        public void ColasQuietasEscrituraSinTerminarYVentana_SeCumple() =>
            _ = IsEnvioBloqueadoEnElSocket(Quietas(MuestrasEnvioBloqueado), MuestrasEnvioBloqueado).Should().BeTrue();

        [Fact]
        public void UnaMuestraMenosDeLasPedidas_NoSeCumple() =>
            _ = IsEnvioBloqueadoEnElSocket(Quietas(MuestrasEnvioBloqueado - 1), MuestrasEnvioBloqueado).Should().BeFalse();

        [Fact]
        public void RachaQuietaTrasMuestrasQueCambian_SeCumple()
        {
            // Arrange: el servidor aún leía al principio.
            List<MuestraEnvio> muestras = [.. Enumerable.Range(0, 5).Select(i => new MuestraEnvio(4000000 - (i * 100000), 131072, 1 + (i * 0.02), HasVentana: true)), .. Quietas(MuestrasEnvioBloqueado, desde: 2)];

            // Act
            bool isBloqueado = IsEnvioBloqueadoEnElSocket(muestras, MuestrasEnvioBloqueado);

            // Assert
            _ = isBloqueado.Should().BeTrue();
        }

        // Cada condición por separado: una sola muestra que la incumple en medio de la racha la rompe.
        [Theory]
        [InlineData("el servidor lee: la cola de envío baja")]
        [InlineData("el núcleo acepta datos: la cola de envío sube")]
        [InlineData("el sshd lee: lo recibido sin leer cambia")]
        [InlineData("la escritura al shell terminó: sus segundos no crecen")]
        [InlineData("sin ventana en ningún canal: es el control de flujo de SSH")]
        public void UnaCondicionQueNoSeCumpleEnLaRacha_NoSeCumple(string caso)
        {
            // Arrange
            List<MuestraEnvio> muestras = Quietas(MuestrasEnvioBloqueado);
            int medio = MuestrasEnvioBloqueado / 2;
            MuestraEnvio m = muestras[medio];
            muestras[medio] = caso switch
            {
                "el servidor lee: la cola de envío baja" => m with { ColaEnvio = m.ColaEnvio - 65536 },
                "el núcleo acepta datos: la cola de envío sube" => m with { ColaEnvio = m.ColaEnvio + 65536 },
                "el sshd lee: lo recibido sin leer cambia" => m with { RecibidoServidor = 0 },
                "la escritura al shell terminó: sus segundos no crecen" => m with { SegundosEnEscritura = muestras[medio - 1].SegundosEnEscritura },
                _ => m with { HasVentana = false }
            };

            // Act
            bool isBloqueado = IsEnvioBloqueadoEnElSocket(muestras, MuestrasEnvioBloqueado);

            // Assert
            _ = isBloqueado.Should().BeFalse(caso);
        }

        [Fact]
        public void TodasSinVentana_NoSeCumple() =>
            _ = IsEnvioBloqueadoEnElSocket([.. Quietas(MuestrasEnvioBloqueado).Select(m => m with { HasVentana = false })], MuestrasEnvioBloqueado).Should().BeFalse();
    }
}
