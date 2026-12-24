using System.Text.Json;
using System.Text.RegularExpressions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // La tabla de efectos de guardarSalida (local con el bash de la máquina y en los contenedores de bash viejo): lo que ve
    // el comando y lo que le pasa al shell, por cada preparación del archivo × 'set -e' de un comando anterior × comando.
    // Lo esperado es lo de un ssh_exec sin guardarSalida: el comando empieza con $? = 0 ('echo "rc=$?"' da rc=0; '(exit)'
    // sale con 0 y lo de detrás sigue, también con 'set -e'), sale con su código y, con 'set -e', 'false' cierra el shell en
    // ese punto ('false; echo SIGUE' no llega al echo: errexit se aplica dentro del comando, no solo a su código).
    // Preparaciones: «sin» (ssh_exec sin guardarSalida, la referencia), «lista» (deja el archivo), «rechaza» (el directorio
    // del shell con 755: marca E), «muere» (SIGKILL), «126» y «127» (no llega a correr). En las cuatro últimas el comando NO
    // se ejecuta (su archivo no aparece en el directorio del shell, que ya existe por un guardarSalida anterior: así un
    // comando que corriera dejaría su archivo), el shell sigue vivo también con 'set -e' y la respuesta es el Error con el
    // motivo (rechazo) o el de un envoltorio sin marcas (muerta o sin correr). La preparación muere o no corre por los
    // grabadores de las rutas medidas de env y bash (ProgramasPrueba.GrabadorEnv/GrabadorBash): el de bash reconoce el
    // script de la preparación y, según el archivo 'modo' de su directorio, se mata con SIGKILL (a sí mismo: "$$") o sale con
    // 126 o 127; todo lo demás lo pasa al bash de verdad. El comando vacío no se puede pedir ('El comando está vacío.'): en
    // su lugar, uno que solo es un comentario. Cada celda, una línea 'TABLA {json}' en la salida de la prueba.
    public static partial class TablaCodigoInicial
    {
        internal static readonly string[] Preparaciones = ["sin", "lista", "rechaza", "muere", "126", "127"];

        internal static readonly string[] Comandos = ["eco", "exit", "false", "false_sigue", "vacio"];

        private static readonly JsonSerializerOptions OpcionesJson = new() { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(), Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        internal static string Texto(string comando) => comando switch
        {
            "eco" => "echo \"rc=$?\"",
            "exit" => "(exit); echo SIGUE",
            "false" => "false",
            "false_sigue" => "false; echo SIGUE",
            "vacio" => "# nada",
            _ => throw new ArgumentOutOfRangeException(nameof(comando), comando, null)
        };

        // Los grabadores: env pasa todo al de verdad; bash, todo menos la preparación (lleva la función __ns_ge) cuando el
        // archivo 'modo' dice otra cosa que «lista».
        internal static string GrabadorEnv(string envReal) => $"#!/bin/sh\nexec '{envReal}' \"$@\"\n";

        internal static string GrabadorBash(string bashReal) => $$"""
            #!/bin/sh
            m=
            read -r m < "${0%/*}/modo"
            case $4 in
              *__ns_ge*)
                case $m in
                  muere) kill -KILL "$$" ;;
                  126) exit 126 ;;
                  127) exit 127 ;;
                esac ;;
            esac
            exec '{{bashReal}}' "$@"

            """.ReplaceLineEndings("\n");

        // sondear: un sh de la cuenta fuera de native_ssh ("$1"... = argumentos), para preparar y medir. grabadores: el
        // directorio de los grabadores (su archivo 'modo').
        internal static async Task<List<string>> CeldaAsync(HerramientasSsh h, string destino, Func<string, string[], string> sondear, string grabadores, string entorno, string preparacion, bool isSetE, string comando, Action<string> anotar)
        {
            List<string> fallos = [];
            string? directorio = null;
            if (preparacion != "sin")
            {
                ResultadoComando previo = await h.EjecutarAsync(destino, "echo PREVIO", 30, 30, guardarSalida: true).ComoComando();
                if (previo.Estado != EstadoPeticionEnum.Completado || previo.Archivo is null)
                    fallos.Add($"el guardarSalida previo no dejó su archivo: {previo.Estado} '{previo.Aviso}'");
                else
                    directorio = previo.Archivo[..previo.Archivo.LastIndexOf('/')];
            }

            ResultadoComando antes = await h.EjecutarAsync(destino, $"export NS_VIVO=1;{(isSetE ? " set -e;" : string.Empty)} echo \"PID=$$\"", 20, 20).ComoComando();
            string pid = PatronPid().Match(antes.Salida).Groups[1].Value;
            if (preparacion == "rechaza" && directorio is not null)
                _ = sondear("chmod 755 \"$1\"", [directorio]);
            if (preparacion is "muere" or "126" or "127")
                _ = sondear("printf '%s\\n' \"$2\" > \"$1\"", [$"{grabadores}/modo", preparacion]);

            ResultadoComando r = await h.EjecutarAsync(destino, Texto(comando), 30, 30, guardarSalida: preparacion != "sin").ComoComando();
            _ = sondear("printf 'lista\\n' > \"$1\"", [$"{grabadores}/modo"]);
            ResultadoComando despues = await h.EjecutarAsync(destino, "echo \"PID=$$ VIVO=${NS_VIVO-} BASH=$BASH_VERSION\"", 30, 30).ComoComando();
            string? archivoCelda = directorio is null ? null : $"{directorio}/{r.Id}.out";
            string contenido = archivoCelda is null ? "-" : sondear("if [ -e \"$1\" ]; then cat \"$1\"; else printf '%s' __NO_EXISTE__; fi", [archivoCelda]);

            bool isPreparada = preparacion is "sin" or "lista";
            bool isCierra = isPreparada && isSetE && comando is "false" or "false_sigue";
            bool isVivo = pid.Length > 0 && despues.Salida.Contains($"PID={pid} VIVO=1 ", StringComparison.Ordinal);
            string salidaEsperada = comando switch { "eco" => "rc=0\n", "exit" or "false_sigue" => "SIGUE\n", _ => string.Empty };
            int codigoEsperado = comando == "false" ? 1 : 0;
            if (isCierra)
            {
                if (isVivo)
                    fallos.Add("con 'set -e' el comando falló y el shell siguió vivo (sin guardarSalida, errexit lo cierra)");
                if (r.Estado == EstadoPeticionEnum.Completado)
                    fallos.Add($"el shell se cerró y la respuesta es Completado (rc={r.CodigoSalida})");
                if ((r.Salida + contenido).Contains("SIGUE", StringComparison.Ordinal))
                    fallos.Add($"con 'set -e' lo que va detrás de 'false' se ejecutó ('{r.Salida}', archivo '{contenido}')");
            }
            else
            {
                if (!isVivo)
                    fallos.Add($"el shell no siguió vivo con su estado (PID={pid} → '{despues.Salida.Trim()}', {despues.Estado} '{despues.Aviso}')");
                if (isPreparada)
                {
                    if ((r.Estado, r.CodigoSalida) != (EstadoPeticionEnum.Completado, codigoEsperado))
                        fallos.Add($"esperado Completado rc={codigoEsperado}, obtenido {r.Estado} rc={r.CodigoSalida} '{r.Aviso}'");
                    if (r.Salida != salidaEsperada)
                        fallos.Add($"salida esperada '{salidaEsperada}', obtenida '{r.Salida}'");
                    if (preparacion == "lista" && contenido != salidaEsperada)
                        fallos.Add($"el archivo tiene '{contenido}' y no '{salidaEsperada}'");
                    if (preparacion == "lista" && r.Archivo != archivoCelda)
                        fallos.Add($"la respuesta da el archivo '{r.Archivo}' y no '{archivoCelda}'");
                }
                else
                {
                    string inicio = preparacion == "rechaza" ? "El comando NO se ejecutó: con guardarSalida=true" : "No se pudo confirmar si el comando se ejecutó";
                    if (r.Estado != EstadoPeticionEnum.Error || r.Aviso?.StartsWith(inicio, StringComparison.Ordinal) != true)
                        fallos.Add($"esperado Error «{inicio}…», obtenido {r.Estado} rc={r.CodigoSalida} '{r.Aviso}'");
                    if (contenido != "__NO_EXISTE__")
                        fallos.Add($"el comando se ejecutó: su archivo existe con '{contenido}'");
                    if ((r.Salida + r.Aviso).Contains("rc=", StringComparison.Ordinal) || (r.Salida + r.Aviso).Contains("SIGUE", StringComparison.Ordinal))
                        fallos.Add($"el comando se ejecutó: la respuesta trae su salida '{r.Salida}'");
                }
            }

            Dictionary<string, object?> celda = new()
            {
                ["entorno"] = entorno,
                ["bash"] = PatronBash().Match(despues.Salida).Groups[1].Value,
                ["preparacion"] = preparacion,
                ["set_e"] = isSetE,
                ["comando"] = comando,
                ["estado"] = r.Estado.ToString(),
                ["rc"] = r.CodigoSalida,
                ["salida"] = r.Salida,
                ["archivo"] = contenido,
                ["vivo"] = isVivo,
                ["aviso"] = r.Aviso is { Length: > 160 } aviso ? aviso[..160] + "…" : r.Aviso,
                ["fallos"] = fallos
            };
            anotar("TABLA " + JsonSerializer.Serialize(celda, OpcionesJson));
            return fallos;
        }

        // Con 'set -x' del usuario, al archivo solo llega la traza del comando (ninguna línea del envoltorio; el protocolo deja
        // PS4 vacío). $LINENO: el shell cuenta las líneas que analiza, y la preparación y el resumen ocupan varias (sus scripts
        // van entre comillas en la línea). bash 5.3 da al comando la línea en que empieza; 4.2, 4.4 y 5.0, la de después de
        // analizar la lista entera, resumen incluido (medido: 5 líneas más). El comando tiene que quedar donde quedaría uno sin
        // guardarSalida con la misma forma: un literal con tantos saltos como la preparación, el comando en un "eval" detrás de
        // '||' y, tras ';', otro literal con los saltos del resumen. Con un ssh_exec así antes y otro después, el de
        // guardarSalida queda justo en medio (lo que avanza cada envío); una línea de más en el envoltorio lo descuadra.
        internal static async Task<List<string>> TrazaYLineaAsync(HerramientasSsh h, string destino, Func<string, string[], string> sondear, Action<string> anotar)
        {
            List<string> fallos = [];
            string envoltorio = SalidaGuardada.Envolver("x", Guid.NewGuid(), Guid.NewGuid(), "id", "/tmp/native_ssh", new RutasShell("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", "500:5", "/usr/bin/sudo", "ana"), "/usr/bin:/bin");
            // El final de la preparación: el primer "eval" del envoltorio (ni la preparación ni la comparación llevan ninguno).
            int corte = envoltorio.IndexOf("\"eval\" ", StringComparison.Ordinal);
            if (corte < 0)
            {
                fallos.Add($"el envoltorio no evalúa el comando con \"eval\": {envoltorio}");
                return fallos;
            }

            int saltos = envoltorio.AsSpan(0, corte).Count('\n');
            int saltosResumen = envoltorio.AsSpan(corte).Count('\n');
            string gemelo = $"false '{new string('\n', saltos)}' || \"eval\" 'echo \"L=$LINENO\"'; : '{new string('\n', saltosResumen)}'";
            ResultadoComando antes = await h.EjecutarAsync(destino, gemelo, 20, 20).ComoComando();
            ResultadoComando linea = await h.EjecutarAsync(destino, "echo \"L=$LINENO\"", 30, 30, guardarSalida: true).ComoComando();
            ResultadoComando despues = await h.EjecutarAsync(destino, gemelo, 20, 20).ComoComando();
            string archivoLinea = linea.Archivo is null ? "-" : sondear("cat \"$1\"", [linea.Archivo]);
            long la = Linea(antes.Salida);
            long lg = Linea(linea.Salida);
            long ld = Linea(despues.Salida);
            if (la < 0 || lg - la != ld - lg || archivoLinea != linea.Salida)
                fallos.Add($"$LINENO: sin guardarSalida {la} y {ld}, con guardarSalida '{linea.Salida}' (archivo '{archivoLinea}'), esperada {(la + ld) / 2.0} ({saltos} saltos en la preparación y {saltosResumen} en el resumen)");

            _ = await h.EjecutarAsync(destino, "set -x", 20, 20).ComoComando();
            ResultadoComando traza = await h.EjecutarAsync(destino, "echo hola", 30, 30, guardarSalida: true).ComoComando();
            string archivoTraza = traza.Archivo is null ? "-" : sondear("cat \"$1\"", [traza.Archivo]);
            if (traza.Estado != EstadoPeticionEnum.Completado || archivoTraza != "echo hola\nhola\n")
                fallos.Add($"con 'set -x' el archivo no es solo la traza del comando y su salida: {traza.Estado} '{archivoTraza}'");
            anotar($"TRAZA antes={la} guardar={lg} despues={ld} archivo='{archivoLinea}' saltos={saltos}+{saltosResumen} traza='{archivoTraza}' fallos={string.Join(" | ", fallos)}");
            return fallos;
        }

        private static long Linea(string salida) => PatronLinea().Match(salida) is { Success: true } m ? long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : -1;

        [GeneratedRegex("L=([0-9]+)")]
        private static partial Regex PatronLinea();

        [GeneratedRegex("PID=([0-9]+)")]
        private static partial Regex PatronPid();

        [GeneratedRegex("BASH=(\\S+)")]
        private static partial Regex PatronBash();

        public static TheoryData<string, bool, string> Filas()
        {
            TheoryData<string, bool, string> filas = [];
            foreach (string preparacion in Preparaciones)
                foreach (bool isSetE in new[] { false, true })
                    foreach (string comando in Comandos)
                        filas.Add(preparacion, isSetE, comando);
            return filas;
        }
    }
}
