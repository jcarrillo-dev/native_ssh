using System.Text;
using FluentAssertions;
using NativeSsh.Comun;

namespace NativeSsh.Test.Comun
{
    // Console.Error es del proceso: las pruebas que lo cambian corren sin otras a la vez.
    [CollectionDefinition(Nombre, DisableParallelization = true)]
    public sealed class ColeccionConsolaDelProceso
    {
        public const string Nombre = "la consola del proceso";
    }

    // Sin archivo, la traza interna va a stderr por Console.Error, el mismo escritor (y el mismo candado) que el log de consola:
    // una línea suya no cae a mitad de una entrada larga del log, que Console.Error vuelca en trozos de 256 caracteres (antes
    // iba por su propio flujo de stderr, y una línea de la traza cortó un aviso en el carácter 256). Entera y en UTF-8.
    [Collection(ColeccionConsolaDelProceso.Nombre)]
    public sealed class DestinoDepuracionInternaStderrTests
    {
        [Fact]
        public void SinArchivo_LaTrazaVaPorConsoleErrorEnteraYEnUtf8()
        {
            // Arrange
            const string Linea = "[DEBUG-INTERNAL] A.cs:1 M línea con eñe, acentos (ácido) y € ✓\n";
            TextWriter original = Console.Error;
            using StringWriter captura = new();
            string? aviso;

            // Act
            try
            {
                Console.SetError(captura);
                Stream destino = DestinoDepuracionInterna.Abrir(null, out aviso);
                destino.Write(Encoding.UTF8.GetBytes(Linea));
                destino.Flush();
            }
            finally
            {
                Console.SetError(original);
            }

            // Assert
            _ = aviso.Should().BeNull();
            _ = captura.ToString().Should().Contain(Linea);
        }
    }
}
