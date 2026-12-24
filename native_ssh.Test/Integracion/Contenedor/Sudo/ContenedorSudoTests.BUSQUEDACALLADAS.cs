using System.Diagnostics;
using System.IO.Compression;
using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Test.Utilidades;
using static NativeSsh.Test.Utilidades.LoQueCasa;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Lo que casa sale o se nombra, por ssh_search y con el grep de cada familia: 3.11 (Debian 13 y CentOS Stream 10), 3.6 (UBI 9), 3.4
    // (Ubuntu 20.04), 3.1 (Rocky 8) y 2.20 con bash 4.2 (CentOS 7); y con rg, en Debian. Cada uno se salta los binarios a su
    // manera. En un idioma UTF-8, el de casi cualquier servidor, que las imágenes no traen puesto: lo pone el ~/.bashrc.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "grep -P")]
        [InlineData(ContenedorSudo.CentOs, "grep -P")]
        [InlineData(ContenedorSudo.Ubi, "grep -P")]
        [InlineData(Ubuntu2004, "grep -P")]
        [InlineData(Rocky8, "grep -P")]
        [InlineData(CentOs7, "grep -P")]
        [InlineDataRequisito(RequisitoEnum.Rg, ContenedorSudo.Debian, "rg")]
        public async Task Buscar_LoQueCasaSaleOSeNombra(string distro, string motor)
        {
            // Arrange: los archivos que un motor calla y, aparte, unos con nombres que bash tomaría por otra cosa.
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string raros = $"{entorno.DirectorioUsuario}/raros";
            string nombres = $"{entorno.DirectorioUsuario}/nombres";
            Dictionary<string, byte[]> archivos = EscribirArchivos(entorno, raros, ArchivosRaros);
            Dictionary<string, byte[]> conNombreRaro = EscribirArchivos(entorno, nombres, new()
            {
                ["]corchete[.log"] = [.. "aguja uno\n"u8],
                ["$(id).log"] = [.. "aguja uno\n"u8],
                ["'comilla\".log"] = [.. "aguja uno\n"u8],
                ["*.log"] = [.. "aguja uno\n"u8],
                ["@"] = [.. "aguja uno\n"u8],
                ["barra\\.log"] = [.. "aguja uno\n"u8],
                ["]nul[.log"] = [.. "aguja uno\n\0\n"u8]
            });
            PonerEnElBashrc(entorno, $"export LANG={(distro == CentOs7 ? "en_US.UTF-8" : "C.UTF-8")}");
            if (motor == "rg")
                InstalarRg(entorno);
            try
            {
                using (new AssertionScope())
                    foreach (string modo in (string[])[ModoLineas, ModoContexto, ModoContar])
                        foreach (string patron in PatronesAguja)
                        {
                            // Act
                            string enRaros = await BuscarOErrorAsync(herramientas, entorno, patron, raros, modo);
                            string enNombres = await BuscarOErrorAsync(herramientas, entorno, patron, nombres, modo);

                            // Assert
                            ComprobarQueSaleOSeNombra(enRaros, patron, modo, archivos);
                            ComprobarQueSaleOSeNombra(enNombres, patron, modo, conNombreRaro);
                            _ = enRaros.Should().EndWith($"[motor: {motor}]").And.NotContain(PuedeHaberOtros).And.NotContain("Aviso");
                            _ = enNombres.Should().Contain("1 archivo casa con el patrón y pueden faltarle líneas: ").And.NotContain(PuedeHaberOtros).And.NotContain("Aviso");
                            foreach ((string ruta, byte[] datos) in archivos)
                                ComprobarQueSaleOSeNombra(await BuscarOErrorAsync(herramientas, entorno, patron, ruta, modo), patron, modo, new Dictionary<string, byte[]> { [ruta] = datos });
                        }
            }
            finally
            {
                RestaurarBashrc(entorno);
                if (motor == "rg")
                    _ = entorno.Servidor.RootConCodigo("rm -f /usr/local/bin/rg /opt/ns_rg/*; rmdir /opt/ns_rg");
            }
        }

        // Un /var/log/lastlog disperso, que aparenta 300 GiB de ceros, con cada proceso a 1 GiB de direcciones como mucho. El grep de
        // CentOS 7 guarda en memoria una línea tan larga aunque no lleve -a: ahí no se puede saber si casa, y se dice; los demás lo
        // nombran. Con todos, las líneas de los otros archivos salen, y la respuesta no espera más que el plazo de los nombres.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        [InlineData(Ubuntu2004)]
        [InlineData(Rocky8)]
        [InlineData(CentOs7)]
        public async Task Buscar_ConUnArchivoDisperso_SalenLasLineasYSeDiceLoQueNoSeSabe(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string directorio = $"{entorno.DirectorioUsuario}/logs";
            Dictionary<string, byte[]> archivos = EscribirArchivos(entorno, directorio, new() { ["limpio.log"] = ArchivosRaros["limpio.log"], ["primera.csv"] = ArchivosRaros["primera.csv"], ["pronto.log"] = ArchivosRaros["pronto.log"] });
            string disperso = $"{directorio}/lastlog";
            _ = entorno.Servidor.ComoUsuario("truncate -s 300G \"$1\" && printf '\\naguja en el disperso\\n' >> \"$1\"", disperso);
            PonerEnElBashrc(entorno, $"export LANG={(distro == CentOs7 ? "en_US.UTF-8" : "C.UTF-8")}; ulimit -v 1048576");
            try
            {
                using (new AssertionScope())
                    foreach (string modo in (string[])[ModoLineas, ModoContexto, ModoContar])
                    {
                        // Act
                        Stopwatch reloj = Stopwatch.StartNew();
                        string enDirectorio = await BuscarOErrorAsync(herramientas, entorno, "aguja", directorio, modo);
                        string pedido = await BuscarOErrorAsync(herramientas, entorno, "aguja", disperso, modo);

                        // Assert
                        _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), modo);
                        ComprobarQueSaleOSeNombra(enDirectorio, "aguja", modo, archivos);
                        _ = enDirectorio.Should().Contain(distro == CentOs7 ? PuedeHaberOtros : disperso);
                        _ = pedido.Should().NotContain("No se encontraron coincidencias").And.Contain(distro == CentOs7 ? "[No se pudo comprobar si el archivo casa: " : $"{disperso}: binary file matches\n");
                    }
            }
            finally
            {
                RestaurarBashrc(entorno);
            }
        }

        // CentOS 7 con un registro preasignado: su texto, una coincidencia y 300 MiB de ceros escritos. Su grep no ve un NUL tan lejos del
        // principio, y esa línea de ceros no cabe en el tope de memoria de la búsqueda. Del registro sale la coincidencia y se nombra; los
        // archivos que van con él salen enteros, y no se nombran.
        [TheoryContenedor]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        public async Task Buscar_CentOs7ConUnRegistroPreasignado_LosDemasSalenEnteros(string modo)
        {
            // Arrange: la mitad de los demás se crean antes y la otra mitad después, para que alguno vaya detrás.
            await using Entorno entorno = Preparar(CentOs7);
            HerramientasSsh herramientas = entorno.Herramientas();
            string directorio = $"{entorno.DirectorioUsuario}/preasignado";
            _ = entorno.Servidor.ComoUsuario("mkdir -p \"$1\" && for i in 1 2 3 4 5; do echo \"aguja $i\" > \"$1/$i.log\"; done && { yes 'sin nada' | head -c 102400; printf '\\naguja en el registro\\n'; head -c 300M /dev/zero; } > \"$1/registro.log\" && for i in 6 7 8 9; do echo \"aguja $i\" > \"$1/$i.log\"; done", directorio);

            // Act
            string respuesta = await BuscarOErrorAsync(herramientas, entorno, "aguja", directorio, modo);

            // Assert
            using (new AssertionScope())
            {
                for (int i = 1; i <= 9; i++)
                    _ = respuesta.Should().Contain($"{directorio}/{i}.log:1:aguja {i}\n");
                _ = respuesta.Should().Contain($"{directorio}/registro.log:11379:aguja en el registro\n").And.Contain("así que pueden faltar coincidencias: grep: memory exhausted]")
                    .And.Contain($"[1 archivo casa con el patrón y pueden faltarle líneas: {directorio}/registro.log.");
            }
        }

        // Con contexto, grep guarda además las líneas de delante: un volcado en una sola línea que le cabe al contar no le cabe al escribir. De
        // él sale la coincidencia y se nombra; los archivos que van con él salen enteros, y no se nombran.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Ubi)]
        [InlineData(Ubuntu2004)]
        [InlineData(CentOs7)]
        public async Task Buscar_ConContextoYUnaLineaMuyLarga_LosDemasSalenEnteros(string distro)
        {
            // Arrange: la mitad de los demás se crean antes y la otra mitad después, para que alguno vaya detrás.
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string directorio = $"{entorno.DirectorioUsuario}/volcados";
            _ = entorno.Servidor.ComoUsuario("mkdir -p \"$1\" && for i in 1 2 3 4 5; do echo \"aguja $i\" > \"$1/$i.log\"; done && { printf 'aguja en el volcado\\nnada\\n'; head -c 200M /dev/zero | tr '\\0' a; echo b; } > \"$1/volcado.json\" && for i in 6 7 8 9; do echo \"aguja $i\" > \"$1/$i.log\"; done", directorio);

            // Act
            string respuesta = await BuscarOErrorAsync(herramientas, entorno, "aguja", directorio, ModoContexto);

            // Assert
            using (new AssertionScope())
            {
                for (int i = 1; i <= 9; i++)
                    _ = respuesta.Should().Contain($"{directorio}/{i}.log:1:aguja {i}\n");
                _ = respuesta.Should().Contain($"{directorio}/volcado.json:1:aguja en el volcado\n").And.Contain("así que pueden faltar coincidencias: grep: memory exhausted]")
                    .And.Contain($"[1 archivo casa con el patrón y pueden faltarle líneas: {directorio}/volcado.json.");
            }
        }

        // El límite alcanzado con SIGPIPE ignorado en el servidor (un «trap '' PIPE» en el perfil): grep no muere cuando se cierra la salida, y
        // el de CentOS 7 no dice por qué no ha podido escribir. La búsqueda se para igual: ni avisa de un error ni nombra los archivos que
        // quedaban.
        [TheoryContenedor]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        public async Task Buscar_CentOs7ConSigpipeIgnorado_SeParaAlLlegarAlLimite(string modo)
        {
            // Arrange
            await using Entorno entorno = Preparar(CentOs7);
            HerramientasSsh herramientas = entorno.Herramientas();
            string directorio = $"{entorno.DirectorioUsuario}/muchos";
            _ = entorno.Servidor.ComoUsuario("mkdir -p \"$1\" && for i in $(seq 300); do echo aguja > \"$1/$i.log\"; done", directorio);
            PonerEnElBashrc(entorno, "trap '' PIPE");
            try
            {
                // Act
                string respuesta = await herramientas.BuscarAsync(entorno.Destino, "aguja", directorio, maxResultados: 3, contexto: modo == ModoContexto ? 1 : 0);

                // Assert
                _ = respuesta.Should().Contain("[Límite alcanzado: se muestran 3 coincidencias.").And.NotContain("Aviso").And.NotContain("pueden faltarle").And.EndWith("[motor: grep -P]");
            }
            finally
            {
                RestaurarBashrc(entorno);
            }
        }

        // Una cuenta que exporta LC_ALL vacía, que es como no tenerla: toda la búsqueda va en el idioma de LANG, y lo que casa sale.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(CentOs7)]
        public async Task Buscar_ConLcAllVaciaYExportada_VaEnElIdiomaDeLang(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string directorio = $"{entorno.DirectorioUsuario}/idioma";
            _ = EscribirArchivos(entorno, directorio, new()
            {
                ["a.log"] = [.. "Árbol uno\n"u8],
                ["b.log"] = [.. "árbol dos\n"u8],
                ["c.log"] = [.. "ÁRBOL tres\n"u8],
                ["d.log"] = [.. "arbol sin tilde\n"u8]
            });
            PonerEnElBashrc(entorno, $"export LANG={(distro == CentOs7 ? "en_US.UTF-8" : "C.UTF-8")} LC_ALL=");
            try
            {
                using (new AssertionScope())
                    foreach (string modo in (string[])[ModoLineas, ModoContexto, ModoContar])
                        foreach ((string patron, string casan) in ((string, string)[])[("(?i)árbol", "abc"), ("^.rbol", "abd")])
                        {
                            // Act
                            string respuesta = await BuscarOErrorAsync(herramientas, entorno, patron, directorio, modo);

                            // Assert
                            _ = casan.Where(nombre => !respuesta.Contains($"{directorio}/{nombre}.log:1", StringComparison.Ordinal)).Should().BeEmpty($"«{patron}», {modo}. Respuesta:\n{respuesta}");
                            _ = respuesta.Should().NotContain("pueden faltarle").And.EndWith("[motor: grep -P]");
                        }
            }
            finally
            {
                RestaurarBashrc(entorno);
            }
        }

        // Archivos con estos bytes, en un directorio nuevo del usuario (el contenido, comprimido, cabe en un argumento). Devuelve la ruta
        // de cada uno con sus bytes.
        private static Dictionary<string, byte[]> EscribirArchivos(Entorno entorno, string directorio, Dictionary<string, byte[]> archivos)
        {
            Dictionary<string, byte[]> rutas = [];
            foreach ((string nombre, byte[] datos) in archivos)
            {
                using MemoryStream comprimido = new();
                using (GZipStream gzip = new(comprimido, CompressionLevel.Optimal))
                    gzip.Write(datos);
                string ruta = $"{directorio}/{nombre}";
                _ = entorno.Servidor.ComoUsuario("mkdir -p \"$1\" && printf %s \"$3\" | base64 -d | gzip -dc > \"$2\"", directorio, ruta, Convert.ToBase64String(comprimido.ToArray()));
                rutas.Add(ruta, datos);
            }

            return rutas;
        }

        // Como root: guarda ~/.bashrc (lo devuelve RestaurarBashrc) y pone 'linea' al principio, delante de la comprobación de shell
        // interactivo que llevan los de Debian y Ubuntu.
        private static void PonerEnElBashrc(Entorno entorno, string linea)
        {
            GuardarBashrc(entorno);
            _ = entorno.Root("t=$(mktemp) && { printf '%s\\n' \"$2\"; cat \"$1\"; } > \"$t\" && cat \"$t\" > \"$1\" && rm -f \"$t\"", RutaBashrc(entorno), linea);
        }

        // El rg de esta máquina, con la biblioteca de PCRE con la que se compiló (con la de Debian escribe un aviso cada vez).
        private static void InstalarRg(Entorno entorno)
        {
            string contenedor = entorno.Servidor.Contenedor;
            _ = entorno.Root("mkdir -p /opt/ns_rg && printf '#!/bin/sh\\nLD_LIBRARY_PATH=/opt/ns_rg exec /opt/ns_rg/rg \"$@\"\\n' > /usr/local/bin/rg && chmod 755 /usr/local/bin/rg");
            string rg = ServidorContenedor.Ejecutar("sh", ["-c", "command -v rg"], TimeSpan.FromSeconds(10)).Salida.Trim();
            // '\tlibpcre2-8.so.0 => /usr/lib/libpcre2-8.so.0 (0x…)', si rg la lleva.
            string? pcre = ServidorContenedor.Ejecutar("ldd", [rg], TimeSpan.FromSeconds(10)).Salida.Split('\n').FirstOrDefault(linea => linea.Contains("libpcre2-8.so.0 => ", StringComparison.Ordinal));
            List<(string Origen, string Destino)> copias = [(rg, "rg")];
            if (pcre is not null)
                copias.Add((pcre.Split(' ')[2], "libpcre2-8.so.0"));
            foreach ((string origen, string destino) in copias)
            {
                (int codigo, _, string errores) = ServidorContenedor.Podman(["cp", File.ResolveLinkTarget(origen, returnFinalTarget: true)?.FullName ?? origen, $"{contenedor}:/opt/ns_rg/{destino}"], TimeSpan.FromMinutes(1));
                _ = codigo.Should().Be(0, errores);
            }

            _ = entorno.Root("chmod 755 /opt/ns_rg/*");
        }

        private static async Task<string> BuscarOErrorAsync(HerramientasSsh herramientas, Entorno entorno, string patron, string ruta, string modo)
        {
            try
            {
                return await herramientas.BuscarAsync(entorno.Destino, patron, ruta, maxResultados: 200, contexto: modo == ModoContexto ? 1 : 0, contar: modo == ModoContar);
            }
            catch (NativeSshException ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }
    }
}
