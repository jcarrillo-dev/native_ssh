using System.Globalization;
using System.Text;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Transferencia;

namespace NativeSsh.Herramientas
{
    // Scripts de ssh_upload_file y ssh_download_file. Van por canales exec propios (nunca por el shell ni por
    // ssh_exec): cada valor del usuario se escapa (Escapar) y los números los pone native_ssh. Con bash, como el resto de
    // scripts; las herramientas del servidor que usan existen en GNU coreutils y en busybox (dd, wc, head, stat -c, find
    // -mmin, truncate, id). La suma: sha256sum o, si no está, 'busybox sha256sum'; sin ninguna, 'ninguna' y la respuesta lo
    // dice (nunca se da por verificado).
    // Líneas de salida que interpreta native_ssh (InterpretarScript): "D <directorio>", "P <bytes> <nombre>", "H <suma>",
    // "S <bytes>", "W <sha256>", "T <trozo> <bytes> <sha256>".
    public sealed partial class HerramientasSsh
    {
        // leer_tramo ARCHIVO DESDE BYTES: escribe en su salida BYTES bytes del archivo desde DESDE (múltiplo de 64 KiB). dd
        // salta con lseek (skip=) y lee bloques llenos (iflag=fullblock, en GNU coreutils y en busybox: count= cuenta entonces
        // bloques enteros y no lecturas); 'head -c' corta en bytes. El resultado no
        // depende de cómo llegue SIGPIPE (el proceso de pruebas de .NET y algunos sshd lanzan los hijos con SIGPIPE ignorado, y
        // bash no puede restaurarlo): con SIGPIPE ignorado, el dd que escribe cuando head ya tiene sus bytes recibe EPIPE y
        // sale con 1, como si hubiera fallado la lectura (9 de 200 lecturas fallaban así).
        // - Antes de dd, el archivo se abre ': < archivo': uno que no existe o no se puede leer da su propio error («no se pudo
        //   leer el archivo de origen») y no un trozo corto que acabaría en «está cambiando».
        // - Con iflag=fullblock, tras head se vacía lo que queda (cat > /dev/null; menos de 64 KiB por count=): dd nunca escribe
        //   en una tubería cerrada, así que su código vuelve a ser fiable y solo vale 0 (un fallo de lectura a mitad sigue
        //   siendo un error). El código de head se comprueba primero (PIPESTATUS[1] es el de 'head && cat'; el script es
        //   siempre bash, también en servidores con busybox): si head no pudo entregar (se cerró la salida), el error es suyo.
        // - Sin iflag=fullblock, dd lee sin count= hasta el final del archivo y vaciarlo costaría el resto del archivo: acaba
        //   por SIGPIPE o por EPIPE en casi todos los trozos y su código no se juzga (solo el de head). Un fallo de lectura a
        //   mitad deja un trozo corto: un trozo con otro tamaño o sha256 no se da por bueno, se repite.
        internal static readonly string DefinicionLeerTramo = """
            leer_tramo() {
              local estado
              if ! { : < "$1"; } 2>/dev/null; then
                printf 'Error: no se pudo leer el archivo de origen %s (no existe o no se puede leer).\n' "$1" >&2
                return 3
              fi
              if command dd if=/dev/null of=/dev/null iflag=fullblock count=0 2>/dev/null; then
                command dd if="$1" bs=65536 skip=$(( $2 / 65536 )) count=$(( ($3 + 65535) / 65536 )) iflag=fullblock 2>/dev/null | ( command head -c "$3" && command cat > /dev/null )
                estado=("${PIPESTATUS[@]}")
              else
                command dd if="$1" bs=65536 skip=$(( $2 / 65536 )) 2>/dev/null | command head -c "$3"
                estado=(0 "${PIPESTATUS[1]}")
              fi
              [ "${estado[1]}" = 0 ] || { printf 'Error: head no pudo copiar el tramo de %s (código %s).\n' "$1" "${estado[1]}" >&2; return 3; }
              [ "${estado[0]}" = 0 ] || { printf 'Error: no se pudo leer el archivo de origen %s (dd terminó con el código %s: falló la lectura).\n' "$1" "${estado[0]}" >&2; return 3; }
              return 0
            }
            """.ReplaceLineEndings("\n");

