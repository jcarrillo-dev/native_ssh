using System.Linq;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Guarda de los sshd de las pruebas (docs/pruebas.md, «Ningún programa privilegiado del anfitrión»), leyendo el código de
    // native_ssh.Test y los scripts de pruebas/: ningún sshd se lanza fuera de pruebas/sshd-local.sh salvo el de
    // NegociacionClaveHostIntegracionTests, que no abre sesiones (ConfiguracionDelSshd_NoAutorizaNingunaSesion), y solo las
    // clases de la lista de docs/pruebas.md piden la vista del anfitrión (al arrancarlo, SshdLocal lo exige además a la clase
    // que lo pide, se escriba como se escriba). El sshd de los contenedores (pruebas/contenedor/ y la orden que les da
    // contenedor-sudo.sh) corre dentro de ellos.
    // Límite: lee el texto. No ve un sshd cuyo nombre o ruta se forme al ejecutarse, ni uno que lance un programa al que la
    // prueba llama; la vista del anfitrión por la variable de sshd-local.sh, igual.
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed partial class LanzamientosSshdTests
    {
        // Las pruebas que lanzan sshd fuera de sshd-local.sh (docs/pruebas.md), y este fichero, que nombra lo que busca: por su
        // ruta desde native_ssh.Test, no por su nombre (un fichero con el mismo nombre en otro directorio no está exento).
        private static readonly string Negociacion = Path.Combine("Integracion", "Conexion", "NegociacionClaveHostIntegracionTests.cs");
        private static readonly string Este = Path.Combine("Integracion", "Infraestructura", "LanzamientosSshdTests.cs");
        private static readonly string Vista = Path.Combine("Integracion", "Infraestructura", "VistaDelAnfitrion.cs");
        private static readonly string Local = Path.Combine("Integracion", "Infraestructura", "SshdLocal.cs");
        private static readonly string[] LanzanSshd = [Negociacion, Este];

        private static string Raiz => Path.GetDirectoryName(SshdLocal.BuscarDirectorioPruebas())!;

        private static IEnumerable<(string Nombre, string Texto)> Fuentes() => Fuentes(Path.Combine(Raiz, "native_ssh.Test"));

        // Cada fichero de código de 'directorio' (native_ssh.Test; sin bin/ ni obj/), sin sus comentarios (SinComentarios), por su
        // ruta desde él.
        private static IEnumerable<(string Nombre, string Texto)> Fuentes(string directorio)
        {
            foreach (string ruta in Directory.EnumerateFiles(directorio, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                string relativa = Path.GetRelativePath(directorio, ruta);
                if (relativa.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relativa.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    continue;
                yield return (relativa, SinComentarios(File.ReadAllText(ruta)));
            }
        }

        // El código sin sus comentarios ('//' hasta el final de la línea y '/* … */', con sus saltos de línea), sin tocar los
        // literales: las cadenas (normales, @"…" y crudas, con o sin $) y los caracteres. Un '/*' o un '//' dentro de uno no
        // empieza un comentario: si no, lo que va entre dos literales con '/*' y '*/' (un glob y su cierre) quedaría fuera.
        // Límite: no entra en los huecos de una cadena interpolada (lo que va entre llaves se lee como parte de la cadena).
        private static string SinComentarios(string codigo)
        {
            System.Text.StringBuilder sin = new(codigo.Length);
            int i = 0;
            while (i < codigo.Length)
            {
                if (codigo[i] == '/' && i + 1 < codigo.Length && codigo[i + 1] == '/')
                {
                    while (i < codigo.Length && codigo[i] != '\n')
                        i++;
                    continue;
                }

                if (codigo[i] == '/' && i + 1 < codigo.Length && codigo[i + 1] == '*')
                {
                    int cierre = codigo.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    int hasta = cierre < 0 ? codigo.Length : cierre + 2;
                    for (; i < hasta; i++)
                        if (codigo[i] == '\n')
                            _ = sin.Append('\n');
                    continue;
                }

                int fin = FinDeLiteral(codigo, i);
                _ = sin.Append(codigo, i, fin - i);
                i = fin;
            }

            return sin.ToString();
        }

        // Dónde acaba lo que empieza en 'i': un literal (una cadena o un carácter) entero, o un solo carácter si no es un literal.
        private static int FinDeLiteral(string codigo, int i)
        {
            int j = i;
            bool isLiteral = false;
            while (j < codigo.Length && codigo[j] is '$' or '@')
                isLiteral |= codigo[j++] == '@';
            if (j < codigo.Length && codigo[j] == '\'' && j == i)
            {
                for (j++; j < codigo.Length && codigo[j] is not '\'' and not '\n'; j++)
                    if (codigo[j] == '\\')
                        j++;
                return Math.Min(j + 1, codigo.Length);
            }

            if (j >= codigo.Length || codigo[j] != '"')
                return i + 1;
            int comillas = 0;
            while (j + comillas < codigo.Length && codigo[j + comillas] == '"')
                comillas++;
            if (comillas >= 3)
            {
                int cierre = codigo.IndexOf(new string('"', comillas), j + comillas, StringComparison.Ordinal);
                return cierre < 0 ? codigo.Length : cierre + comillas;
            }

            for (j++; j < codigo.Length; j++)
            {
                if (isLiteral && codigo[j] == '"' && j + 1 < codigo.Length && codigo[j + 1] == '"')
                    j++;
                else if (!isLiteral && codigo[j] == '\\')
                    j++;
                else if (codigo[j] == '"' || (!isLiteral && codigo[j] == '\n'))
                    return j + 1;
            }

            return codigo.Length;
        }

        // Si el fichero de código (su ruta desde native_ssh.Test) es uno de los que pueden lanzar sshd.
        private static bool IsExento(string relativa) => LanzanSshd.Contains(relativa, StringComparer.Ordinal);

        private static IEnumerable<(string Nombre, string Texto)> Scripts() => Scripts(SshdLocal.BuscarDirectorioPruebas());

        // Los scripts de 'directorio' (pruebas/ y sus subdirectorios, sin pruebas/contenedor/, que va dentro de los contenedores, ni
        // los directorios ocultos, como los de estado de los sshd, que se generan), por su ruta desde él, con sus líneas de
        // comentario quitadas. En contenedor-sudo.sh tampoco cuenta la orden del contenedor (orden=(…), que podman run da al
        // contenedor): ese sshd corre dentro de él.
        private static IEnumerable<(string Nombre, string Texto)> Scripts(string directorio)
        {
            foreach (string ruta in Directory.EnumerateFiles(directorio, "*", SearchOption.AllDirectories).Where(r => r.EndsWith(".sh", StringComparison.Ordinal) || r.EndsWith(".py", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            {
                string nombre = Path.GetRelativePath(directorio, ruta);
                string[] partes = nombre.Split(Path.DirectorySeparatorChar);
                if (partes[0] == "contenedor" || partes.SkipLast(1).Any(p => p.StartsWith('.')))
                    continue;
                yield return (nombre, string.Join('\n', File.ReadLines(ruta).Where(l => !l.TrimStart().StartsWith('#') && !(nombre == "contenedor-sudo.sh" && l.TrimStart().StartsWith("orden=(", StringComparison.Ordinal)))));
            }
        }

        [Fact]
        public void Sshd_SoloPorSshdLocalSh_SalvoElDeLaNegociacionDeLaClaveDelHost()
        {
            // Act
            string[] enPruebas = [.. Fuentes().Where(f => !IsExento(f.Nombre)).SelectMany(f => LanzamientoCs().Matches(f.Texto).Select(m => $"{f.Nombre}: {m.Value}"))];
            string[] enScripts = [.. Scripts().Where(s => s.Nombre != "sshd-local.sh").SelectMany(s => LanzamientoSh().Matches(s.Texto).Select(m => $"{s.Nombre}: {m.Value}"))];
            string[] enNegociacion = [.. Fuentes().Where(f => f.Nombre == Negociacion).SelectMany(f => LanzamientoCs().Matches(f.Texto).Select(m => m.Value))];

            // Assert
            _ = enPruebas.Should().BeEmpty("ninguna prueba lanza sshd fuera de pruebas/sshd-local.sh, salvo la de la lista de docs/pruebas.md");
            _ = enScripts.Should().BeEmpty("ningún script de pruebas/ lanza sshd fuera de sshd-local.sh");
            _ = enNegociacion.Where(m => m.StartsWith('"')).Should().HaveCount(2, $"en NegociacionClaveHostIntegracionTests se lanza sshd dos veces, el arranque del caso y la comprobación con -T, con los mismos argumentos de configuración: si hay otro lanzamiento, no lo comprueba -T; si no ve ninguno, la guarda no busca bien ({string.Join(", ", enNegociacion)})");
        }

        [Fact]
        public void VistaDelAnfitrion_SoloEnLasClasesDeLaLista()
        {
            // Arrange
            IReadOnlySet<string> lista = VistaDelAnfitrion.Documentadas(VistaDelAnfitrion.RutaPruebasMd());
            (string Nombre, string Texto)[] fuentes = [.. Fuentes().Where(f => f.Nombre != Este && f.Nombre != Vista)];

            // Act: cada «isVistaDelAnfitrion: <algo que no es false>» con la clase en la que está, y cada mención de la variable
            // de sshd-local.sh fuera de SshdLocal (que la pone) y de lo que solo la pone vacía o la lee.
            string[] pedidas = [.. fuentes.SelectMany(f => PideVista().Matches(f.Texto).Select(m => (f.Nombre, Clase: ClaseEn(f.Texto, m.Index))))
                .Where(p => !lista.Contains(p.Clase)).Select(p => $"{p.Nombre}: {p.Clase}")];
            string[] variable = [.. fuentes.Where(f => f.Nombre != Local).SelectMany(f => VariableVista().Matches(f.Texto).Select(m => $"{f.Nombre}: {m.Value}"))
                .Concat(Scripts().Where(s => s.Nombre != "sshd-local.sh").SelectMany(s => VariableVista().Matches(s.Texto).Select(m => $"{s.Nombre}: {m.Value}")))];
            string[] enSshdLocal = [.. fuentes.Where(f => f.Nombre == Local).SelectMany(f => VariableVista().Matches(f.Texto).Select(m => ClaseEn(f.Texto, m.Index))).Where(c => c != nameof(SshdLocal))];

            // Assert
            _ = lista.Should().Contain(["SshdLocalAislado", "SshdLocalSftp", "SshdLocalIdioma"], "la lista de docs/pruebas.md se lee bien");
            _ = pedidas.Should().BeEmpty($"solo piden la vista del anfitrión las clases de la lista de docs/pruebas.md ({string.Join(", ", lista)})");
            _ = variable.Should().BeEmpty("NATIVE_SSH_SSHD_VISTA_ANFITRION solo la pone SshdLocal; las pruebas solo la dejan vacía o la leen");
            _ = enSshdLocal.Should().BeEmpty();
        }

        // Órdenes de sshd que la guarda tiene que ver en el código de una prueba (dentro de un literal o como programa).
        [Theory]
        [InlineData("Process.Start(\"/usr/sbin/sshd\", args)")]
        [InlineData("$\"/usr/sbin/sshd -D -f {c}\"")]
        [InlineData("$\"/usr/sbin/sshd -4 -f {c}\"")]
        [InlineData("\"sshd -6 -D -e -f c\"")]
        [InlineData("\"sshd -- -f c\"")]
        [InlineData("$\"$(command -v sshd) -D -f {c}\"")]
        public void LanzamientoCs_VeLaOrden(string codigo) =>
            _ = LanzamientoCs().IsMatch(codigo).Should().BeTrue();

        // Lo mismo en un script de pruebas/.
        [Theory]
        [InlineData("sshd -D -f c")]
        [InlineData("/usr/sbin/sshd -4 -f c")]
        [InlineData("sshd -6 -D -e")]
        [InlineData("sshd -- -f c")]
        [InlineData("\"$(command -v sshd)\" -D -f c")]
        [InlineData("exec /usr/sbin/sshd -f c")]
        public void LanzamientoSh_VeLaOrden(string linea) =>
            _ = LanzamientoSh().IsMatch(linea).Should().BeTrue();

        // Lo que no es lanzar sshd no lo ve (los nombres de sus ficheros y opciones).
        [Theory]
        [InlineData("\"sshd_config\"")]
        [InlineData("\"sshd.log\"")]
        [InlineData("sshd-session")]
        public void Lanzamiento_NoVeLoQueNoEsLanzarSshd(string texto)
        {
            _ = LanzamientoCs().IsMatch(texto).Should().BeFalse();
            _ = LanzamientoSh().IsMatch(texto).Should().BeFalse();
        }

        // La exención es por la ruta del fichero desde native_ssh.Test, no por su nombre: un fichero con el mismo nombre en
        // otro directorio no está exento.
        [Fact]
        public void Exencion_PorRutaNoPorNombre()
        {
            _ = IsExento(Path.Combine("Integracion", "Conexion", "NegociacionClaveHostIntegracionTests.cs")).Should().BeTrue();
            _ = IsExento(Path.Combine("Otra", "NegociacionClaveHostIntegracionTests.cs")).Should().BeFalse();
            _ = IsExento("NegociacionClaveHostIntegracionTests.cs").Should().BeFalse();
        }

        // Los scripts de los subdirectorios de pruebas/ también se leen (salvo pruebas/contenedor/, que va dentro de los
        // contenedores, y los directorios de estado de los sshd, que se generan).
        [Fact]
        public void Scripts_LeeLosSubdirectoriosSalvoContenedoresYEstado()
        {
            // Arrange
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_lanzamientos_{Guid.NewGuid():N}")).FullName;
            try
            {
                foreach (string relativa in (string[])["a.sh", "util/b.sh", "util/mas/c.py", "contenedor/d.sh", ".estado-x/e.sh"])
                {
                    string ruta = Path.Combine(directorio, relativa);
                    _ = Directory.CreateDirectory(Path.GetDirectoryName(ruta)!);
                    File.WriteAllText(ruta, "sshd -D -f c\n");
                }

                // Act
                string[] vistos = [.. Scripts(directorio).Select(s => s.Nombre)];

                // Assert
                _ = vistos.Should().BeEquivalentTo(["a.sh", Path.Combine("util", "b.sh"), Path.Combine("util", "mas", "c.py")]);
            }
            finally
            {
                Directory.Delete(directorio, recursive: true);
            }
        }

        // Lo que va en un comentario de bloque no es código: un sshd nombrado en él no cuenta como lanzado.
        [Fact]
        public void Fuentes_SinLosComentariosDeBloque()
        {
            // Arrange
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_lanzamientos_{Guid.NewGuid():N}")).FullName;
            try
            {
                File.WriteAllText(Path.Combine(directorio, "A.cs"), "class A\n{\n    /* antes se lanzaba así:\n       Process.Start(\"/usr/sbin/sshd\", args) */\n    int x; /* \"sshd -D -f c\" */ int y;\n}\n");

                // Act
                string[] lanzamientos = [.. Fuentes(directorio).SelectMany(f => LanzamientoCs().Matches(f.Texto).Select(m => $"{f.Nombre}: {m.Value}"))];

                // Assert
                _ = lanzamientos.Should().BeEmpty("lo que nombra un comentario de bloque no se lanza");
            }
            finally
            {
                File.Delete(Path.Combine(directorio, "A.cs"));
                Directory.Delete(directorio);
            }
        }

        // Un '/*' o un '//' dentro de un literal no empieza un comentario: lo que va detrás sigue viéndose.
        [Fact]
        public void Fuentes_UnComentarioDentroDeUnLiteralNoEscondeLoQueSigue()
        {
            // Arrange
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_lanzamientos_{Guid.NewGuid():N}")).FullName;
            try
            {
                File.WriteAllText(Path.Combine(directorio, "B.cs"), string.Concat(
                    "class B\n{\n",
                    "    const string Glob = \"ls /tmp/*\";\n",
                    "    const string Url = @\"http://x/\"\"y\"\"\";\n",
                    "    const char Comilla = '\"';\n",
                    "    void F() => Process.Start(\"/usr/sbin/sshd\", args);\n",
                    "    const string Cierre = \"*/\";\n",
                    "}\n"));

                // Act
                string[] lanzamientos = [.. Fuentes(directorio).SelectMany(f => LanzamientoCs().Matches(f.Texto).Select(m => m.Value))];

                // Assert
                _ = lanzamientos.Should().ContainSingle("el lanzamiento entre un '/*' y un '*/' de dos literales es código");
            }
            finally
            {
                File.Delete(Path.Combine(directorio, "B.cs"));
                Directory.Delete(directorio);
            }
        }

        // La clase de una petición de la vista en una clase anidada es la de primer nivel que la contiene: una anidada que se
        // llame como una de la lista no la pide en su nombre (VistaDelAnfitrion lo exige igual al arrancar).
        [Fact]
        public void ClaseEn_DentroDeUnaClaseAnidada_DaLaDePrimerNivel()
        {
            // Arrange
            const string Texto = "namespace X\n{\n    public sealed class OtraTests\n    {\n        private sealed class SshdLocalIdioma\n        {\n            private readonly object _s = Crear(isVistaDelAnfitrion: true);\n        }\n    }\n}\n";

            // Act
            string clase = ClaseEn(Texto, Texto.IndexOf("isVistaDelAnfitrion", StringComparison.Ordinal));

            // Assert
            _ = clase.Should().Be("OtraTests");
        }

        // La clase (o record o struct) de primer nivel cuya declaración es la última antes de 'posicion': la de una anidada es la
        // que la contiene, como en VistaDelAnfitrion al arrancar. De primer nivel es la que va a cuatro espacios del margen,
        // dentro del bloque de su espacio de nombres (así está todo el código de las pruebas).
        private static string ClaseEn(string texto, int posicion) =>
            DeclaracionPrimerNivel().Matches(texto[..posicion]).LastOrDefault()?.Groups[1].Value ?? "(sin clase)";

        // sshd como programa: un literal que es sshd o una ruta que acaba en /sshd, o una orden (en un literal) con opciones
        // (también -4, -6 y --), tras exec o buscada con command -v, which o type -P.
        [GeneratedRegex(@"""(?:[^""\\\n]*/)?sshd""|(?<![\w./-])(?:/\S*/)?sshd\s+-[A-Za-z0-9-]|\bexec\s+(?:\S*/)?sshd\b|\b(?:command\s+-v|which|type\s+-P)\s+sshd\b")]
        private static partial Regex LanzamientoCs();

        // En un script: sshd o una ruta que acaba en /sshd como orden (con opciones, también -4, -6 y --, sola o tras exec), $SSHD
        // o sshd buscado con command -v, which o type -P.
        [GeneratedRegex(@"(?<![\w./-])(?:/\S*/)?sshd(?=\s+-[A-Za-z0-9-]|\s*[""');&|]|\s*$)|""?\$\{?SSHD\b|\bexec\s+(?:\S*/)?sshd\b|\b(?:command\s+-v|which|type\s+-P)\s+sshd\b", RegexOptions.Multiline)]
        private static partial Regex LanzamientoSh();

        // El espacio tras los dos puntos, atómico: si no, «isVistaDelAnfitrion: false» casaba sin el espacio (falso positivo).
        [GeneratedRegex(@"\bisVistaDelAnfitrion\s*:(?>\s*)(?!false\b)")]
        private static partial Regex PideVista();

        // La variable, salvo vaciada (= string.Empty) o leída (["…"].Should()).
        [GeneratedRegex(@"NATIVE_SSH_SSHD_VISTA_ANFITRION(?!""\]\s*=\s*string\.Empty)(?!""\]\.Should\(\))")]
        private static partial Regex VariableVista();

        [GeneratedRegex(@"^ {4}(?:\w+ +)*(?:class|record(?: +(?:class|struct))?|struct) +(\w+)", RegexOptions.Multiline)]
        private static partial Regex DeclaracionPrimerNivel();
    }
}
