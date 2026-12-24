using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // ssh_reset_shell cierra al momento el canal del shell viejo, sin Ctrl+C, haya o no un comando en marcha: como cerrar el
    // terminal. Con bash real (sshd local): al responder, el canal está cerrado y el bash de la sesión muere sin que se le
    // mande nada más (el servidor confirma el cierre sin esperar a que muera: el SIGHUP del terminal lo atiende cuando el núcleo
    // lo planifica; medido con la suite completa, aún vivo al responder con el cierre confirmado); del comando en marcha no se
    // ejecuta nada más de su línea, aunque bash habría seguido tras un Ctrl+C (un programa que lo atrapa y sale con 0), salvo
    // parte de lo que va detrás de un read del terminal, que decide bash (abajo); su petición termina Cancelado con un aviso que
    // nombra el reset; lo lanzado con '&' muere con el shell y lo lanzado con nohup o setsid sigue. Los procesos se miran en /proc
    // del anfitrión (el sshd de las pruebas comparte con él los pids): solo se leen.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ResetCierraAlMomentoTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // Lo que sigue tras un Ctrl+C siempre: el programa lo atrapa y sale con 0, y bash sigue con la lista. La marca la
        // imprime después de poner su trampa.
        private const string RestoQueSigue = "bash -c 'trap \"exit 0\" INT; printf \"%s_%s\\n\" en marcha; while :; do sleep 0.1; done'";

        private readonly SshdPropio _sshd = new(string.Empty);
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
            _sshd.Dispose();
        }

        private HerramientasSsh Herramientas()
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        private string Destino => _sshd.Sshd.Destino.Clave;

        // Una marca única para los procesos de esta prueba (en su línea de órdenes: 'sleep 20.<marca>').
        private static string Marca() => RandomNumberGenerator.GetInt32(10_000_000, 99_999_999).ToString(CultureInfo.InvariantCulture);

        // Vive el proceso con ese pid y esa marca en su línea de órdenes (un zombi ya no vive). Solo lee /proc.
        private static bool IsVivo(int pid, string marca)
        {
            string dir = $"/proc/{pid.ToString(CultureInfo.InvariantCulture)}";
            try
            {
                string orden = File.ReadAllText(Path.Combine(dir, "cmdline")).Replace('\0', ' ');
                string estado = File.ReadAllText(Path.Combine(dir, "stat"));
                return orden.Contains(marca, StringComparison.Ordinal) && estado[(estado.LastIndexOf(')') + 2)..][0] != 'Z';
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }

        // Muere, sin mandar nada más a la sesión, el proceso con ese pid y esa marca: se espera acotado (el SIGHUP del terminal
        // cerrado lo atiende cuando el núcleo lo planifica).
        private async Task<bool> MuereAsync(int pid, string marca)
        {
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => !IsVivo(pid, marca), TimeSpan.FromSeconds(5));
                return true;
            }
            catch (TimeoutException ex)
            {
                // Flujo de la prueba: sigue vivo; lo dice la aserción.
                salida.WriteLine($"{pid} con '{marca}' sigue vivo: {ex.Message}");
                return false;
            }
        }

        // Vive algún proceso con la marca en su línea de órdenes. Solo lee /proc.
        private static bool IsAlgunoConMarca(string marca) =>
            Directory.GetDirectories("/proc").Select(d => Path.GetFileName(d)).Any(p => p.All(char.IsAsciiDigit) && IsVivo(int.Parse(p, CultureInfo.InvariantCulture), marca));

        // El pid del bash de la sesión (su $$) y que vive como bash.
        private async Task<int> PidShellAsync(HerramientasSsh h)
        {
            ResultadoComando pid = await h.EjecutarAsync(Destino, "echo \"$$\"", esperarSegundos: 30).ComoComando();
            _ = pid.Estado.Should().Be(EstadoPeticionEnum.Completado);
            int valor = int.Parse(pid.Salida.Trim(), CultureInfo.InvariantCulture);
            _ = IsVivo(valor, "bash").Should().BeTrue("el bash de la sesión vive antes del reset");
            return valor;
        }

        // Con un comando en marcha: tras responder, el bash viejo muere sin otro comando y lo de detrás en la línea no se
        // ejecuta, también cuando bash habría seguido tras un Ctrl+C: el testigo que escribiría y el sleep con la marca se miran
        // con el bash ya muerto (lo que escribiera en el terminal cerrado no llegaría a la salida, así que la salida no sirve de
        // testigo). La petición termina Cancelado con un aviso que nombra ssh_reset_shell, y ssh_output lo dice.
        [Theory]
        [InlineData(RestoQueSigue)]
        [InlineData("printf '%s_%s\\n' en marcha; sleep 30 | cat")]
        public async Task ResetConUnComandoEnMarcha_CierraElShellAlResponderYNadaMasDeSuLineaSeEjecuta(string comando)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            int shell = await PidShellAsync(h);
            string marca = Marca();
            string testigo = Path.Combine(_sshd.Directorio, $"testigo_{marca}");
            string testigoSleep = Path.Combine(_sshd.Directorio, $"testigo_sleep_{marca}");
            ResultadoComando lanzado = await h.EjecutarAsync(Destino, $"{comando}; printf NO > '{testigo}'; echo NO; printf NO > '{testigoSleep}'; sleep 20.{marca}", esperarSegundos: 0, timeoutSegundos: 120).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, lanzado.Id, "en_marcha");

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino);
            bool isShellVivoAlResponder = IsVivo(shell, "bash");
            bool isShellMuerto = await MuereAsync(shell, "bash");
            bool isTestigo = File.Exists(testigo);
            bool isSleepDeLaMarca = IsAlgunoConMarca($"20.{marca}");
            bool isTestigoSleep = File.Exists(testigoSleep);
            ResultadoComando final = await h.LeerSalidaAsync(lanzado.Id, esperarSegundos: 15).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo siguiente", esperarSegundos: 30).ComoComando();

            // Assert
            salida.WriteLine($"reinicio '{reinicio.Mensaje}'; shell vivo al responder={isShellVivoAlResponder}, muerto después sin otro comando={isShellMuerto}; testigo={isTestigo}; sleep de la marca={isSleepDeLaMarca}; final {final.Estado} {final.CodigoSalida} '{final.Salida}' aviso '{final.Aviso}'; siguiente {siguiente.Estado} '{siguiente.Salida}' aviso '{siguiente.Aviso}'");
            _ = reinicio.IsHecho.Should().BeTrue(reinicio.Mensaje);
            _ = isShellMuerto.Should().BeTrue("ssh_reset_shell cerró el canal del shell viejo: bash muere sin que se le mande nada más");
            _ = isTestigo.Should().BeFalse("no se ejecuta nada más de la línea: ni el printf al testigo");
            _ = isTestigoSleep.Should().BeFalse("el sleep con la marca no llegó a arrancar: tampoco lo que va justo antes de él");
            _ = isSleepDeLaMarca.Should().BeFalse("ni el sleep con la marca");
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = final.Aviso.Should().Contain("ssh_reset_shell").And.NotContain("se envió Ctrl+C");
            _ = final.Salida.Should().NotContain("NO");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = siguiente.Salida.Should().Be("siguiente\n");
            _ = IsVivo(shell, "bash").Should().BeFalse();
        }

        // ssh_reset_shell descarta el shell con sus variables exportadas: lo exportado en el shell viejo, que un comando posterior
        // del mismo shell aún ve, ya no está en el shell nuevo, y el comando que lo mira termina Completado.
        [Fact]
        public async Task Reset_LasVariablesExportadasEnElShellViejoNoEstanEnElNuevo()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string variable = $"NS_{Marca()}";
            string mirar = $"printf '<%s>\\n' \"${{{variable}-}}\"";
            ResultadoComando exportada = await h.EjecutarAsync(Destino, $"export {variable}=vivo", esperarSegundos: 30).ComoComando();
            ResultadoComando antes = await h.EjecutarAsync(Destino, mirar, esperarSegundos: 30).ComoComando();

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino);
            ResultadoComando despues = await h.EjecutarAsync(Destino, mirar, esperarSegundos: 30).ComoComando();

            // Assert
            salida.WriteLine($"export {exportada.Estado}; antes {antes.Estado} '{antes.Salida}'; reinicio '{reinicio.Mensaje}'; después {despues.Estado} '{despues.Salida}'");
            _ = exportada.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = (antes.Estado, antes.Salida).Should().Be((EstadoPeticionEnum.Completado, "<vivo>\n"), "el shell viejo conserva lo exportado de un comando a otro");
            _ = reinicio.IsHecho.Should().BeTrue(reinicio.Mensaje);
            _ = (despues.Estado, despues.Salida).Should().Be((EstadoPeticionEnum.Completado, "<>\n"), "ssh_reset_shell descarta el shell con sus variables exportadas");
        }

        // vaciarCola=true: lo que espera en la cola de este destino se quita sin enviarlo al servidor (como ssh_cancel con cada
        // uno), antes de cerrar el shell, y la respuesta dice sus ids. Lo que llega después va al shell nuevo.
        [Fact]
        public async Task Reset_ConVaciarCola_LaEncoladaNoLlegaAlServidorYLaSiguienteSi()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string marca = Marca();
            string testigo = Path.Combine(_sshd.Directorio, $"testigo_cola_{marca}");
            ResultadoComando bloqueo = await h.EjecutarAsync(Destino, "printf '%s_%s\\n' en marcha; sleep 30", esperarSegundos: 0, timeoutSegundos: 120).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, bloqueo.Id, "en_marcha");
            ResultadoComando encolada = await h.EjecutarAsync(Destino, $"/usr/bin/touch '{testigo}'", esperarSegundos: 0).ComoComando();

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, vaciarCola: true);
            ResultadoComando final = await h.LeerSalidaAsync(encolada.Id, esperarSegundos: 15).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo siguiente", esperarSegundos: 30).ComoComando();

            // Assert
            salida.WriteLine($"reinicio '{reinicio.Mensaje}'; encolada {final.Estado} aviso '{final.Aviso}'; testigo={File.Exists(testigo)}; siguiente {siguiente.Estado} '{siguiente.Salida}'");
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = File.Exists(testigo).Should().BeFalse("la encolada no llegó al servidor");
            _ = reinicio.Mensaje.Should().Contain(encolada.Id);
            _ = (siguiente.Estado, siguiente.Salida).Should().Be((EstadoPeticionEnum.Completado, "siguiente\n"));
        }

        // Con bash bloqueado en un read del terminal, lo que se fija es lo que hace native_ssh: el shell muere sin que se le mande
        // nada más y la petición termina Cancelado con el aviso del reset. Lo que bash haga con lo de detrás del read es de bash y
        // no se fija (como en EntradaRecomprobadaTests): al cerrarse el terminal, el read vuelve y bash puede ejecutar parte
        // de lo que sigue antes de atender el SIGHUP (la causa está inferida). Medido con testigos de archivo mirados
        // con el bash viejo ya muerto y sin ningún proceso de la línea vivo:
        // - en el sshd de estas pruebas (bash bajo 'fish -c', no es líder de su sesión): sin carga, la orden interna justo detrás
        //   del read corrió 10 de 10 y la primera externa 0 de 10; con 32 bucles de CPU, en un scope aparte o en el del sshd, la
        //   primera externa corrió 8 y 19 de 30, y una externa detrás de la interna, 4 y 18 de 30;
        // - en un sshd real (un contenedor de Debian, bash líder de su sesión): sin carga o con la carga en un scope aparte, nada
        //   (0 de 80); con la carga en el cgroup del propio servidor, 4 de 60 vueltas.
        // Por eso el testigo de la orden de detrás solo se imprime.
        [Fact]
        public async Task Reset_ConBashEnUnReadDelTerminal_ElShellMuereYLaPeticionTerminaCanceladaConSuAviso()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            int shell = await PidShellAsync(h);
            string marca = Marca();
            string testigo = Path.Combine(_sshd.Directorio, $"testigo_{marca}");
            ResultadoComando lanzado = await h.EjecutarAsync(Destino, $"printf '%s_%s\\n' en marcha; read -r x; /usr/bin/touch '{testigo}'", esperarSegundos: 0, timeoutSegundos: 120).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, lanzado.Id, "en_marcha");
            await EsperasPrueba.EsperarHastaAsync(() => LlamadaEnCurso(shell) == LlamadaRead, TimeSpan.FromSeconds(10));

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino);
            bool isShellMuerto = await MuereAsync(shell, "bash");
            ResultadoComando final = await h.LeerSalidaAsync(lanzado.Id, esperarSegundos: 15).ComoComando();

            // Assert
            salida.WriteLine($"reinicio '{reinicio.Mensaje}'; muerto sin otro comando={isShellMuerto}; testigo={File.Exists(testigo)} (de bash: no se fija); final {final.Estado} aviso '{final.Aviso}'");
            _ = reinicio.IsHecho.Should().BeTrue(reinicio.Mensaje);
            _ = isShellMuerto.Should().BeTrue("ssh_reset_shell cerró el canal del shell viejo: bash muere sin que se le mande nada más");
            _ = (final.Estado, final.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, (string?)SesionShell.AvisoCerradoPorReset));
        }

        // El número de la llamada read en /proc/<pid>/syscall: 0 en x86_64, 63 en arm64.
        private static readonly string LlamadaRead = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "63" : "0";

        // La llamada al sistema en que está bloqueado el proceso (el primer campo de /proc/<pid>/syscall). Solo lee /proc.
        private static string LlamadaEnCurso(int pid)
        {
            try
            {
                return File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/syscall").Split(' ')[0];
            }
            catch (IOException)
            {
                return "";
            }
        }

        // Lo lanzado con '&' en el shell viejo muere al cerrarlo (como al cerrar el terminal); lo lanzado con nohup o con setsid
        // sigue vivo. Sin otro comando en medio: lo de '&' muere tras responder ssh_reset_shell (acotado, como el bash), y lo de
        // nohup y setsid sigue vivo después. Los que siguen terminan solos (sleep 20).
        [Fact]
        public async Task Reset_LoLanzadoConAmpersandMuereYLoDeNohupOSetsidSigue()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string marca = Marca();
            ResultadoComando lanzados = await h.EjecutarAsync(Destino, $"sleep 20.1{marca} >/dev/null 2>&1 & echo \"A $!\"; nohup sleep 20.2{marca} >/dev/null 2>&1 & echo \"N $!\"; setsid sleep 20.3{marca} >/dev/null 2>&1 & echo \"S $!\"", esperarSegundos: 30).ComoComando();
            Dictionary<string, int> pids = lanzados.Salida.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Length > 2 && l[1] == ' ').ToDictionary(l => l[..1], l => int.Parse(l[2..], CultureInfo.InvariantCulture));
            await EsperasPrueba.EsperarHastaAsync(() => IsVivo(pids["A"], $"20.1{marca}") && IsVivo(pids["N"], $"20.2{marca}") && IsVivo(pids["S"], $"20.3{marca}"));

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino);
            bool isAmpersandAlResponder = IsVivo(pids["A"], $"20.1{marca}");
            bool isAmpersandMuerto = await MuereAsync(pids["A"], $"20.1{marca}");
            bool isNohup = IsVivo(pids["N"], $"20.2{marca}");
            bool isSetsid = IsVivo(pids["S"], $"20.3{marca}");

            // Assert
            salida.WriteLine($"lanzados '{lanzados.Salida}'; reinicio '{reinicio.Mensaje}'; & vivo al responder {isAmpersandAlResponder}, muerto después {isAmpersandMuerto}; vivos después: nohup {isNohup}, setsid {isSetsid}");
            _ = isAmpersandMuerto.Should().BeTrue("lo lanzado con '&' muere con el shell");
            _ = isNohup.Should().BeTrue();
            _ = isSetsid.Should().BeTrue();
        }
    }
}