        // sumas_trozos lee cada trozo con leer_tramo (bytes, no lecturas; un dd que falla da su error y el script sale con 7).
        // Va después de DefinicionLeerTramo: los campos estáticos de un archivo se
        // inicializan en su orden.
        internal static readonly string DefinicionSumas = DefinicionLeerTramo + "\n" + """
            suma() {
              if command -v sha256sum >/dev/null 2>&1; then
                command sha256sum
              elif command -v busybox >/dev/null 2>&1 && command busybox sha256sum </dev/null >/dev/null 2>&1; then
                command busybox sha256sum
              else
                return 9
              fi
            }
            herramienta_suma() {
              local h p
              if command -v sha256sum >/dev/null 2>&1; then
                h=sha256sum
              elif command -v busybox >/dev/null 2>&1 && command busybox sha256sum </dev/null >/dev/null 2>&1; then
                h=busybox
              else
                echo ninguna
                return 0
              fi
              p=$(printf abc | suma 2>/dev/null)
              case $p in
                ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad*) echo "$h" ;;
                *) echo invalida ;;
              esac
            }
            suma_invalida() {
              printf 'Error: el sha256sum del servidor no es válido: no da el sha256 correcto de una prueba conocida (la cadena abc), así que no se puede comprobar nada de lo transferido. No se transfiere nada; arregla o quita ese sha256sum (o el applet de busybox).\n' >&2
              exit 8
            }
            sumas_trozos() {
              local i=0 desde=0 l s
              while [ "$desde" -lt "$2" ]; do
                l=$(( $2 - desde ))
                [ "$l" -gt "$3" ] && l=$3
                s=$(set -o pipefail; leer_tramo "$1" "$desde" "$l" | suma) || return 1
                printf 'T %s %s %s\n' "$i" "$l" "${s%% *}"
                i=$(( i + 1 ))
                desde=$(( desde + $3 ))
              done
              return 0
            }
            """.ReplaceLineEndings("\n");

