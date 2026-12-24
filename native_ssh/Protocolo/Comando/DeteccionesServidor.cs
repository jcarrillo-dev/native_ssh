namespace NativeSsh.Protocolo.Comando
{
    // Las comprobaciones con las que los scripts de las herramientas eligen motor o vía en el servidor, en un solo sitio:
    // las usan los scripts de las herramientas (ssh_search, ssh_find, el programa de los canales exec) y el sondeo de
    // ssh_info, que así dice lo que elegirán sin una tabla aparte que pueda divergir. Cada una es una condición de bash
    // (código 0 = sí) que no escribe nada.
    public static class DeteccionesServidor
    {
        // ssh_search: rg instalado (motor preferido).
        public const string CondicionRg = "command -v rg >/dev/null 2>&1";

        // ssh_search: el grep de GNU (admite -I, -Z y las exclusiones); si no, el recorrido con find y grep -E (busybox). Con una
        // línea de prueba: busybox no compila el patrón sin datos que leer. El printf, con su salida de errores fuera: un grep
        // que sale sin leer (busybox rechaza las opciones antes) deja la tubería sin lector, y con SIGPIPE ignorado (lo hereda
        // todo lo que lanza un perfil con «trap '' PIPE») printf no muere sino que avisa de la tubería rota, en el idioma del
        // servidor, y ese aviso llegaba a la salida de errores de la búsqueda.
        public const string CondicionGrepGnu = """printf 'x\n' 2>/dev/null | grep -qIZ --exclude-dir=x --exclude=x --include=x -E x 2>/dev/null""";

        // ssh_search: ese grep admite PCRE (-P); si no, ERE (-E). El printf, como en CondicionGrepGnu.
        public const string CondicionGrepPcre = """printf '1\n' 2>/dev/null | grep -qP '\d' 2>/dev/null""";

        // ssh_find con tamaño: el -printf de GNU find; si no (busybox), un 'stat' por resultado.
        public const string CondicionFindPrintf = "find . -maxdepth 0 -printf '' >/dev/null 2>&1";

        // Canales exec: 'timeout' en el servidor (GNU o busybox); si no, el vigilante en bash del programa.
        public const string CondicionTimeout = "command -v timeout >/dev/null 2>&1";

        // ssh_stat: tamaño, permisos, fecha, dueño y grupo con 'stat -c' (GNU o busybox) y, si falla, con 'stat -f' (BSD); sin
        // ninguno de los dos, ssh_stat da error. Van delante de la ruta. Dueño y grupo van al final, cada uno seguido de ':', el
        // único carácter (con el salto de línea) que passwd y group no admiten en un nombre: con '|' detrás, un nombre que lo
        // llevaba corría el grupo (HerramientasSsh.InterpretarMetadatos).
        public const string StatC = "LC_ALL=C stat -c '%s|%a|%y|%U:%G:' --";
        public const string StatF = "LC_ALL=C stat -f '%z|%Lp|%Sm|%Su:%Sg:' --";

        public const string CondicionStatC = StatC + " / >/dev/null 2>&1";
        public const string CondicionStatF = StatF + " / >/dev/null 2>&1";

        // ssh_logs (fuente systemd): systemd es el gestor del sistema (la comprobación de sd_booted) y las órdenes que usa.
        public const string CondicionSystemd = "[ -d /run/systemd/system ]";
        public const string CondicionJournalctl = "command -v journalctl >/dev/null 2>&1";
        public const string CondicionSystemctl = "command -v systemctl >/dev/null 2>&1";

        // ssh_logs: qué parte del journal del sistema puede leer el usuario, deducido de sus grupos (sin sondear journalctl):
        // root o el grupo systemd-journal, todo; adm o wheel, todo en las distribuciones que les dan acceso (Debian da adm;
        // Arch y Fedora, wheel y adm por ACL); si no, solo sus propias entradas. Imprime root, systemd-journal, adm, wheel o
        // propio.
        public const string AccesoJournal = """case "$(id -u 2>/dev/null)" in 0) printf root ;; *) g=" $(id -Gn 2>/dev/null) "; case $g in *" systemd-journal "*) printf systemd-journal ;; *" adm "*) printf adm ;; *" wheel "*) printf wheel ;; *) printf propio ;; esac ;; esac""";

        // ssh_logs (fuente pm2): el directorio de pm2 (PM2_HOME o ~/.pm2), como lo calcula pm2. HOME es el directorio de partida
        // de la conexión que pone native_ssh (HerramientasSsh.PrefijoHome); sin él (y sin PM2_HOME), vacío: no se sabe.
        public const string DirectorioPm2 = "${PM2_HOME:-${HOME:+$HOME/.pm2}}";

        // ssh_logs y ssh_search: lo que dicen los grep de las marcas de docker, los de los filtros y los de la búsqueda no depende
        // del entorno: en un grep anterior a 3.6, GREP_OPTIONS sigue añadiendo opciones que pueden cambiar el código de salida o
        // las líneas que salen. El sondeo de ssh_info la anula igual que el script de ssh_search: los dos eligen el mismo motor.
        public const string SinOpcionesGrep = "unset GREP_OPTIONS";

        // ssh_logs (fuentes docker y podman): el programa en el PATH.
        public const string CondicionDocker = "command -v docker >/dev/null 2>&1";
        public const string CondicionPodman = "command -v podman >/dev/null 2>&1";

        // ssh_logs (docker): el socket del demonio en $sock (DOCKER_HOST si es unix://; vacío si DOCKER_HOST no es un socket
        // local; si no, el de por defecto) y si el usuario puede usarlo, por sus permisos (test -r y -w, que no escriben nada):
        // AccesoSocketDocker imprime 'si', 'no', 'sin_socket' o 'remoto' (no se comprueba).
        public const string SocketDocker = "sock=/var/run/docker.sock; case ${DOCKER_HOST-} in '') ;; unix://*) sock=${DOCKER_HOST#unix://} ;; *) sock= ;; esac";
        // ssh_logs (docker en solo lectura): qué es el docker del PATH, en $dr (su ruta real) y $dt: 'podman' (la ruta real
        // nombra a podman: un enlace a podman), 'binario' (un ELF), 'script' (cualquier otra cosa: p. ej. el script de
        // podman-docker, que hace exec podman) o 'desconocido' (no se pudo leer); y la ruta real del socket en $sr. Solo lee
        // (readlink, los 4 primeros bytes con head y od).
        public const string TipoDocker = """de=$(command -v docker 2>/dev/null); dr=; dt=; if [ -n "$de" ]; then dr=$(readlink -f -- "$de" 2>/dev/null); m=$(head -c 4 -- "${dr:-$de}" 2>/dev/null | od -An -tx1 2>/dev/null | tr -d ' \n'); case ${dr:-$de} in *podman*) dt=podman ;; *) case $m in 7f454c46) dt=binario ;; '') dt=desconocido ;; *) dt=script ;; esac ;; esac; fi; sr=; if [ -n "$sock" ] && [ -e "$sock" ]; then sr=$(readlink -f -- "$sock" 2>/dev/null); fi""";

        // ssh_logs (docker en solo lectura): si el binario de TipoDocker es el cliente de docker y
        // no podman, por las rutas de módulo de Go que lleva dentro (las mismas en un binario sin símbolos): $dkm, la del cliente
        // de docker (github.com/docker/cli); $dkp, la de podman (containers/podman), 'si', 'no' o 'error' (grep no pudo leerlo);
        // y $dke, si es el mismo archivo que el podman del PATH (-ef: un enlace duro). Va detrás de TipoDocker. Coste medido con
        // los binarios en caché: unos 10 ms por grep con GNU grep y unos 2,3 s con el de busybox, en un binario de 40-45 MB. Por
        // eso, si el script trae lo guardado de ese binario ($ckr, $cki, $ckm y $ckp, de MarcasDockerGuardadas: las asigna siempre
        // el propio script antes de esto, con HerramientasSsh.PrefijoMarcasDocker, vacías si no hay, porque un perfil puede
        // exportarlas) y su ruta real y su identidad de ahora ($dki: dispositivo, inodo, tamaño, mtime y ctime) son esas, no vuelve a leerlo;
        // sin identidad (sin un stat que sirva) o con otra, lee el binario. Solo se ahorran los grep: el resto lo comprueba el
        // script cada vez. TZ=UTC: la misma identidad aunque el perfil cambie la zona entre dos canales. $dkg, la identidad que
        // se puede guardar: la de antes de los grep si después sigue siendo la misma (si no, no se sabe qué archivo leyeron).
        public const string MarcasDocker = """dkm=; dkp=; dke=; dki=; dkg=; if [ "$dt" = binario ] && [ -n "$dr" ]; then dki=$(TZ=UTC stat -L -c '%d:%i:%s:%y:%z' -- "$dr" 2>/dev/null) || dki=; case $dki in *[!0-9:.+\ -]*) dki= ;; esac; if [ -n "$dki" ] && [ "$dr" = "$ckr" ] && [ "$dki" = "$cki" ]; then dkm=$ckm; dkp=$ckp; dkg=$dki; else grep -q -a -F -e github.com/docker/cli -- "$dr" 2>/dev/null; case $? in 0) dkm=si ;; 1) dkm=no ;; *) dkm=error ;; esac; grep -q -a -F -e containers/podman -- "$dr" 2>/dev/null; case $? in 0) dkp=si ;; 1) dkp=no ;; *) dkp=error ;; esac; if [ -n "$dki" ] && [ "$(TZ=UTC stat -L -c '%d:%i:%s:%y:%z' -- "$dr" 2>/dev/null)" = "$dki" ]; then dkg=$dki; fi; fi; pp=$(command -v podman 2>/dev/null); if [ -n "$pp" ] && [ "$dr" -ef "$pp" ]; then dke=si; else dke=no; fi; fi""";

        // ssh_logs (docker en solo lectura): el contexto de docker en $dkc: 'defecto' (ni
        // DOCKER_CONTEXT ni un currentContext distinto de vacío o 'default' en ${DOCKER_CONFIG:-~/.docker}/config.json), 'otro' o
        // 'desconocido' (config.json existe y no se puede leer). Solo se mira el veredicto: nada de config.json sale del script.
        // Sin DOCKER_CONFIG ni directorio de partida (HOME sin definir: HerramientasSsh.PrefijoHome), 'desconocido'.
        public const string ContextoDocker = """dkc=defecto; if [ -n "${DOCKER_CONTEXT-}" ] && [ "$DOCKER_CONTEXT" != default ]; then dkc=otro; else dcf=${DOCKER_CONFIG:-${HOME:+$HOME/.docker}}; if [ -z "$dcf" ]; then dkc=desconocido; else cf=$dcf/config.json; if [ -e "$cf" ]; then if [ -r "$cf" ]; then case $(tr -d ' \t\r\n' < "$cf" 2>/dev/null) in *'"currentContext":""'*|*'"currentContext":"default"'*) ;; *'"currentContext"'*) dkc=otro ;; esac; else dkc=desconocido; fi; fi; fi; fi""";

        // docker es seguro en solo lectura (código 0) si es un binario con la marca del cliente de docker y sin la de podman, que
        // no es el podman del PATH, con el socket usable ($da, el resultado de AccesoSocketDocker) y cuya ruta real no es la de
        // podman, sin un contexto de docker que no sea el de por defecto. Va detrás de SocketDocker, TipoDocker, MarcasDocker y
        // ContextoDocker.
        public const string CondicionDockerNoPodman = """[ "$dt" = binario ] && [ "$dkm" = si ] && [ "$dkp" = no ] && [ "$dke" = no ] && [ "$dkc" = defecto ] && [ "$da" = si ] && case $sr in *podman*|'') false ;; *) true ;; esac""";

        public const string AccesoSocketDocker = """if [ -z "$sock" ]; then printf remoto; elif [ ! -S "$sock" ]; then printf sin_socket; elif [ -r "$sock" ] && [ -w "$sock" ]; then printf si; else printf no; fi""";
    }
}
