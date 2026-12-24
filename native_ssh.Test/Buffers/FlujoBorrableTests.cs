using System.Linq;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;

namespace NativeSsh.Test.Buffers
{
    // El flujo en memoria de lo que devuelve un canal exec no deja copias: el array que abandona al crecer vuelve a cero a su
    // pool (PoolFijado), y el último, al borrarlo o al liberar el flujo.
    public sealed class FlujoBorrableTests
    {
        [Fact]
        public void Write_ConservaLoEscritoAlCrecer()
        {
            // Arrange
            using FlujoBorrable flujo = new();
            byte[] datos = [.. Enumerable.Range(0, 5000).Select(i => (byte)(i % 251))];

            // Act
            flujo.Write(datos.AsSpan(0, 100));
            flujo.Write(datos, 100, 4900);

            // Assert
            _ = flujo.Length.Should().Be(5000);
            _ = flujo.Escrito.ToArray().Should().Equal(datos);
        }

        [Fact]
        public void Write_AlCrecer_ElArrayAnteriorQuedaACero()
        {
            // Arrange
            using FlujoBorrable flujo = new();
            flujo.Write("CLAVE_SECRETA=valor-de-prueba"u8);
            byte[] anterior = flujo.Bufer;

            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => flujo.Write(new byte[4096]));

            // Assert
            _ = flujo.Bufer.Should().NotBeSameAs(anterior);
            _ = devueltos.Should().ContainSingle().Which.Should().Be((anterior.Length, true));
            _ = Encoding.ASCII.GetString(flujo.Escrito.Span[..29]).Should().Be("CLAVE_SECRETA=valor-de-prueba");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BorrarODispose_ElArrayQuedaACeroYElFlujoVacio(bool isDispose)
        {
            // Arrange
            FlujoBorrable flujo = new();
            flujo.Write("CLAVE_SECRETA=valor-de-prueba"u8);
            byte[] array = flujo.Bufer;

            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() =>
            {
                if (isDispose)
                    flujo.Dispose();
                else
                    flujo.Borrar();
            });

            // Assert
            _ = array.Should().NotBeEmpty();
            _ = devueltos.Should().ContainSingle().Which.Should().Be((array.Length, true));
            _ = flujo.Length.Should().Be(0);
            _ = flujo.Escrito.IsEmpty.Should().BeTrue();
        }
    }
}
