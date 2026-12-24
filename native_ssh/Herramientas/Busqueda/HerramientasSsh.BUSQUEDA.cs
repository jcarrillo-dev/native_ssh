using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Exec;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Transporte;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        [McpServerTool(Name = "ssh_search", ReadOnly = true, Idempotent = true)]
        [Description("Va por un canal exec propio, no por el shell de ssh_exec: no espera a sus comandos y funciona aunque el login de ese shell falle, salvo que ~/.bashrc, que bash ejecuta también en los comandos sin terminal, los termine, les cierre o mezcle las salidas o escriba en su salida mientras corren o después de ellos (entonces da un error que lo dice) o se quede esperando en ellos (un 'read', un 'sleep': entonces se agota su plazo). Herramienta canónica y obligatoria para buscar cadenas de texto, funciones, clases o expresiones regulares en archivos del servidor remoto, y para contarlas (contar=true; nunca grep -c ni grep | wc -l por ssh_exec). Salvo en archivos con secretos, como un .env: devuelve las líneas enteras, con los valores; de ellos saca solo nombres con ssh_exec filtrando en el servidor, y recuentos con contar=true, que no devuelve ninguna línea. Excluye automáticamente los directorios .git, node_modules, .venv, venv, __pycache__, dist, build, .next, .cache, bin y obj, los archivos *.min.js, *.min.css, *.map, *.lock, package-lock.json y pnpm-lock.yaml y los binarios, filtrando opcionalmente por extensión; las exclusiones pesan más que el filtro (con extension='lock' no se busca en ningún *.lock) y, como el filtro, se aplican a lo que hay dentro de la ruta, nunca a la ruta pedida (buscar en node_modules o en un archivo concreto lo busca ahí). Usa rg si el servidor lo tiene; si no, grep -P (PCRE) o, como último recurso, grep -E (ERE); sin grep de GNU (p. ej. busybox) recorre el árbol con find, con las mismas exclusiones, y busca con grep -E (ahí los binarios se omiten solo por extensión y los demás se buscan como texto). Con el grep de busybox sobre musl (Alpine), un patrón con '.', clases ([…]), escapes (\\w) o un carácter no ASCII con cuantificador puede no casar con las líneas que no son UTF-8 válido, y no se avisa. La última línea indica el motor usado y, por tanto, la sintaxis de regex aplicada: '[motor: rg]' (regex de Rust, admite \\d y \\w, sin lookaround ni retroreferencias), '[motor: grep -P]' (PCRE) o '[motor: grep -E]' (ERE POSIX: usa [0-9] en lugar de \\d). Cada coincidencia sale en una línea 'ruta:línea:texto'; como mucho maxResultados en total y maxPorArchivo de cada archivo (para que un archivo ruidoso no se coma el total); si hay más, se muestran esas y la línea '[Límite alcanzado: …]'. Con contexto=N (de 1 a 10), N líneas antes y después de cada coincidencia, como 'ruta-línea-texto', con '--' entre tramos no seguidos, ordenadas por ruta y línea (maxResultados sigue contando coincidencias). Con contar=true, solo cuántas líneas casan en cada archivo ('ruta:N', por ruta) y el total, sin las líneas y sin tope (ignora maxResultados y maxPorArchivo; no se combina con contexto): úsalo para contar, también más de 200 coincidencias. De un binario (con un byte NUL), con rg o grep pueden faltar las líneas de detrás del NUL, o todas, y el recuento; si casa y le falta algo, la respuesta lo nombra: '[N archivos casan con el patrón y pueden faltarles líneas: …]'; léelo con ssh_read_file. Si no acabó de buscarlos: '[Puede haber archivos binarios que casan con el patrón y no se nombran…]'; con '[Límite alcanzado: …]' no los busca. Si salen salidas guardadas de ssh_exec (guardarSalida=true: archivos <id>.out, también en el aviso de binarios), delante de la línea del motor van sus comandos, uno por línea ('<id>.out: \"comando\"', recortados a 120 caracteres y con los saltos de línea pasados a espacios, por orden de ejecución), y los ids cuyo comando native_ssh no recuerda (de otro proceso de native_ssh, de antes de reiniciarse, de un ssh_exec en otro destino, más antiguos que los que guarda o que no son de un ssh_exec de native_ssh): de esos NO se sabe el comando; nunca lo deduzcas de su contenido. Si la ruta indicada no existe o no se puede leer devuelve un error; lo ilegible dentro del árbol (directorios o archivos) se omite y la respuesta avisa de que pueden faltar coincidencias. Mucho más rápido y eficiente en tokens que grep.")]
        public async Task<string> BuscarAsync(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            [Description("Texto o patrón regex a buscar (sintaxis del motor indicado en la respuesta).")] string patron,
            [Description("Directorio o ruta donde buscar (por defecto '.', el directorio de trabajo fijado con ssh_set_cwd, por defecto el directorio de la cuenta en passwd ($HOME); " + DescripcionTilde + ").")] string ruta = ".",
            [Description("Filtro opcional por extensión o patrón glob (ej. 'py', 'ts', '*.json'); no se aplica si la ruta es un archivo.")] string? extension = null,
            [Description("Número máximo de coincidencias a devolver en total (por defecto 50, máx 200). Con contar=true no se aplica.")] int maxResultados = 50,
            [Description("Número máximo de coincidencias de cada archivo (por defecto, el de maxResultados; entre 1 y 200: un valor fuera de ese rango se acota a él). Con contar=true no se aplica.")] int? maxPorArchivo = null,
            [Description("Líneas de contexto antes y después de cada coincidencia (por defecto 0; entre 0 y 10: un valor fuera de ese rango se acota a él). No se combina con contar=true.")] int contexto = 0,
            [Description("true: en lugar de las líneas, cuántas líneas casan en cada archivo y el total, sin tope (por defecto false).")] bool contar = false,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} patron={patron} ruta={ruta} extension={extension} maxResultados={maxResultados} maxPorArchivo={maxPorArchivo} contexto={contexto} contar={contar}");
            if (string.IsNullOrEmpty(patron))
                throw new NativeSshException("El patrón de búsqueda no puede estar vacío.");

            if (contar && contexto > 0)
                throw new NativeSshException("contexto no se combina con contar=true: el recuento no devuelve líneas. No se ha enviado nada.");

            ExigirValorLiteral(patron, "El patrón");
            ExigirValorLiteral(ruta ?? string.Empty, "La ruta");
            ExigirValorLiteral(extension ?? string.Empty, "La extensión");
            int limite = Math.Clamp(maxResultados, 1, 200);
            int porArchivo = Math.Clamp(maxPorArchivo ?? limite, 1, 200);
            int lineasContexto = Math.Clamp(contexto, 0, MaxLineasContexto);
            ModoBusquedaEnum modo = contar ? ModoBusquedaEnum.Recuento : lineasContexto > 0 ? ModoBusquedaEnum.Contexto : ModoBusquedaEnum.Lineas;
            SesionDeLlamada llamada = gestor.Atar(destino);
            SesionShell sesion = llamada.Sesion;
            string rutaEfectiva = await ExpandirTildeAsync(llamada, string.IsNullOrEmpty(ruta) ? "." : ruta, cancellationToken).ConfigureAwait(false);
            string idMarca = CrearIdMarca();
            string prefijoMotor = PrefijoMotor(idMarca);
            // El motor que guardó ssh_info, sin volver a detectarlo; si ya no está (127), se olvida la sección y se
            // repite una vez detectando en línea.
            string? motorGuardado = DatoGuardado(sesion, SeccionInfoEnum.Busqueda, "motor");
            if (motorGuardado is not (null or "rg" or "P" or "E" or "busybox"))
            {
                DepuracionInterna.Escribir($"motor guardado desconocido ({motorGuardado.Length} caracteres): se detecta en línea");
                motorGuardado = null;
            }

            const string Consejo = "Probablemente hay líneas muy largas (p. ej. archivos minificados): refina el patrón, la extensión o la ruta.";
            string comando = ConstruirComandoBusqueda(idMarca, patron, rutaEfectiva, extension, limite, porArchivo, lineasContexto, contar, prefijoMotor, motorGuardado);
            SalidaLectura lectura = await EjecutarLecturaAsync(llamada, comando, TimeoutBusquedaSegundos, Consejo, rutaEfectiva, MarcaLectura.Inicio(prefijoMotor, isConservada: true), cancellationToken).ConfigureAwait(false);
            if (motorGuardado is not null && lectura.Codigo == CodigoOrdenNoEncontrada)
            {
                DepuracionInterna.Escribir($"el motor guardado ({motorGuardado}) dio 127: se olvida la sección y se vuelve a detectar");
                OlvidarSeccion(sesion, SeccionInfoEnum.Busqueda);
                // Marca nueva: la del primer canal ya viajó en su línea de órdenes (visible en el servidor mientras corría).
                idMarca = CrearIdMarca();
                prefijoMotor = PrefijoMotor(idMarca);
                comando = ConstruirComandoBusqueda(idMarca, patron, rutaEfectiva, extension, limite, porArchivo, lineasContexto, contar, prefijoMotor);
                lectura = await EjecutarLecturaAsync(llamada, comando, TimeoutBusquedaSegundos, Consejo, rutaEfectiva, MarcaLectura.Inicio(prefijoMotor, isConservada: true), cancellationToken).ConfigureAwait(false);
            }

            return InterpretarBusqueda(lectura, idMarca, patron, rutaEfectiva, limite, modo, SalidasGuardadas, sesion.Destino.Clave, gestor.ObtenerRegistro(), TopeLineas(limite, lineasContexto, contar), prefijoMotor);
        }

        // Tope de 'contexto' de ssh_search.
        internal const int MaxLineasContexto = 10;

        // Nombres que da el aviso de los archivos que casan y no salen enteros; los demás solo se cuentan.
        internal const int MaxBinariosEnAviso = 10;

        // La línea del motor lleva el nonce de la petición: es la marca de resultado de ssh_search (MarcaLectura.Inicio), que
        // EjecutarLecturaAsync exige.
        private static string PrefijoMotor(string idMarca) => $"__NS_MOTOR_{idMarca}:";

        // Sección final de la salida con los archivos que casan y no salen enteros (DescribirBinarios): empieza por un NUL, luego el
        // total y después hasta MaxBinariosEnAviso nombres, cada uno terminado en NUL. También lleva el nonce de la petición: una línea
        // de un archivo puede traer un NUL y lo que siga (con el grep 2.20, o si no dio tiempo a contar), y se tomaría por ella.
        private static string MarcaBinarios(string idMarca) => $"\0__NS_BINARIOS_{idMarca}:";

        private const string ExclusionDirectorios = ".git,node_modules,.venv,venv,__pycache__,dist,build,.next,.cache,bin,obj";
        private const string ExclusionArchivos = "'*.min.js','*.min.css','*.map','*.lock','package-lock.json','pnpm-lock.yaml'";

        // Sin grep de GNU no hay -I (omitir binarios por su contenido): en el recorrido con find se omiten por extensión.
        private const string ExclusionBinarios = "'*.pyc','*.pyo','*.o','*.so','*.a','*.class','*.jar','*.exe','*.dll','*.png','*.jpg','*.jpeg','*.gif','*.ico','*.pdf','*.zip','*.gz','*.tgz','*.xz','*.bz2','*.woff','*.woff2'";

        // Las mismas exclusiones para find: poda de los directorios y '! -name' de los archivos.
        private static readonly string PodaFind = "-type d \\( -name '" + ExclusionDirectorios.Replace(",", "' -o -name '", StringComparison.Ordinal) + "' \\) -prune";
        private static readonly string ExclusionArchivosFind = "! -name " + $"{ExclusionArchivos},{ExclusionBinarios}".Replace(",", " ! -name ", StringComparison.Ordinal);

        // Motor de búsqueda elegido en el servidor: rg si está instalado (regex de Rust), si no grep -P (PCRE) si el grep
        // lo admite, y como último recurso grep -E (ERE). Los tres con las mismas exclusiones, filtro de extensión y límite.
        // La primera línea anuncia el motor para que el cliente sepa qué sintaxis de regex se aplicó. Las exclusiones y -I de
        // grep son de GNU (se comprueba que las admite, no la versión): con otro grep (p. ej. busybox, que las rechaza con
        // su ayuda) el árbol se recorre con find (poda de los mismos directorios, mismas exclusiones de
        // archivos y los binarios por extensión) y cada archivo se busca con grep -E; una regex inválida se detecta antes
        // con una línea de prueba (busybox no la compila sin datos que leer).
        // La ruta pedida nunca se excluye, en ninguno de los tres: las exclusiones y el filtro de extensión son para lo que
        // hay dentro de un directorio; un archivo pedido se busca siempre y sale como 'ruta:línea:texto'.
        // - Una ruta relativa que empieza por '-', '(', ')', '!' o ',' lleva './' delante en los tres motores (misma salida
        //   en todos): find la tomaría por una opción ('-d' es '-depth' en GNU) o un operador y, con su error callado,
        //   daba «sin coincidencias» o buscaba en todo el directorio actual.
        // - El grep de GNU aplica --exclude-dir, --exclude e --include también a las rutas de la línea de órdenes
        //   (compara el nombre, y lo que sigue a cada '/', con el patrón): un directorio pedido va con la barra final, con
        //   la que ningún patrón casa (sale igual, 'dir/archivo'), y un archivo pedido va sin esas opciones ni -r y con -H
        //   (con -r y un solo archivo, grep no da su nombre); si es un binario que casa (-I lo calla), lo dice como rg.
        // - rg y find ya buscan en la ruta pedida aunque se llame como un excluido. En rg manda el último glob que casa y
        //   un glob sin barra final casa con archivos y con directorios: van en este orden el filtro de extensión (o '*'),
        //   las exclusiones de archivos, esas mismas con la barra final como positivas (un directorio 'deps.lock' o
        //   'src.map' se recorre, como en grep de GNU, cuyo --exclude no se aplica a directorios, y en find, que solo
        //   excluye '-type f') y al final las de directorios, con la barra final de los globs de gitignore para que no
        //   excluyan un archivo que se llama igual (un script 'build' o 'bin'). Con el filtro detrás, '*' o '*.json'
        //   volvían a incluir .git o package-lock.json: las exclusiones pesan más que el filtro en los tres motores.
        // - En el recorrido con find, un error de find nunca es «sin coincidencias»: su stderr se filtra (con sus mensajes
        //   en inglés) y lo que grep -rs y rg callan se calla también (subdirectorio sin permiso o desaparecido a mitad,
        //   grep muerto por SIGPIPE, o por EPIPE si lo ignora, cuando head ya tiene bastantes líneas); cualquier otro
        //   error sale por stderr con el código 2. El código de find no sirve (es distinto de 0 si cualquier lote de grep
        //   no encontró nada): sin ese error sale con 0 y una salida vacía es «sin coincidencias». Si calló un
        //   subdirectorio sin permiso, sale con 2 sin stderr, como grep -rs y rg (la respuesta avisa de que pueden faltar
        //   coincidencias); un archivo ilegible lo calla el grep -s de cada lote y no se puede distinguir.
        // Modos:
        // - porArchivo: el -m de cada motor (por archivo en los cuatro), aparte del tope global (head).
        // - En los tres modos, la ruta de cada línea llega terminada en NUL (grep -Z, rg --null; en el recorrido con find, un
        //   bucle por archivo la pone delante con printf, porque el grep de busybox no tiene -Z), para que InterpretarBusqueda
        //   separe sin ambigüedad la ruta de 'línea:texto' (coincidencia), 'línea-texto' (contexto) o 'N' (recuento) aunque
        //   la ruta lleve ':', '-<número>-' (logs con fecha en el nombre) o un salto de línea, y la escriba escapada si hace
        //   falta (EscaparNombre). Así un nombre como '<id>.out:1:x' o 'a⏎<id>.out' no pasa por la salida guardada '<id>.out'
        //   en ningún modo. Lo único que llega sin NUL es el aviso 'ruta: binary file matches…' de una ruta pedida
        //   que es un archivo binario (rg, o el printf de abajo con grep).
        // - contexto > 0: -C del motor. head deja pasar las líneas de las limite + 1 primeras coincidencias con todo su
        //   contexto; el corte exacto y los '--' los hace InterpretarBusqueda, igual para todos los motores.
        // - isContar: 'ruta:N' de cada archivo con N > 0 (grep -c y rg --count cuentan líneas que casan), sin -m ni head; los
        //   de grep con N = 0 se quitan en el servidor (grep -c los da todos). InterpretarBusqueda los ordena por ruta y da el
        //   total.
        // - Los archivos que casan y no salen enteros por llevar un NUL, con rg y con el grep de GNU: van detrás de todo, tras
        //   MarcaBinarios (HerramientasSsh.BUSQUEDA.BINARIOS.cs). En el recorrido con find no hay: busybox busca los binarios como
        //   texto (solo omite los de ExclusionBinarios, por su extensión).
        // La ruta como la reciben los motores (y como la escriben en su salida): con './' delante si empieza por un carácter
        // que find tomaría por una opción o un operador.
        private static string RutaMotor(string rutaEfectiva) =>
            rutaEfectiva[0] is '-' or '(' or ')' or '!' or ',' ? "./" + rutaEfectiva : rutaEfectiva;

        // Las líneas que caben sin corte (0 con contar, que no usa head): limite + 1 coincidencias y, con contexto, cada una con
        // su contexto entero (2k + 1 líneas, más un '--'). head deja pasar una más (tope + 1): solo una salida con más líneas
        // que el tope está cortada; una con justo el tope (p. ej. limite coincidencias y el aviso de rg tras un binario) está
        // entera.
        internal static long TopeLineas(int limite, int contexto, bool isContar) =>
            isContar ? 0 : contexto > 0 ? (long)(limite + 1) * ((2 * contexto) + 2) : limite + 1;

        // prefijoMotor: PrefijoMotor(idMarca), si quien llama ya lo tiene (se calcula una vez por búsqueda).
        // motorGuardado: el que guardó ssh_info (rg, P, E o busybox); con él, las condiciones de DeteccionesServidor se cambian
        // por su resultado (true o false) y no se vuelve a detectar; null: se detecta en el servidor.
        internal static string ConstruirComandoBusqueda(string idMarca, string patron, string rutaEfectiva, string? extension, int limite, int? porArchivo = null, int contexto = 0, bool isContar = false, string? prefijoMotor = null, string? motorGuardado = null)
        {
            string condicionRg = motorGuardado switch { null => DeteccionesServidor.CondicionRg, "rg" => "true", _ => "false" };
            string condicionGrepGnu = motorGuardado switch { null => DeteccionesServidor.CondicionGrepGnu, "P" or "E" => "true", _ => "false" };
            string condicionGrepPcre = motorGuardado switch { null => DeteccionesServidor.CondicionGrepPcre, "P" => "true", _ => "false" };
            string rutaMotor = RutaMotor(rutaEfectiva);
            // El patrón y la ruta van una sola vez en el guion, en variables: la orden tiene que caber en un paquete de SSH (64 KiB), y
            // escritos en cada uso no cabía un patrón de cien identificadores unidos con '|'.
            string rutaEscapada = "\"$ruta\"";
            string rutaPedidaEscapada = "\"$pedida\"";
            string directorioGrepEscapado = rutaMotor.EndsWith('/') ? rutaEscapada : "\"$ruta/\"";
            string patronEscapado = "\"$patron\"";
            prefijoMotor ??= PrefijoMotor(idMarca);
            int m = porArchivo ?? limite;
            bool isContexto = !isContar && contexto > 0;
            long tope = TopeLineas(limite, contexto, isContar);
            long lineasHead = tope + 1;
            // Sin filtro, rg recibe '*': con algún glob positivo (el que vuelve a admitir los directorios, abajo), rg omite
            // todo archivo que no case con ninguno.
            // Sin grep de GNU: musl no casa ninguna regex si la coincidencia llega al primer byte que no es UTF-8 válido de la línea, o
            // al carácter de delante, en ningún locale salvo C.
            string idiomaBusybox = IsPatronIgualEnBytes(patron) ? "export LC_ALL=C" : ":";
            string filtroRg = "-g '*' ";
            string filtroGrep = string.Empty;
            string filtroFind = string.Empty;
            if (!string.IsNullOrEmpty(extension))
            {
                string filtro = extension.StartsWith("*.", StringComparison.Ordinal)
                    ? extension
                    : extension.StartsWith('.')
                        ? "*" + extension
                        : "*." + extension;
                string filtroEscapado = Escapar(filtro);
                filtroRg = $"-g {filtroEscapado} ";
                filtroGrep = $"--include={filtroEscapado} ";
                filtroFind = $"-name {filtroEscapado} ";
            }

            string archivosRg = ExclusionArchivos.Replace("'", string.Empty, StringComparison.Ordinal);
            string exclusionesRg = $"-g '!{{{archivosRg}}}' -g '{{{archivosRg}}}/' -g '!{{{ExclusionDirectorios}}}/'";
            string exclusionesGrep = $"--exclude-dir={{{ExclusionDirectorios}}} --exclude={{{ExclusionArchivos}}}";
            string comunRg = $"--no-config --no-messages --no-ignore --hidden {filtroRg}{exclusionesRg}";

            // Lo que cambia con el modo en cada motor: opciones, -m y el final de la tubería.
            string modoRg = isContar ? "--count --with-filename --null" : $"--line-number --no-heading --with-filename --null -m {m}";
            string contextoRg = isContexto ? $" --no-context-separator -C {contexto}" : string.Empty;
            string modoGrep = isContexto ? $"--no-group-separator -C {contexto} -m {m}" : $"-m {m}";
            string motorRg = BuscarConRg(comunRg, modoRg, contextoRg, $"-e {patronEscapado} -- {rutaEscapada}", rutaEscapada, lineasHead, isContar);
            string motorGrepGnu = BuscarConGrepGnu(filtroGrep + exclusionesGrep, modoGrep, m, isContexto ? contexto : 0, limite, $"-\"$sintaxis\" -e {patronEscapado}", rutaEscapada, directorioGrepEscapado, lineasHead, isContar);
            string finFind = isContar ? "cat" : $"head -n {lineasHead}";
            // En el recorrido con find, cada lote de archivos: el bucle que da 'ruta' NUL 'N' (con -c), el que antepone la
            // ruta terminada en NUL a cada línea (con contexto) y, sin contexto, un solo grep por lote para las rutas sin ':'
            // ni saltos de línea (LoteLineasBusybox) y el bucle por archivo solo para las demás (NombreRaroFind). Un archivo
            // pedido, siempre con el bucle (un solo archivo: un solo grep).
            string execFind = isContar
                ? $"-exec \"$BASH\" -c {Escapar(BucleRecuentoBusybox)} ns_recuento {patronEscapado} {{}} +"
                : isContexto
                    ? $"-exec \"$BASH\" -c {Escapar(BucleContextoBusybox)} ns_contexto {patronEscapado} {contexto} {m} {{}} +"
                    : $"{NombreRaroFind} -exec \"$BASH\" -c {Escapar(BucleLineasBusybox)} ns_lineas {patronEscapado} {m} {{}} + -o -type f {filtroFind}{ExclusionArchivosFind} -exec \"$BASH\" -c {Escapar(LoteLineasBusybox)} ns_lote {patronEscapado} {m} {{}} +";
            // El bucle del archivo pedido y, aparte, lo que va detrás en su tubería (head): el filtro de errores va en el bucle,
            // no al final de la tubería, que solo redirigiría el stderr de head.
            string archivoFind = isContar
                ? $"\"$BASH\" -c {Escapar(BucleRecuentoBusybox)} ns_recuento {patronEscapado} {rutaEscapada}"
                : isContexto
                    ? $"\"$BASH\" -c {Escapar(BucleContextoBusybox)} ns_contexto {patronEscapado} {contexto} {m} {rutaEscapada}"
                    : $"\"$BASH\" -c {Escapar(BucleLineasBusybox)} ns_lineas {patronEscapado} {m} {rutaEscapada}";
            string colaArchivoFind = isContar ? string.Empty : $" | head -n {lineasHead}";
            return PlantillaBash.Crear($$"""
                (
                patron={{Escapar(patron)}} ruta={{Escapar(rutaMotor)}} pedida={{Escapar(rutaEfectiva)}}
                {{DeteccionesServidor.SinOpcionesGrep}}
                {{DefinicionSinAcceso}}
                if [ ! -e {{rutaEscapada}} ]; then
                  sin_acceso {{rutaEscapada}} 0 {{rutaPedidaEscapada}} || printf 'Error: la ruta de búsqueda no existe: %s\n' {{rutaPedidaEscapada}} >&2
                  exit 1
                fi
                # La ruta pedida debe poder leerse (y recorrerse si es un directorio): los motores silencian los errores
                # de permisos y un "sin coincidencias" engañaría. Los archivos ilegibles dentro del árbol sí se omiten.
                if [ ! -r {{rutaEscapada}} ] || { [ -d {{rutaEscapada}} ] && [ ! -x {{rutaEscapada}} ]; }; then
                  printf 'Error: sin permiso de lectura en la ruta de búsqueda: %s\n' {{rutaPedidaEscapada}} >&2
                  exit 1
                fi
                {{FuncionesNombres(idMarca)}}
                # Código del motor, no de head; 141 (SIGPIPE) = head ya tenía suficientes líneas.
                if {{condicionRg}}; then
                  printf '{{prefijoMotor}}rg\n'
                  {{motorRg}}
                elif {{condicionGrepGnu}}; then
                  # Los avisos de grep en inglés (LC_MESSAGES=C): con SIGPIPE ignorado, el de la tubería rota cuando head
                  # cierra se reconoce por su texto (InterpretarBusqueda). Si el idioma lo fija LC_ALL, pasa a LANG, como en el
                  # recorrido con find: grep conserva así la codificación y el orden.
                  if [ -n "${LC_ALL-}" ]; then
                    export LANG=$LC_ALL
                    unset LC_ALL LC_CTYPE LC_COLLATE
                  fi
                  sintaxis=E
                  {{condicionGrepPcre}} && sintaxis=P
                  printf '{{prefijoMotor}}grep -%s\n' "$sintaxis"
                  export LC_MESSAGES=C
                  {{motorGrepGnu}}
                else
                  printf '{{prefijoMotor}}grep -E\n'
                  printf 'x\n' 2>/dev/null | grep -E -e {{patronEscapado}} >/dev/null
                  [ "$?" = 2 ] && exit 2
                  {{idiomaBusybox}}
                  # Mensajes en inglés para reconocerlos (LC_MESSAGES=C, en el recorrido con find y en el archivo pedido): los
                  # filtros de abajo miran su texto. Si el idioma lo fija LC_ALL, pasa a LANG: grep conserva así la
                  # codificación y el orden (LC_CTYPE, LC_COLLATE), que cambian lo que casa.
                  if [ -n "${LC_ALL-}" ]; then
                    export LANG=$LC_ALL
                    unset LC_ALL LC_CTYPE LC_COLLATE
                  fi
                  if [ -d {{rutaEscapada}} ]; then
                    # Al filtro llegan los errores de find (directorios) y los del grep del -exec (archivos; sin -s, para que un
                    # archivo ilegible también se avise; hereda LC_MESSAGES=C de find). Sale con 2 si dejó pasar algún error,
                    # con 3 si solo calló un «Permission denied» y con 0 si no hubo nada (o solo lo que nunca es error:
                    # desaparecido a mitad o SIGPIPE).
                    { LC_MESSAGES=C find -H {{rutaEscapada}} -mindepth 1 {{PodaFind}} -o -type f {{filtroFind}}{{ExclusionArchivosFind}} \
                        {{execFind}} 2>&1 >&3 3>&- | {
                        ilegible=0 otro=0 senal=
                        while IFS= read -r linea || [ -n "$linea" ]; do
                          case $linea in
                            ns_motor_senal:*) senal=${linea#ns_motor_senal:} ;;
                            *': Permission denied') ilegible=1 ;;
                            *': No such file or directory'|*' terminated by signal 13'|*': Broken pipe') ;;
                            *) printf '%s\n' "$linea" >&2; otro=1 ;;
                          esac
                        done
                        [ -n "$senal" ] && exit "$senal"
                        [ "$otro" = 1 ] && exit 2
                        [ "$ilegible" = 1 ] && exit 3
                        exit 0
                      }
                    } 3>&1 | {{finFind}}
                    # 2 sin stderr = algo ilegible callado, como grep -rs y rg; un grep muerto por una señal, su 128+n.
                    rc=${PIPESTATUS[0]}
                    [ "$rc" = 0 ] || [ "$rc" -ge 128 ] || rc=2
                  else
                    # Sin código de «sin coincidencias» (0 en los dos casos). Un error de grep (2 o más) se da como tal, con su
                    # stderr, como en un directorio; una señal, su 128+n (medido: 137 con un grep matado con -9 en busybox
                    # 1.37); SIGPIPE (141) es de head. 'ns_motor_senal' y la tubería rota no se muestran, como en el recorrido.
                    LC_MESSAGES=C {{archivoFind}} 2> >(while IFS= read -r linea || [ -n "$linea" ]; do case $linea in ns_motor_senal:*|*': Broken pipe') ;; *) printf '%s\n' "$linea" >&2 ;; esac; done){{colaArchivoFind}}
                    rc=${PIPESTATUS[0]}
                    [ "$rc" -ge 2 ] || rc=0
                  fi
                fi
                [ "$rc" -eq 141 ] && rc=0
                exit "$rc"
                )
                """);
        }

        // Si el patrón casa igual en bytes (LC_ALL=C) que en caracteres sobre un texto UTF-8 válido: sin '.', clases ni escapes,
        // que cuentan caracteres (medido con busybox 1.37 y musl: 'a.o', 'a[ñ]o' y '^.{3} ' dejan de casar con 'año' en bytes) y,
        // si lleva caracteres no ASCII, sin cuantificadores, que en bytes se aplicarían solo al último byte del carácter.
        internal static bool IsPatronIgualEnBytes(string patron)
        {
            bool hasNoAscii = false;
            bool hasCuantificador = false;
            foreach (char caracter in patron)
            {
                if (caracter is '.' or '[' or '\\')
                    return false;

                hasNoAscii |= !char.IsAscii(caracter);
                hasCuantificador |= caracter is '*' or '+' or '?' or '{';
            }

            return !(hasNoAscii && hasCuantificador);
        }

        // Con contar=true, en el recorrido con find (el grep de busybox no tiene -Z): para cada archivo del lote, 'ruta' NUL 'N'
        // salto si N > 0. Argumentos: el patrón y los archivos.
        // Los dos bucles, como BucleLineasBusybox, avisan de un grep muerto por una señal y salen con su 128+n, y también salen
        // con el código de un grep que falló (2 o más), que en un directorio no cuenta: ahí decide su stderr.
        private const string BucleRecuentoBusybox = """p=$1 s=0; shift; for f do n=$(grep -c -E -e "$p" -- "$f"); r=$?; if [ "$r" -ge 128 ] && [ "$r" != 141 ]; then printf 'ns_motor_senal:%s\n' "$r" >&2; s=$r; continue; elif [ "$r" -ge 2 ] && [ "$r" != 141 ]; then s=$r; continue; fi; [ -n "$n" ] && [ "$n" != 0 ] && printf '%s\0%s\n' "$f" "$n"; done; exit $s""";

        // En el recorrido con find (el grep de busybox no tiene -Z), sin contexto (BucleLineasBusybox) o con él
        // (BucleContextoBusybox): para cada archivo del lote, sus líneas con la ruta y un NUL delante. Argumentos: patrón,
        // contexto (solo el de contexto), tope por archivo y los archivos. Un NUL dentro de una línea (busybox busca los
        // binarios como texto) se pierde en 'read'.
        // Cuando head ya tiene bastantes líneas y cierra la tubería, printf falla (EPIPE, o muere por SIGPIPE): el bucle sale
        // con 141 y el 'for' deja de lanzar un grep por archivo (find aún lanza los lotes que le queden, que salen en su
        // primer printf).
        // Si un grep muere por una señal (128+n, salvo SIGPIPE), los dos bucles lo dicen en una línea 'ns_motor_senal:<código>'
        // de stderr, que el filtro de errores del recorrido convierte en el código de salida, y salen con ese 128+n (el de un
        // archivo pedido como ruta, sin filtro de errores, lo da por el código): busybox find -exec … + da 1 tanto si grep no
        // encontró nada como si lo mataron (medido con busybox 1.37).
        private const string BucleLineasBusybox = """p=$1 m=$2 s=0; shift 2; for f do grep -n -m "$m" -E -e "$p" -- "$f" | while IFS= read -r l || [ -n "$l" ]; do printf '%s\0%s\n' "$f" "$l" || exit 141; done; e=("${PIPESTATUS[@]}"); [ "${e[1]}" -ge 128 ] && exit $s; r=${e[0]}; if [ "$r" -ge 128 ] && [ "$r" != 141 ]; then printf 'ns_motor_senal:%s\n' "$r" >&2; s=$r; elif [ "$r" -ge 2 ] && [ "$r" != 141 ]; then s=$r; fi; done; exit $s""";

        private const string BucleContextoBusybox = """p=$1 k=$2 m=$3 s=0; shift 3; for f do grep -n -C "$k" -m "$m" -E -e "$p" -- "$f" | while IFS= read -r l || [ -n "$l" ]; do printf '%s\0%s\n' "$f" "$l" || exit 141; done; e=("${PIPESTATUS[@]}"); [ "${e[1]}" -ge 128 ] && exit $s; r=${e[0]}; if [ "$r" -ge 128 ] && [ "$r" != 141 ]; then printf 'ns_motor_senal:%s\n' "$r" >&2; s=$r; elif [ "$r" -ge 2 ] && [ "$r" != 141 ]; then s=$r; fi; done; exit $s""";

        // Sin contexto, en el recorrido con find, un solo grep -nH por lote, como antes de dar la ruta terminada en NUL (un
        // grep por archivo multiplica el tiempo en árboles de miles de archivos): find solo le pasa rutas sin ':' ni saltos
        // de línea (NombreRaroFind), así que en 'ruta:N:texto' la ruta acaba en el primer ':' y se reescribe como 'ruta' NUL
        // 'N:texto'. Argumentos: patrón, tope por archivo y los archivos. Un grep muerto por una señal se dice en stderr como
        // en los bucles (solo va por find, con su filtro de errores).
        private const string LoteLineasBusybox = """p=$1 m=$2; shift 2; grep -nH -m "$m" -E -e "$p" -- "$@" | while IFS= read -r l || [ -n "$l" ]; do printf '%s\0%s\n' "${l%%:*}" "${l#*:}" || exit 141; done; e=("${PIPESTATUS[@]}"); [ "${e[1]}" -ge 128 ] && exit 0; r=${e[0]}; [ "$r" -lt 128 ] || [ "$r" = 141 ] || printf 'ns_motor_senal:%s\n' "$r" >&2; exit 0""";

        // Las rutas (enteras, con la pedida) con ':' o con un salto de línea, que van al bucle por archivo: con la pedida
        // dentro de un directorio con ':' van todas, más despacio pero sin ambigüedad.
        private const string NombreRaroFind = "\\( -path '*:*' -o -path '*'$'\\n''*' \\)";

        internal enum ModoBusquedaEnum
        {
            Lineas,
            Contexto,
            Recuento
        }

        // Códigos de rg y grep: 0 = coincidencias, 1 = ninguna, 2 = error (con -s/--no-messages, archivos ilegibles o regex inválida).
        // guardados: con él, delante de la línea del motor, el comando de cada salida guardada que sale en el resultado
        // (AnotarSalidasGuardadas); ssh_search pasa siempre el del proceso (SalidasGuardadas) y la clave del destino de la
        // búsqueda (destinoClave, DestinoSsh.Clave): solo se da el comando de las ejecutadas en ese destino. bitacora: el log,
        // donde va en Debug, crudo, lo que se muestra marcado o se descarta. tope: las líneas que caben sin corte
        // (TopeLineas; 0 si no se sabe; head deja pasar tope + 1): si la salida pasa de él, head pudo cortar, aunque fuera
        // justo al final de un registro (un nombre con saltos de línea ocupa varias líneas), y la respuesta lo dice con el
        // aviso de límite.
        // idMarca y prefijoMotor: el nonce de la petición y su línea del motor (PrefijoMotor(idMarca), si quien llama ya la tiene).
        internal static string InterpretarBusqueda(SalidaLectura lectura, string idMarca, string patron, string rutaEfectiva, int limite, ModoBusquedaEnum modo = ModoBusquedaEnum.Lineas, ComandosGuardados? guardados = null, string destinoClave = "", ILogger? bitacora = null, long tope = 0, string? prefijoMotor = null)
        {
            // De la salida del motor, solo su tamaño: lleva líneas de los archivos, que no entran en la traza.
            DepuracionInterna.Escribir($"codigo={lectura.Codigo}, caracteresSalida={lectura.Salida.Length}, caracteresErrores={lectura.Errores.Length}, isUtf8Valido={lectura.IsUtf8Valido}, patron={patron}, rutaEfectiva={rutaEfectiva}, limite={limite}, modo={modo}, guardados={guardados?.Cantidad}, destinoClave={destinoClave}, tope={tope}");
            int codigo = lectura.Codigo;
            string salida = lectura.Salida;
            string motor = "desconocido";
            string avisoBinarios = string.Empty;
            HashSet<string>? ids = guardados is null ? null : new(StringComparer.Ordinal);
            bool hasNombres = false;
            string marcaBinarios = MarcaBinarios(idMarca);
            int inicioBinarios = salida.IndexOf(marcaBinarios, StringComparison.Ordinal);
            if (inicioBinarios >= 0)
            {
                string seccion = salida[(inicioBinarios + marcaBinarios.Length)..];
                avisoBinarios = DescribirBinarios(seccion, ids);
                salida = salida[..inicioBinarios];
                // Con algún nombre, el 1 del motor solo dice que no dio ninguna línea: algo casa.
                hasNombres = !seccion.StartsWith('0');
                if (codigo == 1 && hasNombres)
                    codigo = 0;
            }

            string rutaMotor = RutaMotor(rutaEfectiva);
            string resultados = salida;
            prefijoMotor ??= PrefijoMotor(idMarca);
            if (salida.StartsWith(prefijoMotor, StringComparison.Ordinal))
            {
                int finLinea = salida.IndexOf('\n', StringComparison.Ordinal);
                bool isSinResultados = finLinea < 0;
                motor = isSinResultados ? salida[prefijoMotor.Length..] : salida[prefijoMotor.Length..finLinea];
                resultados = isSinResultados ? string.Empty : salida[(finLinea + 1)..];
            }

            // El NUL que el script pone detrás de lo de rg (BuscarConRg).
            if (motor == "rg" && resultados.EndsWith('\0'))
                resultados = resultados[..^1];

            bool isCortadoPorHead = tope > 0 && LineasFisicas(resultados) > tope;
            resultados = QuitarSaltoFinal(resultados);

            string pie = $"[motor: {motor}]";
            string errores = SinLineasRepetidas(lectura.Errores.Trim());
            // La marca de native_ssh si a stderr pudo faltarle el final: detrás de lo que se cite, nunca dentro del texto que se
            // escapa, se acota o se compara.
            string marca = lectura.Stderr.Marca;
            bool isVacio = string.IsNullOrEmpty(resultados);
            bool hasErrores = !string.IsNullOrEmpty(errores);
            // El corte de head con una salida que no cabía en la tubería: el motor aún escribía cuando head cerró. rg sale
            // entonces con 1 (medido con rg 15.2 en un archivo pedido, también con SIGPIPE por defecto: rg lo ignora) y, con
            // SIGPIPE ignorado en el servidor (un perfil con «trap '' PIPE»), el grep de GNU sale con 2 y solo avisa de la
            // tubería rota (en inglés: el script le fija LC_MESSAGES=C). Con la salida en el tope no es «sin coincidencias» ni
            // un error: es el corte del límite. Solo si stderr no trae otra cosa: cualquier otro texto sigue saliendo.
            // Con un stderr al que pudo faltarle el final no se puede afirmar que fuera solo la tubería rota: se avisa.
            // En un directorio, el grep que da la lista de los archivos avisa igual, y el código ya es el 0 del corte.
            bool isSoloTuberiaRota = !lectura.IsErroresIncompletos && IsSoloTuberiaRota(errores);
            if ((codigo == 0 && isSoloTuberiaRota) || (isCortadoPorHead && ((codigo == 1 && (errores.Length == 0 || isSoloTuberiaRota)) || (codigo == 2 && isSoloTuberiaRota))))
            {
                codigo = 0;
                errores = string.Empty;
                hasErrores = false;
            }
            // El código 1 en el tope con un stderr al que pudo faltarle el final y que, en lo que llegó, solo trae la tubería
            // rota: no se afirma que fuera solo eso, pero tampoco es un error del motor. Como con el código 2: los resultados, la
            // línea del límite y el aviso con lo citado y la marca. Con otro texto es el error del motor; sin nada en stderr, el
            // corte del límite (arriba: la línea del límite ya dice que puede haber más, y lo que sale es real).
            else if (isCortadoPorHead && codigo == 1 && lectura.IsErroresIncompletos && IsSoloTuberiaRota(errores))
                codigo = 2;

            // Sin resultados y con stderr es un error (ruta inexistente, regex inválida...). Si hay algún nombre, algo casa: salen los
            // dos. No con rg, que si escribe un error no ha buscado (una opción que no conoce): lo que no puede leer lo calla.
            if (codigo != 0 && isVacio && hasErrores && (!hasNombres || motor == "rg"))
                throw new NativeSshException(motor == "desconocido" ? EscaparTextoServidor(errores) + marca : $"{EscaparTextoServidor(errores)}{marca}\n{pie}");

            // Un 2 con stderr y resultados: el motor falló en parte del árbol (p. ej. un error de E/S de find en el recorrido
            // sin grep de GNU). Los resultados valen, pero pueden faltar coincidencias: se dice, con el error. Un 2 sin
            // stderr (con o sin resultados) es un error que -s/--no-messages calla, como un archivo o directorio ilegible:
            // también pueden faltar, y se dice sin detalle. Un 0 con stderr terminó bien, pero lo que escribió
            // puede cambiar lo que significan los resultados: el grep de GNU desde 3.8, con -E (el de un servidor sin rg ni un grep
            // con PCRE), avisa de un '\' que sobra («stray \ before d», medido con 3.12) y busca 'd' en lugar de un dígito. Se
            // enseña tal cual, sin decir que falten coincidencias.
            string avisoErrores = (codigo == 2 && hasErrores ? $"[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: {EscaparTextoServidor(AcotarErrores(errores), isCorchete: true)}{marca}]\n"
                : codigo == 2 ? AvisoCodigoDosSinDetalle + "\n"
                : codigo == 0 && hasErrores ? $"[Aviso: el motor terminó sin error, pero escribió esto en su salida de errores: {EscaparTextoServidor(AcotarErrores(errores), isCorchete: true)}{marca}]\n"
                : string.Empty) + avisoBinarios;

            // 0 sin resultados: el recorrido con find sin grep de GNU, que no da un código de «sin coincidencias».
            // Con un aviso de archivos que casan, o que no se sabe si casan, no es «sin coincidencias»; los que son salidas guardadas
            // también se anotan.
            string sinLineas = $"{(avisoBinarios.Length == 0 ? "No se encontraron coincidencias" : "Ninguna línea que mostrar")} para el patrón: '{patron}' en '{EscaparTextoServidor(rutaEfectiva)}'.\n\n{avisoErrores}{pie}";
            if (codigo is 0 or 1 or 2 && isVacio)
                return guardados is null ? sinLineas : AnotarSalidasGuardadas(sinLineas, pie, ids!, guardados, destinoClave);

            if (codigo is not (0 or 2))
                throw new NativeSshException(lectura.Error("Error en búsqueda"));

            string texto = modo switch
            {
                ModoBusquedaEnum.Recuento => InterpretarRecuento(resultados, sinLineas, rutaMotor, avisoErrores, pie, ids, bitacora),
                ModoBusquedaEnum.Contexto => InterpretarContexto(resultados, limite, rutaMotor, motor == "rg", isCortadoPorHead, avisoErrores, pie, ids, bitacora),
                ModoBusquedaEnum.Lineas or _ => InterpretarLineas(resultados, limite, rutaMotor, motor == "rg", isCortadoPorHead, avisoErrores, pie, ids, bitacora)
            };
            return guardados is null ? texto : AnotarSalidasGuardadas(texto, pie, ids!, guardados, destinoClave);
        }

        // Modo de líneas: registros 'ruta' NUL 'N:texto', en el orden del motor, escritos como 'ruta:N:texto' (la ruta
        // escapada si hace falta, como en contexto y contar: EscaparNombre), así que un nombre con ':' o con un salto de línea
        // no imita otra ruta ni otra línea. Se anotan solo las rutas de las líneas mostradas. El aviso de rg tras un binario
        // (SepararRegistros) sale en su sitio, sin contar como coincidencia. Lo que queda sin NUL al final solo vale si es el
        // aviso de binario de la ruta pedida ('ruta: binary file matches…', de rg o del printf del script), solo o detrás de las
        // líneas que hay antes de su NUL; si no, es un registro que head partió en su ruta (un nombre con saltos de línea ocupa
        // varias líneas de head) y no se muestra: hay más resultados de los que se ven, como al llegar al límite.
        // isConAvisoRg: el motor es rg, el único que escribe AvisoBinarioRg.
        // isCortadoPorHead: la salida pasó del tope (head deja pasar una línea más): hay más resultados aunque el último registro
        // esté entero.
        private static string InterpretarLineas(string resultados, int limite, string rutaMotor, bool isConAvisoRg, bool isCortadoPorHead, string avisoErrores, string pie, HashSet<string>? ids, ILogger? bitacora)
        {
            using PooledListRef<RegistroBusqueda> registros = SepararRegistros(resultados, isConAvisoRg && !isCortadoPorHead, out string cola);
            int mostradas = 0;
            bool isCortada = isCortadoPorHead;
            bool isSoloDeLaPedida = true;
            StringBuilder texto = new();
            foreach (RegistroBusqueda registro in registros)
            {
                isSoloDeLaPedida &= string.Equals(registro.Ruta, rutaMotor, StringComparison.Ordinal);
                // Pasado el límite, solo los avisos de rg (que no cuentan como coincidencia): uno detrás no se pierde.
                if (!registro.IsAviso && mostradas == limite)
                {
                    isCortada = true;
                    continue;
                }

                if (registro.IsAviso && mostradas == 0)
                    continue;

                if (texto.Length > 0)
                    _ = texto.Append('\n');
                if (!registro.IsAviso)
                {
                    mostradas++;
                    AnotarId(ids, registro.Ruta);
                }

                EscaparNombre(texto, registro.Ruta);
                _ = registro.IsAviso ? texto.Append(registro.Resto) : texto.Append(':').Append(registro.Resto);
            }

            if (cola.Length > 0 && !isCortada)
                if (isSoloDeLaPedida && IsAvisoBinarioDeRutaPedida(cola, rutaMotor))
                {
                    if (mostradas == 0)
                        mostradas++;
                    else
                        _ = texto.Append('\n');
                    EscribirAvisoBinarioDeRutaPedida(texto, cola, rutaMotor, ids);
                }
                else
                {
                    bitacora?.BusquedaColaDescartada("líneas", cola.Length);
                    isCortada = true;
                }

            _ = texto.Append("\n\n");
            if (isCortada || mostradas == limite)
                _ = texto.Append(AvisoLimite(mostradas, limite, isCortadoPorHead)).Append('\n');
            return texto.Append(avisoErrores).Append(pie).ToString();
        }

        // 'ruta: binary file matches' (el printf del script con grep) o 'ruta: binary file matches (found "\0" byte around
        // offset N)' (rg) de la ruta pedida: lo único que los motores dan sin NUL tras una ruta, y solo cuando la ruta pedida
        // es un archivo binario. El que llama exige además que todos los registros sean de ella (las líneas de antes de su
        // NUL). Una ruta acabada en '/' es un directorio. Tras la ruta pedida, el sufijo exacto, sin nada más (ni un
        // salto de línea): si no, es un trozo de un nombre que cortó head, y no se muestra.
        private static bool IsAvisoBinarioDeRutaPedida(string cola, string rutaMotor)
        {
            if (rutaMotor.EndsWith('/') || !cola.StartsWith(rutaMotor, StringComparison.Ordinal))
                return false;

            // La ruta pedida es conocida (sale escapada si hace falta): solo el sufijo se compara, y entero, así que un carácter
            // de control o un salto detrás de la ruta nunca pasa.
            ReadOnlySpan<char> sufijo = cola.AsSpan(rutaMotor.Length);
            const string Aviso = ": binary file matches";
            if (sufijo.SequenceEqual(Aviso))
                return true;

            ReadOnlySpan<char> conOffset = Aviso + SufijoAvisoBinarioRg;
            if (sufijo.Length < conOffset.Length + 2 || !sufijo.StartsWith(conOffset, StringComparison.Ordinal) || sufijo[^1] != ')')
                return false;

            foreach (char c in sufijo[conOffset.Length..^1])
                if (!char.IsAsciiDigit(c))
                    return false;

            return true;
        }

        // El aviso de binario de la ruta pedida, igual en los tres modos: la ruta escapada si hace falta (EscaparNombre) y el
        // sufijo del motor; la ruta pedida se anota si es una salida guardada.
        private static void EscribirAvisoBinarioDeRutaPedida(StringBuilder texto, string cola, string rutaMotor, HashSet<string>? ids)
        {
            AnotarId(ids, rutaMotor);
            EscaparNombre(texto, rutaMotor);
            _ = texto.Append(cola.AsSpan(rutaMotor.Length));
        }

        // Con menos coincidencias que el límite no se dice «Límite alcanzado», que sería falso, sino que puede haber más, con su
        // causa: la salida llegó al tope de líneas de head (isTope; con la salida justo en él no se sabe si había más: los
        // nombres con saltos de línea y los avisos de rg también ocupan líneas) o su final no es una coincidencia completa y no
        // se muestra (un registro partido).
        private static string AvisoLimite(int mostradas, int limite, bool isTope) => mostradas >= limite
            ? $"[Límite alcanzado: se muestran {mostradas} coincidencias. Refina el patrón o subdirectorio para acotar la búsqueda.]"
            : isTope
            ? $"[Puede haber más coincidencias de las {mostradas} que se muestran: la salida del servidor llegó a su tope de líneas (los nombres con saltos de línea y los avisos de rg también ocupan líneas). Refina el patrón o subdirectorio para acotar la búsqueda.]"
            : $"[Puede haber más coincidencias de las {mostradas} que se muestran: el final de la salida del servidor no es una coincidencia completa y no se muestra. Refina el patrón o subdirectorio para acotar la búsqueda.]";

        // Un registro de la salida de un motor: 'ruta' NUL 'resto' (IsAviso = false) o el aviso de rg tras un binario
        // (IsAviso: Ruta, la del archivo; Resto, desde ': WARNING').
        private readonly record struct RegistroBusqueda(string Ruta, string Resto, bool IsAviso = false);

        // El aviso que rg escribe sin NUL, tras las líneas de un archivo de un directorio, al encontrar un byte NUL después
        // de una coincidencia (un .out con un NUL más allá de su primer bloque): 'ruta: WARNING: stopped searching binary
        // file after match (found "\0" byte around offset N)'.
        private const string AvisoBinarioRg = ": WARNING: stopped searching binary file after match";

        private const string SufijoAvisoBinarioRg = " (found \"\\0\" byte around offset ";

        // ': WARNING: stopped searching binary file after match (found "\0" byte around offset N)', con N en cifras y nada más.
        private static bool IsAvisoBinarioRgExacto(ReadOnlySpan<char> aviso)
        {
            ReadOnlySpan<char> prefijo = AvisoBinarioRg + SufijoAvisoBinarioRg;
            if (aviso.Length < prefijo.Length + 2 || !aviso.StartsWith(prefijo, StringComparison.Ordinal) || aviso[^1] != ')')
                return false;

            ReadOnlySpan<char> cifras = aviso[prefijo.Length..^1];
            foreach (char c in cifras)
                if (!char.IsAsciiDigit(c))
                    return false;

            return true;
        }

        // Los registros 'ruta' NUL 'resto' salto de las búsquedas (en los tres modos): la ruta llega
        // hasta su NUL (puede llevar saltos de línea o ':N'), el resto hasta el salto (una línea de texto nunca lo lleva).
        // El aviso de rg tras un binario (AvisoBinarioRg) no lleva NUL, y un nombre de archivo o de directorio puede llevar
        // exactamente los mismos bytes: no hay forma de distinguirlos. Por eso solo se separa cuando es lo último de la
        // salida (el aviso del último archivo), empieza por la ruta del último registro (IsRutaDelRegistro), acaba con su sufijo
        // exacto (IsAvisoBinarioRgExacto) y con isConAvisoRg (solo con rg y en los modos de líneas y de contexto; ni grep, ni
        // busybox, ni los recuentos lo escriben). Si lo sigue cualquier otra cosa, se queda pegado a la ruta del registro
        // siguiente, que sale entera y escapada, como antes de separarlo: nunca una línea con una ruta que no es la suya.
        // La cola es lo que queda sin NUL al final (p. ej. 'binary file matches' de un archivo pedido), tal cual.
        // Devuelve los registros (los libera el que llama, con using) y la cola.
        private static PooledListRef<RegistroBusqueda> SepararRegistros(string salida, bool isConAvisoRg, out string cola)
        {
            PooledListRef<RegistroBusqueda> registros = new();
            string ultima = string.Empty;
            int posicion = 0;
            while (posicion < salida.Length)
            {
                int nul = salida.IndexOf('\0', posicion);
                if (nul < 0)
                    break;

                int salto = salida.IndexOf('\n', nul + 1);
                ultima = salida[posicion..nul];
                registros.Add(new RegistroBusqueda(ultima, salto < 0 ? salida[(nul + 1)..] : salida[(nul + 1)..salto]));
                posicion = salto < 0 ? salida.Length : salto + 1;
            }

            cola = salida[posicion..];
            int aviso = isConAvisoRg ? cola.LastIndexOf(AvisoBinarioRg, StringComparison.Ordinal) : -1;
            if (aviso > 0 && IsAvisoBinarioRgExacto(cola.AsSpan(aviso)) && IsRutaDelRegistro(ultima, cola.AsSpan(0, aviso)))
            {
                registros.Add(new RegistroBusqueda(cola[..aviso], cola[aviso..], IsAviso: true));
                cola = string.Empty;
            }

            return registros;
        }

        // Si 'ruta' es la del archivo de un registro de rg: la del registro entera o, si lleva pegado delante el aviso del archivo anterior
        // (exacto y con su salto), lo que va detrás.
        private static bool IsRutaDelRegistro(ReadOnlySpan<char> registro, ReadOnlySpan<char> ruta)
        {
            if (!registro.EndsWith(ruta, StringComparison.Ordinal))
                return false;

            ReadOnlySpan<char> delante = registro[..^ruta.Length];
            int aviso = delante.LastIndexOf(AvisoBinarioRg, StringComparison.Ordinal);
            return delante.IsEmpty || (aviso > 0 && delante[^1] == '\n' && IsAvisoBinarioRgExacto(delante[aviso..^1]));
        }

        // contar=true: 'ruta:N' de cada archivo (N > 0) ordenados por ruta y el total, de registros 'ruta' NUL 'N'. Una ruta
        // con caracteres de control o que empiece por comillas o '[' sale escapada como una cadena JSON (EscaparNombre): un
        // nombre como 'z:500\nq' no puede imitar otro recuento.
        private static string InterpretarRecuento(string resultados, string sinLineas, string rutaMotor, string avisoErrores, string pie, HashSet<string>? ids, ILogger? bitacora)
        {
            using PooledListRef<RegistroBusqueda> registros = SepararRegistros(resultados, isConAvisoRg: false, out string cola);
            // Sin head no hay trozos de nombres: lo único que puede llegar sin NUL es el aviso de binario de la ruta pedida;
            // cualquier otra cosa se descarta, nunca se muestra cruda.
            if (registros.Tamaño == 0 && cola.Length > 0 && IsAvisoBinarioDeRutaPedida(cola, rutaMotor))
            {
                // El motor dice que casa, pero no cuántas líneas (grep -I calla el recuento de un binario): un total de 0 sería falso.
                StringBuilder aviso = new();
                EscribirAvisoBinarioDeRutaPedida(aviso, cola, rutaMotor, ids);
                return aviso.Append("\n\n[Sin total: es un archivo binario que casa con el patrón, y sus líneas no se cuentan.]\n").Append(avisoErrores).Append(pie).ToString();
            }

            if (cola.Length > 0)
                bitacora?.BusquedaColaDescartada("contar", cola.Length);

            // Cada archivo con su línea ya escrita detrás de la ruta: ':N', ':N [no cabe en 64 bits]' o ' [recuento ilegible:
            // "…"]'. Un recuento que no son solo cifras, o que no cabe en long, no se descarta: se muestra marcado, el total lo
            // dice y va crudo al log. Ningún motor los da (medido con rg, grep de GNU y busybox), pero un dato raro del
            // servidor nunca desaparece en silencio.
            using PooledListRef<(string Ruta, string Linea)> archivos = new();
            decimal total = 0;
            int conTotal = 0;
            int noCaben = 0;
            decimal sumaNoCaben = 0;
            bool isMasDe1028 = false;
            int ilegibles = 0;
            foreach ((string ruta, string resto, bool isAviso) in registros)
            {
                if (isAviso)
                    continue;

                if (!IsSoloCifras(resto))
                {
                    ilegibles++;
                    bitacora?.BusquedaNumeroIlegible("contar", ruta.Length + 1 + resto.Length);
                    archivos.Add((ruta, $" [recuento ilegible: {Marcar(resto)}]"));
                    continue;
                }

                if (LeerEntero(resto) is { } cuantas)
                {
                    if (cuantas == 0)
                        continue;

                    total += cuantas;
                    conTotal++;
                    archivos.Add((ruta, ":" + cuantas.ToString(CultureInfo.InvariantCulture)));
                    continue;
                }

                noCaben++;
                // Hasta 28 cifras, en decimal (nunca infinito); con más, o si la suma ya no cabe, solo se dice «más de 10^28».
                decimal valor = resto.Length <= 28 ? decimal.Parse(resto, NumberStyles.None, CultureInfo.InvariantCulture) : decimal.MaxValue;
                if (resto.Length > 28 || sumaNoCaben > decimal.MaxValue - valor)
                    isMasDe1028 = true;
                else
                    sumaNoCaben += valor;
                bitacora?.BusquedaNumeroIlegible("contar", ruta.Length + 1 + resto.Length);
                archivos.Add((ruta, ":" + resto + " [no cabe en 64 bits]"));
            }

            if (archivos.Tamaño == 0)
                return sinLineas;

            (string Ruta, string Linea)[] ordenados = archivos.Span.ToArray();
            Array.Sort(ordenados, static (a, b) => string.CompareOrdinal(a.Ruta, b.Ruta));
            StringBuilder texto = new();
            foreach ((string ruta, string linea) in ordenados)
            {
                AnotarId(ids, ruta);
                EscaparNombre(texto, ruta);
                _ = texto.Append(linea).Append('\n');
            }

            _ = texto.Append(CultureInfo.InvariantCulture, $"\n[Total: {total} {(total == 1 ? "línea que casa" : "líneas que casan")} en {conTotal} {(conTotal == 1 ? "archivo" : "archivos")}");
            if (noCaben > 0)
                _ = texto.Append(CultureInfo.InvariantCulture, $", más {noCaben} {(noCaben == 1 ? "recuento que no cabe" : "recuentos que no caben")} en 64 bits ({(isMasDe1028 ? "más de 10^28" : "≈ " + ((double)sumaNoCaben).ToString("G3", CultureInfo.InvariantCulture))})");
            if (ilegibles > 0)
                _ = texto.Append(CultureInfo.InvariantCulture, $"; {ilegibles} {(ilegibles == 1 ? "recuento ilegible" : "recuentos ilegibles")}, sin contar");
            _ = texto.Append("; recuento sin tope]\n");
            return texto.Append(avisoErrores).Append(pie).ToString();
        }

        // Un dato del servidor dentro de una marca '[… : "…"]': como una cadena JSON (caracteres de control y comillas
        // escapados) y con ']' como \u005D, para que no cierre la marca, salvo el de la marca de un secreto tapado
        // (TapadoSecretos.EscaparCorchetes). Los secretos de ssh_input se tapan antes de escaparlo.
        private static string Marcar(string dato) => TapadoSecretos.EscaparCorchetes(JsonSerializer.Serialize(FiltroTapado.TaparAntesDeTransformar(dato), TipoCadena));

        // Solo cifras ASCII, al menos una.
        private static bool IsSoloCifras(ReadOnlySpan<char> texto)
        {
            if (texto.IsEmpty)
                return false;

            foreach (char c in texto)
                if (!char.IsAsciiDigit(c))
                    return false;

            return true;
        }

        // Precondición: cifras son solo cifras ASCII (IsSoloCifras). El valor si cabe en long; si no, null. Hasta 18 cifras
        // siempre cabe; con más, se lee como decimal (hasta 28 cifras) para saber si cabe; con más de 28, nunca.
        private static long? LeerEntero(ReadOnlySpan<char> cifras)
        {
            if (cifras.Length <= 18)
                return long.Parse(cifras, NumberStyles.None, CultureInfo.InvariantCulture);

            if (cifras.Length > 28)
                return null;

            decimal valor = decimal.Parse(cifras, NumberStyles.None, CultureInfo.InvariantCulture);
            return valor <= long.MaxValue ? (long)valor : null;
        }

        // contexto > 0: registros 'ruta' NUL 'N:texto' (coincidencia) o 'N-texto' (contexto); los separadores de los motores
        // no llegan (--no-group-separator, --no-context-separator; los de busybox llegan como '--' y se saltan). Se cortan en
        // la coincidencia limite (con el contexto que la sigue), se ordenan por ruta y línea sin repetir y se escriben como
        // grep ('ruta:N:texto', 'ruta-N-texto', la ruta escapada si hace falta: EscaparNombre), con '--' entre tramos no
        // seguidos: la misma salida con los cuatro motores.
        private static string InterpretarContexto(string resultados, int limite, string rutaMotor, bool isConAvisoRg, bool isCortadoPorHead, string avisoErrores, string pie, HashSet<string>? ids, ILogger? bitacora)
        {
            using PooledListRef<RegistroBusqueda> registros = SepararRegistros(resultados, isConAvisoRg && !isCortadoPorHead, out string cola);
            List<(string Ruta, long Linea, bool IsCoincidencia, string Texto)> lineas = [];
            int coincidencias = 0;
            bool isLimite = isCortadoPorHead;
            string? rutaUltima = null;
            // Los registros cuyo número de línea no se puede leer o no cabe en long: al final, marcados (nunca desaparecen).
            using PooledListRef<(string Ruta, string Resto)> ilegibles = new();
            // Los avisos de rg tras un binario: no tienen número de línea, así que no entran en el orden por ruta y línea; van
            // al final, con la ruta escapada, como los ilegibles.
            using PooledListRef<(string Ruta, string Resto)> avisos = new();
            // Pasado el límite (o el contexto de la última coincidencia), solo se recogen los avisos de rg: uno que va detrás
            // no se pierde.
            bool isSoloAvisos = false;
            bool isSoloDeLaPedida = true;
            foreach ((string ruta, string restoTexto, bool isAviso) in registros)
            {
                isSoloDeLaPedida &= string.Equals(ruta, rutaMotor, StringComparison.Ordinal);
                if (isAviso)
                {
                    avisos.Add((ruta, restoTexto));
                    continue;
                }

                if (isSoloAvisos)
                    continue;

                // El '--' entre tramos del grep de busybox llega con su ruta delante: es un separador, no un dato.
                if (restoTexto == "--")
                    continue;

                ReadOnlySpan<char> resto = restoTexto;
                int cifras = 0;
                while (cifras < resto.Length && char.IsAsciiDigit(resto[cifras]))
                    cifras++;
                if (cifras == 0 || cifras >= resto.Length || resto[cifras] is not (':' or '-') || LeerEntero(resto[..cifras]) is not { } numero)
                {
                    bitacora?.BusquedaNumeroIlegible("contexto", ruta.Length + 1 + restoTexto.Length);
                    ilegibles.Add((ruta, restoTexto));
                    continue;
                }

                bool isCoincidencia = resto[cifras] == ':';
                if (isCoincidencia && coincidencias == limite)
                {
                    isLimite = true;
                    isSoloAvisos = true;
                    continue;
                }

                // Tras la coincidencia limite, solo el contexto que la sigue en su archivo.
                if (coincidencias == limite && !string.Equals(ruta, rutaUltima, StringComparison.Ordinal))
                {
                    isSoloAvisos = true;
                    continue;
                }

                if (isCoincidencia)
                    coincidencias++;
                rutaUltima = ruta;
                lineas.Add((ruta, numero, isCoincidencia, resto[(cifras + 1)..].ToString()));
            }

            lineas.Sort(static (a, b) => string.CompareOrdinal(a.Ruta, b.Ruta) is var porRuta and not 0 ? porRuta : a.Linea.CompareTo(b.Linea));
            StringBuilder texto = new();
            (string Ruta, long Linea)? anterior = null;
            foreach ((string ruta, long numero, bool isCoincidencia, string contenido) in lineas)
            {
                if (anterior is { } previa && string.Equals(previa.Ruta, ruta, StringComparison.Ordinal) && previa.Linea == numero)
                    continue;

                if (anterior is { } distinta && (!string.Equals(distinta.Ruta, ruta, StringComparison.Ordinal) || distinta.Linea + 1 != numero))
                    _ = texto.Append("--\n");
                AnotarId(ids, ruta);
                EscaparNombre(texto, ruta);
                _ = texto.Append(isCoincidencia ? ':' : '-').Append(numero.ToString(CultureInfo.InvariantCulture)).Append(isCoincidencia ? ':' : '-').Append(contenido).Append('\n');
                anterior = (ruta, numero);
            }

            foreach ((string ruta, string resto) in avisos)
            {
                EscaparNombre(texto, ruta);
                _ = texto.Append(resto).Append('\n');
            }

            foreach ((string ruta, string resto) in ilegibles)
            {
                EscaparNombre(texto, ruta);
                _ = texto.Append(" [línea ilegible: ").Append(Marcar(resto)).Append("]\n");
            }

            // Como en el modo de líneas: la cola sin NUL solo se muestra si es el aviso de binario de la ruta pedida; si no, es un
            // trozo de un nombre que cortó head, que no se muestra (podría imitar una línea), y hay más resultados.
            if (cola.Length > 0 && !isLimite)
                if (isSoloDeLaPedida && IsAvisoBinarioDeRutaPedida(cola, rutaMotor))
                {
                    EscribirAvisoBinarioDeRutaPedida(texto, cola, rutaMotor, ids);
                    _ = texto.Append('\n');
                }
                else
                {
                    bitacora?.BusquedaColaDescartada("contexto", cola.Length);
                    isLimite = true;
                }

            if (texto.Length == 0 && !isLimite)
                return $"No se encontraron coincidencias.\n\n{avisoErrores}{pie}";

            // Como en el modo de líneas: con limite coincidencias justas puede haber más (el -m de cada archivo las corta).
            _ = texto.Append('\n');
            if (isLimite || coincidencias == limite)
                _ = texto.Append(AvisoLimite(coincidencias, limite, isCortadoPorHead)).Append('\n');
            return texto.Append(avisoErrores).Append(pie).ToString();
        }

        private const int MaxCaracteresErroresBusqueda = 1000;

        // El texto del servidor dentro de un error, un aviso o un final de native_ssh (el stderr de un canal, la salida de un
        // script, una ruta o un directorio que da el servidor, el mensaje de una excepción imprevista): los caracteres de control
        // (categoría Cc) y los separadores de línea y de párrafo de Unicode, escapados como en una cadena JSON (\n, \r, \t,
        // \uXXXX; EscapeControles, el mismo escape que el log), para que no partan el texto ni imiten una línea de native_ssh en
        // lo que lee el modelo ni en el log; con isCorchete, también ']' (\u005D), para que no cierre el '[Aviso: …]' que lo
        // contiene, salvo el que cierra la marca de un secreto tapado. Un texto sin ellos sale igual. Lo que una herramienta
        // devuelve como su resultado (la salida de ssh_exec, lo que lee ssh_read_file) no pasa por aquí.
        // Es el último paso: el texto se tapa, se acota (quien lo acote, sobre el texto sin escapar: el tope cuenta sus
        // caracteres y las líneas «Error:» se buscan en él) y se escapa. Los secretos de ssh_input se tapan también aquí, antes de
        // escapar (FiltroTapado.TaparAntesDeTransformar), los de la llamada y los de todas las sesiones abiertas: escapado, un
        // secreto con un control o una comilla no es ninguna de sus formas y ni el filtro de las respuestas ni el log lo
        // reconocerían.
        internal static string EscaparTextoServidor(string texto, bool isCorchete = false) =>
            EscapeControles.Escapar(FiltroTapado.TaparAntesDeTransformar(texto), isCorchete);

        // Lo mismo tapando también con los secretos de 'sesion' (la que recibió el texto), sin depender de que el contexto de la
        // llamada (ContextoTapado.Actual) los lleve: para lo que se compone fuera de una llamada o de la sesión del contexto, y
        // para el texto del servidor que ningún tapado explícito ha visto antes (el que llega en base64, que no es ninguna forma
        // de un secreto). Con la sesión ya liberada, todo es la marca (falla cerrado). Antes esos sitios solo tapaban con el
        // contexto, y llamados sin él (o con otro) un secreto con una comilla y un separador de línea salía escapado y ya no se
        // reconocía.
        internal static string EscaparTextoServidor(string texto, SecretosSesion? sesion, bool isCorchete = false) =>
            EscapeControles.Escapar(FiltroTapado.TaparCon(texto, sesion), isCorchete);

        // Lo más largo que se cita del texto libre de un servidor en un error (el mensaje de estado de sftp, la descripción con
        // que cierra la conexión): lo mismo que citaba la biblioteca.
        internal const int MaxCaracteresTextoLibreServidor = 256;

        // El mensaje de una excepción que no es de native_ssh en un error, un aviso o un final. El de una que lleva aparte texto
        // libre del servidor (ITextoLibreServidor), compuesto desde ese texto tal como llegó: tapado (con los secretos de la
        // llamada y los de 'sesion', la que lo recibió, porque se puede citar fuera de una llamada), acotado sin partir la marca
        // ni un par sustituto y escapado, en ese orden. Antes lo citaba la biblioteca ya escapado y cortado: un secreto escapado
        // no era ninguna de sus formas, y uno que cruzaba el corte dejaba su principio. El de cualquier otra, como
        // EscaparTextoServidor, también con los secretos de 'sesion'.
        internal static string EscaparMensajeExcepcion(Exception ex, SecretosSesion? sesion = null)
        {
            if (ex is not ITextoLibreServidor { TextoServidor: { } texto } libre)
                return EscaparTextoServidor(FiltroTapado.TaparCon(ex.Message, sesion));

            string tapado = AcotarTextoLibre(FiltroTapado.TaparCon(texto, sesion));
            return string.Concat(EscaparTextoServidor(FiltroTapado.TaparCon(libre.Delante, sesion)), EscapeControles.Escapar(tapado), EscaparTextoServidor(FiltroTapado.TaparCon(libre.Detras, sesion)));
        }

        // El texto libre de un servidor ya tapado, acotado a MaxCaracteresTextoLibreServidor con «…» si se cortó: el de los errores
        // (EscaparMensajeExcepcion) y el del log (MensajeTextoLibre, el Message de la excepción). El corte es el de todos los
        // textos del servidor (TapadoSecretos.CorteDelTexto): no parte la marca ni un par sustituto, ni deja el principio de un
        // secreto de una sesión abierta, que en el log no casa con ninguno. Antes daba un solo paso de cada, y salir de un secreto
        // de otra sesión que empezaba dentro de la marca la dejaba partida.
        internal static string AcotarTextoLibre(string tapado)
        {
            if (tapado.Length <= MaxCaracteresTextoLibreServidor)
                return tapado;

            int corte = char.IsHighSurrogate(tapado[MaxCaracteresTextoLibreServidor - 1]) ? MaxCaracteresTextoLibreServidor - 1 : MaxCaracteresTextoLibreServidor;
            return string.Concat(tapado.AsSpan(0, TapadoSecretos.CorteDelTexto(tapado, corte, isAlFinal: false)), "…");
        }

        // Un texto corto que el servidor da donde native_ssh espera otra cosa y que un error cita entero: el nombre de la señal con
        // que dice que terminó una orden (su exit-signal), la ruta resuelta de ssh_set_cwd que no es absoluta, el código de find
        // que no es un número. Tapado (con los secretos de 'sesion' y los de la llamada), acotado a MaxCaracteresTextoLibreServidor
        // sin partir la marca ni un par sustituto y escapado, en ese orden, como el texto libre de EscaparMensajeExcepcion. Antes
        // iba tal cual: un servidor hostil metía en el error saltos que imitaban una línea de native_ssh, secuencias del terminal,
        // separadores de Unicode y cientos de caracteres.
        internal static string CitarTextoCortoServidor(string texto, SecretosSesion? sesion = null) =>
            EscapeControles.Escapar(AcotarTextoLibre(FiltroTapado.TaparCon(texto, sesion)));

        // Un directorio de trabajo en un texto (respuestas y errores de ssh_set_cwd, de los comandos y de ssh_info): entero
        // (sin recortar, a diferencia de Sanear) y con los saltos, los separadores de línea y los demás controles escapados,
        // como en EscaparTextoServidor. ssh_set_cwd admite un salto o un separador en el nombre (es un nombre válido); antes salía
        // tal cual en los textos y partía la línea que lee el modelo.
        internal static string DirectorioVisible(string directorio) => EscaparTextoServidor(directorio);

        // Con los secretos de la sesión que lo resolvió (EscaparTextoServidor con sesión).
        internal static string DirectorioVisible(string directorio, SecretosSesion? sesion) => EscaparTextoServidor(directorio, sesion);

        // Una ruta remota en un texto de las escrituras y las transferencias (respuestas, errores, estado): la relativa se
        // resuelve con el directorio de trabajo (que viene del servidor) y las de la copia y el temporal las anuncia el script,
        // así que se escapan como DirectorioVisible. El campo 'ruta' de la respuesta la lleva sin escapar y tapada (RutaEnCampo).
        internal static string RutaVisible(string ruta) => EscaparTextoServidor(ruta);

        // Con los secretos de la sesión que la resolvió o la anunció (EscaparTextoServidor con sesión).
        internal static string RutaVisible(string ruta, SecretosSesion? sesion) => EscaparTextoServidor(ruta, sesion);

        // Lo que escribió un script de escritura o de transferencia (sus 'Error: … %s'), con la ruta y su directorio (el de la
        // copia de seguridad y los temporales) escapados como RutaVisible; el resto, tal cual: lo escapa quien lo cita en un
        // error (InformeEscritura, ErroresCanal.Citado), después de esto, porque la ruta se busca en el texto sin escapar. Cada
        // una se busca tal cual y como la deja la limpieza de la salida del terminal (ConversorTexto.LimpiarAnsi quita el CR
        // de un CRLF y las secuencias de escape): un directorio con CRLF llega a la salida con solo el LF.
        // - Una sola pasada sobre el texto, con la forma más larga que encaje en cada punto: lo ya sustituido no se vuelve a
        //   mirar. Con dos pasadas (la ruta y después su directorio), la forma limpia de un directorio con un control
        //   ('/srv/d' de '/srv/d\a') es parte de la ruta ya escapada, y el control salía dos veces ('/srv/d\u0007\u0007/f.txt').
        // - La forma tal cual lleva lo que hay que escapar y se sustituye donde esté (también dentro del nombre de una copia).
        //   La forma limpia es texto corriente y puede coincidir con otro: solo cuenta como la ruta entre separadores (un
        //   blanco, unas comillas, '/', ':', ',', ';', paréntesis o el principio o el final). Si no, un directorio que la
        //   limpieza deja en '/' ('/\e[0m') convertía en él cada barra del texto.
        internal static string RutasVisiblesEn(string texto, string? ruta)
        {
            if (string.IsNullOrEmpty(ruta) || texto.Length == 0)
                return texto;

            int barra = ruta.LastIndexOf('/');
            FormaRuta[] formas = new FormaRuta[4];
            int cuantas = AnadirFormas(formas, 0, ruta);
            if (barra > 0)
                cuantas = AnadirFormas(formas, cuantas, ruta[..barra]);

            StringBuilder resultado = new(texto.Length + 32);
            int i = 0;
            while (i < texto.Length)
            {
                int mejor = -1;
                for (int f = 0; f < cuantas; f++)
                    if (Encaja(texto, i, formas[f]) && (mejor < 0 || formas[f].Buscada.Length > formas[mejor].Buscada.Length))
                        mejor = f;

                if (mejor < 0)
                {
                    _ = resultado.Append(texto[i]);
                    i++;
                    continue;
                }

                _ = resultado.Append(formas[mejor].Visible);
                i += formas[mejor].Buscada.Length;
            }

            return resultado.ToString();
        }

        // Una forma de la ruta (o de su directorio) en el texto y su sustituta; IsLimpia: la que deja LimpiarAnsi, que solo
        // encaja entre separadores.
        private readonly record struct FormaRuta(string Buscada, string Visible, bool IsLimpia);

        // La forma tal cual de 'ruta' y, si la limpieza la cambia y no la deja vacía, la limpia; devuelve cuántas hay ya. La ruta
        // puede venir del servidor (el $HOME, el pwd -P) y llevar un secreto de ssh_input: sus bytes, para limpiarla, van a un
        // array fijado del pool que vuelve a cero, no a uno del recolector que se queda con ella.
        private static int AnadirFormas(FormaRuta[] formas, int cuantas, string ruta)
        {
            string visible = RutaVisible(ruta);
            formas[cuantas++] = new FormaRuta(ruta, visible, IsLimpia: false);
            int largo = Encoding.UTF8.GetByteCount(ruta);
            byte[] bytes = PoolFijado.Alquilar(Math.Max(1, largo));
            string limpia;
            try
            {
                Span<byte> utf8 = bytes.AsSpan(0, Encoding.UTF8.GetBytes(ruta, bytes));
                limpia = Encoding.UTF8.GetString(utf8[..ConversorTexto.LimpiarAnsi(utf8)]);
            }
            finally
            {
                PoolFijado.Devolver(bytes);
            }

            if (limpia.Length > 0 && !string.Equals(limpia, ruta, StringComparison.Ordinal))
                formas[cuantas++] = new FormaRuta(limpia, visible, IsLimpia: true);
            return cuantas;
        }

        private static bool Encaja(string texto, int inicio, FormaRuta forma)
        {
            if (!texto.AsSpan(inicio).StartsWith(forma.Buscada, StringComparison.Ordinal))
                return false;
            if (!forma.IsLimpia)
                return true;

            int fin = inicio + forma.Buscada.Length;
            return (inicio == 0 || IsSeparadorRuta(texto[inicio - 1], isDetras: false)) && (fin == texto.Length || IsSeparadorRuta(texto[fin], isDetras: true));
        }

        // Lo que puede ir junto a una ruta en el texto de un script sin ser parte de ella: delante, un blanco, unas comillas, un
        // paréntesis o corchete que abre, ':' o '='; detrás, un blanco, unas comillas, '/', un paréntesis o corchete que cierra,
        // ':', ',' o ';'.
        private static bool IsSeparadorRuta(char c, bool isDetras) =>
            char.IsWhiteSpace(c) || c is '\'' or '"' or '`' || (isDetras ? c is '»' or '/' or ')' or ']' or ':' or ',' or ';' : c is '«' or '(' or '[' or ':' or '=');

        private const string AvisoCodigoDosSinDetalle = "[Aviso: el motor terminó con código 2 sin mostrar el error (calla así los archivos o directorios que no puede leer, p. ej. por permisos), así que pueden faltar coincidencias.]";

        // El stderr de la búsqueda en un aviso, acotado a su principio con el corte de los textos del servidor
        // (TapadoSecretos.CorteDelTexto: sin partir un par sustituto, como un emoji, ni la marca de un secreto tapado, que
        // DepurarErrores tapa al leerlo, ni dejar el principio de un secreto de una sesión abierta).
        private static string AcotarErrores(string errores) =>
            errores.Length <= MaxCaracteresErroresBusqueda ? errores : string.Concat(errores.AsSpan(0, TapadoSecretos.CorteDelTexto(errores, char.IsHighSurrogate(errores[MaxCaracteresErroresBusqueda - 1]) ? MaxCaracteresErroresBusqueda - 1 : MaxCaracteresErroresBusqueda, isAlFinal: false)), "…");

        // Si todas las líneas de stderr son el aviso de la tubería rota («…: write error: Broken pipe»).
        private static bool IsSoloTuberiaRota(string errores)
        {
            if (errores.Length == 0)
                return false;
            foreach (string linea in errores.Split('\n'))
                if (!linea.TrimEnd().EndsWith(": Broken pipe", StringComparison.Ordinal))
                    return false;
            return true;
        }

        // El texto sin las líneas repetidas, en su orden: la búsqueda lanza varios grep, y cada uno escribe los mismos avisos.
        private static string SinLineasRepetidas(string texto)
        {
            HashSet<string> vistas = new(StringComparer.Ordinal);
            return string.Join('\n', Array.FindAll(texto.Split('\n'), vistas.Add));
        }

        // Las líneas físicas de la salida de un motor (antes de QuitarSaltoFinal): los saltos, más la última si no acaba en uno.
        private static long LineasFisicas(string salida)
        {
            long saltos = salida.AsSpan().Count('\n');
            return salida.Length == 0 || salida.EndsWith('\n') ? saltos : saltos + 1;
        }

        // Solo se quita el salto de línea que cierra la última línea de un listado: los blancos y separadores al principio
        // del primer nombre (o línea encontrada) y al final del último son datos.
        private static string QuitarSaltoFinal(string salida) => salida.EndsWith('\n') ? salida[..^1] : salida;
    }
}
