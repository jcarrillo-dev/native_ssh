using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Logs
{
    // ssh_logs contra un sshd propio de la prueba con PM2_HOME fijado por SetEnv (los archivos de pm2, sin pm2), el journal de
    // esta máquina (systemd) y los programas que haya aquí (docker no, podman sí): lo que devuelve, los errores veraces, el
    // modo local con su bandeja y su borrado al desconectar, y el destino de solo lectura.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class LogsIntegracionTests : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_logsint_{Guid.NewGuid():N}")).FullName;
        private readonly List<GestorSesiones> _gestores = [];
        private SshdPropio? _sshd;

        private string Pm2Home => Path.Combine(_directorio, "pm2");
        private string Bandeja => Path.Combine(_directorio, "bandeja");

        public Task InitializeAsync()
        {
            string logs = Directory.CreateDirectory(Path.Combine(Pm2Home, "logs")).FullName;
            File.WriteAllText(Path.Combine(logs, "api-out.log"), string.Concat(Enumerable.Range(1, 300).Select(i => $"salida {i:D3}\n")));
            File.WriteAllText(Path.Combine(logs, "api-error.log"), "fallo uno\nfallo ERROR dos\n");
            _ = Directory.CreateDirectory(Bandeja);
            File.SetUnixFileMode(Bandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // Con la vista del anfitrión: systemctl show usa el bus del sistema, que el sshd confinado tapa, y el podman de la
            // sesión confinada no reconoce el proceso de pausa del podman del usuario (lo da por muerto y reescribe su
            // pause.pid, medido). Estas pruebas no lanzan el binario: el sudo que mide el producto es el stub de ArnesProgramas.
            _sshd = new SshdPropio($"SetEnv PM2_HOME={Pm2Home}", isVistaDelAnfitrion: true);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            foreach (GestorSesiones gestor in _gestores)
                await gestor.DisposeAsync();
            _sshd?.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        private string Destino => _sshd!.Sshd.Destino.Clave;

        private (HerramientasSsh Herramientas, GestorSesiones Gestor) Crear(bool isSoloLectura = false)
        {
            DestinosSoloLectura soloLectura = DestinosSoloLectura.Ninguno;
            if (isSoloLectura)
                _ = DestinosSoloLectura.TryParsear("127.0.0.1", out soloLectura, out _).Should().BeTrue();
            OpcionesNativeSsh opciones = _sshd!.Sshd.Opciones() with { RutaBandeja = Bandeja, SoloLectura = soloLectura };
            GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _gestores.Add(gestor);
            return (new HerramientasSsh(gestor, opciones), gestor);
        }

        [Fact]
        public async Task Pm2_LasUltimasLineasDeCadaArchivo()
        {
            // Arrange
            (HerramientasSsh herramientas, _) = Crear();

            // Act
            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "api", lineas: 2);

            // Assert
            _ = texto.Should().StartWith($"ssh_logs de {Destino}: pm2 'api' (")
                .And.Contain($"archivos de pm2 en «{Pm2Home}/logs» (PM2_HOME del entorno de los comandos sin terminal): «api-out.log», «api-error.log»")
                .And.Contain("--- las últimas 2 líneas, de cada archivo (4 recibidas) ---\n==> «api-out.log» <==\nsalida 299\nsalida 300\n==> «api-error.log» <==\nfallo uno\nfallo ERROR dos\n");
        }

        [Fact]
        public async Task Pm2_ConFiltro()
        {
            // Arrange
            (HerramientasSsh herramientas, _) = Crear();

            // Act
            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "api", filtro: "ERROR");

            // Assert
            _ = texto.Should().EndWith("==> «api-out.log» <==\n==> «api-error.log» <==\nfallo ERROR dos\n");
        }

        [Fact]
        public async Task Pm2_AppSinArchivos_DiceQueNoAdivinaLaRuta()
        {
            // Arrange
            (HerramientasSsh herramientas, _) = Crear();

            // Act
            Func<Task> accion = () => herramientas.LeerLogsAsync(Destino, "pm2", "otra");

            // Assert
            _ = (await accion.Should().ThrowAsync<NativeSshException>()).WithMessage("*No hay archivos de log de 'otra' en la ruta por defecto de pm2*native_ssh no la adivina*ssh_read_file*");
        }

        [Fact]
        public async Task Pm2_ConDesde_SeRechazaSinEnviar()
        {
            // Arrange
            (HerramientasSsh herramientas, _) = Crear();

            // Act
            Func<Task> accion = () => herramientas.LeerLogsAsync(Destino, "pm2", "api", desde: "1h");

            // Assert
            _ = (await accion.Should().ThrowAsync<NativeSshException>()).WithMessage("*'desde' no se admite con la fuente pm2*");
        }

        // 'hasta' con pm2 se rechaza sin enviar nada, como 'desde'.
        [Fact]
        public async Task D62_Pm2ConHasta_ErrorSinEnviarNada()
        {
            // Arrange
            (HerramientasSsh herramientas, _) = Crear();

            // Act
            Func<Task> accion = () => herramientas.LeerLogsAsync(Destino, "pm2", "api", hasta: "1h");

            // Assert
            _ = (await accion.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("'hasta' no se admite con la fuente pm2").And.Contain("No se ha enviado nada.");
        }

        // guardarLocal: el archivo está en la bandeja local (logs/<id>.log, 0600 en un directorio 0700), la respuesta lo dice
        // LOCAL con la vista previa, y ssh_disconnect lo borra.
        [Fact]
        public async Task GuardarLocal_ArchivoEnLaBandejaYSeBorraAlDesconectar()
        {
            // Arrange
            (HerramientasSsh herramientas, _) = Crear();

            // Act
            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "api", lineas: 100_000, guardarLocal: true);
            string ruta = texto.Split('\n').Single(l => l.StartsWith("archivo local: ", StringComparison.Ordinal))["archivo local: ".Length..];
            string contenido = await File.ReadAllTextAsync(ruta);
            UnixFileMode permisos = File.GetUnixFileMode(ruta);
            UnixFileMode permisosDirectorio = File.GetUnixFileMode(Path.GetDirectoryName(ruta)!);
            ResultadoAccion desconexion = await herramientas.DesconectarAsync(Destino);

            // Assert
            _ = Path.GetDirectoryName(ruta).Should().Be(Path.Combine(Bandeja, "logs"));
            _ = Path.GetFileName(ruta).Should().MatchRegex("^[0-9a-f]{32}\\.log$");
            _ = permisos.Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            _ = permisosDirectorio.Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _ = contenido.Should().StartWith("==> «api-out.log» <==\nsalida 001\n").And.EndWith("==> «api-error.log» <==\nfallo uno\nfallo ERROR dos\n");
            _ = texto.Should().Contain("archivo LOCAL de la máquina donde corre native_ssh (NO del servidor)").And.Contain("NUNCA pases esa ruta a ssh_read_file ni a ssh_search")
                .And.Contain("302 líneas del log (y 2 cabeceras de archivo)").And.Contain("[vista previa: las últimas líneas]\nsalida 294\nsalida 295\nsalida 296\nsalida 297\nsalida 298\nsalida 299\nsalida 300\n==> «api-error.log» <==\nfallo uno\nfallo ERROR dos\n");
            _ = File.Exists(ruta).Should().BeFalse("ssh_disconnect borra los archivos locales de ssh_logs");
            _ = desconexion.Mensaje.Should().Contain("Se borraron de la bandeja local los 1 archivo(s) de ssh_logs con guardarLocal de esta sesión.");
        }

        // guardarLocal sin 'lineas' y sin desde, hasta ni filtro guarda las últimas 100000
        // (aquí, todas: 302); con un acotador (filtro), todo lo que cae en él; con 'lineas' explícito, las últimas N de cada
        // archivo y, si había más, la respuesta lo dice (se detecta pidiendo una línea de más, que no se guarda).
        [Fact]
        public async Task D62_GuardarLocal_SinAcotador_LasUltimas100000_ConAcotador_Todo_ConLineas_AvisaSiHabiaMas()
        {
            // Arrange
            (HerramientasSsh herramientas, _) = Crear();

            // Act
            string todo = await herramientas.LeerLogsAsync(Destino, "pm2", "api", guardarLocal: true);
            string filtrado = await herramientas.LeerLogsAsync(Destino, "pm2", "api", filtro: "salida", guardarLocal: true);
            string ultimas = await herramientas.LeerLogsAsync(Destino, "pm2", "api", lineas: 5, guardarLocal: true);
            string rutaUltimas = ultimas.Split('\n').Single(l => l.StartsWith("archivo local: ", StringComparison.Ordinal))["archivo local: ".Length..];
            string contenidoUltimas = await File.ReadAllTextAsync(rutaUltimas);

            // Assert
            _ = todo.Should().Contain("--- las últimas 100000 líneas, de cada archivo: guardadas en un archivo LOCAL").And.Contain("302 líneas del log (y 2 cabeceras de archivo)").And.NotContain("TRUNCADO");
            _ = filtrado.Should().Contain("--- todas las líneas que contienen 'salida', de cada archivo: guardadas").And.Contain("300 líneas del log (y 2 cabeceras de archivo)").And.NotContain("TRUNCADO");
            _ = contenidoUltimas.Should().Be("==> «api-out.log» <==\nsalida 296\nsalida 297\nsalida 298\nsalida 299\nsalida 300\n==> «api-error.log» <==\nfallo uno\nfallo ERROR dos\n");
            _ = ultimas.Should().Contain("--- las últimas 5 líneas, de cada archivo: guardadas").And.Contain("7 líneas del log (y 2 cabeceras de archivo)")
                .And.Contain("; TRUNCADO: había más líneas que las 5 pedidas en «api-out.log» y se guardaron sus últimas 5; para revisar más a fondo, repite con desde y hasta o con filtro");
        }

        // Un destino de solo lectura: ssh_logs se permite (systemd, pm2) y podman se rechaza sin enviar nada.
        [Fact]
        public async Task SoloLectura_SePermiteYPodmanSeRechaza()
        {
            // Arrange
            (HerramientasSsh herramientas, _) = Crear(isSoloLectura: true);

            // Act
            string pm2 = await herramientas.LeerLogsAsync(Destino, "pm2", "api", lineas: 1);
            Func<Task> exec = () => herramientas.EjecutarAsync(Destino, "journalctl -n 1");
            Func<Task> podman = () => herramientas.LeerLogsAsync(Destino, "podman", "web");

            // Assert
            _ = pm2.Should().Contain("salida 300");
            _ = await exec.Should().ThrowAsync<NativeSshException>();
            _ = (await podman.Should().ThrowAsync<NativeSshException>()).WithMessage("*podman se rechaza*solo lectura*No se ha enviado nada*");
        }

        // systemd con el journal de esta máquina (depende de ella: systemd como gestor y el acceso de este usuario al journal):
        // la cabecera con el estado de la unidad y, para una que no existe, el aviso.
        [FactRequisito(RequisitoEnum.SystemdEnLaMaquina)]
        public async Task Systemd_EstadoDeLaUnidadYUnidadQueNoExiste()
        {
            // Arrange
            (HerramientasSsh herramientas, _) = Crear();

            // Act
            string journald = await Intento(() => herramientas.LeerLogsAsync(Destino, "systemd", "systemd-journald.service", lineas: 3, desde: "30d"));
            string noExiste = await Intento(() => herramientas.LeerLogsAsync(Destino, "systemd", "ns-no-existe-unidad.service"));

            // En una máquina donde este usuario no puede abrir ningún archivo del journal, el error veraz de permiso.
            if (journald.StartsWith("ERROR: journalctl no pudo abrir ningún archivo del journal", StringComparison.Ordinal))
            {
                _ = noExiste.Should().StartWith("ERROR: journalctl no pudo abrir ningún archivo del journal");
                return;
            }

            // Assert
            _ = journald.Should().Contain("estado de la unidad (systemctl show): LoadState «loaded», ActiveState «active»").And.Contain("--- las últimas 3 entradas, los últimos 30 días (");
            _ = noExiste.Should().Contain("LoadState «not-found»").And.Contain("La unidad 'ns-no-existe-unidad.service' no existe para systemd");
        }

        // docker no está en esta máquina (el oráculo: command -v); podman sí, y un contenedor que no existe da su error veraz.
        [Fact]
        public async Task Contenedores_SinDockerYContenedorQueNoExiste()
        {
            // Arrange
            (HerramientasSsh herramientas, _) = Crear();
            bool isDocker = File.Exists("/usr/bin/docker") || File.Exists("/usr/local/bin/docker");
            bool isPodman = File.Exists("/usr/bin/podman");

            // Act
            string docker = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            string podman = await Intento(() => herramientas.LeerLogsAsync(Destino, "podman", "ns-no-existe-contenedor"));

            // Assert
            if (!isDocker)
                _ = docker.Should().Be("ERROR: docker no está en el PATH del servidor. Para otras fuentes, mira ssh_info. No se ha leído nada.");
            if (isPodman)
                _ = podman.Should().StartWith("ERROR: podman container inspect 'ns-no-existe-contenedor' falló (código «125»)").And.Contain("no such container");
        }

        private static async Task<string> Intento(Func<Task<string>> accion)
        {
            try
            {
                return await accion();
            }
            catch (NativeSshException ex)
            {
                return "ERROR: " + ex.Message;
            }
        }

        [Fact]
        public async Task Info_SeccionDeLogs()
        {
            // Arrange
            (HerramientasSsh herramientas, _) = Crear();

            // Act
            string texto = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_logs", detalle: true);

            // Assert
            _ = texto.Should().Contain("\nssh_logs (recién comprobado, ").And.Contain($"pm2: sí, archivos de log en «{Pm2Home}/logs» (PM2_HOME)").And.Contain("  - ssh_logs no usa sudo");
            _ = texto.Should().Contain(Directory.Exists("/run/systemd/system") ? "systemd: sí" : "systemd: no");
        }
    }
}
