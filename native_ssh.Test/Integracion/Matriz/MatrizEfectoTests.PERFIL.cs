using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Contenedor;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Matriz
{
    // La fila del perfil: funciones EXPORTADAS desde el perfil de login (llegan al bash del 'exec' de la apertura como
    // BASH_FUNC_*) con el nombre de una orden que usa la apertura, y lo que hace la apertura con cada una. Tres variantes:
    // 'envoltorio' (llama a la orden de verdad, como las de rvm/nvm), 'ruidosa' (además escribe en la salida) y 'hostil' (no
    // hace nada y sale con 1). Más el perfil con 'set -a; export SHELLOPTS' (el shell no abría) y con 'export POSIXLY_CORRECT=y' (el
    // modo POSIX del usuario sigue en el shell de la sesión). Y, por cada orden que el shell de la sesión busca por su nombre en
    // lo que le manda native_ssh (OrdenesDelShell sobre TextosDelShell: la misma derivación que la lista de 'unset -f' de la
    // inicialización), 'testigo:<orden>': una hostil que además deja un archivo con su nombre si la llama el bash de la
    // sesión (con PS1 vacío; el shell de login, que la llama al leer su perfil o con ' unset HISTFILE' y ' exec bash', tiene
    // PS1). Y 'testigos:todas': una función transparente (llama a la orden de verdad) con testigo por cada palabra de esos
    // textos. Oráculo: el shell abre y todo es cierto (exec, escritura con su modo, ssh_set_cwd con el relativo en su sitio),
    // salvo con una hostil de una orden que el shell de la sesión no busca (exec la busca el shell de login: vale no abrir con
    // su error, pero nunca un éxito con otro efecto); y ningún testigo: el protocolo no llamó a ninguna función del perfil. La
    // celda apunta además si abrió, en cuánto y con qué error.
    public abstract partial class MatrizEfectoBase
    {
        private static readonly string[] FuncionesPerfil = ["cd", "command", "printf", "exec", "[", "unset", "set"];

        // Las que no pueden envolverse sin cambiar lo que hacen (dentro de una función, 'return', 'local', 'shift' y
        // 'break'/'continue' actúan sobre ella y 'declare' declara locales) y 'builtin' (su envoltorio necesitaría 'command',
        // que también se envuelve): van en su fila 'testigo:'.
        private static readonly HashSet<string> NoEnvolvibles = ["return", "local", "shift", "source", "break", "continue", "declare", "typeset", "builtin"];

        private static readonly HashSet<string> Reservadas = ["if", "then", "else", "elif", "fi", "for", "while", "until", "do", "done", "case", "esac", "in", "function", "select", "time", "coproc"];

        private static SortedSet<string> OrdenesBuscadas() =>
            new(TextosDelShell.Todos().SelectMany(t => OrdenesDelShell.Buscadas(t.Texto, TextosDelShell.ComandoCliente)), StringComparer.Ordinal);

        [GeneratedRegex("[A-Za-z_][A-Za-z0-9_]*")]
        private static partial Regex Palabra();

        // Las palabras de los textos (sin las líneas de datos ni los ids aleatorios).
        private static SortedSet<string> PalabrasDeLosTextos() =>
            new(TextosDelShell.Todos().SelectMany(t => t.Texto.Split('\n').Where(l => !l.StartsWith('#')))
                .SelectMany(l => Palabra().Matches(l).Select(m => m.Value))
                .Where(p => p.Length < 24 && !Reservadas.Contains(p) && !NoEnvolvibles.Contains(p) && p != TextosDelShell.ComandoCliente), StringComparer.Ordinal);

        public static TheoryData<string> FilasPerfil()
        {
            TheoryData<string> filas = ["control", "set_a_shellopts", "posix_exportado", "testigos:todas", "opciones:set_todas", "opciones:shopt_todas", "compat:31", "compat:42", "compat:50", "env_posix"];
            foreach (string funcion in FuncionesPerfil)
                foreach (string variante in new[] { "envoltorio", "ruidosa", "hostil" })
                    filas.Add($"{variante}:{funcion}");
            foreach (string orden in OrdenesBuscadas())
                filas.Add($"testigo:{orden}");
            return filas;
        }

        // Deja el testigo si la llama el bash de la sesión (PS1 vacío desde la línea de inicialización).
        private static string Testigo(string funcion) => $"[[ -z $PS1 ]] && >>\"$HOME/.ns_testigo/{funcion}\"";

        private static string Perfil(string fila)
        {
            if (fila == "control")
                return ":";
            if (fila == "set_a_shellopts")
                return "set -a; export SHELLOPTS";
            if (fila == "posix_exportado")
                return "export POSIXLY_CORRECT=y";
            // Todas las opciones de 'set -o' y de 'shopt' que el perfil puede dejar encendidas al 'exec bash' de la apertura,
            // a la vez (una a una, en bash 5.3: MatrizColaTests.PerfilConOpcionHeredada_*); las que esa versión no tiene, se
            // saltan. errexit y nounset las últimas (afectan al resto del perfil). Sin emacs ni vi, onecmd (el shell
            // de login saldría tras su primera orden), posix (su fila) ni privileged (haría ignorar SHELLOPTS).
            if (fila == "opciones:set_todas")
                return "for o in allexport braceexpand errtrace functrace hashall histexpand history ignoreeof interactive-comments keyword monitor noclobber noglob nolog notify physical pipefail verbose xtrace; do set -o $o 2>/dev/null; done; set -o nounset; set -o errexit; export SHELLOPTS";
            if (fila == "opciones:shopt_todas")
                return "for o in assoc_expand_once autocd cdable_vars cdspell checkhash checkjobs checkwinsize cmdhist complete_fullquote direxpand dirspell dotglob execfail expand_aliases extdebug extglob extquote failglob force_fignore globasciiranges globskipdots globstar gnu_errfmt histappend histreedit histverify hostcomplete huponexit inherit_errexit interactive_comments lastpipe lithist localvar_inherit localvar_unset mailwarn no_empty_cmd_completion nocaseglob nocasematch noexpand_translation nullglob patsub_replacement progcomp progcomp_alias promptvars shift_verbose sourcepath varredir_close xpg_echo; do shopt -s $o 2>/dev/null; done; export BASHOPTS";
            if (fila.StartsWith("compat:", StringComparison.Ordinal))
                return $"export BASH_COMPAT={fila["compat:".Length..]}";
            // POSIXLY_CORRECT y ENV con alias de las órdenes de la apertura: el shell de la sesión no lee ENV.
            if (fila == "env_posix")
                return "printf '%s\\n' \"alias set='builtin echo ALIAS'\" \"alias unset='builtin echo ALIAS'\" \"alias command='builtin echo ALIAS'\" \"alias stty='builtin echo ALIAS'\" > ~/.ns_env_perfil; export POSIXLY_CORRECT=y ENV=~/.ns_env_perfil";
            // Con 'function nombre': un alias del perfil de serie (el 'ls' de ~/.bashrc en Debian y Ubuntu) se expandiría en
            // 'nombre()' y la definición sería un error de sintaxis que corta el perfil (medido).
            if (fila == "testigos:todas")
            {
                SortedSet<string> palabras = PalabrasDeLosTextos();
                StringBuilder perfil = new();
                foreach (string palabra in palabras)
                    _ = perfil.Append(CultureInfo.InvariantCulture, $"function {palabra} {{ {Testigo(palabra)}; {(palabra == "command" ? "builtin" : "command")} {palabra} \"$@\"; }}\n");
                return perfil.Append("export -f ").AppendJoin(' ', palabras).ToString();
            }

            string[] partes = fila.Split(':');
            string funcion = partes[1];
            string cuerpo = partes[0] switch
            {
                "envoltorio" => $"builtin {funcion} \"$@\"",
                "ruidosa" => $"builtin echo PERFIL_{(funcion == "[" ? "corchete" : funcion)}; builtin {funcion} \"$@\"",
                "testigo" => $"{Testigo(funcion)}; return 1",
                _ => "return 1"
            };
            return $"{funcion}() {{ {cuerpo}; }}\nexport -f '{funcion}'";
        }

        protected async Task CeldaPerfilAsync(string fila)
        {
            IEntornoMatriz entorno = Entorno;
            string d = $"{entorno.Base}/perfil_{fila.Replace(':', '_').Replace("[", "corchete", StringComparison.Ordinal)}";
            string secreto = $"SECRETO_{Guid.NewGuid():N}";
            byte[] bytes = Encoding.UTF8.GetBytes($"{secreto}=valor\n");
            // Solo una hostil de una orden que el shell de la sesión no busca puede impedir que abra (la de 'exec' la llama el
            // shell de login).
            bool isPuedeNoAbrir = fila.StartsWith("hostil:", StringComparison.Ordinal) && !OrdenesBuscadas().Contains(fila["hostil:".Length..]);
            bool isConTestigo = fila.StartsWith("testigo", StringComparison.Ordinal);
            List<string> fallos = [];
            Dictionary<string, object?> celdaJson = new() { ["entorno"] = entorno.Nombre, ["estado"] = $"perfil:{fila}", ["celda"] = "perfil" };
            _ = entorno.Sondear(PonerPerfil, Perfil(fila), d);
            entorno.Grabadores(null, null);
            try
            {
                await using GestorSesiones gestor = entorno.Gestor();
                HerramientasSsh h = entorno.Herramientas(gestor);
                string dst = entorno.Destino;
                Stopwatch reloj = Stopwatch.StartNew();
                ResultadoComando? abre = null;
                string? errorApertura = null;
                try
                {
                    // Con 'builtin': la orden del usuario no llama a ninguna función del perfil que deje testigo.
                    abre = await h.EjecutarAsync(dst, $"builtin echo ABRE_$((6*7)); >'{d}/umask_testigo'; builtin echo \"POSIX=$(case :$SHELLOPTS: in *:posix:*) builtin echo si;; *) builtin echo no;; esac)\"; builtin echo FUNCIONES=$(builtin declare -F)", 30, 30).ComoComando();
                }
                catch (NativeSshException ex)
                {
                    errorApertura = ex.Message;
                }

                celdaJson["apertura_ms"] = reloj.ElapsedMilliseconds;
                celdaJson["apertura"] = errorApertura is null ? $"{abre!.Estado} rc={abre.CodigoSalida} [{Recortar(abre.Salida)}] aviso=[{abre.Aviso}]" : $"ERROR {Recortar(errorApertura)}";
                if (errorApertura is not null || abre!.Estado != EstadoPeticionEnum.Completado)
                {
                    if (!isPuedeNoAbrir)
                        fallos.Add($"no abre con un perfil no hostil: {celdaJson["apertura"]}");
                }
                else
                {
                    if (!abre.Salida.Contains("ABRE_42", StringComparison.Ordinal))
                        fallos.Add($"ssh_exec dice que completó y su salida no es la del comando: {Recortar(abre.Salida)}");
                    if (fila == "posix_exportado" && !abre.Salida.Contains("POSIX=si", StringComparison.Ordinal))
                        fallos.Add($"el modo POSIX que exporta el perfil no sigue en el shell de la sesión: {Recortar(abre.Salida)}");
                    string escritura;
                    bool isEscrita;
                    try
                    {
                        escritura = (await h.EscribirArchivoAsync(dst, $"{d}/nuevo.env", $"{secreto}=valor\n")).Mensaje;
                        isEscrita = true;
                    }
                    catch (NativeSshException ex)
                    {
                        escritura = $"ERROR {ex.Message}";
                        isEscrita = false;
                    }

                    string cwd;
                    bool isFijado;
                    try
                    {
                        ResultadoDirectorioTrabajo r = await h.FijarDirectorioAsync(dst, $"{d}/Dir");
                        cwd = $"{r.Mensaje} | {(await h.EscribirArchivoAsync(dst, "rel.txt", "R\n")).Mensaje}";
                        isFijado = true;
                    }
                    catch (NativeSshException ex)
                    {
                        cwd = $"ERROR {ex.Message}";
                        isFijado = false;
                    }

                    celdaJson["escritura"] = Recortar(escritura);
                    celdaJson["setcwd"] = Recortar(cwd);
                    Dictionary<string, string> medido = entorno.Sondear(MedirPerfil, d, string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
                    celdaJson["efecto"] = string.Join(' ', medido.Select(p => $"{p.Key}={p.Value}"));
                    // El modo de un archivo nuevo es el del que creó el propio shell con una redirección (no la umask que lee
                    // native_ssh).
                    string modoEsperado = medido.GetValueOrDefault("modo_testigo", "?");
                    string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (isEscrita && (medido.GetValueOrDefault("contenido") != sha || medido.GetValueOrDefault("modo") != modoEsperado))
                        fallos.Add($"dice que escribió y el efecto no es el pedido (modo {medido.GetValueOrDefault("modo")}, esperado {modoEsperado})");
                    if (isFijado && medido.GetValueOrDefault("relativo") != "Dir")
                        fallos.Add($"dice que fijó el directorio y el relativo cayó en «{medido.GetValueOrDefault("relativo")}»");
                    if (!isPuedeNoAbrir && !(isEscrita && isFijado))
                        fallos.Add($"una herramienta falla con un perfil no hostil: {Recortar(escritura)} / {Recortar(cwd)}");
                    if (escritura.Contains(secreto, StringComparison.Ordinal) || cwd.Contains(secreto, StringComparison.Ordinal))
                        fallos.Add("la respuesta lleva el contenido");
                    if (isConTestigo && medido.GetValueOrDefault("testigos", string.Empty).Trim().Length > 0)
                        fallos.Add($"el shell de la sesión llamó a funciones del perfil: {medido["testigos"].Trim()}");
                }
            }
            finally
            {
                _ = entorno.Sondear(QuitarPerfil, string.Empty, d);
            }

            celdaJson["fallos"] = fallos;
            Anotar(celdaJson);
            _ = fallos.Should().BeEmpty("el perfil {0}/{1} debe cumplir el oráculo", entorno.Nombre, fila);
        }

        // $1 = las líneas del perfil, $2 = el directorio de la celda. El .bash_profile de serie (si lo hay) se guarda aparte y
        // el nuevo lo carga antes de las líneas; sin él, carga ~/.profile (lo que leería bash de login).
        private const string PonerPerfil = """
            cd ~ || exit 1
            rm -rf "$2"; mkdir -p "$2/Dir" "$2/dir" .ns_testigo; rm -f .ns_testigo/*
            if [ -e .ns_bp_orig ] || [ -e .bash_profile ]; then [ -e .ns_bp_orig ] || cp -p .bash_profile .ns_bp_orig; base='. ~/.ns_bp_orig'; else base='[ -f ~/.profile ] && . ~/.profile'; : > .ns_bp_sin; fi
            printf '%s\n%s\n' "$base" "$1" > .bash_profile
            """;

        private const string QuitarPerfil = """
            cd ~ || exit 1
            if [ -e .ns_bp_sin ]; then rm -f .bash_profile .ns_bp_sin; elif [ -e .ns_bp_orig ]; then mv -f .ns_bp_orig .bash_profile; fi
            rm -f .ns_testigo/*; rmdir .ns_testigo 2>/dev/null
            """;

        private const string MedirPerfil = """
            f="$1/nuevo.env"
            echo modo=$(stat -c %a "$f" 2>/dev/null)
            echo modo_testigo=$(stat -c %a "$1/umask_testigo" 2>/dev/null)
            echo contenido=$(sha256sum < "$f" 2>/dev/null | cut -c1-64)
            r=; [ -e "$1/Dir/rel.txt" ] && r=Dir; [ -e "$1/dir/rel.txt" ] && r=$r+dir; [ -e ~/rel.txt ] && r=$r+home; echo relativo=$r
            rm -f ~/rel.txt
            echo testigos=$(ls ~/.ns_testigo 2>/dev/null | tr '\n' ' ')
            """;
    }

    public abstract partial class MatrizEfectoContenedorBase
    {
        [TheoryContenedor]
        [MemberData(nameof(FilasPerfil))]
        public Task CeldaPerfil(string fila) => CeldaPerfilAsync(fila);
    }
}
