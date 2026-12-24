using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;

namespace NativeSsh.Herramientas
{
    // Avisos de antipatrón de ssh_exec: el comando hace con bash lo que ya hace una herramienta especializada (buscar,
    // localizar, listar, leer, consultar metadatos, editar o escribir archivos). Sin falsos positivos: solo se avisa de lo
    // que con seguridad es ese uso; las tuberías (journalctl | tail, cmd | grep), tail -f, las redirecciones a /dev/null
    // y 2>&1, --help y las transformaciones en el servidor que no devuelven el contenido (sed -n 's/…/\1/p', que saca solo
    // los nombres de las variables de un .env sin sus valores) no avisan.
    // El comando se parte en segmentos (órdenes simples separadas por ;, &, &&, ||, |, |& y saltos de línea) fuera de
    // comillas, de $(…), de `…` y de los comentarios; el cuerpo de un heredoc no se analiza (no son órdenes). De cada
    // segmento se miran el programa (tras sudo, env, time, nice, nohup, command, exec, stdbuf, timeout, builtin, las
    // asignaciones y las palabras reservadas then, else, do, if, elif, while y until), sus argumentos y sus redirecciones, y
    // los separadores de alrededor: una lectura cuya salida va a otra orden (|) o a un archivo no devuelve el contenido al
    // cliente. Una palabra reservada solo lo es sin comillas ni '\' ('do' entre comillas es una orden) y los patrones de un case
    // (lo que va de 'in' o ';;' hasta ')') no son órdenes.
    // Un caso no tiene herramienta propia: 'nohup cmd &', que no protege a lo que se deja en segundo plano del Ctrl+C de otra orden.
    public sealed partial class HerramientasSsh
    {
        private const string AvisoGrepDisco = "Sugerencia de rendimiento: Has ejecutado 'grep' sobre el sistema de archivos vía ssh_exec. Utiliza la herramienta especializada 'ssh_search' para excluir automáticamente binarios (.pyc), directorios pesados (.venv, node_modules) y optimizar el consumo de contexto.";
        private const string AvisoFindDisco = "Sugerencia de rendimiento: Has ejecutado 'find' vía ssh_exec. Utiliza la herramienta especializada 'ssh_find' para localizar archivos por nombre/glob (y por tamaño con tamanoMin/tamanoMax, con el tamaño de cada uno y de mayor a menor) o 'ssh_list_dir' para explorar la topología de carpetas con poda automática.";
        private const string AvisoCdEncadenado = "Sugerencia de rendimiento: Has encadenado 'cd <ruta> &&' en ssh_exec. Utiliza 'ssh_set_cwd(destino, ruta)' para fijar el directorio de trabajo persistente de forma automática y operar con rutas relativas limpias o, para una sola orden, la opción de directorio del propio programa (git -C <dir>, make -C <dir>, tar -C <dir>, npm --prefix <dir>, docker compose --project-directory <dir>).";
        private static string AvisoBusquedaRg(string programa) => $"Sugerencia de rendimiento: Has ejecutado '{programa}' sobre el sistema de archivos vía ssh_exec. Utiliza la herramienta especializada 'ssh_search' (usa rg en el servidor si lo tiene) para excluir automáticamente binarios, directorios pesados (.git, node_modules, .venv) y acotar las coincidencias.";
        private static string AvisoLecturaArchivo(string programa) => $"Sugerencia de rendimiento: Has leído un archivo con '{programa}' vía ssh_exec. Utiliza la herramienta especializada 'ssh_read_file' (rangos con lineaInicio/lineaFin y las últimas N líneas con lineaInicio=-N): devuelve el contenido tal cual, sin pasar por el terminal, y avisa si no es UTF-8.";
        private static string AvisoListado(string programa) => $"Sugerencia de rendimiento: Has ejecutado '{programa}' vía ssh_exec. Utiliza la herramienta especializada 'ssh_list_dir' (con incluirArchivos=true sustituye a 'ls' y 'tree', con poda automática de dependencias), 'ssh_find' para localizar por nombre (en lugar de filtrar un listado con grep) y 'ssh_stat' para los metadatos (con 'rutas', de varias a la vez).";
        private static string AvisoRecuento(string programa) => $"Sugerencia de rendimiento: Has contado coincidencias con '{programa}' vía ssh_exec. Utiliza la herramienta especializada 'ssh_search' con contar=true: da las líneas que casan en cada archivo y el total, sin tope y con las mismas exclusiones (para agrupar, p. ej. por tipo de error, ssh_exec con sort | uniq -c, awk o python es lo correcto).";
        private static string AvisoLecturaSecretos(string archivo, bool isSeguro) => $"Sugerencia de seguridad: Has volcado vía ssh_exec el contenido de '{archivo}', un archivo con secretos: sus valores {(isSeguro ? "han llegado a la respuesta" : "pueden haber llegado a la respuesta (compruébalo en la salida)")}. Para nombres o recuentos, fíltralo en el servidor (p. ej. 'cut -d= -f1', 'grep -c' o 'grep -o' de los nombres) o usa ssh_search con contar=true; NUNCA ssh_read_file ni ssh_search sin contar sobre él.";
        private const string AvisoNohup = "Sugerencia de seguridad: Has dejado algo en segundo plano con 'nohup … &' vía ssh_exec. El Ctrl+C de ssh_cancel o de un plazo agotado, aunque sean de otro comando, también le llega y puede pararlo (a node lo para) sin que la respuesta lo diga. Lo que deba seguir vivo se lanza con 'setsid cmd > archivo.log 2>&1 < /dev/null &' (con sudo, 'sudo -n -b cmd > archivo.log 2>&1').";
        private const string AvisoMetadatos = "Sugerencia de rendimiento: Has ejecutado 'stat' vía ssh_exec. Utiliza la herramienta especializada 'ssh_stat', que devuelve tipo, tamaño, permisos, propietario, grupo y fecha en formato estructurado, igual en cualquier servidor e idioma.";
        private static string AvisoEdicionEnSitio(string orden) => $"Sugerencia de seguridad: Has editado un archivo en el sitio con '{orden}' vía ssh_exec. Utiliza la herramienta especializada 'ssh_replace_file_content' (varias ediciones en una llamada con 'ediciones', sudo=true para archivos de root): escribe de forma atómica o con copia de seguridad, con candado y comprobando que nadie cambió el archivo entretanto.";
        private static string AvisoEscrituraArchivo(string orden) => $"Sugerencia de seguridad: Has escrito un archivo con '{orden}' vía ssh_exec. Utiliza la herramienta especializada 'ssh_write_file' (contenido sin problemas de comillas ni de expansión de variables, escritura atómica con candado, append=true para anexar y sudo=true para archivos de root).";

        // Opción recursiva de grep en el texto de los argumentos: al principio o tras un espacio, '--recursive' o un grupo de
        // opciones cortas ('-r', '-rn', '-iR'), seguido del final o de algo que no es letra, cifra ni '_'. Es lo mismo que la
        // regex (?:^|\s)(?:--recursive|-[a-zA-Z]*[rR][a-zA-Z]*)\b, que es cuadrática ('-rrr…r_' de 25 000 caracteres tardaba
        // 12 s) y esto corre en cada respuesta: aquí cada carácter se mira una vez (las letras de un grupo no empiezan otro).
        internal static bool HasFlagRecursivoGrep(string texto)
        {
            int i = 0;
            while (i < texto.Length)
            {
                bool isInicio = texto[i] == '-' && (i == 0 || char.IsWhiteSpace(texto[i - 1]));
                if (!isInicio)
                {
                    i++;
                    continue;
                }

                if (texto.AsSpan(i).StartsWith("--recursive", StringComparison.Ordinal) && IsFinDePalabra(texto, i + "--recursive".Length))
                    return true;

                int j = i + 1;
                bool hasR = false;
                for (; j < texto.Length && char.IsAsciiLetter(texto[j]); j++)
                    hasR |= texto[j] is 'r' or 'R';
                if (hasR && IsFinDePalabra(texto, j))
                    return true;
                i = j;
            }

            return false;
        }

        // \b tras una letra: el final del texto o un carácter que no es de palabra para \b de .NET (letra, cifra decimal, marca
        // sin espacio, conector, y U+200C y U+200D).
        private static bool IsFinDePalabra(string texto, int posicion) => posicion >= texto.Length || !IsCaracterDePalabra(texto[posicion]);

        private static bool IsCaracterDePalabra(char c) =>
            char.IsLetter(c) || c is '\u200C' or '\u200D' || char.GetUnicodeCategory(c) is UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation or UnicodeCategory.NonSpacingMark;

        // Script de sed que solo imprime líneas por su número ('5p', '10,20p', '$p', '1~2p', '3,+4p'; varios con ';'): es una
        // lectura. Cualquier otro (s///, y///, direcciones con regex...) es una transformación y no avisa.
        [GeneratedRegex(@"^\s*(?:\d+|\$)(?:\s*[,~]\s*(?:\d+|\$|\+\d+|~\d+))?\s*p\s*$", RegexOptions.CultureInvariant)]
        private static partial Regex RegexImpresionPorLineas();

        internal static string? DetectarAvisoAntipatron(string comando)
        {
            if (string.IsNullOrWhiteSpace(comando))
                return null;

            using PooledListRef<string> avisos = new();
            OrdenSimple? anterior = null;
            ReadOnlySpan<OrdenSimple> ordenes = CollectionsMarshal.AsSpan(SepararOrdenes(comando));
            EnlazarBloques(ordenes);
            // Llaves abiertas, de dentro a fuera: true si son el cuerpo de un for o un select ('for i in 1 2; { …; }').
            using PooledListRef<bool> llaves = new();
            int profundidadBucles = 0;
            // Lista de la condición de un if, elif, while o until: desde la orden que la abre hasta 'then' o 'do' (punto 4 d
            // de la v2.5: 'until [ -f x ] && grep -q listo log; do' es la comprobación de una espera, no una búsqueda).
            bool isEnCondicion = false;
            for (int i = 0; i < ordenes.Length; i++)
            {
                OrdenSimple orden = ordenes[i];
                if (orden.Condicion is not null)
                    isEnCondicion = true;
                else if (orden.HasDo || orden.HasThen)
                    isEnCondicion = false;
                orden.IsEnCondicion = isEnCondicion && !orden.HasDo && !orden.HasThen;
                // Cuerpos de bucle (de 'do' a 'done'; until, while, for y select, y el de un for o un select entre llaves): lo
                // que va dentro (sleep entre comprobaciones) es el patrón bueno. Se cuenta por 'do' y no por la palabra del
                // bucle: un bucle anidado en la misma línea ('do until x; do …') suma igual.
                for (int k = 0; k < orden.LlavesAbiertas; k++)
                {
                    bool isCuerpoDeBucle = k == 0 && i > 0 && ordenes[i - 1] is { Programa: "for" or "select", IsProgramaCitado: false, HasDo: false };
                    llaves.Add(isCuerpoDeBucle);
                    if (isCuerpoDeBucle)
                        profundidadBucles++;
                }

                if (orden.HasDo)
                    profundidadBucles++;
                else if (orden.IsCierre && orden.Programa == "done" && profundidadBucles > 0)
                    profundidadBucles--;
                bool isEnBucle = profundidadBucles > 0;
                // Espera seguida de algo que se ejecuta después: ni un cierre (fi, esac, done) ni otra rama del mismo if o case.
                // En la condición de un while o un until, el sleep es el propio bucle.
                int siguiente = i + 1 < ordenes.Length ? ordenes[i + 1].Siguiente : -1;
                bool isEsperaEncadenada = !isEnBucle && siguiente >= 0 && orden.Condicion is not ("while" or "until") && orden.SeparadorSiguiente is ";" or ";;" or "&&" or "\n";

                // El productor de una tubería (echo … | tee) es el segmento anterior si este lee de él.
                OrdenSimple? productor = orden.IsTuberiaDeEntrada ? anterior : null;
                // Rama de respaldo (RC6 a): lo que sigue a '||', y lo que va en tubería detrás, solo se ejecuta si falló lo
                // anterior, y desde aquí no se sabe: el aviso se condiciona en vez de afirmar que se ejecutó. Un '&&' o un ';'
                // posterior ya no es de la rama ('a || b && cat x' ejecuta cat si a o b terminan bien).
                orden.IsRespaldo = orden.SeparadorPrevio == "||" || (orden.IsTuberiaDeEntrada && anterior?.IsRespaldo == true);
                (string[] detras, bool isFinAlLlm, OrdenSimple[] ordenesDetras) = ProgramasDetras(ordenes, i);
                // Los dos, si se dan: el de 'nohup … &' no tapa el de lo que hace la orden ('nohup cat .env &').
                ReadOnlySpan<string?> deLaOrden = [AvisoDeOrden(orden, productor, isEsperaEncadenada, isEnBucle, detras, isFinAlLlm, ordenesDetras), AvisoDeSegundoPlano(orden)];
                foreach (string? dado in deLaOrden)
                {
                    string? aviso = dado is not null && orden.IsRespaldo ? PrefijoRespaldo + dado : dado;
                    if (aviso is not null && !avisos.Span.Contains(aviso))
                        avisos.Add(aviso);
                }

                anterior = orden;

                for (int k = 0; k < orden.LlavesCerradas && llaves.Tamaño > 0; k++)
                {
                    if (llaves[llaves.Tamaño - 1] && profundidadBucles > 0)
                        profundidadBucles--;
                    llaves.RemoveAt(llaves.Tamaño - 1);
                }
            }

            if (avisos.Tamaño == 0)
                return null;

            // Mismo orden que antes de ampliarlos (grep, find, cd) y después los demás, en el orden en que aparecen.
            using PooledListRef<string> ordenados = new();
            ReadOnlySpan<string> primeros = [AvisoGrepDisco, AvisoFindDisco, AvisoCdEncadenado];
            foreach (string primero in primeros)
                if (avisos.Remove(primero))
                    ordenados.Add(primero);
            ordenados.AddRange(avisos.Span);
            return string.Join(" ", ordenados.Span);
        }

