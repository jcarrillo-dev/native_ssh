using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace NativeSsh.Test.Herramientas.Core
{
    // Un literal crudo de varias líneas lleva los saltos de su fuente. Compilado desde unos fuentes en CRLF (los que saca git en
    // Windows si nada le dice otra cosa), su bash lleva '\r' y el servidor lo rechaza: así fallaba ssh_write_file con
    // overwrite=true, y con los fuentes en LF ninguna otra prueba lo veía. PlantillaBash normaliza sus tramos literales, pero no
    // sus huecos, así que cada literal de varias líneas del producto se normaliza en el mismo sitio en que se escribe.
    public sealed partial class LiteralesDeVariasLineasTests
    {
        // Los que se normalizan al componer el script: ConstruirSondeo lo hace al final, y ssh_logs, al añadir FuncionValor.
        private static readonly string[] AlComponer =
        [
            "HerramientasSsh.INFO.SONDEO.cs: private const string FuncionValor = \"\"\"",
            "HerramientasSsh.INFO.SONDEO.cs: private const string SondeoSistema = \"\"\"",
            "HerramientasSsh.INFO.SONDEO.cs: private const string SondeoEscrituraAtributos = \"\"\"",
            "HerramientasSsh.INFO.SONDEO.cs: private const string SondeoCandado = \"\"\"",
        ];

        // Lo que puede haber en una línea fuera de un literal de varias, de izquierda a derecha: uno crudo cerrado en ella, uno crudo
        // que se abre, un @"…" cerrado o que se abre, un carácter, una cadena corriente y un comentario. Con todos, ni el '@' de "@@"
        // ni el "$@" de un script de una línea pasan por el principio de un @"…".
        [GeneratedRegex("""
            (?<c>"{3,})(?!").*?(?<!")\k<c>(?!")|(?<crudo>"{3,})\s*$|\$?@\$?"(?:[^"]|"")*"(?!")|(?<verbatim>\$?@\$?")|'(?:\\.[^']*|[^'\\])'|"(?:\\.|[^"\\])*"|//.*
            """, RegexOptions.CultureInvariant)]
        private static partial Regex Trozos();

        [GeneratedRegex(@"""{3,}$", RegexOptions.CultureInvariant)]
        private static partial Regex CrudoAlFinal();

        [GeneratedRegex(@"\$""{3,}$", RegexOptions.CultureInvariant)]
        private static partial Regex ConHuecos();

        [GeneratedRegex(@"PlantillaBash\.Crear\(\$*""{3,}\s*$", RegexOptions.CultureInvariant)]
        private static partial Regex DentroDePlantilla();

        [GeneratedRegex(@"^""{3,}\)?\.ReplaceLineEndings\(""\\n""\)", RegexOptions.CultureInvariant)]
        private static partial Regex NormalizadoAlCerrar();

        // Los literales de varias líneas de un fuente: la línea en que se abre cada uno y si queda normalizado ahí mismo. Uno crudo se
        // cierra en la primera línea que empieza por sus comillas; en otro sitio de dentro solo caben en un hueco, y son otro literal,
        // que PlantillaBash no normaliza. Un @"…" no se da nunca por normalizado: en el producto no hay ninguno. Límite: uno que se abre en
        // un hueco de otro literal no se ve.
        private static IEnumerable<(string Apertura, bool IsNormalizado)> Literales(IEnumerable<string> lineas)
        {
            string? apertura = null;
            string comillas = string.Empty;
            foreach (string linea in lineas.Select(l => l.Trim()))
            {
                string resto = linea;
                if (apertura is not null)
                {
                    if (!linea.StartsWith(comillas, StringComparison.Ordinal))
                    {
                        if (ConHuecos().IsMatch(apertura) && (linea.Contains(comillas, StringComparison.Ordinal) || CrudoAlFinal().IsMatch(linea)))
                            yield return (linea, false);
                        continue;
                    }

                    yield return (apertura, DentroDePlantilla().IsMatch(apertura) || NormalizadoAlCerrar().IsMatch(linea));
                    apertura = null;
                    resto = linea[comillas.Length..];
                }

                MatchCollection trozos = Trozos().Matches(resto);
                foreach (Match trozo in trozos)
                {
                    if (trozo.Groups["verbatim"].Success)
                        yield return (resto, false);
                    if (!trozo.Groups["crudo"].Success)
                        continue;

                    apertura = resto;
                    comillas = trozo.Groups["crudo"].Value;
                }

                // Tras una comilla suelta (en un hueco de un $"…", o con un /* " */ delante), la cadena corriente se lleva la primera del
                // crudo que se abre, y de él queda "".
                if (CrudoAlFinal().IsMatch(resto) && trozos is [.., { Value: "\"\"" }])
                    yield return (resto, false);
            }
        }

        private static string Raiz()
        {
            DirectoryInfo raiz = new(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(raiz.FullName, "native_ssh.slnx")))
                raiz = raiz.Parent ?? throw new InvalidOperationException("No se encontró native_ssh.slnx por encima de las pruebas.");
            return raiz.FullName;
        }

        // La primera barrera: con esto, git saca los fuentes en LF también en Windows, y se compila lo mismo que se prueba.
        [Fact]
        public void Fuentes_GitLosSacaEnLfEnCualquierSistema() =>
            _ = File.ReadLines(Path.Combine(Raiz(), ".gitattributes")).Should().Contain("* text=auto eol=lf");

        [Fact]
        public void Producto_CadaLiteralDeVariasLineasSeNormalizaDondeSeEscribe()
        {
            // Arrange
            string producto = Path.Combine(Raiz(), "native_ssh");

            // Act
            (string Sitio, bool IsNormalizado)[] literales = [.. Directory.EnumerateFiles(producto, "*.cs", SearchOption.AllDirectories)
                .Where(f => Path.GetRelativePath(producto, f).Split(Path.DirectorySeparatorChar)[0] is not ("bin" or "obj"))
                .SelectMany(f => Literales(File.ReadLines(f)).Select(l => ($"{Path.GetFileName(f)}: {l.Apertura}", l.IsNormalizado)))];

            // Assert
            _ = literales.Should().HaveCountGreaterThan(50, "la búsqueda encuentra los scripts del producto");
            _ = literales.Where(l => !l.IsNormalizado).Select(l => l.Sitio).Should().BeEquivalentTo(AlComponer,
                "un literal de varias líneas va dentro de PlantillaBash.Crear o acaba en .ReplaceLineEndings(\"\\n\"): sin eso, compilado con los fuentes en CRLF, el servidor recibe bash con '\\r'");
        }

        [Theory]
        [InlineData("string a = PlantillaBash.Crear($$\"\"\"|  eco|  \"\"\");", true)]
        [InlineData("static readonly string A = \"\"\"|  eco|  \"\"\".ReplaceLineEndings(\"\\n\");", true)]
        [InlineData("static readonly string A = B + \"\\n\" + \"\"\"|  eco|  \"\"\".ReplaceLineEndings(\"\\n\");", true)]
        [InlineData("string A() => string.Create(CultureInfo.InvariantCulture, $$\"\"\"|  eco|  \"\"\").ReplaceLineEndings(\"\\n\");", true)]
        [InlineData("const string A = \"\"\"|  eco|  \"\"\";", false)]
        [InlineData("static readonly string A = $$\"\"\"|  eco {{B}}|  \"\"\";", false)]
        [InlineData("return F(\"\"\"uno\"\"\", \"\"\"|  eco|  \"\"\");", false)]
        [InlineData("const string A = \"\"\"\"|  \"\"\"|  eco|  \"\"\"\";", false)]
        [InlineData("return F(\"\"\"\"a \"\"\" b\"\"\"\", \"\"\"|  eco|  \"\"\");", false)]
        [InlineData("string A(bool b) => $\"a{(b ? \"\"\"|  eco|  \"\"\" : \"\")}\";", false)]
        [InlineData("string A(string a) => a + /* \" */ \"\"\"|  eco|  \"\"\";", false)]
        [InlineData("const string A = @\"uno|dos\";", false)]
        [InlineData("string A(int x) => $@\"uno \"\"{x}\"\"|dos\";", false)]
        public void Literales_DicenSiSeNormaliza(string fuente, bool isNormalizado) =>
            _ = Literales(fuente.Split('|')).Should().ContainSingle().Which.IsNormalizado.Should().Be(isNormalizado);

        // El que se abre en la línea que cierra otro, y el que va en un hueco de otro.
        [Theory]
        [InlineData("string a = \"\"\"|  uno|  \"\"\".ReplaceLineEndings(\"\\n\") + \"\"\"|  dos|  \"\"\";", true, false)]
        [InlineData("string a = PlantillaBash.Crear($$\"\"\"|  {{(b ? \"\"\"|    uno|    \"\"\" : \"\")}}|  dos|  \"\"\");", false, true)]
        [InlineData("string a = PlantillaBash.Crear($$\"\"\"\"|  {{(b ? \"\"\"|    uno|    \"\"\" : \"\")}}|  dos|  \"\"\"\");", false, true)]
        public void Literales_DosJuntos_SeVenLosDos(string fuente, bool isPrimeroNormalizado, bool isSegundoNormalizado) =>
            _ = Literales(fuente.Split('|')).Select(l => l.IsNormalizado).Should().Equal(isPrimeroNormalizado, isSegundoNormalizado);

        [Theory]
        [InlineData("const string A = \"\"\"eco\"\"\";")]
        [InlineData("const string A = \"\"\"for x in \"$@\"; do eco; done\"\"\";")]
        [InlineData("[GeneratedRegex(@\"a\"\"b\", RegexOptions.None)]")]
        [InlineData("bool a = usuario.Contains(\"@@\", StringComparison.Ordinal) || c == '\"';")]
        [InlineData("string a = \"\"\"uno\"\"\" + b + \"\"\"dos\"\"\"|  + c;")]
        [InlineData("// un ejemplo: \"\"\"|  eco|  \"\"\"")]
        public void Literales_DeUnaLineaOEnUnComentario_NoCuentan(string fuente) =>
            _ = Literales(fuente.Split('|')).Should().BeEmpty();
    }
}
