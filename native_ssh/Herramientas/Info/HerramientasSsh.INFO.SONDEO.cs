using System.Text;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Transporte;

namespace NativeSsh.Herramientas
{
    // El sondeo de ssh_info: un script de solo lectura por un canal exec (sin sudo, sin volcar el entorno, sin IP ni nombres
    // de la máquina) que da cada dato en una línea 'clave=<base64 del valor>' (el valor puede traer cualquier byte). Las
    // secciones de las herramientas usan las mismas comprobaciones que sus scripts (DeteccionesServidor, herramienta_suma y
    // bloquear), no una tabla aparte. La única escritura es la del candado de las escrituras (un temporal de mktemp que se
    // borra en seguida, como hacen las escrituras), y solo si el destino no es de solo lectura.
    public sealed partial class HerramientasSsh
    {
        [Flags]
        internal enum SeccionInfoEnum
        {
            Ninguna = 0,
            Sistema = 1,
            Busqueda = 2,
            Recorrido = 4,
            Lectura = 8,
            Transferencia = 16,
            Escritura = 32,
            Shell = 64,
            Logs = 128,
            Todas = Sistema | Busqueda | Recorrido | Lectura | Transferencia | Escritura | Shell | Logs
        }

        // Una línea por dato: la clave y el valor en base64 sin saltos (un valor vacío da 'clave=').
        private const string FuncionValor = """
            v() { printf '%s=' "$1"; printf '%s' "$2" | base64 | tr -d '\n'; printf '\n'; }
            primera() { IFS= read -r l; printf '%s' "$l"; }
            utilidad() {
              local p r
              p=$(command -v "$1" 2>/dev/null)
              r=
              [ -n "$p" ] && r=$(readlink -f -- "$p" 2>/dev/null)
              v "u_$1" "$p"
              v "ur_$1" "$r"
            }
            """;