        private const string PrefijoRespaldo = "Solo si llegó a ejecutarse la rama de respaldo tras '||' (desde aquí no se sabe): ";

        // Une cada if con su fi y cada case con su esac, y calcula para cada orden la primera que se ejecuta a partir de ella
        // (Siguiente): se saltan los cierres (fi, esac, done) y las órdenes que solo son palabras reservadas, y una rama
        // distinta (else, elif, la cláusula siguiente de un case) salta tras el cierre de su bloque, porque tras terminar una
        // rama no se ejecuta otra. Dos pasadas lineales: los saltos ya calculados no se recorren otra vez.
        private static void EnlazarBloques(ReadOnlySpan<OrdenSimple> ordenes)
        {
            using PooledListRef<int> ifs = new();
            using PooledListRef<int> cases = new();
            for (int i = 0; i < ordenes.Length; i++)
            {
                OrdenSimple orden = ordenes[i];
                orden.IfAbierto = ifs.Tamaño > 0 ? ifs[ifs.Tamaño - 1] : -1;
                orden.CaseAbierto = cases.Tamaño > 0 ? cases[cases.Tamaño - 1] : -1;
                if (orden.Condicion == "if")
                    ifs.Add(i);
                else if (orden.Programa == "case" && !orden.IsProgramaCitado)
                    cases.Add(i);
                else if (orden.IsCierre && orden.Programa == "fi" && ifs.Tamaño > 0)
                {
                    ordenes[ifs[ifs.Tamaño - 1]].Cierre = i;
                    ifs.RemoveAt(ifs.Tamaño - 1);
                }
                else if (orden.IsCierre && orden.Programa == "esac" && cases.Tamaño > 0)
                {
                    ordenes[cases[cases.Tamaño - 1]].Cierre = i;
                    cases.RemoveAt(cases.Tamaño - 1);
                }
            }

            for (int i = ordenes.Length - 1; i >= 0; i--)
            {
                OrdenSimple orden = ordenes[i];
                int despues = i + 1 < ordenes.Length ? ordenes[i + 1].Siguiente : -1;
                int abierto = orden.IsRamaAlternativa ? orden.IfAbierto : orden.IsClausulaCase ? orden.CaseAbierto : -1;
                bool isOtraRama = orden.IsRamaAlternativa || orden.IsClausulaCase;
                // Sin el cierre de su bloque (bash no ejecutaría nada: error de sintaxis), no hay siguiente.
                int cierre = abierto >= 0 ? ordenes[abierto].Cierre : -1;
                orden.Siguiente = isOtraRama ? (cierre >= i && cierre + 1 < ordenes.Length ? ordenes[cierre + 1].Siguiente : -1)
                    : orden.IsCierre || orden.IsSoloPalabrasReservadas ? despues
                    : i;
            }
        }

        // Espera fija (sleep N; comprobación): a partir de 10 s. Por debajo están las pausas cortas tras reiniciar un servicio
        // (sleep 2 && systemctl status), que no merecen un bucle; 10 s es la mitad de la espera por defecto de ssh_exec (20 s).
        private const double UmbralEsperaFijaSegundos = 10;

        private const string AvisoEsperaFija = "Sugerencia de rendimiento: Has esperado un tiempo fijo con 'sleep' antes de otra orden vía ssh_exec. Para esperar a una condición, usa un bucle que la compruebe: 'until <condición>; do sleep 2; done' para esperar a que algo empiece a cumplirse (un puerto que escucha, un archivo que aparece) y 'while <condición>; do sleep 2; done' para esperar a que algo deje de estar activo (un proceso, un archivo de bloqueo), los dos dentro de timeout <s> bash -c '…' para que la espera tenga límite. Para una orden larga ya lanzada, usa 'ssh_output' en lugar de esperar con 'sleep'.";

        // 'nohup cmd &' sigue en el grupo de procesos del terminal, que es a quien llega el Ctrl+C (docs/herramientas.md, «Lo que dejas en segundo
        // plano…»).
        private static string? AvisoDeSegundoPlano(OrdenSimple orden) =>
            orden is { HasNohup: true, SeparadorSiguiente: "&", Programa: not (null or "setsid"), HasAyuda: false, Condicion: null, IsEnCondicion: false } ? AvisoNohup : null;

        // isEsperaEncadenada: la orden va fuera de un bucle y le sigue otra que se ejecuta después, con ';', ';;', '&&' o un
        // salto de línea. isEnBucle: va dentro del cuerpo de un bucle. La condición de un if, elif, while o until (toda su
        // lista, hasta 'then' o 'do') solo avisa de la espera ('if sleep 60; then uptime; fi' espera igual): 'if grep -q x f',
        // 'until [ -f x ] && grep -q listo log' o 'while read l' no son el antipatrón. detras: los programas que van después
        // en su tubería ('grep x log | sort | uniq -c').
        private static string? AvisoDeOrden(OrdenSimple orden, OrdenSimple? productor, bool isEsperaEncadenada, bool isEnBucle, string[] detras, bool isFinAlLlm, OrdenSimple[] ordenesDetras)
        {
            if (orden.Programa is null || orden.HasAyuda || ((orden.Condicion is not null || orden.IsEnCondicion) && orden.Programa != "sleep"))
                return null;

            // La salida llega al cliente: no va a otra orden ni a un archivo (2>&1, 2>/dev/null y >&2 no la desvían).
            bool isSalidaAlLlm = !orden.IsTuberiaDeSalida && orden.DestinoSalida is null;
            string programa = orden.Programa;
            // Un archivo con secretos entre los operandos (punto 4 a): leerlo entero manda sus valores a la respuesta; sacar
            // nombres o recuentos (en tubería, a un archivo, -c, -l, -L, -q u -o) es lo que mandan las instructions.
            // En grep, rg, ag y ack el patrón es un operando ('grep password auth.log' no lee un archivo de secretos): se miran
            // solo los archivos (ArchivosDeBusqueda).
            // También un glob que casa con un archivo de secretos ('cat .e*') y la entrada
            // redirigida desde él ('cat < .env', 'tr -d " " < .env').
            bool isBusqueda = programa is "grep" or "egrep" or "fgrep" or "rgrep" or "rg" or "ag" or "ack" or "ack-grep";
            string? secretos = Array.Find(isBusqueda ? ArchivosDeBusqueda(orden.Argumentos) : orden.Operandos, IsOperandoConSecretos)
                ?? (orden.EntradaDesde is { } entrada && IsOperandoConSecretos(entrada) ? entrada : null);
            // Con un archivo con secretos manda lo que llega al cliente al final de la tubería (líneas
            // con valores, nombres o recuentos), no si hay tubería (ContenidoDeSecretos).
            bool isLecturaDeSecretos = secretos is not null && !orden.HasDocumentoEnLinea && !(isBusqueda && HasFlagRecursivoGrep(orden.TextoArgumentos)) && IsLectorDeArchivo(programa);
            return isLecturaDeSecretos ? AvisoDeSecretos(orden, programa, secretos!, isSalidaAlLlm, isFinAlLlm, ordenesDetras) : programa switch
            {
                // Dentro de un bucle ('for d in a b; do cd $d && make; done') el directorio cambia en cada vuelta y ssh_set_cwd
                // no lo sustituye.
                "cd" => !isEnBucle && orden.SeparadorSiguiente == "&&" ? AvisoCdEncadenado : null,
                "find" => orden.IsTuberiaDeEntrada || !IsFindQueHaceSshFind(orden) ? null : AvisoFindDisco,
                "grep" or "egrep" or "fgrep" or "rgrep" => AvisoGrep(orden, programa, detras),
                "rg" or "ag" or "ack" or "ack-grep" => orden.IsTuberiaDeEntrada ? null : AvisoBusqueda(orden, programa, detras),
                "ls" or "tree" or "exa" or "eza" => isSalidaAlLlm || (isFinAlLlm && IsSoloFiltros(detras)) ? AvisoListado(programa) : null,
                "stat" => isSalidaAlLlm && orden.Operandos.Length > 0 ? AvisoMetadatos : null,
                "cat" => AvisoCat(orden, isSalidaAlLlm),
                "head" or "tail" => isSalidaAlLlm && IsLecturaHeadTail(orden) ? AvisoLecturaArchivo(programa) : null,
                "less" or "more" or "most" => orden.Operandos.Length > 0 ? AvisoLecturaArchivo(programa) : null,
                "sed" => AvisoSed(orden, isSalidaAlLlm),
                "perl" => IsEdicionEnSitio(orden.Argumentos, PerlOpcionesConValor) ? AvisoEdicionEnSitio("perl -i") : null,
                "tee" => IsEscrituraTee(orden, productor) ? AvisoEscrituraArchivo("tee") : null,
                "sleep" => isEsperaEncadenada && SegundosDeSleep(orden.Argumentos) >= UmbralEsperaFijaSegundos ? AvisoEsperaFija : null,
                _ => null
            };
        }

