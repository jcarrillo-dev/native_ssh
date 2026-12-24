using System.Runtime.CompilerServices;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        // Exclusión por archivo entre los scripts que lo escriben (ssh_write_file, también con append, y
        // ssh_replace_file_content, en su lectura previa y en su escritura): una restauración en curso tras una interrupción
        // (que sigue sola, ignorando HUP, INT y TERM) no puede pisar ni mezclarse con una escritura posterior.
        // tomar_candado MODO (-x exclusivo, -s compartido): abre "$destino" (ya resuelto) en un descriptor ('candado') que
        // el script mantiene abierto hasta salir, después de su trampa de salida, y toma sobre él un flock sin esperar. Lo
        // abre para leer o, si no puede, para anexar sin truncarlo (flock no depende del modo de apertura): un archivo con
        // permiso de escritura pero no de lectura también se escribe en el sitio (anexado sin sudo mientras una escritura
        // con sudo lo escribe o lo restaura) y necesita el candado. La guarda [ -e ] evita que '>>' cree un archivo que no
        // existe; si desaparece justo entre las dos, '>>' lo crea vacío, que es lo que la escritura haría igualmente. Con
        // 'anexar' no vacío (ssh_write_file con append) lo abre siempre para anexar, creándolo si no existe, y el anexado
        // escribe por ese mismo descriptor: así la comprobación del inodo es la del descriptor por el que se escribe (con
        // un descriptor aparte para anexar, un renombrado encima entre abrir uno y otro dejaba el candado y la comprobación
        // en el archivo nuevo y el anexado en el viejo, ya fuera de la ruta); si no se puede abrir, el error de bash de la misma
        // apertura con una redirección normal, en un subshell, que nombra la ruta y la causa (el de '{candado}>>' nombra en bash
        // 4.2 la variable, «candado: No such file or directory», no la ruta), y 1. Deja
        // en 'estado_candado' (lo anuncia la escritura; ver InformeEscritura): 'tomado'; 'sin_comprobar' (tomado, pero no
        // se pudo comprobar que esté sobre el archivo que sigue en la ruta, ver abajo); 'ninguno' (ninguna herramienta pudo
        // tomarlo: no hay flock, python3 ni perl que funcionen, o el sistema de archivos no admite flock) o 'sin_abrir' (no
        // se pudo abrir ni para leer ni para anexar: sin permiso, o el archivo desapareció entretanto). Con 'ninguno' y
        // 'sin_abrir' se sigue sin exclusión; con ellos y con 'sin_comprobar', la respuesta lo avisa. Si otro proceso lo
        // tiene, da el error y devuelve 1 sin haber tocado nada ('estado_candado' queda en 'ocupado'; si el archivo se
        // sustituyó cada vez que se tomaba, en 'sustituido': la lectura de ssh_replace_file_content sale con su código).
        // - No puede quedar huérfano: un flock pertenece a la descripción de archivo abierta y el núcleo lo suelta al
        //   cerrarse su último descriptor, es decir, al terminar el script y los hijos que lo heredan (también por SIGKILL o
        //   tras caer la conexión, cuando el script acaba su restauración). No se crea ningún archivo de candado (no hace
        //   falta permiso de escritura en el directorio ni hay nada que borrar). Los hijos heredan el descriptor a propósito:
        //   un 'cat' que restaura sigue excluyendo aunque maten al bash del script, hasta que termina él.
        // - Ligado al archivo actual: tras tomarlo, mismo_inodo comprueba que el descriptor y "$destino" son el mismo
        //   archivo (dispositivo e inodo); si entretanto se sustituyó (un renombrado encima), se reintenta, porque el
        //   candado de un inodo que ya no está en la ruta no excluye a nadie. Solo se afirma que se sustituyó si la
        //   comparación se hizo y dio distinto. Si no se puede hacer, se conserva el candado ('sin_comprobar') en vez de
        //   soltarlo: excluye igual a la restauración y a las escrituras en el sitio, que no cambian de inodo (el caso para
        //   el que existe), y lo único que queda sin cubrir es un renombrado encima justo entre abrir y bloquear, la misma
        //   ventana que sin comprobar nada; la respuesta lo dice.
        // - mismo_inodo FD: 0 mismo archivo, 1 distinto, 2 no se puede saber. Con /proc, el '-ef' de bash sobre /dev/fd/FD
        //   (bash lo resuelve en /proc/self/fd/FD). Sin /proc (chroot tipo jailkit, contenedores mínimos), '-ef' sería
        //   siempre falso: se compara dispositivo e inodo de los dos con stat de GNU coreutils ('-' es su entrada estándar,
        //   con fstat; otro stat podría tomar '-' por un nombre de archivo), python3 (os.fstat) o perl (stat del
        //   descriptor). Cada herramienta compara por su cuenta y sale con 0 (mismo) o 3 (distinto): cualquier otro código
        //   es que no funcionó, nunca «distinto». Que la ruta no exista (ENOENT) es «distinto»; cualquier otro fallo al
        //   consultarla (p. ej. sin permiso para atravesar un directorio) es «no se sabe». Por eso un '-ef' falso solo es
        //   «distinto» si la ruta existe; si no, decide la siguiente vía (el '-e' de bash no distingue ENOENT de EACCES), y
        //   sin ninguna, 2: una ruta borrada justo al tomar el candado, en un servidor con /proc pero sin stat de GNU,
        //   python3 ni perl, queda como 'sin_comprobar' en vez de reintentarse. stat de GNU se ejecuta con LC_ALL=C para
        //   reconocer ENOENT por su mensaje.
        // - bloquear FD MODO: flock(1) de util-linux con -E 75 para distinguir «ocupado» (75) de «no funciona» (otro
        //   código); si no, python3 o perl, que toman el flock sobre el descriptor heredado (el candado queda en la
        //   descripción compartida con el bash del script al salir ellos). Una herramienta que no funciona nunca cuenta como
        //   ocupado: se prueba la siguiente. Como último recurso, un flock sin -E (el de busybox, en Alpine sin python3 ni
        //   perl), que sale con 1 tanto si está ocupado como si no funciona: se distinguen porque ocupado no escribe nada,
        //   y solo se usa si antes, una vez por script, sobre un temporal propio, ha tomado un candado libre (0) y, con ese
        //   candado tomado por otra apertura, ha salido con 1 sin escribir nada. Si el sistema de archivos del destino no
        //   admite flock, ese flock escribe su error y cuenta como «no funciona».
        // - Limitaciones: otro programa que tome un flock sobre el archivo también impide escribirlo (el error lo dice). En
        //   NFS, flock se emula con candados fcntl (POSIX, por proceso): el exclusivo exige un descriptor abierto para
        //   escribir, así que con el de solo lectura falla como «no funciona» y se sigue sin exclusión ('ninguno', con el
        //   aviso), y el candado no se hereda igual entre procesos. Abrir el archivo para tomar el candado se ve en inotify
        //   aunque no se escriba nada: OPEN y CLOSE_NOWRITE con el descriptor de lectura, y OPEN y CLOSE_WRITE si se abrió
        //   para anexar (archivo con escritura pero sin lectura, p. ej. 0200, o el anexado), lo que puede despertar a un
        //   programa que vigile el archivo esperando escrituras.
        // Las dos variables de estas funciones se vacían aquí: un perfil puede exportarlas (quien lleva append pone 'anexar' detrás).
        internal static readonly string DefinicionCandado = """
            anexar=; flock_sin_e=
            bloquear() {
              local codigo
              flock -n "$2" -E 75 "$1" 2>/dev/null
              codigo=$?
              { [ "$codigo" = 0 ] || [ "$codigo" = 75 ]; } && return "$codigo"
              python3 -c 'if 1:
                import fcntl, sys
                modo = fcntl.LOCK_SH if sys.argv[2] == "-s" else fcntl.LOCK_EX
                try:
                    fcntl.flock(int(sys.argv[1]), modo | fcntl.LOCK_NB)
                except BlockingIOError:
                    sys.exit(75)' "$1" "$2" 2>/dev/null
              codigo=$?
              { [ "$codigo" = 0 ] || [ "$codigo" = 75 ]; } && return "$codigo"
              perl -MFcntl=:flock -e 'open(my $f, "<&=", $ARGV[0]) or exit 2; flock($f, ($ARGV[1] eq "-s" ? LOCK_SH : LOCK_EX) | LOCK_NB) and exit 0; exit($!{EWOULDBLOCK} ? 75 : 2)' "$1" "$2" 2>/dev/null
              codigo=$?
              { [ "$codigo" = 0 ] || [ "$codigo" = 75 ]; } && return "$codigo"
              bloquear_sin_e "$1" "$2"
            }
            bloquear_sin_e() {
              local prueba uno dos error codigo
              if [ -z "${flock_sin_e:-}" ]; then
                flock_sin_e=no
                if prueba=$(mktemp 2>/dev/null); then
                  if { exec {uno}<"$prueba" {dos}<"$prueba"; } 2>/dev/null; then
                    if flock -n -x "$uno" 2>/dev/null; then
                      error=$(flock -n -x "$dos" 2>&1)
                      codigo=$?
                      [ "$codigo" = 1 ] && [ -z "$error" ] && flock_sin_e=si
                    fi
                    exec {uno}<&- {dos}<&-
                  fi
                  rm -f -- "$prueba"
                fi
              fi
              [ "$flock_sin_e" = si ] || return 2
              error=$(flock -n "$2" "$1" 2>&1)
              codigo=$?
              [ "$codigo" = 0 ] && return 0
              [ "$codigo" = 1 ] && [ -z "$error" ] && return 75
              return 2
            }
            mismo_inodo() {
              local del_fd de_ruta
              if [ -e "/dev/fd/$1" ]; then
                [ "/dev/fd/$1" -ef "$destino" ] && return 0
                [ -e "$destino" ] && return 1
              fi
              case $(stat --version 2>/dev/null) in
                *'GNU coreutils'*)
                  if del_fd=$(stat -L -c '%d:%i' - <&"$1" 2>/dev/null) && [ -n "$del_fd" ]; then
                    if de_ruta=$(LC_ALL=C stat -L -c '%d:%i' -- "$destino" 2>&1); then
                      [ "$del_fd" = "$de_ruta" ]
                      return
                    fi
                    case $de_ruta in
                      *': No such file or directory') return 1 ;;
                    esac
                  fi ;;
              esac
              python3 -c 'if 1:
                import os, sys
                fd = os.fstat(int(sys.argv[1]))
                try:
                    ruta = os.stat(sys.argv[2])
                except FileNotFoundError:
                    sys.exit(3)
                sys.exit(0 if (fd.st_dev, fd.st_ino) == (ruta.st_dev, ruta.st_ino) else 3)' "$1" "$destino" 2>/dev/null
              case $? in
                0) return 0 ;;
                3) return 1 ;;
              esac
              perl -e 'open(my $f, "<&=", $ARGV[0]) or exit 2; my @fd = stat($f) or exit 2; my @ruta = stat($ARGV[1]) or exit($!{ENOENT} ? 3 : 2); exit($fd[0] == $ruta[0] && $fd[1] == $ruta[1] ? 0 : 3)' "$1" "$destino" 2>/dev/null
              case $? in
                0) return 0 ;;
                3) return 1 ;;
              esac
              return 2
            }
            tomar_candado() {
              local intento
              estado_candado=
              for intento in 1 2 3; do
                if [ -n "${anexar:-}" ]; then
                  { exec {candado}>>"$destino"; } 2>/dev/null || {
                    motivo_candado=$( { : >>"$destino"; } 2>&1 )
                    command printf '%s\n' "${motivo_candado:-Error: no se pudo abrir para anexar: $ruta}" >&2
                    return 1
                  }
                elif ! { exec {candado}<"$destino"; } 2>/dev/null; then
                  [ -e "$destino" ] && { exec {candado}>>"$destino"; } 2>/dev/null || { estado_candado=sin_abrir; return 0; }
                fi
                bloquear "$candado" "$1"
                case $? in
                  0)
                    mismo_inodo "$candado"
                    case $? in
                      0) estado_candado=tomado; return 0 ;;
                      2) estado_candado=sin_comprobar; return 0 ;;
                    esac ;;
                  75)
                    estado_candado=ocupado
                    command printf 'Error: hay otra escritura, reemplazo o restauración en curso sobre %s (otro proceso tiene tomado su candado, flock: otra operación sobre el archivo o un programa que lo tiene abierto con candado, como una aplicación .NET). No se ha modificado: reintenta cuando termine.\n' "$ruta" >&2
                    return 1 ;;
                  *) estado_candado=ninguno; return 0 ;;
                esac
                exec {candado}<&-
              done
              estado_candado=sustituido
              command printf 'Error: %s se sustituyó por otro archivo cada vez que se tomaba su candado. No se ha modificado: reintenta.\n' "$ruta" >&2
              return 1
            }
            """.ReplaceLineEndings("\n");

        // Una FIFO, un socket o un dispositivo no se sustituyen por un archivo regular ni se abren: una FIFO sin lector
        // bloquearía hasta el timeout, /dev/zero no se acaba y en /dev/null se "escribiría" sin guardar nada.
        private const string ErrorNoRegular = """command printf 'Error: %s no es un archivo regular (es una FIFO, un socket o un dispositivo): no se lee ni se escribe en él. No se ha modificado.\n' "$ruta" >&2; exit 1""";

        // El script de ssh_write_file (y de la escritura de ssh_replace_file_content y la colocación de ssh_upload_file). El
        // contenido llega en base64 por la entrada (contenido) o, con origenEscapado (ssh_upload_file), es el temporal ya
        // subido al servidor, que se COPIA (cat) al temporal del script, con y sin sudo: el archivo colocado nunca comparte el
        // inodo con el temporal subido, así que un escritor que lo tuviera abierto (un dd o un sftp-server rezagado, otra
        // subida al mismo destino) no puede cambiar lo colocado después de comprobarlo; con sudo, además, el archivo nuevo es
        // de root como en ssh_write_file. Después se comprueba la copia (verificar_contenido con su tamaño y su sha256) y se
        // coloca igual (renombrado atómico o en el sitio); si se colocó, el temporal subido se borra; si no, sigue íntegro
        // para reanudar. Coste: una copia más del archivo en el servidor (con un enlace duro, sin copia, quien siguiera
        // escribiendo en el temporal subido cambiaría el archivo ya colocado).
        // La ruta es absoluta (las relativas las resuelve C#: RutaAbsolutaAsync), así que el script no depende del directorio
        // de trabajo (EnvolverEnBash).
        private static ScriptHerramienta ScriptColocacion(string rutaEscapada, bool isSudo, bool isSobrescribir, string idMarcas, ArgumentosScript huellas, byte[]? contenido, string? origenEscapado, bool isContarSaltosPrevios = false)
        {
            const string ErrorYaExiste = """printf 'Error: el archivo ya existe: %s. Especifica overwrite=true para sobrescribirlo o append=true para anexar.\n' "$ruta" >&2; exit 1""";

            string comprobarNoExiste = isSobrescribir
                ? string.Empty
                : PlantillaBash.Crear($$"""
                    if [ -e "$ruta" ] || [ -L "$ruta" ]; then
                      {{ErrorYaExiste}}
                    fi
                    """);
            // Sin sobrescribir nunca se mira si el destino existe para decidir: ln falla si apareció entretanto.
            // Si ln falla (un sistema de archivos sin enlaces duros, o una política del servidor que no deja crearlos), cat lee del
            // temporal por $lector, sin tocar sus permisos.
            // ssh_write_file (isContarSaltosPrevios) cuenta los saltos del archivo que va a sobrescribir, con el candado ya
            // tomado y sin traer su contenido, para que la respuesta avise si cambian de tipo.
            string contarPrevios = isContarSaltosPrevios ? DefinicionContarSaltosPrevios + "\n" + "contar_saltos_previos" : string.Empty;
            string colocar = isSobrescribir
                ? PlantillaBash.Crear($$"""
                    {{DefinicionConservarAtributos}}
                    {{DefinicionSinCambios}}
                    {{DefinicionRenombrar}}
                    if [ -e "$destino" ]; then
                      {{contarPrevios}}
                      en_sitio=$fuera
                      [ "$(stat -c '%h' -- "$destino" 2>/dev/null)" = 1 ] || en_sitio=1
                      [ "$en_sitio" = 1 ] || conservar_atributos "$destino" "$tmp" || en_sitio=1
                      sin_cambios || exit 1
                      if [ "$en_sitio" = 0 ]; then
                        anunciar fase colocando
                        renombrar || exit 1
                        anunciar fase colocado
                      else
                        if [ ! -w "$destino" ]; then
                          printf 'Error: %s no tiene permiso de escritura (¿solo lectura?) y habría que sobrescribirlo en el sitio, porque tiene enlaces duros, su directorio no admite escritura o no se pueden copiar a un temporal todos sus atributos (propietario, grupo, modo, ACL, atributos extendidos, contexto SELinux). No se ha modificado: dale permiso de escritura o usa sudo=true.\n' "$ruta" >&2
                          exit 1
                        fi
                        escribir_en_sitio || exit 1
                      fi
                    else
                      sin_cambios || exit 1
                      modo_como_redireccion || exit 1
                      anunciar fase colocando
                      renombrar || exit 1
                      anunciar fase colocado
                    fi
                    """)
                : PlantillaBash.Crear($$"""
                    {{DefinicionEnlazar}}
                    modo_como_redireccion || exit 1
                    anunciar fase colocando
                    if enlazar; then
                      anunciar fase colocado
                    else
                      if [ -e "$destino" ] || [ -L "$destino" ]; then
                        {{ErrorYaExiste}}
                      fi
                      anunciar fase creando
                      (set -C; cat <&"$lector" > "$destino") || exit 1
                      anunciar fase creado
                    fi
                    """);
            const string ErrorSinTemporal = """printf 'Error: no se pudo crear el archivo temporal en %s (¿existe el directorio y hay permiso de escritura?).\n' "$dir" >&2; exit 1""";
            // Directorio sin permiso de escritura: un archivo que ya existe aún se puede sobrescribir en el sitio, con el
            // temporal fuera (fuera=1). Sin sobrescribir hace falta el directorio (ln).
            string temporalFuera = isSobrescribir
                ? PlantillaBash.Crear($$"""
                    if [ -e "$destino" ] && tmp=$(mktemp -- "${TMPDIR:-/tmp}/.ns_escritura.XXXXXX" 2>/dev/null); then
                      fuera=1
                    else
                      tmp=
                      {{ErrorSinTemporal}}
                    fi
                    """)
                : ErrorSinTemporal;

            string llenar = origenEscapado is null
                ? "base64 -d > \"$tmp\" || exit 1"
                : "command cat -- \"$origen\" > \"$tmp\" || exit 1";
            // Solo con el archivo puesto: si bash abandona la orden que lo coloca sin acabar el script (DefinicionConservarAtributos),
            // sigue con esta.
            string borrarOrigen = origenEscapado is null ? string.Empty : "case $fase in colocado|creado|escrito) command rm -f -- \"$origen\" ;; esac";
            // El temporal se abre ($lector, solo para leer) nada más crearlo: el modo final puede no dejar abrirlo a su dueño.
            string script = PlantillaBash.Crear($$"""
                ruta=$1
                modo_nuevo=$(printf '%o' $(( 0666 & ~0$(umask) )))
                sha_leido=$3
                cksum_leido=$4
                tam_esperado=$5
                sha_esperado=$6
                cksum_esperado=$7
                origen=${8:-}
                marca={{idMarcas}}
                {{DefinicionAnunciar}}
                {{DefinicionVerificarContenido}}
                {{DefinicionModoComoRedireccion}}
                if [ -d "$ruta" ]; then
                  printf 'Error: la ruta es un directorio: %s\n' "$ruta" >&2
                  exit 1
                fi
                {{comprobarNoExiste}}
                destino=$ruta
                if [ -L "$ruta" ]; then
                  {{SustitucionLiteral("destino", "readlink -f -- \"$ruta\"")}}
                  if [ -z "$destino" ]; then
                    printf 'Error: no se pudo resolver el enlace simbólico: %s\n' "$ruta" >&2
                    exit 1
                  fi
                fi
                if [ -e "$destino" ] && [ ! -f "$destino" ]; then
                  {{ErrorNoRegular}}
                fi
                {{SustitucionLiteral("dir", "dirname -- \"$destino\"")}}
                {{SustitucionLiteral("base", "basename -- \"$destino\"")}}
                {{DefinicionAcortarNombre}}
                acortar_nombre
                {{DefinicionCandado}}
                if [ -e "$destino" ]; then
                  tomar_candado -x || exit 1
                  anunciar candado "$estado_candado"
                fi
                tmp=
                copia=
                modelo=
                fuera=0
                fase=
                perdidos=
                {{DefinicionPrivilegios}}
                {{DefinicionEscrituraEnElSitio}}
                trap limpiar EXIT
                trap 'interrumpir 129' HUP
                trap 'interrumpir 130' INT
                trap 'interrumpir 143' TERM
                if ! tmp=$(mktemp -- "$dir/.$corto.tmp.XXXXXX" 2>/dev/null); then
                  {{temporalFuera}}
                fi
                anunciar_ruta tmp "$tmp"
                { [ -r "$tmp" ] && [ -w "$tmp" ]; } || chmod u+rw -- "$tmp"
                exec {lector}<"$tmp"
                {{llenar}}
                verificar_contenido "$tmp" || { [ "$?" = 2 ] && exit {{CodigoSinVerificador}}; exit {{CodigoContenidoNoIntegro}}; }
                anunciar verificacion "$verificacion"
                {{colocar}}
                {{borrarOrigen}}
                """);
            // El modo del archivo nuevo sale de la umask del proceso del script, que es la de la sesión (la hereda el lanzador y
            // el cargador la vuelve a poner con sudo: no la unión con la de sudoers). Antes se calculaba en el shell de la sesión,
            // donde un 'enable -n umask', un IFS con cifras o una función 'command' daban otro modo: el '0' de $2 es solo
            // el sitio del argumento.
            string origen = origenEscapado is null ? string.Empty : $" {origenEscapado}";
            // huellas: la de lo leído y la de lo que se coloca ("<sha256> '<cksum> <bytes>' <bytes> <sha256> '<cksum> <bytes>'"), ya
            // en bytes (ArgumentosScript); la ruta y el '0' van delante y el origen detrás.
            return EnvolverEnBash(script, isSudo, new ArgumentosScript().Texto(rutaEscapada).Texto(" 0 ").Anadir(huellas).Texto(origen), contenido);
        }

        // modo_como_redireccion: deja el temporal de un archivo nuevo con el modo que le daría '>' en ese directorio. Con una ACL
        // por defecto el núcleo ignora la umask y los bits del grupo son la máscara heredada: un modo calculado desde la umask
        // la recortaría. El temporal ya heredó las entradas de la ACL (mktemp lo crea en el mismo directorio), así que basta con
        // copiar el modo de un archivo vacío creado con la umask del shell, que no depende de setfacl ni de getfacl. Con
        // noclobber, un nombre que ya exista no se toca; si no se puede crear o medir, el modo calculado. stat -c %a no rellena
        // con ceros (060 sale como '60'). Si el temporal heredó una ACL sin permisos para su dueño, el script se los dio al crearlo
        // para poder llenarlo y comprobarlo; este chmod es el que deja el modo final. 'modelo' es global para que lo recoja
        // limpiar si una señal llega entre crearlo y borrarlo.
        private static readonly string DefinicionModoComoRedireccion = """
            modo_como_redireccion() {
              local modo=
              if modelo=$(mktemp -u -- "$dir/.ns_modo.XXXXXX" 2>/dev/null); then
                if (umask "$(printf '%o' $(( 0666 ^ 0$modo_nuevo )))"; set -C; : > "$modelo") 2>/dev/null; then
                  modo=$(stat -c %a -- "$modelo" 2>/dev/null)
                  rm -f -- "$modelo"
                fi
              fi
              modelo=
              case $modo in
                [0-7]|[0-7][0-7]|[0-7][0-7][0-7]) ;;
                *) modo=$modo_nuevo ;;
              esac
              chmod -- "$modo" "$tmp"
            }
            """.ReplaceLineEndings("\n");

        // acortar_nombre: deja en 'corto' el nombre del destino ('base') recortado a 242 bytes, para que el temporal
        // ".<corto>.tmp.XXXXXX" y la copia ".<corto>.orig.XXXXXX" quepan en NAME_MAX (255 bytes) con cualquier nombre válido.
        // Con LC_ALL=C las longitudes y los recortes de bash son en bytes; tras recortar se quita un carácter UTF-8 que haya
        // quedado partido al final (bytes de continuación 10xxxxxx sin todos los que pide su byte inicial).
        private static readonly string DefinicionAcortarNombre = """
            acortar_nombre() {
              local LC_ALL=C
              local i c
              corto=$base
              [ "${#corto}" -le 242 ] && return 0
              corto=${corto:0:242}
              for (( i = 1; i <= 4; i++ )); do
                c=${corto: -i:1}
                case $c in
                  [$'\x80'-$'\xbf']) continue ;;
                  [$'\xc0'-$'\xdf']) [ "$i" -lt 2 ] && corto=${corto:0:${#corto}-i} ;;
                  [$'\xe0'-$'\xef']) [ "$i" -lt 3 ] && corto=${corto:0:${#corto}-i} ;;
                  [$'\xf0'-$'\xf7']) [ "$i" -lt 4 ] && corto=${corto:0:${#corto}-i} ;;
                esac
                break
              done
              return 0
            }
            """.ReplaceLineEndings("\n");

        // renombrar y enlazar colocan el temporal en el destino con 'mv -T' y 'ln -T' (GNU coreutils), que tratan el destino
        // como un archivo y nunca meten el temporal dentro de un directorio. Si entre las comprobaciones y la colocación el
        // destino se ha convertido en un directorio, 'mv -T' falla; si se ha convertido en un enlace simbólico (también a un
        // directorio), 'mv -T' sustituye el enlace por el archivo nuevo, sin tocar el directorio. 'ln -T' falla en los dos
        // casos (el destino ya existe). Sin sondeo previo: 'mv -T --help' da 1 en busybox 1.37, que sí tiene -T, y su texto de
        // uso de ln no lo nombra; se intenta con -T. Si falla (p. ej. BSD, que no lo admite), se comprueba que el destino no es
        // un directorio ni un enlace a uno (mv) o que no existe (ln) y se coloca sin -T: queda una ventana entre esa
        // comprobación y la colocación que solo -T cierra. Un fallo de verdad vuelve a fallar sin -T con su mensaje.
        private static readonly string DefinicionRenombrar = """
            renombrar() {
              mv -f -T -- "$tmp" "$destino" 2>/dev/null && return 0
              if [ ! -d "$destino" ]; then
                mv -f -- "$tmp" "$destino" && return 0
              fi
              [ -d "$destino" ] && printf 'Error: %s se ha convertido en un directorio mientras se escribía: no se ha colocado el contenido nuevo.\n' "$ruta" >&2
              return 1
            }
            """.ReplaceLineEndings("\n");

        private static readonly string DefinicionEnlazar = """
            enlazar() {
              ln -T -- "$tmp" "$destino" 2>/dev/null && return 0
              [ ! -e "$destino" ] && [ ! -L "$destino" ] && ln -- "$tmp" "$destino" 2>/dev/null
            }
            """.ReplaceLineEndings("\n");

        // sin_cambios: con la huella de lo que leyó ssh_replace_file_content ($sha_leido, $cksum_leido), el destino debe seguir
        // siendo ese archivo: se compara el sha256sum de su contenido (o, si no hay sha256sum, la salida de cksum: suma y
        // bytes); si cambió o ya no existe, no se escribe. Sin huella (ssh_write_file) no compara nada; sin ninguna de las
        // dos herramientas, no se puede comprobar y no se escribe.
        // verificar_contenido ARCHIVO: que lo decodificado en ARCHIVO sea lo que mandó native_ssh, antes de colocarlo o
        // anexarlo: el tamaño ($tam_esperado, con wc) y, con lo que haya en el servidor, el sha256 ($sha_esperado) o, sin
        // sha256sum, el de busybox ('busybox sha256sum') y, sin ninguno, el cksum POSIX ($cksum_esperado: "suma bytes");
        // sin nada de eso, solo el tamaño (lo elige verificador_contenido, que ssh_info usa para decir lo mismo). Deja en
        // 'verificacion' cuál se comprobó (sha256, cksum o tamano) y devuelve 1 si no coincide, o 2 si no hay wc (no se
        // puede comprobar nada). El contenido llega al script
        // por la tubería de EnvolverEnBash desde el shell PTY, donde una función o un alias del usuario (p. ej. printf) puede
        // desviarlo: sin esto, un archivo vacío se daba por escrito.
        internal static readonly string DefinicionVerificarContenido = """
            verificador_contenido() {
              if ! command -v wc >/dev/null 2>&1; then
                printf ninguno
              elif command -v sha256sum >/dev/null 2>&1; then
                printf sha256sum
              elif command -v busybox >/dev/null 2>&1 && command busybox sha256sum < /dev/null >/dev/null 2>&1; then
                printf busybox
              elif command -v cksum >/dev/null 2>&1; then
                printf cksum
              else
                printf tamano
              fi
            }
            verificar_contenido() {
              local tam suma via
              verificacion=
              via=$(verificador_contenido)
              [ "$via" != ninguno ] || return 2
              tam=$(command wc -c < "$1") || return 1
              [ "$(( tam ))" = "$tam_esperado" ] || return 1
              case $via in
                sha256sum)
                  suma=$(command sha256sum < "$1") || return 1
                  [ "${suma%% *}" = "$sha_esperado" ] || return 1
                  verificacion=sha256 ;;
                busybox)
                  suma=$(command busybox sha256sum < "$1") || return 1
                  [ "${suma%% *}" = "$sha_esperado" ] || return 1
                  verificacion=sha256 ;;
                cksum)
                  suma=$(command cksum < "$1") || return 1
                  [ "$suma" = "$cksum_esperado" ] || return 1
                  verificacion=cksum ;;
                *)
                  verificacion=tamano ;;
              esac
              return 0
            }
            """.ReplaceLineEndings("\n");

        // Código con el que salen las escrituras cuando lo decodificado no es lo que se mandó (verificar_contenido).
        internal const int CodigoContenidoNoIntegro = 90;

        // Código con el que salen las escrituras cuando el servidor no tiene wc y no se puede comprobar lo decodificado.
        internal const int CodigoSinVerificador = 91;

        // Código con el que sale el lanzador de una herramienta sin ejecutar nada (ConstructorComando.LANZADOR): del terminal no
        // le llegaron enteros el script, sus argumentos o sus datos. Los scripts de escritura y de lectura no salen nunca con él
        // por su cuenta. (Antes era el 2 de un 'bash --posix' que no arrancaba con una función exportada con el nombre de una
        // orden especial; el lanzador es un 'env -i bash' sin funciones, y esa causa ya no existe.)
        internal const int CodigoEnvioHerramientaIncompleto = NativeSsh.Protocolo.Comando.ConstructorComando.CodigoEnvioHerramientaIncompleto;

        // Código con que sale el lanzador de un script con sudo=true si la ruta de sudo medida al abrir el shell ya no es un
        // ejecutable (ConstructorComando.CodigoSudoYaNoEsta): no se ejecutó nada. Con sudo=true y sin ningún anuncio del
        // script, el error es MensajeSudoYaNoEsta.
        internal const int CodigoSudoYaNoEsta = NativeSsh.Protocolo.Comando.ConstructorComando.CodigoSudoYaNoEsta;

        // El error de una escritura (o de la lectura previa de replace, o de la colocación de una subida) que terminó con el 79
        // sin ningún anuncio: el lanzador no empezó el script. La causa medida es un lector del terminal que se come parte de
        // lo que se le manda (LectorDatosBashTests, con el envío cortado).
        internal static string MensajeEnvioHerramientaIncompleto(string ruta, bool isAnexar) =>
            MensajeEnvioHerramientaIncompleto(isAnexar ? $"No se ha anexado nada a '{RutaVisible(ruta)}'." : $"No se ha modificado '{RutaVisible(ruta)}'.");

        // Con lo que no se hizo en cada herramienta (vacío: lo dice quien llama, como la subida por el shell).
        internal static string MensajeEnvioHerramientaIncompleto(string consecuencia) =>
            $"Error: el proceso de native_ssh no recibió entero lo que se le mandó por el terminal (el script, sus argumentos o sus datos), así que no empezó a trabajar y no hizo nada.{(consecuencia.Length == 0 ? string.Empty : " " + consecuencia)} Causa posible: otro proceso que lee del terminal (p. ej. uno lanzado en segundo plano con '&' que lee la entrada) se comió parte del envío, o el servidor se quedó un momento sin archivos o sin procesos libres. Repite la llamada; si vuelve a pasar, usa ssh_reset_shell (abre un shell nuevo y cierra el anterior con lo que dejó).";

        // El error de una escritura que no pudo comprobar lo decodificado porque el servidor no tiene wc: no se hizo nada.
        internal static string MensajeSinVerificador(string ruta, bool isAnexar) =>
            $"Error: no se pudo comprobar que el contenido llegó íntegro al servidor: no tiene 'wc' (de coreutils o busybox), con el que native_ssh comprueba el tamaño de lo que llega antes de escribirlo. {(isAnexar ? $"No se ha anexado nada a '{RutaVisible(ruta)}'." : $"No se ha modificado '{RutaVisible(ruta)}'.")}";

        private static readonly string DefinicionSinCambios = """
            sin_cambios() {
              [ -z "$sha_leido" ] && return 0
              local actual
              if [ -f "$destino" ] && command -v sha256sum >/dev/null 2>&1; then
                actual=$(sha256sum < "$destino") && [ "${actual%% *}" = "$sha_leido" ] && return 0
              elif [ -f "$destino" ] && command -v cksum >/dev/null 2>&1; then
                actual=$(cksum < "$destino") && [ "$actual" = "$cksum_leido" ] && return 0
              elif [ -f "$destino" ]; then
                printf 'Error: no se puede comprobar que %s no cambió desde la lectura (faltan sha256sum y cksum). No se ha modificado.\n' "$ruta" >&2
                return 1
              fi
              printf 'Error: el archivo %s cambió desde la lectura; vuelve a intentarlo. No se ha modificado.\n' "$ruta" >&2
              return 1
            }
            """.ReplaceLineEndings("\n");

        // contar_saltos_previos: anuncia 'saltos_previos <CRLF> <LF>' del archivo que se va a sobrescribir ($destino), o
        // 'saltos_previos -' si no se puede leer y 'saltos_previos fallo' si falló el recuento. Los '\n' con tr; los CRLF, las
        // líneas que terminan en '\r' (grep -c, en modo texto con -a donde exista: el grep de GNU parte también por los bytes
        // no textuales en un archivo binario), menos la última si el archivo termina en '\r' sin '\n' (ese '\r' no es salto).
        // Dos lecturas del archivo en el servidor; su contenido no sale de él. Por encima de
        // MaxBytesSaltosPrevios no se cuenta ('saltos_previos grande'): las dos lecturas (~1,5 s por GiB en tmpfs, medido;
        // mucho más en un disco lento) podían agotar el plazo de la escritura en un archivo enorme. El tamaño, con stat (sin
        // leerlo) o, sin stat, con wc -c.
        internal const long MaxBytesSaltosPrevios = 64L * 1024 * 1024;

        private static readonly string DefinicionContarSaltosPrevios = $$"""
            contar_saltos_previos() {
              local lf cr a= t
              if [ ! -r "$destino" ]; then anunciar saltos_previos -; return 0; fi
              t=$(command stat -L -c %s -- "$destino" 2>/dev/null) || t=$(command wc -c < "$destino")
              case "$t" in ''|*[!0-9\ ]*) ;; *) [ "$t" -le {{MaxBytesSaltosPrevios}} ] || { anunciar saltos_previos grande; return 0; } ;; esac
              [ "$(command printf 'x\n' | command grep -a -c x 2>/dev/null)" = 1 ] && a=-a
              lf=$(LC_ALL=C command tr -cd '\n' < "$destino" | command wc -c) || lf=
              cr=$(LC_ALL=C command grep $a -c "$(command printf '\r')\$" < "$destino"); [ "$?" -le 1 ] || cr=
              case "$lf$cr" in ''|*[!0-9\ ]*) anunciar saltos_previos fallo; return 0 ;; esac
              [ -n "$lf" ] && [ -n "$cr" ] || { anunciar saltos_previos fallo; return 0; }
              [ -s "$destino" ] && [ "$(command tail -c 1 < "$destino" | command tr -d '\r' | command wc -c)" -eq 0 ] && cr=$((cr - 1))
              anunciar saltos_previos "$((cr))" "$((lf - cr))"
              return 0
            }
            """.ReplaceLineEndings("\n");

        // anunciar CLAVE [VALOR...] y anunciar_ruta CLAVE RUTA: una línea "__NS_W_<marca>__ ..." en stdout para quien ejecuta
        // el script (InformeEscritura); la ruta va en base64 porque puede tener saltos de línea o bytes de control. El
        // marcador se compone con printf: su texto completo no aparece en el script. Un fallo al escribir el anuncio (p. ej.
        // con el terminal ya cerrado) no cambia el flujo: devuelven siempre 0.
        // 'anunciar fase' guarda la fase antes de imprimirla: quien toca el archivo la anuncia antes de la orden que lo toca, y la
        // siguiente solo cuando esa orden ha acabado bien, así que lo guardado nunca se queda corto si se interrumpe en medio.
        // anunciar_final ESTADO: el anuncio de la trampa de salida, con todo lo que un error dice del archivo en una sola línea (en
        // varias, el terminal podría descartar unas y entregar otras) y, detrás, su largo, para que quien la lee note si le falta
        // un trozo. Sin las rutas de lo que ya está borrado: así es corta y bash la escribe de una vez.
        private static readonly string DefinicionAnunciar = PlantillaBash.Crear($$"""
            anunciar() {
              [ "$1" != fase ] || fase=$2
              printf '{{InformeEscritura.PrefijoMarca}}%s__ %s\n' "$marca" "$*" 2>/dev/null
              return 0
            }
            anunciar_ruta() {
              local codificada
              codificada=$(printf '%s' "$2" | base64 | tr -d '\n')
              printf -v "anunciado_$1" '%s' "$codificada"
              anunciar "$1" "$codificada"
            }
            anunciar_final() {
              [ "$1" != limpio ] || anunciado_tmp= anunciado_copia=
              local linea="$1 ${fase:-ninguna} ${perdidos:--} ${anunciado_tmp:--} ${anunciado_copia:--} ${anunciado_capacidad:--}"
              anunciar "$linea" "${#linea}"
            }
            """);

        // leer_privilegios y restaurar_privilegios: escribir en un archivo hace que el núcleo le quite el bit setuid y el
        // setgid (este, si el grupo tiene ejecución; salvo a quien tiene CAP_FSETID) y su security.capability (siempre,
        // también a root). Se miran antes de escribir en el sitio y se devuelven después, también tras restaurar el
        // original: los bits con chmod (el propietario no puede poner setgid si no es del grupo del archivo: chmod lo ignora
        // en silencio) y las capacidades con setfattr (bytes exactos, leídos con getfattr) o, si no hay getfattr, con setcap
        // (texto de getcap); escribirlas exige privilegios (sudo=true). Todo se comprueba. 'perdidos' queda con lo que no se
        // pudo devolver (setuid, setgid, capacidades) o comprobar (capacidades?: sin getfattr ni getcap no se puede saber si
        // el archivo las tenía, sea o no ejecutable); la capacidad original se anuncia para poder devolverla a mano.
        private static readonly string DefinicionPrivilegios = """
            leer_capacidad() {
              local salida
              case $cap_herramienta in
                getfattr) getfattr --only-values -n security.capability -- "$destino_abs" 2>/dev/null | od -An -tx1 | tr -d ' \n' ;;
                getcap)
                  salida=$(getcap -- "$destino_abs" 2>/dev/null)
                  salida=${salida#"$destino_abs"}
                  salida=${salida# = }
                  printf '%s' "${salida# }" ;;
              esac
              return 0
            }
            leer_privilegios() {
              suid=0
              sgid=0
              cap=
              cap_herramienta=
              cap_desconocida=0
              case $destino in
                /*) destino_abs=$destino ;;
                *) destino_abs=$PWD/$destino ;;
              esac
              [ -u "$destino" ] && suid=1
              [ -g "$destino" ] && sgid=1
              if command -v getfattr >/dev/null 2>&1; then
                cap_herramienta=getfattr
              elif command -v getcap >/dev/null 2>&1; then
                cap_herramienta=getcap
              else
                cap_desconocida=1
              fi
              cap=$(leer_capacidad)
              if [ -n "$cap" ] && [ "$cap_herramienta" = getfattr ]; then
                anunciar_ruta capacidad "setfattr -n security.capability -v 0x$cap"
              elif [ -n "$cap" ]; then
                anunciar_ruta capacidad "setcap '$cap'"
              fi
              return 0
            }
            restaurar_privilegios() {
              perdidos=
              if [ "$suid" = 1 ] && [ ! -u "$destino" ]; then
                chmod -- u+s "$destino" 2>/dev/null
                [ -u "$destino" ] || perdidos=$perdidos,setuid
              fi
              if [ "$sgid" = 1 ] && [ ! -g "$destino" ]; then
                chmod -- g+s "$destino" 2>/dev/null
                [ -g "$destino" ] || perdidos=$perdidos,setgid
              fi
              if [ -n "$cap" ]; then
                if [ "$(leer_capacidad)" != "$cap" ]; then
                  case $cap_herramienta in
                    getfattr) setfattr -n security.capability -v "0x$cap" -- "$destino_abs" 2>/dev/null ;;
                    getcap) setcap "$cap" "$destino_abs" 2>/dev/null ;;
                  esac
                fi
                [ "$(leer_capacidad)" = "$cap" ] || perdidos=$perdidos,capacidades
              elif [ "$cap_desconocida" = 1 ]; then
                perdidos=$perdidos,capacidades?
              fi
              perdidos=${perdidos#,}
              return 0
            }
            """.ReplaceLineEndings("\n");

        // escribir_en_sitio: sobrescribe "$destino" con "$tmp" sin dejarlo nunca truncado sin copia. Antes copia el original
        // a una copia de seguridad (mktemp, 0600) en su directorio o, si no admite escritura, en ${TMPDIR:-/tmp}; si no puede,
        // no toca nada. 'fase' (la guarda 'anunciar') sigue el estado del destino: '' (intacto), escribiendo, escrito,
        // restaurando, restaurado o fallido (no se pudo restaurar). Si la escritura falla, restaura la copia. La trampa de salida
        // 'limpiar' es lo único que borra la copia y el temporal, y no lo hace con la fase fallido: si el script se interrumpe
        // escribiendo o restaurando, la trampa vuelve a restaurar y solo borra si lo consigue. Si la restauración falla, el
        // error da las rutas de la copia y del temporal, que se conservan. Las fases de la colocación (colocando, colocado,
        // creando, creado) no tienen copia que devolver: para 'limpiar' son como ''. En colocando, la interrupción pudo llegar con el
        // archivo ya puesto y sin anunciarlo: lo está si el destino es el temporal que el script tiene abierto ($lector), y entonces el
        // final lo dice. 'restaurar' vuelve a anunciar lo que cita un error mientras dura (el candado y las dos rutas): tras un Ctrl+C,
        // lo anunciado antes pudo no llegar.
        // Interrupciones (Ctrl+C del timeout o de la cancelación, cierre del canal del shell, caída de la conexión, kill):
        // HUP, INT y TERM tienen trampa ('interrumpir'), que ignora las siguientes y sale por la trampa de salida; 'limpiar'
        // también las ignora desde su primera orden, aunque se llegue a ella por un 'exit' normal. Una señal ignorada se
        // hereda: el 'cat' que restaura tampoco muere con ellas. Sin esto, la trampa casi nunca restauraba tras cerrarse el
        // canal o caer la conexión: al colgarse el terminal, el grupo del script recibe varios SIGHUP casi a la vez (el que
        // el shell interactivo reenvía a sus trabajos al recibir el suyo, el que el núcleo manda al grupo de primer plano
        // cuando sale el líder de la sesión y, si el líder es otro proceso, como el shell de login que ejecuta el
        // ForceCommand, el que este reenvía a su vez); bash, sin trampa para SIGHUP, ejecuta la trampa de salida dentro de
        // su manejo de una señal mortal, y una segunda señal mortal en ese momento lo mata al instante (kill_shell en su
        // manejador, termsig_sighandler; medido con bash 5.3), a menudo antes de la primera orden de la trampa, y si no, el
        // siguiente SIGHUP mataba el 'cat' que restauraba. Tras la interrupción el script sigue hasta dejar el archivo
        // restaurado (o conservar la copia) aunque ya no haya terminal: solo SIGKILL lo detiene, y una restauración colgada
        // (p. ej. un sistema de archivos que no responde) sigue ahí hasta que la E/S termine.
        private static readonly string DefinicionEscrituraEnElSitio = """
            interrumpir() {
              trap '' HUP INT TERM
              exit "$1"
            }
            restaurar() {
              anunciar candado "$estado_candado"
              anunciar tmp "$anunciado_tmp"
              anunciar copia "$anunciado_copia"
              anunciar fase restaurando
              if cat -- "$copia" > "$destino"; then
                restaurar_privilegios
                anunciar fase restaurado "${perdidos:--}"
                printf 'Error: %s de %s; se ha restaurado su contenido original.\n' "$1" "$ruta" >&2
              else
                anunciar fase fallido
                printf 'Error: %s de %s y no se pudo restaurar su contenido original: la copia de seguridad del original está en %s y el contenido nuevo en %s (no se han borrado).\n' "$1" "$ruta" "$copia" "$tmp" >&2
              fi
              return 0
            }
            limpiar() {
              trap '' HUP INT TERM
              case $fase in
                escribiendo|restaurando) restaurar 'se interrumpió la escritura en el sitio' ;;
                colocando) mismo_inodo "$lector" && fase=colocado ;;
              esac
              if [ "$fase" = fallido ]; then
                anunciar_final conservados
                return 0
              fi
              rm -f -- "$tmp" "$copia" "$modelo" 2>/dev/null
              if { [ -n "$tmp" ] && [ -e "$tmp" ]; } || { [ -n "$copia" ] && [ -e "$copia" ]; }; then
                anunciar_final restos
              else
                anunciar_final limpio
              fi
              return 0
            }
            escribir_en_sitio() {
              copia=$(mktemp -- "$dir/.$corto.orig.XXXXXX" 2>/dev/null) || copia=$(mktemp -- "${TMPDIR:-/tmp}/.ns_original.XXXXXX" 2>/dev/null) || {
                copia=
                printf 'Error: no se pudo crear la copia de seguridad de %s (ni en su directorio ni en %s): no se sobrescribe en el sitio sin ella. No se ha modificado.\n' "$ruta" "${TMPDIR:-/tmp}" >&2
                return 1
              }
              anunciar_ruta copia "$copia"
              # Como el temporal: con una ACL por defecto sin permisos para el dueño, la copia nace sin ellos.
              { [ -r "$copia" ] && [ -w "$copia" ]; } || chmod u+rw -- "$copia"
              # Sin permiso de lectura (p. ej. 0200 sin sudo) el mensaje propio lo explica, sin la línea cruda de cat.
              if [ ! -r "$destino" ]; then
                printf 'Error: no se pudo hacer la copia de seguridad de %s: no tiene permiso de lectura (solo de escritura) y no se sobrescribe en el sitio sin ella. No se ha modificado: dale permiso de lectura o usa sudo=true.\n' "$ruta" >&2
                return 1
              fi
              if ! cat -- "$destino" > "$copia"; then
                printf 'Error: no se pudo hacer la copia de seguridad de %s: no se sobrescribe en el sitio sin ella. No se ha modificado.\n' "$ruta" >&2
                return 1
              fi
              leer_privilegios
              anunciar fase escribiendo
              if cat -- "$tmp" > "$destino"; then
                restaurar_privilegios
                anunciar fase escrito "${perdidos:--}"
                return 0
              fi
              restaurar 'falló la escritura en el sitio'
              return 1
            }
            """.ReplaceLineEndings("\n");

        // conservar_atributos ORIGINAL TEMPORAL: copia al temporal todos los atributos del original —modo y ACL, propietario
        // y grupo, atributos extendidos de todos los espacios de nombres y contexto SELinux— con cp de GNU coreutils, sin
        // tocar su contenido ni sus fechas (la de modificación queda la de la escritura), y comprueba que coinciden. Si algo
        // no se puede copiar o no coincide, devuelve 1 y el archivo se sobrescribe en el sitio, que lo conserva todo.
        // - cp falla si no puede copiar un atributo pedido explícitamente, salvo el propietario sin privilegios, que ignora:
        //   propietario, grupo y modo se comparan con stat.
        // - Sin SELinux en el núcleo, 'cp --preserve=context' falla al instante: se repite sin 'context'. El contexto se
        //   compara con stat %C ('?' y código 1 sin SELinux: se compara solo el texto).
        // - ACL y atributos extendidos: con getfattr, todos los espacios de nombres (ACL incluidas); si no, las ACL con
        //   getfacl y el indicador de ACL de 'ls -ld' (el temporal hereda la ACL por defecto del directorio y cp no se la
        //   quita si el original no tiene). Sin getfattr, de los demás atributos extendidos responde cp.
        // Sin 'grep -q': con pipefail, su salida anticipada mataría a getfattr por SIGPIPE. GREP_OPTIONS vacía solo para ese
        // grep: un -q heredado dejaría vacíos los dos volcados en un grep anterior a 3.6, y daría por iguales los atributos. Y en el
        // idioma C: en uno UTF-8, el de GNU no escribe la línea de un atributo con un nombre que no es UTF-8, y no se compararía.
        // mismo_resultado A B ORDEN…: si ORDEN escribe lo mismo de los dos archivos. Ninguna orden de un script con trampas lleva dos
        // sustituciones: con bash 5.2, una señal con trampa que llega durante la primera se atiende mientras bash analiza la segunda, la
        // trampa falla («unexpected EOF while looking for matching `)'») y bash abandona la orden que está ejecutando (aquí, la que coloca el
        // archivo) y sigue con la siguiente línea del script. Con cada una en su orden, la trampa corre al acabar esa orden, salvo que la señal
        // llegue justo cuando bash 5.2 empieza a analizar la sustitución: la trampa se pierde igual (55 de 48 000 señales en un instante al
        // azar, sin ninguna escritura mal contada). Por eso el éxito exige además la fase que lo confirma (InformeEscritura.IsHecha).
        internal static readonly string DefinicionConservarAtributos = """
            volcar_atributos() {
              getfattr --absolute-names -d -m - -e hex -- "$1" 2>/dev/null | GREP_OPTIONS= LC_ALL=C grep -v '^# file: ' | sort
            }
            indicador_acl() {
              ls -ld -- "$1" | cut -c 11
            }
            mismo_resultado() {
              local uno otro
              uno=$("${@:3}" "$1" 2>/dev/null)
              otro=$("${@:3}" "$2" 2>/dev/null)
              [ "$uno" = "$otro" ]
            }
            mismas_acl_y_atributos() {
              if command -v getfattr >/dev/null 2>&1; then
                mismo_resultado "$1" "$2" volcar_atributos
                return
              fi
              if command -v getfacl >/dev/null 2>&1; then
                mismo_resultado "$1" "$2" getfacl -c -p -- || return 1
              fi
              mismo_resultado "$1" "$2" indicador_acl
            }
            conservar_atributos() {
              cp --attributes-only --preserve=mode,ownership,xattr,context -- "$1" "$2" 2>/dev/null \
                || cp --attributes-only --preserve=mode,ownership,xattr -- "$1" "$2" 2>/dev/null \
                || return 1
              local original
              original=$(stat -c '%u:%g:%a' -- "$1" 2>/dev/null) && [ -n "$original" ] || return 1
              [ "$original" = "$(stat -c '%u:%g:%a' -- "$2" 2>/dev/null)" ] || return 1
              mismo_resultado "$1" "$2" stat -c %C -- || return 1
              mismas_acl_y_atributos "$1" "$2"
            }
            """.ReplaceLineEndings("\n");

        // Ejecuta 'script' con bash ("$1", "$2"... = 'argumentos', ya escapados), con sudo si sudo=true, de modo que todas sus
        // comprobaciones (test -e/-d/-L, readlink, stat...) usan el mismo privilegio que la escritura. Corre en un proceso limpio
        // que lanza el lanzador por las rutas medidas al abrir (ConstructorComando.LANZADOR): ni las funciones, ni los
        // alias, ni las opciones (set -e, set -x, noclobber), ni los atributos de variables, ni los builtins desactivados, ni el
        // PATH del shell de la sesión le llegan; sudo, por su ruta medida, y la umask, la de la sesión.
        // - 'script' es solo código, construido con PlantillaBash; los valores del usuario van en 'argumentos' y se copian tal
        //   cual (no se normaliza nada después de interpolarlos).
        // - El script, sus argumentos y el contenido (en base64) llegan al lanzador por el terminal, en las líneas
        //   con el nonce del envío, y al script por la tubería del lanzador: nunca en el argv ni en el entorno de un proceso
        //   (cualquier usuario del servidor lee /proc/<pid>/cmdline), ni en disco. Con sudo, todo está leído antes de lanzarlo:
        //   sudo pide la contraseña por /dev/tty y no puede comerse ninguna línea de datos como intento.
        // - Es siempre bash (no el shell de login), así que el script puede usar sintaxis de bash como $'\n'; con pipefail.
        // - El script solo usa rutas absolutas: las del usuario, ya con '~' expandida y, si eran relativas, resueltas en C# con
        //   el directorio de la llamada o el de partida de la conexión (RutaAbsolutaAsync); o los temporales de native_ssh. No
        //   depende del directorio de trabajo: corre en '/' y no falla si el del shell ya no existe. Antes, una relativa sin
        //   ssh_set_cwd entraba en '~' del shell sin comprobarlo, y un 'cd ~' que fallaba dejaba el script en el directorio en que
        //   estuviera el shell: se escribía otro archivo (medido).
        // - Va a la petición aparte de su texto (Peticion.ScriptHerramienta): el contenido, en base64 en bytes que se ponen a
        //   cero, nunca en un string (ScriptHerramienta.Crear).
        private static ScriptHerramienta EnvolverEnBash(string script, bool isSudo, string argumentos, ReadOnlySpan<byte> contenido = default) =>
            ScriptHerramienta.Crear(script, isSudo, argumentos, contenido);

        // Con los argumentos ya en bytes: los que llevan las huellas del contenido (ArgumentosScript).
        private static ScriptHerramienta EnvolverEnBash(string script, bool isSudo, ArgumentosScript argumentos, ReadOnlySpan<byte> contenido = default) =>
            ScriptHerramienta.Crear(script, isSudo, argumentos, contenido);

        // El plazo de una llamada que lanza escrituras por el shell (la escritura de un contenido volcado, la subida): su token,
        // enlazado al de la escritura, y lo que dura, para que la petición que corta termine en TiempoAgotado con él.
        private readonly record struct PlazoLlamada(TimeSpan Duracion, CancellationToken Token);

        // El aviso con que termina bien una petición interna de una herramienta de archivo o de ssh_set_cwd es el del shell
        // (recreado, sin perfil: SesionShell.AbrirShellAsync), que lleva el primer envío a un shell nuevo: va en la respuesta
        // de la herramienta, porque es la que lo consume (un ssh_exec posterior ya no lo lleva).
        private static string AvisoDelShell(string? aviso) => aviso is null ? string.Empty : " " + aviso;

        // Escrituras (ssh_write_file, ssh_replace_file_content) por el shell PTY. Si no terminan (timeout, cancelación con
        // ssh_cancel, ssh_disconnect o el token, conexión perdida), se cancela la petición y se espera a que el script atienda
        // el Ctrl+C (su trampa de salida restaura el original o conserva las copias) para que el error diga qué pasó con el
        // archivo según lo que el script anunció (InformeEscritura), con el id de la petición. Con el token
        // cancelado se lanza OperationCanceledException con ese mismo mensaje. Si terminan, quien llama mira el código.
        // herramienta: la que escribe (Peticion.HerramientaEscritura); si la sesión la rechaza por el modo solo lectura, el
        // error es ese rechazo.
        // describirInterrupcion: el error de una orden auxiliar que no termina (p. ej. un trozo de la subida por el shell), en
        // lugar del de una escritura del archivo (InformeEscritura.MensajeInterrupcion).
        // Va en la sesión de la llamada (Peticion.SesionEsperada); instantanea: el directorio de trabajo de cuando empezó
        // (Peticion.Instantanea, con ruta relativa). Con isEnEsaSesion, en ella aunque el destino ya lleve a otra (el borrado
        // de un temporal que está en ella: GestorSesiones.EjecutarEnSesion). queOtraSesion y cuandoOtraSesion: qué no se hizo y
        // en qué momento de la llamada pudo cerrarse o cambiar su sesión, para el error si la petición se rechaza por eso
        // (MensajeSesionDeLaSubida con isConTemporal y si no MensajeOtraSesionSinTemporal, con OtraSesionException dentro; 'ruta'
        // ya es absoluta). isConTemporal: lo que se escribe es el temporal que la llamada subió a su sesión.
        // informe: recibe lo que anunció el script también cuando no termina (la colocación de una subida lo necesita para no
        // decir que el archivo no se tocó, ni que lo subido sigue para reanudar, si ya está colocado). peticionCreada: recibe la
        // petición en cuanto se crea (quien llama sabe así, también si falla, si su comando llegó al shell).
        // isDirectorioLibre (por defecto, sin instantánea: la ruta que pidió el modelo era absoluta): la orden no depende del
        // directorio de trabajo
        // (Peticion.IsDirectorioLibre), así que se ejecuta aunque ese ya no exista; las órdenes de native_ssh sobre sus
        // temporales lo pasan siempre, sea cual sea 'ruta'.
        // isUltimoPaso: la última orden por el shell de la llamada (GestorSesiones: desde que entra en la cola, lo que llegó
        // detrás con el mismo texto de destino puede entrar).
        private async Task<(Peticion Peticion, InformeEscritura Informe)> EjecutarEscrituraAsync(SesionDeLlamada llamada, ScriptHerramienta script, string idMarcas, string ruta, string herramienta, string descripcion, Guid grupo, CancellationToken cancellationToken, int? timeoutSegundos = null, Func<Peticion, EstadoPeticionEnum, string>? describirInterrupcion = null, InstantaneaDirectorio? instantanea = null, string cuandoOtraSesion = "desde que empezó la llamada", bool isConTemporal = false, bool isEnEsaSesion = false, string queOtraSesion = "La escritura en", StrongBox<InformeEscritura?>? informe = null, StrongBox<Peticion?>? peticionCreada = null, bool? isDirectorioLibre = null, PlazoLlamada? plazoLlamada = null, bool isUltimoPaso = false)
        {
            TimeSpan timeout = TimeoutForzado ?? TimeSpan.FromSeconds(timeoutSegundos ?? TimeoutEscrituraSegundos);
            bool isLibre = isDirectorioLibre ?? (instantanea is null);
            // Si no llega a crearse la petición, los bytes del script se ponen a cero aquí (si no, lo hace la petición al enviarla o
            // al terminar).
            Peticion peticion;
            try
            {
                peticion = isEnEsaSesion
                    ? gestor.EjecutarEnSesion(llamada.Sesion, script.Script, timeout, herramienta, herramienta, descripcion, grupo, isLibre, script, isUltimoPaso)
                    : gestor.Ejecutar(llamada, script.Script, timeout, herramienta: herramienta, herramientaEscritura: herramienta, descripcion: descripcion, grupo: grupo, instantanea: instantanea, isConTemporal: isConTemporal, isDirectorioLibre: isLibre, script: script, isUltimoPaso: isUltimoPaso);
            }
            catch
            {
                script.Borrar();
                throw;
            }

            peticionCreada?.Value = peticion;
            bool isSinTerminar = false;
            bool isCancelada = false;
            try
            {
                await peticion.Finalizacion.WaitAsync(timeout + opciones.EsperaTrasCtrlC + MargenEsperaHerramienta, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                // Flujo normal: no terminó en su plazo; se cancela abajo y el error dice qué pasó con el archivo.
                DepuracionInterna.Escribir($"escritura {peticion.IdTexto} sin terminar tras {timeout}: {ex.GetType().Name}: {ex.Message}");
                isSinTerminar = true;
            }
            catch (OperationCanceledException ex)
            {
                // Flujo normal: cancelada por quien llama; se cancela abajo y el error dice qué pasó con el archivo.
                DepuracionInterna.Escribir($"escritura {peticion.IdTexto} cancelada: {ex.GetType().Name}: {ex.Message}");
                isCancelada = true;
            }

            // Un plazo que vence (el de la escritura, o el de la llamada que la lanzó: plazoLlamada) no es una cancelación: la
            // petición termina en TiempoAgotado (Peticion.SolicitarCancelacion con plazo).
            if (isSinTerminar || isCancelada)
            {
                _ = peticion.SolicitarCancelacion(isSinTerminar ? timeout : plazoLlamada is { Token.IsCancellationRequested: true } vencido ? vencido.Duracion : null);
                await EsperarFinalizacionAsync(peticion).ConfigureAwait(false);
            }

            if (TrasFinalizarHerramientaPrueba is { } trasFinalizar)
                await trasFinalizar(peticion).ConfigureAwait(false);

            // Si se descartó el principio de la salida, pueden faltar anuncios: el informe no da nada por confirmado. Si se descartó
            // entera antes de leerla (el cierre de la sesión se adelantó), da esa causa.
            string salida = ReconstruirSalida(peticion, out SalidaLeidaEnum leida);
            InformeEscritura leido = InformeEscritura.Leer(salida, idMarcas, isSalidaCompleta: leida == SalidaLeidaEnum.Entera, peticion.SecretosSesion, leida == SalidaLeidaEnum.Descartada ? PorQueSinSalida(llamada.Sesion) : null);
            informe?.Value = leido;
            EstadoPeticionEnum estado = peticion.Estado;
            if (estado == EstadoPeticionEnum.Completado && !isCancelada)
                return (peticion, leido);

            if (peticion.IsRechazadaSoloLectura)
                throw new NativeSshException($"La escritura en '{RutaVisible(ruta)}' no se hizo y '{RutaVisible(ruta)}' no se ha modificado. {peticion.Aviso}", new ConexionSoloLecturaException(peticion.IsRechazoSinComprobar));

            // Terminó por el descarte de su sesión (también la rechazada al encolarla por eso): el texto de la descartada, antes que
            // el de otra sesión, que la llamaba «cerrada o cambiada» y pedía repetir con la ruta.
            if (IsNoEnviadaPorDescarte(peticion))
                throw ErrorDescartada(peticion);

            if (peticion.IsRechazadaOtraSesion)
            {
                string clave = llamada.Sesion.Destino.Clave;
                throw new NativeSshException(isConTemporal ? MensajeSesionDeLaSubida(queOtraSesion, ruta, clave, cuandoOtraSesion) : MensajeOtraSesionSinTemporal(queOtraSesion, ruta, clave, cuandoOtraSesion), new OtraSesionException());
            }

            if (IsNoEnviadaAlShell(peticion))
                throw new NativeSshException($"La escritura en '{RutaVisible(ruta)}' no se hizo: {DescribirNoEnviada(peticion)} '{RutaVisible(ruta)}' no se ha modificado. {peticion.Aviso}");

            // El shell lo recibió y lo rechazó antes de ejecutarlo (Peticion.IsNoEjecutada; el aviso dice por qué): no se hizo
            // nada, con certeza. Antes iba por el camino de una interrupción y el error decía a la vez que el script pudo
            // quedarse a medias y que no se ejecutó.
            if (peticion.IsNoEjecutada)
                throw new NativeSshException($"{queOtraSesion} '{RutaVisible(ruta)}' no se hizo y '{RutaVisible(ruta)}' no se ha modificado. {peticion.Aviso}");

            // Interrumpida y terminada sin que el comando llegara al shell (en la cola o mientras se abría el shell): no se
            // ejecutó nada, con certeza (IsInterrumpidaSinEnviar). Que la petición saliera de la cola (TiempoEjecucion > 0)
            // no dice que el script empezara: la apertura del shell puede durar segundos. Si la escritura del comando ya había
            // empezado, va al camino incierto aunque falte la señal: pudo quedarse a medias, tanto si la petición terminó en
            // ShellPerdido (falló la escritura) como en Cancelado (el cierre de la sesión, ssh_disconnect, la cortó;
            // SesionShell.BucleComandosAsync).
            string mensaje = describirInterrupcion is null
                ? leido.MensajeInterrupcion(ruta, estado, peticion.IdTexto, AvisoConTecleado(peticion), isEjecutada: !IsInterrumpidaSinEnviar(peticion))
                : $"{describirInterrupcion(peticion, estado)} {AvisoConTecleado(peticion)}".TrimEnd();
            throw isCancelada ? new OperationCanceledException(mensaje, cancellationToken) : new NativeSshException(mensaje);
        }

        // La petición no se envió porque la sesión del destino ya no es la de la llamada (Peticion.IsRechazadaOtraSesion), y lo
        // que se rechaza necesita el temporal que la llamada subió a su sesión, que no está en la nueva. 'ruta' es absoluta (una
        // relativa ya viene resuelta con el directorio de la llamada: RutaAbsolutaAsync). que: «La escritura en» o «La lectura
        // previa de»; cuando: en qué momento de la llamada se cerró o cambió la sesión.
        internal static string MensajeSesionDeLaSubida(string que, string ruta, string clave, string cuando) =>
            $"{que} '{RutaVisible(ruta)}' no se hizo y '{RutaVisible(ruta)}' no se ha modificado: la sesión con {clave} se cerró o cambió {cuando} (ssh_disconnect, o el destino lleva ahora a otra conexión), y lo subido está en un temporal de aquella sesión, así que no se ha enviado nada a ninguna otra sesión. Repite la llamada con la ruta '{RutaVisible(ruta)}'.";

        // Como MensajeSesionDeLaSubida, sin temporal de por medio (ssh_replace_file_content o un ssh_write_file pequeño): la
        // llamada no sigue en otra sesión. 'ruta' es absoluta (RutaAbsolutaAsync) y es con la que hay que repetirla: la sesión
        // nueva empieza en $HOME, y repetirla con la relativa que pidió el modelo escribía otro archivo (medido).
        internal static string MensajeOtraSesionSinTemporal(string que, string ruta, string clave, string cuando) =>
            $"{que} '{RutaVisible(ruta)}' no se hizo y '{RutaVisible(ruta)}' no se ha modificado: la sesión con {clave} se cerró o cambió {cuando} (ssh_disconnect, o el destino lleva ahora a otra conexión), y la llamada no sigue en otra sesión, así que no se ha enviado nada a ninguna otra. Repite la llamada con la ruta '{RutaVisible(ruta)}': la sesión nueva empezará en $HOME (el directorio fijado con ssh_set_cwd se olvidó con la anterior).";

        // Tras cancelar: el Ctrl+C llega al script y su trampa de salida termina antes de que el shell responda (o, si no
        // responde a tiempo, se cierra el canal). Acotado: si aun así no termina, el error dirá lo anunciado hasta entonces.
        // También deja de esperar al empezar el cierre de native_ssh (GestorSesiones.TokenCierreProceso): ya nadie leerá el error,
        // y la sesión se está cerrando. No con el token de la llamada, que aquí suele estar ya cancelado (o vencido su plazo, cuyo
        // error sí se responde): antes esperaba sus 7 s sin ningún token, y al cerrarse native_ssh con un servidor que no respondía
        // retenía la parada del host (el SDK espera a cada manejador) hasta después del SIGKILL de los clientes.
        private async Task EsperarFinalizacionAsync(Peticion peticion)
        {
            CancellationToken cierre = gestor.TokenCierreProceso;
            try
            {
                await peticion.Finalizacion.WaitAsync(opciones.EsperaTrasCtrlC + MargenEsperaHerramienta, cierre).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                // Flujo normal: sigue sin terminar; el error dirá lo que el script anunció hasta ahora.
                DepuracionInterna.Escribir($"petición {peticion.IdTexto} sin terminar tras el Ctrl+C: {ex.GetType().Name}: {ex.Message}");
            }
            catch (OperationCanceledException ex) when (cierre.IsCancellationRequested)
            {
                // Flujo normal: native_ssh se cierra; el error dirá lo que el script anunció hasta ahora.
                DepuracionInterna.Escribir($"petición {peticion.IdTexto} sin esperar más tras el Ctrl+C: native_ssh se cierra ({ex.Message})");
            }
        }
    }
}
