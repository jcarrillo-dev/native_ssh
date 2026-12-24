using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // La guarda de las señales del arnés (SenalesComprobadas) no manda nada a un proceso que no desciende del maestro, aunque
    // sea propio y esté bien anotado: el caso del padre de un falso cuyo script ya murió, que es el subreaper (el gestor de
    // servicios del usuario). Aquí el «maestro» es el propio proceso de las pruebas, y el huérfano, una subshell que lanzó un
    // bash ya terminado y que acaba sola cuando la prueba cierra su entrada (sin ninguna señal). Las pruebas que rechazan
    // usan un envío que solo anota lo que se mandaría: ni sin la guarda llegaría nada a un proceso ajeno.
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class SenalesComprobadasTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_senales_{Guid.NewGuid():N}")).FullName;

        private string Registro => Path.Combine(_directorio, "enviadas");

        // El envío de las pruebas: anota «<alcance> <señal> <pid>» en vez de mandarla.
        private string EnvioQueAnota => $"ns_enviar() {{ printf '%s\\n' \"$*\" >> '{Registro}'; }}";

        private static SenalesComprobadas.Maestro EstaPrueba => new(Environment.ProcessId, ProcesosAnotados.InstanteArranque(Environment.ProcessId));

        [Fact]
        public async Task Mandar_AUnHuerfanoPropio_LoRechazaSinMandarNada()
        {
            // Arrange
            await using Huerfano huerfano = await Huerfano.CrearAsync();

            // Act
            Action mandar = () => SenalesComprobadas.Mandar("TERM", EstaPrueba, [new(new(huerfano.Pid, huerfano.Instante, "bash"))], EnvioQueAnota);

            // Assert
            _ = mandar.Should().Throw<InvalidOperationException>()
                .WithMessage($"No se manda SIGTERM (bash {huerfano.Pid.ToString(CultureInfo.InvariantCulture)}): RECHAZADA: el pid {huerfano.Pid.ToString(CultureInfo.InvariantCulture)} no desciende del maestro del sshd propio*");
            _ = File.Exists(Registro).Should().BeFalse(File.Exists(Registro) ? File.ReadAllText(Registro) : string.Empty);
        }

        // El caso de M-H tal cual: el «padre» de un proceso cuyo padre murió es el subreaper. Con su instante y su nombre
        // verdaderos (lo que daría un 'ps' en ese momento), no desciende del maestro y no recibe nada.
        [Fact]
        public async Task Mandar_AlPadreDeUnHuerfano_LoRechazaSinMandarNada()
        {
            // Arrange
            await using Huerfano huerfano = await Huerfano.CrearAsync();
            int subreaper = Huerfano.PadreDe(huerfano.Pid);
            string nombre = File.ReadAllText($"/proc/{subreaper.ToString(CultureInfo.InvariantCulture)}/comm").Trim();

            // Act
            Action mandar = () => SenalesComprobadas.Mandar("KILL", EstaPrueba, [new(new(subreaper, ProcesosAnotados.InstanteArranque(subreaper), nombre), SenalesComprobadas.Alcance.Hijos), new(new(subreaper, ProcesosAnotados.InstanteArranque(subreaper), nombre))], EnvioQueAnota);

            // Assert: si el subreaper es init, ni siquiera se compone la orden (un pid 1 nunca se señala).
            _ = subreaper.Should().NotBe(Environment.ProcessId);
            _ = mandar.Should().Throw<Exception>().Where(e => e is ArgumentOutOfRangeException || e.Message.Contains("no desciende del maestro del sshd propio", StringComparison.Ordinal));
            _ = File.Exists(Registro).Should().BeFalse(File.Exists(Registro) ? File.ReadAllText(Registro) : string.Empty);
        }

        // Con el envío real: el huérfano propio sigue vivo, sin parar y sin ninguna señal pendiente.
        [Fact]
        public async Task Mandar_ConElEnvioReal_AUnHuerfanoPropio_NoLeLlegaNada()
        {
            // Arrange
            await using Huerfano huerfano = await Huerfano.CrearAsync();

            // Act
            Action mandar = () => SenalesComprobadas.Mandar("USR1", EstaPrueba, [new(new(huerfano.Pid, huerfano.Instante, "bash"))]);

            // Assert
            _ = mandar.Should().Throw<InvalidOperationException>().WithMessage("*no desciende del maestro del sshd propio*");
            _ = ProcesosAnotados.InstanteArranque(huerfano.Pid).Should().Be(huerfano.Instante, "sigue vivo");
            _ = File.ReadAllText($"/proc/{huerfano.Pid.ToString(CultureInfo.InvariantCulture)}/status").Split('\n')
                .Where(l => l.StartsWith("SigPnd:", StringComparison.Ordinal) || l.StartsWith("ShdPnd:", StringComparison.Ordinal))
                .Should().AllSatisfy(l => l.Split('\t')[1].Trim('0', '\n').Should().BeEmpty("no se le mandó ninguna señal"));
        }

        // Un pid propio que desciende del maestro pero con otro instante (como uno que terminó y es ya de otro proceso), u otro
        // nombre, tampoco recibe nada; con los dos bien, sí (el envío que anota funciona).
        [Theory]
        [InlineData("instante")]
        [InlineData("nombre")]
        [InlineData("bien")]
        public void Mandar_AUnHijoPropio_SoloConSuInstanteYSuNombre(string caso)
        {
            // Arrange
            using Process hijo = Process.Start("sleep", "300")!;
            try
            {
                string instante = ProcesosAnotados.InstanteArranque(hijo.Id);
                SenalesComprobadas.Proceso proceso = new(hijo.Id, caso == "instante" ? "1" : instante, caso == "nombre" ? "bash" : "sleep");

                // Act
                Exception? error = Record.Exception(() => SenalesComprobadas.Mandar("TERM", EstaPrueba, [new(proceso)], EnvioQueAnota));

                // Assert
                if (caso == "bien")
                {
                    _ = error.Should().BeNull();
                    _ = File.ReadAllText(Registro).Should().Be($"pid TERM {hijo.Id.ToString(CultureInfo.InvariantCulture)}\n");
                }
                else
                {
                    _ = error.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain(caso == "instante" ? "ya no es el proceso anotado" : "se llama «sleep», no «bash»");
                    _ = File.Exists(Registro).Should().BeFalse();
                }
            }
            finally
            {
                hijo.Kill();
            }
        }

        // Los listados de los procesos del sshd propio, cuyos pids las pruebas señalan después, solo corren con el maestro que
        // arrancó: con otro instante (el pid ya sería otro proceso) no se lista nada y la prueba falla. El «maestro» es el
        // propio proceso de las pruebas; nada recibe ninguna señal.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ListarDelMaestro_SoloConElMaestroQueArranco(bool isMismoInstante)
        {
            // Arrange
            string listado = Path.Combine(_directorio, "listado");
            SenalesComprobadas.Maestro maestro = isMismoInstante ? EstaPrueba : new(Environment.ProcessId, "1");

            // Act
            Exception? error = Record.Exception(() => _ = SenalesComprobadas.ListarDelMaestro(maestro, $"echo listado | tee '{listado}'"));

            // Assert
            if (isMismoInstante)
            {
                _ = error.Should().BeNull();
                _ = File.ReadAllText(listado).Should().Be("listado\n");
            }
            else
            {
                _ = error.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Contain("ya no es el proceso que arrancó (instante anotado 1, ahora «");
                _ = File.Exists(listado).Should().BeFalse("con el maestro cambiado no se lista nada");
            }
        }

        // Con el envío real, al hijo propio comprobado le llega la señal.
        [Fact]
        public async Task Mandar_ConElEnvioReal_AUnHijoPropio_LeLlega()
        {
            // Arrange
            using Process hijo = Process.Start("sleep", "300")!;
            try
            {
                // Act
                SenalesComprobadas.Mandar("TERM", EstaPrueba, [new(new(hijo.Id, ProcesosAnotados.InstanteArranque(hijo.Id), "sleep"))]);

                // Assert
                await EsperasPrueba.EsperarHastaAsync(() => hijo.HasExited, EsperasPrueba.LimiteShell);
            }
            finally
            {
                if (!hijo.HasExited)
                    hijo.Kill();
            }
        }

        // Dentro de un falso (OrdenAlAncestro): el padre del bash que la corre es el proceso de las pruebas (no es un bash: no
        // recibe nada y el motivo queda anotado); con un bash entre medias, el padre es ese bash, que desciende del maestro.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OrdenAlAncestro_SoloAlBashQueDesciendeDelMaestro(bool isConBashIntermedio)
        {
            // Arrange
            string rechazo = Path.Combine(_directorio, "rechazo");
            string orden = SenalesComprobadas.OrdenAlAncestro("TERM", EstaPrueba, 1, "bash", rechazo, EnvioQueAnota);
            string guion = Path.Combine(_directorio, "guion.sh");
            File.WriteAllText(guion, orden);

            // Act
            _ = BashLocal.Ejecutar(isConBashIntermedio ? $"bash '{guion}'; true" : $"exec bash '{guion}'");

            // Assert
            if (isConBashIntermedio)
            {
                _ = File.Exists(rechazo).Should().BeFalse(File.Exists(rechazo) ? File.ReadAllText(rechazo) : string.Empty);
                _ = File.ReadAllText(Registro).Should().MatchRegex("^pid TERM [0-9]+\n$");
            }
            else
            {
                _ = File.ReadAllText(rechazo).Should().StartWith("RECHAZADA: ").And.Contain("se llama");
                _ = File.Exists(Registro).Should().BeFalse();
            }
        }

        public void Dispose()
        {
            foreach (string archivo in Directory.GetFiles(_directorio))
                File.Delete(archivo);
            Directory.Delete(_directorio);
        }

        // Una subshell de bash cuyo padre (otro bash) ya terminó: la recoge el subreaper. Lee de un tubo que tiene la prueba y
        // termina sola al cerrarlo (EOF), sin señales.
        private sealed class Huerfano : IAsyncDisposable
        {
            private readonly Process _lanzador;

            private Huerfano(Process lanzador, int pid, string instante)
            {
                _lanzador = lanzador;
                Pid = pid;
                Instante = instante;
            }

            public int Pid { get; }

            public string Instante { get; }

            public static async Task<Huerfano> CrearAsync()
            {
                ProcessStartInfo inicio = new("bash", ["-c", "exec 3<&0; ( read -r _ <&3 ) </dev/null >/dev/null 2>&1 & echo $!"]) { RedirectStandardInput = true, RedirectStandardOutput = true };
                Process lanzador = Process.Start(inicio)!;
                int padre = lanzador.Id;
                int pid = int.Parse(lanzador.StandardOutput.ReadLine()!, CultureInfo.InvariantCulture);
                string instante = ProcesosAnotados.InstanteArranque(pid);
                await lanzador.WaitForExitAsync().WaitAsync(EsperasPrueba.LimiteShell);
                await EsperasPrueba.EsperarHastaAsync(() => PadreDe(pid) != padre, EsperasPrueba.LimiteShell);
                return new Huerfano(lanzador, pid, instante);
            }

            // El padre de un pid (campo 4 de /proc/<pid>/stat).
            public static int PadreDe(int pid)
            {
                string linea = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
                return int.Parse(linea[(linea.LastIndexOf(')') + 2)..].Split(' ')[1], CultureInfo.InvariantCulture);
            }

            public async ValueTask DisposeAsync()
            {
                // EOF en su entrada: la subshell termina sola.
                _lanzador.StandardInput.Close();
                await EsperasPrueba.EsperarHastaAsync(() => !IsVivo(), EsperasPrueba.LimiteShell);
                _lanzador.Dispose();
            }

            // Vivo mientras su pid siga siendo ese proceso y no sea un zombi. Si muere entre abrir y leer su stat, el núcleo da ESRCH: un
            // IOException que no es de los de «no existe».
            private bool IsVivo()
            {
                try
                {
                    string linea = File.ReadAllText($"/proc/{Pid.ToString(CultureInfo.InvariantCulture)}/stat");
                    string[] campos = linea[(linea.LastIndexOf(')') + 2)..].Split(' ');
                    return campos[19] == Instante && campos[0] != "Z";
                }
                catch (IOException)
                {
                    return false;
                }
            }
        }
    }
}