        // campos_df: los campos de la línea de datos de 'df -P' (la segunda): dispositivo, bloques, usados, libres, uso y punto
        // de montaje. El dispositivo y el punto de montaje pueden llevar espacios (un recurso de red como '//nas/Mis documentos',
        // un tmpfs con nombre) y df los da tal cual: los campos se toman de los últimos tres números seguidos de un uso ('N%', o
        // '-' en uno sin tamaño, como un proc), no por su posición. Antes, con 'read' por posición, un dispositivo con espacios
        // los corría: el sondeo daba el total por libres, los usados por el uso y, de /tmp, un montaje que no era (y ninguna
        // opción), sin decir nada. Y buscándolos desde la izquierda casaban dentro de un dispositivo que llevara esa secuencia
        // ('//nas/vol 7 8 9 50% prod'): un espacio libre falso y, de /tmp, un montaje con el que /proc/mounts no casaba. Desde
        // la derecha, lo que queda detrás es el punto de montaje, que es un prefijo de la ruta pedida ('/', '/tmp', '/var/tmp'
        // o el home): solo uno que llevara esa secuencia confundiría la búsqueda. Con 'libre', los libres y el uso; con
        // 'montaje', el punto de montaje.
        private const string SondeoSistema = """
            os=
            if [ -r /etc/os-release ]; then
              while IFS= read -r l || [ -n "$l" ]; do
                case $l in PRETTY_NAME=*) os=${l#PRETTY_NAME=} ;; esac
              done < /etc/os-release
            fi
            os=${os#\"}; os=${os%\"}; os=${os#\'}; os=${os%\'}
            v os "$os"
            v nucleo "$(uname -sr 2>/dev/null)"
            v arquitectura "$(uname -m 2>/dev/null)"
            bb=
            command -v busybox >/dev/null 2>&1 && bb=$(busybox 2>&1 | primera)
            v busybox "$bb"
            v bash "${BASH_VERSION-}"
            v shell "${SHELL-}"
            v usuario "$(id -un 2>/dev/null)"
            v epoch "$(date +%s 2>/dev/null)"
            v zona "$(date '+%Z %z' 2>/dev/null)"
            campos_df() {
              local -a c
              local i
              read -r _ || return 0
              read -r -a c || [ "${#c[@]}" -gt 0 ] || return 0
              for ((i = ${#c[@]} - 5; i >= 1; i--)); do
                [[ ${c[i]} =~ ^[0-9]+$ && ${c[i + 1]} =~ ^[0-9]+$ && ${c[i + 2]} =~ ^[0-9]+$ && ${c[i + 3]} =~ ^([0-9]+%|-)$ ]] || continue
                if [ "$1" = libre ]; then
                  printf '%s %s' "${c[i + 2]}" "${c[i + 3]}"
                else
                  local IFS=' '
                  printf '%s' "${c[*]:i + 4}"
                fi
                return 0
              done
            }
            i=0
            for d in "${hcuenta:-/}" /tmp /var/tmp; do
              v "dfruta$i" "$d"
              v "df$i" "$(df -Pk -- "$d" 2>/dev/null | campos_df libre)"
              i=$((i + 1))
            done
            m=$(df -P /tmp 2>/dev/null | campos_df montaje)
            o=
            if [ -n "$m" ] && [ -r /proc/mounts ]; then
              while read -r _ mp _ op _; do [ "$mp" = "$m" ] && o=$op; done < /proc/mounts
            fi
            v tmpmontaje "$m"
            v tmpopciones "$o"
            p1=
            [ -r /proc/1/comm ] && read -r p1 < /proc/1/comm
            v pid1 "$p1"
            c=
            [ -e /run/.containerenv ] && c=podman
            [ -e /.dockerenv ] && c=docker
            if [ -z "$c" ] && [ -r /proc/1/cgroup ]; then
              while IFS= read -r l; do
                case $l in *docker*) c=docker ;; *lxc*) c=lxc ;; *kubepods*) c=kubernetes ;; esac
              done < /proc/1/cgroup
            fi
            v contenedor "$c"
            x=
            for h in systemctl journalctl pm2 docker; do command -v "$h" >/dev/null 2>&1 && x="$x $h"; done
            v programas "${x# }"
            v lang "${LANG-}"
            v lcall "${LC_ALL-}"
            v lcctype "${LC_CTYPE-}"
            """;

        private const string SondeoBusqueda = DeteccionesServidor.SinOpcionesGrep + "\nm=; if " + DeteccionesServidor.CondicionRg + "; then m=rg; v rgversion \"$(rg --version 2>/dev/null | primera)\"; elif " + DeteccionesServidor.CondicionGrepGnu + "; then m=E; " + DeteccionesServidor.CondicionGrepPcre + " && m=P; else m=busybox; fi; v motor \"$m\"\n";

        private const string SondeoRecorrido = "if " + DeteccionesServidor.CondicionFindPrintf + "; then v findprintf si; else v findprintf no; fi; v findversion \"$(find --version 2>/dev/null | primera)\"; if [ -r /proc/self/mountinfo ]; then v mountinfo si; else v mountinfo no; fi; utilidad find\n";

        private const string SondeoLectura = "utilidad head; utilidad tail; utilidad stat; v statversion \"$(stat --version 2>/dev/null | primera)\"; if " + DeteccionesServidor.CondicionStatC + "; then v stat c; elif " + DeteccionesServidor.CondicionStatF + "; then v stat f; else v stat no; fi\n";

        private const string SondeoShell = "if " + DeteccionesServidor.CondicionTimeout + "; then v timeout si; else v timeout no; fi; utilidad timeout\n";

        // Las escrituras: la comprobación de lo escrito (verificador_contenido, la que elige verificar_contenido), los atributos y,
        // solo si se puede escribir, el candado (bloquear sobre un temporal propio, como bloquear_sin_e) y la sobrescritura
        // atómica (conservar_atributos entre dos temporales propios, como hacen las escrituras con el original y su temporal).
        private const string SondeoEscrituraAtributos = """
            x=
            for h in getfattr setfattr getcap setcap getfacl; do command -v "$h" >/dev/null 2>&1 && x="$x $h"; done
            v atributos "${x# }"
            v cpversion "$(cp --version 2>/dev/null | primera)"
            v verificacion "$(verificador_contenido)"
            """;