        // Los programas que siguen a la orden i en su tubería (vacío si su salida no va a otra orden) y si la salida de la
        // última llega al cliente (no la desvía a un archivo).
        private static (string[] Programas, bool IsFinAlLlm, OrdenSimple[] Ordenes) ProgramasDetras(ReadOnlySpan<OrdenSimple> ordenes, int i)
        {
            int fin = i;
            while (fin + 1 < ordenes.Length && ordenes[fin + 1].IsTuberiaDeEntrada)
                fin++;

            string[] programas = new string[fin - i];
            for (int j = i + 1; j <= fin; j++)
                programas[j - i - 1] = ordenes[j].Programa ?? string.Empty;
            return (programas, ordenes[fin].DestinoSalida is null, ordenes[(i + 1)..(fin + 1)].ToArray());
        }

        // Una orden que lee un archivo con secretos: avisa solo si al cliente le llegan líneas con
        // valores al final de la tubería (o sin tubería); sacar nombres o recuentos no avisa. sed -i, como siempre.
        // Con un grep -o cuyo patrón puede pasar del '=' (LineasQuiza), los valores pueden haber llegado o no: el aviso lo dice así.
        private static string? AvisoDeSecretos(OrdenSimple orden, string programa, string secretos, bool isSalidaAlLlm, bool isFinAlLlm, OrdenSimple[] detras)
        {
            if (programa == "sed" && IsEdicionEnSitio(orden.Argumentos, 'e', 'f', 'l'))
                return AvisoEdicionEnSitio("sed -i");
            if (programa is "head" or "tail" && !IsLecturaHeadTail(orden))
                return null;
            if (!(detras.Length == 0 ? isSalidaAlLlm : isFinAlLlm))
                return null;

            ContenidoEnum contenido = ContenidoTrasTuberia(ContenidoDeLectura(orden, programa), orden, detras);
            // Con nohup, lo que iría al terminal acaba en nohup.out: a la respuesta solo llega con guardarSalida.
            return contenido is ContenidoEnum.Lineas or ContenidoEnum.LineasQuiza ? AvisoLecturaSecretos(secretos, isSeguro: contenido == ContenidoEnum.Lineas && !orden.HasNohup) : null;
        }

        // Programas que sacan el contenido del archivo que leen, entero o filtrado (ContenidoDeLectura dice cómo).
        private static bool IsLectorDeArchivo(string programa) =>
            programa is "grep" or "egrep" or "fgrep" or "rg" or "ag" or "ack" or "ack-grep" or "cat" or "head" or "tail" or "less" or "more" or "most" or "cut" or "awk" or "gawk" or "mawk" or "sed"
                or "sort" or "uniq" or "tac" or "nl" or "strings" or "xxd" or "od" or "hexdump" or "base64" or "paste" or "column" or "tr" or "rev" or "fold";

        // Lo que lleva una salida que viene de un archivo con secretos: líneas enteras (con sus
        // valores), solo nombres, solo recuentos, o algo que el detector no sabe (una transformación que no conoce: no avisa).
        internal enum ContenidoEnum
        {
            Lineas,
            // Líneas que pueden llevar valores o no: lo que saca un grep -o con un patrón que puede pasar del '=' (heurística).
            LineasQuiza,
            Nombres,
            Recuento,
            Desconocido
        }

        // Lo que saca una orden que lee el archivo: grep -c/-l/-L/-q, recuentos; grep -o, nombres si el patrón no puede
        // pasar del '=' ('^[A-Z_]*') y líneas con valores si puede ('=.*', 'KEY.*'); cut y awk, nombres si solo sacan el
        // campo 1 con el separador '=', y awk, recuento si solo imprime cifras ('END{print NR}', 'length($2)'); sed, nombres
        // si su única orden quita '=.*' (sed 's/=.*//') y recuento con 'sed -n $='; lo demás, líneas.
        private static ContenidoEnum ContenidoDeLectura(OrdenSimple orden, string programa) => programa switch
        {
            "grep" or "egrep" or "fgrep" or "rg" or "ag" or "ack" or "ack-grep" => ContenidoDeGrep(orden.Argumentos),
            "cut" => ContenidoDeCut(orden.Argumentos),
            "awk" or "gawk" or "mawk" => ContenidoDeAwk(orden.Argumentos),
            "sed" => ContenidoDeSed(orden.Argumentos),
            _ => ContenidoEnum.Lineas
        };

        private static ContenidoEnum ContenidoDeGrep(string[] argumentos) =>
            Array.Exists(argumentos, static a => a is "--count" or "--files-with-matches" or "--files-without-match" or "--quiet" or "--silent"
                || (a.Length > 1 && a[0] == '-' && a[1] != '-' && (IsOpcionCortaEnGrupo(a, 'c') || IsOpcionCortaEnGrupo(a, 'l') || IsOpcionCortaEnGrupo(a, 'L') || IsOpcionCortaEnGrupo(a, 'q'))))
                ? ContenidoEnum.Recuento
                : Array.Exists(argumentos, static a => a == "--only-matching" || (a.Length > 1 && a[0] == '-' && a[1] != '-' && IsOpcionCortaEnGrupo(a, 'o')))
                    ? (PatronDeBusqueda(argumentos) is { } patron && (IsNombreConSuIgual(patron) || !IsPatronQuePasaDelIgual(patron)) ? ContenidoEnum.Nombres : ContenidoEnum.LineasQuiza)
                    : ContenidoEnum.Lineas;

        // Cómo cambia lo que llega al pasar por cada orden de detrás: grep -c/wc lo vuelven recuento; cut/awk del campo 1,
        // nombres; los filtros que dejan pasar líneas enteras (grep, sort, uniq, head, tail, cat…) no lo cambian; cualquier
        // otra orden, desconocido. Unos nombres o un recuento ya no vuelven a ser valores.
        // Tras 'grep -n', 'cut -d: -f1' saca solo los números de línea: un recuento.
        private static ContenidoEnum ContenidoTrasTuberia(ContenidoEnum contenido, OrdenSimple lectora, OrdenSimple[] detras)
        {
            OrdenSimple anterior = lectora;
            foreach (OrdenSimple orden in detras)
            {
                if (contenido is not (ContenidoEnum.Lineas or ContenidoEnum.LineasQuiza))
                    return contenido;

                bool isTrasNumeros = anterior.Programa is "grep" or "egrep" or "fgrep" && Array.Exists(anterior.Argumentos, static a => a == "--line-number" || (a.Length > 1 && a[0] == '-' && a[1] != '-' && IsOpcionCortaEnGrupo(a, 'n')));
                anterior = orden;
                ContenidoEnum siguiente = isTrasNumeros && orden.Programa == "cut" && IsCampoUnoConDosPuntos(orden.Argumentos) ? ContenidoEnum.Recuento : orden.Programa switch
                {
                    "grep" or "egrep" or "fgrep" => ContenidoDeGrep(orden.Argumentos),
                    "wc" => ContenidoEnum.Recuento,
                    "cut" => ContenidoDeCut(orden.Argumentos),
                    "awk" or "gawk" or "mawk" => ContenidoDeAwk(orden.Argumentos),
                    "sed" => ContenidoDeSed(orden.Argumentos),
                    "sort" or "uniq" or "head" or "tail" or "cat" or "column" or "less" or "more" or "tac" or "nl" or "tr" or "strings" or "xxd" or "od" or "hexdump" or "base64" or "paste" or "rev" or "fold" => ContenidoEnum.Lineas,
                    _ => ContenidoEnum.Desconocido
                };
                // Un filtro de líneas no vuelve seguro lo que era una suposición.
                contenido = siguiente == ContenidoEnum.Lineas && contenido == ContenidoEnum.LineasQuiza ? contenido : siguiente;
            }

            return contenido;
        }

        // El patrón de un grep o un rg: el valor de -e (o --regexp=) o, si no lo hay, el primer operando.
        private static string? PatronDeBusqueda(string[] argumentos)
        {
            for (int i = 0; i < argumentos.Length; i++)
            {
                if (argumentos[i] is "-e" or "--regexp" && i + 1 < argumentos.Length)
                    return argumentos[i + 1];
                if (argumentos[i].StartsWith("--regexp=", StringComparison.Ordinal))
                    return argumentos[i]["--regexp=".Length..];
            }

            foreach (string argumento in argumentos)
                if (!argumento.StartsWith('-'))
                    return argumento;
            return null;
        }

        // Un patrón de grep -o anclado ('^') cuyo único '=' es su último carácter y que antes solo
        // lleva caracteres de nombre (letras ASCII, dígitos, '_'), clases de corchetes con ellos (rangos y [:alpha:], [:alnum:],
        // [:upper:], [:lower:], [:digit:]; sin '^' de negación) y cuantificadores (*, +, ?, {n,m}) solo puede sacar «NOMBRE=»:
        // nada del valor. Sin el ancla, grep -o casa también dentro del valor ('a=b=c' da 'a=' y 'b=').
        internal static bool IsNombreConSuIgual(string patron)
        {
            if (patron.Length < 2 || patron[0] != '^' || patron[^1] != '=')
                return false;

            for (int i = 1; i < patron.Length - 1; i++)
            {
                char c = patron[i];
                if (char.IsAsciiLetterOrDigit(c) || c is '_' or '*' or '+' or '?')
                    continue;

                if (c == '{')
                {
                    int cierre = patron.IndexOf('}', i);
                    if (cierre < 0 || cierre >= patron.Length - 1)
                        return false;
                    foreach (char cuenta in patron.AsSpan(i + 1, cierre - i - 1))
                        if (!char.IsAsciiDigit(cuenta) && cuenta != ',')
                            return false;
                    i = cierre;
                    continue;
                }

                if (c != '[' || !TryClaseDeNombre(patron, i, out int fin))
                    return false;
                i = fin;
            }

            return true;
        }

        private static readonly string[] ClasesPosixDeNombre = ["[:alpha:]", "[:alnum:]", "[:upper:]", "[:lower:]", "[:digit:]"];

        // Una clase '[...]' que empieza en 'inicio' y solo admite caracteres de nombre: fin es su ']'.
        private static bool TryClaseDeNombre(string patron, int inicio, out int fin)
        {
            fin = -1;
            int i = inicio + 1;
            if (i < patron.Length && patron[i] == '^')
                return false;

            bool hasAlgo = false;
            while (i < patron.Length - 1)
            {
                char c = patron[i];
                if (c == ']' && hasAlgo)
                {
                    fin = i;
                    return true;
                }

                string? posix = c == '[' ? Array.Find(ClasesPosixDeNombre, p => patron.AsSpan(i).StartsWith(p, StringComparison.Ordinal)) : null;
                if (posix is not null)
                    i += posix.Length;
                else if (char.IsAsciiLetterOrDigit(c) || c is '_' || (c == '-' && hasAlgo))
                    i++;
                else
                    return false;
                hasAlgo = true;
            }

            return false;
        }

        // Un patrón de grep -o que puede casar más allá del '=' (y sacar el valor): lleva '=', un '.' sin escapar, '[^…]',
        // '\S' o '\W'. '^[A-Z_]*' no puede.
        private static bool IsPatronQuePasaDelIgual(string patron)
        {
            for (int i = 0; i < patron.Length; i++)
            {
                char c = patron[i];
                if (c == '\\')
                {
                    if (i + 1 < patron.Length && patron[i + 1] is 'S' or 'W')
                        return true;
                    i++;
                    continue;
                }

                if (c is '=' or '.' || (c == '[' && i + 1 < patron.Length && patron[i + 1] == '^'))
                    return true;
            }

            return false;
        }

