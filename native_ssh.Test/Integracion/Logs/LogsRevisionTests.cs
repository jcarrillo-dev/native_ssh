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
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Logs
{
    // Casos R1-R5 (los nombres de cada caso en esta clase): podman-docker en solo lectura, el glob de pm2, los enlaces simbólicos, el
    // barrido de la bandeja y el cupo de sesión.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "IAsyncLifetime.")]
    public sealed class LogsRevisionTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"rv_{Guid.NewGuid():N}"[..11])).FullName;
        private readonly List<GestorSesiones> _gestores = [];
        private SshdPropio? _sshd;

        private string Pm2Home => Path.Combine(_directorio, "pm2");
        private string Bandeja => Path.Combine(_directorio, "bandeja");

        public Task InitializeAsync()
        {
            _ = Directory.CreateDirectory(Path.Combine(Pm2Home, "logs"));
            _ = Directory.CreateDirectory(Bandeja);
            File.SetUnixFileMode(Bandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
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

        private (HerramientasSsh Herramientas, GestorSesiones Gestor) Crear(string configuracion, bool isSoloLectura = false)
        {
            _sshd ??= new SshdPropio(configuracion);
            DestinosSoloLectura soloLectura = DestinosSoloLectura.Ninguno;
            if (isSoloLectura)
                _ = DestinosSoloLectura.TryParsear("127.0.0.1", out soloLectura, out _).Should().BeTrue();
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = Bandeja, SoloLectura = soloLectura };
            GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _gestores.Add(gestor);
            return (new HerramientasSsh(gestor, opciones), gestor);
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

        // podman-docker. /usr/bin/docker es el script de podman-docker (exec podman "$@"; contenido de docker/docker.in de
        // containers/podman) y DOCKER_HOST apunta a un socket local (lo que exporta su /etc/profile.d/podman-docker.sh, o el
        // /run/docker.sock -> podman.sock de su tmpfiles). En un destino de SOLO LECTURA, la fuente 'docker' no se rechaza y
        // ejecuta podman de verdad, que escribe en su almacén. El almacén de podman va a un directorio de la prueba (XDG_*).
        [Fact]
        public async Task R1_DockerQueEsPodman_SeRechazaEnSoloLecturaSinEscribir()
        {
            string bin = Directory.CreateDirectory(Path.Combine(_directorio, "bin")).FullName;
            await File.WriteAllTextAsync(Path.Combine(bin, "docker"), "#!/bin/sh\n[ -e /etc/containers/nodocker ] || [ -e \"${XDG_CONFIG_HOME-$HOME/.config}/containers/nodocker\" ] || \\\necho \"Emulate Docker CLI using podman. Create /etc/containers/nodocker to quiet msg.\" >&2\nexec /usr/bin/podman \"$@\"\n");
            ArchivoEjecutable.Reinstalar(Path.Combine(bin, "docker"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string run = Directory.CreateDirectory(Path.Combine(_directorio, "run")).FullName;
            File.SetUnixFileMode(run, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string datos = Directory.CreateDirectory(Path.Combine(_directorio, "data")).FullName;
            string config = Directory.CreateDirectory(Path.Combine(_directorio, "config")).FullName;
            using SocketsUnixCortos sockets = new();
            string rutaSocket = sockets.Escuchar("podman.sock");
            (HerramientasSsh herramientas, _) = Crear($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket} XDG_RUNTIME_DIR={run} XDG_DATA_HOME={datos} XDG_CONFIG_HOME={config}", isSoloLectura: true);
            try
            {
                string antes = string.Join('\n', Directory.EnumerateFileSystemEntries(datos, "*", SearchOption.AllDirectories));
                string podman = await Intento(() => herramientas.LeerLogsAsync(Destino, "podman", "web"));
                string docker = await Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web"));
                // El shell de login fish de esta máquina crea $XDG_DATA_HOME/fish en cada canal exec: no es de ssh_logs.
                string despues = string.Join('\n', Directory.EnumerateFileSystemEntries(datos, "*", SearchOption.AllDirectories).Where(e => !e.StartsWith(Path.Combine(datos, "fish"), StringComparison.Ordinal)).Order());
                salida.WriteLine($"podman (solo lectura): {podman}\n\ndocker (solo lectura): {docker}\n\nalmacén antes: [{antes}]\nalmacén después:\n{despues}");
                _ = podman.Should().Contain("podman se rechaza");
                _ = docker.Should().StartWith("ERROR: La fuente docker se rechaza").And.Contain("es un script, no el binario de docker").And.Contain("No se ha ejecutado docker");
                _ = despues.Should().BeEmpty("en solo lectura nada debe escribir en el servidor");
            }
            finally
            {
                string pausa = Path.Combine(run, "libpod", "tmp", "pause.pid");
                if (File.Exists(pausa) && int.TryParse(File.ReadAllText(pausa).Trim(), out int pid))
                {
                    string comm = File.Exists($"/proc/{pid}/comm") ? File.ReadAllText($"/proc/{pid}/comm").Trim() : string.Empty;
                    salida.WriteLine($"proceso de pausa de podman {pid} ({comm})");
                    // Solo el de esta prueba: se llama catatonit y arrancó cuando podman escribió su pause.pid (un pid reutilizado no).
                    if (comm == "catatonit" && NativeSsh.Test.Utilidades.Procesos.ProcesosAnotados.IsArrancadoCercaDe(pid, File.GetLastWriteTimeUtc(pausa), TimeSpan.FromSeconds(5)))
                        System.Diagnostics.Process.GetProcessById(pid).Kill();
                }
            }
        }

        // El glob de pm2 '<app>-out-[0-9]*.log' recoge los archivos de OTRA app cuyo nombre empieza por '<app>-out-<dígito>'.
        [Fact]
        public async Task R2_Pm2_GlobRecogeOtraApp()
        {
            string logs = Path.Combine(Pm2Home, "logs");
            await File.WriteAllTextAsync(Path.Combine(logs, "api-out.log"), "de api\n");
            await File.WriteAllTextAsync(Path.Combine(logs, "api-out-2-out.log"), "de la app api-out-2\n");
            await File.WriteAllTextAsync(Path.Combine(logs, "api-error-1x-error.log"), "de la app api-error-1x\n");
            (HerramientasSsh herramientas, _) = Crear($"SetEnv PM2_HOME={Pm2Home}");

            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "api");

            salida.WriteLine(texto);
            _ = texto.Should().NotContain("de la app api-out-2").And.NotContain("de la app api-error-1x");
        }

        // El barrido de 24 h borra cualquier '*.log' viejo de <bandeja>/logs, no solo los '<id>.log' de native_ssh.
        [Fact]
        public async Task R4_Barrido_BorraLogsQueNoSonDeNativeSsh()
        {
            await File.WriteAllTextAsync(Path.Combine(Pm2Home, "logs", "api-out.log"), "linea\n");
            string logsBandeja = Directory.CreateDirectory(Path.Combine(Bandeja, "logs")).FullName;
            File.SetUnixFileMode(logsBandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string ajeno = Path.Combine(logsBandeja, "mis-notas.log");
            string guid = Path.Combine(logsBandeja, $"{Guid.NewGuid():N}.log");
            await File.WriteAllTextAsync(ajeno, "no es de native_ssh\n");
            await File.WriteAllTextAsync(guid, "resto de native_ssh\n");
            File.SetLastWriteTimeUtc(ajeno, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(guid, DateTime.UtcNow.AddDays(-2));
            (HerramientasSsh herramientas, _) = Crear($"SetEnv PM2_HOME={Pm2Home}");

            _ = await herramientas.LeerLogsAsync(Destino, "pm2", "api", guardarLocal: true);

            salida.WriteLine($"ajeno existe: {File.Exists(ajeno)}; resto <id>.log existe: {File.Exists(guid)}");
            _ = File.Exists(guid).Should().BeFalse("el resto de native_ssh sí se barre");
            _ = File.Exists(ajeno).Should().BeTrue("el barrido no debe borrar lo que no nombró native_ssh");
        }

        // El resto de otro proceso native_ssh que lo tiene abierto (su guardia: FileShare.Read, flock compartido en Linux) no
        // se barre aunque tenga más de 24 h; uno de una sesión de este proceso tampoco.
        [Fact]
        public async Task H4_Barrido_NoBorraLoQueOtroProcesoTieneAbierto()
        {
            await File.WriteAllTextAsync(Path.Combine(Pm2Home, "logs", "api-out.log"), "linea\n");
            string logsBandeja = Directory.CreateDirectory(Path.Combine(Bandeja, "logs")).FullName;
            File.SetUnixFileMode(logsBandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string abierto = Path.Combine(logsBandeja, $"{Guid.NewGuid():N}.log");
            await File.WriteAllTextAsync(abierto, "de otro proceso\n");
            File.SetLastWriteTimeUtc(abierto, DateTime.UtcNow.AddDays(-2));
            (HerramientasSsh herramientas, _) = Crear($"SetEnv PM2_HOME={Pm2Home}");

            using (FileStream guardia = new(abierto, FileMode.Open, FileAccess.Read, FileShare.Read))
                _ = await herramientas.LeerLogsAsync(Destino, "pm2", "api", guardarLocal: true);
            bool isTrasGuardia = File.Exists(abierto);
            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "api", guardarLocal: true);

            _ = isTrasGuardia.Should().BeTrue("mientras otro lo tiene abierto no se borra");
            _ = File.Exists(abierto).Should().BeFalse("cerrado, el siguiente barrido sí lo borra");
            _ = texto.Should().Contain("archivo local: ");
        }

        // Un enlace simbólico en ~/.pm2/logs que sale de la carpeta se sigue, y la cabecera lo dice.
        [Fact]
        public async Task R3_Pm2_EnlaceQueSaleDeLaCarpeta_SeDice()
        {
            string fuera = Path.Combine(_directorio, "fuera_de_logs.txt");
            await File.WriteAllTextAsync(fuera, "CONTENIDO AJENO A PM2\n");
            _ = File.CreateSymbolicLink(Path.Combine(Pm2Home, "logs", "web-out.log"), fuera);
            (HerramientasSsh herramientas, _) = Crear($"SetEnv PM2_HOME={Pm2Home}");

            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "web");

            salida.WriteLine(texto);
            _ = texto.Should().Contain($"«web-out.log» (enlace simbólico a «{fuera}», fuera de la carpeta de logs: se lee lo que apunta)", "si se sigue un enlace que sale de la carpeta, se dice");
        }

        // El cupo de bytes por sesión es duro: con 7 guardados de un log de ~67 MB (cada uno se corta en 64 MiB), lo
        // guardado en la bandeja no pasa de 256 MiB.
        [Fact]
        public async Task R5_CupoDeSesion_NoSeSupera()
        {
            string linea = new string('x', 700) + "\n";
            await using (StreamWriter w = new(Path.Combine(Pm2Home, "logs", "big-out.log")))
                for (int i = 0; i < 100_000; i++)
                    await w.WriteAsync(linea);
            (HerramientasSsh herramientas, GestorSesiones gestor) = Crear($"SetEnv PM2_HOME={Pm2Home}");

            List<string> respuestas = [];
            for (int i = 0; i < 7; i++)
                respuestas.Add(await Intento(() => herramientas.LeerLogsAsync(Destino, "pm2", "big", lineas: 75_000, guardarLocal: true)));
            long total = Directory.EnumerateFiles(Path.Combine(Bandeja, "logs")).Sum(f => new FileInfo(f).Length);

            foreach (string r in respuestas)
                salida.WriteLine(r.Split('\n').FirstOrDefault(l => l.Contains("bytes", StringComparison.Ordinal) || l.StartsWith("ERROR", StringComparison.Ordinal)));
            salida.WriteLine($"total en la bandeja: {total} bytes ({total / 1048576.0:0.0} MiB); cupo {HerramientasSsh.MaxBytesLogsLocales}");
            _ = total.Should().BeLessThanOrEqualTo(HerramientasSsh.MaxBytesLogsLocales);
        }

        // A la vez: 7 guardados concurrentes en la misma sesión tampoco suman más que el cupo.
        [Fact]
        public async Task O2_CupoDeSesion_ConGuardadosALaVez_NoSeSupera()
        {
            string linea = new string('y', 700) + "\n";
            await using (StreamWriter w = new(Path.Combine(Pm2Home, "logs", "big-out.log")))
                for (int i = 0; i < 100_000; i++)
                    await w.WriteAsync(linea);
            (HerramientasSsh herramientas, _) = Crear($"SetEnv PM2_HOME={Pm2Home}");

            string[] respuestas = await Task.WhenAll(Enumerable.Range(0, 7).Select(_ => Intento(() => herramientas.LeerLogsAsync(Destino, "pm2", "big", lineas: 75_000, guardarLocal: true))));
            long total = Directory.EnumerateFiles(Path.Combine(Bandeja, "logs")).Sum(f => new FileInfo(f).Length);

            salida.WriteLine(string.Join("\n", respuestas.Select(r => r.Split('\n').FirstOrDefault(l => l.Contains(" bytes", StringComparison.Ordinal) || l.StartsWith("ERROR", StringComparison.Ordinal)))));
            _ = total.Should().BeLessThanOrEqualTo(HerramientasSsh.MaxBytesLogsLocales);
            _ = respuestas.Count(r => r.Contains("archivo local: ", StringComparison.Ordinal)).Should().BeGreaterThanOrEqualTo(4);
        }
        // El guardado al que ya no le cabe todo en lo que queda del cupo de la sesión se corta y dice que es por
        // eso (no por el máximo de un archivo), y los demás guardados no se cortan.
        [Fact]
        public async Task CupoDeSesion_ElGuardadoQueLoAgotaDiceQueEsLoQueQuedabaDelCupo()
        {
            // Arrange
            string linea = new string('x', 700) + "\n";
            await using (StreamWriter w = new(Path.Combine(Pm2Home, "logs", "big-out.log")))
                for (int i = 0; i < 100_000; i++)
                    await w.WriteAsync(linea);
            (HerramientasSsh herramientas, _) = Crear($"SetEnv PM2_HOME={Pm2Home}");

            // Act
            List<string> respuestas = [];
            for (int i = 0; i < 6; i++)
                respuestas.Add(await Intento(() => herramientas.LeerLogsAsync(Destino, "pm2", "big", lineas: 75_000, guardarLocal: true)));

            // Assert
            foreach (string r in respuestas)
                salida.WriteLine(r.Split('\n').FirstOrDefault(l => l.Contains(" bytes", StringComparison.Ordinal) || l.StartsWith("ERROR", StringComparison.Ordinal)));
            _ = respuestas.Take(5).Should().OnlyContain(r => r.Contains("archivo local: ", StringComparison.Ordinal) && !r.Contains("CORTADO", StringComparison.Ordinal));
            _ = respuestas[5].Should().Contain("CORTADO").And.Contain("es lo que quedaba del cupo de guardarLocal de la sesión (256 MiB; ssh_disconnect lo libera)");
            _ = respuestas.Should().NotContain(r => r.Contains("es el máximo de un archivo", StringComparison.Ordinal));
        }

        // Como mucho 20 archivos por sesión: el 21.º guardado se rechaza sin leer nada y lo dice.
        [Fact]
        public async Task CupoDeSesion_ElArchivo21SeRechaza()
        {
            // Arrange
            await File.WriteAllTextAsync(Path.Combine(Pm2Home, "logs", "chico-out.log"), "una\n");
            (HerramientasSsh herramientas, _) = Crear($"SetEnv PM2_HOME={Pm2Home}");

            // Act
            List<string> respuestas = [];
            for (int i = 0; i < 21; i++)
                respuestas.Add(await Intento(() => herramientas.LeerLogsAsync(Destino, "pm2", "chico", guardarLocal: true)));

            // Assert
            _ = respuestas.Take(20).Should().OnlyContain(r => r.Contains("archivo local: ", StringComparison.Ordinal));
            _ = respuestas[20].Should().StartWith("ERROR: Cupo local de ssh_logs lleno en esta sesión: 20 archivos y ").And.Contain("(como mucho 20 archivos o 256 MiB)").And.EndWith("No se ha leído nada.");
            _ = Directory.EnumerateFiles(Path.Combine(Bandeja, "logs")).Count().Should().Be(20);
        }

        // Con lo que queda del cupo de la sesión, el guardado de pm2 se corta: el cupo cuenta solo lo que queda en el archivo
        // (la marca de las cabeceras no, que se quita) y nunca queda una marca a medias. 40: el corte cae en la cabecera de
        // app-error.log; 59: justo al final de su texto, antes de la marca. Antes la marca contaba en el cupo, el corte caía
        // dentro de ella, quedaba un trozo (« ns2e1…») en el archivo y la respuesta daba dos tamaños distintos.
        [Theory]
        [InlineData(40)]
        [InlineData(59)]
        public async Task Pm2_CortadoPorElCupo_CuentaLoGuardadoYNoDejaMarcaAMedias(int restante)
        {
            // Arrange
            await File.WriteAllTextAsync(Path.Combine(Pm2Home, "logs", "app-out.log"), "123456789\n");
            await File.WriteAllTextAsync(Path.Combine(Pm2Home, "logs", "app-error.log"), "error_1\n");
            byte[] completo = "==> «app-out.log» <==\n123456789\n==> «app-error.log» <==\nerror_1\n"u8.ToArray();
            (HerramientasSsh herramientas, GestorSesiones gestor) = Crear($"SetEnv PM2_HOME={Pm2Home}");
            gestor.ObtenerSesion(Destino).RegistrarLogLocal(Path.Combine(_directorio, "relleno.log"), HerramientasSsh.MaxBytesLogsLocales - restante);

            // Act
            string respuesta = await herramientas.LeerLogsAsync(Destino, "pm2", "app", guardarLocal: true);

            // Assert
            salida.WriteLine(respuesta);
            string ruta = respuesta.Split('\n').Single(l => l.StartsWith("archivo local: ", StringComparison.Ordinal))["archivo local: ".Length..];
            byte[] guardado = await File.ReadAllBytesAsync(ruta);
            _ = guardado.Should().Equal(completo[..restante], "lo guardado es el principio de la selección, sin marcas");
            _ = respuesta.Should().Contain($", {restante} bytes; CORTADO: llegaron {completo.Length} bytes y solo se guardaron los primeros {restante} ")
                .And.NotContain(" ns", "ninguna marca, ni a medias, en la respuesta");
        }

        // De extremo a extremo: app-out.log termina sin salto de línea y app-error.log trae
        // una línea igual que la cabecera de app-out.log. Con guardarLocal y lineas=2, cada sección se recorta por su cuenta
        // (las dos traían 3) y la línea imitadora queda como dato; sin guardarLocal, la cabecera de app-error.log va en su
        // línea y se cuentan 4 líneas recibidas. Antes la cabecera se pegaba a «o3» y la imitadora partía la sección.
        [Fact]
        public async Task Pm2_SinSaltoFinalYLineaIgualQueLaCabecera_SeccionesExactas()
        {
            // Arrange
            await File.WriteAllTextAsync(Path.Combine(Pm2Home, "logs", "app-out.log"), "o1\no2\no3");
            await File.WriteAllTextAsync(Path.Combine(Pm2Home, "logs", "app-error.log"), "e1\n==> «app-out.log» <==\ne2\n");
            (HerramientasSsh herramientas, _) = Crear($"SetEnv PM2_HOME={Pm2Home}");

            // Act
            string local = await herramientas.LeerLogsAsync(Destino, "pm2", "app", lineas: 2, guardarLocal: true);
            string enLinea = await herramientas.LeerLogsAsync(Destino, "pm2", "app", lineas: 2);

            // Assert
            salida.WriteLine(local + "\n\n" + enLinea);
            string ruta = local.Split('\n').Single(l => l.StartsWith("archivo local: ", StringComparison.Ordinal))["archivo local: ".Length..];
            _ = (await File.ReadAllTextAsync(ruta)).Should().Be("==> «app-out.log» <==\no2\no3\n==> «app-error.log» <==\n==> «app-out.log» <==\ne2\n");
            _ = local.Should().Contain("4 líneas del log (y 2 cabeceras de archivo)").And.Contain("TRUNCADO: había más líneas que las 2 pedidas en «app-out.log», «app-error.log»");
            _ = enLinea.Should().Contain("(4 recibidas) ---\n==> «app-out.log» <==\no2\no3\n==> «app-error.log» <==\n==> «app-out.log» <==\ne2\n").And.NotContain(" ns");
        }
    }
}
