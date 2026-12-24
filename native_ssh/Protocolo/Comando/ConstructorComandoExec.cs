using System.Text;

namespace NativeSsh.Protocolo.Comando
{
    // Comando de un canal exec. Lo interpreta el shell de login del usuario, que puede no ser bash (fish, zsh, tcsh...):
    // solo se usa sintaxis común a todos (palabras simples, un literal entre comillas simples y '</dev/null'). El script
    // viaja en base64 como argumento y lo ejecuta bash, con stdin en /dev/null (nada puede quedarse esperando entrada).
    // Con el PATH del shell de login capturado por el shell PTY (en base64, '-' si aún no se conoce), para que el
    // script vea los mismos programas que ssh_exec (p. ej. rg en ~/.cargo/bin); un canal exec solo recibe el PATH por
    // defecto de sshd porque no pasa por los archivos de perfil. 'timeout' y 'bash' se buscan ya con ese PATH.
    //
    // El plazo se aplica en el propio servidor, porque cerrar el canal no mata un proceso que no escribe y no se envían
    // señales (CanalExecSshNet explica por qué):
    // - con 'timeout': TERM al vencer y KILL 2 s después (código 124, o 137 si hizo falta KILL). El de GNU manda la señal a
    //   todo el grupo del script; el de busybox (Alpine) hace exec de la orden y su vigilante solo se la manda a ese proceso,
    //   así que las subshells y los programas del script quedaban huérfanos (medido: un grep sobre una FIFO, bloqueado para
    //   siempre, con la salida de errores del canal abierta). Por eso el script corre como trabajo en su propio grupo (set -m,
    //   como sin 'timeout') y, si sale con 124, 137 o 143, el padre mata el grupo entero; el stderr del padre va a /dev/null
    //   para que no salga el aviso de bash de esa muerte (con el texto de la orden), y el script usa el descriptor 3. Eso
    //   necesita el stderr abierto y 6 descriptores libres (el 3, la tubería del grupo y la de 'jobs'); con el stderr cerrado
    //   por el perfil o un 'ulimit -n' bajo, 'timeout' se lanza directamente, como antes (sin el grupo propio);
    // - sin 'timeout': watchdog en bash. El script corre como trabajo en su propio grupo de procesos (set -m); una
    //   subshell duerme el plazo, avisa al padre (USR1), manda TERM al grupo y KILL 2 s después, y el padre sale con
    //   124. Si el script acaba antes se mata el grupo del watchdog (su 'sleep' incluido). El stderr del padre va a
    //   /dev/null para que los avisos del control de trabajos no se mezclen con el del script (que usa el descriptor 3).
    //   El PID de cada trabajo sale de 'jobs -p %+' y no de '$!': csh/tcsh expanden '!' incluso entre comillas simples.
    // Un proceso que se desligue con setsid escapa de ambos.
    //
    // Integridad (WS2): un servidor puede truncar la línea de órdenes y ejecutar el principio (medido: el sshd de Windows la
    // corta hacia los 8191 caracteres, sin avisar). Por eso el último argumento es uno de control (ArgumentoControl) que el
    // programa comprueba ANTES de nada: si no llegó entero, faltan también los de detrás del corte, y el programa sale con
    // CodigoComandoTruncado y MarcaTruncado en stderr sin decodificar ni ejecutar el script. Un corte dentro del programa
    // deja una comilla sin cerrar (error de sintaxis del shell de login) y uno en la redirección final, un archivo que no
    // existe: tampoco ejecutan nada. Si llegó entero, escribe MarcaInicioErrores en stderr y MarcaInicio en stdout antes que
    // nada del script: el adaptador (CanalExecSshNet) recorta stdout hasta su marca y SesionShell.EjecutarExecAsync quita la
    // de stderr; sin ninguna de las dos, sabe que el programa no llegó a arrancar (lo que haya respondido es del shell de
    // login: sin bash, cmd o PowerShell, o un perfil que hizo 'exit' antes) y da error, nunca el resultado como si fuera del
    // script. La entrada se redirige también dentro del programa:
    // un corte que solo pierda parte de la redirección final ya lleva todos los argumentos. La redirección sigue al final de
    // la línea: cmd y PowerShell rechazan la línea entera al analizarla (cmd por '3>&-', PowerShell por '<'), antes de
    // ejecutar nada.
    public static class ConstructorComandoExec
    {
        public const string ArgumentoControl = "ns_fin";

        // Lo que devuelve el programa si no le llegó el argumento de control (el script no se ejecutó), junto con MarcaTruncado.
        public const int CodigoComandoTruncado = 97;
        public const string MarcaTruncado = "__NS_TRUNCADO__";

        // Lo que devuelve el programa si el bash que lo ejecuta es de Git Bash, MSYS2 o Cygwin (OSTYPE cygwin o msys, o uname -s
        // MINGW*, MSYS* o CYGWIN*: OSTYPE puede venir del entorno; Windows,
        // que no se admite como destino), junto con MarcaWindows en stderr: sale antes de sus marcas y del script.
        public const int CodigoWindows = 96;
        public const string MarcaWindows = "__NS_WINDOWS__";