        // Prepara una subida: comprueba lo que se puede del destino sin sudo (un directorio o, sin sobrescribir, un archivo
        // que ya existe: falla antes de subir nada; con sudo lo vuelve a comprobar la colocación), asegura el directorio de
        // temporales (<prefijo>-<usuario>/subidas, 0700 y del usuario, como el de guardarSalida), barre los temporales viejos
        // (barrer: los que llevan más de 'minutos' sin tocarse) y lista los que quedan, y deja el temporal de este destino
        // listo: si no es un archivo regular propio con un solo enlace se borra (un enlace duro lo compartiría con otro
        // archivo, que se escribiría al reanudar), si es más largo que el origen se recorta, y si no existe se crea vacío y
        // 0600. Da la suma disponible, el tamaño del temporal y el sha256 de cada trozo que ya tiene. Sin suma no se
        // reaprovecha nada: se vacía.
        // isComprobarDestino=false (ssh_write_file con un contenido volcado): no mira el destino; lo comprueba la colocación,
        // con los mensajes de ssh_write_file y en el directorio de trabajo de la sesión.
        // idMarca: el nonce de la petición (CrearIdMarca), que va en la línea 'D <idMarca> <directorio>': por el shell (MaxSessions 1)
        // un trabajo de fondo del perfil puede escribir en la salida de la orden, e InterpretarScript solo toma la línea con él.
        // isEscribirEntrada (ssh_write_file con un contenido volcado de un solo trozo): además, escribe la entrada del canal
        // en el temporal (que es nuevo: su nombre es propio de la escritura) y da su tamaño (otra línea 'S', que es la que
        // cuenta) y su sha256 ('W'): preparar, subir y comprobar en un solo canal exec, en lugar de tres idas y vueltas.
        internal static string ConstruirScriptPrepararSubida(string ruta, string prefijo, string nombreParcial, long total, int tamanoTrozo, bool isSobrescribir, bool isBarrer, int minutos, bool isComprobarDestino = true, bool isEscribirEntrada = false, string? idMarca = null) => PlantillaBash.Crear($$"""
            {{DefinicionSumas}}
            destino={{Escapar(ruta)}}
            total={{total.ToString(CultureInfo.InvariantCulture)}}
            trozo={{tamanoTrozo.ToString(CultureInfo.InvariantCulture)}}
            if [ {{(isComprobarDestino ? "1" : "0")}} = 1 ] && [ -d "$destino" ]; then
              printf 'Error: la ruta de destino es un directorio: %s. Indica la ruta completa del archivo.\n' "$destino" >&2
              exit 3
            fi
            if [ {{(isComprobarDestino ? "1" : "0")}} = 1 ] && [ {{(isSobrescribir ? "1" : "0")}} != 1 ] && { [ -e "$destino" ] || [ -L "$destino" ]; }; then
              printf 'Error: el archivo ya existe: %s. Especifica overwrite=true para sobrescribirlo. No se ha subido nada.\n' "$destino" >&2
              exit 4
            fi
            propio() { [ ! -L "$1" ] && [ -d "$1" ] && [ -O "$1" ] && case $(LC_ALL=C command ls -ld -- "$1" 2>/dev/null) in 'drwx------ '*|'drwx------. '*) true ;; *) false ;; esac; }
            u=$(command id -un 2>/dev/null)
            case $u in
              ''|*/*|.|..) printf 'Error: no se pudo saber el nombre del usuario en el servidor (id -un) para el directorio de temporales.\n' >&2; exit 5 ;;
            esac
            padre={{Escapar(Path.GetDirectoryName(prefijo)?.Replace('\\', '/') ?? "/")}}
            if ! [ -k "$padre" ] && ! [ -O "$padre" ]; then
              printf 'Error: %s no tiene el bit sticky ni es tuyo: no se guardan ahí los temporales de subida.\n' "$padre" >&2
              exit 5
            fi
            base={{Escapar(prefijo)}}-$u
            dir=$base/subidas
            for d in "$base" "$dir"; do
              if command mkdir -m 700 -- "$d" 2>/dev/null; then
                command chmod -- 700 "$d" 2>/dev/null || { printf 'Error: el directorio de temporales de subida %s no se pudo dejar en 0700. No se ha subido nada.\n' "$d" >&2; exit 5; }
              fi
              if ! propio "$d"; then
                if [ ! -L "$d" ] && [ -d "$d" ] && [ -O "$d" ]; then
                  case $(LC_ALL=C command ls -ld -- "$d" 2>/dev/null) in
                    ??????????+*) printf 'Error: el directorio de temporales de subida %s es tuyo pero no es solo tuyo: tiene una ACL (la marca + de ls -l), que chmod no quita. Quítala con setfacl -b %s (y chmod 700 %s) y vuelve a intentarlo. No se ha subido nada.\n' "$d" "$d" "$d" >&2 ;;
                    *) printf 'Error: el directorio de temporales de subida %s es tuyo pero no es solo tuyo (debe tener permisos 0700, sin ACL): corrígelo con chmod 700 %s y vuelve a intentarlo. No se ha subido nada.\n' "$d" "$d" >&2 ;;
                  esac
                else
                  printf 'Error: el directorio de temporales de subida %s no es un directorio de tu usuario (es de otro usuario o un enlace): no se usa, y en un directorio con el bit sticky como /var/tmp solo su dueño o root pueden quitarlo. Pide a quien administra el servidor que lo quite; native_ssh no tiene otra ruta para los temporales de subida. No se ha subido nada.\n' "$d" >&2
                fi
                exit 5
              fi
            done
            {{(idMarca is null ? "printf 'D %s\\n' \"$dir\"" : $"printf 'D %s %s\\n' {Escapar(idMarca)} \"$dir\"")}}
            {{(isBarrer ? $"command find \"$dir\" -maxdepth 1 -type f -name '*.parcial' -mmin +{minutos.ToString(CultureInfo.InvariantCulture)} -exec rm -f {{}} \\; 2>/dev/null" : ":")}}
            p=$dir/{{Escapar(nombreParcial)}}
            for f in "$dir"/*.parcial; do
              { [ -f "$f" ] && [ ! -L "$f" ] && [ "$f" != "$p" ]; } || continue
              n=$(command wc -c < "$f" 2>/dev/null) || continue
              printf 'P %s %s\n' "$(( n ))" "${f##*/}"
            done
            if [ -e "$p" ] || [ -L "$p" ]; then
              if [ -L "$p" ] || [ ! -f "$p" ] || [ ! -O "$p" ] || [ "$(command stat -c %h -- "$p" 2>/dev/null)" != 1 ]; then
                command rm -f -- "$p" || { printf 'Error: no se pudo borrar el temporal %s, que no es un archivo propio con un solo enlace.\n' "$p" >&2; exit 6; }
              fi
            fi
            h=$(herramienta_suma)
            [ "$h" = invalida ] && suma_invalida
            printf 'H %s\n' "$h"
            if [ -f "$p" ]; then
              tam=$(command wc -c < "$p") || exit 6
              tam=$(( tam ))
              if [ "$h" = ninguna ]; then
                : > "$p" || exit 6
                tam=0
              elif [ "$tam" -gt "$total" ]; then
                command truncate -s "$total" -- "$p" 2>/dev/null || : > "$p" || exit 6
                tam=$(command wc -c < "$p") || exit 6
                tam=$(( tam ))
              fi
            else
              (umask 077; set -C; : > "$p") || { printf 'Error: no se pudo crear el temporal de subida %s.\n' "$p" >&2; exit 6; }
              tam=0
            fi
            command chmod -- 600 "$p" 2>/dev/null || { printf 'Error: el temporal de subida %s no se pudo dejar en 0600. No se ha subido nada.\n' "$p" >&2; exit 6; }
            printf 'S %s\n' "$tam"
            if [ "$h" != ninguna ]; then
              sumas_trozos "$p" "$tam" "$trozo" || { printf 'Error: no se pudo calcular el sha256 de los trozos de %s.\n' "$p" >&2; exit 7; }
            fi
            {{(isEscribirEntrada ? EscribirEntradaEnElTemporal : ":")}}
            """);