        private static bool IsCampoUnoConDosPuntos(string[] argumentos) =>
            (Array.IndexOf(argumentos, "-d:") >= 0 || Array.IndexOf(argumentos, "--delimiter=:") >= 0 || (Array.IndexOf(argumentos, "-d") is int d && d >= 0 && d + 1 < argumentos.Length && argumentos[d + 1] == ":"))
            && (Array.IndexOf(argumentos, "-f1") >= 0 || Array.IndexOf(argumentos, "--fields=1") >= 0 || (Array.IndexOf(argumentos, "-f") is int f && f >= 0 && f + 1 < argumentos.Length && argumentos[f + 1] == "1"));

        // cut: nombres solo con el campo 1 y el separador '=' ('-d=', "-d '='", '--delimiter=='), sin --complement ni
        // -c/-b; con otro separador (el tabulador por defecto, ' ', ':') el campo 1 es la línea entera o lleva el valor.
        private static ContenidoEnum ContenidoDeCut(string[] argumentos)
        {
            string? separador = null;
            string? campos = null;
            bool isOtroCorte = false;
            for (int i = 0; i < argumentos.Length; i++)
            {
                string a = argumentos[i];
                if (a is "-d" or "--delimiter" or "-f" or "--fields" && i + 1 < argumentos.Length)
                    if (a is "-d" or "--delimiter")
                        separador = argumentos[++i];
                    else
                        campos = argumentos[++i];
                else if (a.StartsWith("--delimiter=", StringComparison.Ordinal))
                    separador = a["--delimiter=".Length..];
                else if (a.StartsWith("--fields=", StringComparison.Ordinal))
                    campos = a["--fields=".Length..];
                else if (a.StartsWith("-d", StringComparison.Ordinal) && a.Length > 2)
                    separador = a[2..];
                else if (a.StartsWith("-f", StringComparison.Ordinal) && a.Length > 2)
                    campos = a[2..];
                else if (a == "--complement" || a.StartsWith("-c", StringComparison.Ordinal) || a.StartsWith("-b", StringComparison.Ordinal) || a.StartsWith("--characters", StringComparison.Ordinal) || a.StartsWith("--bytes", StringComparison.Ordinal))
                    isOtroCorte = true;
            }

            return campos == "1" && separador == "=" && !isOtroCorte ? ContenidoEnum.Nombres : ContenidoEnum.Lineas;
        }

        // awk: el programa es el primer argumento que no es una opción (con -f, un archivo: no se sabe, líneas); el
        // separador, el de -F, '-v FS=…' o 'FS="="' en el programa. Recuento si imprime y todos sus campos van dentro de
        // length() (o no hay ninguno: 'END{print NR}'); nombres si todos son '$1' y el separador es '='; un 'print' a secas
        // (imprime $0) o un programa sin print (la acción por defecto imprime la línea), líneas.
        private static ContenidoEnum ContenidoDeAwk(string[] argumentos)
        {
            string? programa = null;
            string? separador = null;
            for (int i = 0; i < argumentos.Length; i++)
            {
                string a = argumentos[i];
                string? variable = null;
                if (a == "-f")
                    return ContenidoEnum.Lineas;
                if (a is "-F" or "-v" && i + 1 < argumentos.Length)
                    if (a == "-F")
                        separador = argumentos[++i];
                    else
                        variable = argumentos[++i];
                else if (a.StartsWith("-F", StringComparison.Ordinal))
                    separador = a[2..];
                else if (a.StartsWith("-v", StringComparison.Ordinal))
                    variable = a[2..];
                else if (!a.StartsWith('-'))
                {
                    programa = a;
                    break;
                }

                if (variable is not null && variable.StartsWith("FS=", StringComparison.Ordinal))
                    separador = variable[3..];
            }

            if (programa is null || !programa.Contains("print", StringComparison.Ordinal))
                return ContenidoEnum.Lineas;

            string sinBlancos = string.Concat(programa.Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries));
            if (sinBlancos.Contains("FS=\"=\"", StringComparison.Ordinal) || sinBlancos.Contains("FS='='", StringComparison.Ordinal))
                separador = "=";
            if (sinBlancos.Contains("print}", StringComparison.Ordinal) || sinBlancos.Contains("print;", StringComparison.Ordinal) || sinBlancos.EndsWith("print", StringComparison.Ordinal))
                return ContenidoEnum.Lineas;

            bool isTodoEnLength = true;
            bool isTodoCampoUno = true;
            for (int i = 0; i < programa.Length; i++)
            {
                if (programa[i] != '$')
                    continue;

                isTodoCampoUno &= i + 1 < programa.Length && programa[i + 1] == '1' && !(i + 2 < programa.Length && char.IsAsciiDigit(programa[i + 2]));
                isTodoEnLength &= programa.AsSpan(0, i).TrimEnd().EndsWith("length(", StringComparison.Ordinal);
            }

            return isTodoEnLength ? ContenidoEnum.Recuento
                : isTodoCampoUno && separador == "=" ? ContenidoEnum.Nombres
                : ContenidoEnum.Lineas;
        }

        // sed: recuento con 'sed -n $='; nombres si su única orden es una sustitución que quita '=.*' (sed 's/=.*//', sed -n
        // 's/^\([^=]*\)=.*/\1/p'); cualquier otra (sed -n '/X/p', sed 's/^/x/', -f), líneas.
        private static ContenidoEnum ContenidoDeSed(string[] argumentos)
        {
            bool isSilencioso = false;
            string? guion = null;
            string? primerOperando = null;
            int ordenes = 0;
            for (int i = 0; i < argumentos.Length; i++)
            {
                string a = argumentos[i];
                if (a is "-f" or "--file" || a.StartsWith("--file=", StringComparison.Ordinal))
                    return ContenidoEnum.Lineas;
                if (a is "-e" or "--expression" && i + 1 < argumentos.Length)
                {
                    guion = argumentos[++i];
                    ordenes++;
                }
                else if (a.StartsWith("--expression=", StringComparison.Ordinal))
                {
                    guion = a["--expression=".Length..];
                    ordenes++;
                }
                else if (a is "--quiet" or "--silent" || (a.Length > 1 && a[0] == '-' && a[1] != '-' && a.Contains('n', StringComparison.Ordinal)))
                    isSilencioso = true;
                else if (!a.StartsWith('-'))
                    primerOperando ??= a;
            }

            string? orden = ordenes == 0 ? primerOperando : ordenes == 1 ? guion : null;
            if (orden is null)
                return ContenidoEnum.Lineas;

            orden = orden.Trim();
            return isSilencioso && orden == "$=" ? ContenidoEnum.Recuento
                : IsSustitucionQueQuitaElValor(orden, isSilencioso) ? ContenidoEnum.Nombres
                : ContenidoEnum.Lineas;
        }

        // 's<d>patrón<d>reemplazo<d>banderas' con un patrón que acaba en '=.*' (o '=.*$') y un reemplazo vacío o '\1'; o,
        // con -n y la bandera p, un reemplazo fijo, sin referencias, de un patrón que abarca la línea entera ('^…' y '.*' al
        // final: 'sed -n "s/^API_KEY=..*/definida/p"' solo saca «definida»).
        private static bool IsSustitucionQueQuitaElValor(string orden, bool isSilencioso)
        {
            if (orden.Length < 4 || orden[0] != 's')
                return false;

            char separador = orden[1];
            string[] partes = new string[3];
            int parte = 0;
            System.Text.StringBuilder actual = new();
            for (int i = 2; i < orden.Length; i++)
            {
                char c = orden[i];
                if (c == '\\' && i + 1 < orden.Length && orden[i + 1] == separador)
                {
                    _ = actual.Append(separador);
                    i++;
                }
                else if (c == separador)
                {
                    if (parte == 2)
                        return false;
                    partes[parte++] = actual.ToString();
                    _ = actual.Clear();
                }
                else
                    _ = actual.Append(c);
            }

            if (parte != 2)
                return false;

            string patron = partes[0];
            string reemplazo = partes[1];
            string banderas = actual.ToString();
            bool isReemplazoFijo = isSilencioso && banderas.Contains('p', StringComparison.Ordinal) && patron.StartsWith('^') && (patron.EndsWith(".*", StringComparison.Ordinal) || patron.EndsWith(".*$", StringComparison.Ordinal)) && !reemplazo.Contains('&', StringComparison.Ordinal) && !reemplazo.Contains('\\', StringComparison.Ordinal);
            return banderas.Trim('g', 'p', 'I').Length == 0
                && (isReemplazoFijo || ((patron.EndsWith("=.*", StringComparison.Ordinal) || patron.EndsWith("=.*$", StringComparison.Ordinal)) && reemplazo is "" or "\\1"));
        }

        // Un operando que es (IsArchivoConSecretos) o puede ser (un glob que casa con uno: 'cat .e*', 'cat config/*.key') un
        // archivo con secretos. Un glob sin ningún carácter fijo ('*') no cuenta.
        internal static bool IsOperandoConSecretos(string ruta)
        {
            if (IsArchivoConSecretos(ruta))
                return true;

            string nombre = ruta.Contains('/', StringComparison.Ordinal) ? ruta[(ruta.LastIndexOf('/') + 1)..] : ruta;
            if (nombre.AsSpan().IndexOfAny("*?[") < 0 || nombre.AsSpan().IndexOfAnyExcept("*?[]") < 0)
                return false;

            string[] muestras = nombre.StartsWith('.')
                ? [".env", ".env.local", ".env.production", ".netrc", ".pgpass", ".my.cnf", ".npmrc", ".pypirc", ".git-credentials"]
                : ["app.env", "credentials", "credentials.json", "secrets.yml", "secret.txt", "passwords.txt", "server.key", "id_rsa", "id_ed25519", "id_ecdsa", "shadow"];
            foreach (string muestra in muestras)
                if (IsGlobQueCasa(nombre, muestra))
                    return true;
            return false;
        }

        // Glob de shell (*, ? y [..], con rangos y negación con ! o ^) contra un nombre.
        private static bool IsGlobQueCasa(ReadOnlySpan<char> glob, ReadOnlySpan<char> nombre)
        {
            while (!glob.IsEmpty)
            {
                char c = glob[0];
                if (c == '*')
                {
                    glob = glob[1..];
                    for (int k = 0; k <= nombre.Length; k++)
                        if (IsGlobQueCasa(glob, nombre[k..]))
                            return true;
                    return false;
                }

                if (nombre.IsEmpty)
                    return false;

                int cierre = c == '[' ? glob[1..].IndexOf(']') + 1 : 0;
                if (cierre > 0)
                {
                    ReadOnlySpan<char> conjunto = glob[1..cierre];
                    bool isNegado = conjunto.Length > 0 && conjunto[0] is '!' or '^';
                    if (isNegado)
                        conjunto = conjunto[1..];
                    bool isDentro = false;
                    for (int i = 0; i < conjunto.Length; i++)
                        isDentro |= i + 2 < conjunto.Length && conjunto[i + 1] == '-' ? nombre[0] >= conjunto[i] && nombre[0] <= conjunto[i += 2] : nombre[0] == conjunto[i];
                    if (isDentro == isNegado)
                        return false;
                    glob = glob[(cierre + 1)..];
                }
                else
                {
                    if (c != '?' && c != nombre[0])
                        return false;
                    glob = glob[1..];
                }

                nombre = nombre[1..];
            }

            return nombre.IsEmpty;
        }

        // Lo que agrupa o cuenta por categorías, que ssh_search no hace (punto 4 b): 'grep -o … log | sort | uniq -c', awk,
        // python… Ordenar también cuenta (ssh_search no ordena por contenido).
        private static bool IsAgregador(string programa) =>
            programa is "sort" or "uniq" or "awk" or "gawk" or "mawk" or "nawk" or "busybox" or "python" or "python3" or "perl" or "ruby" or "jq" or "datamash" or "bc";

