using System.Text;
using System.Text.Json;
using FluentAssertions;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // El valor de una cadena JSON se desescapa en flujo (por trozos, sin un búfer del tamaño del valor) y da exactamente los
    // bytes que da System.Text.Json (Utf8JsonReader.CopyString): UTF-8 tal cual, los escapes cortos, \u0000 (NUL), el BOM,
    // CRLF y los pares sustitutos. Lo que no es una cadena JSON válida se rechaza (fallo cerrado), nunca se escribe a medias
    // como si nada.
    public sealed class DesescapadorJsonTests
    {
        // Los bytes entre comillas de la cadena JSON de 'texto' (con los escapes de System.Text.Json, que escapa lo no ASCII).
        private static readonly JsonSerializerOptions Escapando = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Default };

        private static readonly JsonSerializerOptions TalCual = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private static byte[] Crudo(string texto, bool isNoAsciiTalCual = false)
        {
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(texto, isNoAsciiTalCual ? TalCual : Escapando);
            return json[1..^1];
        }

        private static byte[] Esperado(byte[] crudo)
        {
            byte[] entrecomillado = [(byte)'"', .. crudo, (byte)'"'];
            Utf8JsonReader lector = new(entrecomillado);
            _ = lector.Read();
            byte[] destino = new byte[crudo.Length];
            return destino[..lector.CopyString(destino)];
        }

        private static byte[] Desescapar(byte[] crudo, int trozo)
        {
            using MemoryStream destino = new();
            long escritos = DesescapadorJson.Escribir(crudo, destino, new byte[trozo]);
            _ = escritos.Should().Be(destino.Length);
            return destino.ToArray();
        }

        public static TheoryData<string> Textos() =>
        [
            "",
            "hola",
            "linea1\r\nlinea2\n",
            "\uFEFFcon BOM",
            "a\0b\0",
            "comillas \" y barras \\ y / y \b\f\t",
            "ñ é 中文 \u2028 \u2029",
            "no BMP \U0001F600\U0001F680 fin",
            "\U0001F600",
            "\u007F\u0080\u07FF\u0800\uFFFF",
        ];

        [Theory]
        [MemberData(nameof(Textos))]
        public void IgualQueSystemTextJson_ConTodosLosTamanosDeTrozo(string texto)
        {
            foreach (bool isTalCual in new[] { false, true })
            {
                // Arrange
                byte[] crudo = Crudo(texto, isTalCual);
                byte[] esperado = Esperado(crudo);

                // Act & Assert: el trozo mínimo (4 bytes, lo que ocupa el carácter más largo) y varios más.
                foreach (int trozo in new[] { 4, 5, 7, 16, 64 * 1024 })
                    _ = Desescapar(crudo, trozo).Should().Equal(esperado, $"trozo {trozo}, tal cual {isTalCual}");
                _ = Encoding.UTF8.GetString(esperado).Should().Be(texto);
            }
        }

        // Escapes escritos a mano: en minúsculas y mayúsculas, \/ y un par sustituto escapado.
        [Theory]
        [InlineData(@"\u00e9\u00E9", "\u00e9\u00e9")]
        [InlineData(@"\/\/", "//")]
        [InlineData(@"😀", "\U0001F600")]
        [InlineData(@"x\u0000y", "x\0y")]
        [InlineData(@"\uFEFF", "\uFEFF")]
        public void EscapesAMano(string crudo, string esperado)
        {
            // Arrange
            byte[] bytes = Encoding.UTF8.GetBytes(crudo);

            // Act
            byte[] resultado = Desescapar(bytes, 4);

            // Assert
            _ = resultado.Should().Equal(Encoding.UTF8.GetBytes(esperado));
            _ = resultado.Should().Equal(Esperado(bytes));
        }

        // Prueba de propiedad: textos aleatorios con todo tipo de caracteres, desescapados con trozos aleatorios.
        [Fact]
        public void Propiedad_TextosAleatorios()
        {
            Random azar = new(20261024);
            string[] piezas = ["a", "Z", "\n", "\r\n", "\"", "\\", "/", "\t", "\0", "\u0001", "\u001F", "ñ", "中", "\U0001F600", "\uFEFF", "\u2028", "\b", "\f", "<", "&", "'"];
            for (int caso = 0; caso < 2000; caso++)
            {
                // Arrange
                StringBuilder texto = new();
                int piezasCaso = azar.Next(0, 200);
                for (int i = 0; i < piezasCaso; i++)
                    _ = texto.Append(piezas[azar.Next(piezas.Length)]);
                byte[] crudo = Crudo(texto.ToString(), azar.Next(2) == 0);
                int trozo = azar.Next(4, 40);

                // Act & Assert
                _ = Desescapar(crudo, trozo).Should().Equal(Esperado(crudo), $"caso {caso}, trozo {trozo}");
            }
        }

        // Fallo cerrado: lo que no es el interior de una cadena JSON válida se rechaza.
        [Theory]
        [InlineData(@"\ud800")]
        [InlineData(@"\ud800x")]
        [InlineData(@"\udc00")]
        [InlineData(@"\ud83dA")]
        [InlineData(@"\x")]
        [InlineData(@"\u12")]
        [InlineData(@"\u12G4")]
        [InlineData(@"fin\")]
        [InlineData("a\"b")]
        public void NoValido_SeRechaza(string crudo)
        {
            // Arrange
            byte[] bytes = Encoding.UTF8.GetBytes(crudo);

            // Act
            Action desescapar = () => Desescapar(bytes, 16);

            // Assert
            _ = desescapar.Should().Throw<InvalidDataException>();
        }

        [Fact]
        public void UnControlSinEscapar_OUtf8NoValido_SeRechaza()
        {
            // Act & Assert
            _ = FluentActions.Invoking(() => Desescapar("a\nb"u8.ToArray(), 16)).Should().Throw<InvalidDataException>();
            _ = FluentActions.Invoking(() => Desescapar([(byte)'a', 0xC3], 16)).Should().Throw<InvalidDataException>();
            _ = FluentActions.Invoking(() => Desescapar([0xFF, (byte)'a'], 16)).Should().Throw<InvalidDataException>();
        }
    }
}
