#!/usr/bin/env bash
# sshd en modo usuario para las pruebas de integración. Nunca toca ~/.ssh ni servidores reales.
# Uso: pruebas/sshd-local.sh iniciar|parar
# Deja en pruebas/.estado/ (o en NATIVE_SSH_DIR_ESTADO): cliente_ed25519, known_hosts, puerto y sshd.log.
# NATIVE_SSH_FORCE_COMMAND cambia el shell forzado (por defecto /bin/bash -l), p. ej. para simular un login lento.
# El ForceCommand real es un envoltorio: los canales exec ejecutan su comando con bash y el shell interactivo, el forzado.
# NATIVE_SSH_SSHD_EXTRA añade líneas al final de sshd_config (p. ej. "MaxSessions 2").
# La cuenta de las sesiones es la de quien lo lanza, pero con su directorio de passwd en un home de prueba nuevo en cada
# 'iniciar' (home-pruebas.c, precargada en sshd y en cada sesión): HOME, el directorio inicial, '~' y lo relativo van ahí,
# nunca al home real. Lo crea en NATIVE_SSH_HOME_PRUEBAS (un directorio vacío, fuera del home real) o, sin ella, con
# mktemp en TMPDIR; deja su ruta en DIR/home_pruebas y no lo borra (lo hace quien lo pidió). Si una sesión no lo ve como
# su home, para el sshd y falla: ninguna prueba llega a correr contra el home real.
# Confinado por defecto: el sshd y sus sesiones corren en un espacio de nombres de usuario y de montaje propio (sin root:
# unshare con el uid de quien lo lanza y sus capacidades del espacio solo para los montajes, que se sueltan antes de lanzar
# sshd). Dentro, sudo, su, pkexec, doas, run0 (systemd-run), sudoedit y systemd-run son un stub que no hace nada y sale con
# 126, el bus del sistema no existe (/dev/null encima de su socket), ni los demás sockets de /run que admitían la conexión
# de la sesión al arrancar (systemd y sus servicios por varlink, polkit, el sshd del sistema por un socket unix: /dev/null
# encima de cada uno), /run/user/<uid> está vacío (el gestor de systemd del usuario, su bus, el agente de gpg), el agente
# de SSH_AUTH_SOCK está tapado, ~/.ssh y el directorio de gpg del home real están vacíos, el home real es de solo lectura
# (salvo DIR y TMPDIR si están dentro), /var/tmp es un tmpfs propio de cada sshd (los temporales que el producto deja allí,
# como los de las subidas, no llegan al /var/tmp/native_ssh-<usuario> de quien lanza las pruebas; DIR, TMPDIR y el home de
# prueba no pueden estar dentro), /tmp también (lo que el producto deja en /tmp/native_ssh-<usuario>, como las salidas de
# guardarSalida, no llega al de quien lanza las pruebas), salvo TMPDIR, DIR y el home de prueba si están en él y los
# directorios de NATIVE_SSH_SSHD_TMP_VISIBLES (rutas separadas por ':'), que se ven tal cual (TMPDIR no puede ser /tmp, y
# lo que se cree después directamente en /tmp no lo ven las sesiones), y ningún programa con setuid gana privilegios (el
# uid 0 del anfitrión no está mapeado y
# el núcleo no aplica el setuid). Antes de dar el sshd por arrancado, una sesión real comprueba, sin ejecutar ninguno de
# esos programas ni conectarse a nada (type -ap, stat, test, find -writable y ls), que cada uno resuelve al stub, que el uid
# 0 no está mapeado, que el bus no es un socket, que ningún socket de /run admite su conexión (en el sistema de archivos de
# /run y en el de /run/user/<uid>: find -xdev no entra en los montados dentro, que son de root o de datos), que lo tapado
# está tapado y vacío (un directorio que no se puede listar no cuenta como vacío), que el home real no se puede escribir,
# que /var/tmp y /tmp no son los del anfitrión y que lo visible de /tmp es lo del anfitrión (mismo dispositivo e inodo);
# si no, para el sshd y falla. Con un salto de línea en SSH_AUTH_SOCK, GNUPGHOME, TMPDIR o NATIVE_SSH_SSHD_TMP_VISIBLES no
# arranca: la lista de lo tapado va por líneas. Lo comprobado queda en DIR/confinado. No
# tapa: los espacios de nombres de pid y de red, que son los del anfitrión (docs/pruebas.md, «Límite:»). Lo que se
# ve distinto dentro: lo que es de root o de otro usuario aparece como de nobody (65534), no se puede dar una ACL ni un
# dueño a un uid sin mapear, y un unshare con rangos (newuidmap) no funciona. Las pruebas que lo
# necesitan (en el proceso de pruebas, con su arnés de programas) piden la vista del anfitrión con
# NATIVE_SSH_SSHD_VISTA_ANFITRION=1, y entonces no se escribe DIR/confinado.
# Modo «cuenta de pruebas»: con NATIVE_SSH_CUENTA_USUARIO (y NATIVE_SSH_CUENTA_PUERTO, NATIVE_SSH_CUENTA_CLAVE,
# NATIVE_SSH_CUENTA_KNOWN_HOSTS y, si no es 127.0.0.1, NATIVE_SSH_CUENTA_HOST), las pruebas van a un sshd que ya está en
# marcha (el del sistema) con otra cuenta que la de quien las lanza: no se arranca ni se para nada. 'iniciar' solo
# comprueba con una sesión que la cuenta no es la de quien lanza las pruebas y que su sesión empieza en su propio
# directorio de passwd, y escribe ese directorio en DIR/home_pruebas; 'parar' no hace nada.
set -euo pipefail
# Sin volcados de memoria de nada de lo que se lanza desde aquí (sshd, sus sesiones, el binario): un aborto deja su
# entrada en coredumpctl, pero no guarda la memoria del proceso.
ulimit -c 0

