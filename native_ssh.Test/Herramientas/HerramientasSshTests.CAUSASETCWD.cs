using System.Linq;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas
{
    // Sin llegadas (por HTTP, o en el camino de la herramienta), lo que esperaba a un ssh_set_cwd que no se fijó da la causa
    // que decidió: la de ese ssh_set_cwd. «lo paró ssh_reset_shell con vaciarCola=true» solo si fue ese reset el que lo paró;
    // no si falló por su cuenta («la ruta no existe») y el reset llegó después, entre el fin de su espera y el error (los
    // ganchos abren esa ventana, que en producción es de microsegundos). Antes la causa salía de otra lectura
    // (SesionShell.VaciadaEn: algún reset con vaciarCola=true posterior a la llamada). Igual en un ssh_set_cwd relativo detrás
    // de otro que no se fijó.
    public sealed partial class HerramientasSshTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SetCwdQueFallaSolo_YUnResetPosteriorAntesDelError_LoDeDetrasNoCulpaAlReset(bool isConReset)
        {
            // Arrange: A (ssh_set_cwd a un directorio que no existe) espera tras un comando colgado; B (ssh_exec) espera a A.
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            Task<ResultadoDirectorioTrabajo> cwd = _herramientas.FijarDirectorioAsync("servidor", "/srv/ruta_inexistente");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
            Task<CallToolResult> exec = _herramientas.EjecutarAsync("servidor", "echo testigo_causa", esperarSegundos: 20);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando == 1);
            int veces = 0;
            bool isCwdTerminadoAlLlegarElReset = false;
            _herramientas.TrasEsperarCambiosDirectorioPrueba = () =>
            {
                if (!isConReset || Interlocked.Increment(ref veces) != 1)
                    return;
                isCwdTerminadoAlLlegarElReset = SpinWait.SpinUntil(() => cwd.IsCompleted, TimeSpan.FromSeconds(10));
                _ = _herramientas.ReiniciarShell("servidor", vaciarCola: true);
            };
            Exception? errorCwd;
            Exception? errorExec;
            try
            {
                // Act: se cancela el colgado; A valida y falla por su cuenta; con el reset, llega justo antes del error de B.
                _ = await _herramientas.CancelarAsync(colgado.Id);
                errorCwd = await Record.ExceptionAsync(() => cwd);
                errorExec = await Record.ExceptionAsync(() => exec);
            }
            finally
            {
                _herramientas.TrasEsperarCambiosDirectorioPrueba = null;
            }

            // Assert
            _ = errorCwd.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la ruta no existe");
            _ = isCwdTerminadoAlLlegarElReset.Should().Be(isConReset, "con el reset, A ya había fallado por su cuenta cuando llegó");
            _ = errorExec.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("del que dependía no se completó").And.Contain("(su respuesta, si llegó, dice por qué no se completó)").And.NotContain("lo paró ssh_reset_shell");
        }

        // El cliente cancela A justo cuando falla por su cuenta (el gancho cancela su token con la validación ya terminada): A da su
        // causa, así que nada dice que la cancelara el cliente, pero el SDK no responde a una llamada cancelada. Lo de detrás no da
        // por hecho que esa respuesta llegó.
        [Fact]
        public async Task SetCwdQueFallaSoloConSuLlamadaYaCancelada_LoDeDetrasNoDaPorHechoQueTuvoRespuesta()
        {
            // Arrange
            using CancellationTokenSource cancelacion = new();
            HerramientasSsh herramientas = new(_gestor, _opciones) { TrasFinalizarHerramientaPrueba = peticion => peticion.Herramienta == "ssh_set_cwd" ? cancelacion.CancelAsync() : Task.CompletedTask };
            ResultadoComando colgado = await herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            Task<ResultadoDirectorioTrabajo> cwd = herramientas.FijarDirectorioAsync("servidor", "/srv/ruta_inexistente", cancelacion.Token);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
            Task<CallToolResult> exec = herramientas.EjecutarAsync("servidor", "echo testigo_sin_respuesta", esperarSegundos: 20);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando == 1);

            // Act
            _ = await herramientas.CancelarAsync(colgado.Id);
            Exception? errorCwd = await Record.ExceptionAsync(() => cwd);
            Exception? errorExec = await Record.ExceptionAsync(() => exec);

            // Assert
            _ = cancelacion.IsCancellationRequested.Should().BeTrue("precondición: la llamada de A ya estaba cancelada al fallar");
            _ = errorCwd.Should().BeOfType<NativeSshException>("la causa es la suya, no la cancelación").Which.Message.Should().Contain("la ruta no existe");
            _ = errorExec.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("del que dependía no se completó").And.Contain("(su respuesta, si llegó, dice por qué no se completó)");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("testigo_sin_respuesta", StringComparison.Ordinal));
        }

        // Y al revés: el reset con vaciarCola=true paró a A (su orden aún esperaba en la cola), y lo de detrás lo dice.
        [Fact]
        public async Task SetCwdQueParaElResetConVaciarCola_LoDeDetrasDiceQueLoParoElReset()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            Task<ResultadoDirectorioTrabajo> cwd = _herramientas.FijarDirectorioAsync("servidor", "/srv");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
            Task<CallToolResult> exec = _herramientas.EjecutarAsync("servidor", "echo testigo_reset", esperarSegundos: 20);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando == 1);

            // Act
            _ = _herramientas.ReiniciarShell("servidor", vaciarCola: true);
            Exception? errorCwd = await Record.ExceptionAsync(() => cwd);
            Exception? errorExec = await Record.ExceptionAsync(() => exec);

            // Assert
            _ = errorCwd.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("vaciarCola=true");
            _ = errorExec.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("del que dependía no se completó: lo paró ssh_reset_shell con vaciarCola=true");
        }

        // El reset con vaciarCola=true para también lo que aún no había llegado a la cola: un ssh_set_cwd que esperaba a otro y,
        // al llegar a la cola tras el reset, se para (SesionShell.Encolar). Lo de detrás de él dice que lo paró el reset.
        [Fact]
        public async Task SetCwdQueParaElResetAlEntrarEnLaCola_LoDeDetrasDiceQueLoParoElReset()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            Task<ResultadoDirectorioTrabajo> cwd1 = _herramientas.FijarDirectorioAsync("servidor", "/srv/a");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
            Task<ResultadoDirectorioTrabajo> cwd2 = _herramientas.FijarDirectorioAsync("servidor", "/srv/b");
            Task<CallToolResult> exec = _herramientas.EjecutarAsync("servidor", "echo testigo_entrada", esperarSegundos: 20);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando == 1);

            // Act
            _ = _herramientas.ReiniciarShell("servidor", vaciarCola: true);
            Exception? error1 = await Record.ExceptionAsync(() => cwd1);
            Exception? error2 = await Record.ExceptionAsync(() => cwd2);
            Exception? errorExec = await Record.ExceptionAsync(() => exec);

            // Assert
            _ = error1.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("vaciarCola=true");
            _ = error2.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la llamada empezó antes de un ssh_reset_shell con vaciarCola=true");
            _ = errorExec.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("del que dependía no se completó: lo paró ssh_reset_shell con vaciarCola=true");
        }

        // Un ssh_set_cwd relativo (C) detrás de A, que falló por su cuenta; el reset llega entre el fin de la espera de C y su
        // error: C no culpa al reset.
        [Fact]
        public async Task SetCwdRelativoTrasUnoQueFallaSolo_YUnResetPosteriorAntesDelError_NoCulpaAlReset()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            Task<ResultadoDirectorioTrabajo> cwd = _herramientas.FijarDirectorioAsync("servidor", "/srv/ruta_inexistente");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
            int veces = 0;
            bool isCwdTerminadoAlLlegarElReset = false;
            _herramientas.TrasEsperarAnterioresSetCwdPrueba = ruta =>
            {
                if (ruta != "sub" || Interlocked.Increment(ref veces) != 1)
                    return;
                isCwdTerminadoAlLlegarElReset = SpinWait.SpinUntil(() => cwd.IsCompleted, TimeSpan.FromSeconds(10));
                _ = _herramientas.ReiniciarShell("servidor", vaciarCola: true);
            };
            Exception? errorCwd;
            Exception? errorRelativo;
            try
            {
                Task<ResultadoDirectorioTrabajo> relativo = _herramientas.FijarDirectorioAsync("servidor", "sub");

                // Act
                _ = await _herramientas.CancelarAsync(colgado.Id);
                errorCwd = await Record.ExceptionAsync(() => cwd);
                errorRelativo = await Record.ExceptionAsync(() => relativo);
            }
            finally
            {
                _herramientas.TrasEsperarAnterioresSetCwdPrueba = null;
            }

            // Assert
            _ = errorCwd.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la ruta no existe");
            _ = isCwdTerminadoAlLlegarElReset.Should().BeTrue("A ya había fallado por su cuenta cuando llegó el reset");
            _ = errorRelativo.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha fijado el directorio de trabajo: el ssh_set_cwd del que dependía no se completó: la ruta relativa 'sub'").And.NotContain("lo paró ssh_reset_shell");
        }

        // Y al revés: el reset con vaciarCola=true paró a A, y el ssh_set_cwd relativo de detrás lo dice.
        [Fact]
        public async Task SetCwdRelativoTrasUnoQueParaElResetConVaciarCola_DiceQueLoParoElReset()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            Task<ResultadoDirectorioTrabajo> cwd = _herramientas.FijarDirectorioAsync("servidor", "/srv");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
            Task<ResultadoDirectorioTrabajo> relativo = _herramientas.FijarDirectorioAsync("servidor", "sub");

            // Act
            _ = _herramientas.ReiniciarShell("servidor", vaciarCola: true);
            Exception? errorCwd = await Record.ExceptionAsync(() => cwd);
            Exception? errorRelativo = await Record.ExceptionAsync(() => relativo);

            // Assert
            _ = errorCwd.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("vaciarCola=true");
            _ = errorRelativo.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha fijado el directorio de trabajo: el ssh_set_cwd del que dependía no se completó: lo paró ssh_reset_shell con vaciarCola=true, y la ruta relativa 'sub'");
        }
    }
}
