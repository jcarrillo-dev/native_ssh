using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace NativeSsh.Protocolo.Comando
{
    public static partial class ConstructorComando
    {
        private static ReadOnlySpan<byte> VariableTestigoUtf8 => "__NS_TESTIGO"u8;

        // Línea centinela: '#' y 32 hexadecimales (LongitudLineaCentinela bytes): la primera de todo envío tras la apertura.
        public const int LongitudLineaCentinela = 1 + MarcadorFin.LongitudId;

        // Cabecera de la identidad cuando el bash de la sesión es de Git Bash, MSYS2 o Cygwin (OSTYPE cygwin o msys, o uname -s
        // MINGW*, MSYS* o CYGWIN*: OSTYPE puede venir del entorno; Windows,
        // que no se admite como destino): EscribirCapturaPath la pone en lugar de la normal, que entonces falta.
        public const string MarcaIdentidadWindows = "__NSIWINDOWS_";


        // Un nombre de usuario que puede ir tal cual tras '~' para que bash lo busque en passwd: letras, cifras, '.', '_', '@' y
        // '-', empezando por una letra o '_' ('~-' y '~+' son OLDPWD y PWD, y '~1' una entrada de la pila de directorios). Con
        // cualquier otro carácter haría falta citarlo, y citado bash no lo expande.
        internal static bool IsUsuarioParaTilde([NotNullWhen(true)] string? usuario)
        {
            if (string.IsNullOrEmpty(usuario) || !(char.IsAsciiLetter(usuario[0]) || usuario[0] == '_'))
                return false;

            foreach (char caracter in usuario)
                if (!(char.IsAsciiLetterOrDigit(caracter) || caracter is '.' or '_' or '@' or '-'))
                    return false;

            return true;
        }

        private static void EscribirAscii(string texto, IBufferWriter<byte> escritor)
        {
            Span<byte> destino = escritor.GetSpan(texto.Length);
            int escritos = Encoding.ASCII.GetBytes(texto, destino);
            escritor.Advance(escritos);
        }

        // Sin centinela delante: la primera línea la lee el shell de login, que puede no ser bash (en zsh o csh interactivos
        // '#' no empieza un comentario), y antes no hay ninguna cola esperándolo.
        // El salto de línea delante: zsh sin archivos de arranque abre su asistente para usuarios nuevos (zsh-newuser-install),
        // que espera una tecla y se come el primer carácter que llega; sin él, 'exec bash …' quedaba en 'xec bash …' y la
        // inicialización agotaba su plazo. Para cualquier otro shell es una línea vacía (un 'read' del perfil la leería vacía).
        // La línea 'unset HISTFILE savehist' va delante para que el shell de login no guarde nada en su historial al ejecutar
        // 'exec' (bash anexaba a ~/.bash_history, creándolo y cambiando la fecha de $HOME, aunque el destino fuera de solo
        // lectura; zsh y tcsh, igual con sus archivos). Va en su propia línea: dash aborta el resto de la línea si la variable es
        // de solo lectura, y el 'exec' no debe depender de eso. El espacio delante de las dos líneas es para fish, que no
        // guarda lo que empieza por espacio y solo escribe un error por 'unset'. Medido con bash 5.3, dash, zsh 5.9, tcsh y
        // fish en Alpine 3.24; no lo evitan un HISTFILE de solo lectura ni zsh con inc_append_history (docs/limitaciones.md). El
        // ash de busybox 1.37 tampoco deja ~/.ash_history con el terminal que pide native_ssh (ECHO=0, ConexionSshNet); con eco sí
        // escribe las dos líneas (medido con y sin 'stty -echo'; la causa dentro de busybox no está comprobada).
        // 'env -u ENV': con POSIXLY_CORRECT exportado por el perfil, el bash del 'exec' arranca en modo POSIX y, como es
        // interactivo, lee el archivo de $ENV aunque lleve --norc (medido en Debian 13): sus alias, que
        // alcanzaban las órdenes sin comillas de la apertura, sus funciones y sus variables quedaban en el shell de la sesión.
        // Así no lo lee (y ENV no llega a la sesión); el modo POSIX del usuario se queda. 'env' es un programa, así que la
        // línea sigue valiendo en cualquier shell de login; sin bash, su error lo sigue reconociendo RespuestaSinBash.
        public static void EscribirInicializacion(Guid id, IBufferWriter<byte> escritor)
        {
            escritor.Write("\n unset HISTFILE savehist\n exec env -u ENV bash --noediting --norc --noprofile\n"u8);
            EscribirLineaInicializacion(id, escritor);
        }

        // El reenvío de la línea de inicialización (SesionShell.AbrirShellAsync) sí lleva el centinela delante: si la primera
        // llegó a ejecutarse, su cola consume esa línea; si no, bash la toma como un comentario.
        public static void EscribirReenvioInicializacion(Guid id, Guid centinela, IBufferWriter<byte> escritor)
        {
            EscribirLineaCentinela(centinela, escritor);
            EscribirLineaInicializacion(id, escritor);
        }

        // Lo mínimo para que el protocolo funcione (sin prompt, sin historial, sin eco), el marcador y una cola que consume una
        // sola línea, sin esperar el centinela: la siguiente que llega siempre es una línea centinela (la del reenvío, la
        // primera de la sincronización o la de la captura), y mientras se inicializa ssh_input se rechaza, así que no hay nada
        // tecleado que descartar. Debe ser corta y de longitud fija: con un login lento con readline (bash -l), el bash nuevo
        // recibe de una vez esta línea, el centinela del reenvío y su copia (SesionShell.SincronizarAsync) y los lee con una
        // sola lectura de su búfer de entrada; medido con bash 5.3 en un terminal, si pasan de unos 1024 bytes la lectura
        // corta la copia y, si el corte cae dentro de unas comillas, bash se come las líneas siguientes y la inicialización se
        // cuelga. Por eso el resto de la preparación (variables, mesg, __NS_CWD y el cd) va en la línea de captura, que nunca
        // llega junto con otras (EscribirCapturaPath); con el directorio de trabajo aquí, una ruta larga bastaba para colgarla.
        // '-ixon': sin él, un Ctrl+S tecleado con ssh_input detiene la salida del terminal (medido: el marcador no llega y el
        // comando espera hasta su plazo) y Ctrl+Q desaparece de lo tecleado; con él, los dos son caracteres normales.
        // Las funciones que exporte el perfil (BASH_FUNC_*: las únicas que llegan al bash del 'exec') con el nombre de una orden
        // que el shell de la sesión busca por su nombre en lo que le manda native_ssh: antes, una función 'command' que solo
        // llamaba a la de verdad (la forma de las de rvm o nvm) hacía local el testigo de la captura ('declare' dentro de una
        // función) y el shell no abría con un error que culpaba a otra cosa (medido con la matriz, fila del perfil); una hostil
        // de cualquiera de ellas lo rompía igual. Aquí, tras 'PS1=' (RespuestaWindows reconoce su eco), una asignación a
        // POSIXLY_CORRECT, que nada intercepta, pone el shell en modo POSIX, donde las órdenes especiales (unset, set) van antes
        // que una función con su nombre, y 'unset -f' quita las de las dos que esta línea y la sincronización buscan sin serlo,
        // 'command' y 'stty'. El shell sigue en modo POSIX hasta la captura (EscribirCapturaPath), que quita las demás y sale de
        // él. El valor '__ns:…' marca que el modo es de native_ssh: con POSIXLY_CORRECT exportado por el perfil, bash ya abre en
        // modo POSIX, el valor del usuario se queda y la captura no lo quita (y si la línea llega dos veces, la segunda no lo
        // confunde con el del usuario). Detrás de la marca van las opciones de 'shopt' encendidas antes de entrar en ese modo
        // (BASHOPTS), para dejarlas igual al salir (SalirDelModoPosix); '${…-}' por si el bash no la tiene y el perfil exporta
        // 'set -u'. Las asignaciones van en una sola orden: con un login lento esta línea llega dos veces,
        // con el centinela del reenvío, y las dos tienen que caber en unos 1024 bytes (764 así; medido con un relleno, el login
        // lento pasa hasta 1076 y con 1156 se cuelga; con una línea más larga, la de 479 bytes de una versión anterior, ya se
        // colgaba con 1092). El 'set', lo antes posible (ya en
        // modo POSIX): '+a', porque con un perfil con 'set -a' (y SHELLOPTS exportado) bash exportaría lo que se asigna después
        // a los procesos del usuario y el testigo de la captura a su entorno (antes, el shell no abría). '+k': con
        // 'set -k' (keyword) exportado, una asignación en cualquier lugar de una orden pasa a su entorno, y la del testigo dentro
        // del "eval" de la captura no declaraba nada (el shell no abría, con una causa falsa). Medidas una
        // a una las demás opciones de 'set -o' y de 'shopt' que SHELLOPTS y BASHOPTS pueden encender, y BASH_COMPAT
        // (MatrizColaTests.PerfilConOpcionHeredada_*): ninguna otra cambia lo que hacen las líneas del protocolo. '+xv': con SHELLOPTS exportado
        // por el perfil (p. ej. 'set -x; export SHELLOPTS') el bash del 'exec' empieza con xtrace o verbose, y la traza de las
        // órdenes del protocolo salía en la salida de cada comando. La línea sigue empezando por 'PS1=' (RespuestaWindows
        // reconoce su eco sin ejecutar). __ns_n se vacía antes de leerla: un valor que traiga el perfil rompería el marcador y
        // el shell no llegaría a abrirse.
        public static void EscribirLineaInicializacion(Guid id, IBufferWriter<byte> escritor)
        {
            escritor.Write("PS1=; POSIXLY_CORRECT=${POSIXLY_CORRECT-__ns:${BASHOPTS-}}; set +o history +amxvk; PS2= PS4= __ns_rc=0 __ns_n=; unset -f command stty; unset HISTFILE MAILCHECK PROMPT_COMMAND; stty -echo -onlcr -ixon; command printf '%s_%s_%d%s__\\n' '__NSX' '"u8);
            MarcadorFin.EscribirId(id, escritor);
            escritor.Write("' \"${__ns_rc-997}\" \"${__ns_n:+_$__ns_n}\"; unset __ns_rc; command read -r __ns_d; unset __ns_d\n"u8);
        }

        // "#<32 hexadecimales>\n". Para bash, un comentario: si no lo espera ninguna cola (tras un Ctrl+C que abortó la suya,
        // o en el reenvío de la inicialización), no hace nada.
        public static void EscribirLineaCentinela(Guid centinela, IBufferWriter<byte> escritor)
        {
            escritor.Write("#"u8);
            EscribirTestigo(centinela, escritor);
            escritor.Write("\n"u8);
        }

        private static void EscribirTestigo(Guid testigo, IBufferWriter<byte> escritor)
        {
            _ = testigo.TryFormat(escritor.GetSpan(MarcadorFin.LongitudId), out int escritos, "N");
            escritor.Advance(escritos);
        }

        // Tras un reenvío de la inicialización. El primer centinela lo consume la línea de inicialización que ya respondió (lee
        // una sola línea); el segundo, la copia que bash pueda tener aún en su búfer (se ejecuta después y repite su
        // marcador). Si nadie los lee, son comentarios inocuos. Como la inicialización, da su marcador y consume UNA línea: la
        // siguiente siempre es el centinela de la captura. Corre en el bash recién abierto (sin nada de los comandos del
        // usuario).
        public static void EscribirSincronizacion(Guid id, Guid centinela, IBufferWriter<byte> escritor)
        {
            EscribirLineaCentinela(centinela, escritor);
            EscribirLineaCentinela(centinela, escritor);
            escritor.Write("command printf '%s_%s_%d__\\n' '__NSX' '"u8);
            MarcadorFin.EscribirId(id, escritor);
            escritor.Write("' 0; command read -r __ns_d; unset __ns_d\n"u8);
        }

        // Tras inicializar: guarda el testigo del canal en el bash (IdentidadShell: un array de solo lectura, que bash no
        // exporta) e imprime su identidad ($$ y $PPID) en "__NSI_<id>_<pid>_<ppid>__\n" solo si el testigo quedó guardado
        // (si no, la cabecera sale con más texto tras "__NSI" y la inicialización falla: fallo cerrado), y el PATH que dejó el
        // shell de login (lo hereda el bash del PTY), para los canales exec (que solo reciben el PATH por defecto de sshd). El
        // PATH va en base64, en una sola línea, entre "__NSP_<id>_\n" y "\n__NSQ_<id>_\n" (LectorCapturaPath): otro proceso
        // que escriba en el terminal a la vez no se confunde con él. Los marcadores se imprimen con printf '%s_%s', así que el
        // texto de la línea no los contiene. Se envía una sola vez por canal (la inicialización puede llegar dos veces, y
        // asignar de nuevo una variable de solo lectura daría error). La asignación va dentro de un eval: si falla (ya hay
        // una variable de solo lectura con ese nombre), bash abandona el resto de la orden, que así es solo el eval, y la
        // línea sigue y da su marcador sin la identidad. El centinela del principio termina la espera de la cola anterior.
        // Antes, el resto de la preparación del shell (que no cabe en la línea de inicialización, EscribirLineaInicializacion):
        // variables para que nada pagine ni use el terminal; 'mesg n', para que otro usuario local del servidor no pueda
        // escribir en el terminal (write, wall) y falsificar líneas de la salida, como los anuncios de las escrituras (sin mesg,
        // como en Debian slim, se quita a mano la escritura del grupo, que es lo que hace mesg; sin terminal o sin permiso,
        // nada, en silencio). Ni __NS_CWD ni un 'cd': el directorio de trabajo no vive en el shell; E entra en el de
        // native_ssh antes de cada comando que depende de él.
        // 'PS0=;' va aquí y no en la línea de inicialización, que no tiene sitio: bash escribe PS0 tras leer cada línea, así
        // que un PS0 exportado por el perfil saldría delante de la salida de cada comando. Las primeras líneas del canal
        // (las del login, la de inicialización y esta) aún lo escriben y ejecutan los $(...) que lleve, una vez cada una.
        // Y el directorio en que empiezan las rutas relativas y los comandos sin ssh_set_cwd (LectorCapturaHome): el $HOME del
        // login, que native_ssh guarda y manda como literal a cada comando (EscribirComando), si es el de la cuenta en
        // que sshd abrió la sesión. Se comprueba solo con '[[ ]]' (palabra reservada) y
        // expansiones: con 'usuario' (IsUsuarioParaTilde), que $HOME es un directorio y el mismo que '~usuario' (el de passwd,
        // que no cambia aunque el perfil cambie $HOME); si '~usuario' no es un directorio (la cuenta no está en passwd, o su
        // directorio no existe) o sin él, que $HOME es un directorio y el shell empezó en él. Medido con sshd en Debian,
        // Alpine y CentOS: con el directorio de passwd inexistente sshd abre la sesión en '/' con $HOME apuntando a él; un
        // perfil con 'cd' deja el shell en otro directorio con $HOME bien (y los canales exec siguen empezando en $HOME); uno
        // que exporta otro $HOME deja el shell en el de passwd. En los dos últimos casos el directorio del shell ya no dice
        // dónde abrió sshd la sesión. Si no pasa, el directorio se manda como '-' («sin home»): nada relativo se resuelve con
        // él. El físico ('cd -P' y 'pwd -P', en un subshell) en base64, con el salto de 'pwd' detrás, y el $HOME tal cual para
        // el mensaje.
        // Lo primero de la captura, aún en el modo POSIX en que la dejó la línea de inicialización (EscribirLineaInicializacion):
        // fuera las funciones del perfil con el nombre de las demás órdenes que el shell de la sesión busca por su nombre
        // ('declare' dentro del eval de abajo, "eval", "trap", "readonly", "kill", "exit" y "builtin" de la cola, y set y
        // unset); 'unset', orden especial, va en modo POSIX antes que una función con su nombre. Después, fuera de ese modo
        // (SalirDelModoPosix). Las demás funciones exportadas siguen. Medido con command, set, unset, eval, readonly,
        // declare, printf, export, trap y exit exportadas en bash 4.2.46, 4.4.20, 5.0.17, 5.2.37 y 5.3.20.
        // La lista (con la de la
        // inicialización) la fija GramaticaPtyTests.ListaSinFunciones_*, que la deriva de los textos.
        private static ReadOnlySpan<byte> QuitarFuncionesPerfil => "unset -f builtin declare eval exit kill readonly set trap unset; "u8;

        // Fuera del modo POSIX si lo puso native_ssh (la marca de la línea de inicialización), con las opciones que el shell tenía
        // antes de entrar, que son las de un bash normal con ese entorno. Bash enciende al entrar 'inherit_errexit' (desde 4.4) y
        // al salir no la apaga: 'x=$(false; echo hola)' tras un 'set -e' del usuario cerraba el shell de la sesión en vez de dar
        // 'hola'. Y al salir apaga siempre 'shift_verbose' (desde 5.0), también si la exporta el perfil: se enciende otra vez,
        // después del 'unset'. Con 'command', que la inicialización ya limpió: una función del perfil llamada 'shopt' no se usa.
        // '|| (( 1 ))': en bash 4.2 'inherit_errexit' no existe y 'shopt -u' falla siempre, lo que con 'set -e' heredado del
        // perfil cerraría el shell. Las demás opciones quedan como estaban: medido con cada una que un perfil puede dejar
        // encendida, en bash 5.3, y con todas las de 'shopt' a la vez en 4.2.46, 4.4.20, 5.0.17, 5.1.8, 5.2.26, 5.2.37 y 5.3.9.
        private static ReadOnlySpan<byte> SalirDelModoPosix => "[[ $POSIXLY_CORRECT == __ns:* ]] && { [[ $POSIXLY_CORRECT == *:inherit_errexit* ]] || command shopt -u inherit_errexit 2>/dev/null || (( 1 )); [[ $POSIXLY_CORRECT == *:shift_verbose* ]] && unset POSIXLY_CORRECT && command shopt -s shift_verbose || unset POSIXLY_CORRECT; }; "u8;

        // Las tres tuberías que escriben un base64 entre marcadores (el PATH aquí; el directorio de la cuenta y $HOME con
        // '~usuario' en EscribirHomeCuenta) corren en el bash de la sesión, con el entorno del perfil, y su stderr es el mismo
        // terminal en que se leen: base64 y tr callan el suyo. Un LD_PRELOAD del perfil que no carga hacía que el cargador
        // dinámico de los dos escribiera «ERROR: ld.so: object … cannot be preloaded» en medio del base64; la captura no se
        // podía leer y la conexión quedaba sin directorio de partida y los canales exec sin el PATH del login, también tras
        // ssh_disconnect (medido). Los demás programas de esta línea ya van con su stderr a /dev/null.
        public static void EscribirCapturaPath(Guid id, Guid testigo, Guid centinela, IBufferWriter<byte> escritor, string? usuario = null)
        {
            EscribirLineaCentinela(centinela, escritor);
            escritor.Write(QuitarFuncionesPerfil);
            escritor.Write(SalirDelModoPosix);
            escritor.Write("__ns_rc=0; PS0=; command export TERM=dumb PAGER=cat GIT_PAGER=cat SYSTEMD_PAGER=cat MANPAGER=cat; { command mesg n || command chmod -- g-w \"$(command tty)\"; } 2>/dev/null; "u8);
            escritor.Write("command eval \"declare -r -a "u8);
            escritor.Write(VariableTestigoUtf8);
            escritor.Write("=('"u8);
            EscribirTestigo(testigo, escritor);
            escritor.Write("')\"; __ns_t=${"u8);
            escritor.Write(VariableTestigoUtf8);
            escritor.Write("-x}; __ns_t=${__ns_t#'"u8);
            EscribirTestigo(testigo, escritor);
            escritor.Write("'}; case ${OSTYPE-}:$(command uname -s 2>/dev/null) in msys*|cygwin*|*:MINGW*|*:MSYS*|*:CYGWIN*) __ns_t=WINDOWS;; esac; command printf '%s%s_%s_%d_%d__\\n' '__NSI' \"$__ns_t\" '"u8);
            MarcadorFin.EscribirId(id, escritor);
            escritor.Write("' \"$$\" \"$PPID\"; command printf '%s_%s_\\n' '__NSP' '"u8);
            MarcadorFin.EscribirId(id, escritor);
            escritor.Write("'; command printf '%s' \"$PATH\" | command base64 2>/dev/null | command tr -d '\\n' 2>/dev/null; command printf '\\n%s_%s_\\n' '__NSQ' '"u8);
            MarcadorFin.EscribirId(id, escritor);
            escritor.Write("'; "u8);
            EscribirHomeCuenta(id, usuario, escritor);
            escritor.Write("command printf '%s_%s_%d__\\n' '__NSX' '"u8);
            MarcadorFin.EscribirId(id, escritor);
            escritor.Write("' 0\n"u8);
        }

        // Tras la captura, en su propia línea (con el directorio más largo la captura ya mide unos 3100 bytes: juntas pasaban de
        // los 4095 de una línea del terminal y la sesión no abría): las rutas de los programas de los procesos limpios y el
        // estado del terminal (RutasShell), entre "__NSE_<id>_" y "__NSF_<id>_", y su marcador. bash, el del propio shell
        // ($BASH, si es el mismo archivo que /proc/$$/exe); env, base64, stty, sudo e id, el primero de sus candidatos que
        // exista y sea ejecutable (sin 'break': sería una orden más que el shell busca por su nombre), buscado con una grafía aleatoria (una función exportada por el perfil con la ruta exacta no
        // coincide); 'stty -g'; y el usuario de la cuenta ('id -un', por su ruta). Corre en el bash recién abierto. Los
        // candidatos de sudo, candidatasSudo (RutasShell.CandidatasSudo, salvo en las pruebas: ProgramasPrueba), los mismos con
        // que se lee la respuesta (RutasShell.TryLeer).
        public static void EscribirRutas(Guid id, Guid centinela, IBufferWriter<byte> escritor, string[] candidatasSudo)
        {
            EscribirLineaCentinela(centinela, escritor);
            // 'set +o emacs +o vi': con readline activo en el shell de la sesión (si 'exec bash --noediting' no llegó a
            // hacerse, o un SHELLOPTS exportado con emacs) las líneas que van detrás de la principal no llegaban enteras a
            // quien lee el terminal (E se llevaba la del directorio de V y el lector de una escritura fallaba: medido). Fuera
            // de eval (dentro, bash cae al cambiar la edición de línea).
            StringBuilder texto = new("set +o emacs +o vi; __ns_r=; [[ ${BASH-} == /* && ( ${BASH-} -ef /proc/$$/exe || ( ! -e /proc/$$/exe && -f ${BASH-} && -x ${BASH-} ) ) ]] && __ns_r=$BASH; ");
            // De sudo, además, la primera candidata que existe y este usuario no puede ejecutar (__ns_sudon, RutasShell.SudoSinPermiso):
            // sin ninguna ejecutable, el error de sudo=true y ssh_info dicen que está y no se puede ejecutar, no que no está.
            foreach ((string nombre, string[] candidatas) in new[] { ("env", RutasShell.CandidatasEnv), ("base64", RutasShell.CandidatasBase64), ("stty", RutasShell.CandidatasStty), ("sudo", candidatasSudo), ("id", RutasShell.CandidatasId) })
            {
                bool isSudo = nombre == "sudo";
                _ = texto.Append(isSudo ? "__ns_sudon=; " : string.Empty).Append(CultureInfo.InvariantCulture, $"__ns_{nombre}=; for __ns_p in");
                foreach (string candidata in candidatas)
                    _ = texto.Append(' ').Append(Q(Grafia(candidata)));
                _ = texto.Append(CultureInfo.InvariantCulture, $"; do [[ -z $__ns_{nombre} && -f $__ns_p && -x $__ns_p ]] && __ns_{nombre}=$__ns_p; ")
                    .Append(isSudo ? "[[ -z $__ns_sudon && -f $__ns_p && ! -x $__ns_p ]] && __ns_sudon=$__ns_p; " : string.Empty)
                    .Append("done; ");
            }

            _ = texto.Append("__ns_g=; [[ -n $__ns_stty ]] && __ns_g=$(\"$__ns_stty\" -g 2>/dev/null); __ns_u=; [[ -n $__ns_id ]] && __ns_u=$(\"$__ns_id\" -un 2>/dev/null); ")
                .Append(CultureInfo.InvariantCulture, $"command printf '%s_%s_\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s_%s_\\n' '__NSE' '{id:N}' \"$__ns_r\" \"$__ns_env\" \"$__ns_base64\" \"$__ns_stty\" \"$__ns_g\" \"$__ns_sudo\" \"$__ns_u\" \"$__ns_sudon\" '__NSF' '{id:N}'; ")
                .Append("command unset __ns_r __ns_env __ns_base64 __ns_stty __ns_g __ns_p __ns_sudo __ns_sudon __ns_id __ns_u; ")
                .Append(CultureInfo.InvariantCulture, $"command printf '%s_%s_%d__\\n' '__NSX' '{id:N}' 0\n");
            EscribirUtf8(texto.ToString(), escritor);
        }

        // El directorio de partida de la conexión (LectorCapturaHome), con la misma regla en la línea de captura del shell y en
        // un canal exec (ScriptHomeCuenta): el de la cuenta en passwd ('~usuario', getpwnam, que no depende de $HOME; sin un
        // usuario que se pueda poner tras '~', IsUsuarioParaTilde, '~' en un subshell sin HOME, que bash busca entonces por el uid
        // con getpwuid; con HOME de solo lectura no se puede quitar y no hay directorio), físico ('cd -P' y 'pwd -P', en un
        // subshell), si es un directorio en que se puede entrar y si el $HOME de quien lo mide es ese mismo directorio. Si no, la
        // causa medida en una letra (CapturaHome.Causa*), y nunca el $HOME del perfil en su lugar: antes, con el directorio de la
        // cuenta inexistente, valía el $HOME del perfil si el shell estaba en él, y los canales exec solo miraban su $HOME, que
        // un ~/.bashrc puede cambiar (medido con sshd real: lecturas y '~' en el directorio del perfil, escrituras en el de la
        // cuenta). Un '~usuario' que no se expande queda literal y '[[ -d ]]' podría encontrar un directorio con ese nombre en el
        // directorio actual: por eso se exige que empiece por '/'. Solo '[[ ]]' y expansiones para decidir; corre en un bash
        // recién abierto (la captura, tras 'exec bash --norc --noprofile', y el 'bash --norc' de los canales exec), sin nada
        // de los comandos del usuario.
        public static void EscribirHomeCuenta(Guid id, string? usuario, IBufferWriter<byte> escritor)
        {
            if (IsUsuarioParaTilde(usuario))
            {
                escritor.Write("__ns_q=; __ns_u=~"u8);
                EscribirAscii(usuario, escritor);
                escritor.Write("; "u8);
            }
            else
                escritor.Write("__ns_q=; __ns_u=$(command unset HOME 2>/dev/null; [[ -z ${HOME+x} ]] && command printf '%s/' ~); __ns_u=${__ns_u%/}; "u8);
            escritor.Write("if [[ $__ns_u != /* ]]; then __ns_q=N; elif [[ ! -e $__ns_u ]]; then __ns_q=E; elif [[ ! -d $__ns_u ]]; then __ns_q=D; elif ! ( CDPATH= command cd -P -- \"$__ns_u\" ) >/dev/null 2>&1; then __ns_q=X; elif ! [[ -d ${HOME-} && ${HOME-} -ef $__ns_u ]]; then __ns_q=H; fi; command printf '%s_%s_\\n' '__NSH' '"u8);
            MarcadorFin.EscribirId(id, escritor);
            escritor.Write("'; if [[ -z $__ns_q ]]; then { CDPATH= command cd -P -- \"$__ns_u\" && command pwd -P; } 2>/dev/null | command base64 2>/dev/null | command tr -d '\\n' 2>/dev/null; else command printf '%s' \"-$__ns_q\"; fi; command printf '\\n%s_%s_\\n' '__NSJ' '"u8);
            MarcadorFin.EscribirId(id, escritor);
            // $HOME y '~usuario' en un solo base64, separados por un NUL (ninguno de los dos puede llevarlo): la línea de captura
            // tiene que caber en 4095 bytes con el directorio de trabajo más largo.
            escritor.Write("'; command printf '%s\\0%s' \"${HOME-}\" \"$__ns_u\" | command base64 2>/dev/null | command tr -d '\\n' 2>/dev/null; command printf '\\n%s_%s_\\n' '__NSK' '"u8);
            MarcadorFin.EscribirId(id, escritor);
            escritor.Write("'; command unset __ns_q __ns_u; "u8);
        }

        // El mismo fragmento como script de un canal exec.
        public static string ScriptHomeCuenta(Guid id, string? usuario)
        {
            ArrayBufferWriter<byte> escritor = new(1024);
            EscribirHomeCuenta(id, usuario, escritor);
            return Encoding.UTF8.GetString(escritor.WrittenSpan);
        }

        // Ctrl+C va solo en su escritura y la línea de recuperación después, en otra (EscribirRecuperacion): un 'sudo <cmd>'
        // con use_pty (o pidiendo la contraseña) se tragaría lo que llega junto al Ctrl+C, o lo tomaría como contraseñas.
        public static void EscribirCtrlC(IBufferWriter<byte> escritor) => escritor.Write("\u0003"u8);
    }
}