DIR="${NATIVE_SSH_DIR_ESTADO:-$(cd "$(dirname "$0")" && pwd)/.estado}"
PUERTO="${NATIVE_SSH_PUERTO_PRUEBAS:-22022}"
FORCE_COMMAND="${NATIVE_SSH_FORCE_COMMAND:-/bin/bash -l}"
SSHD="${NATIVE_SSH_SSHD:-$(command -v sshd || echo /usr/sbin/sshd)}"

# Vivo y no zombi (un zombi ya no escucha; solo falta que su padre lo recoja).
vivo() {
    local estado
    estado="$(ps -o stat= -p "$1" 2>/dev/null)" || return 1
    [[ -n "$estado" && "$estado" != Z* ]]
}

# Espera hasta 'decimas' décimas de segundo a que el proceso termine.
esperar_fin() {
    local i
    for i in $(seq 1 "$2"); do
        vivo "$1" || return 0
        sleep 0.1
    done
    ! vivo "$1"
}

# Procesos que cuelgan del maestro: los sshd-session de cada conexión y lo que ejecutan.
descendientes() {
    local hijo
    for hijo in $(pgrep -P "$1"); do
        echo "$hijo"
        descendientes "$hijo"
    done
}

# Si el proceso es el sshd de este directorio: 'iniciar' lo lanza con su configuración, por la ruta sin enlaces, y sshd la conserva
# en el título que se pone después. Una pasada cortada (KILL, un corte de luz) deja en disco su sshd.pid y, cuando se vuelve a
# mirar, ese pid puede ser ya de otro proceso del usuario.
es_su_sshd() {
    [[ "$(tr '\0' ' ' 2>/dev/null < "/proc/$1/cmdline" || true)" == *" -f $(cd -P -- "$DIR" && pwd -P)/sshd_config "* ]]
}

# No vuelve hasta que el sshd ha terminado (TERM y, si en 3 s no basta, KILL) y su puerto ya no acepta conexiones:
# quien lo arranque justo después (otra instancia de las pruebas, la siguiente pasada) lo encuentra libre. Las sesiones
# que quedaran detenidas (una prueba que muere con el servidor congelado con SIGSTOP antes de reanudarlo) no terminan
# solas al morir el maestro: se reanudan y se matan.
parar() {
    [[ -f "$DIR/sshd.pid" ]] || return 0
    local pid puerto i sesiones
    pid="$(cat "$DIR/sshd.pid")"
    if ! es_su_sshd "$pid"; then
        # Por stderr: quien lanza 'iniciar' lee el puerto en su salida.
        ! vivo "$pid" || echo "no se para el proceso $pid: es el de un sshd.pid viejo y ya no es el sshd de $DIR" >&2
        rm -f "$DIR/sshd.pid"
        return 0
    fi
    puerto="$(cat "$DIR/puerto" 2>/dev/null || echo "$PUERTO")"
    sesiones="$(descendientes "$pid" || true)"
    kill "$pid" 2>/dev/null || true
    if ! esperar_fin "$pid" 30; then
        kill -KILL "$pid" 2>/dev/null || true
        esperar_fin "$pid" 20 || { echo "sshd ($pid) no terminó" >&2; return 1; }
    fi
    for i in $sesiones; do
        kill -CONT "$i" 2>/dev/null || true
        kill -KILL "$i" 2>/dev/null || true
    done
    for i in $(seq 1 50); do
        (exec 3<>"/dev/tcp/127.0.0.1/$puerto") 2>/dev/null || break
        sleep 0.1
    done
    rm -f "$DIR/sshd.pid"
}

# Directorio de passwd real de la cuenta, físico (sin la biblioteca precargada: este script no la carga).
home_real() {
    local h
    h="$(getent passwd "$(id -un)" | cut -d: -f6)"
    [[ -n "$h" && -d "$h" ]] || { echo "no se pudo leer el directorio de passwd de $(id -un)" >&2; return 1; }
    (cd -P -- "$h" && pwd -P)
}