        // Filtros de texto que dejan llegar al cliente lo que filtran ('ls -la /etc | grep conf' sigue siendo un listado,
        // punto 4 e). Con cualquier otro programa detrás (wc, xargs, while read…) la salida no llega como listado. La última
        // orden de la tubería no debe desviar su salida a un archivo (isFinAlLlm).
        private static bool IsSoloFiltros(string[] detras) =>
            detras.Length > 0 && Array.TrueForAll(detras, static p => p is "grep" or "egrep" or "fgrep" or "head" or "tail" or "sort" or "cut" or "column" or "cat" or "less" or "more");

        // grep (punto 4 a y b): sobre un archivo con secretos, solo avisa si vuelca sus líneas a la respuesta (sin -c, -l, -L, -q
        // ni -o, y sin tubería ni archivo detrás); contar (-c o '| wc -l') sugiere el recuento de ssh_search; agrupar detrás
        // ('| sort | uniq -c', awk) no avisa; el resto, como siempre: grep sobre archivos (o recursivo aunque lea de una tubería)
        // sugiere ssh_search.
        private static string? AvisoGrep(OrdenSimple orden, string programa, string[] detras)
        {
            bool isRecursivo = programa == "rgrep" || HasFlagRecursivoGrep(orden.TextoArgumentos);
            return orden.IsTuberiaDeEntrada && !isRecursivo ? null
                : IsRecuento(orden.Argumentos) ? AvisoRecuento($"{programa} -c")
                : Array.Exists(detras, IsAgregador) ? null
                : Array.Exists(detras, static p => p == "wc") ? AvisoRecuento($"{programa} | wc")
                : AvisoGrepDisco;
        }

        // rg, ag, ack: como grep (punto 4 a y b).
        private static string? AvisoBusqueda(OrdenSimple orden, string programa, string[] detras) =>
            IsRecuento(orden.Argumentos) ? AvisoRecuento($"{programa} -c")
            : Array.Exists(detras, IsAgregador) ? null
            : Array.Exists(detras, static p => p == "wc") ? AvisoRecuento($"{programa} | wc")
            : AvisoBusquedaRg(programa);

        // Los archivos (operandos) de un grep, rg, ag o ack: sin el patrón, que es el primer operando salvo si va en -e o -f
        // (o --regexp, --file), ni los valores de las opciones que llevan uno aparte (-e, -f, -m, -A, -B, -C, -g, -t, -T…).
        private static string[] ArchivosDeBusqueda(string[] argumentos)
        {
            using PooledListRef<string> posicionales = new();
            bool hasPatronEnOpcion = false;
            bool isFinDeOpciones = false;
            for (int i = 0; i < argumentos.Length; i++)
            {
                string argumento = argumentos[i];
                if (!isFinDeOpciones && argumento == "--")
                {
                    isFinDeOpciones = true;
                    continue;
                }

                if (isFinDeOpciones || !argumento.StartsWith('-') || argumento == "-")
                {
                    posicionales.Add(argumento);
                    continue;
                }

                hasPatronEnOpcion |= argumento is "-e" or "-f" or "--regexp" or "--file" || argumento.StartsWith("--regexp=", StringComparison.Ordinal) || argumento.StartsWith("--file=", StringComparison.Ordinal)
                    || (argumento.Length > 1 && argumento[1] != '-' && (IsOpcionCortaEnGrupo(argumento, 'e') || IsOpcionCortaEnGrupo(argumento, 'f')));
                // Una opción que lleva su valor aparte (el valor no es un archivo).
                bool isConValorAparte = argumento is "-e" or "-f" or "-m" or "-A" or "-B" or "-C" or "-d" or "-D" or "-g" or "-t" or "-T" or "-j"
                    or "--regexp" or "--file" or "--max-count" or "--context" or "--after-context" or "--before-context" or "--glob" or "--type" or "--type-not" or "--include" or "--exclude" or "--exclude-dir";
                if (isConValorAparte)
                    i++;
            }

            return hasPatronEnOpcion || posicionales.Tamaño == 0 ? posicionales.Span.ToArray() : posicionales.Span[1..].ToArray();
        }

        // -c o --count (también en un grupo de opciones cortas: '-rc', '-ci'); --count-matches de rg.
        private static bool IsRecuento(string[] argumentos) =>
            Array.Exists(argumentos, static a => a is "--count" or "--count-matches" || (a.Length > 1 && a[0] == '-' && a[1] != '-' && IsOpcionCortaEnGrupo(a, 'c')));

        // La letra en un grupo de opciones cortas, antes de una que lleva valor pegado (-e, -f, -m, -A, -B, -C, -d, -D).
        private static bool IsOpcionCortaEnGrupo(string argumento, char letra)
        {
            for (int i = 1; i < argumento.Length; i++)
            {
                char c = argumento[i];
                if (c == letra)
                    return true;
                if (c is 'e' or 'f' or 'm' or 'A' or 'B' or 'C' or 'd' or 'D' || !char.IsAsciiLetter(c))
                    return false;
            }

            return false;
        }

        // Archivos con secretos por su nombre (punto 4 a): .env y sus variantes, credenciales, contraseñas y claves privadas.
        internal static bool IsArchivoConSecretos(string ruta)
        {
            string nombre = (ruta.Contains('/', StringComparison.Ordinal) ? ruta[(ruta.LastIndexOf('/') + 1)..] : ruta).ToLowerInvariant();
            return nombre == ".env" || nombre.StartsWith(".env.", StringComparison.Ordinal) || nombre.StartsWith(".env_", StringComparison.Ordinal) || nombre.StartsWith(".env-", StringComparison.Ordinal) || nombre.EndsWith(".env", StringComparison.Ordinal)
                || nombre.Contains("secret", StringComparison.Ordinal) || nombre.Contains("credential", StringComparison.Ordinal) || nombre.Contains("password", StringComparison.Ordinal)
                || nombre is ".netrc" or ".pgpass" or ".my.cnf" or ".npmrc" or ".pypirc" or ".git-credentials" or "shadow" or "gshadow"
                || nombre.EndsWith(".key", StringComparison.Ordinal)
                || ((nombre.StartsWith("id_rsa", StringComparison.Ordinal) || nombre.StartsWith("id_ed25519", StringComparison.Ordinal) || nombre.StartsWith("id_ecdsa", StringComparison.Ordinal) || nombre.StartsWith("id_dsa", StringComparison.Ordinal)) && !nombre.EndsWith(".pub", StringComparison.Ordinal));
        }

        // RC6 (b): find solo avisa si lo que pide lo hace ssh_find: nombre (-name), tipo f o d, profundidad (-maxdepth,
        // -mindepth 1, que es la de ssh_find), sin salir del sistema de ficheros (-xdev, -mount), tamaño (-size, RC9),
        // imprimir y las opciones de enlaces (-L, -H, -P). Con cualquier otro predicado (fechas, dueño, permisos, -iname,
        // -path, -regex, -empty), acción (-exec, -delete, -printf, -ls) u operador (-o, -a, -not, !, paréntesis), no hay
        // herramienta que lo sustituya y no se avisa (el aviso disuadía de usar 'find -newer' o 'find -size' cuando no había alternativa).
        // Es la misma regla que dicen ssh_exec, ssh_find y las instrucciones ("find por ssh_exec solo para lo que ssh_find no
        // hace: …"); DescripcionesContratoTests comprueba que cada opción que nombran no avisa.
        // El tamaño solo con archivos: ssh_find rechaza tamanoMin y tamanoMax con tipo='dir', así que -size con -type d no avisa.
        private static bool IsFindQueHaceSshFind(OrdenSimple orden)
        {
            string[] argumentos = orden.Argumentos;
            bool hasTamano = false;
            bool hasTipoDirectorio = false;
            for (int i = 0; i < argumentos.Length; i++)
            {
                string argumento = argumentos[i];
                string? valor = i + 1 < argumentos.Length ? argumentos[i + 1] : null;
                bool isAdmitido = argumento switch
                {
                    "-L" or "-H" or "-P" or "-xdev" or "-mount" or "-print" or "-print0" => true,
                    "-name" or "-maxdepth" or "-size" => valor is not null,
                    "-type" => valor is "f" or "d",
                    "-mindepth" => valor is "1",
                    _ => !argumento.StartsWith('-') && argumento is not ("(" or ")" or "!" or ",")
                };
                if (!isAdmitido)
                    return false;

                hasTamano |= argumento == "-size";
                hasTipoDirectorio |= argumento == "-type" && valor == "d";
                if (argumento is "-name" or "-maxdepth" or "-size" or "-type" or "-mindepth")
                    i++;
            }

            return !(hasTamano && hasTipoDirectorio);
        }

        // Segundos que espera 'sleep' con estos argumentos: la suma de los que se entienden, como los lee sleep de GNU coreutils
        // (SegundosDeArgumento); el primer '--' es el fin de las opciones y otro '--' detrás es una duración que GNU rechaza
        // (sleep falla sin esperar): 0. Un argumento que no se entiende ($VAR, $((…)), NaN, 1m30s) no suma: sin ninguno, 0 y no
        // se avisa.
        private static double SegundosDeSleep(string[] argumentos)
        {
            double total = 0;
            bool isTrasFinDeOpciones = false;
            foreach (string argumento in argumentos)
            {
                bool isFinDeOpciones = argumento == "--";
                if (isFinDeOpciones && isTrasFinDeOpciones)
                    return 0;

                if (isFinDeOpciones)
                {
                    isTrasFinDeOpciones = true;
                    continue;
                }

                if (SegundosDeArgumento(argumento) is { } segundos)
                    total += segundos;
            }

            return total;
        }

        // Un argumento de sleep como lo lee GNU coreutils (un número de strtod y, como mucho, un sufijo s, m, h o d): decimal con
        // parte fraccionaria y exponente (60, 60., .5, 1e2), hexadecimal con parte fraccionaria y exponente binario (0x3c,
        // 0x3c.8, 0x1p6), con blancos y '+' delante (strtod los salta), o inf/infinity con cualquier combinación de
        // mayúsculas. null si no lo es (NaN, negativo, vacío, otro sufijo): sleep lo rechazaría.
        private static double? SegundosDeArgumento(ReadOnlySpan<char> texto)
        {
            texto = texto.TrimStart(" \t\n\v\f\r");
            if (texto.Length > 0 && texto[0] == '+')
                texto = texto[1..];
            int longitud = LongitudNumero(texto, out double valor);
            if (longitud == 0)
                return null;

            ReadOnlySpan<char> sufijo = texto[longitud..];
            double factor = sufijo.Length switch
            {
                0 => 1,
                1 => sufijo[0] switch { 's' => 1, 'm' => 60, 'h' => 3600, 'd' => 86400, _ => 0 },
                _ => 0
            };
            return factor > 0 ? valor * factor : null;
        }

