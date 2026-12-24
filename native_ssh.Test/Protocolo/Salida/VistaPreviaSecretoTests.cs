using System.Linq;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Protocolo.Salida;
using Xunit.Abstractions;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Protocolo.Salida
{
    // La vista previa de guardarSalida (SalidaGuardada.ComponerVistaPrevia) lee el archivo, que no pasa por el tapado de la
    // salida, y tapa los secretos de la sesión al componerla. Ninguna transformación de la línea puede ir antes de buscarlos
    // de modo que deje ver el secreto o un trozo: una secuencia de escape a medias justo antes (un ESC suelto, '\e(' o una
    // CSI cuyo byte final sea la primera letra del secreto) se comía al limpiar su primer byte, y lo que quedaba ya no era el
    // secreto. Y lo que hoy tapa no se pierde: un secreto con una secuencia de escape en medio sale tapado. Cada caso pone lo
    // que el servidor puede escribir delante, en medio y detrás del secreto; y una línea que el servidor cortó (513 bytes)
    // con el principio de un secreto al final, tras un ESC. El oráculo: ningún trozo del secreto de 4 bytes o más.
    public sealed class VistaPreviaSecretoTests(ITestOutputHelper salida)
    {
        private const string Secreto = "Lz7Kq2Wm9Pd4Rb";

        private static readonly (string Nombre, byte[] Bytes)[] Antes =
        [
            ("nada", []),
            ("ESC", [0x1B]),
            ("ESC [", [0x1B, (byte)'[']),
            ("ESC [ 1 ;", [0x1B, (byte)'[', (byte)'1', (byte)';']),
            ("ESC [ ?", [0x1B, (byte)'[', (byte)'?']),
            ("ESC ]", [0x1B, (byte)']']),
            ("ESC ] 0 ; T", [0x1B, (byte)']', (byte)'0', (byte)';', (byte)'T']),
            ("ESC (", [0x1B, (byte)'(']),
            ("ESC )", [0x1B, (byte)')']),
            ("ESC P", [0x1B, (byte)'P']),
            ("BEL", [0x07]),
            ("CR", [(byte)'\r']),
            ("AB CR", [(byte)'A', (byte)'B', (byte)'\r']),
            ("BS", [0x08]),
            ("DEL", [0x7F]),
            ("UTF-8 C3", [0xC3]),
            ("UTF-8 E2 82", [0xE2, 0x82])
        ];

        private static readonly (string Nombre, byte[] Bytes)[] Despues =
        [
            ("nada", []),
            ("CR 12", [(byte)'\r', (byte)'1', (byte)'2']),
            ("BS BS", [0x08, 0x08]),
            ("DEL", [0x7F]),
            ("ESC", [0x1B]),
            ("ESC [ 0 m", [0x1B, (byte)'[', (byte)'0', (byte)'m']),
            ("BEL", [0x07]),
            ("UTF-8 C3", [0xC3])
        ];

        // Lo que se pone en medio del secreto (tras sus 7 primeros bytes): la limpieza lo quita y el secreto queda junto.
        private static readonly (string Nombre, byte[] Bytes)[] EnMedio =
        [
            ("ESC [ 0 m", [0x1B, (byte)'[', (byte)'0', (byte)'m']),
            ("ESC ] 0 ; T BEL", [0x1B, (byte)']', (byte)'0', (byte)';', (byte)'T', 0x07]),
            ("BEL", [0x07]),
            ("ESC ( B", [0x1B, (byte)'(', (byte)'B'])
        ];

        private static SecretosSesion Secretos()
        {
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            return secretos;
        }

        // Un trozo del secreto de 4 bytes o más en 'texto'.
        private static string? Trozo(string texto)
        {
            for (int i = 0; i + 4 <= Secreto.Length; i++)
                if (texto.Contains(Secreto.Substring(i, 4), StringComparison.Ordinal))
                    return Secreto.Substring(i, 4);
            return null;
        }

        private static string Ver(string texto) => texto.Replace("\u001b", "\\e", StringComparison.Ordinal).ReplaceLineEndings("\\n");

        [Fact]
        public void LoQueElServidorPoneAlrededorDelSecreto_NoDejaVerUnTrozo()
        {
            // Arrange
            SecretosSesion secretos = Secretos();
            List<string> mal = [];
            int casos = 0;

            // Act
            foreach ((string nombreAntes, byte[] antes) in Antes)
                foreach ((string nombreDespues, byte[] despues) in Despues)
                {
                    casos++;
                    string vista = SalidaGuardada.ComponerVistaPrevia([.. antes, .. Encoding.UTF8.GetBytes(Secreto), .. despues, (byte)'\n'], 1, isSinSaltoFinal: false, isCortadaAlFinal: false, secretos);
                    // Como terminal, un CR seguido de texto reescribe la línea: el secreto se va entero con ella.
                    bool isReescrita = nombreDespues == "CR 12";
                    if (Trozo(vista) is not null || vista.Contains(Marca, StringComparison.Ordinal) == isReescrita)
                        mal.Add($"antes: {nombreAntes} | después: {nombreDespues} | «{Ver(vista)}»");
                }

            foreach ((string nombre, byte[] medio) in EnMedio)
            {
                casos++;
                string vista = SalidaGuardada.ComponerVistaPrevia([.. Encoding.UTF8.GetBytes(Secreto[..7]), .. medio, .. Encoding.UTF8.GetBytes(Secreto[7..]), (byte)'\n'], 1, isSinSaltoFinal: false, isCortadaAlFinal: false, secretos);
                if (Trozo(vista) is not null || !vista.Contains(Marca, StringComparison.Ordinal))
                    mal.Add($"en medio: {nombre} | «{Ver(vista)}»");
            }

            salida.WriteLine($"{casos} casos, {mal.Count} mal:\n{string.Join('\n', mal)}");

            // Assert
            _ = mal.Should().BeEmpty();
        }

        // El servidor corta cada línea a 513 bytes ('cut -b'): si al final queda el principio de un secreto tras una secuencia
        // a medias, la limpieza se comía su primer byte y el resto ya no se reconocía como principio del secreto.
        [Fact]
        public void LineaCortadaPorElServidor_ConElPrincipioDeUnSecretoTrasUnEsc_NoLoDejaVer()
        {
            // Arrange
            SecretosSesion secretos = Secretos();
            List<string> mal = [];
            byte[][] prefijos = [[0x1B], [0x1B, (byte)'('], [0x1B, (byte)'['], []];

            // Act
            foreach (byte[] prefijo in prefijos)
                for (int k = 4; k < Secreto.Length; k++)
                {
                    int relleno = SalidaGuardada.MaxBytesLineaVistaPrevia + 1 - prefijo.Length - k;
                    byte[] linea = [.. Enumerable.Repeat((byte)'X', relleno), .. prefijo, .. Encoding.UTF8.GetBytes(Secreto[..k]), (byte)'\n'];
                    string vista = SalidaGuardada.ComponerVistaPrevia(linea, 1, isSinSaltoFinal: false, isCortadaAlFinal: false, secretos);
                    if (Trozo(vista) is { } trozo)
                        mal.Add($"prefijo {Convert.ToHexString(prefijo)}, {k} bytes del secreto: «{trozo}» en «…{Ver(vista[Math.Max(0, vista.Length - 40)..])}»");
                }

            salida.WriteLine($"{mal.Count} mal:\n{string.Join('\n', mal)}");

            // Assert
            _ = mal.Should().BeEmpty();
        }

        // Un archivo entero (como mucho 5 líneas) que acaba sin salto en el principio del secreto: el comando terminó, o
        // «head -c» lo cortó. La vista previa lo da como la marca, en crudo y con una secuencia o un BEL en medio, también si es
        // de un byte, como la salida del comando. Antes salía en claro: solo una línea que cortó el servidor miraba su final.
        // Con un salto detrás (la línea siguió) o si la vista no llega al final del archivo, no es el final de la salida y sale
        // como está.
        [Fact]
        public void ArchivoEnteroQueAcabaEnElPrincipioDelSecreto_LaVistaPreviaLoDaComoLaMarca()
        {
            // Arrange
            SecretosSesion secretos = Secretos();
            string[] finales = [Secreto[..6], Secreto[..3] + "\u001b[31m" + Secreto[3..6], Secreto[..3] + "\u0007" + Secreto[3..6], Secreto[..1]];
            List<string> mal = [];

            // Act
            foreach (string final in finales)
            {
                string vista = SalidaGuardada.ComponerVistaPrevia(Encoding.UTF8.GetBytes("A:" + final + "\n"), 1, isSinSaltoFinal: true, isCortadaAlFinal: false, secretos);
                if (vista != "A:" + Marca)
                    mal.Add($"«{Ver(final)}»: «{Ver(vista)}»");
            }

            string conSalto = SalidaGuardada.ComponerVistaPrevia(Encoding.UTF8.GetBytes("A:" + Secreto[..6] + "\n"), 1, isSinSaltoFinal: false, isCortadaAlFinal: false, secretos);
            string sinLlegarAlFinal = SalidaGuardada.ComponerVistaPrevia(Encoding.UTF8.GetBytes("1\n2\n3\n4\nA:" + Secreto[..6] + "\n"), 9, isSinSaltoFinal: true, isCortadaAlFinal: false, secretos);
            salida.WriteLine($"{mal.Count} mal:\n{string.Join('\n', mal)}\ncon salto: «{Ver(conSalto)}»\nsin llegar al final: «{Ver(sinLlegarAlFinal)}»");

            // Assert
            _ = mal.Should().BeEmpty();
            _ = conSalto.Should().Be("A:" + Secreto[..6] + "\n");
            _ = sinLlegarAlFinal.Should().Be("1\n2\n3\n4\nA:" + Secreto[..6] + "\n");
        }
    }
}
