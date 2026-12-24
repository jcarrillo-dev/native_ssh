using System.ComponentModel;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        // Como LimitarNombres, para ssh_list_dir con incluirArchivos=true (RC7): un directorio sale con '/' al final; un enlace
        // simbólico, aunque lleve a un directorio, no ([ -L ] mira el último componente: lo que hay dentro de un enlace a un
        // directorio sí se marca). La barra va dentro del nombre, así que un nombre escapado como cadena JSON la lleva dentro.
        private static string LimitarNombresMarcandoDirectorios(int maximo) =>
            PlantillaBash.Crear($$"""{ n=0; r=0; while [ "$n" -lt {{maximo}} ]; do IFS= read -r -d '' nombre || { r=$?; break; }; barra=; [ -d "$nombre" ] && [ ! -L "$nombre" ] && barra=/; printf '%s%s\0' "${nombre#./}" "$barra"; n=$((n + 1)); done; {{FinLecturaNombres}} }""");

        [McpServerTool(Name = "ssh_list_dir", ReadOnly = true, Idempotent = true)]
        [Description("Va por un canal exec propio, no por el shell de ssh_exec: no espera a sus comandos y funciona aunque el login de ese shell falle, salvo que ~/.bashrc, que bash ejecuta también en los comandos sin terminal, los termine, les cierre o mezcle las salidas o escriba en su salida mientras corren o después de ellos (entonces da un error que lo dice) o se quede esperando en ellos (un 'read', un 'sleep': entonces se agota su plazo). Herramienta canónica y obligatoria para explorar la topología jerárquica de carpetas de un proyecto con poda automática de dependencias y profundidad controlada. Sustituye a 'ls' y 'tree' (solo da nombres: para permisos, dueño, tamaño o fecha usa ssh_stat). No entra en .git, node_modules, .venv, venv, dist, build, .next, bin ni obj (salen en la lista, sin su contenido) y omite __pycache__ y .cache. Sigue los enlaces simbólicos a directorios. Las rutas salen relativas a 'ruta' y en orden alfabético; si hay más de maxResultados, se muestran esas y la línea '[Límite alcanzado: …]'. Si la ruta no existe, no se puede atravesar o no se puede listar, devuelve un error que lo indica (nunca un listado vacío). Si find no puede recorrer algo dentro de la ruta (un directorio sin permiso), sigue con el resto y la respuesta acaba con '[Aviso: …]' y su error: pueden faltar resultados. Cada nombre ocupa una línea; con incluirArchivos=true, los directorios llevan '/' al final (la ruta con la '/' sirve igual en otra herramienta). Si un nombre contiene caracteres de control (salto de línea, retorno de carro, tabulador...) o los separadores de línea y de párrafo de Unicode (U+2028, U+2029), o empieza por comillas dobles o por '[', sale entre comillas dobles y escapado como una cadena JSON (el salto de línea como \\n, la barra invertida como \\\\), que se puede usar tal cual como cadena JSON de la ruta en otra herramienta; los demás nombres salen tal cual.")]
        public async Task<string> ListarDirectoriosAsync(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            [Description("Ruta base donde explorar (por defecto '.', el directorio de trabajo fijado con ssh_set_cwd, por defecto el directorio de la cuenta en passwd ($HOME); " + DescripcionTilde + ").")] string ruta = ".",
            [Description("Profundidad máxima de recursión (por defecto 3, entre 1 y 10).")] int profundidadMax = 3,
            [Description("Número máximo de nombres a devolver (por defecto 100, máx 200): directorios o, con incluirArchivos=true, directorios y archivos.")] int maxResultados = 100,
            [Description("Si es true, incluye también los archivos junto a los directorios (sustituye completamente a 'ls' o 'tree') y cada directorio sale con '/' al final ('src/'; un enlace simbólico a un directorio no lleva '/': es un enlace, ssh_stat lo dice). Por defecto false (solo directorios, sin '/').")] bool incluirArchivos = false,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} ruta={ruta} profundidadMax={profundidadMax} maxResultados={maxResultados} incluirArchivos={incluirArchivos}");
            ExigirValorLiteral(ruta ?? string.Empty, "La ruta");
            int profundidad = Math.Clamp(profundidadMax, 1, 10);
            int limite = Math.Clamp(maxResultados, 1, 200);
            SesionDeLlamada llamada = gestor.Atar(destino);
            string rutaEfectiva = await ExpandirTildeAsync(llamada, string.IsNullOrEmpty(ruta) ? "." : ruta, cancellationToken).ConfigureAwait(false);
            string rutaEscapada = Escapar(rutaEfectiva);
            string operando = Escapar(RutaOperando(rutaEfectiva));
            string filtroTipo = incluirArchivos ? string.Empty : "-type d ";
            string idMarca = CrearIdMarca();

            string comando = PlantillaBash.Crear($$"""
                (
                {{DefinicionSinAcceso}}
                if [ ! -e {{rutaEscapada}} ]; then
                  sin_acceso {{rutaEscapada}} || printf 'Error: la ruta de exploración no existe: %s\n' {{rutaEscapada}} >&2
                  exit 1
                fi
                if [ ! -d {{rutaEscapada}} ]; then
                  printf 'Error: la ruta no es un directorio: %s\n' {{rutaEscapada}} >&2
                  exit 1
                fi
                # Sin poder leer y recorrer el directorio, find no listaría nada y "No se encontraron" engañaría: error claro.
                if [ ! -r {{rutaEscapada}} ] || [ ! -x {{rutaEscapada}} ]; then
                  printf 'Error: sin permiso para listar el directorio: %s\n' {{rutaEscapada}} >&2
                  exit 1
                fi
                # Físico ('-P'), como sus comprobaciones y el núcleo: 'enlace/..' es el padre del destino del enlace.
                command cd -P -- {{operando}} || exit
                # Los nombres van a la salida (fd 7); el stderr de find, sus últimos bytes con una línea vacía delante, y los códigos
                # de la tubería, a 'error_find' (como en ssh_find): con 1, el aviso de la respuesta lo cita (AvisoFindIncompleto).
                exec 7>&1
                error_find=$( { { printf '\n' >&8; find -L . -maxdepth {{profundidad}} -mindepth 1 \
                  \( -name __pycache__ -o -name .cache \) -prune \
                  -o \( -name .git -o -name node_modules -o -name .venv -o -name venv -o -name dist -o -name build -o -name .next -o -name bin -o -name obj \) -print0 -prune \
                  -o {{filtroTipo}}-print0 2>&8 | sort -z | {{(incluirArchivos ? LimitarNombresMarcandoDirectorios(limite + 1) : LimitarNombres(limite + 1))}} >&7
                  e=("${PIPESTATUS[@]}"); printf '\n%s %s %s' "${e[0]}" "${e[1]}" "${e[2]}" >&8; } 8>&1 | tail -c {{MaxBytesErrorFind + 16}}; } )
                exec 7>&-
                codigos=${error_find##*$'\n'}
                error_find=${error_find%$'\n'*}
                resto=${codigos#* }
                estados=("${codigos%% *}" "${resto%% *}" "${resto#* }")
                # find: 0, o 1 con avisos (un directorio sin permiso, un bucle de enlaces: recorre el resto, como en ssh_find); con
                # más (un error fatal, o una señal: el OOM killer, un 'kill -9') el listado no está completo. sort: 0, o 141
                # (SIGPIPE) si el recorte por maxResultados, ya con sus nombres, no pudo leer lo que sobra.
                for i in 0 1; do
                  c=${estados[$i]}
                  case $i:$c in 0:0|0:1|1:0|1:141) continue ;; esac
                  [ "$i" = 0 ] && p=find || p=sort
                  if [ "$c" -gt 128 ]; then
                    printf 'Error: %s murió en el servidor por la señal %s (código %s; 9 es SIGKILL): el listado no está completo y no se devuelve.\n' "$p" "$((c - 128))" "$c" >&2
                  else
                    printf 'Error: %s terminó con el código %s: el listado no está completo y no se devuelve.\n' "$p" "$c" >&2
                  fi
                  exit 1
                done
                [ "${estados[2]}" = 0 ] || exit "${estados[2]}"
                [ "${estados[0]}" != 1 ] || printf '%s%s\0' '{{PrefijoMarcaFindAviso}}{{idMarca}}__' "$error_find"
                printf '%s\0' '{{PrefijoMarcaFin}}{{idMarca}}__'
                )
                """);

            SalidaLectura lectura = await EjecutarLecturaAsync(llamada, comando, TimeoutBusquedaSegundos, "Refina la ruta o reduce la profundidad.", rutaEfectiva, MarcaLectura.Fin($"{PrefijoMarcaFin}{idMarca}__\0"), cancellationToken).ConfigureAwait(false);
            if (lectura.Codigo != 0)
                throw new NativeSshException(lectura.Error("Error al listar directorios"));

            string[] nombres = SepararNombres(lectura.Salida);
            // Con find saliendo con 1, su registro va el último, detrás de los nombres: el aviso de lo que no pudo recorrer.
            string marcaAviso = $"{PrefijoMarcaFindAviso}{idMarca}__";
            string pie = string.Empty;
            if (nombres.Length > 0 && nombres[^1].StartsWith(marcaAviso, StringComparison.Ordinal))
            {
                pie = "\n\n" + AvisoFindIncompleto(nombres[^1][marcaAviso.Length..], llamada.Sesion.Secretos);
                nombres = nombres[..^1];
            }

            string etiquetaVacio = incluirArchivos ? "elementos" : "subdirectorios";
            if (nombres.Length == 0)
                return $"No se encontraron {etiquetaVacio} en '{EscaparTextoServidor(rutaEfectiva)}'.{pie}";

            string listado = UnirNombres(nombres, limite);
            string etiquetaLimite = incluirArchivos ? "elementos" : "directorios";
            return nombres.Length > limite
                ? $"{listado}\n\n[Límite alcanzado: se muestran {limite} {etiquetaLimite} (profundidad máx: {profundidad}). Refina la ruta o profundidad para acotar.]{pie}"
                : listado + pie;
        }
    }
}
