using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using static NativeSsh.Test.Utilidades.LoQueCasa;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // Con el grep de GNU, en un directorio: el orden, los límites, los avisos y los errores son los de una sola pasada sobre el árbol,
    // tenga los archivos que tenga y se llamen como se llamen.
    public sealed partial class MotoresBusquedaTests
    {
        // Donde no hay ningún NUL ni bytes no válidos, la respuesta es, byte a byte, la de una sola pasada de grep -r sobre el árbol
        // (la de siempre, escrita aquí): un árbol de cientos de archivos con varias coincidencias, ninguna o muchas, nombres
        // raros, excluidos, un FIFO, enlaces y un archivo ilegible.
        [Theory]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        [InlineData(ModoContar)]
        public void EnUnArbolSinBinarios_LoMismoQueUnaSolaPasada(string modo)
        {
            // Arrange
            Instalar("grep -P");
            CrearArbolGenerado("arbol", 1200);
            int contexto = modo == ModoContexto ? 2 : 0;
            bool isContar = modo == ModoContar;

            using (new AssertionScope())
                foreach (string patron in (string[])["aguja", "agu.a [a-z]+ñ?", "no_esta"])
                    foreach (string? extension in (string?[])[null, "log"])
                        foreach ((int limite, int porArchivo) in ((int, int)[])[(3, 3), (50, 50), (200, 1), (200, 200)])
                        {
                            (int codigo, string salida, string errores) = EjecutarConErrores(UnaSolaPasada(patron, "arbol", extension, limite, porArchivo, contexto, isContar), IdiomaUtf8);
                            string esperada = Interpretar(codigo, salida, errores, patron, "arbol", limite, contexto, isContar);
                            // Al llegar a su tope de líneas la búsqueda se para, y no llega a decir que no pudo leer un archivo del árbol.
                            if (esperada.Contains("[Límite alcanzado: ", StringComparison.Ordinal) || esperada.Contains("llegó a su tope de líneas", StringComparison.Ordinal))
                                esperada = string.Join('\n', esperada.Split('\n').Where(linea => !linea.StartsWith("[Aviso: el motor terminó con código 2 ", StringComparison.Ordinal)));

                            // Act
                            string respuesta = Buscar(patron, "arbol", limite, porArchivo, contexto, isContar, extension, IdiomaUtf8);

                            // Assert
                            _ = respuesta.Should().Be(esperada, $"«{patron}», {modo}, extensión {extension}, máximo {limite}, por archivo {porArchivo}");
                        }
        }

        // Al llegar al límite no se sigue recorriendo el árbol: un grep que no acaba nunca de dar archivos no cuelga la búsqueda.
        [Theory]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        public void AlLlegarAlLimite_NoSeSigueRecorriendoElArbol(string modo)
        {
            // Arrange
            Instalar("grep -P");
            Escribir("grande/a.log", "aguja 1\naguja 2\naguja 3");
            Sustituir("grep", $$"""
                [ "$1" != -rlsIZ ] || { while printf 'grande/a.log\0'; do :; done 2>/dev/null; exit 0; }
                exec {{Ruta("grep")}} "$@"
                """);

            // Act
            string respuesta = BuscarOError("aguja", "grande", modo, limite: 5, segundos: 20);

            // Assert
            _ = respuesta.Should().StartWith("grande/a.log:1:aguja 1\n").And.Contain("[Límite alcanzado: se muestran 5 coincidencias.");
        }

        // Los lotes son de los archivos que ya han llegado: con un árbol lento de recorrer y un archivo que ya da las líneas del límite, no
        // se espera a tener otros.
        [Fact]
        public void ConLaListaLenta_ElLimiteNoEsperaAMasArchivos()
        {
            // Arrange: un archivo cada medio segundo, durante 30; el primero ya llena el límite.
            Instalar("grep -P");
            Escribir("lento/a.log", string.Concat(Enumerable.Repeat("aguja\n", 40)));
            string espera = CrearFifo("espera");
            Sustituir("grep", $$"""
                [ "$1" != -rlsIZ ] || { exec 9<>'{{espera}}'; for ((i = 0; i < 60; i++)); do printf 'lento/a.log\0' 2>/dev/null || exit 2; read -r -t 0.5 <&9; done; exit 0; }
                exec {{Ruta("grep")}} "$@"
                """);
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            string respuesta = BuscarOError("aguja", "lento", ModoLineas, limite: 30);

            // Assert
            _ = respuesta.Should().Contain("[Límite alcanzado: se muestran 30 coincidencias.");
            _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8), "un lote de 32 archivos tarda 16 s en llegar");
        }

        // Con SIGPIPE ignorado en el servidor, el grep que recorre el árbol avisa de la tubería rota al llegar al límite, haya llenado
        // la salida su tope de líneas o no (con contexto, casi nunca): no es un error de la búsqueda.
        [Theory]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        public void ElLimiteConMuchosArchivosYSigpipeIgnorado_NoDaUnAvisoDeErrores(string modo)
        {
            // Arrange: los nombres de los archivos que casan (más de 200 KiB) no caben en una tubería.
            Instalar("grep -P");
            string directorio = Path.Combine(_datos, "muchos", new string('d', 100));
            _ = Directory.CreateDirectory(directorio);
            for (int i = 0; i < 2000; i++)
                File.WriteAllText(Path.Combine(directorio, $"{i:D4}.log"), "aguja\n");

            // Act
            string respuesta = BuscarOError("aguja", "muchos", modo, limite: 3);

            // Assert
            _ = respuesta.Should().Contain("[Límite alcanzado: se muestran 3 coincidencias.").And.NotContain("Aviso").And.NotContain("Broken pipe");
        }

        // El grep 2.20 (CentOS 7) lo dice de otra manera: el que escribe las líneas, sin la causa («write error»), y el que da la lista, que en
        // los demás calla, también se queja. La búsqueda se para igual: ni lanza un grep por cada archivo que queda, ni avisa de un error,
        // ni nombra esos archivos.
        [Theory]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        public void ElLimiteConLosErroresDelGrepDeCentOs7_SeParaIgual(string modo)
        {
            // Arrange
            Instalar("grep -P");
            for (int i = 0; i < 300; i++)
                Escribir($"muchos/{i:D3}.log", "aguja");
            string registro = Path.Combine(_raiz, "registro");
            Sustituir("grep", $$"""
                printf '%s\n' "$1" >> '{{registro}}'
                { e=$({{Ruta("grep")}} "$@" 2>&1 >&3); c=$?; } 3>&1
                if [ "$1" = -rlsIZ ]; then c=2 e='grep: write error: Broken pipe'; else e=${e%: Broken pipe}; fi
                [ -z "$e" ] || printf '%s\n' "$e" >&2
                exit $c
                """);

            // Act
            string respuesta = BuscarOError("aguja", "muchos", modo, limite: 3);

            // Assert
            using (new AssertionScope())
            {
                _ = respuesta.Should().Contain("[Límite alcanzado: se muestran 3 coincidencias.").And.NotContain("Aviso").And.NotContain("pueden faltarle");
                _ = File.ReadLines(registro).Count(orden => orden.StartsWith("-nHs", StringComparison.Ordinal)).Should().BeLessThan(20);
            }
        }

        // Rutas largas y una pila pequeña (los argumentos de un programa caben en un cuarto de ella, 128 KiB como poco): 200 rutas de
        // unos 1000 caracteres no caben en una orden. Salen todas.
        [Fact]
        public void RutasLargasConPocaPila_SalenTodas()
        {
            // Arrange
            Instalar("grep -P");
            string directorio = Path.Combine([_datos, "largas", .. Enumerable.Repeat(new string('d', 240), 4)]);
            _ = Directory.CreateDirectory(directorio);
            for (int i = 0; i < 200; i++)
                File.WriteAllText(Path.Combine(directorio, $"{i:D3}.log"), $"aguja {i}\n");

            // Act
            string respuesta = BuscarOError("aguja", "largas", ModoLineas, limites: "-s 512");

            // Assert
            _ = Enumerable.Range(0, 200).Where(i => !respuesta.Contains($"/{i:D3}.log:1:aguja {i}\n", StringComparison.Ordinal)).Should().BeEmpty();
        }

        // El sistema mide los argumentos de un programa en bytes, y el lote también: 60 rutas de unos 1200 bytes, en caracteres de 4, no
        // van en una sola orden, aunque la lista llegue de una vez. El idioma en que se miden no llega a grep, donde '.' sigue siendo un
        // carácter.
        [Fact]
        public void RutasConCaracteresDeVariosBytes_ElLoteSeMideEnBytes()
        {
            // Arrange
            Instalar("grep -P");
            string directorio = Path.Combine([_datos, "bytes", .. Enumerable.Repeat(string.Concat(Enumerable.Repeat("😀", 60)), 5)]);
            _ = Directory.CreateDirectory(directorio);
            for (int i = 0; i < 60; i++)
                File.WriteAllText(Path.Combine(directorio, $"{i:D2}.log"), $"año {i}\n");
            string medidas = Path.Combine(_raiz, "medidas");
            string lista = Path.Combine(_raiz, "lista");
            Sustituir("grep", $$"""
                ( LC_ALL=C; t=$*; printf '%s %s\n' "$1" "${#t}" >> '{{medidas}}' )
                [ "$1" != -rlsIZ ] || { {{Ruta("grep")}} "$@" > '{{lista}}'; exec {{Ruta("cat")}} '{{lista}}'; }
                exec {{Ruta("grep")}} "$@"
                """);

            // Act
            string respuesta = BuscarOError("^a.o [0-9]+$", "bytes", ModoLineas);

            // Assert
            using (new AssertionScope())
            {
                _ = Enumerable.Range(0, 60).Where(i => !respuesta.Contains($"/{i:D2}.log:1:año {i}\n", StringComparison.Ordinal)).Should().BeEmpty();
                _ = File.ReadLines(medidas).Where(linea => linea.StartsWith("-cHsIZ ", StringComparison.Ordinal) || linea.StartsWith("-nHsaZ ", StringComparison.Ordinal))
                    .Select(linea => int.Parse(linea.AsSpan(7), CultureInfo.InvariantCulture)).Should().NotBeEmpty().And.OnlyContain(bytes => bytes < 26_000);
            }
        }

        // Una cuenta que exporta LC_ALL vacía, que es como no tenerla: el idioma lo da LANG. La que 'buscar' usa para medir bytes heredaría
        // esa exportación: la lista saldría en un idioma y las líneas en otro, y de un archivo que casa no saldría nada.
        [Theory]
        [InlineData("grep -P", "(?i)árbol", "abc")]
        [InlineData("grep -P", "^.rbol", "abd")]
        [InlineData("grep -E", "^.rbol", "abd")]
        public void ConLcAllVaciaYExportada_TodaLaBusquedaVaEnElIdiomaDeLang(string motor, string patron, string casan)
        {
            // Arrange
            Instalar(motor);
            Escribir("idioma/a.log", "Árbol uno");
            Escribir("idioma/b.log", "árbol dos");
            Escribir("idioma/c.log", "ÁRBOL tres");
            Escribir("idioma/d.log", "arbol sin tilde");

            using (new AssertionScope())
                foreach (string modo in (string[])[ModoLineas, ModoContexto, ModoContar])
                {
                    int contexto = modo == ModoContexto ? 1 : 0;
                    string guion = HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, patron, "idioma", null, 200, null, contexto, modo == ModoContar);

                    // Act
                    (int codigo, string salida, string errores) = EjecutarConErrores($"unset LC_CTYPE; export LANG={IdiomaUtf8} LC_ALL=\n{guion}");
                    string respuesta = Interpretar(codigo, salida, errores, patron, "idioma", 200, contexto, modo == ModoContar);

                    // Assert
                    _ = respuesta.Should().Be(BuscarOError(patron, "idioma", modo), modo);
                    _ = casan.Where(nombre => !respuesta.Contains($"idioma/{nombre}.log:1", StringComparison.Ordinal)).Should().BeEmpty(modo);
                }
        }

        // Un archivo que llega al máximo por archivo antes de su NUL: salen las líneas que se piden de él, así que no se nombra.
        [Theory]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg")]
        [InlineData("grep -P")]
        public void ConSuMaximoDeLineasAntesDelNul_SalenYNoSeNombra(string motor)
        {
            // Arrange
            Instalar(motor);
            _ = Directory.CreateDirectory(Path.Combine(_datos, "justo"));
            File.WriteAllBytes(Path.Combine(_datos, "justo", "a.log"), [.. "aguja 1\naguja 2\n"u8, .. Relleno(200), 0, .. "\naguja 3\n"u8]);

            foreach (string ruta in (string[])["justo", "justo/a.log"])
            {
                // Act
                string respuesta = BuscarOError("aguja", ruta, ModoLineas, porArchivo: 2);

                // Assert
                _ = respuesta.Should().StartWith("justo/a.log:1:aguja 1\njusto/a.log:2:aguja 2\n").And.NotContain("pueden faltarle").And.NotContain("binary file");
            }
        }

        // Con contexto, las líneas de detrás de la última coincidencia pueden llegar al NUL (aquí, al final de una línea que no cabe en
        // lo que grep lee de una vez): se nombra el archivo, y el NUL no sale.
        [Fact]
        public void ConSuMaximoDeLineasYElContextoEnElNul_SeNombra()
        {
            // Arrange
            Instalar("grep -P");
            _ = Directory.CreateDirectory(Path.Combine(_datos, "justo"));
            File.WriteAllBytes(Path.Combine(_datos, "justo", "a.log"), [.. Relleno(1), .. "aguja 1\n"u8, .. Relleno(400).Select(b => b == (byte)'\n' ? (byte)' ' : b), 0, .. "\ndetrás\n"u8]);

            // Act
            string enDirectorio = BuscarOError("aguja", "justo", ModoContexto, porArchivo: 1);
            string pedido = BuscarOError("aguja", "justo/a.log", ModoContexto, porArchivo: 1);

            // Assert
            _ = enDirectorio.Should().Contain(":aguja 1\n").And.Contain("pueden faltarle líneas: justo/a.log").And.NotContain("\0");
            _ = pedido.Should().Contain(":aguja 1\n").And.Contain("justo/a.log: binary file matches").And.NotContain("\0");
        }

        // grep -P se para en una línea que agota el límite de PCRE, aunque el archivo ya tuviera coincidencias: salen las de antes, y se
        // dice, con su texto, que pueden faltar.
        [Theory]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        [InlineData(ModoContar)]
        public void UnErrorDePcreDetrasDeUnaCoincidencia_SeDiceConSuTexto(string modo)
        {
            // Arrange
            Instalar("grep -P");
            Escribir("pcre/a.log", $"aguja uno\naguja dos\n{new string('a', 60)}b\naguja tres");

            // Act
            string respuesta = BuscarOError("aguja|^(a+)+$", "pcre", modo);

            // Assert
            using (new AssertionScope())
            {
                _ = respuesta.Should().Contain("PCRE's backtracking limit").And.NotContain("sin error");
                if (modo != ModoContar)
                    _ = respuesta.Should().StartWith("pcre/a.log:1:aguja uno\npcre/a.log:2:aguja dos\n").And.Contain("así que pueden faltar coincidencias");
            }
        }

        // El aviso de una '\' que sobra, que escribe cada grep -E que se lanza, sale una vez.
        [FactRequisito(RequisitoEnum.GrepAvisaDeBarras)]
        public void ElAvisoDeUnaBarraQueSobra_SaleUnaVez()
        {
            // Arrange
            Instalar("grep -E");
            for (int i = 0; i < 40; i++)
                Escribir($"barras/{i:D2}.log", "aguja d");

            // Act
            string respuesta = BuscarOError("aguja \\d", "barras", ModoLineas);

            // Assert
            _ = respuesta.Split("stray \\ before d").Should().HaveCount(2, respuesta);
            _ = respuesta.Should().Contain("barras/39.log:1:aguja d").And.NotContain(PuedeHaberOtros);
        }

        // También si se pide un archivo, case o no: sin él, un «No se encontraron coincidencias» se tomaría por bueno, y el patrón no
        // buscaba un dígito.
        [TheoryRequisito(RequisitoEnum.GrepAvisaDeBarras)]
        [InlineData("aguja 1", ModoLineas)]
        [InlineData("aguja 1", ModoContexto)]
        [InlineData("aguja 1", ModoContar)]
        [InlineData("aguja d", ModoLineas)]
        [InlineData("aguja d", ModoContexto)]
        [InlineData("aguja d", ModoContar)]
        public void ElAvisoDeUnaBarraQueSobraEnUnArchivoPedido_SaleUnaVez(string linea, string modo)
        {
            // Arrange
            Instalar("grep -E");
            Escribir("barras/pedido.log", linea);

            // Act
            string respuesta = BuscarOError("aguja \\d", "barras/pedido.log", modo);

            // Assert
            _ = respuesta.Split("stray \\ before d").Should().HaveCount(2, respuesta);
        }

        // Ese aviso no es un error, tampoco si además hay un archivo ilegible (el código es 2): los binarios se han buscado en todos los
        // demás, y no se dice que puedan faltar.
        [TheoryRequisito(RequisitoEnum.GrepAvisaDeBarras)]
        [InlineData(ModoLineas)]
        [InlineData(ModoContar)]
        public void ElAvisoDeUnaBarraQueSobraConUnArchivoIlegible_NoDiceQuePuedaHaberMasBinarios(string modo)
        {
            // Arrange
            Instalar("grep -E");
            Dictionary<string, byte[]> archivos = EscribirRaros("barras", "limpio.log", "pronto.log");
            Escribir("barras/cerrado.log", "aguja");
            File.SetUnixFileMode(Path.Combine(_datos, "barras", "cerrado.log"), UnixFileMode.None);

            // Act
            string respuesta = BuscarOError("a\\guja", "barras", modo);

            // Assert
            using (new AssertionScope())
            {
                ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, archivos);
                _ = respuesta.Should().Contain("stray \\ before g").And.Contain("barras/pronto.log").And.NotContain(PuedeHaberOtros);
            }
        }

        // La pasada única sobre el árbol con el grep de GNU, con las mismas exclusiones: la referencia de los resultados. Se lee hasta el
        // final aunque sobren líneas: si head cerrara antes, el código de grep dependería de cuál de los dos acaba primero.
        private static string UnaSolaPasada(string patron, string ruta, string? extension, int limite, int porArchivo, int contexto, bool isContar)
        {
            const string Exclusiones = "--exclude-dir={.git,node_modules,.venv,venv,__pycache__,dist,build,.next,.cache,bin,obj} --exclude={'*.min.js','*.min.css','*.map','*.lock','package-lock.json','pnpm-lock.yaml'}";
            string modo = isContar ? "-rcIHsZ" : contexto > 0 ? $"-rnIHsZ --no-group-separator -C {contexto} -m {porArchivo}" : $"-rnIHsZ -m {porArchivo}";
            string final = isContar
                ? "while IFS= read -r -d '' r && IFS= read -r n; do [ \"$n\" = 0 ] || printf '%s\\0%s\\n' \"$r\" \"$n\"; done"
                : $"{{ head -n {HerramientasSsh.TopeLineas(limite, contexto, isContar) + 1}; cat > /dev/null; }}";
            return $$"""
                printf '{{MarcasLecturaFalsas.MotorPrueba}}grep -P\n'
                LC_MESSAGES=C grep {{modo}} {{(extension is null ? string.Empty : $"--include='*.{extension}' ")}}{{Exclusiones}} -P -e '{{patron}}' -- {{ruta}}/ | {{final}}
                rc=${PIPESTATUS[0]}
                [ "$rc" -eq 141 ] && rc=0
                exit "$rc"
                """;
        }

        // Un árbol siempre igual, sin ningún NUL ni bytes no válidos, de 'archivos' archivos en unos sesenta directorios.
        private void CrearArbolGenerado(string raiz, int archivos)
        {
            string[] carpetas = ["", "src", "src/a b", "logs", "logs/2026-10-19", "node_modules/x", "dist", "ruta:con:puntos", "vendor.lock", "ñandú"];
            string[] nombres = ["app.log", "a:1:b.log", "salto\nde linea.log", "]corchete[.log", "$(id).log", "'comilla\".log", "*.log", "@", "barra\\.log", "mínimo.log", "x.min.js", "package-lock.json", "lee me.txt", "-guion.log"];
            uint estado = 20261222;
            uint Azar(uint tope)
            {
                estado = unchecked((estado * 1664525) + 1013904223);
                return (estado >> 8) % tope;
            }

            for (int i = 0; i < archivos; i++)
            {
                string directorio = Path.Combine(_datos, raiz, carpetas[Azar((uint)carpetas.Length)], $"d{Azar(6)}");
                _ = Directory.CreateDirectory(directorio);
                uint cada = Azar(4) == 0 ? 0 : 1 + Azar(12);
                StringBuilder texto = new();
                uint lineas = Azar(40);
                for (uint n = 0; n < lineas; n++)
                    _ = texto.Append(cada > 0 && Azar(cada + 1) == 0 ? $"aguja número {n} ñandú: {i}" : $"línea {n} sin nada, 100 €").Append(n + 1 < lineas || Azar(3) > 0 ? "\n" : string.Empty);
                File.WriteAllText(Path.Combine(directorio, Azar(3) == 0 ? nombres[Azar((uint)nombres.Length)] : i.ToString("D4", CultureInfo.InvariantCulture) + ".log"), texto.ToString());
            }

            string datos = Path.Combine(_datos, raiz);
            _ = File.CreateSymbolicLink(Path.Combine(datos, "enlace.log"), Path.Combine(datos, "src"));
            _ = File.CreateSymbolicLink(Path.Combine(datos, "roto.log"), "no_existe");
            File.Move(CrearFifo("tuberia"), Path.Combine(datos, "tuberia.log"));
            File.WriteAllText(Path.Combine(datos, "cerrado.log"), "aguja cerrada\n");
            File.SetUnixFileMode(Path.Combine(datos, "cerrado.log"), UnixFileMode.None);
        }
    }
}