        // Caracteres del número al principio de 'texto' (0 si no hay) y su valor.
        private static int LongitudNumero(ReadOnlySpan<char> texto, out double valor)
        {
            valor = double.PositiveInfinity;
            if (texto.StartsWith("infinity", StringComparison.OrdinalIgnoreCase))
                return "infinity".Length;
            if (texto.StartsWith("inf", StringComparison.OrdinalIgnoreCase))
                return "inf".Length;

            // 0x seguido de una cifra hexadecimal, o de un punto y una cifra ('0x.4'); si no, strtod lee solo el '0'.
            bool isHexadecimal = texto.Length > 2 && texto[0] == '0' && texto[1] is 'x' or 'X' && (char.IsAsciiHexDigit(texto[2]) || (texto[2] == '.' && texto.Length > 3 && char.IsAsciiHexDigit(texto[3])));
            if (isHexadecimal)
                return LongitudHexadecimal(texto, out valor);

            int i = 0;
            int digitos = 0;
            for (; i < texto.Length && char.IsAsciiDigit(texto[i]); i++)
                digitos++;
            if (i < texto.Length && texto[i] == '.')
                for (i++; i < texto.Length && char.IsAsciiDigit(texto[i]); i++)
                    digitos++;
            if (digitos == 0)
                return 0;

            // Exponente solo si lleva cifras ('1e' es 1 seguido de un sufijo que no vale).
            if (i < texto.Length && texto[i] is 'e' or 'E')
            {
                int j = i + 1;
                if (j < texto.Length && texto[j] is '+' or '-')
                    j++;
                if (j < texto.Length && char.IsAsciiDigit(texto[j]))
                {
                    for (; j < texto.Length && char.IsAsciiDigit(texto[j]); j++)
                    {
                    }

                    i = j;
                }
            }

            valor = double.Parse(texto[..i], NumberStyles.Float, CultureInfo.InvariantCulture);
            return i;
        }

        // Número hexadecimal de strtod que empieza en 'texto' (ya comprobado el '0x' y una cifra): cifras con un punto opcional
        // y un exponente binario opcional ('p' con signo opcional y cifras decimales; sin cifras, la 'p' queda de sufijo).
        private static int LongitudHexadecimal(ReadOnlySpan<char> texto, out double valor)
        {
            valor = 0;
            double escala = 1;
            bool isFraccion = false;
            int i = 2;
            for (; i < texto.Length; i++)
            {
                char c = texto[i];
                if (c == '.' && !isFraccion)
                {
                    isFraccion = true;
                    continue;
                }

                if (!char.IsAsciiHexDigit(c))
                    break;

                int cifra = char.IsAsciiDigit(c) ? c - '0' : (c | 0x20) - 'a' + 10;
                if (isFraccion)
                {
                    escala /= 16;
                    valor += cifra * escala;
                }
                else
                    valor = (valor * 16) + cifra;
            }

            if (i >= texto.Length || texto[i] is not ('p' or 'P'))
                return i;

            int j = i + 1;
            bool isNegativo = j < texto.Length && texto[j] == '-';
            if (j < texto.Length && texto[j] is '+' or '-')
                j++;
            if (j >= texto.Length || !char.IsAsciiDigit(texto[j]))
                return i;

            // Un exponente enorme da 0 o infinito igual: se acota para no desbordar el entero.
            int exponente = 0;
            for (; j < texto.Length && char.IsAsciiDigit(texto[j]); j++)
                exponente = Math.Min((exponente * 10) + (texto[j] - '0'), 100_000);
            valor = Math.ScaleB(valor, isNegativo ? -exponente : exponente);
            return j;
        }

        // cat: con heredoc o herestring y la salida a un archivo es una escritura (cat > f <<EOF); con archivos y la salida al
        // cliente, una lectura. 'cat -' (o sin archivos) lee la entrada estándar: nada.
        private static string? AvisoCat(OrdenSimple orden, bool isSalidaAlLlm)
        {
            if (orden.HasDocumentoEnLinea)
                return orden.DestinoSalida is { } destino && !IsDestinoEspecial(destino) ? AvisoEscrituraArchivo("cat > archivo <<") : null;

            bool hasArchivo = Array.Exists(orden.Operandos, static o => o != "-");
            return isSalidaAlLlm && hasArchivo ? AvisoLecturaArchivo("cat") : null;
        }

        // head/tail con algún archivo y sin seguirlo (-f, -F, también tras el número en la forma antigua '-100f', --follow,
        // --retry): -n y -c llevan un valor ('-n 20', '-n20').
        private static bool IsLecturaHeadTail(OrdenSimple orden)
        {
            bool hasArchivo = false;
            for (int i = 0; i < orden.Argumentos.Length; i++)
            {
                string argumento = orden.Argumentos[i];
                bool isOpcionCorta = argumento.Length > 1 && argumento[0] == '-' && argumento[1] != '-';
                if (argumento.StartsWith("--follow", StringComparison.Ordinal) || argumento == "--retry" || (isOpcionCorta && argumento.AsSpan(1).IndexOfAny('f', 'F') >= 0))
                    return false;

                if (argumento is "-n" or "-c" or "--lines" or "--bytes")
                    i++;
                else if (!argumento.StartsWith('-') || argumento == "-")
                    hasArchivo |= argumento != "-";
            }

            return hasArchivo;
        }

        // sed: -i (o --in-place) es una edición en el sitio; -n con un script que solo imprime líneas por su número y algún
        // archivo, con la salida al cliente, es una lectura. Cualquier otro script (s///…) es una transformación: nada.
        private static string? AvisoSed(OrdenSimple orden, bool isSalidaAlLlm)
        {
            if (IsEdicionEnSitio(orden.Argumentos, 'e', 'f', 'l') || Array.Exists(orden.Argumentos, static a => a.StartsWith("--in-place", StringComparison.Ordinal)))
                return AvisoEdicionEnSitio("sed -i");

            if (!isSalidaAlLlm)
                return null;

            bool isSilencioso = false;
            using PooledListRef<string> scripts = new();
            bool hasArchivos = false;
            for (int i = 0; i < orden.Argumentos.Length; i++)
            {
                string argumento = orden.Argumentos[i];
                if (argumento is "-n" or "--quiet" or "--silent")
                    isSilencioso = true;
                else if (argumento is "-e" or "--expression" && i + 1 < orden.Argumentos.Length)
                    scripts.Add(orden.Argumentos[++i]);
                else if (argumento is "-f" or "--file" or "-l" or "--line-length")
                    return null;
                else if (argumento.Length > 1 && argumento[0] == '-' && argumento[1] != '-')
                {
                    // Opciones cortas juntas (-nE): con -e o -f dentro, el resto es su valor; no se analiza.
                    if (argumento.AsSpan(1).IndexOfAny('e', 'f') >= 0)
                        return null;
                    isSilencioso |= argumento.Contains('n', StringComparison.Ordinal);
                }
                else if (!argumento.StartsWith('-'))
                    if (scripts.Tamaño == 0)
                        scripts.Add(argumento);
                    else
                        hasArchivos = true;
            }

            bool isSoloImpresionPorLineas = scripts.Tamaño > 0 && IsSoloImpresionPorLineas(scripts.Span);
            return isSilencioso && isSoloImpresionPorLineas && hasArchivos ? AvisoLecturaArchivo("sed -n") : null;
        }

