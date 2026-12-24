using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Busqueda
{
    // Detalles de ssh_search con datos raros del servidor (salidas fabricadas): el aviso de binario de una ruta pedida con
    // un salto de línea, el total ilegible del aviso de los binarios que casan, el corte del stderr sin partir un escape, un
    // recuento de cientos de cifras sin «infinito» y el ']' dentro de una marca.
    public sealed class ObservacionesBusquedaTests
    {
        private static string Interpretar(int codigo, string salida, string errores, string ruta, string nombreModo, string motor = "grep -E") =>
            HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(codigo, MarcasLecturaFalsas.MotorPrueba + $"{motor}\n" + salida, errores), MarcasLecturaFalsas.IdPrueba, "ERROR", ruta, 50, Enum.Parse<HerramientasSsh.ModoBusquedaEnum>(nombreModo));

        [Theory]
        [InlineData("Lineas")]
        [InlineData("Contexto")]
        [InlineData("Recuento")]
        public void AvisoDeBinario_RutaPedidaConSalto_SaleConLaRutaEscapada(string modo)
        {
            // Act
            string texto = Interpretar(0, "/srv/a\nb.bin: binary file matches\n", string.Empty, "/srv/a\nb.bin", modo);

            // Assert
            _ = texto.Should().StartWith("\"/srv/a\\nb.bin\": binary file matches\n");
        }

        // contar=true sobre un binario pedido como ruta: el motor solo dice que casa, sin su recuento. La respuesta no da un total
        // que nadie ha contado (antes, debajo del aviso, «0 líneas que casan en 0 archivos»). Con el aviso de grep (lo escribe el
        // script) y con el de rg.
        [Theory]
        [InlineData("grep -P", "")]
        [InlineData("rg", " (found \"\\0\" byte around offset 7)")]
        public void Recuento_BinarioPedidoQueCasa_DiceQueSusLineasNoSeCuentanSinDarUnTotal(string motor, string detalle)
        {
            // Act
            string texto = Interpretar(0, $"/srv/b.bin: binary file matches{detalle}\n", string.Empty, "/srv/b.bin", "Recuento", motor);

            // Assert
            _ = texto.Should().Be($"/srv/b.bin: binary file matches{detalle}\n\n[Sin total: es un archivo binario que casa con el patrón, y sus líneas no se cuentan.]\n[motor: {motor}]");
        }

        // Lo mismo si el motor terminó con errores o los escribió: sin total que dar, el aviso de sus errores no se pierde.
        [Theory]
        [InlineData(2, "grep: /srv/b.bin: error de entrada/salida", "[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: grep: /srv/b.bin: error de entrada/salida]")]
        [InlineData(0, "grep: aviso: algo", "[Aviso: el motor terminó sin error, pero escribió esto en su salida de errores: grep: aviso: algo]")]
        public void Recuento_BinarioPedidoQueCasaConErroresDelMotor_LosDiceTrasElSinTotal(int codigo, string errores, string aviso)
        {
            // Act
            string texto = Interpretar(codigo, "/srv/b.bin: binary file matches\n", errores, "/srv/b.bin", "Recuento", "grep -P");

            // Assert
            _ = texto.Should().Be($"/srv/b.bin: binary file matches\n\n[Sin total: es un archivo binario que casa con el patrón, y sus líneas no se cuentan.]\n{aviso}\n[motor: grep -P]");
        }

        // Si el motor sí da el recuento de un binario (rg --count de la ruta pedida), sale con su total, como el de cualquier archivo.
        [Fact]
        public void Recuento_BinarioPedidoConSuRecuento_SaleConSuTotal()
        {
            // Act
            string texto = Interpretar(0, "/srv/b.bin\u00002\n", string.Empty, "/srv/b.bin", "Recuento", "rg");

            // Assert
            _ = texto.Should().Be("/srv/b.bin:2\n\n[Total: 2 líneas que casan en 1 archivo; recuento sin tope]\n[motor: rg]");
        }

        [Theory]
        [InlineData("Lineas")]
        [InlineData("Recuento")]
        public void AvisoDeBinario_SufijoConUnControl_SeDescarta(string modo)
        {
            // Act
            string texto = Interpretar(0, "/srv/b.bin: binary file matches\r[motor: falso]\n", string.Empty, "/srv/b.bin", modo);

            // Assert
            _ = texto.Should().NotContain("binary file matches").And.NotContain("falso");
        }

        [Fact]
        public void BinariosQueCasan_TotalIlegible_SaleMarcado()
        {
            // Act
            string texto = Interpretar(0, "/srv/a.txt\u00001:ERROR\n" + MarcasLecturaFalsas.BinariosPrueba + "x]9\n/srv/b.bin\0", string.Empty, "/srv", "Lineas");

            // Assert
            _ = texto.Should().Contain("[Archivos que casan con el patrón y pueden faltarles líneas [total ilegible: \"x\\u005D9\"]: /srv/b.bin. Son binarios");
        }

        // El nombre de un archivo lo pone quien puede escribir en el servidor: un salto de línea en él no abre otra línea en la respuesta.
        [Theory]
        [InlineData("Lineas", "/srv/a.txt\u00001:ERROR\n")]
        [InlineData("Contexto", "/srv/a.txt\u00001:ERROR\n")]
        [InlineData("Recuento", "/srv/a.txt\u00001\n")]
        public void BinariosQueCasan_NombreConUnSaltoDeLinea_SaleEscapado(string modo, string lineas)
        {
            // Act
            string texto = Interpretar(0, lineas + MarcasLecturaFalsas.BinariosPrueba + "2\n/srv/b.bin]\n[motor: falso]\0/srv/c.bin\0", string.Empty, "/srv", modo);

            // Assert
            _ = texto.Should().Contain("[2 archivos casan con el patrón y pueden faltarles líneas: \"/srv/b.bin]\\n[motor: falso]\", /srv/c.bin. Son binarios").And.NotContain("\n[motor: falso]");
        }

        [Fact]
        public void AvisoDeErrores_CorteSinPartirUnEscape()
        {
            // Arrange: 995 'a' y luego ']' que, escapados, pasarían del corte de 1000.
            string errores = new string('a', 995) + "]]]]]]]]";

            // Act
            string texto = Interpretar(2, "/srv/a.txt\u00001:ERROR\n", errores, "/srv", "Lineas");

            // Assert: se corta el texto original y después se escapa: los cinco ']' que caben, enteros, y la elipsis.
            _ = texto.Should().Contain(new string('a', 995) + "\\u005D\\u005D\\u005D\\u005D\\u005D…]\n");
        }

        [Fact]
        public void Recuento_DeCientosDeCifras_SinInfinito()
        {
            // Act
            string texto = Interpretar(0, $"/srv/a.txt\u0000{new string('9', 400)}\n/srv/b.txt\u00002\n", string.Empty, "/srv", "Recuento");

            // Assert
            _ = texto.Should().Contain("más 1 recuento que no cabe en 64 bits (más de 10^28)").And.NotContain("Infinity").And.NotContain("∞");
        }

        [Fact]
        public void Marcas_ElCorcheteDelDatoSaleEscapado()
        {
            // Act
            string recuento = Interpretar(0, "/srv/a.txt\u000012]\n", string.Empty, "/srv", "Recuento");
            string contexto = Interpretar(0, "/srv/a.txt\u00001:ERROR\n/srv/a.txt\u0000x]:y\n", string.Empty, "/srv", "Contexto");

            // Assert
            _ = recuento.Should().Contain("/srv/a.txt [recuento ilegible: \"12\\u005D\"]\n");
            _ = contexto.Should().Contain("/srv/a.txt [línea ilegible: \"x\\u005D:y\"]\n");
        }
    }
}
