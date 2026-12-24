using System.Text.RegularExpressions;
using NativeSsh.Buffers;
using NativeSsh.Transporte;

namespace NativeSsh.Protocolo.Respuestas
{
    // Reconoce la respuesta de un servidor sin bash: lo que se escribe al fallar el 'exec env -u ENV bash' de la apertura del
    // shell de ssh_exec, que es del env al que el shell de login (o, sin perfil, el del usuario con -c) sí llega a lanzar
    // (GNU: "env: ‘bash’: No such file or directory"; busybox: "env: can't execute 'bash': No such file or directory"; BSD:
    // "env: bash: No such file or directory"), o del propio shell si lanza bash él (busybox ash: "-ash: exec: line 1: bash:
    // not found"; dash: "sh: 1: exec: bash: not found"; zsh: "zsh: command not found: bash"), o el stderr de un canal exec
    // cuyo 'bash -c' no se encuentra ("ash: bash: not found", o el 'timeout' de coreutils: "timeout: failed to run command
    // 'bash': No such file or directory", o el de busybox: "timeout: can't execute 'bash': …").
    // El env y el timeout de coreutils traducen su mensaje, sus comillas y el error del sistema según el idioma de la sesión
    // (es: "env: «bash»: No existe el fichero o el directorio"; de: "timeout: der Befehl „bash“ konnte nicht ausgeführt
    // werden: …"; ja: "env: `bash': …"; medido con coreutils 9.12): su respuesta se reconoce por la forma (PatronLanzadoPor),
    // no por el texto. No se pone LC_ALL=C delante de la línea de apertura para que respondan en inglés: la lee cualquier
    // shell de login (en csh no es una asignación) y, por env, cambiaría el idioma de la sesión.
    // No se guarda en ninguna caché: cada fallo se reconoce por lo que respondió el servidor esa vez.
    public static partial class RespuestaSinBash
    {
        private const int MaxCaracteresLinea = 300;

