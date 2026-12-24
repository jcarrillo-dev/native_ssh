using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Respuestas;
using Xunit.Abstractions;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Buffers
{
    // Ninguna transformación posterior al tapado se come parte de una marca: un trozo no lleva el aviso de la respuesta y pasa
    // el rechazo de las escrituras. La de la salida de ssh_exec y ssh_output es la limpieza de la página (PaginadorSalida:
    // la marca se pone y después se quitan las secuencias de escape, BEL y los CR, ConversorTexto.LimpiarAnsi): una secuencia
    // a medias justo antes del eco de un secreto ('\e', '\e[1;', '\e]0;…', '\e(') terminaba dentro de la marca ('[' y 'n' son
    // bytes finales de una CSI). Cada caso pone lo que el servidor puede escribir justo antes y justo después del secreto y
    // mira la página, como terminal y sin él: la marca sale entera, o (un CR que reescribe la línea) no sale nada de ella. Las
    // demás transformaciones de texto posteriores al tapado (sanear, limpiar controles, escapar, pasar a texto) se barren con
    // cada control y cada carácter que quitan o escapan, a los dos lados de la marca. Lo que no es de la marca en estos
    // textos no lleva minúsculas, '_' ni ':': un resto así es un trozo de ella.
    public sealed class MarcaEnLaLimpiezaTests(ITestOutputHelper salida)
    {
        private const string Secreto = "Limpieza-Secreto-0123";

        private static readonly (string Nombre, byte[] Bytes)[] Antes =
        [
            ("nada", []),
            ("ESC", [0x1B]),
            ("ESC [", [0x1B, (byte)'[']),
            ("ESC [ 1 ;", [0x1B, (byte)'[', (byte)'1', (byte)';']),
            ("ESC [ 1 ; 2 ; 3 ;", [0x1B, (byte)'[', (byte)'1', (byte)';', (byte)'2', (byte)';', (byte)'3', (byte)';']),
            ("ESC [ ?", [0x1B, (byte)'[', (byte)'?']),
            ("ESC [ 1 espacio", [0x1B, (byte)'[', (byte)'1', (byte)' ']),
            ("ESC ]", [0x1B, (byte)']']),
            ("ESC ] 0 ; TITULO", [0x1B, (byte)']', (byte)'0', (byte)';', (byte)'T', (byte)'I', (byte)'T']),
            ("ESC ] 0 ; TITULO ESC", [0x1B, (byte)']', (byte)'0', (byte)';', (byte)'T', 0x1B]),
            ("ESC (", [0x1B, (byte)'(']),
            ("ESC )", [0x1B, (byte)')']),
            ("ESC *", [0x1B, (byte)'*']),
            ("ESC +", [0x1B, (byte)'+']),
            ("ESC P", [0x1B, (byte)'P']),
            ("BEL", [0x07]),
            ("CR", [(byte)'\r']),
            ("ABC CR", [(byte)'A', (byte)'B', (byte)'C', (byte)'\r']),
            ("CR LF", [(byte)'\r', (byte)'\n']),
            ("BS", [0x08]),
            ("DEL", [0x7F]),
            ("NUL", [0x00]),
            ("UTF-8 C3", [0xC3]),
            ("UTF-8 E2 82", [0xE2, 0x82]),
            ("UTF-8 F0 9F 98", [0xF0, 0x9F, 0x98]),
            ("UTF-8 80", [0x80]),
            ("UTF-8 FF", [0xFF])
        ];

        private static readonly (string Nombre, byte[] Bytes)[] Despues =
        [
            ("nada", []),
            ("CR", [(byte)'\r']),
            ("CR OK", [(byte)'\r', (byte)'O', (byte)'K']),
            ("CR LF", [(byte)'\r', (byte)'\n']),
            ("BS", [0x08]),
            ("BS BS", [0x08, 0x08]),
            ("DEL", [0x7F]),
            ("BEL", [0x07]),
            ("ESC", [0x1B]),
            ("ESC [ 0 M", [0x1B, (byte)'[', (byte)'0', (byte)'M']),
            ("ESC ]", [0x1B, (byte)']']),
            ("NUL", [0x00]),
            ("UTF-8 C3", [0xC3]),
            ("UTF-8 E2 82", [0xE2, 0x82]),
            ("UTF-8 80", [0x80])
        ];

        // Lo que queda de 'texto' sin sus marcas enteras ni el aviso tiene un trozo de la marca.
        private static bool IsConTrozo(string texto)
        {
            string resto = texto.Replace(AvisoMarca, string.Empty, StringComparison.Ordinal).Replace(Marca, string.Empty, StringComparison.Ordinal);
            foreach (char c in resto)
                if (c is (>= 'a' and <= 'z') or '_' or ':')
                    return true;
            return false;
        }

        private static string Pagina(byte[] antes, byte[] despues, bool isComoTerminal)
        {
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            BufferSalida buffer = new(1024 * 1024, TimeProvider.System);
            buffer.UsarSecretosSesion(secretos);
            buffer.Escribir([.. antes, .. Encoding.UTF8.GetBytes(Secreto), .. despues, (byte)'\n']);
            buffer.Cerrar();
            return PaginadorSalida.Leer(buffer, 0, 4096, isFinalizada: true, isComoTerminal).Texto;
        }

        [Fact]
        public void PaginaDeLaSalida_LoQueElServidorPoneAlrededorDelSecreto_NoSeComeParteDeLaMarca()
        {
            // Arrange
            List<string> mal = [];
            int casos = 0;

            // Act
            foreach (bool isComoTerminal in new[] { true, false })
                foreach ((string nombreAntes, byte[] antes) in Antes)
                    foreach ((string nombreDespues, byte[] despues) in Despues)
                    {
                        casos++;
                        string pagina = Pagina(antes, despues, isComoTerminal);
                        // Como terminal, un CR seguido de texto reescribe la línea: la marca se va entera con ella.
                        bool isReescrita = isComoTerminal && nombreDespues == "CR OK";
                        bool isEntera = pagina.Contains(Marca, StringComparison.Ordinal);
                        if (IsConTrozo(pagina) || isEntera == isReescrita)
                            mal.Add($"{(isComoTerminal ? "terminal" : "sin terminal")} | antes: {nombreAntes} | después: {nombreDespues} | «{pagina.Replace("\u001b", "\\e", StringComparison.Ordinal).ReplaceLineEndings("\\n")}»");
                    }

            salida.WriteLine($"{casos} casos, {mal.Count} mal:\n{string.Join('\n', mal)}");

            // Assert
            _ = mal.Should().BeEmpty();
        }

        // Las transformaciones de texto posteriores al tapado (lo que una herramienta sanea, limpia o escapa después de
        // TaparAntesDeTransformar, y el paso a texto de los bytes tapados de DepurarErrores, ssh_read_file y la vista previa de
        // guardarLocal): con cada carácter que quitan o escapan a los dos lados de la marca, la marca sigue entera.
        [Fact]
        public void TransformacionesDeTexto_ConCadaControlAlrededor_DejanLaMarcaEntera()
        {
            // Arrange
            List<char> alrededor = [.. Enumerable.Range(0, 0x20).Select(c => (char)c), '\u007F', .. Enumerable.Range(0x80, 0x20).Select(c => (char)c), '\u200B', '\uFEFF', '\u2028', '\u2029', '«', '»', '"', '\\', '[', ']', ' '];
            MethodInfo escaparNombre = typeof(HerramientasSsh).GetMethod("EscaparNombre", BindingFlags.NonPublic | BindingFlags.Static)!;
            MethodInfo marcar = typeof(HerramientasSsh).GetMethod("Marcar", BindingFlags.NonPublic | BindingFlags.Static)!;
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            List<string> mal = [];

            // Act
            foreach (char c in alrededor)
            {
                string texto = $"A{c}{Marca}{c}B";
                StringBuilder listado = new();
                _ = escaparNombre.Invoke(null, [listado, texto]);
                (string Que, string Resultado)[] resultados =
                [
                    ("Sanear", HerramientasSsh.Sanear(texto)),
                    ("RespuestaSinBash.Limpiar", RespuestaSinBash.Limpiar(texto)),
                    ("EscaparTextoServidor", HerramientasSsh.EscaparTextoServidor(texto)),
                    ("EscaparTextoServidor con corchete", HerramientasSsh.EscaparTextoServidor(texto, isCorchete: true)),
                    ("DirectorioVisible", HerramientasSsh.DirectorioVisible(texto)),
                    ("EscaparNombre", listado.ToString()),
                    ("Marcar", (string)marcar.Invoke(null, [texto])!),
                    ("EscaparCorchetes", TapadoSecretos.EscaparCorchetes(texto)),
                    ("DescribirSalidaDelScript", InformeEscritura.DescribirSalidaDelScript(texto)),
                    ("AcotarSalidaDelScript", InformeEscritura.AcotarSalidaDelScript(texto)),
                    ("Trim", texto.Trim()),
                    ("ATexto", TapadoSecretos.ATexto(Encoding.UTF8.GetBytes($"A{c}{Secreto}{c}B"), secretos, out _))
                ];
                foreach ((string que, string resultado) in resultados)
                    if (!resultado.Contains(Marca, StringComparison.Ordinal))
                        mal.Add($"{que} con U+{(int)c:X4}: «{resultado}»");
            }

            // Y el paso a texto con bytes UTF-8 inválidos pegados al secreto.
            byte[][] invalidos = [[0xC3], [0xE2, 0x82], [0xF0, 0x9F, 0x98], [0x80], [0xFF], [0xC0, 0xAF]];
            foreach (byte[] b in invalidos)
            {
                string texto = TapadoSecretos.ATexto([.. b, .. Encoding.UTF8.GetBytes(Secreto), .. b], secretos, out _);
                if (!texto.Contains(Marca, StringComparison.Ordinal) || IsConTrozo(texto))
                    mal.Add($"ATexto con {Convert.ToHexString(b)}: «{texto}»");
            }

            salida.WriteLine($"{alrededor.Count} caracteres, {mal.Count} mal:\n{string.Join('\n', mal)}");

            // Assert
            _ = mal.Should().BeEmpty();
        }
    }
}
