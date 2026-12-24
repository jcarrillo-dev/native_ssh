using System.Globalization;
using System.Text;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Herramientas
{
    // ssh_search con los dos motores que se saltan los binarios, rg y el grep de GNU: de un archivo que casa salen todas las
    // líneas que se piden de él, o la respuesta lo nombra. El recorrido con find (busybox) los busca como texto y no pasa por aquí.
    // Un binario es un archivo con un byte NUL. Lo que hace cada motor (medido con rg 11 a 16 y grep 2.20, 3.1, 3.4, 3.6 y 3.11):
    // - rg, en un directorio, deja el archivo en su primer NUL: da las líneas de antes y un aviso, o nada; con --count, nada.
    // - grep -I hace lo mismo sin avisar, y su recuento es 0. El 2.20 solo mira lo primero que lee: 32 KiB, o más si antes leyó una
    //   línea más larga, así que el mismo archivo puede salir entero en una búsqueda y solo nombrado en otra. Además, en un idioma
    //   UTF-8, no escribe una línea que casa y lleva bytes que no son UTF-8 (un CSV en ISO-8859-1, un mensaje cortado en mitad de un
    //   carácter).
    // - Con -a los dos lo dan todo, pero guardan en memoria la línea entera, y un tramo de ceros es una línea: un /var/log/lastlog
    //   disperso son cientos de GiB. Sin -a (con --binary en rg) un NUL corta la línea y la memoria no crece, salvo en el grep 2.20.
    //   Por eso -a solo va con los archivos en los que se ha visto que no hay un NUL, o que no ha dado tiempo a mirar, y siempre con
    //   un tope de memoria.
    // Con el grep de GNU, en un directorio, las líneas salen de tres pasos (buscar):
    // - La lista de los archivos que casan (-l -I: de los que empiezan por un NUL no lee más). Detrás, por lotes de los que ya han
    //   llegado, los otros dos: al llegar al límite, head cierra la tubería y se para todo, como con una sola pasada. Los archivos
    //   de un lote van como argumentos, así que tiene un tope de bytes: caben un cuarto de la pila, 128 KiB como poco, con el entorno.
    // - El recuento (-c -I) dice cuáles llevan un NUL antes de la última línea que se pide de ellos: casan y dan 0. Para en el máximo
    //   por archivo más el contexto (-m): un NUL de detrás no quita nada. Corre solo en los primeros SegundosRecuentoBusqueda: leer
    //   dos veces un log de varios GiB en un servidor lento agotaría el plazo de la búsqueda, y se perdería todo.
    // - Las líneas: con -a, las de los que no llevan un NUL y las de los que se quedaron sin contar; con -I, las de los demás, que se
    //   nombran. También los que han cambiado desde la lista: los que ya no están y, si con -a no sale ninguna línea, todo el lote.
    // Un grep se para del todo en un archivo que no puede acabar: una línea que no cabe en su memoria (en el 2.20, también un tramo de
    // ceros) o que agota el límite de PCRE. Por eso los que el recuento de un lote deja sin contar van luego de uno en uno (resto): solo
    // se queda a medias, y se nombra, el que lo paró. Para que se pare antes el recuento que la escritura, lleva su mismo contexto (-C):
    // con él grep guarda además las líneas de delante, y una línea muy larga que cabe sin contexto ya no cabe. Si se para al escribir las
    // líneas de un lote ya contado (uno de ellos ha crecido), se nombran todos los del lote: no se sabe a cuáles no llegó.
    // Los nombres de los que casan solo detrás de un NUL van después de los resultados y no los pueden estropear (nombrar): otra pasada
    // mira en todos y se quitan los que ya salieron ('vistos'). Tiene su plazo, y no empieza si queda poco del de la búsqueda; si no
    // acaba, falla o le falta un programa ('timeout', o un rg con --binary: desde el 11), la respuesta dice que puede haber otros. Al
    // llegar al límite no se buscan: la respuesta ya dice que hay más, y sería recorrer el árbol entero en la búsqueda más corriente. Si
    // ya se había nombrado alguno, dice también que puede haber otros.
    public sealed partial class HerramientasSsh
    {
        private const int SegundosRecuentoBusqueda = 10;

        // El plazo de cada pasada de los nombres (con rg son dos) y el último segundo de la búsqueda en que empieza una.
        private const int SegundosNombresBusqueda = 5;
        private const int UltimoSegundoNombres = TimeoutBusquedaSegundos - (2 * SegundosNombresBusqueda);

        // La memoria (espacio de direcciones, 'ulimit -v') de un grep que puede encontrarse con un tramo de ceros. Un grep con ese tope
        // nunca lleva -q: el 2.20, sin memoria y con -q, aborta y deja un volcado en el servidor; sin -q sale con 2.
        private const int KibMemoriaGrep = 512 * 1024;

        private const int MaxBytesLoteBusqueda = 24_000;

        // Lo común a los dos motores. El grep de GNU cambia 'con_tope' por uno que pone el tope de memoria; rg aborta con él.
        // 'pasada' cierra a 'timeout' los descriptores del guion (el 5 y, detrás de las líneas de grep, el 3 y el 4): el de busybox deja un
        // vigilante que conserva hasta 1 s los que hereda por encima del 2, y la respuesta lo esperaría.
        private static string FuncionesNombres(string idMarca) => PlantillaBash.Crear($$"""
            # rc, el código de la búsqueda: 2 si el motor no llega a darlo. SECONDS puede venir del entorno.
            SECONDS=0 rc=2
            declare -A vistos=()
            con_tope() { "$@"; }
            # Recuentos ('ruta' NUL 'N' salto) sin los de 0. Detrás, un NUL, ':' y el código del motor.
            contados() {
              local r n
              while IFS= read -r -d '' r && IFS= read -r n; do
                case $n in 0) ;; *:*) printf %s "$r"; rc=${n#*:} ;; *) vistos[$r]=1; printf '%s\0%s\n' "$r" "$n" ;; esac
              done
            }
            # Los nombres que da la orden y, detrás, sin NUL, un punto si la acabó (0, 1 o un 2 sin error, por algo ilegible) o un '+' si no: un
            # nombre cortado puede ser otro punto. Un aviso ('grep: warning: …') no es un error.
            pasada() {
              local e c
              e=$([ "$SECONDS" -le {{UltimoSegundoNombres}} ] || exit 3; con_tope timeout {{SegundosNombresBusqueda}} "$@" 2>&1 >&5 3>&- 4>&- 5>&-)
              c=$? e=${e##*$'\n'}
              case "$c ${e#*: }" in '0 '*|'1 '*|'2 '|'2 warning: '*) printf . ;; *) printf + ;; esac
            } 5>&1
            # Los de esa pasada que no han salido y, si no acabó, un '+' detrás, sin NUL.
            nombrar() {
              local r=
              while IFS= read -r -d '' r; do
                [ -n "${vistos[$r]-}" ] || printf '%s\0' "$r"
              done < <(pasada "$@")
              [ "$r" = . ] || printf +
            }
            # De los nombres de la entrada, el total y los primeros, tras la marca. Lo que llega sin NUL va detrás del total: '+', puede
            # haber otros; '?', no se pudo comprobar el archivo pedido. Un '-' (se paró en el límite) es un '+' si hay algún nombre, y si
            # no, nada: la respuesta ya dice que hay más.
            avisar_binarios() {
              local n=0 f primeros=()
              while IFS= read -r -d '' f; do
                n=$(( n + 1 ))
                [ "$n" -gt {{MaxBinariosEnAviso}} ] || primeros+=("$f")
              done
              case $n$f in 0|0-) return 0 ;; esac
              printf '\0__NS_BINARIOS_{{idMarca}}:%s%s\n' "$n" "${f/-/+}"
              [ "$n" = 0 ] || printf '%s\0' "${primeros[@]}"
            }
            """);

        // comun: las opciones de todas las pasadas (exclusiones y filtro); modo: las del modo; contexto: las del contexto (con un
        // espacio delante), o nada; buscado: '-e patrón -- ruta'.
        // Con las líneas, detrás de rg va un NUL: rg no da el 141 cuando head cierra (ignora SIGPIPE y sale con 0 o 1, o con 2 si algo no
        // se pudo leer: 142), y al escribirlo se sabe, sin que la señal mate al guion antes de decir cuál de los dos. Si llega, lo quita
        // InterpretarBusqueda.
        // De un archivo pedido con un NUL en lo primero que lee, rg da «binary file matches»; con contexto y alguna línea delante de la
        // coincidencia, nada, y sale con 1 (medido con rg 13 a 16). Si con contexto no encuentra nada, se busca otra vez sin él (en un
        // archivo corriente: un FIFO no se puede leer dos veces).
        private static string BuscarConRg(string comun, string modo, string contexto, string buscado, string ruta, long lineasHead, bool isContar)
        {
            if (isContar)
                return PlantillaBash.Crear($$"""
                    contados < <(rg {{comun}} {{modo}} --color never {{buscado}}; printf '\0:%s\n' "$?")
                    [ ! -d {{ruta}} ] || nombrar rg {{comun}} -l --null --binary {{buscado}} | avisar_binarios
                    """);

            string sinContexto = contexto.Length == 0 ? string.Empty : $"[ \"$rc\" != 1 ] || [ ! -f {ruta} ] || {{ rg {comun} {modo} --color never {buscado}; rc=$?; }}; ";
            return PlantillaBash.Crear($$"""
                { rg {{comun}} {{modo}}{{contexto}} --color never {{buscado}}; rc=$?; {{sinContexto}}trap '' PIPE; printf '\0' 2>/dev/null || exit $(( rc == 2 ? 142 : 141 )); exit "$rc"; } | head -n {{lineasHead}}
                rc=${PIPESTATUS[0]}
                if [ "$rc" = 142 ]; then
                  rc=2
                elif [ -d {{ruta}} ] && [ "$rc" != 141 ]; then
                  while IFS= read -r -d '' r; do vistos[$r]=1; done < <(pasada rg {{comun}} -l --null {{buscado}})
                  if [ "$r" = . ]; then nombrar rg {{comun}} -l --null --binary {{buscado}}; else printf +; fi | avisar_binarios
                fi
                """);
        }

        // modo: las opciones de las líneas (-m y el contexto); m: el máximo por archivo; buscado: la sintaxis y el patrón;
        // directorio: la ruta con la barra final.
        private static string BuscarConGrepGnu(string exclusiones, string modo, int m, int contexto, int limite, string buscado, string ruta, string directorio, long lineasHead, bool isContar)
        {
            string enArbol = $"{exclusiones} {buscado} -- {directorio}";
            string nombres = $"nombrar grep -rlsZ --line-buffered {enArbol}";
            // Un archivo pedido, según lo que dice su recuento (c): 0, casa y no lleva un NUL antes de lo contado; 1, no casa o lo
            // lleva, y entonces decide si casa buscado también detrás del NUL (b0, b1; con otro código no se sabe, y se dice). Con
            // cualquier otro no se ha contado (124 o 143, no dio tiempo: 143 es el del 'timeout' de busybox, que hace exec de la orden y la
            // mata con TERM; 127, no hay 'timeout'; 2 o una señal, grep falló), y salen todas sus líneas. Uno que no es un archivo
            // corriente (un FIFO, un dispositivo) se lee una sola vez, así que tampoco se cuenta antes ni se busca otra vez detrás de un NUL:
            // va todo con -a y tope de memoria, también su recuento.
            string recuento = isContar
                ? $"if [ -f {ruta} ]; then n=$(grep -csI {buscado} -- {ruta}); else n=$(con_tope grep -csa {buscado} -- {ruta}); fi; c=$?"
                : $"c=; [ ! -f {ruta} ] || {{ n=$(con_tope timeout {SegundosRecuentoBusqueda} grep -csI -m {m + contexto} {buscado} -- {ruta} 2>/dev/null); c=$?; }}";
            string lineasDelNul = isContar ? string.Empty : $"escribir I {ruta} | head -n {lineasHead}; ";
            string sinNul = isContar
                ? PlantillaBash.Crear($$"""
                    *) [ "${n:-0}" = 0 ] || printf '%s\0%s\n' {{ruta}} "$n"; rc=$c ;;
                    """)
                : PlantillaBash.Crear($$"""
                    *) escribir a {{ruta}} | head -n {{lineasHead}}; rc=${PIPESTATUS[0]}; case $c$rc in 01|02) printf '%s\0' {{ruta}} | avisar_binarios ;; esac ;;
                    """);
            string pedido = PlantillaBash.Crear($$"""
                {{recuento}}
                rc=1
                [ "$c" != 1 ] || [ ! -f {{ruta}} ] || { e=$(con_tope grep -ls {{buscado}} -- {{ruta}} 2>&1 >/dev/null); c=b$?; }
                case $c in
                  b0) {{lineasDelNul}}printf '%s: binary file matches\n' {{ruta}}; rc=0 ;;
                  b1) [ -z "$e" ] || printf '%s\n' "$e" >&2 ;;
                  b*) printf '?' | avisar_binarios ;;
                  {{sinNul}}
                esac
                """);
            string enDirectorio = isContar
                ? PlantillaBash.Crear($$"""
                    contados < <(grep -rcIHsZ {{enArbol}}; printf '\0:%s\n' "$?")
                    {{nombres}} | avisar_binarios
                    """)
                : PlantillaBash.Crear($$"""
                    {
                      {
                        grep -rlsIZ --line-buffered {{enArbol}} | buscar | head -n {{lineasHead}} >&3
                        e=("${PIPESTATUS[@]}")
                        [ "${e[1]}" != 141 ] || printf -
                        exit $(( e[1] ? e[1] : e[0] ))
                      } 4>&1 | avisar_binarios
                      rc=${PIPESTATUS[0]}
                    } 3>&1
                    """);
            return PlantillaBash.Crear($$"""
                con_tope() ( ulimit -v {{KibMemoriaGrep}} 2>/dev/null; exec "$@" )
                {{(isContar ? string.Empty : FuncionesLineasGrep(modo, m, contexto, limite, buscado, nombres, lineasHead))}}
                if [ -d {{ruta}} ]; then
                  {{enDirectorio}}
                else
                  {{pedido}}
                fi
                """);
        }

        // nombres: la orden que busca los nombres, que va detrás de la última línea.
        private static string FuncionesLineasGrep(string modo, int m, int contexto, int limite, string buscado, string nombres, long lineasHead) => PlantillaBash.Crear($$"""
            # Las líneas de unos archivos, con -a o con -I ($1); lo que grep escriba como error, en 'e'. 141 si head cerró, también con
            # SIGPIPE ignorado (grep sale con 2 y lo dice; el 2.20, sin la causa). 'saltar': los de un directorio que ya no son archivos
            # corrientes (un FIFO pedido, en cambio, se lee).
            escribir() {
              local c
              [ $# -gt 1 ] || return 0
              e=$(con_tope grep -nHs${1}Z --line-buffered ${saltar-} {{modo}} {{buscado}} -- "${@:2}" 2>&1 >&5)
              c=$?
              case $e in *'Broken pipe'|*'write error') c=141 ;; ?*) printf '%s\n' "$e" >&2 ;; esac
              return "$c"
            } 5>&1
            # Las de los archivos de la lista, que llega por la entrada. Los que se nombran, por el descriptor 4. Con LC_ALL=C, ${#r} son
            # bytes; sin exportar, grep sigue en el idioma del servidor. '+x' porque local hereda la exportación de una cuenta que la tiene
            # exportada y vacía.
            buscar() {
              local r n c e plazo bytes lote texto otros resto=() fin= sale=0 hechas=0 saltar='-D skip'
              local +x LC_ALL=C
              local -A lineas
              while [ -z "$fin" ] || [ "${#resto[@]}" != 0 ]; do
                lote=("${resto[@]:0:1}") resto=("${resto[@]:1}") texto=() otros=() lineas=() bytes=0
                [ "${#lote[@]}" != 0 ] || while [ "${#lote[@]}" -lt {{limite + 2}} ] && [ "$bytes" -lt {{MaxBytesLoteBusqueda}} ]; do
                  [ "$bytes" = 0 ] || read -t 0 || break
                  IFS= read -r -d '' r || { fin=1; break; }
                  vistos[$r]=1 bytes=$(( bytes + ${#r} ))
                  if [ -f "$r" ]; then lote+=("$r"); else otros+=("$r"); fi
                done
                # Con las líneas que llenan head ya no se cuenta. Un recuento que se deja a medias sigue hasta su plazo: no puede
                # quedarse con ningún descriptor, o retendría la respuesta.
                c=124 plazo=$(( hechas < {{lineasHead}} ? {{SegundosRecuentoBusqueda}} - SECONDS : 0 ))
                [ "${#lote[@]}" = 0 ] || [ "$plazo" -lt 1 ] || while [ "$hechas" -lt {{lineasHead}} ] && IFS= read -r -d '' r && IFS= read -r n; do
                  case $n in *:*) c=${n#*:} ;; *) lineas[$r]=$n hechas=$(( hechas + (n < {{m}} ? n : {{m}}) )) ;; esac
                done < <(exec </dev/null 2>/dev/null 3>&- 4>&-; con_tope timeout "$plazo" grep -cHsIZ --line-buffered $saltar {{(contexto > 0 ? $"-C {contexto} " : string.Empty)}}-m {{m + contexto}} {{buscado}} -- "${lote[@]}"; printf '\0:%s\n' "$?")
                for r in "${lote[@]}"; do
                  case ${lineas[$r]-x$c}/${#lote[@]} in
                    0/*) otros+=("$r") ;;
                    [1-9]*|x124/1|x127/1|x143/1) texto+=("$r") ;;
                    */1) otros+=("$r") sale=2 ;;
                    *) resto+=("$r") ;;
                  esac
                done
                escribir a "${texto[@]}"
                c=$?
                case $c in 0|1) ;; 141) return 141 ;; *) sale=2 ;; esac
                # Con el 1 no ha salido ninguna línea, y de los que ya no son archivos corrientes, tampoco. Si grep no acaba, pudo no llegar
                # a cualquiera del lote: ya han dado las suyas, y se nombran nada más. No si solo calla (-s) que uno ya no está.
                [ "$c$e" != 2 ] || for r in "${texto[@]}"; do [ -f "$r" ] || c=0; done
                for r in "${texto[@]}"; do
                  if [ "$c" = 1 ] || [ ! -f "$r" ]; then otros+=("$r"); elif [ "$c" != 0 ]; then printf '%s\0' "$r" >&4; fi
                done
                [ "${#otros[@]}" = 0 ] || printf '%s\0' "${otros[@]}" >&4
                escribir I "${otros[@]}"
                [ $? != 141 ] || return 141
              done
              {{nombres}} >&4
              return $sale
            }
            """);

        // El aviso de los archivos que casan y no salen enteros: '<total>' y, detrás, '+' (no se acabó de buscarlos: puede haber otros)
        // o '?' (el archivo pedido no se pudo comprobar); tras el salto, los primeros nombres terminados en NUL.
        private static string DescribirBinarios(string seccion, HashSet<string>? ids)
        {
            // El total lo escribe el propio script (avisar_binarios); si no es un número limpio que quepa en long, no se calla: el aviso
            // sale con el total marcado.
            int finTotal = seccion.IndexOf('\n', StringComparison.Ordinal);
            string totalTexto = finTotal < 0 ? seccion : seccion[..finTotal];
            if (totalTexto == "0?")
                return "[No se pudo comprobar si el archivo casa: el grep del servidor falló al buscar en él como binario (p. ej., sin memoria para un tramo muy largo de ceros). Para verlo, ssh_read_file.]\n";

            bool isSinAcabar = totalTexto.EndsWith('+');
            ReadOnlySpan<char> cifras = isSinAcabar ? totalTexto.AsSpan(0, totalTexto.Length - 1) : totalTexto;
            long? total = IsSoloCifras(cifras) ? LeerEntero(cifras) : null;
            StringBuilder texto = new();
            if (total != 0)
            {
                string[] nombres = SepararNombres(finTotal < 0 ? string.Empty : seccion[(finTotal + 1)..]);
                bool isUno = total == 1;
                _ = total is null
                    ? texto.Append("[Archivos que casan con el patrón y pueden faltarles líneas [total ilegible: ").Append(Marcar(totalTexto)).Append("]: ")
                    : texto.Append(CultureInfo.InvariantCulture, $"[{total} {(isUno ? "archivo casa con el patrón y pueden faltarle líneas" : "archivos casan con el patrón y pueden faltarles líneas")}: ");
                for (int i = 0; i < nombres.Length; i++)
                {
                    if (i > 0)
                        _ = texto.Append(", ");
                    AnotarId(ids, nombres[i]);
                    EscaparNombre(texto, nombres[i]);
                }

                if (total > nombres.Length)
                    _ = texto.Append(CultureInfo.InvariantCulture, $" (y {total - nombres.Length} más)");
                _ = texto.Append(isUno
                    ? ". Es binario (lleva un byte NUL: como mucho sale lo de antes, y contar=true no lo cuenta), cambió durante la búsqueda o el motor falló antes de acabarlo. Para verlo, ssh_read_file.]\n"
                    : ". Son binarios (llevan un byte NUL: como mucho sale lo de antes, y contar=true no los cuenta), cambiaron durante la búsqueda o el motor falló antes de acabarlos. Para verlos, ssh_read_file.]\n");
            }

            if (isSinAcabar)
                _ = texto.Append("[Puede haber ").Append(total == 0 ? string.Empty : "otros ").Append(CultureInfo.InvariantCulture, $"archivos binarios que casan con el patrón y no se nombran: no se acabó de buscarlos (se llegó al límite, más de {SegundosNombresBusqueda} s, un error o un programa que falta en el servidor). Para acotar, un subdirectorio o extension.]\n");
            return texto.ToString();
        }
    }
}
