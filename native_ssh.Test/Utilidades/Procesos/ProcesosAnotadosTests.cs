using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // ProcesosAnotados solo manda señales a procesos comprobados: cada pid se anota con su instante de arranque (el campo 22
    // de /proc/<pid>/stat) y, antes de la señal, se comprueba que ese pid sigue siendo ese proceso. Un pid anotado que terminó
    // y ahora es de otro proceso del usuario (con otro instante de arranque) no recibe nada. Los procesos de estas pruebas
    // son 'sleep' propios, lanzados aquí y parados por su Process.
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ProcesosAnotadosTests
    {
        // Un hijo que acaba de arrancar arrancó «ahora» (con un margen), no hace una hora: lo que usan las pruebas de logs para
        // reconocer el proceso de pausa de su podman por la hora de su pause.pid.
        [Fact]
        public void IsArrancadoCercaDe_UnHijoRecienArrancado()
        {
            // Arrange
            using Process hijo = Process.Start("sleep", "300")!;
            try
            {
                // Act
                bool isAhora = ProcesosAnotados.IsArrancadoCercaDe(hijo.Id, DateTime.UtcNow, TimeSpan.FromSeconds(5));
                bool isHaceUnaHora = ProcesosAnotados.IsArrancadoCercaDe(hijo.Id, DateTime.UtcNow.AddHours(-1), TimeSpan.FromSeconds(5));

                // Assert
                _ = isAhora.Should().BeTrue();
                _ = isHaceUnaHora.Should().BeFalse();
            }
            finally
            {
                hijo.Kill();
            }
        }

        [Fact]
        public void AnotarUltimo_GuardaElPidConSuInstanteDeArranque()
        {
            // Arrange
            using ProcesosAnotados anotados = new();

            // Act
            _ = BashLocal.Ejecutar($"sleep 300 >/dev/null 2>&1 & {anotados.AnotarUltimo}");
            string[] campos = File.ReadAllText(anotados.Fichero).Trim().Split(' ');

            // Assert
            _ = campos.Should().HaveCount(3, "tipo, pid e instante de arranque");
            _ = campos[0].Should().Be("p");
            _ = campos[2].Should().Be(InstanteArranque(int.Parse(campos[1], CultureInfo.InvariantCulture)));
        }

        // El pid anotado con otro instante de arranque (como uno que terminó y ahora es de otro proceso) no recibe la señal; el
        // anotado con el suyo, detrás en el mismo fichero, sí. Cuando este ha muerto, la señal del primero ya se habría enviado:
        // sigue vivo, sin parar y sin ninguna señal pendiente (una que no mata, como SIGSTOP, también se vería).
        [Fact]
        public async Task Matar_UnPidQueYaEsDeOtroProceso_NoRecibeNadaYElAnotadoConSuInstanteSi()
        {
            // Arrange
            using Process ajeno = Process.Start("sleep", "300")!;
            using Process propio = Process.Start("sleep", "301")!;
            try
            {
                using ProcesosAnotados anotados = new();
                await File.WriteAllTextAsync(anotados.Fichero, $"p {ajeno.Id} 1\np {propio.Id} {InstanteArranque(propio.Id)}\n");

                // Act
                anotados.Matar();
                await EsperasPrueba.EsperarHastaAsync(() => propio.HasExited, EsperasPrueba.LimiteShell);

                // Assert
                _ = ajeno.HasExited.Should().BeFalse();
                NoRecibioNada(ajeno.Id);
            }
            finally
            {
                ajeno.Kill();
                propio.Kill();
            }
        }

        // Lo mismo para MatarHijos: los hijos de un pid anotado con otro instante de arranque no reciben nada.
        [Fact]
        public async Task MatarHijos_DeUnPidQueYaEsDeOtroProceso_NoRecibenNada()
        {
            // Arrange: 'padre' es un bash con un 'sleep' hijo; 'testigo', otro con el suyo, anotado con su instante.
            using Process padre = Process.Start("bash", ["-c", "sleep 302 & wait"])!;
            using Process testigo = Process.Start("bash", ["-c", "sleep 303 & wait"])!;
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => Hijos(padre.Id).Length > 0 && Hijos(testigo.Id).Length > 0, EsperasPrueba.LimiteShell);
                int hijoAjeno = Hijos(padre.Id)[0];
                using ProcesosAnotados anotados = new();
                await File.WriteAllTextAsync(anotados.Fichero, $"p {padre.Id} 1\np {testigo.Id} {InstanteArranque(testigo.Id)}\n");

                // Act
                anotados.MatarHijos("KILL");
                await EsperasPrueba.EsperarHastaAsync(() => testigo.HasExited, EsperasPrueba.LimiteShell);

                // Assert
                _ = Directory.Exists($"/proc/{hijoAjeno}").Should().BeTrue();
                NoRecibioNada(hijoAjeno);
            }
            finally
            {
                padre.Kill(entireProcessTree: true);
                testigo.Kill(entireProcessTree: true);
            }
        }

        // El grupo anotado cuyo número es ahora el pid de un proceso arrancado después de anotarlo (el número se reutilizó)
        // no recibe nada.
        [Fact]
        public async Task Matar_UnGrupoCuyoNumeroEsDeUnProcesoPosterior_NoRecibeNada()
        {
            // Arrange: 'ajeno' es líder de su grupo (setsid) y arrancó después del instante anotado (1: el arranque del sistema).
            using Process ajeno = Process.Start("setsid", ["sleep", "304"])!;
            using Process propio = Process.Start("sleep", "305")!;
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => GrupoDe(ajeno.Id) == ajeno.Id, EsperasPrueba.LimiteShell);
                using ProcesosAnotados anotados = new();
                await File.WriteAllTextAsync(anotados.Fichero, $"g {ajeno.Id} 1\np {propio.Id} {InstanteArranque(propio.Id)}\n");

                // Act
                anotados.Matar();
                await EsperasPrueba.EsperarHastaAsync(() => propio.HasExited, EsperasPrueba.LimiteShell);

                // Assert
                _ = ajeno.HasExited.Should().BeFalse();
                NoRecibioNada(ajeno.Id);
            }
            finally
            {
                ajeno.Kill();
                propio.Kill();
            }
        }

        // SiSigueSiendo solo ejecuta la orden si el pid sigue teniendo ese instante de arranque (aquí, el del proceso de pruebas).
        [Fact]
        public void SiSigueSiendo_SoloConElInstanteDeArranqueDelPid()
        {
            // Act
            string conOtro = BashLocal.Ejecutar(ProcesosAnotados.SiSigueSiendo(Environment.ProcessId, "1", "echo corre"));
            string conElSuyo = BashLocal.Ejecutar(ProcesosAnotados.SiSigueSiendo(Environment.ProcessId, InstanteArranque(Environment.ProcessId), "echo corre"));

            // Assert
            _ = conOtro.Should().BeEmpty();
            _ = conElSuyo.Should().Be("corre");
        }

        // El campo 22 de /proc/<pid>/stat (instante de arranque en ticks desde el arranque del sistema), contado tras el ')'
        // del nombre, que puede llevar espacios.
        private static string InstanteArranque(int pid)
        {
            string linea = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
            return linea[(linea.LastIndexOf(')') + 2)..].Split(' ')[19];
        }

        private static int GrupoDe(int pid)
        {
            string linea = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
            return int.Parse(linea[(linea.LastIndexOf(')') + 2)..].Split(' ')[2], CultureInfo.InvariantCulture);
        }

        private static int[] Hijos(int pid)
        {
            string ruta = $"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/task/{pid.ToString(CultureInfo.InvariantCulture)}/children";
            return File.Exists(ruta) ? [.. File.ReadAllText(ruta).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(h => int.Parse(h, CultureInfo.InvariantCulture))] : [];
        }

        // Un proceso que no recibió ninguna señal: no está parado (una que no mata, como SIGSTOP, lo dejaría en «T») ni tiene
        // ninguna pendiente. Un SIGKILL no queda pendiente: lo que lo dice es que siga vivo, que lo mira quien llama.
        private static void NoRecibioNada(int pid)
        {
            _ = EstadoDe(pid).Should().NotBe('T', "no se le mandó ninguna señal que lo parara");
            _ = SenalesPendientes(pid).Should().BeEmpty("no se le mandó ninguna señal");
        }

        // El estado del proceso (el campo 3 de /proc/<pid>/stat, tras el ')' del nombre).
        private static char EstadoDe(int pid)
        {
            string linea = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
            return linea[linea.LastIndexOf(')') + 2];
        }

        // Las señales pendientes del proceso (SigPnd y ShdPnd de /proc/<pid>/status), por número.
        private static int[] SenalesPendientes(int pid)
        {
            ulong mascara = 0;
            foreach (string linea in File.ReadLines($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/status"))
                if (linea.StartsWith("SigPnd:", StringComparison.Ordinal) || linea.StartsWith("ShdPnd:", StringComparison.Ordinal))
                    mascara |= ulong.Parse(linea[7..].Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return [.. Enumerable.Range(1, 64).Where(n => (mascara & (1UL << (n - 1))) != 0)];
        }
    }
}
