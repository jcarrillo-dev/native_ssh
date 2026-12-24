using System.Linq;
using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // ssh_search con la ruta pedida en Debian (grep de GNU, -P) y Alpine (busybox: recorrido con find + grep -E).
    public sealed partial class ContenedorSudoTests
    {
        private static string Motor(string distro) => ContenedorSudo.IsGnu(distro) ? "grep -P" : "grep -E";

        private static string PrepararArbolRutaPedida(Entorno entorno)
        {
            _ = entorno.Servidor.ComoUsuario("""
                cd "$1"
                mkdir -p arbol/./-d 'arbol/(' 'arbol/)' 'arbol/!' 'arbol/,' arbol/.git arbol/src/build arbol/node_modules/x/node_modules \
                  arbol/build arbol/dist arbol/real arbol/herramientas arbol/bin arbol/cerrado
                printf 'valor guion\n' > arbol/./-d/f.txt
                printf 'valor paren\n' > 'arbol/(/p.txt'
                printf 'valor cierre\n' > 'arbol/)/q.txt'
                printf 'valor excl\n' > 'arbol/!/e.txt'
                printf 'valor coma\n' > 'arbol/,/c.txt'
                printf 'valor archivo\n' > arbol/./-x.txt
                printf 'valor git\n' > arbol/.git/g.txt
                printf 'valor nm\n' > arbol/node_modules/n.txt
                printf 'valor anidado\n' > arbol/node_modules/x/node_modules/m.txt
                printf 'valor build\n' > arbol/build/b.txt
                printf 'valor dist\n' > arbol/dist/d.txt
                printf 'valor src build\n' > arbol/src/build/s.txt
                printf 'valor py\n' > arbol/src/a.py
                printf 'valor lock\n' > arbol/package-lock.json
                printf 'valor min\n' > arbol/f.min.js
                printf 'valor objeto\n' > arbol/g.o
                printf 'valor real\n' > arbol/real/r.txt
                ln -s real arbol/enlace
                printf 'valor script bin\n' > arbol/herramientas/bin
                printf 'valor dir bin\n' > arbol/bin/x.txt
                printf 'valor cerrado\n' > arbol/cerrado/z.txt
                chmod 000 arbol/cerrado
                """, entorno.DirectorioUsuario);
            return $"{entorno.DirectorioUsuario}/arbol";
        }

        // Ruta relativa (cwd fijado con ssh_set_cwd) que find tomaría por una opción
        // o un operador. Con busybox, '-d' y '(' daban «sin coincidencias» y '!' buscaba en todo el directorio actual.
        // Ahora lleva './' delante en todos los motores y solo sale lo de dentro, igual en las dos distros.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "-d", "./-d/f.txt:1:valor guion")]
        [InlineData(ContenedorSudo.Alpine, "-d", "./-d/f.txt:1:valor guion")]
        [InlineData(ContenedorSudo.Debian, "(", "./(/p.txt:1:valor paren")]
        [InlineData(ContenedorSudo.Alpine, "(", "./(/p.txt:1:valor paren")]
        [InlineData(ContenedorSudo.Debian, ")", "./)/q.txt:1:valor cierre")]
        [InlineData(ContenedorSudo.Alpine, ")", "./)/q.txt:1:valor cierre")]
        [InlineData(ContenedorSudo.Debian, "!", "./!/e.txt:1:valor excl")]
        [InlineData(ContenedorSudo.Alpine, "!", "./!/e.txt:1:valor excl")]
        [InlineData(ContenedorSudo.Debian, ",", "./,/c.txt:1:valor coma")]
        [InlineData(ContenedorSudo.Alpine, ",", "./,/c.txt:1:valor coma")]
        [InlineData(ContenedorSudo.Debian, "-x.txt", "./-x.txt:1:valor archivo")]
        [InlineData(ContenedorSudo.Alpine, "-x.txt", "./-x.txt:1:valor archivo")]
        [InlineData(ContenedorSudo.CentOs, "-d", "./-d/f.txt:1:valor guion")]
        [InlineData(ContenedorSudo.CentOs, "(", "./(/p.txt:1:valor paren")]
        [InlineData(ContenedorSudo.CentOs, ")", "./)/q.txt:1:valor cierre")]
        [InlineData(ContenedorSudo.CentOs, "!", "./!/e.txt:1:valor excl")]
        [InlineData(ContenedorSudo.CentOs, ",", "./,/c.txt:1:valor coma")]
        [InlineData(ContenedorSudo.CentOs, "-x.txt", "./-x.txt:1:valor archivo")]
        [InlineData(ContenedorSudo.Ubi, "-d", "./-d/f.txt:1:valor guion")]
        [InlineData(ContenedorSudo.Ubi, "(", "./(/p.txt:1:valor paren")]
        [InlineData(ContenedorSudo.Ubi, ")", "./)/q.txt:1:valor cierre")]
        [InlineData(ContenedorSudo.Ubi, "!", "./!/e.txt:1:valor excl")]
        [InlineData(ContenedorSudo.Ubi, ",", "./,/c.txt:1:valor coma")]
        [InlineData(ContenedorSudo.Ubi, "-x.txt", "./-x.txt:1:valor archivo")]
        public async Task Buscar_RutaRelativaQueFindTomaPorOpcion_SoloLoDeDentro(string distro, string ruta, string esperado)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            _ = await herramientas.FijarDirectorioAsync(entorno.Destino, PrepararArbolRutaPedida(entorno));

            // Act
            string resultado = await herramientas.BuscarAsync(entorno.Destino, "valor [a-z]+", ruta);

            // Assert
            _ = resultado.Should().Be($"{esperado}\n\n[motor: {Motor(distro)}]");
        }

        // La ruta pedida nunca se excluye (directorio que se llama como uno excluido, con o sin barra final;
        // archivo excluido por nombre o por extensión de binario; archivo cuya extensión no casa con el filtro). El grep de
        // GNU 3.11 de Debian aplicaba las exclusiones y --include también a la ruta pedida; con la ruta como archivo, la
        // salida es 'ruta:línea:texto' en las dos.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Buscar_RutaPedidaQueSeExcluiriaDentroDelArbol_IgualEnLasDosDistros(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string arbol = PrepararArbolRutaPedida(entorno);
            (string Ruta, string? Extension, string Esperado)[] casos =
            [
                ("node_modules", null, "node_modules/n.txt:1:valor nm"),
                ("node_modules/", null, "node_modules/n.txt:1:valor nm"),
                ("build", null, "build/b.txt:1:valor build"),
                ("dist", "txt", "dist/d.txt:1:valor dist"),
                ("src/build", null, "src/build/s.txt:1:valor src build"),
                ("package-lock.json", null, "package-lock.json:1:valor lock"),
                ("f.min.js", null, "f.min.js:1:valor min"),
                ("g.o", null, "g.o:1:valor objeto"),
                ("src/a.py", "js", "src/a.py:1:valor py"),
            ];

            foreach ((string ruta, string? extension, string esperado) in casos)
            {
                // Act
                string resultado = await herramientas.BuscarAsync(entorno.Destino, "valor [a-z]+", $"{arbol}/{ruta}", extension);

                // Assert
                _ = resultado.Should().Be($"{arbol}/{esperado}\n\n[motor: {Motor(distro)}]", "ruta '{0}', extensión '{1}'", ruta, extension);
            }
        }

        // Dentro del árbol, las mismas exclusiones en las dos distros: directorios podados a cualquier profundidad, un
        // archivo que se llama como uno de ellos sí se busca, un enlace a un directorio no se sigue y el subdirectorio sin
        // permiso se omite sin error (find lo avisa por stderr; ahora se filtra, y el resto de sus errores no se calla).
        // Las dos avisan igual de que pueden faltar coincidencias: grep de GNU sale con 2 sin mensaje y el recorrido con
        // find, al callar el «Permission denied» de find o del grep de su -exec, también.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Buscar_DentroDelArbol_MismasExclusionesSinEnlacesNiErrores(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string arbol = PrepararArbolRutaPedida(entorno);

            // Act
            string resultado = await herramientas.BuscarAsync(entorno.Destino, "valor [a-z]+", arbol, maxResultados: 200);

            // Assert
            string[] lineas = resultado.Split('\n');
            _ = lineas[^1].Should().Be($"[motor: {Motor(distro)}]");
            // g.o es texto: el grep de GNU omite los binarios por su contenido (-I) y el recorrido con find, por extensión.
            string[] esperadas =
            [
                $"{arbol}/-d/f.txt:1:valor guion", $"{arbol}/(/p.txt:1:valor paren", $"{arbol}/)/q.txt:1:valor cierre",
                $"{arbol}/!/e.txt:1:valor excl", $"{arbol}/,/c.txt:1:valor coma", $"{arbol}/-x.txt:1:valor archivo",
                $"{arbol}/src/a.py:1:valor py", $"{arbol}/real/r.txt:1:valor real", $"{arbol}/herramientas/bin:1:valor script bin",
                .. ContenedorSudo.IsGnu(distro) ? [$"{arbol}/g.o:1:valor objeto"] : Array.Empty<string>(),
            ];
            _ = lineas[^2].Should().Be(AvisoCodigoDosSinDetalle);
            _ = lineas[^3].Should().BeEmpty();
            _ = lineas[..^3].Should().BeEquivalentTo(esperadas);
        }

        // Un archivo ilegible (no un directorio) dentro del árbol: las dos distros avisan de que pueden faltar coincidencias.
        // Con busybox (recorrido con find) el «Permission denied» lo da el grep del -exec, que antes lo callaba con -s, así
        // que no avisaba.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Buscar_ArchivoIlegibleDentroDelArbol_AvisaDeQuePuedenFaltarCoincidencias(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            _ = entorno.Servidor.ComoUsuario("""
                cd "$1" && mkdir -p ilegible/sub
                printf 'valor visible\n' > ilegible/sub/a.txt
                printf 'valor oculto\n' > ilegible/b.txt
                chmod 000 ilegible/b.txt
                """, entorno.DirectorioUsuario);
            string arbol = $"{entorno.DirectorioUsuario}/ilegible";

            // Act
            string resultado = await herramientas.BuscarAsync(entorno.Destino, "valor [a-z]+", arbol);

            // Assert
            _ = resultado.Should().Be($"{arbol}/sub/a.txt:1:valor visible\n\n{AvisoCodigoDosSinDetalle}\n[motor: {Motor(distro)}]");
        }

        private const string AvisoCodigoDosSinDetalle = "[Aviso: el motor terminó con código 2 sin mostrar el error (calla así los archivos o directorios que no puede leer, p. ej. por permisos), así que pueden faltar coincidencias.]";

        // busybox con musl: en su locale por defecto, regexec no casa con una línea que no es UTF-8 válido. Un patrón literal se
        // busca en bytes (LC_ALL=C), que encuentra esas líneas; uno con '.' o con una clase sigue contando caracteres, porque en
        // bytes dejaría de casar con los caracteres de varios bytes de un texto UTF-8.
        [TheoryContenedor]
        [InlineData("fin", "lat.txt:1", true)]
        [InlineData("fin", "lat.txt:1", false)]
        [InlineData("ñ", "mix.txt:1", true)]
        [InlineData("a.o", "ut.txt:1", true)]
        [InlineData("a[ñ]o", "ut.txt:1", true)]
        [InlineData("^.{3} ", "ut.txt:1", true)]
        public async Task Buscar_BusyboxConLineasNoUtf8_LosPatronesLiteralesLasEncuentranYElRestoNoEmpeora(string patron, string esperado, bool isDirectorio)
        {
            // Arrange
            await using Entorno entorno = Preparar(ContenedorSudo.Alpine);
            HerramientasSsh herramientas = entorno.Herramientas();
            _ = entorno.Servidor.ComoUsuario("""
                cd "$1" && mkdir -p bytes
                printf 'caf\351 fin\n' > bytes/lat.txt
                printf 'año ÑU\n' > bytes/ut.txt
                printf 'mixta \351 ñ\n' > bytes/mix.txt
                """, entorno.DirectorioUsuario);
            string arbol = $"{entorno.DirectorioUsuario}/bytes";
            string ruta = isDirectorio ? arbol : $"{arbol}/{esperado.Split(':')[0]}";

            // Act
            string resultado = await herramientas.BuscarAsync(entorno.Destino, patron, ruta);

            // Assert
            salida.WriteLine(resultado);
            _ = resultado.Should().Contain(esperado).And.NotContain("No se encontraron coincidencias");
        }

        // Un directorio que se llama como una exclusión de archivos (deps.lock/, src.map/,
        // m.min.js/, package-lock.json/) se recorre, y los archivos con esos nombres se siguen excluyendo, también con el
        // filtro de extensión (las exclusiones pesan más). Con rg no se recorría; aquí, grep de GNU y busybox reales.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Buscar_DirectorioQueSeLlamaComoUnaExclusionDeArchivos_SeRecorre(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            _ = entorno.Servidor.ComoUsuario("""
                cd "$1" && mkdir -p t/deps.lock t/src.map t/m.min.js t/pkg/package-lock.json
                printf 'valor deplock\n' > t/deps.lock/a.txt
                printf 'valor candado dentro\n' > t/deps.lock/z.lock
                printf 'valor mapa\n' > t/src.map/b.txt
                printf 'valor minificado\n' > t/m.min.js/c.txt
                printf 'valor paquete\n' > t/pkg/package-lock.json/d.txt
                printf 'valor raiz\n' > t/c.txt
                printf 'valor candado\n' > t/x.lock
                """, entorno.DirectorioUsuario);
            string arbol = $"{entorno.DirectorioUsuario}/t";

            // Act
            string sinFiltro = await herramientas.BuscarAsync(entorno.Destino, "valor [a-z]+", arbol);
            string conFiltro = await herramientas.BuscarAsync(entorno.Destino, "valor [a-z]+", arbol, "lock");

            // Assert
            string[] lineas = sinFiltro.Split('\n');
            _ = lineas[^1].Should().Be($"[motor: {Motor(distro)}]");
            _ = lineas[..^2].Should().BeEquivalentTo(
                $"{arbol}/deps.lock/a.txt:1:valor deplock", $"{arbol}/src.map/b.txt:1:valor mapa", $"{arbol}/m.min.js/c.txt:1:valor minificado",
                $"{arbol}/pkg/package-lock.json/d.txt:1:valor paquete", $"{arbol}/c.txt:1:valor raiz");
            _ = conFiltro.Should().StartWith("No se encontraron coincidencias").And.EndWith($"[motor: {Motor(distro)}]");
        }

        // El límite corta la salida (head se cierra y grep muere por SIGPIPE) sin que find lo convierta en un error.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Buscar_LimiteConMuchosArchivos_SinErrorDelCorte(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            _ = entorno.Servidor.ComoUsuario("""
                mkdir -p "$1/muchos" && cd "$1/muchos" && i=0
                while [ "$i" -lt 400 ]; do printf 'valor %s\n' "$i" > "f$i.txt"; i=$((i + 1)); done
                """, entorno.DirectorioUsuario);

            // Act
            string resultado = await herramientas.BuscarAsync(entorno.Destino, "valor", $"{entorno.DirectorioUsuario}/muchos", maxResultados: 2);

            // Assert
            _ = resultado.Should().Contain("[Límite alcanzado: se muestran 2 coincidencias.").And.EndWith($"[motor: {Motor(distro)}]");
            _ = resultado.Split('\n').Where(l => l.StartsWith($"{entorno.DirectorioUsuario}/muchos/f", StringComparison.Ordinal)).Should().HaveCount(2);
        }
    }
}
