using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace NativeSsh.Test.Configuracion
{
    // NATIVE_SSH_NIVEL_LOG: un nombre de LogLevel sin distinguir mayúsculas; sin variable, Information. Lo demás (una errata o
    // un número, que Enum.TryParse aceptaba como un nivel inexistente) da Information con un aviso, nunca en silencio.
    public class NivelLogTests
    {
        [Theory]
        [InlineData(null, LogLevel.Information)]
        [InlineData("", LogLevel.Information)]
        [InlineData("Trace", LogLevel.Trace)]
        [InlineData("debug", LogLevel.Debug)]
        [InlineData(" WARNING ", LogLevel.Warning)]
        [InlineData("none", LogLevel.None)]
        public void NombresDeNivel_SinAviso(string? valor, LogLevel esperado)
        {
            // Act
            LogLevel nivel = Arranque.LeerNivelLog(valor, out string? aviso);

            // Assert
            _ = nivel.Should().Be(esperado);
            _ = aviso.Should().BeNull();
        }

        [Theory]
        [InlineData("info")]
        [InlineData("7")]
        [InlineData("-1")]
        [InlineData("Trace,Debug")]
        public void ValorQueNoEsUnNivel_InformationConAviso(string valor)
        {
            // Act
            LogLevel nivel = Arranque.LeerNivelLog(valor, out string? aviso);

            // Assert
            _ = nivel.Should().Be(LogLevel.Information);
            _ = aviso.Should().Contain($"'{valor}'").And.Contain("Information");
        }
    }
}
