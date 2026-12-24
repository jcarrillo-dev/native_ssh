using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor
{
    // Servidores con sudo REAL en contenedores podman rootless (pruebas/contenedor-sudo.sh): Debian estable, Alpine y la
    // familia Red Hat (CentOS Stream 10 y UBI 9), con un usuario con contraseña y la configuración de sudo de serie de cada
    // distribución. Cada distribución se arranca la
    // primera vez que una prueba la pide (si todas las pruebas de la colección se omiten, no se arranca nada) y se para al
    // terminar la colección.
    [SupportedOSPlatform("linux")]
    public sealed class ContenedorSudo : IDisposable
    {
        public const string Debian = "debian";
        public const string Alpine = "alpine";
        public const string SinBash = "sinbash";
        public const string CentOs = "centos";
        public const string Ubi = "ubi";

        // Herramientas de GNU (coreutils con 'cp --attributes-only' y 'mv -T', grep con -P, util-linux): Debian y la familia
        // Red Hat (coreutils-single). Alpine usa las de busybox.
        public static bool IsGnu(string distro) => distro is Debian or CentOs or Ubi;

        private readonly Dictionary<string, ServidorContenedor> _servidores = [];
        private readonly Lock _candado = new();

        // isSftp: otro contenedor de la misma distro con el subsistema sftp (NATIVE_SSH_CONTENEDOR_SFTP; ssh_upload_file y
        // ssh_download_file por sftp). Sin él, los contenedores no tienen sftp (la vía de reserva por exec).
        public ServidorContenedor Servidor(string distro, bool isSftp = false)
        {
            string clave = isSftp ? distro + "-sftp" : distro;
            lock (_candado)
            {
                if (!_servidores.TryGetValue(clave, out ServidorContenedor? servidor))
                {
                    servidor = new ServidorContenedor(distro, isSftp);
                    _servidores[clave] = servidor;
                }

                return servidor;
            }
        }

        public void Dispose()
        {
            lock (_candado)
            {
                foreach (ServidorContenedor servidor in _servidores.Values)
                    servidor.Dispose();
                _servidores.Clear();
            }
        }
    }

    // Un contenedor arrancado: destino SSH, claves y órdenes como root dentro del contenedor.
    [SupportedOSPlatform("linux")]
    public sealed class ServidorContenedor : IDisposable
    {
        private readonly Dictionary<string, string> _entorno = [];

        internal ServidorContenedor(string distro, bool isSftp = false)
        {
            Distro = distro;
            DirectorioPruebas = SshdLocal.BuscarDirectorioPruebas();
            string sufijo = isSftp ? "-sftp" : string.Empty;
            DirectorioEstado = Path.Combine(DirectorioPruebas, $".estado-contenedor-{distro}{sufijo}");
            // El script deja el estado en NATIVE_SSH_DIR_ESTADO si está definida: se le pasa siempre el directorio que se
            // lee aquí, para no heredar la del entorno exterior (con ella, las tres distribuciones compartirían directorio).
            _entorno["NATIVE_SSH_DIR_ESTADO"] = DirectorioEstado;
            string? puerto = Environment.GetEnvironmentVariable($"NATIVE_SSH_PUERTO_CONTENEDOR_{distro.ToUpperInvariant()}{(isSftp ? "_SFTP" : string.Empty)}");
            if (puerto is not null)
                _entorno["NATIVE_SSH_PUERTO_CONTENEDOR"] = puerto;
            else if (isSftp)
                _entorno["NATIVE_SSH_PUERTO_CONTENEDOR"] = PuertoSftpPorDefecto(distro);
            if (isSftp)
                _entorno["NATIVE_SSH_CONTENEDOR_SFTP"] = "1";

            string salida = Script(["iniciar", distro], TimeSpan.FromMinutes(10));
            Puerto = int.Parse(salida.Trim().Split('\n')[^1], CultureInfo.InvariantCulture);
            Contenedor = File.ReadAllText(Path.Combine(DirectorioEstado, "contenedor")).Trim();
            Usuario = File.ReadAllText(Path.Combine(DirectorioEstado, "usuario")).Trim();
            Contrasena = File.ReadAllText(Path.Combine(DirectorioEstado, "contrasena")).Trim();
        }

        public string Distro { get; }
        public string DirectorioPruebas { get; }
        public string DirectorioEstado { get; }
        public int Puerto { get; }
        public string Contenedor { get; }
        public string Usuario { get; }
        public string Contrasena { get; }
        public string RutaClave => Path.Combine(DirectorioEstado, "cliente_ed25519");
        public string RutaKnownHosts => Path.Combine(DirectorioEstado, "known_hosts");
        public string Destino => $"{Usuario}@127.0.0.1:{Puerto.ToString(CultureInfo.InvariantCulture)}";
        public bool IsDebian => Distro == ContenedorSudo.Debian;
        public bool IsGnu => ContenedorSudo.IsGnu(Distro);

        // Primer directorio del secure_path de serie de sudo: /usr/local/bin en Debian y Alpine; /sbin (enlace a /usr/sbin) en
        // la familia Red Hat.
        public string DirectorioSecurePath => Distro is ContenedorSudo.CentOs or ContenedorSudo.Ubi ? "/usr/sbin" : "/usr/local/bin";

        // EsperaTrasCtrlC: 1 s (más rápido que los 5 s de serie), salvo en CentOS Stream 10, que usa los de serie: su
        // /etc/pam.d/system-auth lleva 'pam_faildelay.so delay=2000000' y sudo, interrumpido con Ctrl+C mientras pide la
        // contraseña, tarda en salir de 1 a 3 s (240 muestras: de 1,07 a 2,79 s); con 5 s, el reenvío de la recuperación sale a
        // 3,3 s. La imagen de UBI 9 no lo lleva y sale al momento.
        public OpcionesNativeSsh Opciones() => new()
        {
            RutasIdentidad = [RutaClave],
            EsperaTrasCtrlC = Distro == ContenedorSudo.CentOs ? new OpcionesNativeSsh().EsperaTrasCtrlC : TimeSpan.FromSeconds(1),
            MaxConexionesPorVentana = 20,
            // Un contenedor: el sudo del contenedor, no un stub (ArnesProgramas).
            ProgramasPrueba = ArnesProgramas.ServidorAjeno
        };

        // envolver: un decorador de la fábrica real (p. ej. uno que anota los canales o los rechaza).
        public GestorSesiones Gestor(OpcionesNativeSsh? opciones = null, Func<IFabricaConexion, IFabricaConexion>? envolver = null)
        {
            opciones ??= Opciones();
            FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([RutaKnownHosts]), NullLogger<FabricaConexionSsh>.Instance);
            return new GestorSesiones(envolver is null ? fabrica : envolver(fabrica), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
        }

        public HerramientasSsh Herramientas(GestorSesiones gestor, TimeSpan? timeout = null) => new(gestor, Opciones()) { TimeoutForzado = timeout };

        // Ejecuta 'script' con sh como root (real) dentro del contenedor. "$1"... = argumentos. Devuelve stdout tal cual.
        public string Root(string script, params string[] argumentos)
        {
            (int codigo, string salida, string errores) = RootConCodigo(script, argumentos);
            return codigo != 0
                ? throw new InvalidOperationException($"El script como root en {Contenedor} falló ({codigo}): {errores}\n{script}")
                : salida;
        }

        public (int Codigo, string Salida, string Errores) RootConCodigo(string script, params string[] argumentos) =>
            Podman(["exec", "--user", "0", Contenedor, "sh", "-c", script, "ns", .. argumentos], TimeSpan.FromMinutes(2));

        // Como el usuario de prueba, fuera de native_ssh (para preparar archivos suyos o retener un candado).
        public string ComoUsuario(string script, params string[] argumentos)
        {
            (int codigo, string salida, string errores) = Podman(["exec", "--user", Usuario, "--workdir", $"/home/{Usuario}", Contenedor, "sh", "-c", script, "ns", .. argumentos], TimeSpan.FromMinutes(2));
            return codigo != 0
                ? throw new InvalidOperationException($"El script como {Usuario} en {Contenedor} falló ({codigo}): {errores}\n{script}")
                : salida;
        }

        // Lanza 'script' como root en segundo plano dentro del contenedor (p. ej. un flock que retiene un candado); el
        // proceso local de podman exec vive mientras dure el script.
        public Process RootEnSegundoPlano(string script, params string[] argumentos)
        {
            ProcessStartInfo inicio = new("podman", ArgumentosPodman(["exec", "--user", "0", Contenedor, "sh", "-c", script, "ns", .. argumentos]))
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            TemporalPruebas.ConElTemporalDeQuienLanza(inicio);
            return Process.Start(inicio)!;
        }

        public void Dispose() => _ = Script(["parar", Distro], TimeSpan.FromMinutes(1));

        // Junto a los de por defecto sin sftp de pruebas/contenedor-sudo.sh (25352, 25362, 25312 y 25322).
        private static string PuertoSftpPorDefecto(string distro) => distro switch
        {
            ContenedorSudo.Debian => "25355",
            ContenedorSudo.CentOs => "25315",
            ContenedorSudo.Ubi => "25325",
            _ => "25365"
        };

        private string Script(string[] argumentos, TimeSpan limite)
        {
            (int codigo, string salida, string errores) = Ejecutar("bash", [Path.Combine(DirectorioPruebas, "contenedor-sudo.sh"), .. argumentos], limite, _entorno);
            return codigo != 0
                ? throw new InvalidOperationException($"contenedor-sudo.sh {string.Join(' ', argumentos)} falló ({codigo}): {errores}")
                : salida;
        }

        // podman sin sus eventos: con el registro de eventos de serie (journald), cada 'podman exec' deja dos líneas en el journal
        // del anfitrión ('exec' y 'exec_died'), unas 10 000 por suite (medido), y el journal tiene tope: rotaba la historia del
        // usuario y las líneas que el oráculo de la suite tiene que ver. Lo que dicen los contenedores va a su propio archivo
        // (--log-driver=k8s-file en los 'podman run' de las pruebas).
        internal static readonly string[] SinEventos = ["--events-backend=none"];

        // 'podman exec' sin anotar la orden en la base de datos de podman, si el instalado lo ofrece. Es una para todos los
        // contenedores del usuario y cada orden escribe en ella varias veces: con varias pasadas a la vez, unas esperan a otras
        // (medido: de 2,2 s por orden a 0,35). El código, la salida y lo que sobrevive al matar podman con KILL son los mismos.
        // Con TERM no: sin sesión, podman no se lo pasa a la orden de dentro, que sigue.
        private static readonly Lazy<string[]> SinSesion = new(() =>
            Ejecutar("podman", [.. SinEventos, "exec", "--help"], TimeSpan.FromMinutes(1)).Salida.Contains("--no-session", StringComparison.Ordinal) ? ["--no-session"] : []);

        private static string[] ArgumentosPodman(string[] argumentos) =>
            argumentos[0] == "exec" ? [.. SinEventos, "exec", .. SinSesion.Value, .. argumentos[1..]] : [.. SinEventos, .. argumentos];

        internal static (int Codigo, string Salida, string Errores) Podman(string[] argumentos, TimeSpan limite) =>
            Ejecutar("podman", ArgumentosPodman(argumentos), limite);

        internal static (int Codigo, string Salida, string Errores) Ejecutar(string programa, string[] argumentos, TimeSpan limite, Dictionary<string, string>? entorno = null)
        {
            ProcessStartInfo inicio = new(programa, argumentos)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            // podman y los scripts que lo lanzan (contenedor-sudo.sh), con el TMPDIR de quien lanzó las pruebas.
            TemporalPruebas.ConElTemporalDeQuienLanza(inicio);
            if (entorno is not null)
                foreach ((string clave, string valor) in entorno)
                    inicio.Environment[clave] = valor;

            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            Task<string> salida = proceso.StandardOutput.ReadToEndAsync();
            if (!proceso.WaitForExit(limite))
            {
                proceso.Kill(entireProcessTree: true);
                throw new TimeoutException($"{programa} {string.Join(' ', argumentos)} no terminó en {limite.TotalSeconds:0} s.");
            }

            proceso.WaitForExit();
            return (proceso.ExitCode, salida.Result, errores.Result);
        }
    }

    [CollectionDefinition(Nombre)]
    [SupportedOSPlatform("linux")]
    public sealed class ColeccionContenedores : ICollectionFixture<ContenedorSudo>
    {
        public const string Nombre = "contenedores con sudo real";
    }
}