# Solo caracteres que se pueden meter entre comillas simples de sh y dobles de C sin escapar nada.
ruta_segura() {
    [[ "$1" == /* && "$1" != *[!A-Za-z0-9._/+-]* ]]
}

# El home de prueba: el que se pide (vacío y fuera del home real) o uno nuevo; en DIR/home_pruebas.
preparar_home() {
    local real="$1" h creado=""
    if [[ -n "${NATIVE_SSH_HOME_PRUEBAS:-}" ]]; then
        h="$NATIVE_SSH_HOME_PRUEBAS"
        mkdir -p -- "$h"
    else
        h="$(mktemp -d "${TMPDIR:-/tmp}/ns_home_XXXXXXXX")"
        creado="$h"
    fi
    h="$(cd -P -- "$h" && pwd -P)"
    # Si no pasa la validación, el que creó mktemp (vacío) se borra: aún no está en DIR/home_pruebas y nadie más lo borraría.
    # El que se pidió con NATIVE_SSH_HOME_PRUEBAS no: es de quien lo pidió.
    ruta_segura "$h" || { echo "el home de prueba '$h' lleva caracteres que no se admiten" >&2; [[ -z "$creado" ]] || rmdir -- "$creado"; return 1; }
    case "$h/" in
        "$real"/*) echo "el home de prueba '$h' está dentro del home real ('$real')" >&2; [[ -z "$creado" ]] || rmdir -- "$creado"; return 1 ;;
    esac
    case "$real/" in
        "$h"/*) echo "el home de prueba '$h' contiene el home real ('$real')" >&2; [[ -z "$creado" ]] || rmdir -- "$creado"; return 1 ;;
    esac
    [[ -z "$(ls -A -- "$h")" ]] || { echo "el home de prueba '$h' no está vacío" >&2; return 1; }
    chmod 700 -- "$h"
    printf '%s\n' "$h" > "$DIR/home_pruebas"
    printf '%s' "$h"
}

# La orden que da, en una línea marcada, el directorio inicial, '~usuario' y HOME de la sesión.
orden_home() {
    printf 'printf "NSHOME:%%s|%%s|%%s\\n" "$(pwd -P)" ~%s "$HOME"' "$1"
}

# Comprueba por una sesión real que el sshd da el home de prueba (el directorio inicial y '~usuario'; HOME solo se
# muestra: una prueba puede ponerle otro valor con SetEnv, y ese es suyo, no el real). Sin leer ~/.ssh: configuración
# vacía, la clave y el known_hosts de DIR, y sin agente. La orden es la de comprobación de force-command.sh (con la marca
# de esta instancia), que no carga BASH_ENV ni ENV: un perfil de prueba que cambie HOME o el directorio en los canales
# exec no la confunde. La misma orden va por la entrada: con un ForceCommand de la prueba que no ejecuta el comando
# pedido (un bash de login que lee la entrada), la ejecuta él.
comprobar_home_sesion() {
    local esperado="$1" visto
    visto="$(printf '%s\nexit\n' "$(orden_home "$(id -un)")" | ssh -F /dev/null -i "$DIR/cliente_ed25519" -o IdentitiesOnly=yes -o IdentityAgent=none \
        -o UserKnownHostsFile="$DIR/known_hosts" -o GlobalKnownHostsFile=/dev/null -o StrictHostKeyChecking=yes \
        -o BatchMode=yes -o ConnectTimeout=10 -p "$PUERTO" "$(id -un)@127.0.0.1" \
        "ns-comprobar-home-$2" 2>>"$DIR/comprobacion_home.log" | sed -n 's/^NSHOME://p' | head -n 1)" || true
    [[ "$visto" == "$esperado|$esperado|"* ]] && return 0
    echo "la sesión del sshd de pruebas no está en el home de prueba: esperado '$esperado', visto '$visto'" >&2
    return 1
}

# Modo cuenta de pruebas: la sesión de la cuenta empieza en su directorio de passwd, que no es el home de quien lanza las
# pruebas ni está dentro de él.
iniciar_cuenta() {
    local usuario="$NATIVE_SSH_CUENTA_USUARIO" puerto="${NATIVE_SSH_CUENTA_PUERTO:-}" host="${NATIVE_SSH_CUENTA_HOST:-127.0.0.1}"
    local clave="${NATIVE_SSH_CUENTA_CLAVE:-}" conocidos="${NATIVE_SSH_CUENTA_KNOWN_HOSTS:-}" real propio visto
    [[ -n "$puerto" && -f "$clave" && -f "$conocidos" ]] \
        || { echo "modo cuenta de pruebas: faltan NATIVE_SSH_CUENTA_PUERTO, NATIVE_SSH_CUENTA_CLAVE o NATIVE_SSH_CUENTA_KNOWN_HOSTS" >&2; return 1; }
    [[ "$usuario" != "$(id -un)" ]] || { echo "modo cuenta de pruebas: la cuenta '$usuario' es la de quien lanza las pruebas" >&2; return 1; }
    real="$(home_real)"
    propio="$(getent passwd "$usuario" | cut -d: -f6)"
    [[ -n "$propio" ]] || { echo "modo cuenta de pruebas: la cuenta '$usuario' no está en passwd" >&2; return 1; }
    case "$propio/" in
        "$real"/*) echo "modo cuenta de pruebas: el home de '$usuario' ('$propio') está dentro del home real ('$real')" >&2; return 1 ;;
    esac
    mkdir -p "$DIR"
    visto="$(ssh -F /dev/null -i "$clave" -o IdentitiesOnly=yes -o IdentityAgent=none -o UserKnownHostsFile="$conocidos" \
        -o GlobalKnownHostsFile=/dev/null -o StrictHostKeyChecking=yes -o BatchMode=yes -o ConnectTimeout=10 \
        -p "$puerto" "$usuario@$host" "$(orden_home "$usuario")" 2>>"$DIR/comprobacion_home.log" | sed -n 's/^NSHOME://p' | head -n 1)" || true
    [[ "$visto" == "$propio|$propio|$propio" ]] \
        || { echo "modo cuenta de pruebas: la sesión de '$usuario' no está en su home ('$propio'): visto '$visto'" >&2; return 1; }
    printf '%s\n' "$propio" > "$DIR/home_pruebas"
    echo "$puerto"
}

# Lo que el confinamiento tapa además por su ruta, una línea «tipo ruta» por cada cosa (confinar.sh lo tapa y la sesión
# lo comprueba): el agente ssh de quien lanza las pruebas (SSH_AUTH_SOCK, si es un socket) y ~/.ssh y el directorio de
# gpg del home real (y GNUPGHOME), que quedan vacíos: claves, sockets de ControlMaster y del agente. Lo que esté en
# /run/user/<uid> ya lo tapa su tmpfs. El home real, de solo lectura, salvo lo que sshd y las sesiones tienen que
# escribir si está en él: DIR (el log y el pid de sshd) y TMPDIR (lo que las pruebas preparan para las sesiones). Y lo de
# /tmp que las sesiones tienen que ver, porque el suyo es un tmpfs propio: TMPDIR, DIR y el home de prueba (el segundo
# argumento) si están en /tmp, y los directorios de NATIVE_SSH_SSHD_TMP_VISIBLES; cada uno tiene que existir y ninguno
# puede ser el propio /tmp (sería todo). Uno dentro de otro ya visible no se repite. La lista
# va por líneas y cada ruta tal cual, con sus espacios: confinar.sh y la comprobación la leen entera, sin recortarla. Una
# ruta con un salto de línea no cabe en ella: en vez de dejarla sin tapar, falla y no se arranca nada.
tapados() {
    local real="$1" home_p="$2" d v e previo visibles=() extra=()
    for v in SSH_AUTH_SOCK GNUPGHOME TMPDIR NATIVE_SSH_SSHD_TMP_VISIBLES; do
        [[ "${!v:-}" != *$'\n'* ]] || { echo "$v lleva un salto de línea: el confinamiento del sshd de pruebas no puede taparla; no se arranca" >&2; return 1; }
    done
    [[ "$real" != *$'\n'* ]] || { echo "el home real ('$real') lleva un salto de línea: el confinamiento del sshd de pruebas no puede taparlo; no se arranca" >&2; return 1; }
    if [[ -n "${SSH_AUTH_SOCK:-}" && -S "$SSH_AUTH_SOCK" ]]; then
        printf 'agente %s\n' "$SSH_AUTH_SOCK"
    fi
    for d in "$real/.ssh" "$real/.gnupg" "${GNUPGHOME:-}"; do
        if [[ -n "$d" && -d "$d" ]]; then
            printf 'vacio %s\n' "$d"
        fi
    done
    printf 'home %s\n' "$real"
    for d in "$DIR" "$(cd -P -- "${TMPDIR:-/tmp}" && pwd -P)"; do
        case "$d/" in
            "$real"/*) printf 'escribible %s\n' "$d" ;;
        esac
    done
    IFS=: read -r -a extra <<< "${NATIVE_SSH_SSHD_TMP_VISIBLES:-}"
    for v in "${TMPDIR:-/tmp}" "$DIR" "$home_p" "${extra[@]}"; do
        [[ -n "$v" ]] || continue
        d="$(cd -P -- "$v" 2>/dev/null && pwd -P)" || { echo "'$v' no existe o no es un directorio: el sshd de pruebas no puede dejar que lo vean sus sesiones (TMPDIR, el directorio de estado, el home de prueba o NATIVE_SSH_SSHD_TMP_VISIBLES); no se arranca" >&2; return 1; }
        [[ "$d" != /tmp ]] || { echo "'$v' es /tmp: en las sesiones del sshd de pruebas, /tmp es un tmpfs propio que solo deja ver directorios propios de /tmp (TMPDIR, el directorio de estado, el home de prueba y NATIVE_SSH_SSHD_TMP_VISIBLES); usa uno propio, dentro de /tmp o fuera; no se arranca" >&2; return 1; }
        case "$d" in /tmp/*) ;; *) continue ;; esac
        previo=""
        for e in "${visibles[@]}"; do case "$d/" in "$e"/*) previo=si ;; esac; done
        [[ -z "$previo" ]] || continue
        visibles+=("$d")
        printf 'visible %s\n' "$d"
    done
}

# Los programas privilegiados del anfitrión que nunca se ejecutan en el sshd de las pruebas, y dónde se buscan además del PATH.
PRIVILEGIADOS="sudo su pkexec doas run0 sudoedit systemd-run"
DIRECTORIOS_SISTEMA="/usr/local/sbin /usr/local/bin /usr/sbin /usr/bin /sbin /bin"

# El stub y el guion que monta el confinamiento (corre dentro del espacio nuevo, con sus capacidades): un stub encima de
# cada programa privilegiado que exista (mount --bind sigue los enlaces: encima de su fichero real), /dev/null encima del
# socket del bus del sistema, un /etc/group sin el grupo tty, un tmpfs vacío encima de /run/user/<uid> (el gestor de
# systemd del usuario y su bus, el agente de gpg y lo demás de la sesión del usuario), un tmpfs propio en /var/tmp (lo que
# el producto deja allí no llega al del anfitrión), otro en /tmp con lo visible de DIR/tapados montado encima desde el /tmp
# del anfitrión (la lista se abre antes de taparlo, porque DIR puede estar dentro, y mientras se monta, el /tmp del
# anfitrión se ve en un directorio del /var/tmp propio, que se suelta entero y se borra al acabar: lo que el anfitrión tenga
# montado dentro de /tmp, como un FUSE de AppImage, llega bloqueado al espacio de usuario nuevo y no se puede desmontar
# suelto, así que umount -R fallaría; umount -l suelta la copia con todo lo que lleva), /dev/null encima de cada socket de
# /run al que la sesión podría conectarse (systemd por varlink, polkit, el sshd del sistema por un socket unix, el
# journal: los que hay al arrancar), lo de DIR/tapados (el agente de SSH_AUTH_SOCK con /dev/null; ~/.ssh y el directorio
# de gpg del home real, vacíos; el home real de solo lectura con sus montajes, que da submontajes.awk desde
# /proc/self/mountinfo con sus escapes deshechos, salvo lo escribible; cada línea de DIR/tapados se lee entera, con los
# espacios de su ruta) y, al final, suelta
# todas las capacidades antes de lanzar lo que sigue (sshd). find -type toma el tipo de la entrada del directorio, que
# sigue diciendo socket con /dev/null encima: el tipo real lo da test -S. El grupo tty (como todo lo que no es de la
# cuenta) no está mapeado en el espacio: el pty nuevo se ve de 65534 y el chown a tty que hace sshd al abrir un shell con
# terminal da EINVAL (sshd aborta la sesión; medido en sondas/m8/pty_ns.out.txt). Sin tty en /etc/group, sshd pone el
# grupo de la cuenta, que sí está mapeado. Los programas de los montajes van sin LD_PRELOAD (la biblioteca del home de
# prueba, que con DIR en /tmp no se encuentra mientras /tmp está tapado): se le devuelve a lo que se lanza al final.
preparar_confinamiento() {
    cp -- "$(cd "$(dirname "$0")" && pwd)/submontajes.awk" "$DIR/submontajes.awk"
    grep -v '^tty:' /etc/group > "$DIR/group-sin-tty"
    chmod 644 "$DIR/group-sin-tty"
    printf '#!/bin/sh\necho "native_ssh (pruebas): $0 es un programa privilegiado del anfitrión y en el sshd de las pruebas no se ejecuta" >&2\nexit 126\n' > "$DIR/stub-privilegiado"
    chmod 755 "$DIR/stub-privilegiado"
    {
        echo '#!/bin/sh'
        echo 'set -eu'
        echo 'precarga="${LD_PRELOAD-}"'
        echo 'unset LD_PRELOAD'
        printf 'stub=%s\n' "'$DIR/stub-privilegiado'"
        printf 'for d in %s; do\n' "$DIRECTORIOS_SISTEMA"
        printf '    for n in %s; do\n' "$PRIVILEGIADOS"
        echo '        [ -e "$d/$n" ] || continue'
        echo '        r="$(readlink -f -- "$d/$n")"'
        echo '        case " ${montados:-} " in *" $r "*) continue ;; esac'
        echo '        mount --bind "$stub" "$r"'
        echo '        montados="${montados:-} $r"'
        echo '    done'
        echo 'done'
        echo 'if [ -e /run/dbus/system_bus_socket ]; then mount --bind /dev/null /run/dbus/system_bus_socket; fi'
        printf 'mount --bind %s /etc/group\n' "'$DIR/group-sin-tty'"
        echo 'u="$(id -u)"'
        echo 'if [ -d "/run/user/$u" ]; then mount -t tmpfs -o mode=0700,size=1m tmpfs "/run/user/$u"; fi'
        echo 'mount -t tmpfs -o mode=1777 tmpfs /var/tmp'
        printf 'exec 3< %s\n' "'$DIR/tapados'"
        echo 'mkdir /var/tmp/.ns-tmp-anfitrion'
        echo 'mount --rbind /tmp /var/tmp/.ns-tmp-anfitrion'
        echo 'mount -t tmpfs -o mode=1777 tmpfs /tmp'
        echo 'while IFS= read -r l; do t="${l%% *}"; p="${l#* }"'
        echo '    if [ "$t" = visible ]; then mkdir -p "$p"; mount --rbind "/var/tmp/.ns-tmp-anfitrion/${p#/tmp/}" "$p"; fi'
        echo 'done <&3'
        echo 'exec 3<&-'
        echo 'umount -l /var/tmp/.ns-tmp-anfitrion'
        echo 'rmdir /var/tmp/.ns-tmp-anfitrion'
        echo 'find /run -xdev -type s -writable 2>/dev/null | while IFS= read -r s; do if [ -S "$s" ]; then mount --bind /dev/null "$s"; fi; done'
        echo 'while IFS= read -r l; do t="${l%% *}"; p="${l#* }"'
        echo '    case "$t" in'
        echo '        agente) if [ -S "$p" ]; then mount --bind /dev/null "$p"; fi ;;'
        echo '        vacio) if [ -d "$p" ]; then mount -t tmpfs -o mode=0700,size=1m tmpfs "$p"; fi ;;'
        echo '    esac'
        printf 'done < %s\n' "'$DIR/tapados'"
        echo 'while IFS= read -r l; do t="${l%% *}"; p="${l#* }"'
        echo '    if [ "$t" = home ] && [ -d "$p" ]; then'
        echo '        mount --rbind "$p" "$p"'
        echo '        mount -o remount,bind,ro "$p"'
        printf '        subs="$(LC_ALL=C H="$p/" awk -f %s /proc/self/mountinfo)"\n' "'$DIR/submontajes.awk'"
        echo '        printf "%s\n" "$subs" | while IFS= read -r m; do [ -z "$m" ] || mount -o remount,bind,ro "$m"; done'
        echo '    fi'
        printf 'done < %s\n' "'$DIR/tapados'"
        echo 'while IFS= read -r l; do t="${l%% *}"; p="${l#* }"'
        echo '    if [ "$t" = escribible ] && [ -d "$p" ]; then mount --bind "$p" "$p"; mount -o remount,bind,rw "$p"; fi'
        printf 'done < %s\n' "'$DIR/tapados'"
        echo 'if [ -n "$precarga" ]; then LD_PRELOAD="$precarga"; export LD_PRELOAD; fi'
        echo 'exec setpriv --inh-caps=-all --ambient-caps=-all --bounding-set=-all -- "$@"'
    } > "$DIR/confinar.sh"
    chmod 700 "$DIR/confinar.sh"
}

# La orden que da, en líneas marcadas, a qué resuelve cada programa privilegiado (todo lo del PATH de la sesión y de los
# directorios del sistema, con su dispositivo e inodo), el mapa de uid, el tipo del socket del bus, los sockets de /run
# (y de /run/user/<uid>) que admiten su conexión (find -writable mira el permiso con access(2), sin conectarse), lo de
# DIR/tapados (si el agente sigue siendo un socket, cuántas entradas tiene cada directorio vaciado, si el home real se
# puede escribir y si lo escribible lo es; test -w mira el permiso con access(2)) y las capacidades de la sesión. No
# ejecuta ninguno de esos programas: type -ap es de bash y stat solo mira el fichero. stat, tr y sed van con 'command -p'
# (los del sistema): una prueba puede poner en el PATH de la sesión los suyos (un stat falso con SetEnv PATH).
orden_confinamiento() {
    printf 'for n in %s; do for p in $(type -ap "$n") ' "$PRIVILEGIADOS"
    local d
    for d in $DIRECTORIOS_SISTEMA; do printf '%s/$n ' "$d"; done
    printf '; do [ -e "$p" ] && printf "NSCONF:%%s %%s %%s\\n" "$n" "$p" "$(command -p stat -L -c %%d:%%i -- "$p")"; done; done; '
    printf 'printf "NSCONF_UID:%%s\\n" "$(command -p tr -s " " < /proc/self/uid_map | command -p tr "\\n" ";")"; '
    printf 'printf "NSCONF_BUS:%%s\\n" "$(command -p stat -L -c %%F /run/dbus/system_bus_socket 2>&1)"; '
    printf 'printf "NSCONF_VARTMP:%%s\\n" "$(command -p stat -L -c %%d:%%i /var/tmp 2>&1)"; '
    printf 'printf "NSCONF_TMP:%%s\\n" "$(command -p stat -L -c %%d:%%i /tmp 2>&1)"; '
    printf 'printf "NSCONF_SOCKETS:%%s\\n" "$(command -p find /run "/run/user/$(command -p id -u)" -xdev -type s -writable 2>/dev/null | while IFS= read -r s; do [ -S "$s" ] && printf "%%s " "$s"; done)"; '
    printf 'while IFS= read -r l; do t="${l%%%% *}"; p="${l#* }"; case "$t" in agente) printf "NSCONF_AGENTE:%%s %%s\\n" "$(test -S "$p" && echo socket || echo tapado)" "$p" ;; vacio) printf "NSCONF_VACIO:%%s %%s\\n" "$(if c="$(command -p ls -A -- "$p")"; then printf "%%s" "$c" | command -p wc -c; else echo no-listable; fi)" "$p" ;; home) printf "NSCONF_HOME:%%s\\n" "$(test -w "$p" && echo escribible || echo solo-lectura)" ;; escribible) printf "NSCONF_ESCRIBIBLE:%%s %%s\\n" "$(test -w "$p" && echo si || echo no)" "$p" ;; visible) printf "NSCONF_VISIBLE:%%s %%s\\n" "$(command -p stat -L -c %%d:%%i -- "$p" 2>&1)" "$p" ;; esac; done < %s; ' "$DIR/tapados"
    printf 'printf "NSCONF_CAP:%%s\\n" "$(command -p sed -n "s/^CapEff:[[:space:]]*//p" /proc/self/status)"'
}

# Comprueba por una sesión real (como comprobar_home_sesion) lo que dice orden_confinamiento: cada programa privilegiado
# que la sesión encuentra es el stub (mismo dispositivo e inodo), el uid 0 del anfitrión no está mapeado, el bus del
# sistema no es un socket, su /var/tmp y su /tmp no son los del anfitrión (otro dispositivo o inodo), ningún socket de
# /run admite su conexión, lo de DIR/tapados está tapado y vacío, el home real
# no se puede escribir y lo que tiene que escribirse sí, lo visible de /tmp es lo del anfitrión (mismo dispositivo e
# inodo; todo responde) y la sesión no tiene capacidades. Deja lo visto
# en DIR/confinado; si algo no cuadra, falla.
comprobar_confinamiento() {
    local visto stub vartmp tmp linea fallos="" n p ino
    stub="$(stat -L -c %d:%i -- "$DIR/stub-privilegiado")"
    vartmp="$(stat -L -c %d:%i /var/tmp)"
    tmp="$(stat -L -c %d:%i /tmp)"
    visto="$(printf '%s\nexit\n' "$(orden_confinamiento)" | ssh -F /dev/null -i "$DIR/cliente_ed25519" -o IdentitiesOnly=yes -o IdentityAgent=none \
        -o UserKnownHostsFile="$DIR/known_hosts" -o GlobalKnownHostsFile=/dev/null -o StrictHostKeyChecking=yes \
        -o BatchMode=yes -o ConnectTimeout=10 -p "$PUERTO" "$(id -un)@127.0.0.1" \
        "ns-comprobar-confinamiento-$1" 2>>"$DIR/comprobacion_confinamiento.log" | grep -a '^NSCONF')" || true
    while IFS= read -r linea; do
        case "$linea" in
            NSCONF:*)
                read -r n p ino <<< "${linea#NSCONF:}"
                [[ "$ino" == "$stub" ]] || fallos+=" $n=$p($ino)" ;;
            NSCONF_UID:*)
                [[ "${linea#NSCONF_UID:}" =~ (^|;)\ ?[0-9]+\ 0\  ]] && fallos+=" uid0-mapeado" ;;
            NSCONF_BUS:*)
                [[ "${linea#NSCONF_BUS:}" == *socket* ]] && fallos+=" bus-del-sistema" ;;
            NSCONF_VARTMP:*)
                [[ "${linea#NSCONF_VARTMP:}" == "$vartmp" ]] && fallos+=" var-tmp-del-anfitrion" ;;
            NSCONF_TMP:*)
                [[ "${linea#NSCONF_TMP:}" == "$tmp" ]] && fallos+=" tmp-del-anfitrion" ;;
            NSCONF_SOCKETS:*)
                [[ -n "${linea#NSCONF_SOCKETS:}" ]] && fallos+=" sockets-de-/run(${linea#NSCONF_SOCKETS:})" ;;
            NSCONF_AGENTE:*)
                [[ "${linea#NSCONF_AGENTE:}" == tapado\ * ]] || fallos+=" agente(${linea#NSCONF_AGENTE:})" ;;
            NSCONF_VACIO:*)
                [[ "${linea#NSCONF_VACIO:}" == 0\ * ]] || fallos+=" no-vacio(${linea#NSCONF_VACIO:})" ;;
            NSCONF_HOME:*)
                [[ "${linea#NSCONF_HOME:}" == solo-lectura ]] || fallos+=" home-real-escribible" ;;
            NSCONF_ESCRIBIBLE:*)
                [[ "${linea#NSCONF_ESCRIBIBLE:}" == si\ * ]] || fallos+=" no-escribible(${linea#NSCONF_ESCRIBIBLE:})" ;;
            NSCONF_VISIBLE:*)
                p="${linea#NSCONF_VISIBLE:}"; p="${p#* }"
                [[ "${linea#NSCONF_VISIBLE:}" == "$(stat -L -c %d:%i -- "$p" 2>&1) $p" ]] || fallos+=" no-visible(${linea#NSCONF_VISIBLE:})" ;;
            NSCONF_CAP:*)
                [[ "${linea#NSCONF_CAP:}" == 0000000000000000 ]] || fallos+=" capacidades=${linea#NSCONF_CAP:}" ;;
        esac
    done <<< "$visto"
    [[ "$visto" == *NSCONF_UID:* && "$visto" == *NSCONF_BUS:* && "$visto" == *NSCONF_VARTMP:* && "$visto" == *NSCONF_TMP:* && "$visto" == *NSCONF_SOCKETS:* && "$visto" == *NSCONF_CAP:* ]] || fallos+=" sin-respuesta"
    [[ "$(grep -c '^' "$DIR/tapados")" == "$(grep -ac '^NSCONF_\(AGENTE\|VACIO\|HOME\|ESCRIBIBLE\|VISIBLE\):' <<< "$visto")" ]] || fallos+=" sin-respuesta-de-lo-tapado"
    if [[ -n "$fallos" ]]; then
        echo "el sshd de pruebas no está confinado:$fallos (visto: $(tr '\n' ' ' <<< "$visto"))" >&2
        return 1
    fi
    { echo "stub $stub"; printf '%s\n' "$visto"; } > "$DIR/confinado"
}

