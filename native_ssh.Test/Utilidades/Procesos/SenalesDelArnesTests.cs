using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Toda señal que manda la suite, sitio a sitio por su origen. El servidor de las pruebas es esta máquina y los procesos
    // son del usuario: una señal a un pid que la prueba no comprobó como suyo puede caer en el gestor de servicios del usuario
    // (el subreaper que recoge a un huérfano). Esta prueba recorre las fuentes de la suite y de pruebas/ y falla si un
    // fichero manda más o menos señales de las que dice la tabla (un sitio nuevo hay que leerlo y anotarlo con su origen) o
    // si vuelve a sacar un pid de 'ps -o ppid=' (el padre en el momento de señalar). Las líneas de comentario no cuentan.
    public sealed partial class SenalesDelArnesTests
    {
        // Lo que cuenta como un sitio que manda una señal: kill, pkill o killall con una opción, un pid de una variable o de una
        // interpolación, o un trabajo; Process.Kill; killpg o kill() de libc; y el programa kill lanzado sin shell.
        [GeneratedRegex(@"(^|[^A-Za-z_.-])(kill|pkill|killall)(\s+-|\s+""?\$|\s+\{|\s+%)|\.Kill\(|killpg|\bkill\(|(ProcessStartInfo|Process\.Start)\(""(kill|pkill)""", RegexOptions.CultureInvariant)]
        private static partial Regex RegexSenal();

        // El pid del padre sacado en el momento de señalar: con el padre ya muerto, es el subreaper.
        [GeneratedRegex(@"ps\s+(-[A-Za-z]+\s+)*-o\s+ppid=", RegexOptions.CultureInvariant)]
        private static partial Regex RegexPadreDePs();

        // Un kill con el $PPID del shell que lo lanza (el padre en ese momento; en el anfitrión, si el padre murió, el subreaper).
        [GeneratedRegex(@"\bkill\b\s+(-[^\s;|&]+\s+)*\\?""?\$PPID", RegexOptions.CultureInvariant)]
        private static partial Regex RegexKillDelPadre();

        [GeneratedRegex(@"\bclass\s+(\w+)", RegexOptions.CultureInvariant)]
        private static partial Regex RegexClase();

        // Origen de cada clase de sitio.
        private const string PorSuProcess = "un proceso que lanzó la propia prueba, por su Process (Kill)";
        private const string DelSshdPropio = "los procesos de conexión que descienden del maestro del sshd propio (ProcesosDeConexion, Descendientes, pgrep -P desde el maestro, que solo listan con el maestro que arrancó: ListarDelMaestro) o el maestro mismo";
        private const string ASiMismo = "el propio shell o falso a sí mismo ($$, $BASHPID) o a su trabajo (%1), en el servidor de la prueba";
        private const string Contenedor = "dentro de un contenedor de pruebas (su espacio de pids)";
        private const string Comprobada = "comprobada antes de mandarla (SenalesComprobadas, o el instante de arranque anotado en ProcesosAnotados)";
        private const string Texto = "no manda nada: texto que se comprueba o una función kill que lo anula";

        // Tres rutas van partidas en dos textos: CategoriasIntegracionTests lee el código de cada clase y tomaría el nombre de
        // ServidorBashLocal, MontajeAislado o ServidorHttpBinario dentro de una ruta por un uso (un sshd, un unshare o un puerto).
        private static readonly Dictionary<string, (int Sitios, string Origen)> Tabla = new(StringComparer.Ordinal)
        {
            ["native_ssh.Test/Herramientas/Core/InformeEscrituraTests.cs"] = (2, Texto),
            ["native_ssh.Test/Integracion/Archivos/HerramientasArchivoIntegracionTests.ESCRITURASEGURA.cs"] = (1, ASiMismo),
            ["native_ssh.Test/Integracion/Archivos/HerramientasArchivoIntegracionTests.EXCLUSION.cs"] = (4, $"{DelSshdPropio} (la caída); {Comprobada} (el lector, con su instante); {PorSuProcess}"),
            ["native_ssh.Test/Integracion/Archivos/HerramientasArchivoIntegracionTests.INTERRUPCIONES.cs"] = (1, $"{DelSshdPropio} (la caída)"),
            ["native_ssh.Test/Integracion/Arranque/ArranqueSalidaDeErroresCerradaTests.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Integracion/Arranque/ArranqueSoloLecturaTests.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Integracion/Arranque/CierreConServidorCongeladoBinarioTests.Linux.cs"] = (4, DelSshdPropio),
            ["native_ssh.Test/Integracion/Arranque/CierreHttpBinarioTests.Linux.cs"] = (4, DelSshdPropio),
            ["native_ssh.Test/Integracion/Busqueda/BusquedaMontajesTests.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Integracion/Busqueda/ErrorFindLineaLargaScriptTests.cs"] = (1, ASiMismo),
            ["native_ssh.Test/Integracion/Busqueda/ListaQueNoCabeEnLaTuberiaTests.cs"] = (1, ASiMismo),
            ["native_ssh.Test/Integracion/Busqueda/MotoresBusquedaTests.CARRERAS.cs"] = (1, ASiMismo),
            ["native_ssh.Test/Integracion/Busqueda/MotoresBusquedaTests.NOMBRES.cs"] = (4, $"{ASiMismo} (3); no manda nada: un 'kill -0' que solo mira si sigue vivo el rg que el falso acaba de lanzar ($!) (1)"),
            ["native_ssh.Test/Integracion/Busqueda/MotoresBusquedaTests.PLAZOS.cs"] = (2, ASiMismo),
            ["native_ssh.Test/Integracion/CanalesExec/CanalesExecCierreTests.cs"] = (2, DelSshdPropio),
            ["native_ssh.Test/Integracion/CanalesExec/CanalesExecIntegracionTests.cs"] = (1, DelSshdPropio),
            ["native_ssh.Test/Integracion/CanalesExec/CupoCanalesExecTests.cs"] = (2, DelSshdPropio),
            ["native_ssh.Test/Integracion/CanalesExec/EstresCanalesExecTests.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Integracion/CanalesExec/LectoresDeCanalAbandonadosTests.cs"] = (2, DelSshdPropio),
            ["native_ssh.Test/Integracion/CanalesExec/ProgramaExecFuncionesTests.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Integracion/CanalesExec/ProgramaExecTests.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Integracion/Conexion/CaidaConexionIntegracionTests.cs"] = (2, DelSshdPropio),
            ["native_ssh.Test/Integracion/Conexion/NegociacionClaveHostIntegracionTests.cs"] = (2, PorSuProcess),
            ["native_ssh.Test/Integracion/Conexion/ServidorCongeladoTests.cs"] = (10, DelSshdPropio),
            ["native_ssh.Test/Integracion/Contenedor/ContenedorAtributos.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Integracion/Contenedor/ContenedorSudo.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Integracion/Contenedor/Sudo/ContenedorSudoTests.CANCELARPREGUNTA.cs"] = (3, Contenedor),
            ["native_ssh.Test/Integracion/Contenedor/Sudo/ContenedorSudoTests.GEMELOS.cs"] = (1, Contenedor),
            ["native_ssh.Test/Integracion/Contenedor/Sudo/ContenedorSudoTests.HUERFANOS.cs"] = (1, Contenedor),
            ["native_ssh.Test/Integracion/Contenedor/Sudo/ContenedorSudoTests.INTERRUPCIONES.cs"] = (1, Contenedor),
            ["native_ssh.Test/Integracion/Contenedor/Sudo/ContenedorSudoTests.LOGSSINPERMISO.cs"] = (1, Contenedor),
            ["native_ssh.Test/Integracion/Contenedor/Sudo/ContenedorSudoTests.PROGRAMAMUERE.cs"] = (1, $"{Contenedor}: {ASiMismo}"),
            ["native_ssh.Test/Integracion/Contenedor/Sudo/ContenedorSudoTests.SECRETOINTERRUMPIDO.cs"] = (1, $"{Contenedor}: {ASiMismo}"),
            ["native_ssh.Test/Integracion/Contenedor/Sudo/ContenedorSudoTests.SENALCONTRAMPA.cs"] = (1, $"{Contenedor} (el bash del script, por su máscara de señales)"),
            ["native_ssh.Test/Integracion/Contenedor/Sudo/ContenedorSudoTests.SENALES.cs"] = (1, Contenedor),
            ["native_ssh.Test/Integracion/Entrada/EntradaAtascadaTests.cs"] = (6, DelSshdPropio),
            ["native_ssh.Test/Integracion/Entrada/EntradaCaracteresDeControlTests.cs"] = (2, ASiMismo),
            ["native_ssh.Test/Integracion/Entrada/MatrizColaTests.cs"] = (1, Texto),
            ["native_ssh.Test/Integracion/Entrada/VariablesProtocoloTests.cs"] = (2, ASiMismo),
            ["native_ssh.Test/Integracion/GuardarSalida/GuardarSalidaTests.CONSERVACION.cs"] = (2, ASiMismo),
            ["native_ssh.Test/Integracion/GuardarSalida/GuardarSalidaTests.LIMPIEZA.cs"] = (1, ASiMismo),
            ["native_ssh.Test/Integracion/GuardarSalida/GuardarSalidaTests.VERACIDAD.cs"] = (2, ASiMismo),
            ["native_ssh.Test/Integracion/GuardarSalida/TablaCodigoInicial.cs"] = (1, ASiMismo),
            ["native_ssh.Test/Integracion/Infraestructura/ConfinamientoSshdTests.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Integracion/Infraestructura/SshdLocal.cs"] = (1, $"{DelSshdPropio} (MatarDescendientes: el padre, solo si está en la misma foto)"),
            ["native_ssh.Test/Integracion/Infraestructura/SshdLocalTests.cs"] = (6, $"{DelSshdPropio}; {PorSuProcess}"),
            ["native_ssh.Test/Integracion/Logs/LogsRevisionDeltaTests.cs"] = (1, "el proceso de pausa del podman propio de la prueba (su pause.pid, en su directorio), si se llama catatonit"),
            ["native_ssh.Test/Integracion/Logs/LogsRevisionTests.cs"] = (1, "el proceso de pausa del podman propio de la prueba (su pause.pid, en su directorio), si se llama catatonit"),
            ["native_ssh.Test/Integracion/Matriz/MatrizEfectoTests.cs"] = (2, $"{DelSshdPropio} (la celda reconexion en esta máquina); {Contenedor} (la misma celda, \"$PPID\" del shell)"),
            ["native_ssh.Test/Integracion/Sesion/DesconexionCanceladaConSecretoBinarioTests.Linux.cs"] = (3, DelSshdPropio),
            ["native_ssh.Test/Integracion/Sesion/DesconexionCanceladaYDetrasBinarioTests.Linux.cs"] = (6, DelSshdPropio),
            ["native_ssh.Test/Integracion/Sesion/ResetAperturaMaxSessions1BinarioTests.cs"] = (2, DelSshdPropio),
            ["native_ssh.Test/Integracion/Shell/CancelarSinContestarTests.cs"] = (4, $"{Texto}; el bash de la sesión del sshd propio, que ScriptColgar comprueba por su padre antes de cada señal, y el grupo de su terminal"),
            ["native_ssh.Test/Integracion/Shell/CierreShellConSalidaTests.cs"] = (1, DelSshdPropio),
            ["native_ssh.Test/Integracion/Shell/OtroLectorDelTerminalTests.cs"] = (3, $"la cola o la red de la sesión del sshd propio, reconocida por el testigo de sus argumentos (un SIGCHLD); {Texto}"),
            ["native_ssh.Test/Integracion/Shell/PeticionesInternasTests.cs"] = (1, ASiMismo),
            ["native_ssh.Test/Integracion/Shell/ServidorEnSegundoPlanoTests.cs"] = (1, "el grupo del servidor que lanzó la propia prueba en su sesión, y solo si lo que da $!, el servidor y su hijo son de ese mismo grupo"),
            ["native_ssh.Test/Protocolo/Comando/BashProtocoloPrueba.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Protocolo/Comando/CargadorTests.cs"] = (1, ASiMismo),
            ["native_ssh.Test/Protocolo/Comando/ColaCentinelaBashTests.cs"] = (1, Texto),
            ["native_ssh.Test/Protocolo/Comando/ColaFalloMarcadorBashTests.cs"] = (1, Texto),
            ["native_ssh.Test/Sesion/Shell/SesionShellTests.INTERRUPCION.cs"] = (1, Texto),
            ["native_ssh.Test/Sesion/Shell/SesionShellTests.OTROLECTOR.cs"] = (7, Texto),
            ["native_ssh.Test/Sistema/ResolutorEnProcesoTests.Linux.cs"] = (2, $"{PorSuProcess}; {ASiMismo}"),
            ["native_ssh.Test/Utilidades/Falsos/Servidor" + "BashLocal.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Utilidades/Procesos/ClienteMcpBinario.CIERRE.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Utilidades/Procesos/ClienteMcpBinario.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Utilidades/Procesos/Montaje" + "Aislado.cs"] = (1, PorSuProcess),
            ["native_ssh.Test/Utilidades/Procesos/ProcesosAnotados.cs"] = (2, Comprobada),
            ["native_ssh.Test/Utilidades/Procesos/ProcesosAnotadosTests.cs"] = (7, PorSuProcess),
            ["native_ssh.Test/Utilidades/Procesos/SalidaDelBinarioTests.cs"] = (3, ASiMismo),
            ["native_ssh.Test/Utilidades/Procesos/SenalesComprobadas.cs"] = (1, Comprobada),
            ["native_ssh.Test/Utilidades/Procesos/SenalesComprobadasTests.cs"] = (2, PorSuProcess),
            ["native_ssh.Test/Utilidades/Procesos/Servidor" + "HttpBinario.cs"] = (4, $"{PorSuProcess} (también con kill(1) y su pid, sin shell)"),
            ["pruebas/humo-http.sh"] = (2, "el binario que lanzó el propio humo ($! al lanzarlo)"),
            ["pruebas/humo-stdio.sh"] = (2, PorSuProcess),
            ["pruebas/sshd-local.sh"] = (4, DelSshdPropio)
        };

        // Un directorio oculto de pruebas/ (el estado del sshd de otra prueba que corre a la vez, pruebas/.estado-*, que se borra
        // mientras se lee) no es una fuente: un script con una señal dentro no cuenta.
        [Fact]
        public void UnDirectorioOcultoDePruebas_NoEsUnaFuente()
        {
            // Arrange
            string raiz = Raiz();
            string oculto = Directory.CreateDirectory(Path.Combine(raiz, "pruebas", $".estado-senales-{Guid.NewGuid():N}")).FullName;
            string script = Path.Combine(oculto, "sonda.sh");
            File.WriteAllText(script, "kill -TERM \"$pid\"\n");
            try
            {
                // Act
                string[] fuentes = [.. Fuentes(raiz)];

                // Assert
                _ = fuentes.Should().Contain("pruebas/sshd-local.sh", "precondición: se leen los scripts de pruebas/");
                _ = fuentes.Should().NotContain(f => f.Contains("/.estado-senales-", StringComparison.Ordinal));
            }
            finally
            {
                File.Delete(script);
                Directory.Delete(oculto);
            }
        }

        [Fact]
        public void CadaSenalDeLaSuite_TieneSuOrigenEnLaTabla()
        {
            // Arrange
            string raiz = Raiz();

            // Act
            Dictionary<string, List<string>> sitios = Sitios(raiz);

            // Assert
            List<string> distintos = [];
            foreach (string fichero in sitios.Keys.Union(Tabla.Keys).Order(StringComparer.Ordinal))
            {
                int encontrados = sitios.TryGetValue(fichero, out List<string>? lineas) ? lineas.Count : 0;
                int esperados = Tabla.TryGetValue(fichero, out (int Sitios, string Origen) fila) ? fila.Sitios : 0;
                if (encontrados != esperados)
                    distintos.Add($"{fichero}: {encontrados.ToString(CultureInfo.InvariantCulture)} sitios, la tabla dice {esperados.ToString(CultureInfo.InvariantCulture)}\n    {string.Join("\n    ", lineas ?? [])}");
            }

            // Todos en el mensaje, no solo el primero.
            _ = string.Join("\n", distintos).Should().BeEmpty("cada señal de la suite se lee y se anota con su origen; ninguna va a un pid sin comprobar");
        }

        [Fact]
        public void NingunaPrueba_SacaElPidDelPadreDePs()
        {
            // Arrange
            string raiz = Raiz();

            // Act
            List<string> sitios = [.. Fuentes(raiz).SelectMany(f => File.ReadLines(Path.Combine(raiz, f)).Select((l, i) => (f, i, l)))
                .Where(x => !IsComentario(x.l) && RegexPadreDePs().IsMatch(x.l))
                .Select(x => $"{x.f}:{(x.i + 1).ToString(CultureInfo.InvariantCulture)}: {x.l.Trim()}")];

            // Assert
            _ = string.Join("\n", sitios).Should().BeEmpty("el padre en el momento de señalar es el subreaper si ya murió: se anota al arrancar (SenalesComprobadas)");
        }

        // Un kill con $PPID solo dentro de un contenedor (lo que mata con el estado del shell bajo prueba va en contenedores): en un
        // fichero de Integracion/Contenedor o en una clase cuyo nombre lo diga (EntornoMatrizContenedor). En el anfitrión, la orden de
        // matar no pasa por el shell bajo prueba.
        [Fact]
        public void NingunKillConElPadreDelShell_FueraDeUnContenedor()
        {
            // Arrange
            string raiz = Raiz();

            // Act
            List<string> fuera = [];
            foreach (string fichero in Fuentes(raiz))
            {
                string clase = string.Empty;
                int numero = 0;
                foreach (string linea in File.ReadLines(Path.Combine(raiz, fichero)))
                {
                    numero++;
                    if (RegexClase().Match(linea) is { Success: true } declarada && !IsComentario(linea))
                        clase = declarada.Groups[1].Value;
                    bool isContenedor = fichero.Contains("/Integracion/Contenedor/", StringComparison.Ordinal) || clase.Contains("Contenedor", StringComparison.Ordinal);
                    if (!IsComentario(linea) && !isContenedor && RegexKillDelPadre().IsMatch(linea))
                        fuera.Add($"{fichero}:{numero.ToString(CultureInfo.InvariantCulture)} ({clase}): {linea.Trim()}");
                }
            }

            // Assert
            _ = string.Join("\n", fuera).Should().BeEmpty("un kill con $PPID solo dentro de un contenedor");
        }

        // Los sitios de cada fichero: las líneas que casan, sin las de comentario.
        internal static Dictionary<string, List<string>> Sitios(string raiz)
        {
            Dictionary<string, List<string>> sitios = new(StringComparer.Ordinal);
            foreach (string fichero in Fuentes(raiz))
            {
                int numero = 0;
                foreach (string linea in File.ReadLines(Path.Combine(raiz, fichero)))
                {
                    numero++;
                    string texto = linea.TrimStart();
                    if (IsComentario(linea) || !RegexSenal().IsMatch(linea))
                        continue;
                    if (!sitios.TryGetValue(fichero, out List<string>? lista))
                        sitios[fichero] = lista = [];
                    lista.Add($"{numero.ToString(CultureInfo.InvariantCulture)}: {texto}");
                }
            }

            return sitios;
        }

        private static bool IsComentario(string linea)
        {
            string texto = linea.TrimStart();
            return texto.StartsWith("//", StringComparison.Ordinal) || texto.StartsWith('#');
        }

        // Las fuentes de la suite (los .cs de native_ssh.Test, sin bin ni obj, ni esta prueba, que lleva los patrones) y los
        // scripts de pruebas/, relativos a la raíz. Sin los directorios ocultos: en ellos no hay fuentes (git no tiene ninguna),
        // sino el estado de un sshd de otra prueba que corre a la vez (pruebas/.estado-*, con copias de los scripts), que se
        // borra mientras se lee.
        private static IEnumerable<string> Fuentes(string raiz) =>
            Directory.EnumerateFiles(Path.Combine(raiz, "native_ssh.Test"), "*.cs", SinOcultos)
                .Concat(Directory.EnumerateFiles(Path.Combine(raiz, "pruebas"), "*.sh", SinOcultos))
                .Concat(Directory.EnumerateFiles(Path.Combine(raiz, "pruebas"), "*.py", SinOcultos))
                .Select(f => Path.GetRelativePath(raiz, f).Replace('\\', '/'))
                .Where(f => !f.Contains("/bin/", StringComparison.Ordinal) && !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/.", StringComparison.Ordinal) && !f.EndsWith("/SenalesDelArnesTests.cs", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal);

        private static readonly EnumerationOptions SinOcultos = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.Hidden };

        // La raíz del repositorio: el primer directorio hacia arriba con native_ssh.slnx.
        private static string Raiz()
        {
            for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "native_ssh.slnx")))
                    return dir.FullName;
            throw new InvalidOperationException("No se encontró native_ssh.slnx hacia arriba desde las pruebas.");
        }
    }
}
