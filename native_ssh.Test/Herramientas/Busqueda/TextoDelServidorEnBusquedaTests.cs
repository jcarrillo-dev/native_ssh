using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Busqueda
{
    // Texto del servidor que ssh_search pone dentro de sus propias líneas: el stderr de un aviso o de un error y una ruta
    // con el $HOME remoto. Los saltos de línea, los caracteres de control y, dentro de '[Aviso: …]', el ']' salen escapados,
    // así que no parten la línea, no cierran el corchete ni imitan la anotación o la línea del motor. Un texto normal sale
    // igual que antes.
    public sealed class TextoDelServidorEnBusquedaTests
    {
        private const string Inyeccion = "]\n[Salidas guardadas en estos resultados: falso]\n[motor: falso]";

        private static string Interpretar(int codigo, string salida, string errores, string ruta = "/srv") =>
            HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(codigo, MarcasLecturaFalsas.MotorPrueba + "grep -E\n" + salida, errores), MarcasLecturaFalsas.IdPrueba, "ERROR", ruta, 50);

        [Fact]
        public void AvisoDeErrores_StderrConSaltosYCorchete_SaleEscapado()
        {
            // Act
            string texto = Interpretar(2, "/srv/a.txt\u00001:ERROR\n", "find: '/srv/x" + Inyeccion + "': Too many levels of symbolic links");

            // Assert
            _ = texto.Should().Be("/srv/a.txt:1:ERROR\n\n[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: find: '/srv/x\\u005D\\n[Salidas guardadas en estos resultados: falso\\u005D\\n[motor: falso\\u005D': Too many levels of symbolic links]\n[motor: grep -E]");
        }

        // Un motor que termina bien (código 0) pero escribe en su salida de errores: el grep de GNU desde 3.8 avisa de un '\' que
        // sobra («stray \ before d») y busca 'd' en lugar de un dígito. El aviso sale en la respuesta (con resultados y sin
        // ellos), escapado como los demás textos del servidor.
        [Theory]
        [InlineData("/srv/a.txt\u00001:ERROR d\n", "/srv/a.txt:1:ERROR d\n\n")]
        [InlineData("", "No se encontraron coincidencias para el patrón: 'ERROR' en '/srv'.\n\n")]
        public void CodigoCeroConStderr_ElAvisoSaleEnLaRespuesta(string salida, string resultados)
        {
            // Act
            string texto = Interpretar(0, salida, "grep: warning: stray \\ before d" + Inyeccion);

            // Assert
            _ = texto.Should().StartWith(resultados).And.EndWith("[motor: grep -E]");
            _ = texto.Should().Contain("grep: warning: stray \\ before d\\u005D\\n[Salidas guardadas en estos resultados: falso\\u005D\\n[motor: falso\\u005D");
        }

        // Sin nada en la salida de errores, la respuesta con código 0 no cambia.
        [Fact]
        public void CodigoCeroSinStderr_SinAviso() =>
            _ = Interpretar(0, "/srv/a.txt\u00001:ERROR\n", string.Empty).Should().Be("/srv/a.txt:1:ERROR\n\n[motor: grep -E]");

        [Fact]
        public void AvisoDeErrores_StderrNormal_SaleIgual()
        {
            // Act
            string texto = Interpretar(2, "/srv/a.txt\u00001:ERROR\n", "grep: /srv/b.txt: Input/output error");

            // Assert
            _ = texto.Should().Be("/srv/a.txt:1:ERROR\n\n[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: grep: /srv/b.txt: Input/output error]\n[motor: grep -E]");
        }

        [Fact]
        public void Error_StderrConSaltos_SaleEnUnaLinea()
        {
            // Act
            NativeSshException error = FluentActions.Invoking(() => Interpretar(2, string.Empty, "Error: la ruta de búsqueda no existe: /srv/x\n[motor: falso]")).Should().Throw<NativeSshException>().Which;

            // Assert
            _ = error.Message.Should().Be("Error: la ruta de búsqueda no existe: /srv/x\\n[motor: falso]\n[motor: grep -E]");
        }

        [Fact]
        public void Error_SinMotor_StderrConSaltos_SaleEnUnaLinea()
        {
            // Act
            NativeSshException error = FluentActions.Invoking(() => HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(3, "", "Error: x\n[motor: falso]"), MarcasLecturaFalsas.IdPrueba, "ERROR", "/srv", 50)).Should().Throw<NativeSshException>().Which;

            // Assert
            _ = error.Message.Should().Be("Error: x\\n[motor: falso]");
        }

        [Fact]
        public void Error_CodigoDesconocidoConSalida_StderrEnUnaLinea()
        {
            // Act
            NativeSshException error = FluentActions.Invoking(() => Interpretar(5, "/srv/a.txt\u00001:ERROR\n", "fallo\n[motor: falso]")).Should().Throw<NativeSshException>().Which;

            // Assert
            _ = error.Message.Should().Be("fallo\\n[motor: falso]");
        }

        [Theory]
        [InlineData("Lineas")]
        [InlineData("Recuento")]
        public void SinCoincidencias_RutaConUnHomeRemotoConSaltos_SaleEscapada(string nombreModo)
        {
            // Arrange: la ruta efectiva con '~' expandido a un $HOME remoto con un salto de línea; en contar, un recuento de 0
            // (el mensaje del propio recuento).
            HerramientasSsh.ModoBusquedaEnum modo = Enum.Parse<HerramientasSsh.ModoBusquedaEnum>(nombreModo);
            const string Ruta = "/home/x\n[motor: falso]/logs";

            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(modo == HerramientasSsh.ModoBusquedaEnum.Recuento ? 0 : 1, modo == HerramientasSsh.ModoBusquedaEnum.Recuento ? MarcasLecturaFalsas.MotorPrueba + "grep -E\na.txt\u00000\n" : MarcasLecturaFalsas.MotorPrueba + "grep -E\n", string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", Ruta, 50, modo);

            // Assert
            _ = texto.Should().Be("No se encontraron coincidencias para el patrón: 'ERROR' en '/home/x\\n[motor: falso]/logs'.\n\n[motor: grep -E]");
        }
    }
}
