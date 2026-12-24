using System.Text.RegularExpressions;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Las líneas de la apertura son clase B: corren en el bash recién abierto, antes de que estén medidas las rutas
    // con que la cola cumple su gramática, y no pueden cumplir esa gramática. El guardián las compara con esta lista cerrada de
    // plantillas exactas, no con reglas generales: una línea de apertura que cambie tiene que cambiar aquí a la vez, a la
    // vista. Normalizadas: la grafía de las rutas ('/./' y '//') se quita, la raíz de los stubs de las pruebas
    // (ArnesProgramas.Raiz) es «RAIZ», cada id (32 hexadecimales) es «H» y el usuario tras '~' en la captura es «U». La línea
    // de las rutas tiene dos: la de producción (y la de los contenedores) y la de las sesiones de esta máquina, que buscan
    // sudo solo en su stub, sacada de la misma con la lista de candidatos cambiada, no con un comodín.
    internal static partial class PlantillasApertura
    {
        [GeneratedRegex("[0-9a-f]{32}")]
        private static partial Regex Id();

        [GeneratedRegex("__ns_u=~[A-Za-z0-9._@-]+; ")]
        private static partial Regex UsuarioTilde();

        internal static string Normalizar(string texto)
        {
            string normalizado = texto;
            string anterior;
            do
            {
                anterior = normalizado;
                normalizado = normalizado.Replace("/./", "/", StringComparison.Ordinal).Replace("//", "/", StringComparison.Ordinal);
            }
            while (normalizado != anterior);
            normalizado = normalizado.Replace(ArnesProgramas.Raiz, "«RAIZ»", StringComparison.Ordinal);
            return UsuarioTilde().Replace(Id().Replace(normalizado, "«H»"), "__ns_u=~«U»; ");
        }

        // La lista de candidatos de sudo de la línea de las rutas en producción, y la de una sesión de las pruebas.
        private const string SudoProduccion = "for __ns_p in '/usr/bin/sudo' '/bin/sudo' '/usr/local/bin/sudo' '/usr/sbin/sudo' '/sbin/sudo';";
        private const string SudoStub = "for __ns_p in '«RAIZ»/«H»/sudo';";

        internal static bool Cumple(SesionShell.EscrituraEnum origen, string texto) =>
            Plantillas.TryGetValue(origen, out string[]? plantillas) && plantillas.Contains(Normalizar(texto), StringComparer.Ordinal);

        private const string Rutas = "#«H»\nset +o emacs +o vi; __ns_r=; [[ ${BASH-} == /* && ( ${BASH-} -ef /proc/$$/exe || ( ! -e /proc/$$/exe && -f ${BASH-} && -x ${BASH-} ) ) ]] && __ns_r=$BASH; __ns_env=; for __ns_p in '/usr/bin/env' '/bin/env'; do [[ -z $__ns_env && -f $__ns_p && -x $__ns_p ]] && __ns_env=$__ns_p; done; __ns_base64=; for __ns_p in '/usr/bin/base64' '/bin/base64'; do [[ -z $__ns_base64 && -f $__ns_p && -x $__ns_p ]] && __ns_base64=$__ns_p; done; __ns_stty=; for __ns_p in '/usr/bin/stty' '/bin/stty'; do [[ -z $__ns_stty && -f $__ns_p && -x $__ns_p ]] && __ns_stty=$__ns_p; done; __ns_sudon=; __ns_sudo=; for __ns_p in '/usr/bin/sudo' '/bin/sudo' '/usr/local/bin/sudo' '/usr/sbin/sudo' '/sbin/sudo'; do [[ -z $__ns_sudo && -f $__ns_p && -x $__ns_p ]] && __ns_sudo=$__ns_p; [[ -z $__ns_sudon && -f $__ns_p && ! -x $__ns_p ]] && __ns_sudon=$__ns_p; done; __ns_id=; for __ns_p in '/usr/bin/id' '/bin/id'; do [[ -z $__ns_id && -f $__ns_p && -x $__ns_p ]] && __ns_id=$__ns_p; done; __ns_g=; [[ -n $__ns_stty ]] && __ns_g=$(\"$__ns_stty\" -g 2>/dev/null); __ns_u=; [[ -n $__ns_id ]] && __ns_u=$(\"$__ns_id\" -un 2>/dev/null); command printf '%s_%s_\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s_%s_\\n' '__NSE' '«H»' \"$__ns_r\" \"$__ns_env\" \"$__ns_base64\" \"$__ns_stty\" \"$__ns_g\" \"$__ns_sudo\" \"$__ns_u\" \"$__ns_sudon\" '__NSF' '«H»'; command unset __ns_r __ns_env __ns_base64 __ns_stty __ns_g __ns_p __ns_sudo __ns_sudon __ns_id __ns_u; command printf '%s_%s_%d__\\n' '__NSX' '«H»' 0\n";

        private static readonly Dictionary<SesionShell.EscrituraEnum, string[]> Plantillas = new()
        {
            [SesionShell.EscrituraEnum.Inicializacion] = ["\n unset HISTFILE savehist\n exec env -u ENV bash --noediting --norc --noprofile\nPS1=; POSIXLY_CORRECT=${POSIXLY_CORRECT-__ns:${BASHOPTS-}}; set +o history +amxvk; PS2= PS4= __ns_rc=0 __ns_n=; unset -f command stty; unset HISTFILE MAILCHECK PROMPT_COMMAND; stty -echo -onlcr -ixon; command printf '%s_%s_%d%s__\\n' '__NSX' '«H»' \"${__ns_rc-997}\" \"${__ns_n:+_$__ns_n}\"; unset __ns_rc; command read -r __ns_d; unset __ns_d\n"],
            [SesionShell.EscrituraEnum.ReenvioInicializacion] = ["#«H»\nPS1=; POSIXLY_CORRECT=${POSIXLY_CORRECT-__ns:${BASHOPTS-}}; set +o history +amxvk; PS2= PS4= __ns_rc=0 __ns_n=; unset -f command stty; unset HISTFILE MAILCHECK PROMPT_COMMAND; stty -echo -onlcr -ixon; command printf '%s_%s_%d%s__\\n' '__NSX' '«H»' \"${__ns_rc-997}\" \"${__ns_n:+_$__ns_n}\"; unset __ns_rc; command read -r __ns_d; unset __ns_d\n"],
            [SesionShell.EscrituraEnum.Sincronizacion] = ["#«H»\n#«H»\ncommand printf '%s_%s_%d__\\n' '__NSX' '«H»' 0; command read -r __ns_d; unset __ns_d\n"],
            [SesionShell.EscrituraEnum.CapturaPath] =
            [
                "#«H»\nunset -f builtin declare eval exit kill readonly set trap unset; [[ $POSIXLY_CORRECT == __ns:* ]] && { [[ $POSIXLY_CORRECT == *:inherit_errexit* ]] || command shopt -u inherit_errexit 2>/dev/null || (( 1 )); [[ $POSIXLY_CORRECT == *:shift_verbose* ]] && unset POSIXLY_CORRECT && command shopt -s shift_verbose || unset POSIXLY_CORRECT; }; __ns_rc=0; PS0=; command export TERM=dumb PAGER=cat GIT_PAGER=cat SYSTEMD_PAGER=cat MANPAGER=cat; { command mesg n || command chmod -- g-w \"$(command tty)\"; } 2>/dev/null; command eval \"declare -r -a __NS_TESTIGO=('«H»')\"; __ns_t=${__NS_TESTIGO-x}; __ns_t=${__ns_t#'«H»'}; case ${OSTYPE-}:$(command uname -s 2>/dev/null) in msys*|cygwin*|*:MINGW*|*:MSYS*|*:CYGWIN*) __ns_t=WINDOWS;; esac; command printf '%s%s_%s_%d_%d__\\n' '__NSI' \"$__ns_t\" '«H»' \"$$\" \"$PPID\"; command printf '%s_%s_\\n' '__NSP' '«H»'; command printf '%s' \"$PATH\" | command base64 2>/dev/null | command tr -d '\\n' 2>/dev/null; command printf '\\n%s_%s_\\n' '__NSQ' '«H»'; __ns_q=; __ns_u=~«U»; if [[ $__ns_u != /* ]]; then __ns_q=N; elif [[ ! -e $__ns_u ]]; then __ns_q=E; elif [[ ! -d $__ns_u ]]; then __ns_q=D; elif ! ( CDPATH= command cd -P -- \"$__ns_u\" ) >/dev/null 2>&1; then __ns_q=X; elif ! [[ -d ${HOME-} && ${HOME-} -ef $__ns_u ]]; then __ns_q=H; fi; command printf '%s_%s_\\n' '__NSH' '«H»'; if [[ -z $__ns_q ]]; then { CDPATH= command cd -P -- \"$__ns_u\" && command pwd -P; } 2>/dev/null | command base64 2>/dev/null | command tr -d '\\n' 2>/dev/null; else command printf '%s' \"-$__ns_q\"; fi; command printf '\\n%s_%s_\\n' '__NSJ' '«H»'; command printf '%s\\0%s' \"${HOME-}\" \"$__ns_u\" | command base64 2>/dev/null | command tr -d '\\n' 2>/dev/null; command printf '\\n%s_%s_\\n' '__NSK' '«H»'; command unset __ns_q __ns_u; command printf '%s_%s_%d__\\n' '__NSX' '«H»' 0\n",
                "#«H»\nunset -f builtin declare eval exit kill readonly set trap unset; [[ $POSIXLY_CORRECT == __ns:* ]] && { [[ $POSIXLY_CORRECT == *:inherit_errexit* ]] || command shopt -u inherit_errexit 2>/dev/null || (( 1 )); [[ $POSIXLY_CORRECT == *:shift_verbose* ]] && unset POSIXLY_CORRECT && command shopt -s shift_verbose || unset POSIXLY_CORRECT; }; __ns_rc=0; PS0=; command export TERM=dumb PAGER=cat GIT_PAGER=cat SYSTEMD_PAGER=cat MANPAGER=cat; { command mesg n || command chmod -- g-w \"$(command tty)\"; } 2>/dev/null; command eval \"declare -r -a __NS_TESTIGO=('«H»')\"; __ns_t=${__NS_TESTIGO-x}; __ns_t=${__ns_t#'«H»'}; case ${OSTYPE-}:$(command uname -s 2>/dev/null) in msys*|cygwin*|*:MINGW*|*:MSYS*|*:CYGWIN*) __ns_t=WINDOWS;; esac; command printf '%s%s_%s_%d_%d__\\n' '__NSI' \"$__ns_t\" '«H»' \"$$\" \"$PPID\"; command printf '%s_%s_\\n' '__NSP' '«H»'; command printf '%s' \"$PATH\" | command base64 2>/dev/null | command tr -d '\\n' 2>/dev/null; command printf '\\n%s_%s_\\n' '__NSQ' '«H»'; __ns_q=; __ns_u=$(command unset HOME 2>/dev/null; [[ -z ${HOME+x} ]] && command printf '%s/' ~); __ns_u=${__ns_u%/}; if [[ $__ns_u != /* ]]; then __ns_q=N; elif [[ ! -e $__ns_u ]]; then __ns_q=E; elif [[ ! -d $__ns_u ]]; then __ns_q=D; elif ! ( CDPATH= command cd -P -- \"$__ns_u\" ) >/dev/null 2>&1; then __ns_q=X; elif ! [[ -d ${HOME-} && ${HOME-} -ef $__ns_u ]]; then __ns_q=H; fi; command printf '%s_%s_\\n' '__NSH' '«H»'; if [[ -z $__ns_q ]]; then { CDPATH= command cd -P -- \"$__ns_u\" && command pwd -P; } 2>/dev/null | command base64 2>/dev/null | command tr -d '\\n' 2>/dev/null; else command printf '%s' \"-$__ns_q\"; fi; command printf '\\n%s_%s_\\n' '__NSJ' '«H»'; command printf '%s\\0%s' \"${HOME-}\" \"$__ns_u\" | command base64 2>/dev/null | command tr -d '\\n' 2>/dev/null; command printf '\\n%s_%s_\\n' '__NSK' '«H»'; command unset __ns_q __ns_u; command printf '%s_%s_%d__\\n' '__NSX' '«H»' 0\n",
            ],
            [SesionShell.EscrituraEnum.Rutas] = [Rutas, Rutas.Replace(SudoProduccion, SudoStub, StringComparison.Ordinal)],
        };
    }
}
