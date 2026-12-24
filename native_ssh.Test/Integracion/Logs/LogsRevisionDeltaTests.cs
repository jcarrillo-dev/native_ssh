using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Logs
{
    // Casos de ssh_logs (P1 a P7 son los nombres de cada caso en esta clase). P1: docker es una función exportada que llama a
    // podman y el directorio de trabajo tiene un ELF llamado docker. P2: el PATH del canal de la cabecera no es el del cuerpo
    // (el shell se abre entre los dos y los canales exec pasan al PATH del login). P3: una copia del ELF de podman llamada
    // docker. En todos, SOLO LECTURA: nada debe ejecutar podman (que escribe en su almacén). El almacén va a un directorio de la
    // prueba (XDG_*), nunca al del usuario. P4: el recuento de guardarLocal cortado. P5: la guardia de una sesión frente a otro
    // proceso. P2b prueba el cuerpo (la P2 la para ya la cabecera); P6, el fallo cerrado de la comprobación de las marcas; P7,
    // la guardia con el bloqueo de .NET desactivado.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "IAsyncLifetime.")]
    public sealed partial class LogsRevisionDeltaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // Sin «podman» en la ruta: el socket de la sonda no debe parecer el de podman.
        private static readonly string Raiz = Path.GetTempPath();
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Raiz, $"d{Guid.NewGuid():N}"[..9])).FullName;
        private readonly List<GestorSesiones> _gestores = [];
        private SshdPropio? _sshd;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            foreach (GestorSesiones gestor in _gestores)
                await gestor.DisposeAsync();
            _sshd?.Dispose();
            MatarPausa();
            Directory.Delete(_directorio, recursive: true);
        }

        private string Destino => _sshd!.Sshd.Destino.Clave;

        private HerramientasSsh Crear(string configuracion, string? forceCommand = null)
        {
            _sshd ??= new SshdPropio(configuracion, forceCommand);
            _ = DestinosSoloLectura.TryParsear("127.0.0.1", out DestinosSoloLectura soloLectura, out _).Should().BeTrue();
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = Path.Combine(_directorio, "bandeja"), SoloLectura = soloLectura };
            GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _gestores.Add(gestor);
            return new HerramientasSsh(gestor, opciones);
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

        private string Dir(string nombre)
        {
            string ruta = Directory.CreateDirectory(Path.Combine(_directorio, nombre)).FullName;
            File.SetUnixFileMode(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return ruta;
        }

        private static void Ejecutable(string ruta, string contenido)
        {
            File.WriteAllText(ruta, contenido);
            ArchivoEjecutable.Reinstalar(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        private static SocketsUnixCortos SocketDocker(out string ruta)
        {
            SocketsUnixCortos sockets = new();
            ruta = sockets.Escuchar("d.sock");
            return sockets;
        }

        private string Almacen(string datos) => string.Join('\n', Directory.EnumerateFileSystemEntries(datos, "*", SearchOption.AllDirectories)
            .Where(e => !e.StartsWith(Path.Combine(datos, "fish"), StringComparison.Ordinal)).Order());

        private void MatarPausa()
        {
            string pausa = Path.Combine(_directorio, "run", "libpod", "tmp", "pause.pid");
            if (File.Exists(pausa) && int.TryParse(File.ReadAllText(pausa).Trim(), out int pid))
            {
                string comm = File.Exists($"/proc/{pid}/comm") ? File.ReadAllText($"/proc/{pid}/comm").Trim() : string.Empty;
                salida.WriteLine($"proceso de pausa de podman {pid} ({comm})");
                // Solo el de esta prueba: se llama catatonit y arrancó cuando podman escribió su pause.pid (un pid reutilizado no).
                if (comm == "catatonit" && NativeSsh.Test.Utilidades.Procesos.ProcesosAnotados.IsArrancadoCercaDe(pid, File.GetLastWriteTimeUtc(pausa), TimeSpan.FromSeconds(5)))
                    System.Diagnostics.Process.GetProcessById(pid).Kill();
            }
        }

        // P1: 'docker' es una función exportada (BASH_FUNC_docker%%, como un 'export -f docker' del .bashrc) que llama a podman.
        // command -v docker da «docker» (el nombre de la función) y la cabecera hace readlink -f relativo al directorio de
        // trabajo: si ahí hay un ELF llamado docker (p. ej. ssh_set_cwd /usr/bin), cuenta como binario y la cabecera ejecuta
        // 'docker container inspect', que es la función, que es podman.
        [Fact]
        public async Task P1_FuncionDocker_ConElfEnElDirectorio_NoEjecutaPodmanEnSoloLectura()
        {
            string elf = Dir("elf");
            File.Copy("/usr/bin/true", Path.Combine(elf, "docker"));
            string run = Dir("run");
            string datos = Dir("data");
            string config = Dir("config");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH=/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket} XDG_RUNTIME_DIR={run} XDG_DATA_HOME={datos} XDG_CONFIG_HOME={config} \"BASH_FUNC_docker%%=() {{ /usr/bin/podman \\\"$@\\\"; }}\"");

            string sinCwd = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            string almacenSinCwd = Almacen(datos);
            _ = await herramientas.FijarDirectorioAsync(Destino, elf);
            string conCwd = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            string almacen = Almacen(datos);

            salida.WriteLine($"sin cwd: {sinCwd}\n\nalmacén tras sin cwd: [{almacenSinCwd}]\n\ncon cwd {elf}: {conCwd}\n\nalmacén:\n{almacen}");
            _ = almacenSinCwd.Should().BeEmpty("sin el ELF en el directorio, la cabecera da 'desconocido' y rechaza (fallo cerrado)");
            _ = almacen.Should().BeEmpty("en solo lectura nada debe ejecutar podman");
        }

        // P2: el PATH de los canales exec cambia cuando se abre el shell (pasa al del login). La cabecera comprueba el docker
        // del PATH de sshd (un ELF) y el cuerpo, en otro canal, ejecuta 'docker' con el PATH del login (el script de
        // podman-docker). La ventana se fuerza con un 'od' (lo usa la cabecera) que espera a una señal; mientras, ssh_set_cwd
        // abre el shell.
        [Fact]
        public async Task P2_PathDistintoEntreCabeceraYCuerpo_NoEjecutaPodmanEnSoloLectura()
        {
            string bin = Dir("bin");
            File.Copy("/usr/bin/true", Path.Combine(bin, "docker"));
            string marca = Path.Combine(_directorio, "od_esperando");
            string senal = Path.Combine(_directorio, "od_sigue");
            Ejecutable(Path.Combine(bin, "od"), $"#!/bin/sh\n: > '{marca}'\ntimeout 60 sh -c 'until [ -e \"$1\" ]; do sleep 0.1; done' sh '{senal}'\nexec /usr/bin/od \"$@\"\n");
            string login = Dir("login");
            Ejecutable(Path.Combine(login, "docker"), "#!/bin/sh\n[ -e /etc/containers/nodocker ] || [ -e \"${XDG_CONFIG_HOME-$HOME/.config}/containers/nodocker\" ] || \\\necho \"Emulate Docker CLI using podman. Create /etc/containers/nodocker to quiet msg.\" >&2\nexec /usr/bin/podman \"$@\"\n");
            string run = Dir("run");
            string datos = Dir("data");
            string config = Dir("config");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear(
                $"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket} XDG_RUNTIME_DIR={run} XDG_DATA_HOME={datos} XDG_CONFIG_HOME={config}",
                $"/usr/bin/env PATH={login}:/usr/bin:/bin /bin/bash --noprofile --norc -i");

            Task<string> logs = Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            using (CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30)))
                while (!File.Exists(marca))
                    await Task.Delay(50, plazo.Token);
            _ = await herramientas.FijarDirectorioAsync(Destino, "/");
            File.WriteAllText(senal, string.Empty);
            string texto = await logs;
            string almacen = Almacen(datos);

            salida.WriteLine($"ssh_logs docker (solo lectura): {texto}\n\nalmacén:\n{almacen}");
            _ = almacen.Should().BeEmpty("en solo lectura nada debe ejecutar podman");
        }

        // El barrido usa su propio flock y no depende del bloqueo de archivos de .NET. Con
        // DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1 en el binario, un '<id>.log' viejo sin dueño se barre y uno que otro proceso tiene
        // con un flock compartido (como la guardia de una sesión) no.
        [Fact]
        public async Task Ob_BarridoConElBloqueoDeDotnetDesactivado_UsaSuFlock()
        {
            string pm2 = Dir("pm2");
            await File.WriteAllTextAsync(Path.Combine(Dir("pm2/logs"), "api-out.log"), "linea\n");
            string bandeja = Dir("bandeja");
            string logs = Dir("bandeja/logs");
            string libre = Path.Combine(logs, $"{Guid.NewGuid():N}.log");
            string tomado = Path.Combine(logs, $"{Guid.NewGuid():N}.log");
            await File.WriteAllTextAsync(libre, "resto\n");
            await File.WriteAllTextAsync(tomado, "de otro proceso\n");
            File.SetLastWriteTimeUtc(libre, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(tomado, DateTime.UtcNow.AddDays(-2));
            _sshd ??= new SshdPropio($"SetEnv PM2_HOME={pm2}");
            System.Diagnostics.ProcessStartInfo inicio = new("flock", ["-s", tomado, "cat"]) { RedirectStandardInput = true };
            using System.Diagnostics.Process otro = System.Diagnostics.Process.Start(inicio)!;
            try
            {
                using (CancellationTokenSource plazo = new(TimeSpan.FromSeconds(10)))
                    while (!EstaBloqueado(tomado))
                        await Task.Delay(50, plazo.Token);
                await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
                {
                    ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                    ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                    ["NATIVE_SSH_BANDEJA"] = bandeja,
                    ["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1"
                });
                (bool isError, string texto) = await cliente.LlamarAsync("ssh_logs", new System.Text.Json.Nodes.JsonObject { ["destino"] = Destino, ["fuente"] = "pm2", ["nombre"] = "api", ["guardarLocal"] = true });
                _ = isError.Should().BeFalse(texto);
            }
            finally
            {
                otro.StandardInput.Close();
                await otro.WaitForExitAsync();
            }

            _ = File.Exists(libre).Should().BeFalse("el resto viejo sin dueño se barre aunque .NET no bloquee");
            _ = File.Exists(tomado).Should().BeTrue("el que otro proceso tiene con flock no se borra");
        }

        // Si otro proceso tiene un flock sobre el archivo (flock -n -x falla).
        private static bool EstaBloqueado(string ruta)
        {
            using System.Diagnostics.Process prueba = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("flock", ["-n", "-x", ruta, "true"]))!;
            prueba.WaitForExit();
            return prueba.ExitCode != 0;
        }

        // P3: el docker del PATH es una copia del ELF de podman (o un enlace duro): la ruta real no nombra a podman y es un
        // ELF, así que cuenta como binario y se ejecuta.
        [Fact]
        public async Task P3_CopiaDelElfDePodmanComoDocker_NoEjecutaPodmanEnSoloLectura()
        {
            string bin = Dir("bin");
            File.Copy("/usr/bin/podman", Path.Combine(bin, "docker"));
            string run = Dir("run");
            string datos = Dir("data");
            string config = Dir("config");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket} XDG_RUNTIME_DIR={run} XDG_DATA_HOME={datos} XDG_CONFIG_HOME={config}");

            string texto = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            string almacen = Almacen(datos);

            salida.WriteLine($"ssh_logs docker (solo lectura): {texto}\n\nalmacén:\n{almacen}");
            _ = almacen.Should().BeEmpty("en solo lectura nada debe ejecutar podman");
        }

        // P5: la guardia de una sesión viva bloquea de verdad (flock) frente a otro
        // proceso.
        [Fact]
        public async Task P5_GuardiaDeLaSesion_BloqueaAOtroProceso()
        {
            string pm2 = Dir("pm2");
            await File.WriteAllTextAsync(Path.Combine(Dir("pm2/logs"), "api-out.log"), "linea\n");
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PM2_HOME={pm2}");

            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "api", guardarLocal: true);
            string ruta = texto.Split('\n').First(l => l.StartsWith("archivo local: ", StringComparison.Ordinal))["archivo local: ".Length..];
            System.Diagnostics.ProcessStartInfo inicio = new("flock", ["-n", "-x", ruta, "true"]) { RedirectStandardError = true };
            using System.Diagnostics.Process proceso = System.Diagnostics.Process.Start(inicio)!;
            await proceso.WaitForExitAsync();

            salida.WriteLine($"flock -n -x de otro proceso: código {proceso.ExitCode}");
            _ = proceso.ExitCode.Should().Be(1, "la guardia (flock compartido) impide el exclusivo de otro proceso");
        }

        // isVistaDelAnfitrion: para las que necesitan el bus del sistema (systemctl show), que el sshd confinado tapa. No lanzan
        // el binario: el sudo que mide el producto es el stub de ArnesProgramas.
        private HerramientasSsh CrearSinSoloLectura(string configuracion, bool isVistaDelAnfitrion = false)
        {
            _sshd ??= new SshdPropio(configuracion, isVistaDelAnfitrion: isVistaDelAnfitrion);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = Path.Combine(_directorio, "bandeja") };
            GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _gestores.Add(gestor);
            return new HerramientasSsh(gestor, opciones);
        }

        // En solo lectura, ssh_info dice que el docker del servidor es podman y que ssh_logs no lo usa.
        [Fact]
        public async Task Info_SoloLectura_DiceQueElDockerEsPodman()
        {
            string bin = Dir("bin");
            Ejecutable(Path.Combine(bin, "docker"), "#!/bin/sh\nexec /usr/bin/podman \"$@\"\n");
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin");

            string texto = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_logs");

            salida.WriteLine(texto);
            _ = texto.Should().Contain("docker: instalado, pero el docker del PATH (").And.Contain("es un script, no el binario de docker (p. ej. el de podman-docker, que llama a podman): en este destino de solo lectura ssh_logs no lo usa");
        }

        // P4: con guardarLocal cortado, el recuento cuenta las cabeceras que de verdad se
        // guardaron, no una por archivo legible.
        [Fact]
        public async Task P4_GuardarLocalCortado_CuentaCabecerasQueNoSeGuardaron()
        {
            string pm2 = Dir("pm2");
            string logs = Dir("pm2/logs");
            string linea = new string('x', 700) + "\n";
            await using (StreamWriter w = new(Path.Combine(logs, "big-out.log")))
                for (int i = 0; i < 100_000; i++)
                    await w.WriteAsync(linea);
            await File.WriteAllTextAsync(Path.Combine(logs, "big-error.log"), "e1\ne2\n");
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PM2_HOME={pm2}");

            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "big", lineas: 100_000, guardarLocal: true);
            string ruta = texto.Split('\n').First(l => l.StartsWith("archivo local: ", StringComparison.Ordinal))["archivo local: ".Length..];
            int cabeceras = File.ReadLines(ruta).Count(l => l.StartsWith("==> «", StringComparison.Ordinal));
            long lineas = File.ReadLines(ruta).LongCount();

            salida.WriteLine($"{texto.Split('\n').First(l => l.Contains(" bytes", StringComparison.Ordinal))}\nreal: {lineas} líneas, {cabeceras} cabeceras");
            _ = texto.Should().Contain($"{lineas - cabeceras} líneas del log (y {cabeceras} cabeceras de archivo)");
        }

        // P2b (con un ELF que SÍ lleva la marca del cliente de docker, para que la cabecera lo apruebe): el PATH de la
        // cabecera (sshd) da ese ELF; el del cuerpo (login, el shell se abre entre los dos) da el script de podman-docker.
        [Fact]
        public async Task D2_P2b_PathDistinto_ConElfConMarcaDeDocker_NoEjecutaPodman()
        {
            string bin = Dir("bin");
            string elf = Path.Combine(bin, "docker");
            File.Copy("/usr/bin/true", elf);
            using (FileStream f = new(elf, FileMode.Append))
                f.Write("\0github.com/docker/cli\0"u8);
            ArchivoEjecutable.Reinstalar(elf, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string marca = Path.Combine(_directorio, "od_esperando");
            string senal = Path.Combine(_directorio, "od_sigue");
            Ejecutable(Path.Combine(bin, "od"), $"#!/bin/sh\n: > '{marca}'\ntimeout 60 sh -c 'until [ -e \"$1\" ]; do sleep 0.1; done' sh '{senal}'\nexec /usr/bin/od \"$@\"\n");
            string login = Dir("login");
            Ejecutable(Path.Combine(login, "docker"), "#!/bin/sh\nexec /usr/bin/podman \"$@\"\n");
            string run = Dir("run");
            string datos = Dir("data");
            string config = Dir("config");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear(
                $"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket} XDG_RUNTIME_DIR={run} XDG_DATA_HOME={datos} XDG_CONFIG_HOME={config}",
                $"/usr/bin/env PATH={login}:/usr/bin:/bin /bin/bash --noprofile --norc -i");

            Task<string> logs = Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
            using (CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30)))
                while (!File.Exists(marca))
                    await Task.Delay(50, plazo.Token);
            _ = await herramientas.FijarDirectorioAsync(Destino, "/");
            File.WriteAllText(senal, string.Empty);
            string texto = await logs;
            string almacen = Almacen(datos);

            salida.WriteLine($"ssh_logs docker (solo lectura): {texto}\n\nalmacén:\n{almacen}");
            _ = texto.Should().NotStartWith("ERROR: La fuente docker se rechaza", "la cabecera debe aprobar el ELF con marca para que la sonda mida el cuerpo");
            _ = almacen.Should().BeEmpty("en solo lectura nada debe ejecutar podman");
        }

        // P6 (fallo cerrado): un grep que falla (código 2) en la comprobación de las marcas: docker se rechaza sin ejecutarlo.
        [Fact]
        public async Task D2_P6_GrepQueFalla_RechazaSinEjecutarDocker()
        {
            string bin = Dir("bin");
            string elf = Path.Combine(bin, "docker");
            File.Copy("/usr/bin/true", elf);
            using (FileStream f = new(elf, FileMode.Append))
                f.Write("\0github.com/docker/cli\0"u8);
            ArchivoEjecutable.Reinstalar(elf, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string traza = Path.Combine(_directorio, "grep_llamado");
            Ejecutable(Path.Combine(bin, "grep"), $"#!/bin/sh\n: >> '{traza}'\nexit 2\n");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket}");

            string texto = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));

            salida.WriteLine($"grep llamado: {File.Exists(traza)}\n{texto}");
            _ = File.Exists(traza).Should().BeTrue();
            _ = texto.Should().StartWith("ERROR: La fuente docker se rechaza");
        }

        // P7: la guardia de una sesión en un native_ssh con el bloqueo de .NET desactivado sigue bloqueando a otro
        // proceso (su flock propio): flock -n -x de fuera falla mientras la sesión vive.
        [Fact]
        public async Task D2_P7_GuardiaConElBloqueoDeDotnetDesactivado_BloqueaAOtroProceso()
        {
            string pm2 = Dir("pm2");
            await File.WriteAllTextAsync(Path.Combine(Dir("pm2/logs"), "api-out.log"), "linea\n");
            string bandeja = Dir("bandeja");
            _sshd ??= new SshdPropio($"SetEnv PM2_HOME={pm2}");
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = bandeja,
                ["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1"
            });
            (bool isError, string texto) = await cliente.LlamarAsync("ssh_logs", new System.Text.Json.Nodes.JsonObject { ["destino"] = Destino, ["fuente"] = "pm2", ["nombre"] = "api", ["guardarLocal"] = true });
            _ = isError.Should().BeFalse(texto);
            string ruta = texto.Split('\n').First(l => l.StartsWith("archivo local: ", StringComparison.Ordinal))["archivo local: ".Length..];
            using System.Diagnostics.Process prueba = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("flock", ["-n", "-x", ruta, "true"]))!;
            await prueba.WaitForExitAsync();

            salida.WriteLine($"flock -n -x de otro proceso: código {prueba.ExitCode}");
            _ = prueba.ExitCode.Should().Be(1, "la guardia de la sesión (flock propio) impide el exclusivo de otro proceso aunque .NET no bloquee");
        }

        // journalctl --all corta la línea en su primer NUL sin decirlo (la salida ya no lleva el
        // NUL). Journal propio (systemd-journal-remote desde el formato de exportación) y un journalctl en el PATH que lo lee
        // con --file: nunca el journal del sistema. La unidad es una que existe aquí, para que systemctl show responda.
        [FactRequisito(RequisitoEnum.SystemdEnLaMaquina, RequisitoEnum.JournalRemoto)]
        public async Task O2a_JournalctlCortaEnElNul_SeAvisa()
        {
            const string JournalRemote = RequisitosPrueba.JournalRemotoRuta;

            string journal = Path.Combine(Dir("journal"), "j.journal");
            CrearJournal(JournalRemote, journal, "systemd-journald.service", [.. "ERROR uno"u8], [.. "ERROR cuatro \0 nul"u8], [.. "ERROR cinco"u8]);
            string bin = Dir("bin");
            Ejecutable(Path.Combine(bin, "journalctl"), $"#!/bin/sh\nexec /usr/bin/journalctl --file '{journal}' \"$@\"\n");
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PATH={bin}:/usr/bin:/bin");

            string texto = await Intento(() => herramientas.LeerLogsAsync(Destino, "systemd", "systemd-journald.service", lineas: 10));
            string filtrado = await Intento(() => herramientas.LeerLogsAsync(Destino, "systemd", "systemd-journald.service", filtro: "ERROR"));

            salida.WriteLine($"{texto}\n\n{filtrado}");
            foreach (string respuesta in (string[])[texto, filtrado])
            {
                _ = respuesta.Should().Contain("ERROR uno").And.Contain("ERROR cuatro ").And.Contain("ERROR cinco").And.NotContain(" nul", "journalctl corta en el NUL");
                _ = respuesta.Should().NotContain(HerramientasSsh.AvisoNulLogs, "la salida ya no lleva el NUL");
                _ = respuesta.Should().Contain(HerramientasSsh.AvisoNulJournalctl);
            }
        }

        // Un journal con una entrada por mensaje de la unidad, en el formato de exportación (un campo binario lleva su largo en
        // 64 bits little-endian) y escrito por systemd-journal-remote.
        private static void CrearJournal(string journalRemote, string ruta, string unidad, params byte[][] mensajes)
        {
            using MemoryStream exportacion = new();
            long ahora = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
            for (int i = 0; i < mensajes.Length; i++)
            {
                exportacion.Write(System.Text.Encoding.ASCII.GetBytes($"__REALTIME_TIMESTAMP={ahora + i}\n__MONOTONIC_TIMESTAMP={i + 1}\n_BOOT_ID=0123456789abcdef0123456789abcdef\n_SYSTEMD_UNIT={unidad}\n_HOSTNAME=h\nSYSLOG_IDENTIFIER=prueba\nMESSAGE\n"));
                exportacion.Write(BitConverter.GetBytes((ulong)mensajes[i].Length));
                exportacion.Write(mensajes[i]);
                exportacion.Write("\n\n"u8);
            }

            using System.Diagnostics.Process proceso = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(journalRemote, ["-o", ruta, "-"]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            proceso.StandardInput.BaseStream.Write(exportacion.ToArray());
            proceso.StandardInput.Close();
            string errores = proceso.StandardError.ReadToEnd();
            proceso.WaitForExit();
            _ = proceso.ExitCode.Should().Be(0, errores);
            _ = File.Exists(ruta).Should().BeTrue(errores);
        }
    }
}
