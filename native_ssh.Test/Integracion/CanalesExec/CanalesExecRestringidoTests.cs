using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.CanalesExec
{
    // Canales exec contra un servidor cuyo shell de login tiene otro PATH (sin 'timeout', con un 'rg' propio) y MaxSessions 2.
    [Collection(ColeccionSshdRestringido.Nombre)]
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class CanalesExecRestringidoTests : IAsyncLifetime
    {
        private readonly SshdLocalRestringido _fixture;
        private readonly string _directorio = Path.Combine(Path.GetTempPath(), $"ns_restringido_{Guid.NewGuid():N}");
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public CanalesExecRestringidoTests(SshdLocalRestringido fixture)
        {
            _fixture = fixture;
            _ = Directory.CreateDirectory(_directorio);
            OpcionesNativeSsh opciones = fixture.Sshd.Opciones();
            _gestor = new GestorSesiones(
                fixture.Sshd.Fabrica(opciones),
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        private string Destino => _fixture.Sshd.Destino.Clave;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                await _gestor.DisposeAsync();
            }
            finally
            {
                if (Directory.Exists(_directorio))
                    Directory.Delete(_directorio, recursive: true);
            }
        }

        private async Task<string> ExecAsync(string script, double segundos = 30) =>
            Encoding.UTF8.GetString((await ConDiagnosticoAsync(_gestor.EjecutarExecAsync(Destino, script, TimeSpan.FromSeconds(segundos), CancellationToken.None))).Salida.Span);

        // Un canal que falla (p. ej. el servidor lo rechaza por MaxSessions) sale con las líneas de sesiones del log de sshd
        // (DEBUG3), para ver qué sesión seguía asignada.
        private async Task<ResultadoCanalExec> ConDiagnosticoAsync(Task<ResultadoCanalExec> canal)
        {
            try
            {
                return await canal;
            }
            catch (NativeSshException ex)
            {
                DepuracionInterna.Escribir($"canal exec fallido: {ex.Message}");
                throw new InvalidOperationException($"{ex.Message}\nSesiones en el log de sshd:\n{_fixture.SesionesDelLog()}", ex);
            }
        }

        [Fact]
        public async Task CanalesExec_UsanElPathDelLoginCapturadoPorElShell_YSshSearchVeSuRg()
        {
            // Arrange
            await File.WriteAllTextAsync(Path.Combine(_directorio, "a.txt"), "algo\n");

            // Act: sin shell PTY todavía, el canal exec solo tiene el PATH por defecto de sshd.
            string antes = await ExecAsync("command -v ns_sonda_path || echo sin-sonda");
            ResultadoComando rgDelShell = await _herramientas.EjecutarAsync(Destino, "command -v rg").ComoComando();
            string despues = await ExecAsync("command -v ns_sonda_path || echo sin-sonda");
            string busqueda = await _herramientas.BuscarAsync(Destino, "algo", _directorio);

            // Assert
            _ = antes.Should().Be("sin-sonda\n");
            _ = rgDelShell.Salida.Should().Be($"{_fixture.DirectorioLogin}/rg\n");
            _ = despues.Should().Be($"{_fixture.DirectorioLogin}/ns_sonda_path\n");
            // Este servidor no tiene 'timeout': los nombres de los binarios no se buscan, y la respuesta lo dice.
            _ = busqueda.Should().StartWith($"{SshdLocalRestringido.LineaRgFalso}\n\n[Puede haber ").And.Contain(LoQueCasa.PuedeHaberOtros).And.EndWith("]\n[motor: rg]");
        }

        [Fact]
        public async Task SinTimeoutEnElServidor_ElWatchdogMataElScriptYSusHijosAlVencer()
        {
            // Arrange: el shell captura un PATH sin 'timeout'.
            _ = await _herramientas.EjecutarAsync(Destino, "true").ComoComando();
            string sinTimeout = await ExecAsync("command -v timeout || echo sin-timeout");
            long hijo = 500_000 + Random.Shared.Next(100_000);
            long principal = hijo + 100_000;
            using ProcesosAnotados anotados = new();

            try
            {
                // Act
                ResultadoCanalExec ejecucion = await ConDiagnosticoAsync(_gestor.EjecutarExecAsync(Destino, $"{anotados.AnotarGrupo}sleep {hijo} & trap '' TERM; sleep {principal}; wait", TimeSpan.FromSeconds(2), CancellationToken.None));
                string vivos = await CanalesExecIntegracionTests.EsperarSinProcesosSleepAsync(hijo, principal);

                // Assert
                _ = sinTimeout.Should().Be("sin-timeout\n");
                _ = vivos.Should().BeEmpty();
                _ = ejecucion.CodigoSalida.Should().Be(124);
            }
            finally
            {
                anotados.Matar();
            }
        }

        [Fact]
        public async Task MaxSessionsAlcanzado_MensajeClaroYElShellSigueDisponible()
        {
            // Arrange: el shell ocupa una de las dos sesiones que admite el servidor (su apertura no va en el bucle de
            // comandos: se espera a que termine para que las lecturas no se adelanten).
            ResultadoComando largo = await _herramientas.EjecutarAsync(Destino, "sleep 4; echo fin", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarSesiones().Single().IsShellActivo);
            await File.WriteAllTextAsync(Path.Combine(_directorio, "a.txt"), "uno\n");

            // Act: cuatro canales a la vez (el cupo local) con un solo hueco en el servidor. El que lo consigue lo ocupa hasta que
            // los otros tres se han rechazado (tras sus reintentos, que con la máquina cargada pueden pasar de un segundo): antes lo
            // ocupaba un segundo fijo, y un reintento que llegaba después entraba.
            string testigo = Path.Combine(_directorio, "testigo");
            string orden = $"i=0; while [ ! -e '{testigo}' ] && [ $i -lt 600 ]; do sleep 0.05; i=$((i+1)); done; echo ok";
            Task<ResultadoCanalExec>[] intentos = [.. Enumerable.Range(0, 4).Select(_ => _gestor.EjecutarExecAsync(Destino, orden, TimeSpan.FromSeconds(60), CancellationToken.None))];
            await EsperasPrueba.EsperarHastaAsync(() => intentos.Count(t => t.IsFaulted) >= 3, EsperasPrueba.LimiteShell);
            await File.WriteAllTextAsync(testigo, string.Empty);
            List<string> rechazos = [];
            int correctos = 0;
            foreach (Task<ResultadoCanalExec> intento in intentos)
                try
                {
                    correctos += (await intento).CodigoSalida == 0 ? 1 : 0;
                }
                catch (NativeSshException ex)
                {
                    rechazos.Add(ex.Message);
                }

            ResultadoComando fin = await _herramientas.LeerSalidaAsync(largo.Id, desdeByte: 0, esperarSegundos: 20).ComoComando();
            ResultadoComando otro = await _herramientas.EjecutarAsync(Destino, "echo sigue").ComoComando();
            string lectura = await _herramientas.LeerArchivoAsync(Destino, Path.Combine(_directorio, "a.txt"));

            // Assert
            _ = correctos.Should().Be(1);
            _ = rechazos.Should().HaveCount(3).And.AllSatisfy(m => m.Should().Contain("límite de sesiones").And.Contain("MaxSessions").And.Contain("sigue disponible"));
            _ = fin.Salida.Should().Be("fin\n");
            _ = otro.Salida.Should().Be("sigue\n");
            _ = lectura.Should().Be("[Líneas 1-1 de 1]\nuno\n");
            _ = _herramientas.Estado().Sesiones.Single().ConexionesAbiertas.Should().Be(1);
        }
    }
}