        // La parte de isEscribirEntrada: la entrada al temporal ($p), su tamaño y su sha256 (sin suma en el servidor, solo el tamaño).
        private static readonly string EscribirEntradaEnElTemporal = """
            command cat > "$p" || { printf 'Error: no se pudo escribir el contenido en el temporal de subida %s.\n' "$p" >&2; exit 6; }
            tam=$(command wc -c < "$p") || exit 6
            printf 'S %s\n' "$(( tam ))"
            if [ "$h" != ninguna ]; then
              s=$(suma < "$p") || { printf 'Error: no se pudo calcular el sha256 de %s.\n' "$p" >&2; exit 7; }
              printf 'W %s\n' "${s%% *}"
            fi
            """.ReplaceLineEndings("\n");

        // Comprueba un archivo del servidor (el temporal ya subido, o el origen de una bajada): tamaño, sha256 completo y, con
        // isConTrozos, el de cada trozo. Con isOrigenBajada comprueba antes que es un archivo regular legible (y dice por qué no).
        internal static string ConstruirScriptComprobar(string ruta, int tamanoTrozo, bool isConTrozos, bool isOrigenBajada)
        {
            string comprobaciones = isOrigenBajada
                ? PlantillaBash.Crear($$"""
                    {{DefinicionSinAcceso}}
                    if [ ! -e "$f" ]; then
                      sin_acceso "$f" && exit 3
                      printf 'Error: no existe el archivo: %s\n' "$f" >&2
                      exit 3
                    fi
                    if [ -d "$f" ]; then
                      printf 'Error: la ruta es un directorio: %s. Solo se bajan archivos.\n' "$f" >&2
                      exit 3
                    fi
                    if [ ! -f "$f" ]; then
                      printf 'Error: %s no es un archivo regular (es una FIFO, un socket o un dispositivo): no se baja.\n' "$f" >&2
                      exit 3
                    fi
                    if [ ! -r "$f" ]; then
                      printf 'Error: sin permiso de lectura para %s (ssh_download_file no usa sudo).\n' "$f" >&2
                      exit 3
                    fi
                    """)
                : string.Empty;
            return PlantillaBash.Crear($$"""
                {{DefinicionSumas}}
                f={{Escapar(ruta)}}
                {{comprobaciones}}
                tam=$(command wc -c < "$f") || exit 6
                tam=$(( tam ))
                h=$(herramienta_suma)
                [ "$h" = invalida ] && suma_invalida
                printf 'H %s\n' "$h"
                printf 'S %s\n' "$tam"
                [ "$h" = ninguna ] && exit 0
                s=$(suma < "$f") || { printf 'Error: no se pudo calcular el sha256 de %s.\n' "$f" >&2; exit 7; }
                printf 'W %s\n' "${s%% *}"
                {{(isConTrozos ? "sumas_trozos \"$f\" \"$tam\" " + tamanoTrozo.ToString(CultureInfo.InvariantCulture) + " || exit 7" : ":")}}
                """);
        }