        // Las marcas de que el programa arrancó con todos sus argumentos: la primera línea de su stdout (MarcaInicio) y la de
        // su stderr (MarcaInicioErrores), con literales distintos. Escribe las dos porque un perfil puede cerrar o redirigir una
        // de las dos salidas sin terminar el shell de login ('exec 2>/dev/null', 'exec 2>&-', 'exec >&-' o un 'tee' con
        // '2>&1'): el programa arrancó si aparece cualquiera de las dos. Primero la de stderr: con '2>&1' las dos llegan por
        // stdout, la de stderr delante, y el recorte hasta la primera MarcaInicio (FiltroMarcaInicio) se la lleva sin mirar lo
        // que viene detrás, que ya es del script (una bajada de un archivo que empiece por la marca de stderr no pierde nada).

        // La línea de inicio de stdout lleva el nonce de la llamada ('__NS_EXEC_<nonce>'), y el programa termina su stdout con
        // la de fin ('__NS_EXEC_FIN_<nonce>:<código con 3 cifras>:<bytes que escribió el script en su stdout>' y un salto de
        // línea, o '-' en lugar de los bytes si no se pudieron contar), sin nada delante: un contenido sin salto final se lee
        // igual. Los bytes cierran lo que el nonce no puede: otro proceso que escribe en la misma salida mientras corre la orden
        // (ver Contador). La salida tiene que terminar exactamente en ella: lo que el shell de login escriba
        // después del programa (un 'trap … EXIT', un trabajo en segundo plano de ~/.bashrc) queda detrás y se ve. El
        // nonce son 32 hexadecimales en minúsculas: ningún contenido ni ruido del perfil lo trae.
        public static ReadOnlySpan<byte> PrefijoMarcaInicio => "__NS_EXEC_"u8;
        public static ReadOnlySpan<byte> PrefijoMarcaErrores => "__NS_EXEC_ERR_"u8;
        public static ReadOnlySpan<byte> PrefijoMarcaFin => "__NS_EXEC_FIN_"u8;

        // La línea de fin de stderr ('__NS_EXEC_EFIN_<nonce>'), justo antes de la de fin de stdout: lo que llegue por stderr
        // detrás también es del shell de login (un 'trap' que escribe en stderr), no un error del script.
        public static ReadOnlySpan<byte> PrefijoMarcaFinErrores => "__NS_EXEC_EFIN_"u8;

        public static string LineaFinErrores(string nonce) => $"__NS_EXEC_EFIN_{nonce}\n";

        // Si 'errores' (sin la marca de inicio) termina en la línea de fin de stderr de 'nonce': los errores de delante, y
        // si está pero no al final (null en 'delante' y true en el resultado). False si no está (un stderr cerrado o cortado
        // por su tope: no se afirma nada).
        public static bool TryQuitarFinErrores(ReadOnlyMemory<byte> errores, string nonce, out ReadOnlyMemory<byte> delante, out bool isAlgoDetras)
        {
            byte[] linea = System.Text.Encoding.ASCII.GetBytes(LineaFinErrores(nonce));
            int posicion = errores.Span.LastIndexOf(linea);
            delante = errores;
            isAlgoDetras = false;
            if (posicion < 0)
                return false;

            isAlgoDetras = posicion + linea.Length != errores.Length;
            delante = errores[..posicion];
            return true;
        }
        public const int LongitudNonce = 32;
        public const int LongitudLineaInicio = 10 + LongitudNonce + 1;
        // La línea de fin más corta (un solo dígito de bytes) y el máximo de dígitos de bytes que se aceptan (un long).
        public const int LongitudMinimaLineaFin = 14 + LongitudNonce + 1 + 3 + 1 + 1 + 1;
        private const int MaxDigitosBytes = 18;

        // Un nonce nuevo: 128 bits aleatorios en 32 hexadecimales en minúsculas.
        public static string CrearNonce()
        {
            Span<byte> bytes = stackalloc byte[LongitudNonce / 2];
            System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
            return Convert.ToHexStringLower(bytes);
        }

        // 'texto' es un nonce (32 hexadecimales en minúsculas) seguido de '\n'.
        public static bool IsLineaNonce(ReadOnlySpan<byte> texto)
        {
            if (texto.Length != LongitudNonce + 1 || texto[LongitudNonce] != (byte)'\n')
                return false;
            foreach (byte b in texto[..LongitudNonce])
                if (b is not ((>= (byte)'0' and <= (byte)'9') or (>= (byte)'a' and <= (byte)'f')))
                    return false;
            return true;
        }

        // Las líneas de inicio y de fin de una llamada, en texto (para las pruebas y los falsos).
        public static string LineaInicio(string nonce) => $"__NS_EXEC_{nonce}\n";

        public static string LineaFin(string nonce, int codigo, long bytes) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"__NS_EXEC_FIN_{nonce}:{codigo:000}:{bytes}\n");

