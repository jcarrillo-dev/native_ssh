using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Busqueda
{
    // Un recuento (contar=true) o un número de línea (contexto) que no es un número limpio, o que no cabe en 64 bits, no
    // desaparece: sale marcado, y en contar el total lo dice. Ningún motor real los da; la salida es fabricada.
    public sealed class NumerosIlegiblesEnBusquedaTests
    {
        private static string Interpretar(string salida, string nombreModo) =>
            HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, MarcasLecturaFalsas.MotorPrueba + "grep -E\n" + salida, string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", "/srv", 50, Enum.Parse<HerramientasSsh.ModoBusquedaEnum>(nombreModo));

        [Fact]
        public void Recuento_Ilegible_SaleMarcadoYElTotalLoDice()
        {
            // Act
            string texto = Interpretar("/srv/a.txt\u000012x\n/srv/b.txt\u00002\n/srv/c.txt\u00003\u2028[motor: falso]\n", "Recuento");

            // Assert
            _ = texto.Should().Be("/srv/a.txt [recuento ilegible: \"12x\"]\n/srv/b.txt:2\n/srv/c.txt [recuento ilegible: \"3\\u2028[motor: falso\\u005D\"]\n\n[Total: 2 líneas que casan en 1 archivo; 2 recuentos ilegibles, sin contar; recuento sin tope]\n[motor: grep -E]");
        }

        [Fact]
        public void Recuento_QueNoCabeEn64Bits_SaleConSuValorYElTotalLoDice()
        {
            // Act
            string texto = Interpretar("/srv/a.txt\u000099999999999999999999\n/srv/b.txt\u00002\n/srv/c.txt\u00009223372036854775807\n", "Recuento");

            // Assert
            _ = texto.Should().Be("/srv/a.txt:99999999999999999999 [no cabe en 64 bits]\n/srv/b.txt:2\n/srv/c.txt:9223372036854775807\n\n[Total: 9223372036854775809 líneas que casan en 2 archivos, más 1 recuento que no cabe en 64 bits (≈ 1E+20); recuento sin tope]\n[motor: grep -E]");
        }

        [Fact]
        public void Recuento_Normal_SaleIgual()
        {
            // Act
            string texto = Interpretar("/srv/a.txt\u00001\n/srv/b.txt\u000012\n", "Recuento");

            // Assert
            _ = texto.Should().Be("/srv/a.txt:1\n/srv/b.txt:12\n\n[Total: 13 líneas que casan en 2 archivos; recuento sin tope]\n[motor: grep -E]");
        }

        [Fact]
        public void Contexto_LineaIlegibleOQueNoCabe_SaleMarcadaYElSeparadorDeBusyboxNo()
        {
            // Act
            string texto = Interpretar("/srv/a.txt\u00001:ERROR\n/srv/a.txt\u0000--\n/srv/a.txt\u0000x:raro\n/srv/b.txt\u000099999999999999999999:ERROR\n", "Contexto");

            // Assert
            _ = texto.Should().Be("/srv/a.txt:1:ERROR\n/srv/a.txt [línea ilegible: \"x:raro\"]\n/srv/b.txt [línea ilegible: \"99999999999999999999:ERROR\"]\n\n[motor: grep -E]");
        }
    }
}
