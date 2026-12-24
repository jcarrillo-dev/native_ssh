using System.ComponentModel;
using System.Globalization;
using System.Text;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Transporte;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        [McpServerTool(Name = "ssh_find", ReadOnly = true, Idempotent = true)]
        [Description("Va por un canal exec propio, no por el shell de ssh_exec: no espera a sus comandos y funciona aunque el login de ese shell falle, salvo que ~/.bashrc, que bash ejecuta también en los comandos sin terminal, los termine, les cierre o mezcle las salidas o escriba en su salida mientras corren o después de ellos (entonces da un error que lo dice) o se quede esperando en ellos (un 'read', un 'sleep': entonces se agota su plazo). Herramienta canónica y obligatoria para localizar archivos o carpetas por nombre o patrón glob (ej. '*.service', 'docker-compose*.yml', '.env*') y archivos por tamaño (tamanoMin/tamanoMax: cada resultado con su tamaño, de mayor a menor; p. ej. para liberar espacio en disco). No entra en .git, node_modules, .venv, venv, __pycache__, dist, build, .next, bin, obj ni .cache, pero los devuelve si su nombre casa con el patrón (patron='.git' con tipo='dir' localiza los repositorios). El patrón se compara con el nombre, no con la ruta, y distingue mayúsculas (como 'find -name'); find por ssh_exec solo para lo que ssh_find no hace: sin distinguir mayúsculas (-iname), por ruta (-path), fecha (-mtime, -newer), dueño (-user), permisos (-perm) o actuando sobre lo encontrado (-exec, -delete). Sigue los enlaces simbólicos a directorios (lo que hay debajo sale también por la ruta del enlace). Devuelve rutas relativas a 'ruta', en orden alfabético (con tamanoMin o tamanoMax, de mayor a menor); si hay más de maxResultados, se muestran esas y la línea '[Límite alcanzado: …]'. Mucho más rápido que find en shell. Nunca entra en los sistemas de ficheros virtuales del kernel que haya por debajo de la ruta (/proc, /sys, /dev, cgroup, debugfs, tracefs, autofs...; con ruta='/' es lo que evita recorrer el sistema una vez por proceso a través de /proc), salvo el que contenga la propia ruta pedida (ruta='/proc' sí busca en /proc). Con cruzarMontajes=true (por defecto) recorre los demás sistemas de ficheros montados por debajo de la ruta; con cruzarMontajes=false no sale del sistema de ficheros de la ruta (como 'find -xdev'; también deja fuera los subvolúmenes btrfs, que tienen otro dispositivo). Si algún montaje quedó sin recorrer, la última línea de la respuesta es '[montajes_no_explorados: /proc, /sys, …]' (sin repetidos ni montajes anidados, con tope): para buscar dentro de uno de ellos, repite ssh_find con ruta igual a ese montaje (en /proc y /sys, con profundidadMax 2 o 3). Si la ruta no existe, no se puede atravesar o no se puede recorrer, o si find no termina bien (p. ej. no llega a ejecutarse), devuelve un error que lo indica (nunca un «no se encontraron» engañoso). Si find no puede recorrer algo dentro de la ruta (un directorio sin permiso), sigue con el resto y la respuesta lo dice en una línea '[Aviso: …]' con su error (delante de la de los montajes, si la hay): pueden faltar resultados. Cada nombre ocupa una línea: si contiene caracteres de control (salto de línea, retorno de carro, tabulador...) o los separadores de línea y de párrafo de Unicode (U+2028, U+2029), o empieza por comillas dobles o por '[', sale entre comillas dobles y escapado como una cadena JSON (el salto de línea como \\n, la barra invertida como \\\\), que se puede usar tal cual como cadena JSON de la ruta en otra herramienta; los demás nombres salen tal cual.")]
        public async Task<string> BuscarPorNombreAsync(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            [Description("Patrón de nombre o glob a buscar (ej. '*.service', 'docker-compose.yml', '*.conf').")] string patron,
            [Description("Ruta base donde buscar (por defecto '.', el directorio de trabajo fijado con ssh_set_cwd, por defecto el directorio de la cuenta en passwd ($HOME); " + DescripcionTilde + ").")] string ruta = ".",
            [Description("Tipo de elemento a buscar: 'file' (archivos), 'dir' o 'directory' (directorios) o 'all' (ambos), sin distinguir mayúsculas. Por defecto (o vacío), 'file'. Otro valor, también con blancos alrededor, da error.")] string tipo = "file",
            [Description("Profundidad máxima de recursión (por defecto 10, entre 1 y 20).")] int profundidadMax = 10,
            [Description("Número máximo de resultados a devolver (por defecto 100, máx 200).")] int maxResultados = 100,
            [Description("true (por defecto): entra también en los demás sistemas de ficheros montados por debajo de la ruta (nunca en los virtuales del kernel). false: no sale del sistema de ficheros de la ruta, como 'find -xdev'; úsalo para ir montaje por montaje con la línea '[montajes_no_explorados: …]'.")] bool cruzarMontajes = true,
            [Description("Tamaño mínimo, inclusivo: un entero de bytes o con unidad k, M o G (potencias de 1024), p. ej. '50M' (como 'find -size'). Solo con tipo='file'. Con tamanoMin o tamanoMax cada resultado sale como '<tamaño><tabulador><ruta>' y ordenados de mayor a menor (con el tope, los más grandes): úsalo para liberar espacio en disco.")] string? tamanoMin = null,
            [Description("Tamaño máximo, inclusivo, con el mismo formato que tamanoMin (p. ej. '0' para los archivos vacíos). Solo con tipo='file'; también ordena de mayor a menor y muestra el tamaño.")] string? tamanoMax = null,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} patron={patron} ruta={ruta} tipo={tipo} profundidadMax={profundidadMax} maxResultados={maxResultados} cruzarMontajes={cruzarMontajes} tamanoMin={tamanoMin} tamanoMax={tamanoMax}");
            if (string.IsNullOrEmpty(patron))
                throw new NativeSshException("El patrón de búsqueda no puede estar vacío.");

            ExigirValorLiteral(patron, "El patrón");
            ExigirValorLiteral(ruta ?? string.Empty, "La ruta");
            int profundidad = Math.Clamp(profundidadMax, 1, 20);
            int limite = Math.Clamp(maxResultados, 1, 200);
            string rutaEfectiva = string.IsNullOrEmpty(ruta) ? "." : ruta;
            // Sin tipo, 'file'; sin distinguir mayúsculas y con 'directory' como sinónimo de 'dir' (lo dice la descripción); un
            // tipo desconocido es un error, no una búsqueda de archivos.
            string filtroTipo = (string.IsNullOrEmpty(tipo) ? "file" : tipo.ToLowerInvariant()) switch
            {
                "file" => "-type f ",
                "dir" or "directory" => "-type d ",
                "all" => string.Empty,
                _ => throw new NativeSshException($"Tipo '{tipo}' no válido: usa 'file', 'dir' (o 'directory') o 'all', sin distinguir mayúsculas.")
            };

            long? minBytes = LeerTamano(tamanoMin, "tamanoMin");
            long? maxBytes = LeerTamano(tamanoMax, "tamanoMax");
            bool isConTamano = minBytes is not null || maxBytes is not null;
            if (isConTamano && filtroTipo != "-type f ")
                throw new NativeSshException("tamanoMin y tamanoMax solo se admiten con tipo='file' (el tamaño de un directorio es el de su entrada, no el de su contenido; para eso, 'du' con ssh_exec).");

            if (minBytes > maxBytes)
                throw new NativeSshException($"tamanoMin ({tamanoMin}) es mayor que tamanoMax ({tamanoMax}): ningún archivo puede cumplir los dos.");

            string idMarca = CrearIdMarca();
            SesionDeLlamada llamada = gestor.Atar(destino);
            rutaEfectiva = await ExpandirTildeAsync(llamada, rutaEfectiva, cancellationToken).ConfigureAwait(false);
            string comando = ConstruirComandoBusquedaNombre(patron, rutaEfectiva, filtroTipo, profundidad, limite, cruzarMontajes, idMarca, minBytes, maxBytes);
            SalidaLectura lectura = await EjecutarLecturaAsync(llamada, comando, TimeoutBusquedaSegundos, "Refina la ruta, el patrón o la profundidad.", rutaEfectiva, MarcaLectura.Fin($"{PrefijoMarcaFin}{idMarca}__\0"), cancellationToken).ConfigureAwait(false);
            return lectura.Codigo != 0
                ? throw new NativeSshException(lectura.Error("Error en búsqueda por nombre"))
                : InterpretarBusquedaNombre(lectura.Salida, idMarca, patron, rutaEfectiva, profundidad, limite, cruzarMontajes, isConTamano, llamada.Sesion.Secretos);
        }

        // tamanoMin/tamanoMax de ssh_find (RC9): un entero de bytes o con unidad k, M o G (potencias de 1024), sin blancos, signo
        // ni decimales; null si no se pidió. Se convierte a bytes aquí: el find de busybox no admite M ni G y redondea k
        // (medido: '-size +1k' no da un archivo de 1024 bytes), así que el script usa siempre bytes ('c').
        private static long? LeerTamano(string? tamano, string nombre)
        {
            if (string.IsNullOrEmpty(tamano))
                return null;

            ReadOnlySpan<char> cifras = tamano;
            long multiplicador = cifras[^1] switch
            {
                'k' => 1024L,
                'M' => 1024L * 1024L,
                'G' => 1024L * 1024L * 1024L,
                _ => 1L
            };
            if (multiplicador > 1)
                cifras = cifras[..^1];

            bool isValido = cifras.Length is > 0 and <= 15 && !cifras.ContainsAnyExceptInRange('0', '9');
            return isValido && long.Parse(cifras, NumberStyles.None, CultureInfo.InvariantCulture) is var numero && numero <= long.MaxValue / multiplicador
                ? numero * multiplicador
                : throw new NativeSshException($"{nombre} '{tamano}' no es válido: un entero de bytes o con unidad k, M o G (potencias de 1024) pegada, sin blancos, signo ni decimales; p. ej. '500', '64k', '50M' o '2G'.");
        }

        // Tipos de los sistemas de ficheros virtuales del kernel que ssh_find nunca recorre por debajo de la ruta: con
        // 'find -L', /proc/<pid>/cwd y /proc/<pid>/task/<tid>/cwd llevan al directorio de trabajo de cada proceso y el árbol
        // se recorría una vez por proceso (find solo salta los enlaces a un antecesor). autofs, además, montaría lo que vigila.
        private const string TiposVirtuales = "proc sysfs devtmpfs devpts cgroup cgroup2 debugfs tracefs securityfs pstore bpf mqueue hugetlbfs configfs fusectl binfmt_misc autofs efivarfs selinuxfs nsfs rpc_pipefs";

        private const string PrefijoMarcaMontaje = "__NS_MONTAJE_";
        private const string PrefijoMarcaTotalMontajes = "__NS_TOTAL_MONTAJES_";
        private const string PrefijoMarcaSinTabla = "__NS_SIN_TABLA_";
        private const string PrefijoMarcaFindFallo = "__NS_FIND_FALLO_";

        // El registro con el stderr de find cuando sale con 1 (ssh_find y ssh_list_dir): recorrió el resto, pero algo de la ruta
        // no (AvisoFindIncompleto).
        private const string PrefijoMarcaFindAviso = "__NS_FIND_AVISO_";

        // El último registro de ssh_find y ssh_list_dir, siempre que el script llega al final (MarcaLectura.Fin).
        internal const string PrefijoMarcaFin = "__NS_FIN_";
        private const int MaxMontajesNoExplorados = 20;

        // explorar_montajes CRUZAR PROFUNDIDAD: con el directorio actual en la raíz de la búsqueda (ya resuelta en 'raiz', sin
        // enlaces), lee /proc/self/mountinfo y, para cada punto de montaje estrictamente por debajo de 'raiz' y a menos de
        // PROFUNDIDAD niveles (más abajo find no entra de todos modos), deja en 'poda' los argumentos de find que podan los
        // virtuales (por su ruta relativa, con los comodines de -path escapados) y en 'no_explorados' los que no se
        // recorrerán: los virtuales y, con CRUZAR=0, los demás directorios montados cuyo dispositivo (stat, como compara
        // 'find -xdev') no es el de la raíz (un bind del mismo sistema de ficheros sí se recorre). Un montaje que contiene a
        // la raíz no está por debajo: ruta='/proc' no se poda. En mountinfo el punto de montaje va con el espacio, el
        // tabulador, el salto de línea y la barra invertida en octal (\040, \011, \012, \134), que printf %b de bash
        // decodifica (no hay otras secuencias con '\': la barra invertida misma va como \134). El tipo es el primer campo tras el separador ' - ' (las opciones no llevan
        // espacios). Solo cuentan los directorios (un contenedor monta también archivos sueltos, como /dev/null): se mira
        // con -d cada montaje dentro de la profundidad que se recorre (find lo consultaría igual al recorrer su padre); el
        // dispositivo (stat %d, por lotes en comparar_dispositivos) solo con CRUZAR=0 y para los no virtuales. /dev/fd, si
        // es un enlace (a /proc/self/fd), se poda siempre por su ruta: no es un montaje y no sale en la línea.
        // Sin /proc/self/mountinfo (busybox sin /proc, chroot): se podan /proc, /sys y /dev por su ruta y 'sin_tabla' lo
        // anota (con CRUZAR=0 no se puede saber qué otros montajes quedan fuera).
        // La tabla se lee de una vez con cat y se parte en líneas sin 'read': con 'read' directamente sobre
        // /proc/self/mountinfo, cada lectura vuelve a generar la tabla desde el principio (read lee poco y retrocede), con
        // coste cuadrático (medido: 5 000 montajes, más de 20 s solo en leerla). Sin <(…) ni tuberías hacia el bucle: la
        // sustitución de procesos necesita /dev/fd y un bucle al final de una tubería no deja sus variables. En la tabla
        // ninguna línea está vacía ni lleva saltos o espacios dentro de un campo (van en octal), así que se parte por saltos
        // de línea y por espacios (con set -f, sin expandir comodines). En 'no_explorados' cada punto va como en la tabla
        // (con el octal) para ordenarlo y quitar repetidos y anidados (escribir_no_explorados).
        private static readonly string DefinicionMontajes = $$"""
            montaje() {
              local punto=$1 tipo=$2 crudo=$3 rel nivel
              case $raiz in
                /) [ "$punto" = / ] && return 0; rel=.$punto ;;
                *) case $punto in
                     "$raiz"/*) rel=.${punto#"$raiz"} ;;
                     *) return 0 ;;
                   esac ;;
              esac
              nivel=${rel//[!\/]/}
              [ "${#nivel}" -lt "$profundidad_montajes" ] || return 0
              [ -d "$punto" ] || return 0
              case " {{TiposVirtuales}} " in
                *" $tipo "*)
                  podar "$rel"
                  no_explorados+=("$crudo")
                  return 0 ;;
              esac
              [ "$cruzar_montajes" = 1 ] && return 0
              candidatos+=("$punto")
              candidatos_crudo+=("$crudo")
            }
            # Con CRUZAR=0, el dispositivo de cada directorio montado no virtual, con un stat por cada 500 (uno por montaje
            # eran miles de procesos con miles de montajes); si alguno del lote falla, ese lote se repite uno a uno. Un
            # montaje cuyo dispositivo no se puede leer cuenta como no explorado.
            comparar_dispositivos() {
              local i j n lote dispositivos IFS=$' \n'
              for ((i = 0; i < ${#candidatos[@]}; i += 500)); do
                lote=("${candidatos[@]:i:500}")
                n=${#lote[@]}
                dispositivos=($(stat -L -c %d -- "${lote[@]}" 2>/dev/null))
                if [ "${#dispositivos[@]}" != "$n" ]; then
                  dispositivos=()
                  for ((j = 0; j < n; j++)); do
                    dispositivos+=("$(stat -L -c %d -- "${lote[j]}" 2>/dev/null)")
                  done
                fi
                for ((j = 0; j < n; j++)); do
                  [ -n "${dispositivos[j]}" ] && [ "${dispositivos[j]}" = "$dispositivo_raiz" ] && continue
                  no_explorados+=("${candidatos_crudo[i + j]}")
                done
              done
            }
            podar() {
              local glob
              glob=${1//\\/\\\\}; glob=${glob//\*/\\*}; glob=${glob//\?/\\?}; glob=${glob//\[/\\[}
              poda+=(-o -path "$glob")
            }
            explorar_montajes() {
              local punto crudo tipo linea lineas campos tabla IFS
              cruzar_montajes=$1 profundidad_montajes=$2
              poda=() no_explorados=() candidatos=() candidatos_crudo=() sin_tabla=
              dispositivo_raiz=$(stat -L -c %d . 2>/dev/null)
              if [ -r /proc/self/mountinfo ]; then
                tabla=$(cat /proc/self/mountinfo)
                set -f
                IFS=$'\n'
                lineas=($tabla)
                IFS=' '
                for linea in "${lineas[@]}"; do
                  tipo=${linea#* - }
                  tipo=${tipo%% *}
                  campos=($linea)
                  crudo=${campos[4]}
                  printf -v punto '%b' "$crudo"
                  montaje "$punto" "$tipo" "$crudo"
                done
                set +f
              else
                sin_tabla=1
                for punto in /proc /sys /dev; do
                  [ -d "$punto" ] && montaje "$punto" proc "$punto"
                done
              fi
              comparar_dispositivos
              # /dev/fd lleva a /proc/self/fd, donde el descriptor de un directorio abierto por find vuelve a un directorio
              # ya recorrido (el find de busybox no detecta ese bucle): con /dev sin podar (un tmpfs, como en los
              # contenedores), se poda el enlace.
              case $raiz in
                /) [ -L /dev/fd ] && podar ./dev/fd ;;
                /dev) [ -L /dev/fd ] && podar ./fd ;;
              esac
              [ "${#poda[@]}" = 0 ] || poda[0]='('
              [ "${#poda[@]}" = 0 ] || poda+=(')')
            }
            # escribir_no_explorados MARCA MARCA_TOTAL: los montajes no recorridos, sin repetidos ni los que están dentro de
            # otro de la lista (tampoco se recorren), cada uno con MARCA delante y como mucho {{MaxMontajesNoExplorados}}, y después
            # MARCA_TOTAL con cuántos hay: la salida no crece con el número de montajes. Se ordenan con '/' cambiada por un
            # espacio (en la tabla el espacio va en octal), así cada montaje queda justo delante de los que tiene dentro y basta
            # compararlo con el último que se conservó.
            escribir_no_explorados() {
              [ "${#no_explorados[@]}" = 0 ] && return 0
              printf '%s\n' "${no_explorados[@]}" | tr / ' ' | LC_ALL=C sort | tr ' ' / | {
                local crudo punto ultimo= total=0
                while IFS= read -r crudo; do
                  if [ -n "$ultimo" ]; then
                    case $crudo in "$ultimo"|"$ultimo"/*) continue ;; esac
                  fi
                  ultimo=$crudo
                  total=$((total + 1))
                  [ "$total" -le {{MaxMontajesNoExplorados}} ] || continue
                  printf -v punto '%b' "$crudo"
                  printf '%s%s\0' "$1" "$punto"
                done
                printf '%s%s\0' "$2" "$total"
              }
            }
            """.ReplaceLineEndings("\n");

        // Script de ssh_find. Tras resolver la raíz (pwd -P) y los montajes (explorar_montajes), find recorre '.' con la poda
        // de los virtuales delante ('\( -path ./proc -o … \)', «imprimir pero podar» como los directorios pesados) y, con
        // cruzarMontajes=false, -xdev. Los montajes no recorridos salen detrás de los nombres, cada uno como un nombre más
        // con la marca '__NS_MONTAJE_<id>__' (id aleatorio por petición: ningún archivo la puede imitar; solo los 20 primeros)
        // seguidos de '__NS_TOTAL_MONTAJES_<id>__<n>', '__NS_SIN_TABLA_<id>__' si no se pudo leer la tabla de montajes y,
        // siempre al final, '__NS_FIN_<id>__' (MarcaLectura.Fin).
        // Con tamaño (minBytes/maxBytes, RC9): '-size +Nc'/'-size -Nc' en bytes (estrictos en GNU y busybox, de ahí el ±1 para
        // que sean inclusivos) y cada resultado sale como '<bytes>\t<ruta>': con el -printf de GNU find, o, si find no lo tiene
        // (busybox), con un 'stat -L -c %s' por resultado (un archivo que desaparece entretanto se omite). Se ordenan TODOS
        // por tamaño, de mayor a menor, antes del tope: lo que se muestra son de verdad los más grandes.
        internal static string ConstruirComandoBusquedaNombre(string patron, string rutaEfectiva, string filtroTipo, int profundidad, int limite, bool isCruzarMontajes, string idMarca, long? minBytes = null, long? maxBytes = null)
        {
            string rutaEscapada = Escapar(rutaEfectiva);
            string operando = Escapar(RutaOperando(rutaEfectiva));
            string patronEscapado = Escapar(patron);
            string xdev = isCruzarMontajes ? string.Empty : "-xdev ";
            bool isConTamano = minBytes is not null || maxBytes is not null;
            string filtroTamano = (minBytes is > 0 ? $"-size +{minBytes - 1}c " : string.Empty) + (maxBytes is { } maximo ? $"-size -{maximo + 1}c " : string.Empty);
            string imprimir = isConTamano ? "\"${imprimir[@]}\"" : "-print0";
            string elegirImpresion = isConTamano
                ? "imprimir=(-print0); con_stat=1; if " + DeteccionesServidor.CondicionFindPrintf + """; then imprimir=(-printf '%s\t%p\0'); con_stat=; fi"""
                : string.Empty;
            string ordenar = isConTamano
                ? $"{{ if [ -n \"$con_stat\" ]; then r=0; while :; do IFS= read -r -d '' n || {{ r=$?; break; }}; t=$(stat -L -c %s -- \"$n\" 2>/dev/null) && printf '%s\\t%s\\0' \"$t\" \"$n\"; done; {FinLecturaNombres} else cat; fi; }} 2>&8 | sort -z -t \"$(printf '\\t')\" -k1,1nr | {LimitarNombres(limite + 1)}"
                : $"sort -z | {LimitarNombres(limite + 1)}";
            return PlantillaBash.Crear($$"""
                (
                {{DefinicionSinAcceso}}
                if [ ! -e {{rutaEscapada}} ]; then
                  sin_acceso {{rutaEscapada}} || printf 'Error: la ruta de búsqueda no existe: %s\n' {{rutaEscapada}} >&2
                  exit 1
                fi
                # Sin poder leer y recorrer el directorio, find no encontraría nada y "No se encontraron" engañaría: error claro.
                if [ -d {{rutaEscapada}} ] && { [ ! -r {{rutaEscapada}} ] || [ ! -x {{rutaEscapada}} ]; }; then
                  printf 'Error: sin permiso para recorrer la ruta de búsqueda: %s\n' {{rutaEscapada}} >&2
                  exit 1
                fi
                # Físico ('-P'), como sus comprobaciones y el núcleo: 'enlace/..' es el padre del destino del enlace.
                command cd -P -- {{operando}} || exit 1
                {{SustitucionLiteral("raiz", "pwd -P")}}
                {{DefinicionMontajes}}
                explorar_montajes {{(isCruzarMontajes ? 1 : 0)}} {{profundidad}}
                {{elegirImpresion}}
                [ "${#poda[@]}" = 0 ] || poda+=(\( {{filtroTipo}}-name {{patronEscapado}} {{filtroTamano}}{{imprimir}} -prune -o -prune \) -o)
                # Los nombres van a la salida (fd 7); el stderr de find y su código, a 'error_find': solo el final (con miles de
                # avisos no crece), con sitio para una línea entera de {{MaxBytesErrorFind}} bytes, tres saltos (el suyo, el de la línea
                # vacía de delante y el de antes del código) y el código. La línea vacía solo queda si no se cortó: native_ssh
                # quita siempre la primera línea, ella o la que quedó a medias (MensajeFindFallido). De los demás
                # elementos de la tubería (el bucle de tamaños, sort y el
                # recorte): 0, o 141 (SIGPIPE) si el recorte por maxResultados no pudo leer lo que sobra; el bucle cortado es
                # CodigoLecturaCortada; cualquier otro (un sort muerto por una señal o que falla) deja la lista incompleta
                # (cuarta corrección de LECT: antes solo se miraba CodigoLecturaCortada y un sort muerto daba la lista vacía).
                exec 7>&1
                error_find=$( { { printf '\n' >&8; find -L . {{xdev}}-maxdepth {{profundidad}} -mindepth 1 "${poda[@]}" \
                  \( -name .git -o -name node_modules -o -name .venv -o -name venv -o -name __pycache__ -o -name dist -o -name build -o -name .next -o -name bin -o -name obj -o -name .cache \) \
                  \( {{filtroTipo}}-name {{patronEscapado}} {{filtroTamano}}{{imprimir}} -prune -o -prune \) \
                  -o {{filtroTipo}}-name {{patronEscapado}} {{filtroTamano}}{{imprimir}} 2>&8 | {{ordenar}} >&7 2>&8
                  e=("${PIPESTATUS[@]}"); c=${e[0]}; for x in "${e[@]:1}"; do case $x in 0|141) ;; {{CodigoLecturaCortada}}) c={{CodigoLecturaCortadaFind}} ;; *) [ "$c" = {{CodigoLecturaCortadaFind}} ] || c={{CodigoOrdenFallidaFind}}; if [ "$x" -gt 128 ]; then printf 'Error: la ordenación de la lista murió en el servidor por la señal %s (código %s; 9 es SIGKILL)\n' "$((x - 128))" "$x" >&8; else printf 'Error: la ordenación de la lista terminó con el código %s\n' "$x" >&8; fi ;; esac; done
                  printf '\n%s' "$c" >&8; } 8>&1 | tail -c {{MaxBytesErrorFind + 6}}; } )
                exec 7>&-
                codigo_find=${error_find##*$'\n'}
                # Código 1 son avisos (un directorio sin permiso, un bucle de enlaces): find recorrió el resto y la lista vale, pero
                # pueden faltar resultados de lo que no recorrió: su stderr va en su registro, para el aviso de la respuesta.
                # Con 2 o más (no se pudo ejecutar, p. ej. E2BIG con miles de podas; error fatal; señal) la lista no es fiable.
                [ "$codigo_find" -le 1 ] 2>/dev/null || printf '{{PrefijoMarcaFindFallo}}{{idMarca}}__%s %s\0' "$codigo_find" "${error_find%$'\n'*}"
                [ "$codigo_find" != 1 ] || printf '{{PrefijoMarcaFindAviso}}{{idMarca}}__%s\0' "${error_find%$'\n'*}"
                escribir_no_explorados '{{PrefijoMarcaMontaje}}{{idMarca}}__' '{{PrefijoMarcaTotalMontajes}}{{idMarca}}__'
                [ -z "$sin_tabla" ] || printf '{{PrefijoMarcaSinTabla}}{{idMarca}}__\0'
                printf '{{PrefijoMarcaFin}}{{idMarca}}__\0'
                )
                """);
        }

        // Respuesta de ssh_find: los nombres encontrados (con su límite) y, al final, la línea de los montajes no recorridos.
        // isConTamano (RC9): cada nombre llega como '<bytes>\t<ruta>' y sale como '<tamaño legible>\t<ruta>', en el orden recibido.
        // secretos: los de la sesión, para tapar lo que se cite del servidor (el error de find) también fuera de una llamada.
        internal static string InterpretarBusquedaNombre(string salida, string idMarca, string patron, string rutaEfectiva, int profundidad, int limite, bool isCruzarMontajes, bool isConTamano = false, SecretosSesion? secretos = null)
        {
            string marcaMontaje = $"{PrefijoMarcaMontaje}{idMarca}__";
            string marcaTotal = $"{PrefijoMarcaTotalMontajes}{idMarca}__";
            string marcaSinTabla = $"{PrefijoMarcaSinTabla}{idMarca}__";
            string marcaFindFallo = $"{PrefijoMarcaFindFallo}{idMarca}__";
            string marcaFindAviso = $"{PrefijoMarcaFindAviso}{idMarca}__";
            string? aviso = null;
            using PooledListRef<string> nombres = new();
            using PooledListRef<string> montajes = new();
            int totalMontajes = 0;
            bool isSinTabla = false;
            foreach (string nombre in SepararNombres(salida))
                if (nombre.StartsWith(marcaMontaje, StringComparison.Ordinal))
                    montajes.Add(nombre[marcaMontaje.Length..]);
                else if (nombre.StartsWith(marcaTotal, StringComparison.Ordinal))
                    totalMontajes = LeerTotalMontajes(nombre[marcaTotal.Length..]);
                else if (nombre == marcaSinTabla)
                    isSinTabla = true;
                else if (nombre.StartsWith(marcaFindFallo, StringComparison.Ordinal))
                    throw new NativeSshException(MensajeFindFallido(nombre[marcaFindFallo.Length..], secretos));
                else if (nombre.StartsWith(marcaFindAviso, StringComparison.Ordinal))
                    aviso = AvisoFindIncompleto(nombre[marcaFindAviso.Length..], secretos);
                else
                    nombres.Add(nombre);

            string lineaMontajes = LineaMontajesNoExplorados(montajes.Span, isSinTabla && !isCruzarMontajes, totalMontajes);
            string pie = (aviso is null ? string.Empty : "\n\n" + aviso) + (lineaMontajes.Length == 0 ? string.Empty : "\n\n" + lineaMontajes);
            string listado = isConTamano ? UnirNombresConTamano(nombres.Span, limite) : UnirNombres(nombres.Span, limite);
            return nombres.Tamaño == 0
                ? $"No se encontraron elementos que coincidan con '{patron}' en '{EscaparTextoServidor(rutaEfectiva)}'.{pie}"
                : nombres.Tamaño > limite
                    ? $"{listado}\n\n[Límite alcanzado: se muestran {limite} resultados (profundidad máx: {profundidad}). Refina la ruta o patrón para acotar.]{pie}"
                    : listado + pie;
        }

        // El recuento de montajes no recorridos (lleva la marca de la petición: es del script). Si no es un número, la salida
        // llegó mezclada o cortada: error con lo que llegó (antes salía como un nombre encontrado).
        private static int LeerTotalMontajes(string texto)
        {
            try
            {
                return int.Parse(texto, NumberStyles.None, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                DepuracionInterna.Escribir($"recuento de montajes ilegible: '{texto}': {ex.GetType().Name}: {ex.Message}");
                throw new NativeSshException($"La respuesta de find trae un recuento de montajes no recorridos que no es un número ('{EscaparTextoServidor(texto)}'): la salida llegó mezclada o cortada y el listado no se da por bueno.", ex);
            }
        }

        // Los 'cantidad' primeros '<bytes>\t<ruta>' como '<tamaño legible>\t<ruta>', uno por línea (la ruta, como EscaparNombre;
        // sin el './' inicial del -printf de GNU find).
        private static string UnirNombresConTamano(ReadOnlySpan<string> nombres, int cantidad)
        {
            StringBuilder listado = new();
            int total = Math.Min(nombres.Length, cantidad);
            for (int i = 0; i < total; i++)
            {
                string nombre = nombres[i];
                int tabulador = nombre.IndexOf('\t', StringComparison.Ordinal);
                long bytes = 0;
                // Sin un tamaño legible delante no se descarta nada: sale '?' y el nombre entero tal como llegó.
                bool isConBytes = tabulador > 0 && long.TryParse(nombre.AsSpan(0, tabulador), NumberStyles.None, CultureInfo.InvariantCulture, out bytes);
                string ruta = isConBytes ? nombre[(tabulador + 1)..] : nombre;
                _ = listado.Append(i > 0 ? "\n" : "").Append(isConBytes ? FormatearTamano(bytes) : "?").Append('\t');
                EscaparNombre(listado, ruta.StartsWith("./", StringComparison.Ordinal) ? ruta[2..] : ruta);
            }

            return listado.ToString();
        }

        // El código con el que el script de ssh_find dice que se cortó la lectura de la lista (LimitarNombres), no find: fuera
        // de los de find (0, 1 y 2) y de los de señal.
        private const int CodigoLecturaCortadaFind = 99;

        // El código con el que el script de ssh_find dice que la ordenación de la lista no terminó bien (un sort muerto por una
        // señal o que falla): tampoco es de find.
        private const int CodigoOrdenFallidaFind = 98;

        // Lo que se cita del stderr de find: el final, con sitio para que una línea de hasta MaxBytesErrorFind bytes llegue siempre
        // entera. Los scripts de ssh_find y de ssh_list_dir guardan algo más, para los saltos y los códigos que van con ella: con
        // justo lo que se cita, una de 999 bytes ya se cortaba, y la respuesta dice que la que no cita tiene más de tantos.
        private const int MaxBytesErrorFind = 1000;

        // El aviso de ssh_find y ssh_list_dir cuando find sale con 1: recorrió el resto y lo que da vale, pero algo de la ruta no lo
        // pudo recorrer (un directorio sin permiso, un bucle de enlaces) y lo que hubiera dentro no sale. Sin él, un «no se
        // encontraron» o un listado sin lo de dentro no decía que faltaba algo (como el de ssh_search: «pueden faltar
        // coincidencias»). 'error': el final del stderr de find (MaxBytesErrorFind), con una línea delante que se
        // quita como en MensajeFindFallido (vacía si no se cortó; si se cortó, la que quedó a medias, y entonces lo citado empieza
        // por '…', salvo si el corte cayó justo en un salto de línea: queda vacía como sin corte, y lo citado va sin él); nombra lo
        // que no recorrió. Si se cortó y no queda nada (un directorio cerrado a más de tantos bytes de la raíz
        // de la búsqueda), el aviso dice por qué no lo cita: el trozo puede empezar por el final de un secreto partido por el corte,
        // que nadie reconocería. Es texto del servidor: tapado con los secretos de la sesión y de las abiertas y escapado, con los
        // corchetes también (no cierra el aviso).
        internal const string InicioAvisoFind = "[Aviso: find no pudo recorrer algo dentro de la ruta (código 1: un directorio sin permiso, un bucle de enlaces...), así que pueden faltar resultados";

        private static string AvisoFindIncompleto(string error, SecretosSesion? secretos)
        {
            int salto = error.IndexOf('\n', StringComparison.Ordinal);
            bool isCortado = salto != 0 && error.Length > 0;
            error = salto < 0 ? string.Empty : error[(salto + 1)..];
            error = FiltroTapado.TaparCon(error, secretos).Trim();
            return error.Length > 0 ? $"{InicioAvisoFind}: {(isCortado ? "…" : string.Empty)}{EscaparTextoServidor(error, isCorchete: true)}]"
                : isCortado ? $"{InicioAvisoFind}. Su error no se cita: acaba en una línea de más de {MaxBytesErrorFind} bytes.]"
                : $"{InicioAvisoFind}.]";
        }

        // 'codigoYError': el código de find, un espacio y el final de su stderr (MaxBytesErrorFind), con una línea vacía delante.
        // Se quita la primera línea: si el script no cortó, es la vacía; si cortó, la que quedó a medias (vacía también si el corte
        // cayó en un salto), y se empieza en una línea entera. Si no queda ninguna, el error lo dice, como AvisoFindIncompleto
        // (antes, «sin mensaje», que era falso).
        // Antes se adivinaba si cortó contando los bytes del texto ya decodificado, y con bytes que no son UTF-8 (cada uno, un
        // U+FFFD de tres) un stderr entero contaba como cortado y perdía su primera línea. Un secreto de ssh_input no lleva saltos
        // (secreto=true rechaza los controles), así que ese corte no parte ninguna aparición y no deja el final de una, que nadie
        // reconocería: antes el script cortaba por bytes (tail -c) y del secreto de un nombre salía su final. Lo citado es texto
        // del servidor: tapado con los secretos de la sesión ('secretos') y de la llamada, y con los controles y los separadores
        // escapados (EscaparTextoServidor), como el stderr en los demás errores (antes llegaban crudos, con sus secuencias de
        // escape).
        private static string MensajeFindFallido(string codigoYError, SecretosSesion? secretos)
        {
            int espacio = codigoYError.IndexOf(' ', StringComparison.Ordinal);
            bool isSinError = espacio < 0;
            string codigo = isSinError ? codigoYError : codigoYError[..espacio];
            string error = isSinError ? string.Empty : codigoYError[(espacio + 1)..];
            int salto = error.IndexOf('\n', StringComparison.Ordinal);
            bool isCortado = salto != 0 && error.Length > 0;
            error = salto < 0 ? string.Empty : error[(salto + 1)..];

            // Se analiza tapado y sin escapar (los saltos separan sus líneas); se escapa lo que se cita. Se tapa antes de quitar
            // los espacios de los lados: un secreto que empieza o acaba en uno, en el borde, se quedaba sin él y ya no se
            // reconocía.
            error = FiltroTapado.TaparCon(error, secretos).Trim();
            string detalle = error.Length > 0 ? EscaparTextoServidor(error)
                : isCortado ? $"su error no se cita (acaba en una línea de más de {MaxBytesErrorFind} bytes)"
                : "sin mensaje";
            // La línea del script sobre la ordenación, sin su 'Error: ' (lo de delante es el stderr de find).
            int posicionOrden = error.LastIndexOf("Error: ", StringComparison.Ordinal);
            string causaOrden = EscaparTextoServidor(posicionOrden < 0 ? error : error[(posicionOrden + "Error: ".Length)..]);
            return codigo == CodigoLecturaCortadaFind.ToString(CultureInfo.InvariantCulture)
                ? MensajeLecturaCortadaFind(error)
                : codigo == CodigoOrdenFallidaFind.ToString(CultureInfo.InvariantCulture)
                ? $"Error en búsqueda por nombre: {causaOrden}: la lista no está completa y no se devuelve."
                : $"Error en búsqueda por nombre: find no terminó bien ({(codigo.Length == 0 ? "sin su código: murió lo que lo lanzaba, p. ej. por una señal" : $"código {CitarTextoCortoServidor(FiltroTapado.TaparTrozo(codigoYError, 0, codigo.Length, secretos), secretos)}")}) y su lista no es fiable, así que no se devuelve ninguna: {detalle}. Si dice que la lista de argumentos es demasiado larga, hay miles de sistemas de ficheros virtuales montados por debajo de la ruta (cada uno se poda en la línea de órdenes de find): repite ssh_find con una ruta más concreta.";
        }

        // La lista se cortó (CodigoLecturaCortadaFind): el error lo dice siempre, con el aviso del bucle que se cortó si llegó (y
        // sin lo que escribió find al quedarse sin lector, p. ej. «Tubería rota», que es su consecuencia); si no llegó, con un
        // texto propio y lo que haya en stderr. Antes daba solo el stderr, que bajo carga podía ser solo la «Tubería rota» de find.
        private static string MensajeLecturaCortadaFind(string error)
        {
            const string InicioAviso = "Error: la lectura de la lista de nombres se cortó";
            int posicion = error.IndexOf(InicioAviso, StringComparison.Ordinal);
            if (posicion >= 0)
            {
                int fin = error.IndexOf('\n', posicion);
                return $"Error en búsqueda por nombre: {EscaparTextoServidor(error[(posicion + "Error: ".Length)..(fin < 0 ? error.Length : fin)])}";
            }

            DepuracionInterna.Escribir($"lectura cortada sin su aviso; stderr: '{error}'");
            return $"Error en búsqueda por nombre: la lectura de la lista de nombres se cortó en el servidor (p. ej. por un TMOUT): el listado no está completo y no se devuelve.{(error.Length == 0 ? string.Empty : $" Errores: {EscaparTextoServidor(error)}")}";
        }

        // '[montajes_no_explorados: …]' con los montajes ordenados, sin repetidos (un punto puede estar montado varias veces) ni
        // los que están dentro de otro de la lista (no se recorren igualmente), con tope. Vacía si no hay ninguno y la tabla de
        // montajes se pudo leer. Cada ruta va como un nombre de los listados (EscaparNombre). 'totalMontajes' es cuántos contó
        // el script (que solo manda los primeros): el «(+N más)» sale de él si es mayor que los recibidos. Ordena 'montajes'
        // en su sitio.
        internal static string LineaMontajesNoExplorados(Span<string> montajes, bool isSinTablaSinCruzar, int totalMontajes = 0)
        {
            montajes.Sort(StringComparer.Ordinal);
            using PooledListRef<string> superiores = new();
            foreach (string montaje in montajes)
            {
                bool isDentroDeOtro = false;
                foreach (string superior in superiores)
                    if (montaje == superior || superior == "/" || montaje.StartsWith(superior + "/", StringComparison.Ordinal))
                    {
                        isDentroDeOtro = true;
                        break;
                    }

                if (!isDentroDeOtro)
                    superiores.Add(montaje);
            }

            bool isSinSuperiores = superiores.Tamaño == 0;
            if (isSinSuperiores && !isSinTablaSinCruzar)
                return string.Empty;

            StringBuilder linea = new("[montajes_no_explorados: ");
            int mostrados = Math.Min(superiores.Tamaño, MaxMontajesNoExplorados);
            for (int i = 0; i < mostrados; i++)
            {
                if (i > 0)
                    _ = linea.Append(", ");
                EscaparNombre(linea, superiores[i]);
            }

            int restantes = Math.Max(superiores.Tamaño, totalMontajes) - mostrados;
            if (restantes > 0)
                _ = linea.Append(CultureInfo.InvariantCulture, $" (+{restantes} más)");
            if (isSinTablaSinCruzar)
                _ = linea.Append(isSinSuperiores ? string.Empty : "; ").Append("no se pudo leer /proc/self/mountinfo: puede haber otros sistemas de ficheros montados por debajo de la ruta que no se recorrieron");
            return linea.Append(']').ToString();
        }
    }
}