        // Las marcas van partidas en el programa ('echo __NS_EX""EC__'): un shell de login que cite la línea en su error de
        // sintaxis (fish lo hace con una comilla sin cerrar) o la traza de un 'set -x' del perfil no las escriben enteras.
        //
        // Lo que el perfil deja al bash del programa, neutralizado antes de nada:
        // - un BASH_ENV exportado (bash lo lee en todo shell no interactivo, también con --noprofile --norc): el bash del
        //   programa arranca con --posix, que no lo lee, y vuelve al modo normal con 'set +o posix' (que quita también el
        //   POSIXLY_CORRECT que pone --posix); 'unset BASH_ENV ENV' protege al bash del script, que no lleva --posix. Quitarlo
        //   solo dentro del programa no basta: el bash que lo ejecuta ya lo ha leído al arrancar (comprobado con bash 5.3);
        // - un TMOUT exportado, que bash usa como plazo de todo 'read' (también el de los bucles que leen los nombres de find:
        //   terminaban antes y daban la lista cortada como completa) y un FUNCNEST, que limita el anidamiento de funciones
        //   (con 1, las funciones de los scripts fallaban con causas falsas): 'unset TMOUT FUNCNEST' junto a BASH_ENV y ENV;
        // - un CDPATH exportado: el 'cd' de ssh_list_dir y ssh_find a una ruta relativa entraba en el directorio de CDPATH con
        //   ese nombre, no en el del directorio de trabajo (medido con sshd real): 'unset CDPATH' junto a los anteriores;
        // - un LC_ALL con un locale que no está instalado: cada bash lo avisa por stderr ('setlocale: LC_ALL: cannot change
        //   locale', medido con bash 5.3; LANG y los LC_* sueltos no avisan), y ese aviso, detrás de la marca de stderr, hacía
        //   fallar una búsqueda sin coincidencias. Con él, la libc ya trabaja en el locale C: se pone LC_ALL=C, que es lo mismo
        //   sin el aviso;
        // - un 'set -a' con SHELLOPTS exportado, con el que todas las variables del programa (s, k, a, c0…) iban al entorno del
        //   script: '+a';
        // - un 'set -x' o 'set -v' con SHELLOPTS exportado, que el bash del programa y el del script heredan: '{ set +x +v; }
        //   2>/dev/null' los quita (sin escribir su propia traza) y el SHELLOPTS que hereda el script ya va sin ellos; también
        //   un 'set -e' exportado así ('+e'): el programa ya no hace 'exec' del script, y con él salía en cuanto el script daba
        //   un código distinto de 0 (una búsqueda sin coincidencias), sin escribir su línea de fin (visto en un
        //   ataque);
        // - un SHELLOPTS o un BASHOPTS exportados, con los que el bash del script arrancaría con las opciones del perfil ('set -k'
        //   cambia qué es un argumento: 'echo a=1 b' daba 'b'; 'shopt -s nullglob' borra un patrón sin coincidencias): 'export
        //   -n SHELLOPTS BASHOPTS' les quita la exportación (las dos son de solo lectura y no se pueden quitar con 'unset'; medido
        //   con bash 5.3: devuelve 0 y el bash del script arranca con las opciones por defecto). Es una orden interna: no cuesta un
        //   proceso, como costaría 'env -u';
        // - las funciones exportadas ('export -f head', BASH_FUNC_head%% en el entorno), que bash importa también con --posix y
        //   --noprofile --norc (medido con bash 5.3) y taparían las órdenes del programa y del script ('head', 'find',
        //   'command', 'printf'…): se quitan todas mientras el programa sigue en modo POSIX, donde 'unset' es una orden
        //   interna especial y ninguna función la tapa; primero la de 'compgen', que da sus nombres. Quitadas así, bash ya no
        //   las pasa en el entorno a sus hijos (el bash del script no las importa). 'set -f' evita que un nombre con '*' se
        //   expanda. Una función exportada con el nombre de una orden interna especial ('unset', 'set', 'exec') hace que bash
        //   --posix no arranque: sin ninguna marca, SesionShell da error.
        private const string Preambulo = "{ set +x +v +e +a; } 2>/dev/null; unset -f compgen; set -f; unset -f $(compgen -A function); set +f; set +o posix; ";

        // La redirección de la entrada, que la vía con entrada (ProgramaConEntrada) no lleva.
        private const string RedireccionEntrada = "exec </dev/null; ";

