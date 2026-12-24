using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // El anuncio final del script de una escritura basta para decir qué pasó con el archivo. Un ssh_cancel o un plazo que vence
    // manda Ctrl+C, y con él el terminal tira lo que el servidor aún no había recogido: de lo anunciado pueden faltar todas las líneas
    // anteriores al final, que el script escribe después. Aquí corre el script de verdad con el bash de la máquina, por el
    // lanzador, y la respuesta se compone con lo que queda tras quitarlas: lo que dice del archivo tiene que ser lo que hay en él. Antes
    // decía que no se había modificado con el contenido nuevo ya puesto.
    [Trait("Categoria", "SoloLinux")]
    public sealed partial class AnuncioFinalEscrituraBashTests : IDisposable
    {
        private const string Viejo = "contenido viejo\n";
        private const string Nuevo = "contenido nuevo, más largo que el viejo\n";
        private const int CortesALaVez = 8;
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(60);
        private static readonly RutasShell Rutas = new("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", "500:5:bf:8a3b:3:1c:7f:15:4:0:1:0:11:13:1a:0:12:f:17:16:0:0:0");

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_final_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        // Cada camino del script: cómo deja el archivo la preparación (en bash, en su directorio), lo que dice la respuesta si se
        // interrumpe tocándolo y si llega hasta el final ({0}, el archivo; {1}, el temporal; {2}, la copia de seguridad), con qué
        // programas falsos corre (en el PATH, delante de los del sistema; todos con el mismo cuerpo) y si se sobrescribe.
        private sealed record Caso(string Preparar, string AMedias, string AlFinal, string Falsos = "", string Programa = "", bool IsSobrescribir = true, bool IsSubida = false, bool IsContar = false);

        private const string ConElViejo = "printf 'contenido viejo\\n' > f.txt";
        private const string EnlazadoConElViejo = ConElViejo + "; ln f.txt enlace";
        private const string Colocando = "Se interrumpió durante el renombrado atómico del contenido nuevo: '{0}' tiene su contenido anterior (o no existe, si era nuevo) o el nuevo completo, nunca una mezcla. Compruébalo con ssh_stat o ssh_read_file antes de repetirla.";
        private const string Colocado = "'{0}' ya tiene el contenido nuevo completo (renombrado atómico).";
        private const string Creando = "'{0}', que no existía, puede haber quedado creado con solo una parte del contenido nuevo. Compruébalo con ssh_stat o ssh_read_file antes de repetirla.";
        private const string Creado = "'{0}' ya se creó con el contenido nuevo completo.";
        private const string Escrito = "'{0}' ya tiene el contenido nuevo completo (escrito en el sitio).";
        private const string Restaurado = "Se restauró el contenido original de '{0}'.";
        private const string SinSetuid = " ATENCIÓN: el núcleo quitó al escribir el bit setuid y no se pudo devolver (chmod u+s, como propietario o con sudo=true).";
        private const string SinCapacidades = " ATENCIÓN: el núcleo borró al escribir las capacidades del archivo (security.capability) y no se pudieron devolver: hace falta sudo=true y setfattr o setcap. Para devolverlas, con privilegios: «setfattr -n security.capability -v 0x636170 <archivo>».";
        private const string SinBorrar = " No se pudieron borrar del servidor el temporal '{1}' y la copia de seguridad '{2}'.";
        private const string SinRestaurar = "'{0}' quedó a medio escribir y no se pudo restaurar: la copia de seguridad del original está en '{2}' y el contenido nuevo en '{1}' (no se han borrado; para recuperar el original, copia la primera sobre el archivo).";

        private static readonly Dictionary<string, Caso> PorNombre = new(StringComparer.Ordinal)
        {
            ["renombrado"] = new(ConElViejo, Colocando, Colocado),
            ["nuevo con overwrite"] = new(":", Colocando, Colocado),
            // El temporal acaba con un modo que no deja abrirlo a su dueño (0200).
            ["nuevo sin permiso de lectura"] = new("umask 0477", Colocando, Colocado),
            ["enlazado"] = new(":", Colocando, Colocado, IsSobrescribir: false),
            ["creado sin enlaces"] = new(":", Creando, Creado, "ln", "exit 1", IsSobrescribir: false),
            ["escrito en el sitio"] = new(EnlazadoConElViejo, Restaurado, Escrito),
            ["escrito sin devolver el setuid"] = new(EnlazadoConElViejo + "; chmod 4755 f.txt", Restaurado + SinSetuid, Escrito + SinSetuid, "chmod", "case \" $* \" in *' u+s '*) exit 0 ;; esac"),
            // getfattr da unas capacidades la primera vez, antes de escribir, y ninguna después.
            ["escrito sin devolver las capacidades"] = new(EnlazadoConElViejo, Restaurado + SinCapacidades, Escrito + SinCapacidades, "getfattr setfattr", "case \"${0##*/} $*\" in 'setfattr '*) exit 1 ;; *' security.capability '*) [ -e \"$0.dadas\" ] || printf cap; : > \"$0.dadas\"; exit 0 ;; esac"),
            ["escrito sin borrar los temporales"] = new(EnlazadoConElViejo, Restaurado + SinBorrar, Escrito + SinBorrar, "rm", "exit 1"),
            ["restaurado"] = new(EnlazadoConElViejo, Restaurado, Restaurado, "cat", "case \"$2\" in */.f.txt.tmp.*) printf 'a medias'; exit 1 ;; esac"),
            ["restaurado sin devolver el setuid"] = new(EnlazadoConElViejo + "; chmod 4755 f.txt", Restaurado + SinSetuid, Restaurado + SinSetuid, "cat chmod", "case \" $* \" in *' u+s '*) exit 0 ;; esac; case \"$2\" in */.f.txt.tmp.*) printf 'a medias'; exit 1 ;; esac"),
            ["sin restaurar"] = new(EnlazadoConElViejo, SinRestaurar, SinRestaurar, "cat", "case \"$2\" in */.f.txt.tmp.*|*/.f.txt.orig.*) printf 'a medias'; exit 1 ;; esac"),
        };

        public static TheoryData<string> Casos => [.. PorNombre.Keys];

        private sealed record Ejecucion(string Id, string Ruta, int Codigo, string Salida, string? Antes, string? Despues, string? Temporal, string? Copia, string Donde)
        {
            private string Marca => InformeEscritura.PrefijoMarca + Id + "__ ";

            // La última línea si es el anuncio final; vacío si el script no llegó a escribirlo.
            public string SoloElFinal => Salida.Split('\n').LastOrDefault(IsFinal) is { } final ? final + "\n" : string.Empty;

            private bool IsFinal(string linea) =>
                linea.StartsWith(Marca + "limpio", StringComparison.Ordinal) || linea.StartsWith(Marca + "restos", StringComparison.Ordinal) || linea.StartsWith(Marca + "conservados", StringComparison.Ordinal);

            public string? Fase(string salida) => InformeEscritura.Leer(salida, Id).Fase;

            // Lo que la respuesta dice del archivo con lo que llegó de la salida, sin su principio (el estado y el id de la petición) ni
            // lo que el script escribió por su cuenta.
            public string Respuesta(string salida) =>
                InformeEscritura.Leer(salida, Id).MensajeInterrupcion(Ruta, EstadoPeticionEnum.Cancelado, Id, null, isEjecutada: true).Split($"petición {Id}). ")[1].Split(" Salida del script")[0];
        }

        // Interrumpe el script antes de su orden número 'corte', contadas desde que comprueba lo que le llegó (a partir de ahí toca el
        // archivo): hace lo que la trampa de INT. 'limpiar' ignora las señales: dentro no se corta.
        private static string ConCorte(string script, int corte)
        {
            const string Desde = "anunciar verificacion \"$verificacion\"\n";
            string[] partes = script.Split(Desde);
            _ = partes.Should().HaveCount(2, "precondición: el script anuncia una vez la verificación, antes de colocar");
            return string.Create(CultureInfo.InvariantCulture, $"{partes[0]}{Desde}set -T; trap '[ \"$BASH_SUBSHELL\" -gt 0 ] || [[ \" ${{FUNCNAME[*]}} \" == *\" limpiar \"* ]] || [ \"$((++ns_orden))\" -ne {corte} ] || {{ trap - DEBUG; interrumpir 130; }}' DEBUG\n{partes[1]}");
        }

        // Con corte 0, el script corre entero y tal cual.
        private async Task<Ejecucion> EjecutarAsync(Caso caso, int corte)
        {
            string id = Guid.NewGuid().ToString("N");
            string trabajo = Path.Combine(_directorio, corte.ToString(CultureInfo.InvariantCulture));
            string bin = Directory.CreateDirectory(Path.Combine(trabajo, "bin")).FullName;
            string ruta = Path.Combine(trabajo, "f.txt");
            ScriptHerramienta entero = caso.IsSubida
                ? ScriptDeSubida(ruta, Path.Combine(trabajo, Subido), caso, id)
                : HerramientasSsh.ScriptEscritura($"'{ruta}'", Encoding.UTF8.GetBytes(Nuevo), isSudo: false, caso.IsSobrescribir, id, isContarSaltosPrevios: caso.IsContar);
            ScriptHerramienta herramienta = corte == 0 ? entero : new(ConCorte(entero.Script, corte), entero.Argumentos, entero.Datos, isSudo: false);
            string nonce = Guid.NewGuid().ToString("N");
            ArrayBufferWriter<byte> lineas = new();
            ConstructorComando.EscribirLineasHerramienta(nonce, herramienta, isSinSudo: false, lineas);
            // La misma sesión prepara el archivo y los programas falsos y lanza después el script, como al enviarlo SesionShell.
            string falsos = string.Concat(caso.Falsos.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(falso => $" && printf '%s\\n' '#!/bin/sh' '{caso.Programa.Replace("'", "'\\''")}' 'exec /usr/bin/{falso} \"$@\"' > bin/{falso} && chmod 755 bin/{falso}"));
            string comando = $"{{ {caso.Preparar}; }}{falsos} || exit 99\n"
                + ConstructorComando.InvocacionLanzador(Rutas, nonce, herramienta, new EntornoHerramienta($"{bin}:{EntornoHerramienta.PathPorDefecto}", trabajo))
                + "\nns_codigo=$?; chmod u+r f.txt 2>/dev/null; exit $ns_codigo";
            ProcessStartInfo inicio = new("bash", ["--norc", "--noprofile", "-c", comando])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = trabajo,
            };
            inicio.Environment["HOME"] = trabajo;

            using Process bash = Process.Start(inicio)!;
            Task<string> salida = bash.StandardOutput.ReadToEndAsync();
            Task<string> errores = bash.StandardError.ReadToEndAsync();
            await bash.StandardInput.WriteAsync(Encoding.UTF8.GetString(lineas.WrittenSpan));
            bash.StandardInput.Close();
            await bash.WaitForExitAsync().WaitAsync(Limite);
            _ = (await errores.WaitAsync(Limite)).Should().BeEmpty();
            _ = bash.ExitCode.Should().NotBe(99, "precondición: la preparación del caso");
            string? Queda(string patron) => Directory.GetFiles(trabajo, patron).SingleOrDefault();
            return new(id, ruta, bash.ExitCode, await salida.WaitAsync(Limite), caso.Preparar.Contains("f.txt") ? Viejo : null, File.Exists(ruta) ? File.ReadAllText(ruta) : null, Queda(".f.txt.tmp.*"), Queda(".f.txt.orig.*"), string.Create(CultureInfo.InvariantCulture, $"corte {corte}"));
        }

        // Las fases, en el orden en que un script puede pasar por ellas.
        private static readonly string?[] Fases = [null, "colocando", "colocado", "creando", "creado", "escribiendo", "escrito", "restaurando", "restaurado", "fallido"];

        // Lo que cada respuesta afirma del archivo. La que no afirma nada lleva su «compruébalo» o su «puede haber quedado».
        private static void ComprobarQueEsVerdad(string respuesta, Ejecucion e, string queLlego)
        {
            string porque = $"{e.Donde}, {queLlego}: «{respuesta}»; el script escribió:\n{e.Salida}".Replace("{", "{{").Replace("}", "}}");
            if (respuesta.Contains("No se llegó a modificar") || respuesta.Contains("Se restauró el contenido original"))
                _ = e.Despues.Should().Be(e.Antes, porque);
            else if (respuesta.Contains("ya tiene el contenido nuevo completo") || respuesta.Contains("ya se creó con el contenido nuevo completo"))
                _ = e.Despues.Should().Be(Nuevo, porque);
            else if (respuesta.Contains("tiene su contenido anterior (o no existe, si era nuevo) o el nuevo completo"))
                _ = new[] { e.Antes, Nuevo }.Should().Contain(e.Despues, porque);
            else if (respuesta.Contains("mientras se colocaba el contenido nuevo"))
            {
                // Uno que ya existía está entero; uno nuevo puede no existir o tener solo el principio.
                bool isVerdad = e.Antes is null ? Nuevo.StartsWith(e.Despues ?? string.Empty, StringComparison.Ordinal) : e.Despues == e.Antes || e.Despues == Nuevo;
                _ = isVerdad.Should().BeTrue(porque);
                _ = respuesta.Should().Contain("compruébalo con ssh_stat", porque);
            }
            else if (respuesta.Contains("no se pudo restaurar"))
            {
                _ = respuesta.Should().Contain($"está en '{e.Copia}' y el contenido nuevo en '{e.Temporal}'", porque);
                _ = File.ReadAllText(e.Copia!).Should().Be(e.Antes, porque);
                _ = File.ReadAllText(e.Temporal!).Should().Be(Nuevo, porque);
            }
            else if (!respuesta.Contains("puede haber quedado"))
                _ = respuesta.Should().MatchRegex("^No (consta ninguna modificación|se sabe en qué estado quedó) .*compruébalo con ssh_stat", porque);
        }

        // El script entero y un vaciado del terminal: se pierde desde el principio de cualquier línea, o desde su mitad (lo que llegó de
        // ella queda pegado a lo siguiente), hasta el principio de otra posterior o hasta donde acaba la salida. Si el final llega, la
        // respuesta es la de siempre, palabra por palabra; si no, lo que afirma es verdad, y si da el archivo por escrito dice también lo
        // que no se le devolvió. El final no lleva las rutas de lo que ya borró.
        [Theory]
        [MemberData(nameof(Casos))]
        public async Task Entero_ConCualquierVaciadoDelTerminal_LaRespuestaDiceLoQueHayEnElArchivo(string nombre)
        {
            // Arrange
            Caso caso = PorNombre[nombre];
            Ejecucion e = await EjecutarAsync(caso, corte: 0);
            string dice = string.Format(CultureInfo.InvariantCulture, caso.AlFinal, e.Ruta, e.Temporal, e.Copia);
            int[] lineas = [0, .. e.Salida.Select((c, i) => (c, i)).Where(x => x.c == '\n').Select(x => x.i + 1)];
            int[] cortes = [.. lineas, .. lineas.Zip(lineas.Skip(1), (inicio, fin) => (inicio + fin) / 2)];
            int final = e.Salida.Length - e.SoloElFinal.Length;
            _ = lineas.Should().HaveCountGreaterThan(4, "precondición: el script anunció su trabajo").And.Contain(final, "precondición: lo último es el final");

            // Act y Assert
            _ = e.SoloElFinal.Should().MatchRegex(@"__ (limpio \S+ \S+ - -|(restos|conservados) \S+ \S+ \S{4,} \S{4,}) \S+ \d+\n$");
            _ = e.Respuesta(e.Salida).Should().Be(dice, "con toda la salida");
            ComprobarQueEsVerdad(dice, e, "todo");
            foreach (int desde in cortes)
            {
                foreach (int hasta in lineas.Where(linea => linea >= desde && linea <= final))
                    _ = e.Respuesta(e.Salida[..desde] + e.Salida[hasta..]).Should().Be(dice, "el final llega y falta lo que va de {0} a {1}", desde, hasta);
                string sinFinal = e.Respuesta(e.Salida[..desde]);
                ComprobarQueEsVerdad(sinFinal, e, string.Create(CultureInfo.InvariantCulture, $"solo los {desde} primeros"));
                if (sinFinal.Contains("(escrito en el sitio)") || sinFinal.Contains("Se restauró el contenido original"))
                    _ = sinFinal.Should().StartWith(dice.Split(" No se pudieron borrar")[0], "sin el final");
            }
        }

        // El script cortado antes de su orden 1, 2, 3… hasta que ya no queda ninguna y acaba por su cuenta.
        private async Task<List<Ejecucion>> CortarEnCadaOrdenAsync(Caso caso)
        {
            List<Ejecucion> cortes = [];
            while (cortes.All(e => e.Codigo == 130))
                cortes.AddRange(await Task.WhenAll(Enumerable.Range(cortes.Count + 1, CortesALaVez).Select(n => EjecutarAsync(caso, n))));
            return cortes;
        }

        // Otro proceso sustituye el archivo nada más colocarlo, y el corte llega justo después: ya no es el que colocó el script, y el final no
        // lo da por puesto. (En los cortes siguientes el script ya ha visto acabar bien a su orden, y lo dice.)
        [Theory]
        [InlineData("mv", true)]
        [InlineData("ln", false)]
        public async Task SustituidoPorOtroNadaMasColocarlo_ElFinalNoLoDaPorPuesto(string programa, bool isSobrescribir)
        {
            // Act
            List<Ejecucion> cortes = await CortarEnCadaOrdenAsync(new(isSobrescribir ? ConElViejo : ":", string.Empty, string.Empty, programa,
                $"for d; do :; done; /usr/bin/{programa} \"$@\" || exit; printf 'de otro\\n' > \"$d.otro\"; exec /usr/bin/mv -f \"$d.otro\" \"$d\"", isSobrescribir));

            // Assert
            Ejecucion[] sustituidos = [.. cortes.Where(e => e.SoloElFinal.Length > 0 && e.Despues == "de otro\n" && e.Fase(e.Salida[..^e.SoloElFinal.Length]) == "colocando")];
            _ = sustituidos.Should().NotBeEmpty("precondición: se cortó con el archivo de otro ya en su sitio y sin anunciar nada");
            _ = sustituidos[0].Fase(sustituidos[0].SoloElFinal).Should().Be("colocando", "{0}: el script escribió:\n{1}", sustituidos[0].Donde, sustituidos[0].Salida);
        }

        // El error de una escritura que acabó una señal que no mandó native_ssh: con su código, cómo quedó el archivo. Decía solo «Fallo al
        // escribir (código 130)», también con el contenido nuevo ya puesto. Si la trampa tuvo que restaurar el original (o no pudo) y le dio
        // tiempo a decirlo, es el del script.
        private static void ComprobarElError(Ejecucion e)
        {
            if (e.Codigo != 130)
                return;

            string error = InformeEscritura.Leer(e.Salida, e.Id).MensajeError("Fallo.", e.Ruta, e.Codigo, e.Id);
            string conSuCodigo = $"La escritura en '{e.Ruta}' terminó con el código 130 (la señal 2) (petición {e.Id}). ";
            if (e.Fase(e.SoloElFinal) is "restaurado" or "fallido" && error.StartsWith("Error: ", StringComparison.Ordinal))
                _ = error.Should().MatchRegex($"^Error: (se interrumpió|falló) la escritura en el sitio de {Regex.Escape(e.Ruta)}(;| y no se pudo) ", e.Donde);
            else
            {
                _ = error.Should().StartWith(conSuCodigo, e.Donde);
                ComprobarQueEsVerdad(error[conSuCodigo.Length..].Split(" Salida del script")[0], e, "el error con su código");
            }
        }

        // El script interrumpido antes de cada una de sus órdenes. La fase tiene que estar guardada antes de la orden que toca el
        // archivo y no pasar a la siguiente hasta que esa orden acaba: con solo el final (o sin nada, si no llegó a escribirlo), la
        // respuesta dice la verdad, y la misma que con todo lo anterior. Una escritura en el sitio cortada entre apuntar que acabó
        // y anunciarlo decía, también con el final, que podía haber quedado a medio escribir. Y el final nunca se queda por detrás de
        // la última fase anunciada: como manda sobre ella, la respuesta diría menos de lo que el script ya había dicho. Tampoco deja la
        // duda de si se colocó cuando el corte llega con el archivo ya puesto y sin anunciar: con «tiene su contenido anterior o el nuevo»,
        // repetir un reemplazo que inserta una línea la insertaba dos veces.
        [Theory]
        [MemberData(nameof(Casos))]
        public async Task InterrumpidoAntesDeCadaOrden_ConSoloElFinal_LaRespuestaDiceLoQueHayEnElArchivo(string nombre)
        {
            // Act
            Caso caso = PorNombre[nombre];
            List<Ejecucion> cortes = await CortarEnCadaOrdenAsync(caso);

            // Assert
            foreach (Ejecucion e in cortes)
            {
                ComprobarQueEsVerdad(e.Respuesta(e.Salida), e, "todo");
                ComprobarQueEsVerdad(e.Respuesta(e.SoloElFinal), e, "solo el final");
                if (e.SoloElFinal.Length > 0)
                {
                    _ = e.Respuesta(e.Salida).Should().Be(e.Respuesta(e.SoloElFinal), "{0}: el final lo dice todo", e.Donde);
                    ComprobarElError(e);
                    _ = (e.Fase(e.SoloElFinal), e.Despues).Should().NotBe(("colocando", Nuevo), "{0}: el archivo ya está puesto; el script escribió:\n{1}", e.Donde, e.Salida);
                    _ = Array.IndexOf(Fases, e.Fase(e.SoloElFinal)).Should().BeGreaterThanOrEqualTo(Array.IndexOf(Fases, e.Fase(e.Salida[..^e.SoloElFinal.Length])), "{0}: el script escribió:\n{1}", e.Donde, e.Salida);
                }
            }

            string[] respuestas = [.. cortes.Select(e => e.Respuesta(e.SoloElFinal).Replace(e.Ruta, "{0}").Replace(e.Temporal ?? "\n", "{1}").Replace(e.Copia ?? "\n", "{2}"))];
            _ = respuestas.Should().Contain(r => r.StartsWith("No se llegó a modificar '{0}'.", StringComparison.Ordinal), "se cortó antes de tocar el archivo");
            _ = respuestas.Should().Contain(caso.AMedias, "se cortó tocándolo");
            _ = respuestas.Should().Contain(caso.AlFinal, "se cortó con el script ya terminado");
        }

        // Donde no se pueden crear enlaces duros, un archivo nuevo se crea copiando el contenido, y una copia que falla lo deja a medias.
        private static readonly Caso CopiaCortada = new(":", Creando, Creando, "ln cat", "case \"${0##*/} $#\" in 'ln '*) exit 1 ;; 'cat 0') /usr/bin/head -c 9; exit 1 ;; esac", IsSobrescribir: false);

        // El final tiene que llevar ya «creando» y no la fase anterior, con la que la respuesta diría que nunca queda una mezcla. El error de la
        // copia dice lo mismo: era solo el de cat, sin que quedaba un archivo a medias.
        [Fact]
        public async Task CreadoAMedias_ConSoloElFinal_LaRespuestaDiceQuePuedeEstarAMedias()
        {
            // Act
            Ejecucion e = await EjecutarAsync(CopiaCortada, corte: 0);

            // Assert
            _ = (e.Codigo, e.Despues).Should().Be((1, "contenido"), "precondición: la copia falló");
            _ = e.Respuesta(e.SoloElFinal).Should().Be(Creando.Replace("{0}", e.Ruta));
            _ = InformeEscritura.Leer(e.Salida, e.Id).MensajeError("Fallo.", e.Ruta, e.Codigo, e.Id).Should().Be($"La escritura en '{e.Ruta}' terminó con el código 1 (petición {e.Id}). {Creando.Replace("{0}", e.Ruta)}");
        }

        // Si la conexión cae mientras copia, puede no llegar ni el anuncio de que copia ni el final: lo último que consta es la fase
        // anterior, y la respuesta decía que nunca queda una mezcla.
        [Fact]
        public async Task CreadoAMedias_ConLoAnunciadoHastaColocar_LaRespuestaNoLoDaPorEntero()
        {
            // Arrange
            const string Hasta = "fase colocando\n";
            Ejecucion e = await EjecutarAsync(CopiaCortada, corte: 0);
            _ = e.Salida.Should().Contain(Hasta, "precondición");

            // Act
            string respuesta = e.Respuesta(e.Salida.Split(Hasta)[0] + Hasta);

            // Assert
            _ = (e.Codigo, e.Despues).Should().Be((1, "contenido"), "precondición: la copia falló");
            ComprobarQueEsVerdad(respuesta, e, "hasta que coloca");
        }

        // El script sigue restaurando el original cuando se compone la respuesta: aún no hay final. Lo que escribe desde la interrupción
        // hasta que empieza a restaurar (el cat falso lo marca en la salida) basta para decir dónde quedan la copia y el contenido nuevo
        // si no lo consigue, y qué pasa mientras con otra escritura sobre el mismo archivo. Antes, sin lo anterior, decía que la copia
        // quedaba en ''.
        [Fact]
        public async Task Restaurando_ConSoloLoEscritoDesdeLaInterrupcion_LaRespuestaEsLaMisma()
        {
            // Arrange
            const string Escribiendo = "fase escribiendo\n";
            Caso caso = PorNombre["restaurado"];
            Ejecucion e = await EjecutarAsync(caso with { Programa = caso.Programa + "; case \"$2\" in */.f.txt.orig.*) printf 'restaurando ya\\n' > \"/proc/$PPID/fd/1\" ;; esac" }, corte: 0);
            string hastaAhora = e.Salida.Split("restaurando ya\n")[0];
            _ = e.Salida.Should().Contain("restaurando ya\n", "precondición").And.Contain(Escribiendo, "precondición");

            // Act
            string conTodo = e.Respuesta(hastaAhora);
            string conLoUltimo = e.Respuesta(hastaAhora.Split(Escribiendo)[1]);

            // Assert
            _ = conTodo.Should().MatchRegex(@"la copia del original queda en '/\S+/\.f\.txt\.orig\.\w{6}' y el contenido nuevo en '/\S+/\.f\.txt\.tmp\.\w{6}' .* tiene tomado el candado del archivo", "precondición");
            _ = conLoUltimo.Should().Be(conTodo);
        }
    }
}
