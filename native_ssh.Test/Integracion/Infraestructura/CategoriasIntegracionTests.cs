using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Las clases de prueba que arrancan un sshd propio (sshd-local.sh lo confina con unshare), un bash local como servidor
    // (ServidorBashLocal), un montaje aislado o el sudo simulado (unshare con rangos de uid), o que abren un puerto de escucha
    // (un TcpListener, Kestrel, el binario por HTTP), llevan la categoría Integracion (o Contenedor): con
    // «Categoria!=Integracion&Categoria!=Contenedor» no arranca ningún sshd ni ningún unshare, ni se escucha en ningún puerto. Se lee el
    // código de cada clase (todos sus ficheros parciales) y la categoría, por reflexión. Límite: lee el texto; no ve una clase
    // que los arranque por una utilidad que no está en la lista ni por un método de otra clase que no los nombre.
    public sealed partial class CategoriasIntegracionTests
    {
        // Lo que, en el código de una clase de prueba, arranca un sshd o un unshare: un sshd propio, uno de SshdLocal (también un
        // fixture suyo declarado o pedido, y las colecciones), el bash local como servidor, el montaje aislado, el sudo simulado
        // (lo que lanza unshare: el mapeo, el guion, ComoRoot, y ExigirOtrosUsuarios, que lo comprueba con el mapeo) o unshare
        // como programa. Los nombres en un texto no cuentan.
        [GeneratedRegex(@"\bSshdPropio\b|\bnew\s+SshdLocal\w*\s*\(|\bSshdLocal\.EnPuertoLibre\b|\bSshdLocal\w*\s+\w+\s*[,;)=]|Fixture<SshdLocal\w*>|\bColeccionSshd\w*|\bServidorBashLocal\b|\bMontajeAislado\b|\bSudoSimulado\.(?:Argumentos|HasOtrosUsuarios|ExigirOtrosUsuarios|Script|ComoRoot)\b|""unshare""")]
        private static partial Regex Arranca();

        // Lo que, en el código de una clase de prueba, escucha en un puerto TCP: un puerto ocupado de PuertosPruebas (un
        // TcpListener), un TcpListener propio, un Kestrel arrancado en un puerto libre o el binario por HTTP (y el ladrón de
        // puertos, que los ocupa).
        [GeneratedRegex(@"\bPuertosPruebas\.Ocupar\b|\bnew\s+TcpListener\b|\bTcpListener\.Create\b|\bArrancarEnPuertoLibreAsync\b|\bServidorHttpBinario\b|\bLadronPuertos\b")]
        private static partial Regex Escucha();

        [Fact]
        public void ClasesQueArrancanSshdOUnshare_LlevanLaCategoriaIntegracion()
        {
            // Act
            (Type[] arrancan, string[] sinCategoria) = SinCategoria(Arranca(), isPorMetodo: false);

            // Assert
            _ = arrancan.Should().HaveCountGreaterThan(50, "la búsqueda encuentra las clases que arrancan un sshd");
            _ = sinCategoria.Should().BeEmpty($"con Categoria!=Integracion&Categoria!=Contenedor no puede arrancar ningún sshd ni unshare ({string.Join(", ", sinCategoria)})");
        }

        // Lo que lanza unshare desde el sudo simulado lo reconoce la búsqueda: también ExigirOtrosUsuarios, que comprueba los
        // otros usuarios lanzando unshare por dentro (una clase que solo la llamara escaparía a la comprobación de arriba). Esta
        // prueba va en este fichero, que la búsqueda no lee: nombrarlos en otro haría que la clase se acusara a sí misma.
        [Theory]
        [InlineData("SudoSimulado.Argumentos(")]
        [InlineData("if (!SudoSimulado.HasOtrosUsuarios)")]
        [InlineData("SudoSimulado.ExigirOtrosUsuarios();")]
        [InlineData("SudoSimulado.Script")]
        [InlineData("SudoSimulado.ComoRoot(")]
        public void Arranca_ReconoceLoQueLanzaUnshareDesdeElSudoSimulado(string codigo)
        {
            // Act
            bool isReconocido = Arranca().IsMatch(codigo);

            // Assert
            _ = isReconocido.Should().BeTrue($"'{codigo}' lanza unshare");
        }

        [Fact]
        public void ClasesQueEscuchanEnUnPuerto_LlevanLaCategoriaIntegracion()
        {
            // Act
            (Type[] escuchan, string[] sinCategoria) = SinCategoria(Escucha(), isPorMetodo: true);

            // Assert
            _ = escuchan.Should().HaveCountGreaterThan(5, "la búsqueda encuentra las clases que escuchan en un puerto");
            _ = sinCategoria.Should().BeEmpty($"con Categoria!=Integracion&Categoria!=Contenedor no puede escuchar en ningún puerto ({string.Join(", ", sinCategoria)})");
        }

        // Las clases de prueba (no abstractas) cuyo código, o el de una de sus bases, casa con 'patron', y las que de ellas no
        // llevan la categoría Integracion ni Contenedor. isPorMetodo: también vale la categoría en alguno de sus métodos (una
        // clase con pruebas de unidad y alguna que escucha en un puerto marca esa). Límite: no mira que sea el método que escucha.
        private static (Type[] Casan, string[] SinCategoria) SinCategoria(Regex patron, bool isPorMetodo)
        {
            // Las clases declaradas en cada fichero que nombra algo de la lista (sin las líneas de comentario).
            string raiz = Path.Combine(Path.GetDirectoryName(SshdLocal.BuscarDirectorioPruebas())!, "native_ssh.Test");
            HashSet<string> nombradas = new(StringComparer.Ordinal);
            foreach (string ruta in Directory.EnumerateFiles(raiz, "*.cs", SearchOption.AllDirectories))
            {
                string relativa = Path.GetRelativePath(raiz, ruta);
                if (relativa.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relativa.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    continue;
                if (Path.GetFileName(ruta) == "CategoriasIntegracionTests.cs")
                    continue;
                string texto = string.Join('\n', File.ReadLines(ruta).Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));
                if (patron.IsMatch(texto))
                    foreach (Match clase in Declaracion().Matches(texto))
                        _ = nombradas.Add(clase.Groups[1].Value);
            }

            Type[] conPruebas = [.. typeof(CategoriasIntegracionTests).Assembly.GetTypes()
                .Where(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public).Any(m => m.IsDefined(typeof(FactAttribute), inherit: true)))];

            // Cada clase que se ejecuta (no abstracta) y casa, ella o una de sus bases; la categoría, la suya (xUnit no hereda la
            // de la base).
            Type[] casan = [.. conPruebas.Where(t => !t.IsAbstract && Linaje(t).Any(b => nombradas.Contains(b.Name)))];
            string[] sinCategoria = [.. casan
                .Where(t => !Categorias(t).Overlaps(["Integracion", "Contenedor"]) && !(isPorMetodo && t.GetMethods(BindingFlags.Instance | BindingFlags.Public).Any(m => CategoriasDe(m.GetCustomAttributesData()).Overlaps(["Integracion", "Contenedor"]))))
                .Select(t => t.FullName!).Order(StringComparer.Ordinal)];
            return (casan, sinCategoria);
        }

        // La clase y sus bases.
        private static IEnumerable<Type> Linaje(Type tipo)
        {
            for (Type? t = tipo; t is not null; t = t.BaseType)
                yield return t;
        }

        // Las categorías de una clase: sus [Trait("Categoria", …)].
        private static HashSet<string> Categorias(Type tipo) => CategoriasDe(tipo.GetCustomAttributesData());

        // Las categorías de unos atributos: sus [Trait("Categoria", …)].
        private static HashSet<string> CategoriasDe(IList<CustomAttributeData> atributos) =>
            [.. atributos
                .Where(a => a.AttributeType == typeof(TraitAttribute) && a.ConstructorArguments.Count == 2 && (string?)a.ConstructorArguments[0].Value == "Categoria")
                .Select(a => (string)a.ConstructorArguments[1].Value!)];

        [GeneratedRegex(@"\b(?:class|record|struct)\s+(\w+)")]
        private static partial Regex Declaracion();
    }
}