        // El recuento de los bytes que el script escribe en su stdout, que va en la línea de fin:
        // un trabajo en segundo plano de ~/.bashrc hereda la misma salida que el programa y puede escribir en ella MIENTRAS corre
        // la orden, entre las líneas de inicio y de fin; el nonce no lo distingue (comparte la tubería), el recuento sí. El
        // stdout del script va a un coproceso que lo copia a la salida del canal ('tee', a la copia {a} de esa salida) y lo cuenta
        // ('wc -c'); al terminar el script, el programa cierra su extremo de escritura, lee el número y lo pone en la línea de fin
        // ('-' si no lo obtuvo: SesionShell.ExigirFin da error). Lo que escriba otro proceso directamente en la salida del canal no
        // pasa por el contador.
        // - Cada paso se comprueba: si uno falla (con pocos descriptores, un 'ulimit -n' bajo en el
        //   perfil, una duplicación fallaba a medias y el programa esperaba el recuento para siempre), se cierran los descriptores
        //   del contador (el coproceso ve EOF y termina), no se espera nada y el recuento es '-'.
        // - Descriptores propios: {a} (la salida del canal) y {c0} (una copia del extremo de lectura del recuento: bash cierra los
        //   de COPROC y quita la variable en cuanto el coproceso termina, y sin la copia el número no se leía; medido). Se piden
        //   con {var}, que bash abre desde el 10 y sin close-on-exec (medido con bash 5.3): se cierran en la orden que lanza el
        //   script ('{a}>&- {c0}<&-', solo si el contador arrancó: con la variable vacía la redirección fallaría y la orden no se
        //   ejecutaría), así que ni el script ni 'timeout' los heredan (el vigilante que deja el 'timeout' de busybox retenía con
        //   la copia la salida del canal hasta un segundo tras cada orden; medido en Alpine), y los que herede del shell de login
        //   (el 7, el 8) le llegan igual que sin el contador. Con un límite
        //   de 10 o menos no hay descriptores desde el 10: se usa el primer libre del 4 al 9 (el 3 lo usa el watchdog). Antes de
        //   crear el coproceso se comprueba que quedan al menos 5 libres: los 4 de sus dos tuberías y uno más, porque bash no
        //   puede ni cerrar un descriptor con la tabla llena (lo intenta duplicando el 0; medido); con menos, bash devolvía
        //   COPROC[1]=0, encima de la entrada (medido con 'ulimit -n 7'). Con la copia en el 10 o más (el límite pasa de 10),
        //   se cuentan primero los libres del 0 al 9 (sin abrir nada ni lanzar procesos; lo normal es encontrar 5 ahí); si no
        //   llegan, o con la copia por debajo del 10 (el límite puede estar por debajo del 9), se cuentan con el límite
        //   ('ulimit -n', una sustitución que solo se paga en estos casos), parando en el quinto. Así también cuando la copia cae en el 10 o más
        //   con el 4 al 9 ocupados y un límite de 11 a 14 (la comprobación solo se hacía con la
        //   copia por debajo del 10, y el script corría con la entrada cerrada). El contador necesita así unos tres descriptores más que el programa sin él: por debajo, el recuento es
        //   '-' y el error nombra el límite (medido con bash 5.3 en local: cuenta desde 9; sin el contador bastaba con 6).
        // - Las sondas de si 0, 1 y 2 están abiertos son '[ -e /dev/fd/N ]', que bash resuelve con fstat sin abrir nada. Sin
        //   redirecciones de grupo ('{ …; } 2>/dev/null') en los pasos que pueden fallar por falta de descriptores (cada una gasta
        //   dos: la copia que guarda bash y /dev/null), salvo en los intentos con {var}; los avisos de los demás solo salen cuando
        //   el contador no se arranca, y entonces el resultado ya es el error del recuento.
        // - Con stdout cerrado (un perfil con 'exec >&-') no hay salida que contar ni línea de fin que llegue: no se arranca el
        //   coproceso (sus tuberías ocupaban el descriptor 1 libre y el programa se quedaba esperando) y el recuento es '-';
        //   SesionShell da el error de la salida que no llegó, como antes.
        // - Con stdin o stderr cerrados (un perfil con 'exec <&- 2>&-' en la vía con entrada) las tuberías del coproceso caían en
        //   el 0 y el 2: mientras se crea, los que estén cerrados se ocupan con /dev/null y después se vuelven a cerrar, para que el
        //   script los vea como los dejó el perfil.
        // - Con el código 124, 137 o 143 (el plazo vencido: el de GNU 'timeout', su KILL, y el TERM con que el 'timeout' de busybox
        //   mata la orden, que hace exec de ella y deja su código; medido en Alpine) no se espera el recuento: los
        //   huérfanos que deja el de busybox (no mata el grupo) retenían la tubería y con ella el programa, su
        //   shell, 'tee' y 'wc'. Se mata el coproceso ('tee'; 'wc' ve EOF) y el recuento es '-'; SesionShell pasa ese código, sin
        //   la salida, a quien lee, que da el error del plazo o de la señal.
        // - Antes de seguir se recoge el coproceso ('wait'): bash 5.3 abortó una vez al salir ('corrupted size vs. prev_size', con
        //   exit_shell en la pila del volcado) con el coproceso recién matado y aún sin recoger (visto una vez en la suite, en el
        //   caso del plazo vencido; no reproducido en 840 pasadas). Recogido antes, bash ya no tiene ningún coproceso vivo que
        //   limpiar al salir (inferido, no demostrado).
        // - El código del script no cambia (el programa sigue esperándolo él, no hay tubería) y SIGPIPE tampoco: si la salida del
        //   canal se cierra, 'tee' muere por SIGPIPE y el script recibe SIGPIPE al escribir en su tubería, como antes al escribir
        //   en la del canal (141; medido). El coproceso arranca con SIGPIPE por defecto: el 'trap "" PIPE' va después.
        // - Un proceso que el script deje vivo con su stdout abierto retiene a 'tee' y la lectura del número hasta que muera, igual
        //   que antes retenía el canal (sshd no lo cierra mientras quede alguien con la salida abierta), salvo al vencer el plazo.
        // - Coste medido de extremo a extremo con el AOT: +0,5 ms por lectura pequeña (+5,7 % en un
        //   contenedor Debian), +0,7 ms en una de 1 MiB (+1,7 %), +0,1 ms en una búsqueda en un árbol de 30 000 archivos y +2,6 % en
        //   una bajada de 64 MiB. Un 'dd' en lugar de 'tee' y 'wc' costaba unas décimas menos, pero su recuento sale de un texto
        //   que POSIX no fija (solo las líneas de registros) y que busybox puede compilar sin él; el de 'wc -c' sí lo fija.
        // El '!' no aparece (csh y tcsh lo expanden incluso entre comillas simples): '[^0-9]'.
        // - La sustitución de procesos del coproceso ('>(…)') va dentro de un 'eval': bash analiza la línea entera del programa
        //   antes de ejecutar nada, también el 'set +o posix' del principio, y hasta bash 5.0 el analizador en modo POSIX no
        //   admite '>(…)': con el '>(…)' a la vista, 'bash --posix -c' daba «syntax error near unexpected token '('» y no
        //   ejecutaba nada (medido con bash 4.2.46, 4.4.20 y 5.0.17; desde la 5.1 sí lo admite). Dentro del 'eval' se analiza al
        //   ejecutarlo, ya sin el modo POSIX. Un salto de línea tras 'set +o posix' no sirve: el programa va entre comillas
        //   simples en la línea del shell de login, y csh y tcsh no admiten un salto de línea dentro de ellas. El texto del 'eval'
        //   va entre comillas dobles: '$a' ya es un número cuando se expande, y lo demás llega tal cual.
        private const string Contador =
            "k=; a=; c0=; cp=; z=; e=; if [ -e /dev/fd/1 ]; then " +
            "{ exec {a}>&1; } 2>/dev/null || { a=; for f in 4 5 6 7 8 9; do [ -e /dev/fd/$f ] || { a=$f; break; }; done; [ -z \"$a\" ] || eval \"exec $a>&1\" || a=; }; " +
            "if [ -n \"$a\" ]; then f=0; r=0; [ \"$a\" -lt 10 ] || while [ \"$f\" -lt 10 ] && [ \"$r\" -lt 5 ]; do [ -e /dev/fd/$f ] || r=$((r+1)); f=$((f+1)); done; " +
            "if [ \"$r\" -lt 5 ]; then l=$(ulimit -n); case $l in unlimited) l=1048576;; esac; while [ \"$f\" -lt \"$l\" ] && [ \"$r\" -lt 5 ]; do [ -e /dev/fd/$f ] || r=$((r+1)); f=$((f+1)); done; " +
            "[ \"$r\" -ge 5 ] || { exec {a}>&-; a=; }; fi; fi; " +
            "if [ -n \"$a\" ]; then [ -e /dev/fd/0 ] || { z=1; exec </dev/null; }; [ -e /dev/fd/2 ] || { e=1; exec 2>/dev/null; }; " +
            "eval \"coproc { exec 2>/dev/null; exec tee >(exec wc -c {a}>&-) >&$a {a}>&-; }\"; cp=${COPROC_PID-}; o0=${COPROC[0]-}; o1=${COPROC[1]-}; " +
            "if [ -n \"$o0\" ] && [ -n \"$o1\" ] && [ \"$o0\" -gt 2 ] && [ \"$o1\" -gt 2 ]; then " +
            "{ exec {c0}<&$o0; } 2>/dev/null || { c0=; for f in 4 5 6 7 8 9; do [ -e /dev/fd/$f ] || { c0=$f; break; }; done; [ -z \"$c0\" ] || eval \"exec $c0<&$o0\" || c0=; }; " +
            "[ -n \"$c0\" ] && exec >&$o1 && k=1; fi; [ -z \"$o0\" ] || [ \"$o0\" -le 2 ] || exec {o0}<&-; [ -z \"$o1\" ] || [ \"$o1\" -le 2 ] || exec {o1}>&-; " +
            "[ -n \"$k\" ] || [ -z \"$c0\" ] || exec {c0}<&-; " +
            "[ -z \"$z\" ] || exec <&-; [ -z \"$e\" ] || exec 2>&-; [ -n \"$k\" ] || exec {a}>&-; fi; fi; ";

