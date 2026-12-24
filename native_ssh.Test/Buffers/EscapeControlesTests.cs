using FluentAssertions;
using NativeSsh.Buffers;

namespace NativeSsh.Test.Buffers
{
    // El escape de una línea de log (EscapeControles.EscaparLineaDeLog) con el salto de línea de la plataforma que se le pasa: el
    // de Linux ('\n') y el de Windows ('\r\n'), los dos probados aquí en cualquier sistema. Cada salto de un mensaje de log sale
    // como el salto de la plataforma, el único que la consola de .NET sangra en las líneas siguientes: un '\n' suelto pasa a
    // ser el de la plataforma; el de la plataforma se queda; un '\r' que no es parte de él se escapa, como los demás
    // controles; el tabulador se queda.
    public sealed class EscapeControlesTests
    {
        private const string SaltoDeWindows = "\r\n";
        private const string SaltoDeLinux = "\n";

        [Theory]
        [InlineData("a\nb", "a\r\nb")]
        [InlineData("a\r\nb", "a\r\nb")]
        [InlineData("a\rb", "a\\rb")]
        [InlineData("a\r\r\nb", "a\\r\r\nb")]
        [InlineData("a\n\r\nb\n", "a\r\n\r\nb\r\n")]
        [InlineData("\nwarn: NativeSsh.Falso[999]", "\r\nwarn: NativeSsh.Falso[999]")]
        [InlineData("a\tb", "a\tb")]
        [InlineData("a\u001b[2Kb\u0085c\u2028d\u007fe\u0007", "a\\u001B[2Kb\\u0085c\\u2028d\\u007Fe\\u0007")]
        public void ConElSaltoDeWindows_CadaSaltoSaleComoElDeLaPlataforma(string texto, string esperado)
        {
            // Act
            string linea = EscapeControles.EscaparLineaDeLog(texto, SaltoDeWindows);

            // Assert
            _ = linea.Should().Be(esperado);
        }

        // En Linux, como hoy: el '\n' y el tabulador se quedan, y el '\r' de un CRLF se escapa.
        [Theory]
        [InlineData("a\nb", "a\nb")]
        [InlineData("a\r\nb", "a\\r\nb")]
        [InlineData("a\rb", "a\\rb")]
        [InlineData("a\tb", "a\tb")]
        [InlineData("a\u001b[2Kb\u0085c\u2028d\u007fe\u0007", "a\\u001B[2Kb\\u0085c\\u2028d\\u007Fe\\u0007")]
        public void ConElSaltoDeLinux_ComoHoy(string texto, string esperado)
        {
            // Act
            string linea = EscapeControles.EscaparLineaDeLog(texto, SaltoDeLinux);

            // Assert
            _ = linea.Should().Be(esperado);
        }

        // Sin nada que cambiar, el mismo string: la línea pasa tal cual a la consola (ProveedorLogsTapado).
        [Theory]
        [InlineData("sin nada que cambiar", SaltoDeWindows)]
        [InlineData("con su salto\r\ny un tabulador\t", SaltoDeWindows)]
        [InlineData("sin nada que cambiar", SaltoDeLinux)]
        [InlineData("con su salto\ny un tabulador\t", SaltoDeLinux)]
        public void SinNadaQueCambiar_DevuelveElMismoTexto(string texto, string salto)
        {
            // Act
            string linea = EscapeControles.EscaparLineaDeLog(texto, salto);

            // Assert
            _ = ReferenceEquals(linea, texto).Should().BeTrue();
        }
    }
}
