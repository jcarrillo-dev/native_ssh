using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas
{
    // Lo que dependía de algo que no llegó a pasar no se ejecuta: lo que esperaba a un ssh_set_cwd que terminó sin fijarse
    // (falló, lo cortó ssh_cancel o ssh_reset_shell) falla sin enviar nada, y con ssh_reset_shell y vaciarCola=true nada del
    // destino que empezó antes del reset llega al shell después (ni lo que esperaba a un ssh_set_cwd, ni el segundo paso de una
    // herramienta, ni lo que abre el shell para medir el $HOME).
    public sealed partial class HerramientasSshTests
    {
        private const string FraseSetCwdNoCompletado = "del que dependía no se completó";
        private const string FraseParadaPorElReset = "ssh_reset_shell con vaciarCola=true";

        // Un ssh_set_cwd en curso (esperando su turno tras un comando largo) a un directorio que no existe, y lo que depende de
        // él lanzado en el mismo turno: un ssh_exec y una escritura con ruta relativa. El ssh_set_cwd falla, y los dos fallan sin
        // enviar nada (antes corrían en el directorio anterior: un 'rm -rf *' habría borrado allí).
        [Fact]
        public async Task SetCwdQueFalla_LoQueLoEsperaba_FallaSinEnviarNada()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            Task<ResultadoDirectorioTrabajo> cwd = _herramientas.FijarDirectorioAsync("servidor", "/srv/ruta_inexistente");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
            Task<ModelContextProtocol.Protocol.CallToolResult> exec = _herramientas.EjecutarAsync("servidor", "echo testigo_del_exec", esperarSegundos: 20);
            Task<ResultadoEscritura> escritura = _herramientas.EscribirArchivoAsync("servidor", "relativa.txt", "contenido");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando == 2);

            // Act
            _ = await _herramientas.CancelarAsync(colgado.Id);
            Exception? errorCwd = await Record.ExceptionAsync(() => cwd);
            Exception? errorExec = await Record.ExceptionAsync(() => exec);
            Exception? errorEscritura = await Record.ExceptionAsync(() => escritura);

            // Assert
            string[] comandos = [.. _fabrica.Ultima!.Comandos];
            string visto = $"cwd='{errorCwd?.Message}' exec='{errorExec?.Message}' escritura='{errorEscritura?.Message}' comandos=[{string.Join(" | ", comandos.Select(c => c.Length > 40 ? c[..40] : c))}]";
            _ = errorCwd.Should().NotBeNull(visto);
            _ = errorExec.Should().BeOfType<NativeSshException>(visto).Which.Message.Should().Contain(FraseSetCwdNoCompletado).And.Contain("No se ha enviado nada");
            _ = errorEscritura.Should().BeOfType<NativeSshException>(visto).Which.Message.Should().Contain(FraseSetCwdNoCompletado);
            _ = comandos.Should().NotContain(c => c.Contains("testigo_del_exec", StringComparison.Ordinal), visto);
            _ = comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal), "la escritura no se envió: " + visto);
        }

        // Un ssh_set_cwd que el cliente cancela (notifications/cancelled; la herramienta termina con OperationCanceledException
        // y el SDK no responde) después de registrar su cambio: lo que lo esperaba falla sin enviar nada, y su texto no remite a
        // la respuesta de ese ssh_set_cwd, que no la tiene.
        [Fact]
        public async Task SetCwdCanceladoPorElClienteEnSuHerramienta_LoQueLoEsperabaNoRemiteASuRespuesta()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            using CancellationTokenSource cancelacion = new();
            Task<ResultadoDirectorioTrabajo> cwd = _herramientas.FijarDirectorioAsync("servidor", "/srv/destino_cancelado", cancelacion.Token);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
            Task<ModelContextProtocol.Protocol.CallToolResult> exec = _herramientas.EjecutarAsync("servidor", "echo testigo_cancelado", esperarSegundos: 20);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando == 1);

            // Act
            await cancelacion.CancelAsync();
            Exception? errorCwd = await Record.ExceptionAsync(() => cwd);
            Exception? errorExec = await Record.ExceptionAsync(() => exec);
            _ = await _herramientas.CancelarAsync(colgado.Id);

            // Assert
            _ = errorCwd.Should().BeAssignableTo<OperationCanceledException>("la cancelación del cliente termina la herramienta así, y el SDK no responde");
            _ = errorExec.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(FraseSetCwdNoCompletado)
                .And.Contain("el cliente lo canceló, sin respuesta").And.NotContain("su respuesta");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("testigo_cancelado", StringComparison.Ordinal));
        }

        // Lo que llega cuando el ssh_set_cwd ya falló no lo espera (no hay cambio en curso): corre en el directorio anterior, el
        // que la respuesta de ese ssh_set_cwd dice que sigue. Es el límite de la barrera: solo protege a lo que llegó mientras
        // el cambio estaba en curso.
        [Fact]
        public async Task SetCwdYaFallado_LaLlamadaQueLlegaDespues_CorreEnElDirectorioAnterior()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto");
            Exception? errorCwd = await Record.ExceptionAsync(() => _herramientas.FijarDirectorioAsync("servidor", "/srv/ruta_inexistente"));

            // Act
            ResultadoComando r = await _herramientas.EjecutarAsync("servidor", "echo tras_el_fallo", esperarSegundos: 10).ComoComando();

            // Assert
            _ = errorCwd.Should().NotBeNull();
            _ = errorCwd!.Message.Should().Contain("/var/www/proyecto", "su respuesta dice que el directorio sigue siendo el anterior");
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = _fabrica.Ultima!.ComandosConDirectorio.Should().Contain("[en /var/www/proyecto]\necho tras_el_fallo");
        }

        // ssh_reset_shell con vaciarCola=true con un ssh_set_cwd en la cola y, esperándolo, un ssh_exec y una escritura con ruta
        // relativa (en el mismo turno): el reset quita el ssh_set_cwd, que no se fija, y lo que lo esperaba falla sin enviar
        // nada y dice que lo paró el reset (antes no estaba en la cola, el reset no lo nombraba y corría en el shell nuevo, en el
        // directorio anterior).
        [Fact]
        public async Task ResetConVaciarCola_LoQueEsperabaAUnSetCwd_FallaSinEnviarYDiceQueLoParoElReset()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto");
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            Task<ResultadoDirectorioTrabajo> cwd = _herramientas.FijarDirectorioAsync("servidor", "/srv/otro");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
            Task<ModelContextProtocol.Protocol.CallToolResult> exec = _herramientas.EjecutarAsync("servidor", "echo testigo_del_exec", esperarSegundos: 20);
            Task<ResultadoEscritura> escritura = _herramientas.EscribirArchivoAsync("servidor", "relativa.txt", "contenido");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando == 2);

            // Act
            ResultadoAccion reset = _herramientas.ReiniciarShell("servidor", vaciarCola: true);
            Exception? errorCwd = await Record.ExceptionAsync(() => cwd);
            Exception? errorExec = await Record.ExceptionAsync(() => exec);
            Exception? errorEscritura = await Record.ExceptionAsync(() => escritura);
            ResultadoComando despues = await _herramientas.EjecutarAsync("servidor", "echo despues", esperarSegundos: 10).ComoComando();

            // Assert
            string[] comandos = [.. _fabrica.Ultima!.Comandos];
            string visto = $"reset='{reset.Mensaje}' cwd='{errorCwd?.Message}' exec='{errorExec?.Message}' escritura='{errorEscritura?.Message}'";
            _ = errorCwd.Should().NotBeNull(visto);
            _ = errorExec.Should().BeOfType<NativeSshException>(visto).Which.Message.Should().Contain(FraseSetCwdNoCompletado).And.Contain(FraseParadaPorElReset);
            _ = errorEscritura.Should().BeOfType<NativeSshException>(visto).Which.Message.Should().Contain(FraseSetCwdNoCompletado).And.Contain(FraseParadaPorElReset);
            _ = comandos.Should().NotContain(c => c.Contains("testigo_del_exec", StringComparison.Ordinal), visto);
            _ = comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal), visto);
            _ = despues.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = _fabrica.Ultima.ComandosConDirectorio.Should().Contain("[en /var/www/proyecto]\necho despues", "el directorio sigue siendo el anterior");
        }

        // Una escritura que espera en la cola (detrás de un comando en marcha) y ssh_reset_shell con vaciarCola=true: se quita sin
        // enviarla, el reset la nombra y su error lo dice. Quitar de la cola vale para las peticiones de las herramientas, no solo
        // para las de ssh_exec.
        [Fact]
        public async Task ResetConVaciarCola_UnaEscrituraEncolada_NoLlegaAlServidorYLoDice()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            Task<ResultadoEscritura> escritura = _herramientas.EscribirArchivoAsync("servidor", "/srv/vaciada.txt", "hola");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.IsHerramienta && p.Estado == EstadoPeticionEnum.Encolado));
            string idEscritura = _gestor.ListarPeticiones().First(p => p.IsHerramienta && p.Estado == EstadoPeticionEnum.Encolado).IdTexto;

            // Act
            ResultadoAccion reset = _herramientas.ReiniciarShell("servidor", vaciarCola: true);
            Exception? error = await Record.ExceptionAsync(() => escritura.WaitAsync(TimeSpan.FromSeconds(30)));

            // Assert
            string visto = $"reset='{reset.Mensaje}' error='{error?.Message}'";
            _ = reset.Mensaje.Should().Contain(idEscritura, visto);
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal), visto);
            _ = error.Should().NotBeNull(visto);
            _ = error!.Message.Should().Contain("no se ha modificado").And.Contain(NativeSsh.Sesion.Shell.SesionShell.AvisoQuitadaDeLaCola, visto);
        }

        // ssh_reset_shell con vaciarCola=true entre la lectura y la escritura de un ssh_replace_file_content: la escritura, que
        // aún no estaba en la cola, no llega al shell nuevo y el error dice que la paró el reset.
        [Fact]
        public async Task ResetConVaciarCola_EntreLaLecturaYLaEscrituraDeUnReemplazo_NoEscribe()
        {
            // Arrange
            HerramientasSsh? h = null;
            h = new HerramientasSsh(_gestor, _opciones)
            {
                AntesDeEncolarReemplazoPrueba = etapa =>
                {
                    if (etapa == "escritura")
                        _ = h!.ReiniciarShell("servidor", vaciarCola: true);
                    return Task.CompletedTask;
                }
            };

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync("servidor", "/srv/editar.txt", "linea 2", "LINEA 2"));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(FraseParadaPorElReset).And.Contain("no se ha modificado");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal), "la escritura no llegó al shell");
        }

        // ssh_reset_shell con vaciarCola=true entre la validación y la fijación de un ssh_set_cwd: la fijación no llega al shell
        // nuevo, el directorio no cambia y el error dice que la paró el reset.
        [Fact]
        public async Task ResetConVaciarCola_EntreLaValidacionYLaFijacionDeSetCwd_NoLoFija()
        {
            // Arrange
            HerramientasSsh? h = null;
            h = new HerramientasSsh(_gestor, _opciones)
            {
                AntesDeEncolarFijacionPrueba = () =>
                {
                    _ = h!.ReiniciarShell("servidor", vaciarCola: true);
                    return Task.CompletedTask;
                }
            };

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.FijarDirectorioAsync("servidor", "/var/www/proyecto"));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(FraseParadaPorElReset);
            _ = _gestor.ListarSesiones().Single().DirectorioTrabajo.Should().BeNull("el directorio no se fijó");
            _ = _fabrica.Ultima!.Fijaciones("/var/www/proyecto").Should().Be(0, "la fijación no llegó al shell");
        }

        // ssh_reset_shell con vaciarCola=true justo cuando una escritura con ruta relativa (sin ssh_set_cwd) va a abrir el shell
        // para medir el $HOME: esa apertura no llega al shell, no se escribe nada y el error dice que la paró el reset.
        [Fact]
        public async Task ResetConVaciarCola_AntesDeAbrirElShellParaElHome_LaEscrituraNoSeHace()
        {
            // Arrange
            HerramientasSsh h = new(_gestor, _opciones);
            h.AntesDeAbrirShellParaElHomePrueba = () =>
            {
                _ = h.ReiniciarShell("servidor", vaciarCola: true);
                return Task.CompletedTask;
            };

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.EscribirArchivoAsync("servidor", "relativa.txt", "contenido"));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(FraseParadaPorElReset);
            _ = (_fabrica.Ultima?.ShellsAbiertos ?? 0).Should().Be(0, "el shell no se abrió para medir el $HOME");
        }
        // Un ssh_set_cwd con una ruta relativa detrás de otro que no se fija: partiría del directorio que dejara el anterior, así
        // que tampoco se fija y lo dice (antes se resolvía contra el directorio de antes).
        [Fact]
        public async Task SetCwdRelativoDetrasDeUnoQueFalla_NoSeFijaYLoDice()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            Task<ResultadoDirectorioTrabajo> primero = _herramientas.FijarDirectorioAsync("servidor", "/srv/ruta_inexistente");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_set_cwd" && p.Estado == EstadoPeticionEnum.Encolado));
            Task<ResultadoDirectorioTrabajo> relativo = _herramientas.FijarDirectorioAsync("servidor", "subdirectorio");

            // Act
            _ = await _herramientas.CancelarAsync(colgado.Id);
            Exception? errorPrimero = await Record.ExceptionAsync(() => primero);
            Exception? errorRelativo = await Record.ExceptionAsync(() => relativo);

            // Assert
            _ = errorPrimero.Should().NotBeNull();
            _ = errorRelativo.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(FraseSetCwdNoCompletado).And.Contain("subdirectorio");
            _ = _gestor.ListarSesiones().Single().DirectorioTrabajo.Should().BeNull();
        }

        // La respuesta de ssh_reset_shell con vaciarCola=true dice que lo que ya estaba en marcha y aún no había llegado a la cola
        // tampoco llegará al shell; sin vaciarCola, no lo dice.
        [Fact]
        public async Task ResetConVaciarCola_LaRespuestaDiceQueLoEnMarchaNoLlegaAlShell()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "echo abre", esperarSegundos: 10).ComoComando();

            // Act
            ResultadoAccion conVaciar = _herramientas.ReiniciarShell("servidor", vaciarCola: true);
            ResultadoAccion sinVaciar = _herramientas.ReiniciarShell("servidor");

            // Assert
            _ = conVaciar.Mensaje.Should().Contain("aún no había llegado a la cola").And.Contain("tampoco llegará al shell");
            _ = sinVaciar.Mensaje.Should().NotContain("tampoco llegará al shell");
        }
    }
}
