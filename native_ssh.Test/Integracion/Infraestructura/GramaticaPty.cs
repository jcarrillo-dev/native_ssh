using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // La gramática de lo que C# manda al terminal del shell del usuario: en el shell de la sesión solo se
    // evalúan órdenes entre comillas ("eval", "trap" - DEBUG, "kill", "exit", "command"/"builtin" "cd") y programas por una
    // ruta absoluta entre comillas (las medidas al abrir, con su grafía), con 'env -i' delante de cualquier otro programa (un
    // proceso limpio); las únicas expansiones son "$?", "$$", "$PPID", "${__NS_TESTIGO-}" y "${BASHPID-}", entre comillas dobles (la línea de
    // la red solo vale como su plantilla exacta, PlantillaRed; las de la apertura, como las suyas, PlantillasApertura); la
    // única sustitución de órdenes es la de E,
    // "$( ( <ruta> … ) … )"; operadores, '(( 0 ))', '(( 1 ))', '(( $? == N ))', '(( $? != N ))' (el de guardarSalida) y
    // redirecciones a /dev/null o a descriptores.
    // Nada más: ni 'command'/'builtin' sin comillas ni seguidos de otra orden, ni palabras reservadas, ni asignaciones, ni
    // funciones, ni '$((', ni '~', ni '$HOME', ni otra variable. Lo que va entre comillas simples es dato (el script de un
    // proceso limpio), salvo el argumento de "eval" y el valor de PROMPT_COMMAND, que el shell evalúa: se revisan igual. En ese
    // valor, y solo en él, valen además las dos piezas con que la red vacía el prompt (ConstructorComando.VaciarPrompt). El
    // texto del cliente en ssh_exec (el argumento de "eval" que es exactamente él) no es del protocolo y no se revisa; lo que
    // lo envuelve (guardarSalida) sí. Las líneas '#…' son comentarios para bash (centinelas, carga y datos que leen los
    // procesos limpios); la carga de E se decodifica y su texto evaluado se revisa.
    internal static partial class GramaticaPty
    {
        internal sealed record Violacion(string Origen, string Sitio, string Regla, string Fragmento)
        {
            public override string ToString() => $"[{Origen}] {Sitio}: {Regla} «{Recortar(Fragmento, 160)}»";
        }

        private static readonly HashSet<string> Reservadas = ["if", "then", "else", "elif", "fi", "for", "while", "until", "do", "done", "case", "esac", "in", "function", "select", "time", "{", "}", "[[", "]]", "!", "coproc"];
        private static readonly HashSet<string> OrdenesPermitidas = ["eval", "trap", "kill", "exit"];
        private static readonly HashSet<string> Expansiones = ["$?", "$$", "$PPID", "${__NS_TESTIGO-}", "${BASHPID-}"];
        // La línea de la red (ConstructorComando.EscribirRed): la asignación del array, su "readonly", R2C (asignaciones
        // en subshells, "export" en modo POSIX y env por su ruta en una tubería) y la comprobación en un proceso limpio. Solo
        // vale tal cual, como plantilla exacta (no relaja ninguna regla general): grupo 'g', el texto de la red (entre comillas
        // simples), que el shell evalúa en cada prompt y se revisa entero con la gramática; 'e0', 'e1', 'e2', 'b', las rutas de env y bash con
        // su grafía; el script de la comprobación es dato de un proceso limpio.
        [GeneratedRegex("""^#[0-9a-f]{32}\n\( PROMPT_COMMAND= \) 2>/dev/null && PROMPT_COMMAND=\('(?<g>(?:[^']|'\\'')*)'\); "readonly" PROMPT_COMMAND; \( \( __NS_TESTIGO= \) 2>/dev/null \|\| \( PROMPT_COMMAND= \) 2>/dev/null \|\| "(?<e0>/[./A-Za-z0-9_+-]*)" NS_RO=1; POSIXLY_CORRECT=y; "export" __NS_TESTIGO PROMPT_COMMAND 2>/dev/null; "(?<e1>/[./A-Za-z0-9_+-]*)" NS_FIN=1 \) \| "(?<e2>/[./A-Za-z0-9_+-]*)" -i "(?<b>/[./A-Za-z0-9_+-]*)" --norc --noprofile -c '(?:[^']|'\\'')*' x "\$\$" "\$PPID" "\$\{__NS_TESTIGO-\}" "\$\{#PROMPT_COMMAND\[@\]\}" "\$\{PROMPT_COMMAND-\}"\n$""")]
        private static partial Regex PlantillaRed();

        [GeneratedRegex("^#[0-9a-f]{32}([:./=!].*)?$")]
        private static partial Regex LineaDeDatos();

        [GeneratedRegex("^##[0-9a-f]{32}$")]
        private static partial Regex LineaCentinelaRed();

        [GeneratedRegex(@"^\s*(0|1|\$\? == [0-9]+|\$\? != [0-9]+)\s*$")]
        private static partial Regex AritmeticaPermitida();

        // Lo que vacía el prompt, en el texto de la red: si PS1 o PS0 tienen texto, y sus dos asignaciones sin valor. Bash lee ese texto
        // otra vez en cada prompt, con los alias que haya dejado un comando: un alias no puede llevar el nombre de ninguna de las dos
        // piezas; el de una palabra reservada ('[['), sí.
        private const string AritmeticaDelPrompt = " ${PS1:+1}${PS0:+1}0 ";
        private static readonly HashSet<string> AsignacionesDelPrompt = ["PS1=", "PS0="];

        [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*=")]
        private static partial Regex Asignacion();

        [GeneratedRegex("^/[A-Za-z0-9_./+-]*$")]
        private static partial Regex Ruta();

        // El archivo de guardarSalida, en la forma exacta que compone SalidaGuardada.Envolver:
        // <prefijo>-<usuario>/<id del shell>/<id de la petición>.out, con el prefijo de OpcionesNativeSsh.PrefijoGuardado
        // ('/tmp/native_ssh'; las pruebas lo cambian de directorio, siempre terminado en '/native_ssh').
        [GeneratedRegex("^/(?:[^/']+/)*native_ssh-[A-Za-z0-9._@-]+/[0-9a-f]{32}/[0-9a-f]{32}\\.out$")]
        private static partial Regex ArchivoGuardado();

        // Toda una escritura: sus violaciones, vacía si cumple.
        internal static List<Violacion> Comprobar(SesionShell.EscrituraEnum? origen, ReadOnlySpan<byte> bytes, string? comandoCliente)
        {
            List<Violacion> violaciones = [];
            string nombre = origen?.ToString() ?? "SinOrigen";
            if (origen == SesionShell.EscrituraEnum.Tecleado)
                return violaciones;

            if (origen is null)
            {
                violaciones.Add(new Violacion(nombre, "desconocido", "escritura al terminal que nadie compuso (ni Componer ni ssh_input)", Encoding.UTF8.GetString(bytes)));
                return violaciones;
            }

            if (origen == SesionShell.EscrituraEnum.CtrlC)
            {
                if (bytes.Length != 1 || bytes[0] != 3)
                    violaciones.Add(new Violacion(nombre, "CtrlC", "no es solo Ctrl+C", Encoding.UTF8.GetString(bytes)));
                return violaciones;
            }

            // Ninguna línea que compone C# pasa de lo que admite una línea del terminal en modo canónico: el terminal la
            // cortaría y bash esperaría el resto (pasaba con un bash en una ruta larga).
            foreach (Range linea in bytes.Split((byte)'\n'))
                if (linea.End.GetOffset(bytes.Length) - linea.Start.GetOffset(bytes.Length) > ConstructorComando.MaxBytesLineaTerminal)
                    violaciones.Add(new Violacion(nombre, "longitud", $"línea de más de {ConstructorComando.MaxBytesLineaTerminal} bytes", Encoding.UTF8.GetString(bytes[linea])));

            // Ni mide un múltiplo de 64 si puede llevar otra detrás: en algunos núcleos, quien la lee se lleva también la siguiente, que suele ser
            // de otro proceso (ConstructorComando.EscribirLineaDelShell). Detrás de la última de estas tres no va nada hasta que da su marcador;
            // detrás de la de inicialización y la de recuperación puede ir su reenvío.
            bool isSinReenvio = origen is SesionShell.EscrituraEnum.CapturaPath or SesionShell.EscrituraEnum.Rutas or SesionShell.EscrituraEnum.Red;
            foreach (Range linea in bytes.Split((byte)'\n'))
            {
                int fin = linea.End.GetOffset(bytes.Length);
                int largo = fin - linea.Start.GetOffset(bytes.Length);
                if (largo > 0 && largo % 64 == 0 && !(isSinReenvio && fin >= bytes.Length - 1))
                    violaciones.Add(new Violacion(nombre, "múltiplo", $"línea de {largo} bytes, múltiplo de 64, que puede llevar otra detrás", Encoding.UTF8.GetString(bytes[linea])));
            }

            string texto = Encoding.UTF8.GetString(bytes);
            if (origen == SesionShell.EscrituraEnum.Red)
            {
                Match red = PlantillaRed().Match(texto);
                if (!red.Success || !Normalizar(red.Groups["e0"].Value).EndsWith("/env", StringComparison.Ordinal) || !Normalizar(red.Groups["e1"].Value).EndsWith("/env", StringComparison.Ordinal) || !Normalizar(red.Groups["e2"].Value).EndsWith("/env", StringComparison.Ordinal))
                {
                    violaciones.Add(new Violacion(nombre, "red", "la línea de la red no es su plantilla", texto));
                    return violaciones;
                }

                Revisar(red.Groups["g"].Value.Replace("'\\''", "'", StringComparison.Ordinal), new Contexto(nombre, "red", comandoCliente, violaciones) { IsRed = true }, 0, isSoloRutas: false);
                return violaciones;
            }

            // Las de la apertura, clase B: solo su plantilla exacta (PlantillasApertura).
            if (origen is SesionShell.EscrituraEnum.Inicializacion or SesionShell.EscrituraEnum.ReenvioInicializacion or SesionShell.EscrituraEnum.Sincronizacion or SesionShell.EscrituraEnum.CapturaPath or SesionShell.EscrituraEnum.Rutas)
            {
                if (!PlantillasApertura.Cumple(origen.Value, texto))
                    violaciones.Add(new Violacion(nombre, $"apertura:{nombre}", "la línea de apertura no es su plantilla exacta", texto));
                return violaciones;
            }

            Contexto contexto = new(nombre, nombre, comandoCliente, violaciones);
            StringBuilder carga = new();
            string? nonce = null;
            foreach (string linea in texto.Split('\n'))
            {
                if (LineaDeDatos().IsMatch(linea) || LineaCentinelaRed().IsMatch(linea))
                {
                    if (linea.Length > 34 && linea[33] == ':')
                    {
                        nonce ??= linea[1..33];
                        _ = carga.Append(linea.AsSpan(34));
                    }

                    continue;
                }

                if (linea.Length > 0)
                    Revisar(linea, contexto, 0, isSoloRutas: false);
            }

            if (carga.Length > 0)
                RevisarCarga(carga.ToString(), nonce!, contexto);
            return violaciones;
        }

        // '<esperado>\n<nonce>\n<cd>\n<nonce>\n<texto evaluado>\n<nonce>' (ConstructorComando.EscribirComando): el 'cd' (vacío
        // sin directorio) y el texto los evalúa el shell de la sesión y se revisan los dos.
        private static void RevisarCarga(string base64, string nonce, Contexto contexto)
        {
            string carga;
            try
            {
                carga = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            }
            catch (FormatException)
            {
                contexto.Anotar("carga", "la carga de E no es base64", base64);
                return;
            }

            string separador = "\n" + nonce + "\n";
            int inicio = carga.IndexOf(separador, StringComparison.Ordinal);
            if (inicio < 0 || !carga.EndsWith("\n" + nonce, StringComparison.Ordinal))
            {
                contexto.Anotar("carga", "la carga no tiene la forma de EscribirComando", carga);
                return;
            }

            string resto = carga[(inicio + separador.Length)..^(nonce.Length + 1)];
            int segundo = resto.IndexOf(separador, StringComparison.Ordinal);
            if (segundo < 0)
            {
                contexto.Anotar("carga", "la carga no tiene la forma de EscribirComando", carga);
                return;
            }

            Revisar(resto[..segundo], contexto, 0, isSoloRutas: false);
            Revisar(resto[(segundo + separador.Length)..], contexto, 0, isSoloRutas: false);
        }

        private sealed record Contexto(string Origen, string SitioBase, string? ComandoCliente, List<Violacion> Violaciones)
        {
            // La raíz del texto que se está revisando (el argumento de un "eval"), para saber de qué constructor de C# es.
            public string Raiz { get; set; } = string.Empty;

            // La orden simple que se está leyendo lleva la redirección de guardarSalida (Lector.LeerRedireccion): solo vale tras
            // el "eval" del texto del cliente (RevisarOrden).
            public bool IsRedireccionGuardado { get; set; }

            // El texto es el de la red del prompt, el único que puede vaciar PS1 y PS0.
            public bool IsRed { get; init; }

            public void Anotar(string sitio, string regla, string fragmento) => Violaciones.Add(new Violacion(Origen, sitio, regla, fragmento));

            public void Violar(string regla, string fragmento) => Anotar(Sitio(regla, fragmento), regla, fragmento);

            // Qué constructor de C# compuso el texto (por su firma).
            private string Sitio(string regla, string fragmento)
            {
                string r = Raiz;
                if (r.Contains("__NSG", StringComparison.Ordinal))
                    return "SalidaGuardada";
                if (r.Contains("__NS_CWDOK_", StringComparison.Ordinal))
                    return "ComandoCambioCwd";
                if (r.Contains("__NS_CWD_", StringComparison.Ordinal) && r.Contains("ruta=", StringComparison.Ordinal))
                    return "ScriptValidacionDirectorio";
                if (r.Contains("__NS_CWD=", StringComparison.Ordinal))
                    return "PrefijoDirectorio";
                if (r.StartsWith("(\ncommand cd / ", StringComparison.Ordinal))
                {
                    bool isEnvoltorio = regla.Contains("env sin -i", StringComparison.Ordinal) || regla.Contains("programa de env", StringComparison.Ordinal) || fragmento.StartsWith("\"builtin\"", StringComparison.Ordinal);
                    if (isEnvoltorio)
                        return "TryResolverEnvoltorio";
                    bool isModo = fragmento.Contains("umask", StringComparison.Ordinal) || fragmento.Contains("$((", StringComparison.Ordinal) || fragmento.Contains("0666", StringComparison.Ordinal);
                    return isModo ? "ModoPorUmask" : "PrefijoEnvoltorio";
                }

                return r.Length == 0 ? SitioBase : $"{SitioBase}:otro";
            }
        }

        // Un texto que el shell de la sesión analiza y ejecuta. isSoloRutas: dentro de "$( )" solo puede ir un proceso limpio.
        private static void Revisar(string texto, Contexto contexto, int profundidad, bool isSoloRutas)
        {
            if (profundidad > 8)
            {
                contexto.Violar("anidamiento de más", texto);
                return;
            }

            Lector lector = new(texto);
            try
            {
                while (!lector.IsFin)
                {
                    lector.SaltarBlancos();
                    if (lector.IsFin)
                        break;
                    char c = lector.Actual;
                    if (c is '\n' or ';')
                    {
                        lector.Avanzar(1);
                        continue;
                    }

                    if (lector.Empieza("&&") || lector.Empieza("||"))
                    {
                        lector.Avanzar(2);
                        continue;
                    }

                    if (c == '|')
                    {
                        lector.Avanzar(lector.Empieza("|&") ? 2 : 1);
                        continue;
                    }

                    if (c == '&')
                    {
                        contexto.Violar("'&' (segundo plano)", lector.Resto);
                        lector.Avanzar(1);
                        continue;
                    }

                    if (c == '#')
                    {
                        lector.SaltarComentario();
                        continue;
                    }

                    if (lector.Empieza("(("))
                    {
                        string aritmetica = lector.LeerHasta("((", "))");
                        if (!AritmeticaPermitida().IsMatch(aritmetica) && !(contexto.IsRed && aritmetica == AritmeticaDelPrompt))
                            contexto.Violar("aritmética distinta de '(( 0 ))', '(( 1 ))', '(( $? == N ))' o '(( $? != N ))'", $"(({aritmetica}))");
                        lector.LeerRedireccionesDetras(contexto);
                        continue;
                    }

                    if (c is '(' or ')')
                    {
                        lector.Avanzar(1);
                        if (c == ')')
                            lector.LeerRedireccionesDetras(contexto);
                        continue;
                    }

                    List<Palabra> palabras = lector.LeerOrdenSimple(contexto);
                    RevisarOrden(palabras, contexto, profundidad, isSoloRutas);
                }
            }
            catch (FormatException ex)
            {
                contexto.Violar($"no analizable ({ex.Message})", lector.Resto);
            }
        }

        private static void RevisarOrden(List<Palabra> palabras, Contexto contexto, int profundidad, bool isSoloRutas)
        {
            if (palabras.Count == 0)
                return;

            foreach (Palabra palabra in palabras)
                RevisarExpansiones(palabra, contexto, profundidad);

            Palabra primera = palabras[0];
            if (contexto.IsRedireccionGuardado)
            {
                contexto.IsRedireccionGuardado = false;
                if (!(primera.Literal == "eval" && primera.IsCitada && palabras.Count == 2 && palabras[1].Literal is { } cliente && cliente == contexto.ComandoCliente))
                    contexto.Violar("redirección al archivo de guardarSalida fuera del \"eval\" del texto del cliente", Unir(palabras));
            }

            if (!primera.IsCitada && Asignacion().IsMatch(primera.Crudo))
            {
                if (!contexto.IsRed || !palabras.All(p => AsignacionesDelPrompt.Contains(p.Crudo)))
                    contexto.Violar("asignación en el shell de la sesión", Unir(palabras));
                return;
            }

            if (!primera.IsCitada && palabras.Count > 1 && palabras[1].Crudo.StartsWith("()", StringComparison.Ordinal))
            {
                contexto.Violar("definición de función", primera.Crudo);
                return;
            }

            if (!primera.IsCitada)
            {
                string literal = primera.Literal ?? primera.Crudo;
                string regla = literal is "command" or "builtin" ? $"'{literal}' sin comillas"
                    : Reservadas.Contains(literal) ? $"palabra reservada '{literal}'"
                    : Ruta().IsMatch(literal) ? "ruta sin comillas"
                    : $"orden sin ruta medida '{literal}'";
                contexto.Violar(regla, Unir(palabras));
                return;
            }

            if (primera.Literal is null)
            {
                contexto.Violar("orden que sale de una expansión", primera.Crudo);
                return;
            }

            string orden = primera.Literal;
            if (Ruta().IsMatch(orden))
            {
                RevisarProceso(palabras, contexto);
                return;
            }

            if (isSoloRutas)
            {
                contexto.Violar("dentro de '$( )' solo un proceso limpio por su ruta", Unir(palabras));
                return;
            }

            if (orden is "command" or "builtin")
            {
                if (palabras.Count < 2 || palabras[1].Literal != "cd" || !palabras[1].IsCitada)
                    contexto.Violar($"\"{orden}\" con otra orden que \"cd\"", Unir(palabras));
                return;
            }

            if (!OrdenesPermitidas.Contains(orden))
            {
                contexto.Violar($"orden entre comillas no permitida '{orden}'", Unir(palabras));
                return;
            }

            switch (orden)
            {
                case "eval":
                    RevisarEval(palabras, contexto, profundidad);
                    break;
                case "trap":
                    if (Unir(palabras[1..]) != "- DEBUG")
                        contexto.Violar("\"trap\" distinto de '- DEBUG'", Unir(palabras));
                    break;
                case "kill":
                    if (Unir(palabras[1..]) != "-s KILL \"$$\"")
                        contexto.Violar("\"kill\" distinto de '-s KILL \"$$\"'", Unir(palabras));
                    break;
                case "exit":
                    if (Unir(palabras[1..]) != "1")
                        contexto.Violar("\"exit\" distinto de '1'", Unir(palabras));
                    break;
                default:
                    break;
            }
        }

        // "eval" '<texto>' (se revisa, salvo si es el texto del cliente) o "eval" "$( … )" (la salida de E: la sustitución ya
        // se revisó como proceso limpio).
        private static void RevisarEval(List<Palabra> palabras, Contexto contexto, int profundidad)
        {
            if (palabras.Count != 2)
            {
                contexto.Violar("\"eval\" con más de un argumento", Unir(palabras));
                return;
            }

            Palabra argumento = palabras[1];
            if (argumento.Literal is null)
            {
                if (!argumento.IsSoloSustitucion)
                    contexto.Violar("\"eval\" de un texto que no es literal ni la salida de E", argumento.Crudo);
                return;
            }

            if (argumento.Literal == contexto.ComandoCliente)
                return;

            string raiz = contexto.Raiz;
            if (profundidad == 0)
                contexto.Raiz = argumento.Literal;
            Revisar(argumento.Literal, contexto, profundidad + 1, isSoloRutas: false);
            contexto.Raiz = raiz;
        }

        // Un programa por su ruta: si es env, tiene que llevar -i y el programa que lanza, por su ruta entre comillas.
        private static void RevisarProceso(List<Palabra> palabras, Contexto contexto)
        {
            string ruta = Normalizar(palabras[0].Literal!);
            if (!ruta.EndsWith("/env", StringComparison.Ordinal))
                return;

            bool isLimpio = false;
            int i = 1;
            while (i < palabras.Count && palabras[i].Literal is { } opcion && opcion.StartsWith('-'))
            {
                isLimpio |= opcion == "-i";
                i += opcion == "-u" ? 2 : 1;
            }

            // El entorno del proceso limpio: asignaciones literales entre comillas ('PATH=…', 'HOME=…'), que pone C#.
            while (isLimpio && i < palabras.Count && palabras[i].IsCitada && palabras[i].Literal is { } asignacion && Asignacion().IsMatch(asignacion))
                i++;

            if (!isLimpio)
                contexto.Violar("env sin -i (el programa hereda el entorno del shell)", Unir(palabras));
            if (i >= palabras.Count || !palabras[i].IsCitada || palabras[i].Literal is not { } programa || !Ruta().IsMatch(programa))
                contexto.Violar("programa de env sin su ruta medida entre comillas", Unir(palabras));
        }

        private static void RevisarExpansiones(Palabra palabra, Contexto contexto, int profundidad)
        {
            foreach (Parte parte in palabra.Partes)
                switch (parte.Tipo)
                {
                    case TipoParteEnum.Expansion:
                        bool isPermitida = Expansiones.Contains(parte.Texto);
                        if (parte.Texto.Contains("HOME", StringComparison.Ordinal))
                            contexto.Violar("$HOME", parte.Texto);
                        else if (!isPermitida)
                            contexto.Violar($"expansión no permitida {parte.Texto}", palabra.Crudo);
                        else if (!parte.IsEnComillas)
                            contexto.Violar($"expansión sin comillas {parte.Texto}", palabra.Crudo);
                        break;
                    case TipoParteEnum.Aritmetica:
                        contexto.Violar("$(( ))", palabra.Crudo);
                        break;
                    case TipoParteEnum.Sustitucion:
                        if (!parte.IsEnComillas)
                            contexto.Violar("$( ) sin comillas", palabra.Crudo);
                        Revisar(parte.Texto, contexto, profundidad + 1, isSoloRutas: true);
                        break;
                    case TipoParteEnum.Acentos:
                        contexto.Violar("sustitución con acentos graves", palabra.Crudo);
                        break;
                    case TipoParteEnum.Tilde:
                        contexto.Violar("~", palabra.Crudo);
                        break;
                    case TipoParteEnum.Patron:
                        contexto.Violar("patrón sin comillas", palabra.Crudo);
                        break;
                    case TipoParteEnum.Texto:
                    default:
                        break;
                }
        }

        private static string Normalizar(string ruta)
        {
            string anterior;
            do
            {
                anterior = ruta;
                ruta = ruta.Replace("/./", "/", StringComparison.Ordinal).Replace("//", "/", StringComparison.Ordinal);
            }
            while (ruta != anterior);
            return ruta;
        }

        private static string Unir(List<Palabra> palabras) => string.Join(' ', palabras.Select(p => p.Crudo));

        private static string Recortar(string texto, int maximo)
        {
            string linea = texto.ReplaceLineEndings("⏎");
            return linea.Length <= maximo ? linea : string.Concat(linea.AsSpan(0, maximo), "…");
        }

        internal enum TipoParteEnum
        {
            Texto,
            Expansion,
            Aritmetica,
            Sustitucion,
            Acentos,
            Tilde,
            Patron
        }

        internal sealed record Parte(TipoParteEnum Tipo, string Texto, bool IsEnComillas);

        // Una palabra: su texto crudo, sus partes y, si no lleva expansiones, su valor literal (sin comillas).
        internal sealed class Palabra
        {
            public string Crudo { get; set; } = string.Empty;

            public List<Parte> Partes { get; } = [];

            // Algún trozo entre comillas (la palabra entera no se toma como orden sin comillas).
            public bool IsCitada { get; set; }

            public string? Literal => Partes.All(p => p.Tipo == TipoParteEnum.Texto) ? string.Concat(Partes.Select(p => p.Texto)) : null;

            // La palabra es solo "$( … )".
            public bool IsSoloSustitucion => Partes.Count == 1 && Partes[0] is { Tipo: TipoParteEnum.Sustitucion, IsEnComillas: true };
        }
    }
}