        // Cada script de sed (con sus órdenes separadas por ';') solo imprime líneas por su número.
        private static bool IsSoloImpresionPorLineas(ReadOnlySpan<string> scripts)
        {
            foreach (string script in scripts)
                foreach (string parte in script.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    if (!RegexImpresionPorLineas().IsMatch(parte))
                        return false;

            return true;
        }

        // Opciones de perl con el valor pegado detrás: el código (-e, -E), un módulo (-M, -m: '-Mstrict' no es -i), un
        // directorio (-I, -x) o el patrón de -F.
        private static readonly char[] PerlOpcionesConValor = ['e', 'E', 'M', 'm', 'I', 'x', 'F'];

        // Opción -i en un grupo de opciones cortas (-i, -pi, -i.bak, -Ei): al llegar a una de 'conValor' (su valor va
        // detrás, p. ej. el código de perl -e) o a un carácter que no es una letra (el sufijo de -i.bak) se deja de mirar.
        private static bool IsEdicionEnSitio(string[] argumentos, params char[] conValor)
        {
            foreach (string argumento in argumentos)
            {
                if (argumento.Length < 2 || argumento[0] != '-' || argumento[1] == '-')
                    continue;

                for (int i = 1; i < argumento.Length; i++)
                {
                    char c = argumento[i];
                    if (c == 'i')
                        return true;
                    if (!char.IsAsciiLetter(c) || Array.IndexOf(conValor, c) >= 0)
                        break;
                }
            }

            return false;
        }

        // tee escribe en un archivo lo que le llega de echo, printf o cat (contenido fijo): es una escritura. Con otro
        // productor (npm run build | tee build.log) es un registro de la salida: nada. /dev/null, /dev/std*, /dev/fd/* y los
        // archivos de /proc, /sys y /dev no son archivos que ssh_write_file pueda o deba escribir.
        private static bool IsEscrituraTee(OrdenSimple orden, OrdenSimple? productor) =>
            productor?.Programa is "echo" or "printf" or "cat" && Array.Exists(orden.Operandos, static o => !IsDestinoEspecial(o));

        private static bool IsDestinoEspecial(string ruta) =>
            ruta.StartsWith("/dev/", StringComparison.Ordinal) || ruta.StartsWith("/proc/", StringComparison.Ordinal) || ruta.StartsWith("/sys/", StringComparison.Ordinal);

        // Una orden simple del comando: el programa (sin prefijos), sus argumentos sin las redirecciones, los operandos
        // (argumentos que no son opciones), adónde va su salida estándar si se redirige y los separadores de alrededor.
        private sealed class OrdenSimple
        {
            public string? Programa { get; set; }
            public string[] Argumentos { get; set; } = [];
            public string[] Operandos { get; set; } = [];
            public string TextoArgumentos { get; set; } = string.Empty;
            public string? DestinoSalida { get; set; }

            // De dónde lee su entrada estándar si se redirige ('cat < .env', '< .env cat').
            public string? EntradaDesde { get; set; }
            public bool HasDocumentoEnLinea { get; set; }
            public bool HasAyuda { get; set; }

            // Lleva 'nohup' entre sus prefijos, y no 'timeout': el de GNU saca a su orden del grupo del terminal (el de BusyBox, no).
            public bool HasNohup { get; set; }

            // Empieza por 'do': abre el cuerpo de un bucle (ver DetectarAvisoAntipatron).
            public bool HasDo { get; set; }

            // Empieza por 'then': abre el cuerpo de un if o un elif.
            public bool HasThen { get; set; }

            // Va en la lista de la condición de un if, elif, while o until, después de su primera orden ('until a && b; do').
            public bool IsEnCondicion { get; set; }

            // El programa se escribió con comillas o '\' ('fi' entre comillas es una orden, no el cierre del if).
            public bool IsProgramaCitado { get; set; }

            // Palabra reservada que gobierna el programa: if, elif, while o until (es su condición); null si no la hay.
            public string? Condicion { get; set; }

            // Empieza otra rama del if (else, elif) o, tras ';;', otra cláusula del case.
            public bool IsRamaAlternativa { get; set; }
            public bool IsClausulaCase { get; set; }

            // Solo palabras reservadas ('then', 'do' o 'else' en su línea): no ejecuta nada.
            public bool IsSoloPalabrasReservadas { get; set; }

            // Llaves '{' abiertas justo antes de la orden y '}' cerradas justo después.
            public int LlavesAbiertas { get; set; }
            public int LlavesCerradas { get; set; }

            // Calculados en EnlazarBloques: el if y el case que la contienen (-1 si ninguno), el índice de su fi o su esac si la
            // orden abre uno, y la primera orden que se ejecuta a partir de ella (-1 si ninguna).
            public int IfAbierto { get; set; } = -1;
            public int CaseAbierto { get; set; } = -1;
            public int Cierre { get; set; } = -1;
            public int Siguiente { get; set; } = -1;

            public bool IsCierre => !IsProgramaCitado && Programa is "fi" or "esac" or "done";

            // En una rama de respaldo ('a || cat log'): ver DetectarAvisoAntipatron.
            public bool IsRespaldo { get; set; }
            public string SeparadorPrevio { get; set; } = string.Empty;
            public string SeparadorSiguiente { get; set; } = string.Empty;
            public bool IsTuberiaDeEntrada => SeparadorPrevio is "|" or "|&";
            public bool IsTuberiaDeSalida => SeparadorSiguiente is "|" or "|&";
        }

        // Palabra de una orden: su valor sin comillas, si es un operador de redirección (>, >>, 2>, &>, >&, <, <<, <<-, <<<…) y
        // si llevaba comillas o '\' (entonces no es una palabra reservada).
        private readonly record struct Palabra(string Texto, bool IsRedireccion, bool IsCitada = false);

        // Palabras reservadas que abren una lista de órdenes: la orden es la que sigue.
        private static bool IsPalabraReservadaInicial(Palabra palabra) =>
            !palabra.IsCitada && !palabra.IsRedireccion && palabra.Texto is "then" or "else" or "do" or "if" or "elif" or "while" or "until" or "!";

        // 'case <palabra> in' al principio de la orden, tras las palabras reservadas iniciales (reservadasIniciales, que lleva
        // la cuenta SepararOrdenes): lo que sigue son patrones hasta ')'. En tiempo constante: se mira en cada palabra.
        private static bool IsCabeceraCase(ReadOnlySpan<Palabra> palabras, int reservadasIniciales) =>
            palabras.Length == reservadasIniciales + 3 && palabras[^1] is { Texto: "in", IsCitada: false } && palabras[^3] is { Texto: "case", IsCitada: false };

        // Analizador léxico mínimo de bash para los avisos: comillas simples y dobles, barra invertida, $(…) y `…` opacos
        // (su contenido no cuenta como órdenes), comentarios, continuación de línea, redirecciones y heredocs (su cuerpo se
        // salta hasta la línea del delimitador). No pretende ser bash: ante algo que no entiende, no avisa.
        // Las órdenes, las palabras y los heredocs pendientes van en List: las funciones locales CerrarPalabra y CerrarOrden
        // los capturan, y una lista rentada (ref struct) no se puede capturar.
        private static List<OrdenSimple> SepararOrdenes(string comando)
        {
            List<OrdenSimple> ordenes = [];
            List<Palabra> palabras = [];
            List<(string Delimitador, bool IsQuitarTabuladores)> heredocsPendientes = [];
            StringBuilder actual = new();
            bool hasPalabra = false;
            bool isCitada = false;
            bool isEsperandoDelimitador = false;
            bool isDelimitadorSinTabuladores = false;
            string separadorPrevio = string.Empty;
            // Patrones de un case: desde 'case x in' o desde ';;', ';&' o ';;&' hasta ')'. indicePatron: la primera palabra
            // del patrón en 'palabras' (las de antes son la cabecera 'case x in').
            bool isPatronCase = false;
            int indicePatron = 0;
            // La siguiente orden empieza otra cláusula del case que no se ejecuta (tras ';;', aunque haya saltos de línea en
            // medio).
            bool isClausulaCase = false;
            // Palabras reservadas seguidas al principio de la orden actual ('! if …'), para IsCabeceraCase.
            int reservadasIniciales = 0;
            int llavesPendientes = 0;
            int i = 0;
            int longitud = comando.Length;

            void CerrarPalabra()
            {
                if (!hasPalabra)
                    return;

                string texto = actual.ToString();
                if (isEsperandoDelimitador)
                {
                    heredocsPendientes.Add((texto, isDelimitadorSinTabuladores));
                    isEsperandoDelimitador = false;
                }

                // 'esac' donde iría un patrón cierra el case.
                if (isPatronCase && !isCitada && texto == "esac" && palabras.Count == indicePatron)
                    isPatronCase = false;
                Palabra palabra = new(texto, false, isCitada);
                if (palabras.Count == reservadasIniciales && IsPalabraReservadaInicial(palabra))
                    reservadasIniciales++;
                palabras.Add(palabra);
                if (IsCabeceraCase(CollectionsMarshal.AsSpan(palabras), reservadasIniciales))
                {
                    isPatronCase = true;
                    indicePatron = palabras.Count;
                }

                _ = actual.Clear();
                hasPalabra = false;
                isCitada = false;
            }

            void CerrarOrden(string separador)
            {
                CerrarPalabra();
                if (palabras.Count > 0)
                {
                    OrdenSimple orden = ConstruirOrden(CollectionsMarshal.AsSpan(palabras), separadorPrevio, separador);
                    orden.IsClausulaCase = isClausulaCase;
                    orden.LlavesAbiertas = llavesPendientes;
                    ordenes.Add(orden);
                    isClausulaCase = false;
                    llavesPendientes = 0;
                }

                palabras.Clear();
                reservadasIniciales = 0;
                indicePatron = 0;
                separadorPrevio = separador;
            }

            while (i < longitud)
            {
                char c = comando[i];
                char siguiente = i + 1 < longitud ? comando[i + 1] : '\0';

                if (c == '\\')
                {
                    // Continuación de línea: bash la quita sin más (junta la palabra: 'sle\⏎ep' es sleep); si no, el carácter
                    // escapado es literal.
                    if (siguiente == '\n')
                    {
                        i += 2;
                        continue;
                    }

                    if (i + 1 < longitud)
                        _ = actual.Append(siguiente);
                    hasPalabra = true;
                    isCitada = true;
                    i += 2;
                    continue;
                }

                if (c == '\'')
                {
                    int cierre = comando.IndexOf('\'', i + 1);
                    int fin = cierre < 0 ? longitud : cierre;
                    _ = actual.Append(comando, i + 1, fin - i - 1);
                    hasPalabra = true;
                    isCitada = true;
                    i = fin + 1;
                    continue;
                }

                if (c == '$' && siguiente == '\'')
                {
                    // $'…' (comillas de ANSI C): los escapes se decodifican como en bash (AnadirEscapeAnsi), también una
                    // comilla simple escapada.
                    i += 2;
                    while (i < longitud && comando[i] != '\'')
                    {
                        if (comando[i] == '\\')
                        {
                            i = AnadirEscapeAnsi(comando, i, actual);
                            continue;
                        }

                        _ = actual.Append(comando[i]);
                        i++;
                    }

                    hasPalabra = true;
                    isCitada = true;
                    i++;
                    continue;
                }

                if (c == '"')
                {
                    // Dentro de comillas dobles, $(…) y `…` siguen siendo sustituciones con sus propias comillas dentro.
                    i++;
                    while (i < longitud && comando[i] != '"')
                    {
                        bool isSustitucion = (comando[i] == '$' && i + 1 < longitud && comando[i + 1] == '(') || comando[i] == '`';
                        if (isSustitucion)
                        {
                            i = SaltarSustitucion(comando, i);
                            _ = actual.Append('$');
                            continue;
                        }

                        if (comando[i] == '\\' && i + 1 < longitud)
                            i++;
                        _ = actual.Append(comando[i]);
                        i++;
                    }

                    hasPalabra = true;
                    isCitada = true;
                    i++;
                    continue;
                }

                if ((c is '$' or '<' or '>' && siguiente == '(') || c == '`')
                {
                    // Sustitución de órdenes: forma parte de la palabra, sin analizar su contenido.
                    // <(…) y >(…) (sustitución de procesos) también: su contenido no son órdenes de este comando, y la
                    // palabra es la salida o la entrada de otra orden, no un archivo (ConstruirOrden la descarta).
                    i = SaltarSustitucion(comando, i);
                    _ = actual.Append(c is '<' or '>' ? MarcaSustitucionProcesos : "$");
                    hasPalabra = true;
                    continue;
                }

                if (c == '#' && !hasPalabra)
                {
                    while (i < longitud && comando[i] != '\n')
                        i++;
                    continue;
                }

                if (c is ' ' or '\t')
                {
                    CerrarPalabra();
                    i++;
                    continue;
                }

                if (c is '\n' or '\r')
                {
                    CerrarOrden("\n");
                    i += c == '\r' && siguiente == '\n' ? 2 : 1;
                    if (heredocsPendientes.Count > 0)
                    {
                        i = SaltarCuerpos(comando, i, CollectionsMarshal.AsSpan(heredocsPendientes));
                        heredocsPendientes.Clear();
                    }

                    continue;
                }

                if (c == '&' && siguiente == '&')
                {
                    CerrarOrden("&&");
                    i += 2;
                    continue;
                }

                // En un patrón de case, '|' separa alternativas y ')' lo termina: el patrón no es una orden y se descarta; un '('
                // al principio del patrón es opcional.
                if (isPatronCase && c == '|' && siguiente != '|')
                {
                    CerrarPalabra();
                    i++;
                    continue;
                }

                if (isPatronCase && c == ')')
                {
                    CerrarPalabra();
                    int inicioPatron = Math.Min(indicePatron, palabras.Count);
                    palabras.RemoveRange(inicioPatron, palabras.Count - inicioPatron);
                    reservadasIniciales = Math.Min(reservadasIniciales, palabras.Count);
                    isPatronCase = false;
                    if (palabras.Count > 0)
                        CerrarOrden(";");
                    i++;
                    continue;
                }

                if (isPatronCase && c == '(' && !hasPalabra && palabras.Count == indicePatron)
                {
                    i++;
                    continue;
                }

                if (c == '|')
                {
                    string separador = siguiente == '|' ? "||" : siguiente == '&' ? "|&" : "|";
                    CerrarOrden(separador);
                    i += separador.Length;
                    continue;
                }

                if (c == ';')
                {
                    // ';;' termina una cláusula de case (lo siguiente es otro patrón y después otra cláusula o esac, que no se
                    // ejecuta); ';&' sigue en el cuerpo de la cláusula siguiente, y ';;&' prueba los patrones siguientes, así
                    // que la cláusula siguiente puede ejecutarse: las dos cuentan como ';'. Un '&>' detrás de ';' es una
                    // redirección, no ';&'.
                    bool isDoble = siguiente == ';';
                    int largo = isDoble ? 2 : 1;
                    bool isConAmpersand = i + largo < longitud && comando[i + largo] == '&' && (i + largo + 1 >= longitud || comando[i + largo + 1] != '>');
                    CerrarOrden(isDoble ? ";;" : ";");
                    if (isDoble || isConAmpersand)
                    {
                        isPatronCase = true;
                        indicePatron = 0;
                    }

                    isClausulaCase |= isDoble && !isConAmpersand;
                    i += largo + (isConAmpersand ? 1 : 0);
                    continue;
                }

                if (c is '>' or '<' || (c == '&' && siguiente == '>'))
                {
                    // Un número justo delante es el descriptor (2>): forma parte del operador.
                    string descriptor = hasPalabra && IsSoloDigitos(actual) ? actual.ToString() : string.Empty;
                    if (descriptor.Length > 0)
                    {
                        _ = actual.Clear();
                        hasPalabra = false;
                        isCitada = false;
                    }
                    else
                        CerrarPalabra();

                    int inicio = i;
                    if (c == '&')
                        i++;
                    char operador = comando[i];
                    i++;
                    while (i < longitud && (comando[i] == operador || comando[i] is '&' or '|' or '-') && i - inicio < 3)
                        i++;
                    string operadorTexto = comando[inicio..i];
                    palabras.Add(new Palabra(descriptor + operadorTexto, true));
                    if (operadorTexto is "<<" or "<<-")
                    {
                        isEsperandoDelimitador = true;
                        isDelimitadorSinTabuladores = operadorTexto == "<<-";
                    }

                    continue;
                }

                if (c == '&')
                {
                    CerrarOrden("&");
                    i++;
                    continue;
                }

                bool isFinDePalabra = siguiente is '\0' or ' ' or '\t' or '\n' or '\r' or ';' or '&' or '|' or ')';
                // ')' cierra aunque vaya pegado a una palabra ('(sleep 60)', 'done)', 'a)' de case), como en bash.
                bool isAgrupacion = c == ')' || (!hasPalabra && (c == '(' || (c == '{' && siguiente is ' ' or '\t' or '\n') || (c == '}' && isFinDePalabra)));
                if (isAgrupacion)
                {
                    // Agrupación: separa órdenes como un ';' sin cambiar el separador previo de la primera. Las llaves se
                    // apuntan en la orden siguiente ('{') o en la anterior ('}') para saber si son el cuerpo de un for.
                    CerrarPalabra();
                    if (palabras.Count > 0)
                        CerrarOrden(";");
                    if (c == '{')
                        llavesPendientes++;
                    else if (c == '}' && llavesPendientes > 0)
                        llavesPendientes--;
                    else if (c == '}' && ordenes.Count > 0)
                        ordenes[^1].LlavesCerradas++;
                    i++;
                    continue;
                }

                _ = actual.Append(c);
                hasPalabra = true;
                i++;
            }

            CerrarOrden(string.Empty);
            return ordenes;
        }

        // Escape de $'…' que empieza en 'inicio' (la barra), como lo decodifica bash: \a \b \e \E \f \n \r \t \v \\ \' \" \?,
        // octal \nnn (de 1 a 3 cifras) y hexadecimal \xHH (1 o 2 cifras). Los demás (\u, \U, \c…) quedan tal cual, con la
        // barra (una duración con ellos no es válida para sleep). Devuelve la posición siguiente al escape.
        private static int AnadirEscapeAnsi(string comando, int inicio, StringBuilder actual)
        {
            int i = inicio + 1;
            if (i >= comando.Length)
            {
                _ = actual.Append('\\');
                return i;
            }

            char c = comando[i];
            char? simple = c switch
            {
                'a' => '\a',
                'b' => '\b',
                'e' or 'E' => '\u001B',
                'f' => '\f',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                'v' => '\v',
                '\\' or '\'' or '"' or '?' => c,
                _ => null
            };
            if (simple is { } caracter)
            {
                _ = actual.Append(caracter);
                return i + 1;
            }

            bool isOctal = c is >= '0' and <= '7';
            bool isHexadecimal = c == 'x' && i + 1 < comando.Length && char.IsAsciiHexDigit(comando[i + 1]);
            if (!isOctal && !isHexadecimal)
            {
                _ = actual.Append('\\').Append(c);
                return i + 1;
            }

            int baseNumerica = isOctal ? 8 : 16;
            int inicioCifras = isOctal ? i : i + 1;
            int maximo = isOctal ? 3 : 2;
            int valor = 0;
            int j = inicioCifras;
            for (; j < comando.Length && j < inicioCifras + maximo && (isOctal ? comando[j] is >= '0' and <= '7' : char.IsAsciiHexDigit(comando[j])); j++)
                valor = (valor * baseNumerica) + (char.IsAsciiDigit(comando[j]) ? comando[j] - '0' : (comando[j] | 0x20) - 'a' + 10);
            _ = actual.Append((char)(valor & 0xFF));
            return j;
        }

        private static bool IsSoloDigitos(StringBuilder texto)
        {
            for (int i = 0; i < texto.Length; i++)
                if (!char.IsAsciiDigit(texto[i]))
                    return false;

            return texto.Length > 0;
        }

        // Fin de una sustitución $(…) o `…` que empieza en 'inicio' (anidadas y con comillas dentro); sin cierre, el final.
        private static int SaltarSustitucion(string comando, int inicio)
        {
            if (comando[inicio] == '`')
            {
                int i = inicio + 1;
                while (i < comando.Length && comando[i] != '`')
                    i += comando[i] == '\\' ? 2 : 1;
                return Math.Min(i + 1, comando.Length);
            }

            int profundidad = 0;
            int j = inicio + 1;
            while (j < comando.Length)
            {
                char c = comando[j];
                if (c == '\\')
                {
                    j += 2;
                    continue;
                }

                if (c is '\'' or '"')
                {
                    j = FinDeComillas(comando, j);
                    continue;
                }

                if (c == '(')
                    profundidad++;
                else if (c == ')' && --profundidad == 0)
                    return j + 1;
                j++;
            }

            return comando.Length;
        }

        // Posición tras las comillas (simples o dobles, con escapes en las dobles) que empiezan en 'inicio'.
        private static int FinDeComillas(string comando, int inicio)
        {
            char comilla = comando[inicio];
            int i = inicio + 1;
            while (i < comando.Length && comando[i] != comilla)
                i += comilla == '"' && comando[i] == '\\' ? 2 : 1;
            return Math.Min(i + 1, comando.Length);
        }

        // Salta los cuerpos de los heredocs de la línea anterior, en orden: cada uno hasta la línea igual a su delimitador
        // (con <<- se le quitan antes los tabuladores iniciales). Sin delimitador de cierre, hasta el final.
        private static int SaltarCuerpos(string comando, int inicio, ReadOnlySpan<(string Delimitador, bool IsQuitarTabuladores)> heredocs)
        {
            int i = inicio;
            foreach ((string delimitador, bool isQuitarTabuladores) in heredocs)
                while (i < comando.Length)
                {
                    int finLinea = comando.IndexOf('\n', i);
                    bool isUltimaLinea = finLinea < 0;
                    int fin = isUltimaLinea ? comando.Length : finLinea;
                    ReadOnlySpan<char> linea = comando.AsSpan(i, fin - i).TrimEnd('\r');
                    if (isQuitarTabuladores)
                        linea = linea.TrimStart('\t');
                    i = isUltimaLinea ? comando.Length : finLinea + 1;
                    if (linea.SequenceEqual(delimitador))
                        break;
                }

            return i;
        }

        // Lo que queda de una sustitución de procesos (<(…) o >(…)) en la palabra: un nombre de /dev/fd que da o recibe la
        // salida de otra orden, no un archivo que lea o escriba una herramienta.
        private const string MarcaSustitucionProcesos = "<()";

        // Prefijos que ejecutan otra orden (con sus opciones): la orden es la palabra que sigue. Las sustituciones de procesos
        // no cuentan como argumentos (cat <(…) no lee un archivo; tee >(…) no lo escribe).
        private static OrdenSimple ConstruirOrden(ReadOnlySpan<Palabra> palabras, string separadorPrevio, string separadorSiguiente)
        {
            OrdenSimple orden = new() { SeparadorPrevio = separadorPrevio, SeparadorSiguiente = separadorSiguiente };
            using PooledListRef<string> argumentos = new();
            using PooledListRef<string> operandos = new();
            StringBuilder texto = new();
            bool isEnPrefijo = true;
            string? prefijo = null;
            bool hasTimeout = false;
            int reservadas = 0;
            for (int i = 0; i < palabras.Length; i++)
            {
                Palabra palabra = palabras[i];
                if (palabra.IsRedireccion)
                {
                    string objetivo = i + 1 < palabras.Length && !palabras[i + 1].IsRedireccion ? palabras[++i].Texto : string.Empty;
                    AnotarRedireccion(orden, palabra.Texto, objetivo);
                    continue;
                }

                string valor = palabra.Texto;
                if (isEnPrefijo)
                {
                    // 'command -v ls' solo pregunta por la orden: no la ejecuta.
                    if (prefijo == "command" && valor is "-v" or "-V")
                        break;

                    if (prefijo is not null && valor.StartsWith('-'))
                    {
                        // Opciones del prefijo; las que llevan valor se lo saltan.
                        if ((prefijo == "sudo" && valor is "-u" or "-g" or "-C" or "-D" or "-p" or "-r" or "-t" or "-U") || (prefijo == "nice" && valor == "-n") || (prefijo == "timeout" && valor is "-s" or "-k") || (prefijo == "env" && valor is "-u" or "-C" or "-S"))
                            i++;
                        continue;
                    }

                    if (prefijo is "nice" or "timeout" && valor.Length > 0 && (char.IsAsciiDigit(valor[0]) || valor[0] == '+'))
                        continue;

                    if (IsAsignacion(valor))
                        continue;

                    // Palabras reservadas que abren una lista de órdenes ('then sleep 60', 'else …', 'do …', 'if …'): la orden
                    // es la que sigue. 'do' abre además el cuerpo de un bucle; if, elif, while y until, su condición; else y
                    // elif, otra rama del if. '!' sigue siendo un prefijo.
                    if (prefijo is null && valor != "!" && IsPalabraReservadaInicial(palabra))
                    {
                        orden.HasDo |= valor == "do";
                        orden.HasThen |= valor == "then";
                        orden.IsRamaAlternativa |= reservadas == 0 && valor is "else" or "elif";
                        orden.Condicion = valor is "if" or "elif" or "while" or "until" ? valor : null;
                        reservadas++;
                        continue;
                    }

                    string nombre = valor.Contains('/', StringComparison.Ordinal) ? valor[(valor.LastIndexOf('/') + 1)..] : valor;
                    if (nombre is "sudo" or "env" or "time" or "nice" or "nohup" or "command" or "exec" or "stdbuf" or "timeout" or "builtin" or "!")
                    {
                        orden.HasNohup |= nombre == "nohup";
                        hasTimeout |= nombre == "timeout";
                        prefijo = nombre;
                        continue;
                    }

                    orden.Programa = nombre;
                    orden.IsProgramaCitado = palabra.IsCitada;
                    isEnPrefijo = false;
                    continue;
                }

                if (valor == MarcaSustitucionProcesos)
                    continue;

                argumentos.Add(valor);
                if (valor is "--help" or "--version")
                    orden.HasAyuda = true;
                if (!valor.StartsWith('-') || valor == "-")
                    operandos.Add(valor);
                _ = texto.Append(' ').Append(valor);
            }

            orden.HasNohup &= !hasTimeout;
            orden.IsSoloPalabrasReservadas = reservadas == palabras.Length;
            orden.Argumentos = argumentos.Span.ToArray();
            orden.Operandos = operandos.Span.ToArray();
            orden.TextoArgumentos = texto.ToString();
            return orden;
        }

        private static bool IsAsignacion(string palabra)
        {
            int igual = palabra.IndexOf('=', StringComparison.Ordinal);
            if (igual <= 0)
                return false;

            for (int i = 0; i < igual; i++)
                if (!(char.IsAsciiLetterOrDigit(palabra[i]) || palabra[i] == '_') || (i == 0 && char.IsAsciiDigit(palabra[i])))
                    return false;

            return true;
        }

        // > y >> (sin descriptor o con 1), &> y &>> desvían la salida estándar a 'objetivo'; 2>, 2>&1, >&2 y las entradas no.
        // << y <<- son heredocs; <<< es un herestring: los dos dan contenido fijo a la orden.
        private static void AnotarRedireccion(OrdenSimple orden, string operador, string objetivo)
        {
            if (operador.StartsWith("<<", StringComparison.Ordinal))
            {
                orden.HasDocumentoEnLinea = true;
                return;
            }

            if (operador is "<" or "0<")
            {
                orden.EntradaDesde = objetivo;
                return;
            }

            if (operador.StartsWith('<') || (operador.Contains(">&", StringComparison.Ordinal) && !operador.StartsWith('&')))
                return;

            bool isSalidaEstandar = operador[0] is '>' or '&' || operador.StartsWith("1>", StringComparison.Ordinal);
            if (isSalidaEstandar)
                orden.DestinoSalida = objetivo;
        }
    }
}