        // sudo: la primera de las rutas en que lo busca el shell al abrirse (las candidatas de la sesión: RutasShell.CandidatasSudo,
        // o las de ProgramasPrueba en las pruebas) que sea un archivo ejecutable, con -f y -x como ConstructorComando.EscribirRutas:
        // la que usará sudo=true; y la primera que existe y no se puede ejecutar (sudo_sin_permiso), como RutasShell.SudoSinPermiso.
        // Solo se mira; nunca se ejecuta. Antes era 'command -v sudo' del PATH, que no es donde lo busca
        // sudo=true: con sudo en /usr/sbin y un PATH sin él decía que no estaba, y con uno en el PATH fuera de esas rutas, que sí.
        internal static string SondeoSudo(string[] candidatasSudo)
        {
            StringBuilder script = new("su_r=; su_n=; for su_p in");
            foreach (string candidata in candidatasSudo)
                _ = script.Append(" '").Append(candidata.Replace("'", "'\\''", StringComparison.Ordinal)).Append('\'');
            return script.Append("; do if [ -z \"$su_r\" ] && [ -f \"$su_p\" ] && [ -x \"$su_p\" ]; then su_r=$su_p; elif [ -z \"$su_n\" ] && [ -f \"$su_p\" ] && [ ! -x \"$su_p\" ]; then su_n=$su_p; fi; done; v sudo \"$su_r\"; v sudo_sin_permiso \"$su_n\"\n").ToString();
        }

        private const string SondeoCandado = """
            cand=sin_temporal
            if t=$(mktemp 2>/dev/null); then
              cand=no
              if { exec {fd}<"$t"; } 2>/dev/null; then
                bloquear "$fd" -x && cand=si
                exec {fd}<&-
              fi
              rm -f -- "$t"
            fi
            v candado "$cand"
            at=sin_temporal
            if t=$(mktemp 2>/dev/null); then
              if t2=$(mktemp 2>/dev/null); then
                if conservar_atributos "$t" "$t2"; then at=si; else at=no; fi
                rm -f -- "$t2"
              fi
              rm -f -- "$t"
            fi
            v atomica "$at"
            """;

        // El script del sondeo de 'secciones'. isEscribible: el destino no es de solo lectura (solo entonces se prueba el
        // candado).
        // homeCuenta: el directorio de partida de la conexión (SesionShell.HomeDeLaConexion), del que se da el espacio libre; sin
        // él, el de '/'. Antes era el $HOME del canal, que un ~/.bashrc puede cambiar.
        // candidatasSudo: las rutas en que la sesión busca sudo (SesionShell.CandidatasSudo), para el sistema y las escrituras.
        internal static string ConstruirSondeo(SeccionInfoEnum secciones, bool isEscribible, string[] candidatasSudo, MarcasDockerGuardadas? marcas = null, string? homeCuenta = null)
        {
            StringBuilder script = new(FuncionValor.Length + SondeoSistema.Length + 4096);
            _ = script.Append(FuncionValor).Append('\n');
            if (secciones.HasFlag(SeccionInfoEnum.Sistema))
                _ = script.Append("hcuenta=").Append(homeCuenta is null ? string.Empty : $"'{homeCuenta.Replace("'", "'\\''", StringComparison.Ordinal)}'").Append('\n').Append(SondeoSistema).Append('\n');
            if (secciones.HasFlag(SeccionInfoEnum.Busqueda))
                _ = script.Append(SondeoBusqueda);
            if (secciones.HasFlag(SeccionInfoEnum.Recorrido))
                _ = script.Append(SondeoRecorrido);
            if (secciones.HasFlag(SeccionInfoEnum.Lectura))
                _ = script.Append(SondeoLectura);
            if (secciones.HasFlag(SeccionInfoEnum.Transferencia))
                _ = script.Append(DefinicionSumas).Append("\nv suma \"$(herramienta_suma)\"\nutilidad dd\n");
            if (secciones.HasFlag(SeccionInfoEnum.Escritura))
            {
                _ = script.Append(DefinicionVerificarContenido).Append('\n').Append(SondeoEscrituraAtributos).Append('\n');
                if (isEscribible)
                    _ = script.Append(DefinicionCandado).Append('\n').Append(DefinicionConservarAtributos).Append('\n').Append(SondeoCandado).Append('\n');
            }

            if (secciones.HasFlag(SeccionInfoEnum.Sistema) || secciones.HasFlag(SeccionInfoEnum.Escritura))
                _ = script.Append(SondeoSudo(candidatasSudo));
            if (secciones.HasFlag(SeccionInfoEnum.Shell))
                _ = script.Append(SondeoShell);
            if (secciones.HasFlag(SeccionInfoEnum.Logs))
                _ = script.Append(PrefijoHome(homeCuenta)).Append(PrefijoMarcasDocker(marcas)).Append(SondeoLogs);
            _ = script.Append("v fin si\n");
            return script.ToString().ReplaceLineEndings("\n");
        }