        private const string LecturaContador =
            "n=-; if [ -n \"$k\" ]; then exec >&$a {a}>&-; case $rc in 124|137|143) [ -z \"$cp\" ] || kill $cp 2>/dev/null ;; *) read -r n <&$c0 || n=- ;; esac; exec {c0}<&-; [ -z \"$cp\" ] || wait $cp 2>/dev/null; fi; " +
            "case $n in \"\"|*[^0-9]*) n=-;; esac; ";

        // 'trap "" PIPE' va justo antes de las líneas de fin, después del script (sus hijos no heredan la señal ignorada): con
        // un perfil 'exec 2> >(head -c 20 >&2)' la tubería de stderr está cerrada, y la línea de fin de stderr mataba al
        // programa por SIGPIPE (141) antes de la de stdout.
        private const string Cuerpo =
            "[ \"$5\" = " + ArgumentoControl + " ] || { echo __NS_TRUN\"\"CADO__ >&2; exit 97; }; case ${OSTYPE-}:$(command uname -s 2>/dev/null) in msys*|cygwin*|*:MINGW*|*:MSYS*|*:CYGWIN*) echo __NS_WIN\"\"DOWS__ >&2; exit 96;; esac; unset BASH_ENV ENV TMOUT FUNCNEST CDPATH; export -n SHELLOPTS BASHOPTS; " +
            "[ -z \"${LC_ALL-}\" ] || [ -z \"$( { LC_ALL=$LC_ALL; } 2>&1 )\" ] || LC_ALL=C; " +
            "echo __NS_EX\"\"EC_ERR_\"$4\" >&2; echo __NS_EX\"\"EC_\"$4\" 2>/dev/null; " +
            "s=$(printf %s \"$1\" | base64 -d) || exit 125; " +
            "[ \"$3\" = - ] || PATH=$(printf %s \"$3\" | base64 -d) || exit 125; export PATH; " +
            Contador +
            "if " + DeteccionesServidor.CondicionTimeout + "; then g=; if [ -e /dev/fd/2 ]; then f=3; r=0; l=$(ulimit -n); case $l in unlimited) l=1048576;; esac; " +
            "while [ \"$f\" -lt \"$l\" ] && [ \"$r\" -lt 6 ]; do [ -e /dev/fd/$f ] || r=$((r+1)); f=$((f+1)); done; [ \"$r\" -lt 6 ] || g=1; fi; " +
            "if [ -n \"$g\" ]; then exec 3>&2 2>/dev/null; set -m; " +
            "if [ -n \"$k\" ]; then timeout -k 2 \"$2\" bash --noprofile --norc -c \"$s\" 2>&3 3>&- {a}>&- {c0}<&- & else timeout -k 2 \"$2\" bash --noprofile --norc -c \"$s\" 2>&3 3>&- & fi; p=$(jobs -p %+); " +
            "while :; do wait $p; rc=$?; kill -0 $p || break; done; case $rc in 124|137|143) kill -KILL -- -$p ;; esac; set +m; exec 2>&3 3>&-; " +
            "elif [ -n \"$k\" ]; then timeout -k 2 \"$2\" bash --noprofile --norc -c \"$s\" {a}>&- {c0}<&-; rc=$?; else timeout -k 2 \"$2\" bash --noprofile --norc -c \"$s\"; rc=$?; fi; else " +
            "exec 3>&2 2>/dev/null; vencido=0; trap \"vencido=1\" USR1; set -m; " +
            "if [ -n \"$k\" ]; then bash --noprofile --norc -c \"$s\" 2>&3 3>&- {a}>&- {c0}<&- & else bash --noprofile --norc -c \"$s\" 2>&3 3>&- & fi; p=$(jobs -p %+); " +
            "( sleep \"$2\" || exit; kill -USR1 $$; kill -TERM -- -$p; sleep 2; kill -KILL -- -$p ) 3>&- & w=$(jobs -p %+); " +
            "while :; do wait $p; rc=$?; kill -0 $p || break; done; " +
            "kill -KILL -- -$w; [ $vencido = 1 ] && rc=124; exec 2>&3 3>&-; fi; " +
            LecturaContador +
            "trap \"\" PIPE; echo __NS_EX\"\"EC_EFIN_\"$4\" >&2; " +
            "c=00$rc; c=${c#\"${c%???}\"}; echo __NS_EX\"\"EC_FIN_\"$4\":$c:$n 2>/dev/null; exit $rc";