iniciar() {
    parar
    mkdir -p "$DIR"
    chmod 700 "$DIR"
    DIR="$(cd -P -- "$DIR" && pwd -P)"
    ruta_segura "$DIR" || { echo "el directorio de estado '$DIR' lleva caracteres que no se admiten" >&2; return 1; }
    local real home_p biblioteca marca
    marca="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"
    real="$(home_real)"
    home_p="$(preparar_home "$real")"
    biblioteca="$DIR/home-pruebas.so"
    cc -shared -fPIC -O2 -o "$biblioteca" -DNS_USUARIO="\"$(id -un)\"" -DNS_HOME="\"$home_p\"" \
        "$(cd "$(dirname "$0")" && pwd)/home-pruebas.c" -ldl
    # Antes de arrancar nada: con la biblioteca, la cuenta tiene el home de prueba.
    [[ "$(LD_PRELOAD="$biblioteca" bash --norc --noprofile -c 'printf %s ~'"$(id -un)")" == "$home_p" ]] \
        || { echo "la biblioteca del home de prueba no cambia el directorio de passwd" >&2; return 1; }
    [[ -f "$DIR/host_ed25519" ]] || ssh-keygen -q -t ed25519 -N '' -f "$DIR/host_ed25519"
    [[ -f "$DIR/cliente_ed25519" ]] || ssh-keygen -q -t ed25519 -N '' -f "$DIR/cliente_ed25519"
    cp "$DIR/cliente_ed25519.pub" "$DIR/authorized_keys"
    echo "[127.0.0.1]:$PUERTO $(cut -d' ' -f1,2 "$DIR/host_ed25519.pub")" > "$DIR/known_hosts"
    echo "$PUERTO" > "$DIR/puerto"

    # Un ForceCommand a secas sustituiría también los comandos de los canales exec por el login. Es de sh: un script de bash
    # leería BASH_ENV al arrancar y otra vez en el bash del comando, y en un servidor real se lee una sola. Con bash de shell de
    # usuario se lee igualmente de más: sshd lanza esto con él (PerfilPorBashEnvTests lo exige y lo dice; docs/pruebas.md).
    {
        echo '#!/bin/sh'
        printf "LD_PRELOAD='%s'\nexport LD_PRELOAD\n" "$biblioteca"
        printf 'if [ "${SSH_ORIGINAL_COMMAND:-}" = "ns-comprobar-home-%s" ]; then\n' "$marca"
        printf '    exec /usr/bin/env -u BASH_ENV -u ENV /bin/bash --norc --noprofile -c %s\n' "'$(orden_home "$(id -un)")'"
        echo 'fi'
        printf 'if [ "${SSH_ORIGINAL_COMMAND:-}" = "ns-comprobar-confinamiento-%s" ]; then\n' "$marca"
        printf '    exec /usr/bin/env -u BASH_ENV -u ENV /bin/bash --norc --noprofile -c %s\n' "'$(orden_confinamiento)'"
        echo 'fi'
        echo 'if [ -n "${SSH_ORIGINAL_COMMAND:-}" ]; then'
        echo '    exec /bin/bash -c "$SSH_ORIGINAL_COMMAND"'
        echo 'fi'
        printf 'eval "exec %s"\n' "${FORCE_COMMAND//\"/\\\"}"
    } > "$DIR/force-command.sh"
    chmod 700 "$DIR/force-command.sh"

    cat > "$DIR/sshd_config" <<CFG
Port $PUERTO
ListenAddress 127.0.0.1
HostKey $DIR/host_ed25519
PidFile $DIR/sshd.pid
AuthorizedKeysFile $DIR/authorized_keys
PubkeyAuthentication yes
PasswordAuthentication no
KbdInteractiveAuthentication no
UsePAM no
StrictModes no
PrintMotd no
# El shell de login del usuario puede no ser bash (p. ej. fish): se fuerza un bash de login, como en producción,
# salvo en los canales exec, cuyo comando se ejecuta con bash.
ForceCommand $DIR/force-command.sh
CFG
    # La biblioteca también por SetEnv: llega a las sesiones aunque una prueba ponga su propio ForceCommand. sshd solo
    # hace caso del primer SetEnv: si las líneas extra traen uno antes de cualquier Match, va en él.
    local extra="${NATIVE_SSH_SSHD_EXTRA:-}" fusionado
    if fusionado="$(printf '%s\n' "$extra" | awk -v v="LD_PRELOAD=$biblioteca" '
        /^[[:space:]]*Match[[:space:]]/ { m = 1 }
        !h && !m && /^[[:space:]]*SetEnv[[:space:]]/ { print $0 " " v; h = 1; next }
        { print }
        END { exit h ? 0 : 3 }')"; then
        printf '%s\n' "$fusionado" >> "$DIR/sshd_config"
    else
        printf 'SetEnv LD_PRELOAD=%s\n' "$biblioteca" >> "$DIR/sshd_config"
        [[ -z "$extra" ]] || printf '%s\n' "$extra" >> "$DIR/sshd_config"
    fi

    # El servidor hace de máquina aparte: no hereda el confinamiento de CPU de quien lo arranca (las pruebas de estrés
    # limitan su proceso y su carga con taskset). Confinado con la carga, un sshd-session al que el sistema baje la
    # planificación a 'idle' (ananicy-cpp lo hace con sshd-session) no recibiría CPU mientras dure y la conexión entera
    # se detendría.
    local lanzar=("$SSHD")
    if command -v taskset >/dev/null 2>&1; then
        lanzar=(taskset -c "0-$(($(nproc --all) - 1))" "$SSHD")
    fi
    rm -f -- "$DIR/confinado"
    if [[ -z "${NATIVE_SSH_SSHD_VISTA_ANFITRION:-}" ]]; then
        local vartmp d
        vartmp="$(cd -P /var/tmp && pwd -P)"
        for d in "$DIR" "$(cd -P -- "${TMPDIR:-/tmp}" && pwd -P)" "$home_p"; do
            case "$d/" in
                "$vartmp"/*) echo "'$d' está dentro de /var/tmp ('$vartmp'): en las sesiones del sshd de pruebas, /var/tmp es un tmpfs propio y no se vería; usa otro directorio" >&2; return 1 ;;
            esac
        done
        tapados "$real" "$home_p" > "$DIR/tapados"
        preparar_confinamiento
        lanzar=(unshare --user --mount --map-current-user --keep-caps "$DIR/confinar.sh" "${lanzar[@]}")
    fi
    LD_PRELOAD="$biblioteca" "${lanzar[@]}" -f "$DIR/sshd_config" -E "$DIR/sshd.log"
    for _ in $(seq 1 50); do
        if [[ -f "$DIR/sshd.pid" ]] && (exec 3<>"/dev/tcp/127.0.0.1/$PUERTO") 2>/dev/null; then
            if ! comprobar_home_sesion "$home_p" "$marca"; then
                parar
                return 1
            fi
            if [[ -z "${NATIVE_SSH_SSHD_VISTA_ANFITRION:-}" ]] && ! comprobar_confinamiento "$marca"; then
                parar
                return 1
            fi
            echo "$PUERTO"
            return 0
        fi
        sleep 0.1
    done

    echo "sshd no arrancó; revisa $DIR/sshd.log" >&2
    cat "$DIR/sshd.log" >&2 || true
    return 1
}

case "${1:-}:${NATIVE_SSH_CUENTA_USUARIO:+cuenta}" in
    iniciar:cuenta) iniciar_cuenta ;;
    parar:cuenta) ;;
    iniciar:) iniciar ;;
    parar:) parar ;;
    *) echo "Uso: $0 iniciar|parar" >&2; exit 2 ;;
esac
