using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;

namespace NativeSsh.Test.Buffers
{
    // La forma de cada secreto sin lo que quitan al citar texto del servidor RespuestaSinBash.Limpiar y HerramientasSsh.Sanear:
    // se guarda solo si es otra y no es más corta que MinBytes, en un array fijado como las demás, y se pone a cero al cerrar la
    // sesión (Liberar) y al quitar el registro (Quitar).
    public sealed class SecretosSesionFormasQuitadasTests
    {
        private const string ConSeparador = "Qx7v\"Wz\u2028n-k9";
        private const string SinSeparador = "Qx7v\"Wzn-k9";

        private static byte[] Utf8(string texto) => Encoding.UTF8.GetBytes(texto);

        private static int Cuantas(byte[][] copias, string forma) => copias.Count(c => c.AsSpan().SequenceEqual(Utf8(forma)));

        // Limpiar y Sanear quitan los dos el U+2028 (la misma forma, dos veces); solo Sanear quita « y ».
        [Fact]
        public void ConSeparadorYComillasLatinas_GuardaLaFormaDeCadaLimpieza()
        {
            // Arrange
            SecretosSesion secretos = new();

            // Act
            _ = secretos.Registrar(Utf8(ConSeparador));
            _ = secretos.Registrar(Utf8("pa«ss»Wd9"));
            byte[][] copias = secretos.CopiasParaPruebas();

            // Assert
            using (new AssertionScope())
            {
                _ = Cuantas(copias, SinSeparador).Should().Be(2, "la de Limpiar y la de Sanear");
                _ = Cuantas(copias, "passWd9").Should().Be(1, "solo la de Sanear: Limpiar no quita « ni »");
            }

            secretos.Liberar();
        }

        [Fact]
        public void Liberar_PoneACeroTambienLasFormasQuitadas()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Utf8(ConSeparador));
            byte[][] copias = secretos.CopiasParaPruebas();
            int quitadas = Cuantas(copias, SinSeparador);

            // Act
            secretos.Liberar();

            // Assert
            using (new AssertionScope())
            {
                _ = quitadas.Should().Be(2);
                _ = copias.Should().AllSatisfy(c => c.Should().OnlyContain(b => b == 0));
            }
        }

        [Fact]
        public void Quitar_PoneACeroTambienLasFormasQuitadas()
        {
            // Arrange
            SecretosSesion secretos = new();
            object registro = secretos.Registrar(Utf8(ConSeparador))!;
            byte[][] copias = secretos.CopiasParaPruebas();
            int quitadas = Cuantas(copias, SinSeparador);

            // Act
            secretos.Quitar(registro);

            // Assert
            using (new AssertionScope())
            {
                _ = quitadas.Should().Be(2);
                _ = copias.Should().AllSatisfy(c => c.Should().OnlyContain(b => b == 0));
            }

            secretos.Liberar();
        }

        // Sin nada que quitar, ninguna forma más que el secreto.
        [Fact]
        public void SinNadaQueQuitar_NoHayFormaQuitada()
        {
            // Arrange
            SecretosSesion secretos = new();

            // Act
            _ = secretos.Registrar(Utf8("Zq8mK3vR7tLp"));

            // Assert
            _ = secretos.CopiasParaPruebas().Should().ContainSingle().Which.Should().Equal(Utf8("Zq8mK3vR7tLp"));
            secretos.Liberar();
        }

        // Una forma sin el separador más corta que MinBytes no se guarda: aparecería por casualidad en cualquier texto.
        [Fact]
        public void ConLaFormaQuitadaMasCortaQueMinBytes_NoSeGuarda()
        {
            // Arrange
            SecretosSesion secretos = new();

            // Act
            _ = secretos.Registrar(Utf8("x\u2028yz"));

            // Assert
            _ = Cuantas(secretos.CopiasParaPruebas(), "xyz").Should().Be(0);
            secretos.Liberar();
        }
    }
}
