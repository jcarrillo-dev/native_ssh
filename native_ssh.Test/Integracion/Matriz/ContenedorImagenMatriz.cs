using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Integracion.Contenedor;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Integracion.Matriz
{
    // Un contenedor de la matriz arrancado desde una imagen YA construida, sin construir ni borrar ninguna: la imagen de
    // NATIVE_SSH_MATRIZ_IMAGEN_<DISTRO> o, sin ella, la que construye pruebas/contenedor-sudo.sh con el Containerfile de este
    // árbol (si no existe, falla y lo dice). Así la matriz puede correr contra la imagen de otra rama (centos7, o un rocky8
    // con otro Containerfile) sin que el script del árbol la sustituya y borre la que había. El contenedor se llama
    // ns-matriz-<distro>-<puerto> (o con el prefijo de NATIVE_SSH_MATRIZ_PREFIJO), con su propia etiqueta, y publica sshd
    // solo en 127.0.0.1, en el puerto de NATIVE_SSH_MATRIZ_PUERTO_[<VARIANTE>_]<DISTRO> (variables propias: las de los
    // contenedores de la suite, NATIVE_SSH_PUERTO_CONTENEDOR_*, son de otros contenedores que pueden estar arrancados a la vez)
    // o, sin ella, en uno fijo por distribución fuera de los rangos de la suite (PuertoPorDefecto). Mismo montaje que el
    // script: claves en /etc/ns; usuario 'prueba' con su contraseña de serie. variante: otro contenedor de la misma distro
    // (p. ej. "SUDO", el de SudoContrasenaTests).
    [SupportedOSPlatform("linux")]
    public sealed class ContenedorImagenMatriz : IDisposable
    {
        private const string Etiqueta = "io.native-ssh.pruebas=matriz";
        private const string Contrasenas = "contrasena-de-prueba";

        public ContenedorImagenMatriz(string distro, string? variante = null)
        {
            // Como las demás pruebas de contenedores: nunca contra un podman con privilegios (las pruebas dan root dentro del
            // contenedor), ni sin podman, ni con NATIVE_SSH_SIN_CONTENEDORES=1. Sus pruebas se omiten con ese mismo motivo
            // (FactContenedor, TheoryContenedor), pero xUnit construye el fixture de una clase aunque todas sus pruebas se
            // omitan: sin esto arrancaría igual el contenedor.
            if (CondicionContenedor.Omision(null) is { } omision)
                throw new InvalidOperationException(omision);

            Distro = distro;
            string variable = distro.ToUpperInvariant();
            string imagen = Environment.GetEnvironmentVariable($"NATIVE_SSH_MATRIZ_IMAGEN_{variable}") is { Length: > 0 } dada ? dada : ImagenDelArbol(distro);
            if (ServidorContenedor.Podman(["image", "exists", imagen], TimeSpan.FromMinutes(1)).Codigo != 0)
                throw new InvalidOperationException($"No existe la imagen {imagen} (la matriz no construye imágenes: constrúyela con pruebas/contenedor-sudo.sh construir {distro} o da otra en NATIVE_SSH_MATRIZ_IMAGEN_{variable}).");

            string nombrePuerto = $"NATIVE_SSH_MATRIZ_PUERTO_{(variante is null ? string.Empty : variante + "_")}{variable}";
            Puerto = Environment.GetEnvironmentVariable(nombrePuerto) is { Length: > 0 } puerto ? int.Parse(puerto, CultureInfo.InvariantCulture) : PuertoPorDefecto(distro, variante);
            string prefijo = Environment.GetEnvironmentVariable("NATIVE_SSH_MATRIZ_PREFIJO") is { Length: > 0 } p ? p : "ns-matriz";
            Contenedor = $"{prefijo}-{distro}-{Puerto.ToString(CultureInfo.InvariantCulture)}";
            DirectorioEstado = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_mxc_{distro}_{Guid.NewGuid():N}")).FullName;
            string montaje = Directory.CreateDirectory(Path.Combine(DirectorioEstado, "montaje")).FullName;
            Generar(Path.Combine(montaje, "host_ed25519"));
            Generar(RutaClave);
            File.Copy(RutaClave + ".pub", Path.Combine(montaje, "authorized_keys"));
            File.SetUnixFileMode(Path.Combine(montaje, "authorized_keys"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            string[] publica = File.ReadAllText(Path.Combine(montaje, "host_ed25519.pub")).Split(' ');
            File.WriteAllText(RutaKnownHosts, $"[127.0.0.1]:{Puerto.ToString(CultureInfo.InvariantCulture)} {publica[0]} {publica[1]}\n");
            // El host_ed25519 lo lee sshd como root dentro del contenedor (podman rootless: el dueño es root allí).
            // Lo que escribe el contenedor (sshd con -e) va a un archivo de su estado, no al journal del anfitrión.
            (int codigo, _, string errores) = ServidorContenedor.Podman(["run", "--detach", "--rm", "--name", Contenedor, "--label", Etiqueta, "--log-driver=k8s-file", "--log-opt", $"path={Path.Combine(DirectorioEstado, "contenedor.log")}", "--hostname", $"ns-{distro}", "--publish", $"127.0.0.1:{Puerto.ToString(CultureInfo.InvariantCulture)}:22", "--volume", $"{montaje}:/etc/ns:ro", imagen], TimeSpan.FromMinutes(2));
            if (codigo != 0)
                throw new InvalidOperationException($"podman run de {Contenedor} falló ({codigo}): {errores}");
            EsperarBanner();
        }

        public string Distro { get; }
        public int Puerto { get; }
        public string Contenedor { get; }
        public string DirectorioEstado { get; }
        public string Usuario => "prueba";
        public string Contrasena => Contrasenas;
        public string RutaClave => Path.Combine(DirectorioEstado, "cliente_ed25519");
        public string RutaKnownHosts => Path.Combine(DirectorioEstado, "known_hosts");
        public string Destino => $"{Usuario}@127.0.0.1:{Puerto.ToString(CultureInfo.InvariantCulture)}";

        // Los de las sesiones de este contenedor: sudo el del contenedor (no un stub: ArnesProgramas) y los grabadores de las
        // rutas medidas que ponga la matriz en cada celda.
        private readonly ProgramasPrueba _programas = new([], isServidorAjeno: true);

        public void Grabadores(string? env, string? bash)
        {
            _programas.GrabadorEnv = env;
            _programas.GrabadorBash = bash;
        }

        // Como ServidorContenedor.Opciones: CentOS Stream 10 con la espera tras Ctrl+C de serie (pam_faildelay).
        public OpcionesNativeSsh Opciones() => new()
        {
            RutasIdentidad = [RutaClave],
            EsperaTrasCtrlC = Distro == ContenedorSudo.CentOs ? new OpcionesNativeSsh().EsperaTrasCtrlC : TimeSpan.FromSeconds(1),
            MaxConexionesPorVentana = 20,
            ProgramasPrueba = _programas
        };

        public GestorSesiones Gestor()
        {
            OpcionesNativeSsh opciones = Opciones();
            FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([RutaKnownHosts]), NullLogger<FabricaConexionSsh>.Instance);
            return new GestorSesiones(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
        }

        public HerramientasSsh Herramientas(GestorSesiones gestor, TimeSpan timeout) => new(gestor, Opciones()) { TimeoutForzado = timeout };

        // Como root dentro del contenedor (para preparar o medir lo que el usuario no puede ver). "$1"... = argumentos.
        public string Root(string script, params string[] argumentos)
        {
            (int codigo, string salida, string errores) = ServidorContenedor.Podman(["exec", "--user", "0", Contenedor, "sh", "-c", script, "ns", .. argumentos], TimeSpan.FromMinutes(2));
            return codigo != 0
                ? throw new InvalidOperationException($"El script como root en {Contenedor} falló ({codigo}): {errores}\n{script}")
                : salida;
        }

        // Como el usuario de prueba, fuera de native_ssh. "$1"... = argumentos.
        public string ComoUsuario(string script, params string[] argumentos)
        {
            (int codigo, string salida, string errores) = ServidorContenedor.Podman(["exec", "--user", Usuario, "--workdir", $"/home/{Usuario}", Contenedor, "sh", "-c", script, "ns", .. argumentos], TimeSpan.FromMinutes(2));
            return codigo != 0
                ? throw new InvalidOperationException($"El script como {Usuario} en {Contenedor} falló ({codigo}): {errores}\n{script}")
                : salida;
        }

        public void Dispose()
        {
            _ = ServidorContenedor.Podman(["rm", "--force", "--time", "0", Contenedor], TimeSpan.FromMinutes(1));
            foreach (string archivo in Directory.EnumerateFiles(DirectorioEstado, "*", SearchOption.AllDirectories))
                File.Delete(archivo);
            Directory.Delete(Path.Combine(DirectorioEstado, "montaje"));
            Directory.Delete(DirectorioEstado);
        }

        // Fuera de los puertos de la suite (19022-19025, 19088-19091, 24170-24185) y de los de pruebas/contenedor-sudo.sh
        // (25312-25392).
        private static int PuertoPorDefecto(string distro, string? variante) => (variante is null ? 25402 : 25412) + distro switch
        {
            "debian" => 0,
            "centos" => 1,
            "alpine" => 2,
            "rocky8" => 3,
            "ubuntu2004" => 4,
            "centos7" => 5,
            _ => throw new ArgumentOutOfRangeException(nameof(distro), distro, null)
        };

        // El nombre que daría pruebas/contenedor-sudo.sh (nombre_imagen): el hash del Containerfile y del sshd_config.
        private static string ImagenDelArbol(string distro)
        {
            string raiz = SshdLocal.BuscarDirectorioPruebas();
            byte[] datos = [.. File.ReadAllBytes(Path.Combine(raiz, "contenedor", $"Containerfile.{distro}")), .. File.ReadAllBytes(Path.Combine(raiz, "contenedor", "sshd_config"))];
            return $"localhost/native-ssh-pruebas-{distro}:{Convert.ToHexStringLower(SHA256.HashData(datos))[..12]}";
        }

        private static void Generar(string ruta)
        {
            (int codigo, _, string errores) = ServidorContenedor.Ejecutar("ssh-keygen", ["-q", "-t", "ed25519", "-N", string.Empty, "-C", "native-ssh-matriz", "-f", ruta], TimeSpan.FromMinutes(1));
            if (codigo != 0)
                throw new InvalidOperationException($"ssh-keygen falló ({codigo}): {errores}");
        }

        // Como 'responde' del script: el banner de sshd prueba que escucha (con pasta, el puerto acepta antes de que haya nadie).
        private void EsperarBanner()
        {
            DateTime tope = DateTime.UtcNow + TimeSpan.FromSeconds(30);
            while (true)
            {
                try
                {
                    using TcpClient cliente = new();
                    cliente.ReceiveTimeout = 2000;
                    cliente.Connect("127.0.0.1", Puerto);
                    byte[] banner = new byte[4];
                    int leidos = 0;
                    using NetworkStream flujo = cliente.GetStream();
                    while (leidos < 4 && flujo.Read(banner, leidos, 4 - leidos) is int n and > 0)
                        leidos += n;
                    if (leidos == 4 && banner.AsSpan().SequenceEqual("SSH-"u8))
                        return;
                }
                catch (SocketException)
                {
                }
                catch (IOException)
                {
                }

                if (DateTime.UtcNow > tope)
                    throw new TimeoutException($"sshd no respondió en {Contenedor}.");
                Thread.Sleep(100);
            }
        }
    }
}