        // Escribe la entrada del canal en el temporal a partir del bloque 'bloque' (64 KiB), sin truncarlo. SIN count: dd
        // termina cuando native_ssh cierra la entrada al acabar el trozo; leyendo de una tubería puede recibir lecturas cortas,
        // y sin count se escriben seguidas (count contaría lecturas, no bytes; medido con busybox 1.37: idéntico con escrituras
        // de 1–7 KiB y pausas).
        internal static string ConstruirScriptEscribirTrozo(string parcial, long desde) => PlantillaBash.Crear($$"""
            command dd of={{Escapar(parcial)}} bs=65536 seek={{(desde / TrozosTransferencia.Bloque).ToString(CultureInfo.InvariantCulture)}} conv=notrunc 2>/dev/null || { printf 'Error: dd no pudo escribir el trozo en el temporal de subida.\n' >&2; exit 1; }
            """);

        internal static string ConstruirScriptLeerTrozo(string ruta, long desde, long longitud) => PlantillaBash.Crear($$"""
            {{DefinicionLeerTramo}}
            leer_tramo {{Escapar(ruta)}} {{desde.ToString(CultureInfo.InvariantCulture)}} {{longitud.ToString(CultureInfo.InvariantCulture)}} || exit 3
            """);

        // El código con que sale el script que borra un temporal si su rm falla: el temporal sigue ahí. Con otro (el del lanzador,
        // el de 'timeout'), no se sabe.
        private const int CodigoBorradoFallido = 1;

        internal static string ConstruirScriptBorrar(string ruta) => PlantillaBash.Crear($$"""
            command rm -f -- {{Escapar(ruta)}} || exit {{CodigoBorradoFallido}}
            """);

        // Lo que devuelven los scripts de la transferencia.
        internal sealed class InformeScript
        {
            public string? Directorio { get; set; }
            public string Suma { get; set; } = "ninguna";
            public long Tamano { get; set; } = -1;

            // Lo que traía una línea S cuyo tamaño no es un número (Tamano sigue en -1): los mensajes lo dan tal como llegó.
            public string? TamanoIlegible { get; set; }

            // El sha256 del archivo y el de cada trozo, en bytes (los 32 del resumen), nunca en un string: el de un contenido
            // volcado (ssh_write_file) no sale en la respuesta, y un string no se puede borrar. Un trozo cuyo sha256 no son 64
            // hexadecimales en minúscula lleva uno vacío, que no cuadra con ninguno (fallo cerrado, como antes el texto distinto).
            public byte[]? Sha256 { get; set; }
            public Dictionary<int, (long Bytes, byte[] Sha256)> Trozos { get; } = [];

