using System.Text;
using FluentAssertions;
using NativeSsh.Seguridad;

namespace NativeSsh.Test.Configuracion
{
    // Con la salida de errores cerrada (quien lanza native_ssh con '2>&-'), escribir un aviso del arranque no lo tumba: el
    // aviso de PR_SET_DUMPABLE fallido promete «native_ssh sigue arrancando», y el del interruptor de las pruebas y los errores
    // con que no arranca tampoco pueden convertir el arranque en un aborto (antes: 134). Aquí, en el proceso, los avisos que
    // solo salen con el interruptor de volcados (nunca con el binario y el interruptor, que dejaría un volcado); el binario de
    // verdad con la salida cerrada o de solo lectura, sin el interruptor, en ArranqueSalidaDeErroresCerradaTests.
    public sealed class ArranqueSalidaCerradaTests
    {
        // Una salida que falla al escribir, como la de un descriptor cerrado: IOException o, con el descriptor 2 de solo lectura
        // (lo que deja '2>&-' en .NET), UnauthorizedAccessException (EBADF).
        private sealed class SalidaCerrada(bool isSoloLectura) : TextWriter
        {
            public override Encoding Encoding => Encoding.UTF8;

            private Exception Fallo() => isSoloLectura ? new UnauthorizedAccessException("Bad file descriptor") : new IOException("Bad file descriptor");

            public override void Write(char value) => throw Fallo();

            public override void Write(string? value) => throw Fallo();

            public override void WriteLine(string? value) => throw Fallo();

            public override void Flush() => throw Fallo();
        }

        [Theory]
        [InlineData("interruptor", false)]
        [InlineData("prctl", false)]
        [InlineData("error", false)]
        [InlineData("interruptor", true)]
        [InlineData("prctl", true)]
        [InlineData("error", true)]
        public void EscribirError_ConLaSalidaCerrada_NoLanza(string aviso, bool isSoloLectura)
        {
            // Arrange
            using SalidaCerrada cerrada = new(isSoloLectura);
            string texto = aviso switch
            {
                "interruptor" => ProteccionMemoria.AvisoInterruptorPruebas,
                "prctl" => ProteccionMemoria.AvisoSinProteccion(1),
                _ => "NATIVE_SSH_NIVEL_LOG='x' no es un nivel de log"
            };

            // Act + Assert
            _ = FluentActions.Invoking(() => Arranque.EscribirError(() => cerrada, texto)).Should().NotThrow();
        }
    }
}
