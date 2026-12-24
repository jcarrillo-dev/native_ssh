using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Protocolo.Comando
{
    // Los argumentos del script de una herramienta se componen en bytes, con las huellas del contenido (tamaño, sha256 y cksum)
    // escritas cifra a cifra: el resultado es el mismo texto que antes se componía con strings (lo que esperan los scripts), y el
    // búfer en que se compone queda a cero al tomar los bytes.
    public sealed class ArgumentosScriptTests
    {
        private static readonly byte[] Contenido = Encoding.UTF8.GetBytes("CLAVE_SECRETA=valor-de-prueba\nlínea 2\n");

        private static string Sha256Hex => Convert.ToHexStringLower(SHA256.HashData(Contenido));

        private static string Cksum => CksumPosix.Calcular(Contenido).ToString(CultureInfo.InvariantCulture);

        private static string Texto(ArgumentosScript argumentos) => Encoding.UTF8.GetString(ScriptHerramienta.Crear("true", isSudo: false, argumentos).Argumentos);

        private static byte[] Bufer(ArgumentosScript argumentos)
        {
            EscritorBorrable escritor = (EscritorBorrable)typeof(ArgumentosScript).GetField("_escritor", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(argumentos)!;
            return escritor.BuferParaPruebas.ToArray();
        }

        [Fact]
        public void HuellaDe_ConTamano_EsLaQueEsperaVerificarContenido()
        {
            // Act
            string texto = Texto(new ArgumentosScript().Texto("'/srv/a b' ").HuellaDe(Contenido, isConTamano: true).Texto(" '/tmp/origen'"));

            // Assert
            _ = texto.Should().Be($"'/srv/a b' {Contenido.Length} {Sha256Hex} '{Cksum} {Contenido.Length}' '/tmp/origen'");
        }

        [Fact]
        public void HuellaDe_SinTamano_EsLaDeLoLeido()
        {
            // Act
            string texto = Texto(new ArgumentosScript().HuellaDe(Contenido, isConTamano: false));

            // Assert
            _ = texto.Should().Be($"{Sha256Hex} '{Cksum} {Contenido.Length}'");
        }

        [Fact]
        public void Huella_DeUnSha256YaCalculado_EsLaMisma()
        {
            // Act
            string texto = Texto(new ArgumentosScript().Texto("'' '' ").Huella(Contenido.Length, SHA256.HashData(Contenido), CksumPosix.Calcular(Contenido), isConTamano: true));

            // Assert
            _ = texto.Should().Be($"'' '' {Contenido.Length} {Sha256Hex} '{Cksum} {Contenido.Length}'");
        }

        [Fact]
        public void Numero_ElMayorYElMenor_CabenEnteros()
        {
            // Act
            string texto = Texto(new ArgumentosScript().Numero(long.MaxValue).Texto(" ").Numero(long.MinValue).Texto(" ").Numero(uint.MaxValue));

            // Assert
            _ = texto.Should().Be("9223372036854775807 -9223372036854775808 4294967295");
        }

        [Fact]
        public void Anadir_PasaLoCompuestoYDejaElOtroACero()
        {
            // Arrange
            ArgumentosScript huellas = new ArgumentosScript().HuellaDe(Contenido, isConTamano: true);
            ArgumentosScript argumentos = new ArgumentosScript().Texto("'/srv/a' 0 ");

            // Act
            _ = argumentos.Anadir(huellas);
            byte[] buferHuellas = Bufer(huellas);
            string texto = Texto(argumentos);

            // Assert
            _ = buferHuellas.Should().OnlyContain(b => b == 0);
            _ = texto.Should().Be($"'/srv/a' 0 {Contenido.Length} {Sha256Hex} '{Cksum} {Contenido.Length}'");
        }

        [Fact]
        public void Crear_TomaLosArgumentosYDejaElBuferACero()
        {
            // Arrange
            ArgumentosScript argumentos = new ArgumentosScript().Texto("'/srv/a' ").HuellaDe(Contenido, isConTamano: true);

            // Act
            ScriptHerramienta script = ScriptHerramienta.Crear("true", isSudo: false, argumentos, Contenido);

            // Assert
            _ = Bufer(argumentos).Should().OnlyContain(b => b == 0);
            _ = Encoding.UTF8.GetString(script.Argumentos).Should().Contain(Sha256Hex);
            _ = Encoding.ASCII.GetString(script.Datos).Should().Be(Convert.ToBase64String(Contenido));
        }
    }
}
