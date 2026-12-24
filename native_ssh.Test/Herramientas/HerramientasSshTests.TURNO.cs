using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Herramientas
{
    // Qué orden de cada herramienta es la última por el shell (ILlegadaLlamada.PasoEnLaCola con isUltimoPaso): desde que entra
    // en la cola, lo que llegó detrás con el mismo texto de destino puede entrar. Una llegada de prueba (sin nada delante)
    // anota cada paso en orden y cuántas peticiones le abrió la herramienta. Y la orden que espera su turno (GestorSesiones):
    // entra al cumplirse; si se agota, termina cancelada sin enviarse y con el aviso; ssh_cancel, ssh_disconnect y un reset con
    // vaciarCola=true la paran sin que llegue al shell; y el paso se avisa una sola vez.
    public sealed partial class HerramientasSshTests
    {
        // La llamada corre con la llegada fijada, como tras el filtro del transporte (el AsyncLocal no sale de aquí).
        private static async Task<T> ConLlegadaAsync<T>(ILlegadaLlamada llegada, Func<Task<T>> llamada)
        {
            InstantesLlamadas.FijarLlegada(llegada);
            return await llamada();
        }

        [Fact]
        public async Task Turno_ElComandoDeSshExecEsSuUltimoPaso()
        {
            // Arrange
            LlegadaQueAnota llegada = new();

            // Act
            _ = await ConLlegadaAsync(llegada, () => _herramientas.EjecutarAsync("servidor", "echo turno", esperarSegundos: 10));

            // Assert
            _ = llegada.Pasos.Should().Equal([true]);
            _ = llegada.Peticiones.Should().Be(1);
        }

        [Fact]
        public async Task Turno_LaEscrituraEsElUltimoPasoDeSshWriteFile()
        {
            // Arrange
            LlegadaQueAnota llegada = new();

            // Act
            _ = await ConLlegadaAsync(llegada, () => _herramientas.EscribirArchivoAsync("servidor", "/srv/turno.txt", "hola"));

            // Assert
            _ = llegada.Pasos.Should().Equal([true]);
        }

        // La lectura va primero y no es el último paso: lo de detrás aún no puede entrar entre ella y la escritura.
        [Fact]
        public async Task Turno_LaEscrituraYNoLaLecturaEsElUltimoPasoDeSshReplaceFileContent()
        {
            // Arrange
            LlegadaQueAnota llegada = new();

            // Act
            _ = await ConLlegadaAsync(llegada, () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "/srv/turno.txt", "linea 2", "LINEA 2"));

            // Assert
            _ = llegada.Pasos.Should().Equal([false, true]);
        }

        // La validación primero; la fijación, el último paso. Con ruta "", la vuelta a $HOME es el último (antes, si hace falta,
        // la apertura del shell para medir el $HOME).
        [Theory]
        [InlineData("/srv/turno")]
        [InlineData("")]
        public async Task Turno_LaFijacionEsElUltimoPasoDeSshSetCwd(string ruta)
        {
            // Arrange
            LlegadaQueAnota llegada = new();

            // Act
            _ = await ConLlegadaAsync(llegada, () => _herramientas.FijarDirectorioAsync("servidor", ruta));

            // Assert
            bool[] pasos = llegada.Pasos;
            _ = pasos.Should().NotBeEmpty();
            _ = pasos[^1].Should().BeTrue("la fijación (o la vuelta a $HOME) es lo último que manda por el shell");
            _ = pasos.Count(p => p).Should().Be(1);
            if (ruta.Length > 0)
                _ = pasos.Should().Equal([false, true]);
        }
        // La orden de un ssh_exec cuya llamada espera su turno: responde 'Encolado' con su id sin haber llegado al shell.
        private async Task<(LlegadaConTurno Llegada, ResultadoComando Lanzada)> LanzarConTurnoAsync(string comando)
        {
            LlegadaConTurno llegada = new();
            ResultadoComando lanzada = await ConLlegadaAsync(llegada, () => _herramientas.EjecutarAsync("servidor", comando, esperarSegundos: 0)).ComoComando();
            return (llegada, lanzada);
        }

        private bool IsEnviado(string comando) => _fabrica.Ultima?.Comandos.Contains(comando) == true;

        [Fact]
        public async Task Turno_AlCumplirseLaOrdenEntraYSeEjecuta()
        {
            // Arrange
            (LlegadaConTurno llegada, ResultadoComando lanzada) = await LanzarConTurnoAsync("echo turno_cumplido");
            bool isEnviadaAntes = IsEnviado("echo turno_cumplido");

            // Act
            llegada.Turno.SetResult();
            ResultadoComando fin = await _herramientas.LeerSalidaAsync(lanzada.Id, esperarSegundos: 10).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => llegada.PasosAplazados == 1);

            // Assert
            _ = lanzada.Estado.Should().Be(EstadoPeticionEnum.Encolado);
            _ = isEnviadaAntes.Should().BeFalse("espera su turno");
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = IsEnviado("echo turno_cumplido").Should().BeTrue();
            _ = llegada.PasosAplazados.Should().Be(1);
        }

        [Fact]
        public async Task Turno_SiSeAgotaElTope_TerminaCanceladaSinEnviarseYConElAviso()
        {
            // Arrange
            (LlegadaConTurno llegada, ResultadoComando lanzada) = await LanzarConTurnoAsync("echo turno_agotado");

            // Act
            llegada.Turno.SetException(new TimeoutException("aviso del turno agotado (prueba)"));
            ResultadoComando fin = await _herramientas.LeerSalidaAsync(lanzada.Id, esperarSegundos: 10).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => llegada.PasosAplazados == 1);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = fin.Aviso.Should().Be("aviso del turno agotado (prueba)");
            _ = IsEnviado("echo turno_agotado").Should().BeFalse();
            _ = llegada.PasosAplazados.Should().Be(1);
        }

        [Fact]
        public async Task Turno_CanceladaMientrasEspera_NoLlegaAlShell()
        {
            // Arrange
            (LlegadaConTurno llegada, ResultadoComando lanzada) = await LanzarConTurnoAsync("echo turno_cancelado");

            // Act
            _ = await _herramientas.CancelarAsync(lanzada.Id);
            llegada.Turno.SetResult();
            await EsperasPrueba.EsperarHastaAsync(() => llegada.PasosAplazados == 1);
            ResultadoComando fin = await _herramientas.LeerSalidaAsync(lanzada.Id, esperarSegundos: 10).ComoComando();

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = IsEnviado("echo turno_cancelado").Should().BeFalse();
        }

        // La sesión no llegó a conectarse (la orden esperaba su turno sin haber entrado en la cola): ssh_disconnect la descarta, y
        // el aviso es el de la sesión descartada, como en ssh_set_cwd (antes, «La sesión se cerró antes de ejecutar el comando.»).
        [Fact]
        public async Task Turno_LaSesionSeCierraMientrasEspera_TerminaSinEnviarse()
        {
            // Arrange
            (LlegadaConTurno llegada, ResultadoComando lanzada) = await LanzarConTurnoAsync("echo turno_cierre");

            // Act
            _ = await _herramientas.DesconectarAsync("servidor");
            ResultadoComando fin = await _herramientas.LeerSalidaAsync(lanzada.Id, esperarSegundos: 10).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => llegada.PasosAplazados == 1);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = fin.Aviso.Should().Be(SesionShell.MensajeDescartadaSinConectar(fin.Destino));
            _ = IsEnviado("echo turno_cierre").Should().BeFalse();
        }

        // Una orden que terminó mientras esperaba su turno (ssh_cancel) no entra en la cola al cumplirse: con el shell ocupado,
        // ssh_status la contaría en comandosEnCola hasta que el bucle la descartara.
        [Fact]
        public async Task Turno_LaCanceladaMientrasEspera_NoCuentaEnLaColaDeSshStatus()
        {
            // Arrange: el shell, ocupado con un comando que no termina.
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            (LlegadaConTurno llegada, ResultadoComando lanzada) = await LanzarConTurnoAsync("echo turno_ocupado");
            _ = await _herramientas.CancelarAsync(lanzada.Id);

            // Act
            llegada.Turno.SetResult();
            await EsperasPrueba.EsperarHastaAsync(() => llegada.PasosAplazados == 1);
            int enCola = SesionesDeEstado()["ana@servidor:22"].GetProperty("comandosEnCola").GetInt32();
            _ = await _herramientas.CancelarAsync(colgado.Id);

            // Assert
            _ = enCola.Should().Be(0, "la cancelada no entra en la cola, y el comando en marcha no cuenta como encolado");
            _ = IsEnviado("echo turno_ocupado").Should().BeFalse();
        }

        // Un ssh_reset_shell con vaciarCola=true que llega mientras la orden espera su turno la para al momento, sin enviarla, y su
        // respuesta la nombra por su id (el modelo ya tenía ese id, con «Encolado»: si no lo nombrara, la daría por viva); cuando
        // le llega el turno, ya no entra.
        [Fact]
        public async Task Turno_UnResetConVaciarColaLaNombraYLaParaSinEsperarSuTurno()
        {
            // Arrange
            (LlegadaConTurno llegada, ResultadoComando lanzada) = await LanzarConTurnoAsync("echo turno_vaciado");

            // Act
            ResultadoAccion reset = _herramientas.ReiniciarShell("servidor", vaciarCola: true);
            ResultadoComando trasElReset = await _herramientas.LeerSalidaAsync(lanzada.Id).ComoComando();
            llegada.Turno.SetResult();
            await EsperasPrueba.EsperarHastaAsync(() => llegada.PasosAplazados == 1);
            ResultadoComando fin = await _herramientas.LeerSalidaAsync(lanzada.Id).ComoComando();

            // Assert
            _ = reset.Mensaje.Should().Contain(lanzada.Id, "la respuesta del reset nombra lo que para, también lo que esperaba su turno");
            _ = trasElReset.Estado.Should().Be(EstadoPeticionEnum.Cancelado, "el reset la para al momento, sin esperar a su turno");
            _ = trasElReset.Aviso.Should().Be(SesionShell.AvisoParadaPorElReset);
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = IsEnviado("echo turno_vaciado").Should().BeFalse();
        }

        // Con una en la cola (detrás de un comando que no termina) y otra esperando su turno, el reset con vaciarCola=true nombra
        // las dos, cada una una vez: primero la de la cola, después la que esperaba su turno.
        [Fact]
        public async Task Turno_ResetConVaciarCola_NombraLaDeLaColaYLaQueEsperaSuTurno()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, colgado.Id, "empezando");
            ResultadoComando enLaCola = await _herramientas.EjecutarAsync("servidor", "echo en_la_cola", esperarSegundos: 0).ComoComando();
            (LlegadaConTurno llegada, ResultadoComando enSuTurno) = await LanzarConTurnoAsync("echo en_su_turno");

            // Act
            ResultadoAccion reset = _herramientas.ReiniciarShell("servidor", vaciarCola: true);
            ResultadoComando finCola = await _herramientas.LeerSalidaAsync(enLaCola.Id, esperarSegundos: 10).ComoComando();
            ResultadoComando finTurno = await _herramientas.LeerSalidaAsync(enSuTurno.Id).ComoComando();
            llegada.Turno.SetResult();
            await EsperasPrueba.EsperarHastaAsync(() => llegada.PasosAplazados == 1);

            // Assert
            _ = Apariciones(reset.Mensaje, enLaCola.Id).Should().Be(1, reset.Mensaje);
            _ = Apariciones(reset.Mensaje, enSuTurno.Id).Should().Be(1, reset.Mensaje);
            _ = reset.Mensaje.IndexOf(enLaCola.Id, StringComparison.Ordinal).Should().BeLessThan(reset.Mensaje.IndexOf(enSuTurno.Id, StringComparison.Ordinal));
            _ = finCola.Aviso.Should().Be(SesionShell.AvisoQuitadaDeLaCola);
            _ = finTurno.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = finTurno.Aviso.Should().Be(SesionShell.AvisoParadaPorElReset);
            _ = IsEnviado("echo en_la_cola").Should().BeFalse();
            _ = IsEnviado("echo en_su_turno").Should().BeFalse();
        }

        // El turno que se cumple a la vez que el reset con vaciarCola=true: en cada ronda, la respuesta del reset nombra la orden
        // si y solo si el reset la paró sin enviarla (de la cola, esperando su turno, o ya tomada por la cola y aún sin enviar), y
        // una sola vez; si llegó a enviarse, no la nombra.
        [Fact]
        public async Task Turno_ResetALaVezQueSeCumpleElTurno_NombraUnaVezSoloLoQueParoSinEnviar()
        {
            // Arrange
            const int Rondas = 40;
            Dictionary<string, int> desenlaces = [];
            List<string> fallos = [];

            // Act
            for (int ronda = 0; ronda < Rondas; ronda++)
            {
                string comando = $"echo carrera_{ronda}";
                (LlegadaConTurno llegada, ResultadoComando lanzada) = await LanzarConTurnoAsync(comando);
                using ManualResetEventSlim salida = new(false);
                Task<ResultadoAccion> reset = Task.Run(() =>
                {
                    salida.Wait();
                    return _herramientas.ReiniciarShell("servidor", vaciarCola: true);
                });
                Task turno = Task.Run(() =>
                {
                    salida.Wait();
                    llegada.Turno.SetResult();
                });
                salida.Set();
                ResultadoAccion respuesta = await reset.WaitAsync(TimeSpan.FromSeconds(10));
                await turno.WaitAsync(TimeSpan.FromSeconds(10));
                ResultadoComando fin = await _herramientas.LeerSalidaAsync(lanzada.Id, esperarSegundos: 10).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => llegada.PasosAplazados == 1);
                bool isEnviada = IsEnviado(comando);
                bool isParadaSinEnviar = !isEnviada && fin.Estado == EstadoPeticionEnum.Cancelado && (fin.Aviso == SesionShell.AvisoQuitadaDeLaCola || fin.Aviso == SesionShell.AvisoParadaPorElReset || fin.Aviso == SesionShell.AvisoNoEnviadaPorReset);
                int nombrada = Apariciones(respuesta.Mensaje, lanzada.Id);
                string desenlace = isParadaSinEnviar ? $"parada ({(fin.Aviso == SesionShell.AvisoQuitadaDeLaCola ? "de la cola" : fin.Aviso == SesionShell.AvisoParadaPorElReset ? "en su turno" : "tomada sin enviar")})" : isEnviada ? $"enviada ({fin.Estado})" : $"otro ({fin.Estado}: {fin.Aviso})";
                desenlaces[desenlace] = desenlaces.GetValueOrDefault(desenlace) + 1;
                if (nombrada != (isParadaSinEnviar ? 1 : 0))
                    fallos.Add($"ronda {ronda}: {desenlace}, nombrada {nombrada} vez(ces): '{respuesta.Mensaje}'");
            }

            // Assert
            string resumen = string.Join("; ", desenlaces.Select(p => $"{p.Key}={p.Value}"));
            _ = fallos.Should().BeEmpty($"desenlaces: {resumen}; {string.Join(" | ", fallos.Take(3))}");
        }

        // Una orden cuya llamada llegó antes que un ssh_reset_shell con vaciarCola=true que ya respondió (sin verla: aún no tenía
        // petición) se para al aplazarse, antes de que su llamada responda: la respuesta ya lo dice, en lugar de «Encolado».
        [Fact]
        public async Task Turno_LlamadaAnteriorAUnResetYaPasado_SeParaAlAplazarseYSuRespuestaLoDice()
        {
            // Arrange: la llegada se anota antes del reset; su orden se crea después.
            LlegadaConTurno llegada = new();
            _ = await _herramientas.EjecutarAsync("servidor", "echo abre", esperarSegundos: 10).ComoComando();
            _ = _herramientas.ReiniciarShell("servidor", vaciarCola: true);

            // Act
            ResultadoComando lanzada = await ConLlegadaAsync(llegada, () => _herramientas.EjecutarAsync("servidor", "echo tras_el_reset", esperarSegundos: 0)).ComoComando();
            llegada.Turno.SetResult();
            await EsperasPrueba.EsperarHastaAsync(() => llegada.PasosAplazados == 1);

            // Assert
            _ = lanzada.Estado.Should().Be(EstadoPeticionEnum.Cancelado, "su llamada llegó antes que el reset, que ya pasó");
            _ = lanzada.Aviso.Should().Be(SesionShell.AvisoParadaPorElReset);
            _ = IsEnviado("echo tras_el_reset").Should().BeFalse();
        }

        // La fila de ssh_status de una orden que espera su turno: sale con su id, «Encolado» y su comando desde que la llamada
        // responde. No cuenta en comandosEnCola de su sesión, que es la cola del shell, en la que aún no ha entrado.
        [Fact]
        public async Task Turno_LaQueEsperaSuTurno_SaleEnSshStatusConSuFila()
        {
            // Arrange
            (LlegadaConTurno llegada, ResultadoComando lanzada) = await LanzarConTurnoAsync("echo fila_turno");

            // Act
            ResultadoEstado estado = _herramientas.Estado();
            int enCola = SesionesDeEstado()["ana@servidor:22"].GetProperty("comandosEnCola").GetInt32();
            llegada.Turno.SetResult();
            ResultadoComando fin = await _herramientas.LeerSalidaAsync(lanzada.Id, esperarSegundos: 10).ComoComando();

            // Assert
            ResumenPeticion fila = estado.Peticiones.Should().ContainSingle(p => p.Id == lanzada.Id).Which;
            _ = fila.Estado.Should().Be(EstadoPeticionEnum.Encolado);
            _ = fila.Comando.Should().Be("echo fila_turno");
            _ = enCola.Should().Be(0, "comandosEnCola cuenta la cola del shell, y la orden aún no ha entrado en ella");
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado);
        }

        private static int Apariciones(string texto, string id)
        {
            int veces = 0;
            for (int i = texto.IndexOf(id, StringComparison.Ordinal); i >= 0; i = texto.IndexOf(id, i + id.Length, StringComparison.Ordinal))
                veces++;
            return veces;
        }
    }
}