        private const string Programa = Preambulo + RedireccionEntrada + Cuerpo;

        // Con isConEntrada (la vía de reserva de ssh_upload_file, que manda los bytes del archivo por la entrada del canal),
        // la entrada estándar se deja conectada al canal en lugar de a /dev/null: sin la redirección del principio del
        // programa ni la del final de la línea. El argumento de control sigue protegiendo de un truncado (el programa sale
        // antes de leer nada).
        private const string ProgramaConEntrada = Preambulo + Cuerpo;

        public static string Construir(string script, string? directorioTrabajo, TimeSpan timeout, string? pathLogin = null, bool isConEntrada = false) =>
            Construir(script, directorioTrabajo, timeout, CrearNonce(), pathLogin, isConEntrada);

        // Lo que sale el script si el directorio de trabajo es obligatorio (isDirectorioExigido) y no se puede entrar en él: el
        // código y una sola línea en su stdout con la causa. No hace falta nonce: el script sale antes de leer nada, así que una
        // marca falsificada solo da un error (fallo cerrado).
        public const int CodigoSinDirectorio = 95;
        private const string MarcaSinDirectorioInexistente = "__NS_SINCWD_NOEXISTE__\n";
        private const string MarcaSinDirectorioSinPaso = "__NS_SINCWD_SINPASO__\n";

        // Si el script salió por eso: true si el directorio ya no existe, false si existe pero no se puede atravesar; null si no.
        public static bool? LeerSinDirectorio(int? codigo, ReadOnlySpan<byte> salida) =>
            codigo != CodigoSinDirectorio ? null
                : salida.SequenceEqual(Encoding.ASCII.GetBytes(MarcaSinDirectorioInexistente)) ? true
                : salida.SequenceEqual(Encoding.ASCII.GetBytes(MarcaSinDirectorioSinPaso)) ? false
                : null;

