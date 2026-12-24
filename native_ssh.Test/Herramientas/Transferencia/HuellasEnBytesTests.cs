using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Transferencia;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // El sha256 que dan los scripts de la transferencia (el del archivo y el de cada trozo) se guarda en bytes, no en un string
    // (el de un contenido volcado no sale en la respuesta), y se puede poner a cero; lo mismo el del archivo local.
    public sealed class HuellasEnBytesTests
    {
        private static readonly byte[] Sha256 = SHA256.HashData("contenido"u8);
        private static readonly string Hex = Convert.ToHexStringLower(Sha256);

        [Fact]
        public void InterpretarScript_ElSha256DelArchivoYDeLosTrozos_EnBytes()
        {
            // Act
            HerramientasSsh.InformeScript informe = HerramientasSsh.InterpretarScript(Encoding.ASCII.GetBytes($"H sha256sum\nS 9\nW {Hex}\nT 0 5 {Hex}\nT 1 4 {Hex.ToUpperInvariant()}\nT 2 4 -\nT x 4 {Hex}\nT 3 4 {Hex} de-mas\n"));

            // Assert
            _ = informe.Sha256.Should().Equal(Sha256);
            _ = informe.Sha256Hex.Should().Be(Hex);
            _ = informe.Tamano.Should().Be(9);
            _ = informe.Trozos.Keys.Should().BeEquivalentTo([0, 1, 2]);
            _ = informe.Trozos[0].Should().Be((5L, informe.Trozos[0].Sha256));
            _ = informe.Trozos[0].Sha256.Should().Equal(Sha256);
            _ = informe.Trozos[1].Sha256.Should().BeEmpty("un sha256 que no son 64 hexadecimales en minúscula no cuadra con ninguno");
            _ = informe.Trozos[2].Sha256.Should().BeEmpty();
        }

        [Theory]
        [InlineData("W -")]
        [InlineData("W ")]
        [InlineData("W 0123")]
        public void InterpretarScript_Sha256NoValido_NoCuenta(string linea)
        {
            // Act
            HerramientasSsh.InformeScript informe = HerramientasSsh.InterpretarScript(Encoding.ASCII.GetBytes($"H sha256sum\n{linea}\n"));

            // Assert
            _ = informe.Sha256.Should().BeNull();
            _ = informe.Sha256Hex.Should().BeNull();
        }

        [Fact]
        public void InformeScript_Borrar_LosSha256QuedanACero()
        {
            // Arrange
            HerramientasSsh.InformeScript informe = HerramientasSsh.InterpretarScript(Encoding.ASCII.GetBytes($"W {Hex}\nT 0 5 {Hex}\n"));
            byte[] delArchivo = informe.Sha256!;
            byte[] delTrozo = informe.Trozos[0].Sha256;

            // Act
            informe.Borrar();

            // Assert
            _ = delArchivo.Should().HaveCount(32).And.OnlyContain(b => b == 0);
            _ = delTrozo.Should().HaveCount(32).And.OnlyContain(b => b == 0);
        }

        [Fact]
        public void HuellaArchivo_Borrar_ElSha256YLosDeLosTrozosQuedanACero()
        {
            // Arrange
            HuellaArchivo huella = new(9, [.. Sha256], 1234, [[.. Sha256], [.. Sha256]]);

            // Act
            huella.Borrar();

            // Assert
            _ = huella.Sha256.Should().OnlyContain(b => b == 0);
            _ = huella.Trozos.SelectMany(t => t).Should().OnlyContain(b => b == 0);
        }
    }
}
