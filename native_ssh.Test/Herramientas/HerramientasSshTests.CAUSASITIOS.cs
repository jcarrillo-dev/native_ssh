using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Herramientas
{
    // Los otros tres sitios donde ssh_reset_shell con vaciarCola=true para una orden de un ssh_set_cwd (A) y la marca
    // (Peticion.IsParadaPorVaciarCola), para que lo que esperaba a A (B, un ssh_exec) dé esa causa: la orden que ya tenía el bucle
    // (el reset se queda con su final), la que esperaba su turno para entrar en la cola, y la que llega a esperarlo cuando el
    // reset ya pasó. Con vaciarCola=true, B dice «lo paró ssh_reset_shell con vaciarCola=true»; sin él, no.
    public sealed partial class HerramientasSshTests
    {
        // La orden de A que ya tenía el bucle (tomada, sin enviar: un gestor propio con TrasTomarPeticionPrueba la retiene): el
        // reset, con vaciarCola o sin él, se queda con su final (TryReservarFinal), y solo con vaciarCola=true la marca.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SetCwdConSuOrdenTomada_LoDeDetrasDiceQueLoParoElResetSoloConVaciarCola(bool isVaciarCola)
        {
            // Arrange
            TaskCompletionSource tomada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int retenidas = 0;
            Peticion? orden = null;
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                MaxBytesPorRespuesta = 16,
                EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300),
                TrasTomarPeticionPrueba = peticion =>
                {
                    if (peticion.Herramienta != "ssh_set_cwd" || Interlocked.Increment(ref retenidas) != 1)
                        return Task.CompletedTask;
                    orden = peticion;
                    _ = tomada.TrySetResult();
                    return soltar.Task;
                }
            };
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            Exception? errorCwd;
            Exception? errorExec;
            try
            {
                _ = await herramientas.EjecutarAsync("servidor", "echo abre", esperarSegundos: 10).ComoComando();
                Task<ResultadoDirectorioTrabajo> cwd = herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto");
                await tomada.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Task<CallToolResult> exec = herramientas.EjecutarAsync("servidor", "echo testigo_tomada", esperarSegundos: 20);
                await EsperasPrueba.EsperarHastaAsync(() => gestor.CambiosDirectorio.Esperando == 1);

                // Act: el reset con la orden de A retenida (tomada, sin enviar); después se suelta.
                _ = herramientas.ReiniciarShell("servidor", vaciarCola: isVaciarCola);
                _ = soltar.TrySetResult();
                errorCwd = await Record.ExceptionAsync(() => cwd.WaitAsync(TimeSpan.FromSeconds(15)));
                errorExec = await Record.ExceptionAsync(() => exec.WaitAsync(TimeSpan.FromSeconds(15)));
            }
            finally
            {
                _ = soltar.TrySetResult();
            }

            // Assert
            _ = orden!.IsParadaPorVaciarCola.Should().Be(isVaciarCola);
            _ = errorCwd.Should().BeOfType<NativeSshException>();
            string mensaje = errorExec.Should().BeOfType<NativeSshException>().Which.Message;
            _ = mensaje.Should().Contain("del que dependía no se completó");
            _ = mensaje.Contains("lo paró ssh_reset_shell con vaciarCola=true", StringComparison.Ordinal).Should().Be(isVaciarCola, mensaje);
        }

        // La orden de A espera su turno para entrar en la cola (LlegadaConTurno, sin filtro) cuando llega el reset: con
        // vaciarCola=true la para en la lista de espera y la marca. Sin él no la toca: al cumplirse su turno, A se fija y B corre.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SetCwdEnEsperaDeTurno_LoDeDetrasDiceQueLoParoElResetSoloConVaciarCola(bool isVaciarCola)
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "echo abre", esperarSegundos: 10).ComoComando();
            LlegadaConTurno llegada = new();
            Task<ResultadoDirectorioTrabajo> cwd = ConLlegadaAsync(llegada, () => _herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto"));
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
            Task<CallToolResult> exec = _herramientas.EjecutarAsync("servidor", "echo testigo_turno", esperarSegundos: 20);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando == 1);

            // Act: el reset con la orden de A esperando su turno; después se cumple el turno.
            _ = _herramientas.ReiniciarShell("servidor", vaciarCola: isVaciarCola);
            llegada.Turno.SetResult();
            Exception? errorCwd = await Record.ExceptionAsync(() => cwd.WaitAsync(TimeSpan.FromSeconds(15)));
            Exception? errorExec = await Record.ExceptionAsync(() => exec.WaitAsync(TimeSpan.FromSeconds(15)));

            // Assert
            if (isVaciarCola)
            {
                _ = errorCwd.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la llamada empezó antes de un ssh_reset_shell con vaciarCola=true");
                _ = errorExec.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("del que dependía no se completó: lo paró ssh_reset_shell con vaciarCola=true");
            }
            else
            {
                _ = errorCwd.Should().BeNull();
                _ = errorExec.Should().BeNull();
            }
        }

        // La orden de A llega a esperar su turno cuando el reset ya pasó (A empezó antes que el reset): A se retiene tras su
        // espera a los ssh_set_cwd anteriores (TrasEsperarAnterioresSetCwdPrueba) hasta que B espera y pasa el reset. Con
        // vaciarCola=true, al soltarla su orden se para al anotarse en la espera (SesionShell.AnotarEnEsperaDeTurno, con el turno
        // aún sin cumplir) y se marca. Sin él, espera su turno, A se fija y B corre.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SetCwdQueSeAnotaEnEsperaTrasElReset_LoDeDetrasDiceQueLoParoElResetSoloConVaciarCola(bool isVaciarCola)
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "echo abre", esperarSegundos: 10).ComoComando();
            LlegadaConTurno llegada = new();
            using ManualResetEventSlim enGancho = new(false);
            using ManualResetEventSlim seguir = new(false);
            _herramientas.TrasEsperarAnterioresSetCwdPrueba = ruta =>
            {
                if (ruta != "/var/www/proyecto")
                    return;
                enGancho.Set();
                _ = seguir.Wait(TimeSpan.FromSeconds(20));
            };
            Exception? errorCwd;
            Exception? errorExec;
            try
            {
                Task<ResultadoDirectorioTrabajo> cwd = Task.Run(() => ConLlegadaAsync(llegada, () => _herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto")));
                _ = enGancho.Wait(TimeSpan.FromSeconds(10));
                Task<CallToolResult> exec = _herramientas.EjecutarAsync("servidor", "echo testigo_anotar", esperarSegundos: 20);
                await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando == 1);

                // Act: el reset pasa con A retenida (aún sin orden); después se suelta A. Con vaciarCola=true su orden se para al
                // anotarse, sin que el turno se haya cumplido; sin él, se cumple su turno cuando ya espera.
                _ = _herramientas.ReiniciarShell("servidor", vaciarCola: isVaciarCola);
                seguir.Set();
                if (isVaciarCola)
                    _ = await Record.ExceptionAsync(() => cwd.WaitAsync(TimeSpan.FromSeconds(15)));
                else
                    await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
                _ = llegada.Turno.TrySetResult();
                errorCwd = await Record.ExceptionAsync(() => cwd.WaitAsync(TimeSpan.FromSeconds(15)));
                errorExec = await Record.ExceptionAsync(() => exec.WaitAsync(TimeSpan.FromSeconds(15)));
            }
            finally
            {
                _herramientas.TrasEsperarAnterioresSetCwdPrueba = null;
                seguir.Set();
            }

            // Assert
            if (isVaciarCola)
            {
                _ = errorCwd.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la llamada empezó antes de un ssh_reset_shell con vaciarCola=true");
                _ = errorExec.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("del que dependía no se completó: lo paró ssh_reset_shell con vaciarCola=true");
            }
            else
            {
                _ = errorCwd.Should().BeNull();
                _ = errorExec.Should().BeNull();
            }
        }

        // El error de un ssh_set_cwd cuya orden se paró sin haber entrado en la cola (esperaba su turno) no dice que «seguía en la
        // cola»: dice lo que es cierto también ahí, que no llegó a enviarse al shell.
        [Fact]
        public async Task SetCwdParadoEnEsperaDeTurno_SuErrorDiceQueNoLlegoAEnviarseAlShell()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "echo abre", esperarSegundos: 10).ComoComando();
            LlegadaConTurno llegada = new();
            Task<ResultadoDirectorioTrabajo> cwd = ConLlegadaAsync(llegada, () => _herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto"));
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));

            // Act
            _ = _herramientas.ReiniciarShell("servidor", vaciarCola: true);
            llegada.Turno.SetResult();
            Exception? errorCwd = await Record.ExceptionAsync(() => cwd.WaitAsync(TimeSpan.FromSeconds(15)));

            // Assert
            _ = errorCwd.Should().BeOfType<NativeSshException>().Which.Message.Should().EndWith("El comando no llegó a enviarse al shell: el directorio de trabajo sigue siendo $HOME (~).").And.NotContain("seguía en la cola");
        }
    }
}