        // Los datos del sondeo ('clave=base64'), ya decodificados y saneados (Sanear). Una línea que no tiene esa forma, un base64
        // inválido, una clave repetida o la falta de la línea final son un error: no se da un sondeo a medias por bueno. quien:
        // de qué es la respuesta, para el error (la cabecera de ssh_logs usa el mismo formato).
        // Los datos que se vuelven a comparar en el servidor (la ruta real de docker, que el cuerpo de
        // ssh_logs y las marcas guardadas comparan con la que da el canal) se guardan también sin sanear, con ClaveCruda: la
        // saneada es para mostrar (recortada a 200 caracteres, sin controles) y con una ruta más larga nunca coincidía.
        private static readonly string[] ClavesCrudas = ["dockerreal"];

        // La clave del valor crudo de 'clave' (el script no emite claves con ':').
        internal static string ClaveCruda(string clave) => clave + ":crudo";

        internal static Dictionary<string, string> InterpretarSondeo(string salida, string quien = "el sondeo de ssh_info")
        {
            Dictionary<string, string> datos = new(StringComparer.Ordinal);
            foreach (string linea in salida.Split('\n'))
            {
                if (linea.Length == 0)
                    continue;

                int igual = linea.IndexOf('=', StringComparison.Ordinal);
                if (igual <= 0)
                    throw new NativeSshException($"La respuesta de {quien} trae una línea que no es suya ('{Sanear(linea)}'): puede que el perfil del shell escriba en los comandos sin terminal. No se da un resultado a medias.");

                string clave = linea[..igual];
                // La clave se cita tapada sobre la línea entera: partida por el '=' antes de tapar, un secreto que lo lleva dentro
                // (uno en base64) dejaba su principio. Se cita saneada: se busca a través de lo que quita Sanear.
                string ClaveCitada() => Sanear(FiltroTapado.TaparTrozo(linea, 0, igual, null, QuitadoEnum.AlSanear));
                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(linea[(igual + 1)..]);
                }
                catch (FormatException ex)
                {
                    DepuracionInterna.Escribir($"base64 inválido (clave de {clave.Length} caracteres, línea de {linea.Length}): {ex.Message}");
                    throw new NativeSshException($"La respuesta de {quien} trae un valor ilegible en '{ClaveCitada()}'. No se da un resultado a medias.");
                }

                // Cada clave sale una sola vez del script: repetida, otro escribió en la salida (fallo cerrado, como la línea ajena).
                // De las que se comparan con el servidor (ClavesCrudas), también el valor tal cual, sin Sanear (que recorta).
                string valor = Encoding.UTF8.GetString(bytes);
                if (Array.IndexOf(ClavesCrudas, clave) >= 0 && !datos.TryAdd(ClaveCruda(clave), valor))
                    throw new NativeSshException($"La respuesta de {quien} trae repetido el dato '{ClaveCitada()}': puede que el perfil del shell escriba en los comandos sin terminal. No se da un resultado a medias.");
                if (!datos.TryAdd(clave, Sanear(valor)))
                    throw new NativeSshException($"La respuesta de {quien} trae repetido el dato '{ClaveCitada()}': puede que el perfil del shell escriba en los comandos sin terminal. No se da un resultado a medias.");
            }