            // El sha256 del archivo como lo escribe sha256sum, para los mensajes que lo dan (los de ssh_upload_file y
            // ssh_download_file, que lo llevan en su respuesta).
            public string? Sha256Hex => Sha256 is null ? null : Convert.ToHexStringLower(Sha256);

            // Los sha256 que trajo el script, a cero.
            public void Borrar()
            {
                if (Sha256 is not null)
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(Sha256);
                foreach ((long _, byte[] sha256) in Trozos.Values)
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(sha256);
            }
            public List<(long Bytes, string Nombre)> Parciales { get; } = [];

            public bool HasSuma => !string.Equals(Suma, "ninguna", StringComparison.Ordinal);

            // La herramienta de la suma (sha256sum, busybox, ninguna, invalida) como la citan los mensajes: escapada como el demás
            // texto del servidor, al citarla (tapada antes con el contexto del momento). HasSuma decide sobre la de tal como llegó.
            public string SumaVisible => EscaparTextoServidor(Suma);

            // El tamaño para un mensaje: el número, lo que llegó si no lo era (texto del servidor: escapado), o que no llegó.
            public string DescribirTamano() => Tamano >= 0
                ? $"{Tamano.ToString(CultureInfo.InvariantCulture)} bytes"
                : TamanoIlegible is null ? "ningún tamaño" : $"un tamaño ilegible ('{EscaparTextoServidor(TamanoIlegible)}')";
        }

        // idMarca: el nonce con que el script de preparación da el directorio de temporales ('D <idMarca> <directorio>'); solo
        // cuenta la primera línea D con él (las demás, p. ej. de un perfil que escribe en la salida de la orden, no). Sin él, la
        // línea 'D <directorio>' de siempre.
        internal static InformeScript InterpretarScript(string salida, string? idMarca = null) =>
            InterpretarScript(Encoding.UTF8.GetBytes(salida), idMarca);

        // Sobre los bytes de la salida, línea a línea: las del sha256 (W, T) no pasan por ningún string.
        internal static InformeScript InterpretarScript(ReadOnlySpan<byte> salida, string? idMarca = null)
        {
            InformeScript informe = new();
            while (!salida.IsEmpty)
            {
                int salto = salida.IndexOf((byte)'\n');
                ReadOnlySpan<byte> bytesLinea = salto < 0 ? salida : salida[..salto];
                salida = salto < 0 ? [] : salida[(salto + 1)..];

                // Flujo normal: lo que no tiene la forma '<letra> <valor>' no es del script (p. ej. lo que escriba el perfil).
                if (bytesLinea.Length < 3 || bytesLinea[1] != (byte)' ')
                    continue;

                ReadOnlySpan<byte> bytesResto = bytesLinea[2..];
                if (bytesLinea[0] == (byte)'W')
                {
                    if (TryLeerSha256(bytesResto, out byte[] sha256))
                        informe.Sha256 = sha256;
                    continue;
                }

                if (bytesLinea[0] == (byte)'T')
                {
                    InterpretarTrozo(informe, bytesResto);
                    continue;
                }

                string linea = Encoding.UTF8.GetString(bytesLinea);
                string resto = linea[2..];
                switch (linea[0])
                {
                    case 'D' when idMarca is null:
                        informe.Directorio = resto;
                        break;
                    case 'D' when informe.Directorio is null && resto.Length > idMarca.Length + 1 && resto.StartsWith(idMarca, StringComparison.Ordinal) && resto[idMarca.Length] == ' ':
                        informe.Directorio = resto[(idMarca.Length + 1)..];
                        break;
                    case 'H':
                        informe.Suma = resto;
                        break;
                    case 'S':
                        if (long.TryParse(resto, NumberStyles.None, CultureInfo.InvariantCulture, out long tamano))
                            informe.Tamano = tamano;
                        else
                        {
                            // No se descarta: los mensajes del tamaño lo dan (DescribirTamano).
                            DepuracionInterna.Escribir($"línea S ilegible: '{linea}'");
                            informe.TamanoIlegible = resto;
                        }

                        break;
                    case 'P':
                        int espacio = resto.IndexOf(' ', StringComparison.Ordinal);
                        if (espacio > 0 && long.TryParse(resto.AsSpan(0, espacio), NumberStyles.None, CultureInfo.InvariantCulture, out long ocupa))
                            informe.Parciales.Add((ocupa, resto[(espacio + 1)..]));
                        else
                            // No se anota: una línea así no es del script (la suya lleva el tamaño de wc), y anotarla listaría en
                            // ssh_status un temporal que no existe.
                            DepuracionInterna.Escribir($"línea P ilegible, no se anota: '{linea}'");
                        break;
                    default:
                        break;
                }
            }

            return informe;
        }