        // Con el nonce de la llamada: va delante del argumento de control, que sigue siendo el último (WS2).
        // isDirectorioExigido (el script usa una ruta relativa): con un directorio en el que no se puede entrar, el script no se
        // ejecuta (CodigoSinDirectorio y su marca). El directorio lo decide siempre native_ssh y llega absoluto (el fijado con
        // ssh_set_cwd o, sin él, el de partida de la conexión: SesionShell.HomeDeLaConexion); el canal nunca lo deduce de su
        // $HOME ni de dónde lo deje el perfil (un ~/.bashrc lo lee bash también en estos canales). Sin él (rutas absolutas,
        // borrados), el canal va a ese directorio si lo hay, o a '/': nada de lo que corre ahí depende de dónde esté.
        public static string Construir(string script, string? directorioTrabajo, TimeSpan timeout, string nonce, string? pathLogin, bool isConEntrada, bool isDirectorioExigido = false)
        {
            if (isDirectorioExigido && string.IsNullOrEmpty(directorioTrabajo))
                throw new ArgumentException("Un script que depende del directorio necesita el directorio absoluto en que correr.", nameof(directorioTrabajo));

            StringBuilder completo = new(script.Length + 128);
            // Sin directorio se vacía: lo que traiga el entorno no decide adónde van las rutas relativas (EscribirCapturaPath).
            _ = string.IsNullOrEmpty(directorioTrabajo)
                ? completo.Append("export __NS_CWD=\n")
                : completo.Append("export __NS_CWD='").Append(directorioTrabajo.Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n");
            _ = isDirectorioExigido
                ? completo.Append("command cd -- \"$__NS_CWD\" 2>/dev/null || { if command [ -e \"$__NS_CWD\" ]; then command printf '%s\\n' '").Append(MarcaSinDirectorioSinPaso.AsSpan(0, MarcaSinDirectorioSinPaso.Length - 1)).Append("'; else command printf '%s\\n' '").Append(MarcaSinDirectorioInexistente.AsSpan(0, MarcaSinDirectorioInexistente.Length - 1)).Append("'; fi; exit ").Append(CodigoSinDirectorio.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("; }\n")
                : string.IsNullOrEmpty(directorioTrabajo)
                ? completo.Append("command cd / 2>/dev/null\n")
                : completo.Append("command cd -- \"$__NS_CWD\" 2>/dev/null || command cd / 2>/dev/null\n");
            _ = completo.Append(script);

            string base64 = Base64SinIgual(completo.ToString());
            long segundos = Math.Max(1, (long)Math.Ceiling(timeout.TotalSeconds));
            string path = string.IsNullOrEmpty(pathLogin) ? "-" : Base64SinIgual(pathLogin);
            return isConEntrada
                ? $"bash --posix --noprofile --norc -c '{ProgramaConEntrada}' ns {base64} {segundos} {path} {nonce} {ArgumentoControl}"
                : $"bash --posix --noprofile --norc -c '{Programa}' ns {base64} {segundos} {path} {nonce} {ArgumentoControl} </dev/null";
        }

        // El base64 de 'texto' sin el relleno '=': un shell de login con 'set -k' (un SHELLOPTS exportado por el perfil) toma un
        // argumento como 'abc=' por una asignación, lo saca de la lista y el programa veía los demás corridos (código 97, «el
        // servidor truncó el comando», falso). Se completan los bytes hasta un múltiplo de 3 con
        // saltos de línea, que el programa no ve: la sustitución de órdenes que los decodifica ('$(… | base64 -d)') quita los del
        // final.
        private static string Base64SinIgual(string texto)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(texto);
            int relleno = (3 - (bytes.Length % 3)) % 3;
            byte[] completos = new byte[bytes.Length + relleno];
            bytes.CopyTo(completos, 0);
            completos.AsSpan(bytes.Length).Fill((byte)'\n');
            return Convert.ToBase64String(completos);
        }

        private static ReadOnlySpan<byte> LineaMarcaTruncado => "__NS_TRUNCADO__\n"u8;

        // La línea de la marca de stderr de una llamada, en texto (para las pruebas y los falsos).
        public static string LineaErrores(string nonce) => $"__NS_EXEC_ERR_{nonce}\n";

        // La marca de stderr de 'nonce' (sin el salto de línea) en 'buscado' (14 + 32 bytes).
        private static ReadOnlySpan<byte> MarcaErrores(string nonce, Span<byte> buscado)
        {
            PrefijoMarcaErrores.CopyTo(buscado);
            _ = System.Text.Encoding.ASCII.GetBytes(nonce, buscado[PrefijoMarcaErrores.Length..]);
            return buscado[..(PrefijoMarcaErrores.Length + LongitudNonce)];
        }

        // Los errores de detrás de la línea de la marca de stderr de la llamada (la primera vez que aparece), sin copiarlos;
        // false si no está. Lo de delante es del shell de login (lo que escribiera el perfil, la traza de un 'set -x' o '-v'
        // suyo) y se descarta: conservarlo hacía fallar, por ejemplo, una búsqueda sin coincidencias con el aviso del perfil
        // como error. Lleva el nonce de la llamada: ningún contenido ni ruido del perfil la imita, así que su aparición en
        // stdout es siempre la de un perfil que mezcla los errores con la salida.
        public static bool TryQuitarMarcaInicio(ReadOnlyMemory<byte> errores, string nonce, out ReadOnlyMemory<byte> sinMarca)
        {
            Span<byte> buscado = stackalloc byte[PrefijoMarcaErrores.Length + LongitudNonce + 1];
            _ = MarcaErrores(nonce, buscado);
            buscado[^1] = (byte)'\n';
            int inicio = errores.Span.IndexOf(buscado);
            if (inicio < 0)
            {
                sinMarca = errores;
                return false;
            }

            sinMarca = errores[(inicio + buscado.Length)..];
            return true;
        }

        // La marca de stderr de la llamada está en stdout, en cualquier posición (sin exigir su salto de línea), llegue o no
        // también por stderr: un perfil que repite stderr en stdout (un 'exec 2> >(tee …)' o un 'tee /dev/stderr' que la manda a
        // las dos) mezcla los errores del programa con su salida. Con el nonce, un contenido que contenga el literal fijo no da
        // este error (antes lo daba con un perfil con 'exec 2>/dev/null').
        public static bool IsMarcaErroresEnSalida(ReadOnlySpan<byte> salida, string nonce)
        {
            Span<byte> buscado = stackalloc byte[PrefijoMarcaErrores.Length + LongitudNonce];
            return salida.IndexOf(MarcaErrores(nonce, buscado)) >= 0;
        }

        // La marca de inicio de stdout con 'nonce' (sin exigir su salto de línea) en 'texto': fuera de stdout, el perfil cruzó las
        // salidas.
        public static bool ContieneInicio(ReadOnlySpan<byte> texto, string nonce)
        {
            Span<byte> buscado = stackalloc byte[10 + LongitudNonce];
            PrefijoMarcaInicio.CopyTo(buscado);
            _ = System.Text.Encoding.ASCII.GetBytes(nonce, buscado[10..]);
            return texto.IndexOf(buscado) >= 0;
        }

        // Dónde empieza la última línea de fin con 'nonce' en 'salida' (-1 si no está): nada del contenido puede traer el nonce,
        // así que lo de delante es del script y lo de detrás (si hay algo más que la línea) lo escribió otro.
        public static int BuscarFin(ReadOnlySpan<byte> salida, string nonce)
        {
            Span<byte> buscado = stackalloc byte[14 + LongitudNonce];
            PrefijoMarcaFin.CopyTo(buscado);
            _ = System.Text.Encoding.ASCII.GetBytes(nonce, buscado[14..]);
            return salida.LastIndexOf(buscado);
        }

        public enum EstadoFinEnum
        {
            Bien,
            Ausente,
            NoAlFinal,
            SinRecuento
        }

        // Si 'fin' (Fin de ResultadoCanalExec) es exactamente la línea de fin de 'nonce', con su código y los bytes que escribió el
        // script en su stdout (SinRecuento: la línea está entera y al final, pero el programa no pudo contarlos).
        public static EstadoFinEnum ComprobarFin(ReadOnlySpan<byte> fin, string nonce, out int codigo, out long bytes)
        {
            codigo = 0;
            bytes = 0;
            const int InicioCodigo = 14 + LongitudNonce + 1;
            // Sin ella, o cortada (el canal se cerró antes de que llegara entera, sin su salto de línea): no terminó de dar su salida.
            if (BuscarFin(fin, nonce) != 0)
                return EstadoFinEnum.Ausente;
            int salto = fin.IndexOf((byte)'\n');
            if (salto < 0)
                return EstadoFinEnum.Ausente;
            if (salto != fin.Length - 1 || fin.Length < LongitudMinimaLineaFin || fin[InicioCodigo - 1] != (byte)':' || fin[InicioCodigo + 3] != (byte)':')
                return EstadoFinEnum.NoAlFinal;
            for (int i = InicioCodigo; i < InicioCodigo + 3; i++)
            {
                if (fin[i] is < (byte)'0' or > (byte)'9')
                    return EstadoFinEnum.NoAlFinal;
                codigo = (codigo * 10) + (fin[i] - '0');
            }

            ReadOnlySpan<byte> numero = fin[(InicioCodigo + 4)..^1];
            if (numero is [(byte)'-'])
                return EstadoFinEnum.SinRecuento;
            if (numero.IsEmpty || numero.Length > MaxDigitosBytes)
                return EstadoFinEnum.NoAlFinal;
            foreach (byte b in numero)
            {
                if (b is < (byte)'0' or > (byte)'9')
                    return EstadoFinEnum.NoAlFinal;
                bytes = (bytes * 10) + (b - '0');
            }

            return EstadoFinEnum.Bien;
        }

        // Cuántos bytes del final de 'texto' son un trozo de 'linea' (su principio, sin llegar entera): lo que deja un perfil que
        // corta la salida ('exec 2> >(head -c N >&2)') en mitad de una línea del programa; 0 si no hay. Un trozo de más de
        // 'longitudPrefijo' bytes lleva al menos un carácter del nonce de la llamada y vale en cualquier posición; uno más corto
        // (solo el principio del literal, p. ej. '_' o '__NS') solo al principio de una línea, para no tomar por marca el final de
        // un error que termine en '_'.
        public static int LongitudTrozoFinal(ReadOnlySpan<byte> texto, ReadOnlySpan<byte> linea, int longitudPrefijo)
        {
            for (int k = Math.Min(texto.Length, linea.Length - 1); k >= 1; k--)
            {
                if (!texto.EndsWith(linea[..k]))
                    continue;
                if (k > longitudPrefijo || texto.Length == k || texto[^(k + 1)] == (byte)'\n')
                    return k;
            }

            return 0;
        }

        // El bash del programa es de Git Bash, MSYS2 o Cygwin (CodigoWindows): no se ejecutó nada.
        public static bool IsWindows(int? codigoSalida, ReadOnlySpan<byte> salida, ReadOnlySpan<byte> errores) =>
            codigoSalida == CodigoWindows && salida.IsEmpty && errores.IndexOf("__NS_WINDOWS__\n"u8) >= 0;

        // El programa no recibió todos sus argumentos: el servidor truncó la línea de órdenes y no se ejecutó nada.
        public static bool IsTruncado(int? codigoSalida, ReadOnlySpan<byte> salida, ReadOnlySpan<byte> errores) =>
            codigoSalida == CodigoComandoTruncado && salida.IsEmpty && errores.IndexOf(LineaMarcaTruncado) >= 0;
    }
}