        [GeneratedRegex(@"\bbash['’]?: (?:command )?not found|\bbash['’]?: no such file|command not found: bash\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex PatronFaltaBash();

        // La primera línea de 'texto' que dice que falta bash (la del shell o la de env o timeout, con la misma forma con que
        // Describir dice quién respondió), sin caracteres de control ni separadores y acotada; null si ninguna lo dice. 'secretos': los de la
        // sesión que la escribió (Limpiar).
        public static string? BuscarLinea(string texto, SecretosSesion? secretos = null)
        {
            foreach (string linea in texto.Split('\n'))
                if (PatronFaltaBash().IsMatch(linea) || PatronLanzadoPor().IsMatch(linea))
                    return Limpiar(linea, secretos);

            return null;
        }

        // Sin caracteres de control (un '\r' del terminal; de una secuencia de escape, la secuencia entera: CSI, OSC, juego de
        // caracteres o de dos bytes) ni separadores de línea y de párrafo de Unicode (U+2028, U+2029, que partirían la cita como
        // un salto), y como mucho MaxCaracteresLinea caracteres. Es el formato de «quitar» del ruido de un login con terminal: lo
        // que se cita es una sola línea limpia.
        public static string Limpiar(string texto) => Limpiar(texto, null);

        // Los secretos de ssh_input (los de la llamada, los de 'secretos', la sesión que escribió la línea, también fuera de una
        // llamada, y los de las demás sesiones abiertas) se tapan antes de quitar nada y antes de acotar, buscados sobre la línea
        // tal cual y, a la vez, sobre lo que queda al quitarle los controles, con la secuencia de escape entera de cada ESC, y los
        // separadores, y se tapa la unión (FiltroTapado.TaparConQuitando): un secreto que el servidor escribió partido por algo
        // de eso (un BEL, un código de color, un U+2028) se recompone al quitarlo; si lleva él mismo un separador, lo que se
        // recompone es él sin el suyo, su forma QuitadoEnum.AlLimpiar. Buscarlo solo en lo ya quitado no basta: una secuencia a
        // medias delante de un secreto ('\e(' o '\e[' y su primera letra) se come su principio al quitarla. Y tapar, quitar y
        // volver a buscar dejaba el resto de un secreto que llevaba dentro otro ya tapado. Lo que se quita lo dice
        // CaracteresQuitados, el mismo predicado con que se guarda esa forma. El corte es el de los textos del servidor
        // (TapadoSecretos.CorteDelTexto: no parte la marca ni deja el principio de un secreto de una sesión abierta).
        public static string Limpiar(string texto, SecretosSesion? secretos)
        {
            string linea = FiltroTapado.TaparConQuitando(texto, secretos, CaracteresQuitados.IsQuitadoAlLimpiar, QuitadoEnum.AlLimpiar);
            return (linea.Length <= MaxCaracteresLinea ? linea : linea[..TapadoSecretos.CorteDelTexto(linea, MaxCaracteresLinea, isAlFinal: false)]).Trim();
        }

        // Texto fijo del mensaje (Describir) para reconocerlo donde solo llega el texto: el aviso de una petición en Error o
        // el de la NativeSshException de una lectura.
        public const string MarcaMensaje = InicioMensaje + "el ";

        private const string InicioMensaje = "no tiene bash (";

        public static bool IsMensajeSinBash(string? mensaje) => mensaje?.Contains(MarcaMensaje, StringComparison.Ordinal) == true;

        // El programa con que native_ssh lanza bash y que es quien dice que falta, por la forma de su mensaje, en cualquier
        // idioma: 'env: ' o 'timeout: ', y antes de los dos puntos que separan el error del sistema, bash como palabra suelta,
        // entre comillas de cualquier tipo (', ‘’, «», « » con espacios duros, „“, „”, "", “”, `') o sin ellas, con o sin
        // texto delante (busybox: "can't execute 'bash'"; coreutils: "failed to run command ‘bash’", "fallo al ejecutar la
        // orden «bash»") o detrás (de: "der Befehl „bash“ konnte nicht ausgeführt werden"; ja: "コマンド `bash' の実行に失敗
        // しました"). Ese texto no lleva ':' ni ';': el error de env con otro programa ("env: «python»: …") se corta en sus
        // dos puntos y el del shell de login que no encuentra env ("-ash: env: not found; bash: not found") no es de env. La
        // línea puede traer delante lo que el terminal tenía pendiente (el prompt del shell de login), pero no pegado a 'env'
        // ("mi-env: …" no es env).
        [GeneratedRegex(@"(?<![\w./-])(?<programa>env|timeout): (?:[^:;\n]*?[ \u00A0\u202F(])?[" + Comillas + @"]?[ \u00A0\u202F]?bash[ \u00A0\u202F]?[" + Comillas + @"]?(?:[ \u00A0\u202F)][^:;\n]*?)?:", RegexOptions.CultureInvariant)]
        private static partial Regex PatronLanzadoPor();

        // Las comillas con que env y timeout citan el programa, según el idioma (las de quote() de gnulib y sus traducciones).
        private const string Comillas = @"'‘’‚‛“”„‟«»‹›`""「」『』";

        // isLogin: bash se lanzó desde el shell de login (petición 'shell' del shell de ssh_exec); si no, desde el shell del
        // usuario con -c, sin login (canal exec de las lecturas y shell sin perfil, que es una petición 'exec'). Quien
        // respondió es ese shell ("-ash: exec: …", "ash: …") o, si la línea es suya, el programa con que native_ssh lanza
        // bash desde él: el env de la apertura ('exec env -u ENV bash …') o el timeout de un canal exec. El mensaje nombra al
        // que respondió (antes decía siempre «el shell», también con la respuesta de env).
        public static string Describir(string destino, string linea, bool isLogin)
        {
            string shell = isLogin ? "el shell de login" : "el shell del usuario, con -c y sin login,";
            string quien = PatronLanzadoPor().Match(linea) is { Success: true } lanzado ? $"el {lanzado.Groups["programa"].Value} con que native_ssh lanza bash desde {shell}" : shell;
            return $"El servidor {destino} {InicioMensaje}{quien} respondió: «{linea}»); native_ssh lo necesita para el shell persistente de ssh_exec y para los scripts de todas sus herramientas, también las de lectura, así que ninguna funcionará en este servidor hasta que se instale bash. No se ejecutó nada.";
        }
    }
}