            return datos.ContainsKey("fin")
                ? datos
                : throw new NativeSshException($"La respuesta de {quien} llegó cortada (sin su línea final). No se da un resultado a medias.");
        }

        // Máximo de caracteres de un valor del servidor en la respuesta.
        internal const int MaxCaracteresValorServidor = 200;

        // Un valor que viene del servidor (otro ámbito), recorrido por Rune (un sustituto suelto llega como U+FFFD): sin lo que
        // quita CaracteresQuitados.IsQuitadoAlSanear (sin « ni »: la respuesta lo cita entre «» y declara esa cita frontera de lo
        // que viene del servidor; un » suyo dejaría texto del servidor fuera, como si fuera de native_ssh), sin espacios a los
        // lados y acotado a MaxCaracteresValorServidor. Los secretos de ssh_input de la llamada se tapan antes de limpiar y de
        // recortar (saneado y recortado, el filtro de las respuestas no reconocía uno con « o », ni el trozo que dejaba el
        // recorte), buscados en el valor y, a la vez, en lo que queda al quitarle lo que quita la limpieza (dentro de un
        // secreto, un control, una secuencia de escape entera, un formato o una « lo recomponen al quitarse; si el secreto
        // lleva él mismo algo de eso, lo que
        // se recompone es él sin eso, su forma QuitadoEnum.AlSanear), y se tapa la unión (FiltroTapado.TaparQuitando): tapar,
        // limpiar y volver a buscar dejaba el resto de un secreto que llevaba dentro otro ya tapado. Los espacios del
        // principio se quitan después de tapar: quitados antes, un secreto que empieza por uno y que el servidor partió con
        // algo de lo que se quita al principio del valor se recomponía sin él y ya no se reconocía. Se tapan también los de las
        // demás sesiones abiertas (el log ya no reconocería uno saneado). La limpieza no toca la marca (no lleva nada de lo que
        // quita), y el recorte, el de los textos del servidor (TapadoSecretos.CorteDelTexto), no la parte ni deja el principio de
        // un secreto de una sesión abierta.
        internal static string Sanear(string valor)
        {
            Span<char> unidades = stackalloc char[2];
            string tapado = FiltroTapado.TaparQuitando(valor, CaracteresQuitados.IsQuitadoAlSanear, QuitadoEnum.AlSanear).TrimStart();
            // El recorte cuenta caracteres (Rune), no unidades UTF-16: no parte un par sustituto.
            int corte = 0;
            ReadOnlySpan<char> resto = tapado;
            for (int runas = 0; runas < MaxCaracteresValorServidor && !resto.IsEmpty; runas++)
            {
                _ = Rune.DecodeFromUtf16(resto, out _, out int leidas);
                corte += leidas;
                resto = resto[leidas..];
            }

            bool isCortado = corte < tapado.Length;
            if (isCortado)
                corte = TapadoSecretos.CorteDelTexto(tapado, corte, isAlFinal: false);
            StringBuilder acotado = new(corte);
            foreach (Rune runa in tapado.AsSpan(0, corte).EnumerateRunes())
                _ = acotado.Append(unidades[..runa.EncodeToUtf16(unidades)]);

            string recortado = acotado.ToString().TrimEnd();
            return isCortado ? recortado + "…" : recortado;
        }
    }
}