        // Una línea T: '<índice> <bytes> <sha256>', tres campos separados por un espacio. Un trozo ilegible cuenta como no
        // comprobado: se vuelve a enviar o a pedir (fallo cerrado). De la línea solo va a la traza su longitud: lleva un sha256.
        private static void InterpretarTrozo(InformeScript informe, ReadOnlySpan<byte> resto)
        {
            int primero = resto.IndexOf((byte)' ');
            int segundo = primero < 0 ? -1 : resto[(primero + 1)..].IndexOf((byte)' ');
            ReadOnlySpan<byte> sha256 = segundo < 0 ? [] : resto[(primero + 1 + segundo + 1)..];
            if (segundo < 0 || sha256.Contains((byte)' ')
                || !int.TryParse(resto[..primero], NumberStyles.None, CultureInfo.InvariantCulture, out int indice)
                || !long.TryParse(resto.Slice(primero + 1, segundo), NumberStyles.None, CultureInfo.InvariantCulture, out long bytes))
            {
                DepuracionInterna.Escribir($"línea T ilegible ({resto.Length} bytes), el trozo cuenta como no comprobado");
                return;
            }

            informe.Trozos[indice] = (bytes, TryLeerSha256(sha256, out byte[] leido) ? leido : []);
        }

        // Un sha256 tal como lo escribe sha256sum: 64 hexadecimales en minúscula. Lo demás (vacío, '-', un error) no cuenta.
        private static bool TryLeerSha256(ReadOnlySpan<byte> texto, out byte[] sha256)
        {
            sha256 = [];
            if (texto.Length != 64 || texto.ContainsAnyExcept(Hexadecimales))
                return false;

            // Fijado, como el del archivo local (TrozosTransferencia.Calcular): InformeScript.Borrar lo pone a cero.
            sha256 = GC.AllocateUninitializedArray<byte>(32, pinned: true);
            return Convert.FromHexString(texto, sha256, out _, out _) == System.Buffers.OperationStatus.Done;
        }

        private static readonly System.Buffers.SearchValues<byte> Hexadecimales = System.Buffers.SearchValues.Create("0123456789abcdef"u8);

        // El nombre del temporal de subida de un destino: el sha256 de la clave de la sesión y la ruta resuelta. El mismo
        // destino reanuda aunque cambie el origen (se reenvían solo los trozos distintos).
        internal static string NombreParcialRemoto(string claveSesion, string rutaResuelta) =>
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(claveSesion + "\0" + rutaResuelta)))[..32] + ".parcial";

        // La ruta tal como la ve el servidor: absoluta, o relativa al directorio de trabajo de la sesión (ssh_set_cwd) o, sin
        // él, a $HOME (lo que también toma sftp-server como directorio inicial).
        internal static string ResolverRutaRemota(string ruta, string? directorioTrabajo) =>
            ruta.StartsWith('/') || directorioTrabajo is null ? ruta : directorioTrabajo.TrimEnd('/') + "/" + ruta;
    }
}
