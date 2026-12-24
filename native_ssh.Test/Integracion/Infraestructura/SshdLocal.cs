using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Arranca pruebas/sshd-local.sh una vez para toda la colección y lo para al terminar. La de por defecto (la colección
    // «sshd local»), con la cuenta de pruebas del entorno (CuentaPruebas) si la hay: el sshd del sistema con otra cuenta
    // que la de quien pasa las pruebas, sin arrancar ni parar nada. Sin ella, y siempre en las instancias con puerto,
    // ForceCommand o líneas de sshd_config propias, un sshd propio en modo usuario con la cuenta de quien las pasa y un home
    // de prueba (modo aislado).
    public sealed class SshdLocal : IDisposable
    {
        // Rastro en el log de sshd (nivel INFO, con ForceCommand) de una petición 'signal' recibida ("refusing to send
        // signal", "no pid for session", "no session N req signal") o de una conexión cortada por un mensaje dirigido a
        // un canal ya liberado ("unknown channel", "nonexistent channel").
        public static readonly string[] LineasSenalODesconexion = ["refusing to send signal", "no pid for session", "req signal", "unknown channel", "nonexistent channel"];

        // La variable con que sshd-local.sh arranca sin confinar (la vista del anfitrión). Solo la pone esta clase.
        internal const string VariableVista = "NATIVE_SSH_SSHD_VISTA_ANFITRION";

        // Lo de /tmp que ven las sesiones del sshd confinado además de TMPDIR, el directorio de estado y el home de prueba
        // (sshd-local.sh: su /tmp es un tmpfs propio): la raíz de los programas de las pruebas (ArnesProgramas.Raiz, con los
        // stubs, los grabadores y los sockets cortos de SocketsUnixCortos), que existe antes que ningún sshd.
        internal const string VariableTmpVisibles = "NATIVE_SSH_SSHD_TMP_VISIBLES";

        private readonly Dictionary<string, string> _entorno;
        private readonly GuardianHomeReal _guardian = GuardianHomeReal.DelUsuario();
        private readonly CuentaPruebas? _cuenta;
        private readonly GuardianHomeCuenta? _guardianCuenta;

        public SshdLocal()
            : this(CuentaPruebas.DelEntorno(), null, null, null, null)
        {
        }

        // Instancia adicional con su propio puerto, directorio de estado, ForceCommand y líneas extra de sshd_config
        // (no toca la de por defecto), siempre en modo aislado. La cuenta de sus sesiones tiene un home de prueba nuevo
        // (HomePruebas) en vez del real del usuario: el guardián comprueba al parar que el home real no cambió.
        // Confinado salvo con isVistaDelAnfitrion (sshd-local.sh): sus sesiones no llegan a los programas privilegiados del
        // anfitrión. La vista del anfitrión (lo de root y de otros usuarios con su dueño, ACL a otros uid, unshare con rangos)
        // solo la piden las pruebas que la necesitan, en el proceso de pruebas con su arnés de programas (ArnesProgramas): el
        // binario lanzado como subproceso no se conecta a un sshd sin confinar (SshdConfinados).
        // entornoExtra: variables más para sshd-local.sh, como las que heredaría del entorno de quien lanza las pruebas (p. ej.
        // SSH_AUTH_SOCK), para probar lo que el script hace con ellas.
        internal SshdLocal(string? puerto, string? directorioEstado, string? forceCommand, string? configuracionExtra = null, bool isVistaDelAnfitrion = false, IReadOnlyDictionary<string, string>? entornoExtra = null)
            : this(null, puerto, directorioEstado, forceCommand, configuracionExtra, isVistaDelAnfitrion, entornoExtra)
        {
        }

        private SshdLocal(CuentaPruebas? cuenta, string? puerto, string? directorioEstado, string? forceCommand, string? configuracionExtra, bool isVistaDelAnfitrion = false, IReadOnlyDictionary<string, string>? entornoExtra = null)
        {
            _cuenta = cuenta;
            DirectorioPruebas = BuscarDirectorioPruebas();
            if (cuenta is not null)
            {
                // El estado (lo que escriben las pruebas para que lo lean las sesiones) en el temporal: la cuenta puede leerlo
                // (0755 y 0644, sin ACL), no escribir en él. Las pruebas que necesitan que la sesión escriba en lo que preparan
                // en C# van en la colección aislada.
                DirectorioEstado = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cuenta_{Guid.NewGuid():N}")).FullName;
                HomePruebas = string.Empty;
                _entorno = cuenta.EntornoScript(DirectorioEstado);
            }
            else
            {
                // La vista del anfitrión, solo para las clases de la lista de docs/pruebas.md (si no, falla antes de arrancar).
                if (isVistaDelAnfitrion)
                    VistaDelAnfitrion.Exigir();
                DirectorioEstado = Path.Combine(DirectorioPruebas, directorioEstado ?? ".estado");
                HomePruebas = Path.Combine(Path.GetTempPath(), $"ns_home_{Guid.NewGuid():N}");
                _entorno = EntornoScript(DirectorioEstado, puerto, forceCommand, configuracionExtra, HomePruebas, isVistaDelAnfitrion);
                foreach ((string clave, string valor) in entornoExtra ?? new Dictionary<string, string>())
                    _entorno[clave] = valor;
            }

            string salida;
            try
            {
                salida = Ejecutar("iniciar");
            }
            catch (Exception ex)
            {
                // Relanza: sshd no arrancó (o su sesión no estaba en el home de prueba, o la cuenta de pruebas no es válida) y
                // xUnit no llamará a Dispose; el home de prueba se borra aquí.
                NativeSsh.Comun.DepuracionInterna.Escribir($"sshd local no arrancó: {ex.GetType().Name}: {ex.Message}");
                BorrarHomePruebas();
                if (cuenta is not null)
                    Directory.Delete(DirectorioEstado, recursive: true);
                throw;
            }

            HomePruebas = File.ReadAllText(Path.Combine(DirectorioEstado, "home_pruebas")).Trim();
            Puerto = int.Parse(salida.Trim().Split('\n')[^1], CultureInfo.InvariantCulture);
            RutaClave = cuenta?.Clave ?? Path.Combine(DirectorioEstado, "cliente_ed25519");
            RutaKnownHosts = cuenta?.KnownHosts ?? Path.Combine(DirectorioEstado, "known_hosts");
            Usuario = cuenta?.Usuario ?? Environment.UserName;
            Host = cuenta?.Host ?? "127.0.0.1";
            if (cuenta is null)
                _maestro = AnotarMaestro();
            if (cuenta is not null)
                _guardianCuenta = new GuardianHomeCuenta(cuenta, HomePruebas);
            else if (IsConfinado)
                SshdConfinados.Registrar(RutaKnownHosts);
            else if (!isVistaDelAnfitrion)
            {
                // Cerrado por defecto: el script tenía que confinarlo o fallar.
                _ = Ejecutar("parar");
                BorrarHomePruebas();
                throw new InvalidOperationException($"El sshd de pruebas arrancó sin confinar ({Path.Combine(DirectorioEstado, "confinado")} no existe) sin que la prueba pidiera la vista del anfitrión: sus sesiones llegarían a los programas privilegiados reales.");
            }
        }

        // Un sshd propio en un puerto de Libre(), en otro si sshd no pudo escuchar en él porque ya estaba en uso
        // (PuertosPruebas.EnPuertoLibre). 'crear' lo construye con el puerto que recibe; el directorio de estado que use se
        // reutiliza en el intento siguiente (iniciar para antes lo que hubiera).
        [SupportedOSPlatform("linux")]
        internal static SshdLocal EnPuertoLibre(Func<string, SshdLocal> crear) =>
            PuertosPruebas.EnPuertoLibre(puerto => crear(puerto.ToString(CultureInfo.InvariantCulture)), IsPuertoTomado, "sshd propio");

        // sshd-local.sh falla con el log de sshd, que lo dice así cuando no puede escuchar porque el puerto está en uso.
        internal static bool IsPuertoTomado(Exception ex, int puerto) =>
            ex is InvalidOperationException && ex.Message.Contains($"Bind to port {puerto.ToString(CultureInfo.InvariantCulture)} on 127.0.0.1 failed: Address already in use.", StringComparison.Ordinal);

        // Si sshd-local.sh lo confinó (y lo comprobó con una sesión): sus sesiones no llegan a sudo, su, pkexec, doas, run0,
        // sudoedit ni systemd-run reales, ni a los sockets de /run (el bus del sistema, el gestor de systemd del usuario), ni al
        // agente, no escriben en el home real y ningún setuid da privilegios.
        public bool IsConfinado => _cuenta is null && File.Exists(Path.Combine(DirectorioEstado, "confinado"));

        // La cuenta de las sesiones: la de pruebas o, en modo aislado, la de quien pasa las pruebas.
        public string Usuario { get; }

        public string Host { get; }

        // Con la cuenta de pruebas no hay sshd propio: ni log, ni maestro, ni sus procesos (son de otra cuenta).
        public bool IsCuentaDePruebas => _cuenta is not null;

        // Lo que recibe sshd-local.sh, siempre explícito para no heredar NATIVE_SSH_DIR_ESTADO, NATIVE_SSH_FORCE_COMMAND ni
        // NATIVE_SSH_SSHD_EXTRA del entorno de quien lanza las pruebas: el directorio de estado es el mismo que lee C# (la
        // clave, known_hosts, el log) y un ForceCommand o unas líneas extra vacías son los valores por defecto del script,
        // que trata una variable vacía como no definida. El puerto solo si se pide uno; si no, el de
        // NATIVE_SSH_PUERTO_PRUEBAS, que sí es del entorno a propósito (el bloque de puertos de cada ejecución).
        // El home de prueba lo pone C# (un directorio nuevo en el temporal de las pruebas) para borrarlo al parar.
        internal static Dictionary<string, string> EntornoScript(string directorioEstado, string? puerto, string? forceCommand, string? configuracionExtra, string homePruebas, bool isVistaDelAnfitrion = false)
        {
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIR_ESTADO"] = directorioEstado,
                ["NATIVE_SSH_FORCE_COMMAND"] = forceCommand ?? string.Empty,
                ["NATIVE_SSH_SSHD_EXTRA"] = configuracionExtra ?? string.Empty,
                ["NATIVE_SSH_HOME_PRUEBAS"] = homePruebas,
                ["NATIVE_SSH_CUENTA_USUARIO"] = string.Empty,
                [VariableVista] = isVistaDelAnfitrion ? "1" : string.Empty,
                [VariableTmpVisibles] = ArnesProgramas.Raiz
            };
            if (puerto is not null)
                entorno["NATIVE_SSH_PUERTO_PRUEBAS"] = puerto;
            return entorno;
        }

        public string DirectorioPruebas { get; }

        // El directorio de la cuenta en passwd que ven las sesiones de este sshd (físico): su HOME, su '~' y donde empiezan
        // los comandos sin ssh_set_cwd. Lo que una prueba compare con «el home» del servidor o busque en él va aquí, no al
        // home real de quien pasa las pruebas.
        public string HomePruebas { get; private set; }
        public string DirectorioEstado { get; }
        public int Puerto { get; }
        public string RutaClave { get; }
        public string RutaKnownHosts { get; }
        public string RutaLog => ExigirAislado(Path.Combine(DirectorioEstado, "sshd.log"));
        public string PidMaestro => File.ReadAllText(ExigirAislado(Path.Combine(DirectorioEstado, "sshd.pid"))).Trim();

        // El maestro con el instante con que arrancó, anotado al arrancar: las señales comprobadas (SenalesComprobadas) solo
        // van a lo que desciende de él mientras siga siendo ese proceso. Solo con el sshd propio.
        private readonly SenalesComprobadas.Maestro? _maestro;

        public SenalesComprobadas.Maestro MaestroAnotado() => _maestro ?? throw new InvalidOperationException("Esta prueba necesita el sshd propio (su maestro): con la cuenta de pruebas va en una colección aislada (ColeccionSshdAislado).");

        private SenalesComprobadas.Maestro AnotarMaestro()
        {
            int pid = CamposPs.Entero(PidMaestro, "pid del maestro", PidMaestro, PidMaestro, Path.Combine(DirectorioEstado, "sshd.pid"));
            return new SenalesComprobadas.Maestro(pid, ProcesosAnotados.InstanteArranque(pid));
        }

        // La ruta por la que esta máquina ve 'ruta' (absoluta) tal como la ven las sesiones de este sshd. Confinado, su /tmp y
        // su /var/tmp son tmpfs propios (sshd-local.sh): lo que una sesión deja en ellos solo se ve por el espacio de nombres
        // de montaje del sshd, /proc/<pid del maestro>/root (su espacio de usuario es de quien pasa las pruebas). Sin
        // confinar (la cuenta de pruebas o la vista del anfitrión), la misma ruta.
        public string RutaEnLasSesiones(string ruta) =>
            !Path.IsPathFullyQualified(ruta) ? throw new ArgumentException($"'{ruta}' no es una ruta absoluta.", nameof(ruta))
            : IsConfinado ? $"/proc/{PidMaestro}/root{ruta}"
            : ruta;

        private string ExigirAislado(string ruta) => _cuenta is null
            ? ruta
            : throw new InvalidOperationException("Esta prueba necesita el sshd propio (su log o sus procesos): con la cuenta de pruebas va en una colección aislada (ColeccionSshdAislado).");

        // Conexiones TCP autenticadas desde que arrancó el sshd.
        public int ConexionesAceptadas() => ContarLineasLog("Accepted publickey");

        // Procesos sshd de las conexiones abiertas: los sshd-session que cuelgan del maestro (el monitor y el que atiende
        // la conexión), sin los procesos de los usuarios. Desde el maestro anotado al arrancar y solo mientras siga siendo ese
        // proceso (ListarDelMaestro): las pruebas les mandan señales.
        public string[] ProcesosDeConexion() =>
            SenalesComprobadas.ListarDelMaestro(MaestroAnotado(), $"desc() {{ for c in $(pgrep -P $1); do case \"$(ps -o comm= -p $c)\" in sshd*) echo $c; desc $c;; esac; done; }}; desc {MaestroAnotado().Pid.ToString(CultureInfo.InvariantCulture)}")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // Todos los procesos que cuelgan ahora del maestro (los sshd de cada conexión, los shells y lo que ejecutan), con su
        // padre y su línea de órdenes. Lo que ya quedó huérfano no está: su padre es otro. Solo mientras el maestro sea el que
        // arrancó (ListarDelMaestro), como ProcesosDeConexion.
        public IReadOnlyList<(int Pid, int Padre, string Orden)> Descendientes()
        {
            List<(int, int, string)> procesos = [];
            string orden = $"desc() {{ for c in $(pgrep -P $1); do ps -o pid=,ppid=,args= -p $c; desc $c; done; }}; desc {MaestroAnotado().Pid.ToString(CultureInfo.InvariantCulture)}";
            string salida = SenalesComprobadas.ListarDelMaestro(MaestroAnotado(), orden);
            foreach (string linea in salida.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                // Un hijo que termina entre pgrep y ps no da ninguna línea; una línea sin pid y ppid, o con un número que no se
                // puede leer o no cabe en int, hace fallar la prueba con el diagnóstico (CamposPs): nunca se salta.
                string[] campos = linea.Trim().Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
                if (campos.Length < 2)
                    throw CamposPs.Diagnostico($"la línea tiene {campos.Length.ToString(CultureInfo.InvariantCulture)} campos (se esperan pid, ppid y args)", string.Empty, linea, salida, orden);
                procesos.Add((CamposPs.Entero(campos[0], "pid", linea, salida, orden), CamposPs.Entero(campos[1], "ppid", linea, salida, orden), campos.Length == 3 ? campos[2].Trim() : string.Empty));
            }

            return procesos;
        }

        // Con la cuenta de pruebas, los procesos de la cuenta (solo las pruebas la usan), con su padre y su línea de órdenes.
        private List<(int Pid, int Padre, string Orden)> ProcesosDeLaCuenta()
        {
            List<(int, int, string)> procesos = [];
            string orden = $"ps -u '{Usuario}' -o pid=,ppid=,args= || true";
            string salida = BashLocal.Ejecutar(orden);
            foreach (string linea in salida.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] campos = linea.Trim().Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
                if (campos.Length < 2)
                    throw CamposPs.Diagnostico($"la línea tiene {campos.Length.ToString(CultureInfo.InvariantCulture)} campos (se esperan pid, ppid y args)", string.Empty, linea, salida, orden);
                procesos.Add((CamposPs.Entero(campos[0], "pid", linea, salida, orden), CamposPs.Entero(campos[1], "ppid", linea, salida, orden), campos.Length == 3 ? campos[2].Trim() : string.Empty));
            }

            return procesos;
        }

        // Una orden en una sesión de la cuenta de pruebas (para lo que solo ella puede hacer con sus procesos o su home).
        private void EnLaCuenta(string orden)
        {
            (int codigo, string salida) = _cuenta!.Ssh(orden);
            if (codigo != 0)
                throw new InvalidOperationException($"La orden en la cuenta de pruebas falló: {salida}");
        }

        // Los procesos que anota la prueba en el servidor: el fichero en el temporal de las pruebas y, con la cuenta de
        // pruebas, que ella pueda escribirlo (0666) y matarlos por una sesión suya.
        public ProcesosAnotados NuevosProcesosAnotados()
        {
            if (_cuenta is null)
                return new ProcesosAnotados();

            string fichero = Path.Combine(Path.GetTempPath(), $"ns_pids_{Guid.NewGuid():N}");
            File.WriteAllText(fichero, string.Empty);
            if (OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("La cuenta de pruebas solo existe con un sshd en Linux.");
            File.SetUnixFileMode(fichero, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
            return new ProcesosAnotados(fichero) { EnviarKill = EnLaCuenta };
        }

        // Manda la señal a los descendientes del maestro cuya línea de órdenes cumple la condición (y, con isConPadre, también
        // a su padre): mata por pid lo que lanzaron las pruebas en este sshd, sin buscarlo en toda la máquina. Con la cuenta
        // de pruebas, entre los procesos de la cuenta y por una sesión suya.
        public void MatarDescendientes(Func<string, bool> isElegido, string senal = "TERM", bool isConPadre = false)
        {
            // El padre solo si está en la misma foto de descendientes del maestro (o es el maestro): si murió entre pgrep y ps,
            // el número sería el del subreaper (el gestor de servicios del usuario). Con la cuenta de pruebas, nunca: el padre
            // de un proceso suyo huérfano es el gestor de servicios de la cuenta.
            if (isConPadre && _cuenta is not null)
                throw new InvalidOperationException("MatarDescendientes con isConPadre necesita el sshd propio: con la cuenta de pruebas el padre puede ser su gestor de servicios.");
            List<int> objetivos = [];
            IReadOnlyList<(int Pid, int Padre, string Orden)> foto = _cuenta is null ? Descendientes() : ProcesosDeLaCuenta();
            HashSet<int> enLaFoto = [.. foto.Select(p => p.Pid)];
            foreach ((int pid, int padre, string orden) in foto)
            {
                if (!isElegido(orden))
                    continue;
                if (isConPadre)
                    objetivos.Add(enLaFoto.Contains(padre) || padre.ToString(CultureInfo.InvariantCulture) == PidMaestro
                        ? padre
                        : throw new InvalidOperationException($"El padre ({padre.ToString(CultureInfo.InvariantCulture)}) de '{orden}' ({pid.ToString(CultureInfo.InvariantCulture)}) no está entre los descendientes del maestro: no se manda nada."));
                objetivos.Add(pid);
            }

            if (objetivos.Count == 0)
                return;
            string kill = $"kill -{senal} {string.Join(' ', objetivos)} 2>/dev/null; true";
            if (_cuenta is null)
                _ = BashLocal.Ejecutar(kill);
            else
                EnLaCuenta(kill);
        }

        public int ContarLineasLog(params string[] textos)
        {
            int total = 0;
            foreach (string linea in File.ReadLines(RutaLog))
                if (Array.Exists(textos, t => linea.Contains(t, StringComparison.Ordinal)))
                    total++;
            return total;
        }

        // Un nombre de usuario que DestinoSsh no admite (p. ej. con '@') es un error que lo dice, no un destino vacío.
        public DestinoSsh Destino
        {
            get
            {
                string texto = $"{Usuario}@{Host}:{Puerto}";
                return DestinoSsh.TryParse(texto, "x", out DestinoSsh destino)
                    ? destino
                    : throw new InvalidOperationException($"El destino del sshd de pruebas no es válido: '{texto}'.");
            }
        }

        public OpcionesNativeSsh Opciones(int maxConexiones = 4) => new()
        {
            RutasIdentidad = [RutaClave],
            EsperaTrasCtrlC = TimeSpan.FromSeconds(1),
            MaxConexionesPorVentana = maxConexiones
        };

        public FabricaConexionSsh Fabrica(OpcionesNativeSsh opciones, string? rutaKnownHosts = null) =>
            new(opciones, new VerificadorHostConocido([rutaKnownHosts ?? RutaKnownHosts]), NullLogger<FabricaConexionSsh>.Instance);

        public SesionShell Sesion(OpcionesNativeSsh? opciones = null)
        {
            opciones ??= Opciones();
            return new SesionShell(Destino, Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);
        }

        // Para el sshd (con sus sesiones), borra el home de prueba y falla si el home real del usuario cambió mientras vivía.
        // Con la cuenta de pruebas, borra lo que dejaron las pruebas en su home y falla si cambió lo que ya había.
        public void Dispose()
        {
            try
            {
                _ = Ejecutar("parar");
            }
            finally
            {
                BorrarHomePruebas();
                if (_cuenta is not null && Directory.Exists(DirectorioEstado))
                    Directory.Delete(DirectorioEstado, recursive: true);
            }

            // Los dos siempre: un fallo en el home de la cuenta no deja sin comprobar el home real.
            List<Exception> fallos = [];
            foreach (Action comprobar in (Action[])[() => _guardianCuenta?.LimpiarYComprobar(), _guardian.Comprobar])
                try
                {
                    comprobar();
                }
                catch (InvalidOperationException ex)
                {
                    // Se junta con el otro y se relanza abajo.
                    fallos.Add(ex);
                }

            if (fallos.Count > 0)
                throw new AggregateException(fallos);
        }

        // Solo el que creó este fixture: un directorio ns_home_* del temporal de las pruebas.
        private void BorrarHomePruebas()
        {
            if (_cuenta is not null)
                return;
            string temporal = Path.GetFullPath(Path.GetTempPath());
            string ruta = Path.GetFullPath(HomePruebas);
            bool isNuestro = Path.GetFileName(ruta).StartsWith("ns_home_", StringComparison.Ordinal)
                && string.Equals(Path.GetDirectoryName(ruta.TrimEnd('/')) + "/", temporal.TrimEnd('/') + "/", StringComparison.Ordinal);
            if (!isNuestro || !Directory.Exists(ruta))
                return;

            // Lo que dejaron las sesiones en su home, a la traza interna: así se ve dónde escribió una prueba que escribió en «el
            // home» (aquí y no en el real).
            List<string> nombres = [];
            foreach (string entrada in Directory.EnumerateFileSystemEntries(ruta))
                nombres.Add(Path.GetFileName(entrada));
            nombres.Sort(StringComparer.Ordinal);
            NativeSsh.Comun.DepuracionInterna.Escribir($"home de prueba {ruta} al parar: {string.Join(", ", nombres)}");
            Directory.Delete(ruta, recursive: true);
        }

        // Bloquea el hilo que la llama mientras dura el script (lo que tarda y en qué clase de hilo, al muestreo: MuestreoPool).
        private string Ejecutar(string accion)
        {
            ProcessStartInfo inicio = new("bash", [Path.Combine(DirectorioPruebas, "sshd-local.sh"), accion])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach ((string clave, string valor) in _entorno)
                inicio.Environment[clave] = valor;
            Stopwatch reloj = Stopwatch.StartNew();
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = proceso.StandardOutput.ReadToEnd();
            proceso.WaitForExit();
            string error = errores.Result;
            MuestreoPool.Anotar($"sshd-local.sh {accion}", reloj.Elapsed);
            return proceso.ExitCode != 0
                ? throw new InvalidOperationException($"sshd-local.sh {accion} falló ({proceso.ExitCode}): {error}")
                : salida;
        }

        internal static string BuscarDirectorioPruebas()
        {
            for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                string candidato = Path.Combine(dir.FullName, "pruebas", "sshd-local.sh");
                if (File.Exists(candidato))
                    return Path.GetDirectoryName(candidato)!;
            }

            throw new InvalidOperationException("No se encontró pruebas/sshd-local.sh.");
        }
    }

    // sshd cuyo login tarda más que el reenvío de la inicialización (2 s), como un bash -l con un perfil lento.
    public sealed class SshdLocalLoginLento : IDisposable
    {
        public const string ForceCommand = "/bin/bash -c 'sleep 3; exec /bin/bash -l'";

        public SshdLocal Sshd { get; } = new(
            PuertosPruebas.PuertoColeccion("NATIVE_SSH_PUERTO_PRUEBAS_LENTO", PuertosPruebas.DesplazamientoLento),
            ".estado-lento",
            ForceCommand);

        public void Dispose() => Sshd.Dispose();
    }

    // sshd con un shell de login cuyo PATH no es el de los canales exec: una granja de /usr/bin sin 'timeout' ni 'rg',
    // más un 'rg' falso y un ejecutable de prueba (ns_sonda_path). Y MaxSessions 2: el shell y un único canal exec a la vez.
    // Con LogLevel DEBUG3: un canal que el servidor rechaza por MaxSessions (visto una vez en una suite completa y sin
    // reproducir en 330 vueltas sueltas ni en 100 con carga) deja en el log cuándo asignó y liberó cada sesión
    // (SesionesDelLog), para que el próximo fallo diga la causa.
    [SupportedOSPlatform("linux")]
    public sealed class SshdLocalRestringido : IDisposable
    {
        // Lo que da ssh_search con el rg falso, que escribe la ruta terminada en NUL como el de verdad con --null.
        public const string LineaRgFalso = "rg_del_login:1:PATH del shell de login";

        public SshdLocalRestringido()
            : this(PuertosPruebas.PuertoColeccion("NATIVE_SSH_PUERTO_PRUEBAS_RESTRINGIDO", PuertosPruebas.DesplazamientoRestringido), ".estado-restringido", Path.Combine(Path.GetTempPath(), $"ns_login_{Guid.NewGuid():N}"))
        {
        }

        // Con su propio puerto, directorio de estado (iniciar para antes el sshd de ese directorio) y granja de binarios.
        // Si sshd no arranca, xUnit no llama a Dispose: la granja se borra aquí.
        internal SshdLocalRestringido(string puerto, string directorioEstado, string directorioLogin)
        {
            DirectorioLogin = GranjaBinarios.Crear(directorioLogin, "timeout", "rg");
            try
            {
                CrearEjecutable("rg", "printf '%s\\0%s\\n' rg_del_login '1:PATH del shell de login'");
                CrearEjecutable("ns_sonda_path", "echo sonda");
                Sshd = new SshdLocal(
                    puerto,
                    directorioEstado,
                    $"/usr/bin/env PATH={DirectorioLogin} /usr/bin/bash --norc --noprofile",
                    "MaxSessions 2\nLogLevel DEBUG3");
            }
            catch (Exception ex)
            {
                // Relanza: sshd no arrancó; la granja de binarios no la borrará nadie más.
                NativeSsh.Comun.DepuracionInterna.Escribir($"el sshd restringido no arrancó: {ex.GetType().Name}: {ex.Message}");
                Directory.Delete(DirectorioLogin, recursive: true);
                throw;
            }
        }

        public SshdLocal Sshd { get; }
        public string DirectorioLogin { get; }

        public void Dispose()
        {
            try
            {
                Sshd.Dispose();
            }
            finally
            {
                if (Directory.Exists(DirectorioLogin))
                    Directory.Delete(DirectorioLogin, recursive: true);
            }
        }

        // Las líneas del log de sshd sobre las sesiones (apertura de canales, asignación y liberación de sesiones, cierres),
        // las últimas 'maximo': para el mensaje de una prueba que falla por un canal rechazado.
        public string SesionesDelLog(int maximo = 120)
        {
            string[] claves = ["Accepted publickey", "server_input_channel_open", "session_new", "session_close", "free: server-session", "rcvd close", "send close", "no more sessions", "open failed", "session_by_channel"];
            List<string> lineas = [];
            foreach (string linea in File.ReadLines(Sshd.RutaLog))
                foreach (string clave in claves)
                    if (linea.Contains(clave, StringComparison.Ordinal))
                    {
                        lineas.Add(linea);
                        break;
                    }

            return string.Join('\n', lineas.Count > maximo ? lineas[^maximo..] : lineas);
        }

        private void CrearEjecutable(string nombre, string cuerpo)
        {
            string ruta = Path.Combine(DirectorioLogin, nombre);
            File.WriteAllText(ruta, $"#!/usr/bin/bash\n{cuerpo}\n");
            ArchivoEjecutable.Reinstalar(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    // sshd con el subsistema sftp (ssh_upload_file y ssh_download_file por sftp; el de por defecto no lo tiene y sirve para la
    // vía de reserva por canales exec). Con el ForceCommand de sshd-local.sh, la petición del subsistema llega al guion con
    // SSH_ORIGINAL_COMMAND = la ruta de sftp-server, que la ejecuta: por eso la ruta real del programa y no internal-sftp.
    // Con la vista del anfitrión (sin confinar, SshdLocal): sus pruebas, en el proceso de pruebas y con su arnés de programas,
    // dan ACL a 'nobody' y simulan sudo con rangos de uid (SudoSimulado), que dentro del confinamiento no se pueden.
    public sealed class SshdLocalSftp : IDisposable
    {
        public SshdLocal Sshd { get; } = new(
            PuertosPruebas.PuertoColeccion("NATIVE_SSH_PUERTO_PRUEBAS_SFTP", PuertosPruebas.DesplazamientoSftp),
            ".estado-sftp",
            null,
            $"Subsystem sftp {RutaSftpServer()}",
            isVistaDelAnfitrion: true);

        public void Dispose() => Sshd.Dispose();

        internal static string RutaSftpServer()
        {
            foreach (string candidato in (string[])["/usr/lib/ssh/sftp-server", "/usr/lib/openssh/sftp-server", "/usr/libexec/openssh/sftp-server", "/usr/libexec/sftp-server"])
                if (File.Exists(candidato))
                    return candidato;

            throw new InvalidOperationException("No se encontró sftp-server en la máquina: las pruebas de transferencia por sftp lo necesitan.");
        }
    }

    [CollectionDefinition(Nombre)]
    public sealed class ColeccionSshdSftp : ICollectionFixture<SshdLocalSftp>
    {
        public const string Nombre = "sshd local con sftp";
    }

    [CollectionDefinition(Nombre)]
    public sealed class ColeccionSshd : ICollectionFixture<SshdLocal>
    {
        public const string Nombre = "sshd local";
    }

    // El sshd propio aislado (con un home de prueba) para las pruebas que miran su log o sus procesos, o los matan o los
    // congelan: con la cuenta de pruebas en el sshd del sistema eso no se puede (el log y los procesos no son de quien pasa
    // las pruebas).
    // Con la vista del anfitrión, como SshdLocalSftp: sus pruebas dan ACL a 'nobody' y simulan sudo con rangos de uid.
    public sealed class SshdLocalAislado : IDisposable
    {
        public SshdLocal Sshd { get; } = new(
            PuertosPruebas.PuertoColeccion("NATIVE_SSH_PUERTO_PRUEBAS_AISLADO", PuertosPruebas.DesplazamientoAislado),
            ".estado-aislado",
            null,
            isVistaDelAnfitrion: true);

        public void Dispose() => Sshd.Dispose();
    }

    [CollectionDefinition(Nombre)]
    public sealed class ColeccionSshdAislado : ICollectionFixture<SshdLocalAislado>
    {
        public const string Nombre = "sshd local aislado";
    }

    [CollectionDefinition(Nombre)]
    public sealed class ColeccionSshdLoginLento : ICollectionFixture<SshdLocalLoginLento>
    {
        public const string Nombre = "sshd local con login lento";
    }

    [CollectionDefinition(Nombre)]
    [SupportedOSPlatform("linux")]
    public sealed class ColeccionSshdRestringido : ICollectionFixture<SshdLocalRestringido>
    {
        public const string Nombre = "sshd local restringido";
    }
}
