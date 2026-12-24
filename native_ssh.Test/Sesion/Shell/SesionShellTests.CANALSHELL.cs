using FluentAssertions;
using System.Diagnostics;
using System.Linq;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    public partial class SesionShellTests
    {
        [Fact]
        public async Task CierreDelCanalQueElServidorNoConfirma_NoDetieneLaCola()
        {
            // Arrange: cerrar el canal no vuelve hasta que el servidor confirma, y no confirma (su bash no muere al perder
            // el terminal); el proceso en curso ignora Ctrl+C, así que hay que cerrar el canal.
            using ManualResetEventSlim confirmacion = new(false);
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            fabrica.Ultima!.CanalActual!.RetenerCierre(confirmacion);
            Stopwatch reloj = Stopwatch.StartNew();
            Peticion terco;
            Peticion siguiente;

            try
            {
                // Act
                terco = await EjecutarAsync(sesion, "terco", timeoutSegundos: 1);
                siguiente = await EjecutarAsync(sesion, "dos");
            }
            finally
            {
                confirmacion.Set();
            }

            // Assert: quien cierra espera como mucho un segundo y la cola sigue con un shell nuevo.
            _ = terco.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(siguiente).Should().Be("eco:dos\n");
            _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
            _ = fabrica.Ultima.ShellsAbiertos.Should().Be(2);
        }

        [Fact]
        public async Task CanalAbandonadoConLaEntradaColgadaHastaCerrarLaSesion_SeCierraAlLiberarseLaConexionYNoAntes()
        {
            // Arrange: la entrada no termina hasta que se libera la conexión (ssh_disconnect).
            FabricaFalsa fabrica = new(Guion);
            SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            fabrica.Ultima!.ColgarEscrituras();
            CanalFalso viejo = fabrica.Ultima.CanalActual!;
            Task<bool> entrada = Task.Run(() => sesion.EnviarEntrada(colgado, "datos", isEnviarEnter: true));
            await EsperasPrueba.EsperarHastaAsync(() => viejo.EscriturasColgadas == 1);
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            await Task.Delay(300);
            bool isDispuestoAntesDeCerrar = viejo.IsDispuesto;

            // Act
            await sesion.DisposeAsync().AsTask().WaitAsync(Limite);
            Func<Task> entradaAlCerrar = () => entrada.WaitAsync(Limite);
            NativeSshException fallo = (await entradaAlCerrar.Should().ThrowAsync<NativeSshException>()).Which;
            await EsperasPrueba.EsperarHastaAsync(() => viejo.IsDispuesto);

            // Assert: la entrada falla al cerrarse la conexión y dice en qué estado terminó ya el comando.
            _ = isDispuestoAntesDeCerrar.Should().BeFalse();
            _ = viejo.CierresConEscrituraEnCurso.Should().Be(0);
            _ = fallo.Message.Should().Contain("parte de la entrada").And.Contain("ya había terminado como cancelado").And.NotContain("termina como cancelado");
        }

        [Fact]
        public async Task CanalAbandonado_CuentaParaElCupoDeCanalesExecHastaQueSeCierra()
        {
            // Arrange: un shell abandonado con su entrada retenida y los canales exec que se abran, sin terminar.
            using SemaphoreSlim bloqueo = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoExec = bloqueo };
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            viejo.RetenerEscrituras(retencion);
            Task<bool> entrada = Task.Run(() => sesion.EnviarEntrada(colgado, "datos", isEnviarEnter: true));
            await EsperasPrueba.EsperarHastaAsync(() => viejo.EscriturasRetenidas == 1);
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            Task<ResultadoCanalExec>[] lecturas = [.. Enumerable.Range(0, SesionShell.MaxCanalesExecSimultaneos - 1).Select(_ => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(30), CancellationToken.None))];
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima.ExecActivos == SesionShell.MaxCanalesExecSimultaneos - 1);

            // Act: una lectura más no obtiene cupo mientras el shell abandonado siga abierto; al cerrarse, sí.
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)))
                .Should().ThrowAsync<NativeSshException>()).Which;
            string? avisoSesionConElAbandonado = sesion.AvisoEscrituraBloqueada;
            int abandonados = sesion.ShellsAbandonados;
            retencion.Set();
            _ = await entrada.WaitAsync(Limite);
            await EsperasPrueba.EsperarHastaAsync(() => viejo.IsDispuesto);
            await EsperasPrueba.EsperarHastaAsync(() => sesion.ShellsAbandonados == 0);
            _ = bloqueo.Release(SesionShell.MaxCanalesExecSimultaneos + 1);
            _ = await Task.WhenAll(lecturas).WaitAsync(Limite);
            ResultadoCanalExec otra = await sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None).WaitAsync(Limite);

            // Assert
            _ = error.Message.Should().Contain("sin llegar a obtener canal").And.Contain("shell abandonado");
            _ = abandonados.Should().Be(1);
            _ = avisoSesionConElAbandonado.Should().Contain("shell anterior").And.Contain("ssh_disconnect");
            _ = sesion.AvisoEscrituraBloqueada.Should().BeNull();
            _ = otra.CodigoSalida.Should().Be(0);
            _ = fabrica.Ultima.MaxExecSimultaneos.Should().Be(SesionShell.MaxCanalesExecSimultaneos - 1);
        }

        [Fact]
        public async Task RechazoDelServidorConUnShellAbandonado_ElShellYLasLecturasLoNombranYNoMandanEsperarALecturasQueNoHay()
        {
            // Arrange: un shell abandonado (entrada retenida) ocupa una sesión y el
            // servidor rechaza los canales nuevos (MaxSessions), sin ninguna lectura en curso.
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            viejo.RetenerEscrituras(retencion);
            Task<bool> entrada = Task.Run(() => sesion.EnviarEntrada(colgado, "datos", isEnviarEnter: true));
            await EsperasPrueba.EsperarHastaAsync(() => viejo.EscriturasRetenidas == 1);
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            fabrica.Ultima.IsRechazandoAperturas = true;

            // Act
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");
            NativeSshException lectura = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;
            int lecturasActivas = sesion.CanalesExecActivos;
            retencion.Set();
            _ = await entrada.WaitAsync(Limite);
            await EsperasPrueba.EsperarHastaAsync(() => sesion.ShellsAbandonados == 0);

            // Assert: nombran el shell abandonado, dicen que reintentar no sirve y que ssh_disconnect lo libera; no piden
            // esperar a lecturas que no existen ni cuentan como lectura la propia operación rechazada.
            _ = lecturasActivas.Should().Be(0);
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = siguiente.Aviso.Should().Contain("MaxSessions").And.Contain("1 shell(s) abandonado(s)").And.Contain("reintentar no sirve").And.Contain("ssh_disconnect")
                .And.NotContain("cuando terminen esos canales").And.NotContain("canal(es) aparte del shell");
            _ = lectura.Message.Should().Contain("MaxSessions").And.Contain("1 shell(s) abandonado(s)").And.Contain("reintentar no sirve").And.Contain("ssh_disconnect")
                .And.NotContain("canal(es) aparte del shell").And.NotContain("sigue disponible");
        }

        // Un canal con que native_ssh borra lo que dejó en el servidor (aquí retenido: como el borrado de guardarSalida de
        // ssh_reset_shell, que con MaxSessions 1 se vio ocupar la única sesión) cuenta como canal exec, pero no es una lectura: el
        // rechazo de un canal nuevo no lo atribuye a las herramientas de lectura.
        [Fact]
        public async Task RechazoDelServidorConUnBorradoDeNativeSshEnCurso_NoLoAtribuyeALasHerramientasDeLectura()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoExec = bloqueo };
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            Task<ResultadoCanalExec> borrado = sesion.EjecutarExecControlAsync("true", TimeSpan.FromSeconds(30), CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima!.ExecActivos == 1);
            fabrica.Ultima!.IsRechazandoAperturas = true;

            // Act
            NativeSshException rechazo = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = bloqueo.Release();
            _ = await borrado.WaitAsync(Limite);

            // Assert
            _ = rechazo.Message.Should().NotContain("canal(es) de las herramientas de lectura").And.Contain("1 canal(es) aparte del shell (lecturas, transferencias o borrados de lo que native_ssh dejó en el servidor");
        }

        // El cupo de canales aparte (MaxCanalesExecSimultaneos) lo comparten las lecturas, las transferencias, los borrados de
        // lo que native_ssh dejó en el servidor y los shells que se cierran: ningún texto lo atribuye, ni lo que lo ocupa, solo a
        // las lecturas. Aquí lo llenan borrados de native_ssh retenidos, abiertos (isSinConfirmar false) o con la apertura sin
        // confirmar (true), y una lectura agota su plazo esperando plaza; y una sola lectura con la apertura sin confirmar.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CupoLlenoDeBorradosDeNativeSsh_ElPlazoVencidoNoCulpaALasLecturas(bool isSinConfirmar)
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0);
            FabricaFalsa fabrica = isSinConfirmar ? new(Guion) { BloqueoAperturaExec = bloqueo } : new(Guion) { BloqueoExec = bloqueo };
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            Task<ResultadoCanalExec>[] borrados = [.. Enumerable.Range(0, SesionShell.MaxCanalesExecSimultaneos).Select(_ => sesion.EjecutarExecControlAsync("true", TimeSpan.FromSeconds(30), CancellationToken.None))];
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima!.ExecActivos == SesionShell.MaxCanalesExecSimultaneos);

            // Act
            NativeSshException vencida = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(1), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = bloqueo.Release(SesionShell.MaxCanalesExecSimultaneos);
            _ = await Task.WhenAll(borrados).WaitAsync(Limite);

            // Assert
            _ = vencida.Message.Should().Contain($"los {SesionShell.MaxCanalesExecSimultaneos} canales aparte del shell en").And.NotContain("de las lecturas").And.NotContain("por lecturas en curso");
            if (!isSinConfirmar)
                _ = vencida.Message.Should().Contain("por lecturas, transferencias o borrados de native_ssh en curso, o por otros ya abandonados cuyo proceso remoto aún no ha terminado");
        }

        [Fact]
        public async Task AperturaSinConfirmar_SuCanalCuentaEnElCupoCompartido()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoAperturaExec = bloqueo };
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");

            // Act
            NativeSshException vencida = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(1), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = bloqueo.Release();

            // Assert
            _ = vencida.Message.Should().Contain("sin que el servidor confirmara la apertura").And.Contain("cuenta para el límite de canales aparte simultáneos").And.NotContain("lecturas simultáneas");
        }

        // Un shell abandonado (ssh_cancel con una entrada atascada: no se puede mandar Ctrl+C) retiene una plaza del cupo de
        // canales aparte hasta cerrarse; su aviso no la llama «de las lecturas».
        [Fact]
        public async Task CancelConLaEntradaAtascada_ElShellAbandonadoNombraLaPlazaDelCupoCompartido()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            fabrica.Ultima!.ColgarEscrituras();
            CanalFalso canal = fabrica.Ultima.CanalActual!;
            _ = Task.Run(() => sesion.EnviarEntrada(colgado, "datos", isEnviarEnter: true));
            await EsperasPrueba.EsperarHastaAsync(() => canal.EscriturasColgadas == 1);

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(TimeSpan.FromSeconds(15));

            // Assert
            _ = colgado.Aviso.Should().Contain("queda abandonado").And.Contain("una de las plazas de canales aparte").And.NotContain("plazas de las lecturas");
        }

        // Las cabeceras de los rechazos (el de un canal aparte y el del shell) y el rechazo sin nada que ocupe sesiones nombran el
        // cupo compartido, no el de las lecturas.
        [Fact]
        public async Task RechazosDelServidor_NombranElCupoCompartidoSinAtribuirloALasLecturas()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            fabrica.Ultima!.IsRechazandoAperturas = true;

            // Act
            NativeSshException canal = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;
            sesion.SolicitarReset();
            Peticion shell = await EjecutarAsync(sesion, "uno");

            // Assert
            string cupo = $"native_ssh usa como mucho el shell y {SesionShell.MaxCanalesExecSimultaneos} canales aparte, que comparten las lecturas, las transferencias y los borrados de lo que native_ssh dejó en el servidor, y uno más mientras interrumpe una orden)";
            _ = canal.Message.Should().Contain(cupo).And.NotContain("herramientas de lectura");
            _ = shell.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = shell.Aviso.Should().Contain(cupo).And.Contain("Ahora no hay en esta conexión ningún shell ni canal aparte en curso que ocupe sesiones").And.NotContain("herramientas de lectura").And.NotContain("lecturas en curso");
        }

        [Fact]
        public async Task RechazoDelServidorSinShellsAbandonados_SoloNombraComoCausaLasLecturasYLosCierresQueHay()
        {
            // Arrange: una lectura en curso retenida y el servidor rechazando canales nuevos.
            using SemaphoreSlim bloqueo = new(0);
            using ManualResetEventSlim confirmacion = new(false);
            FabricaFalsa fabrica = new(Guion) { BloqueoExec = bloqueo };
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            Task<ResultadoCanalExec> enCurso = sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(30), CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima!.ExecActivos == 1);
            fabrica.Ultima!.IsRechazandoAperturas = true;
            sesion.SolicitarReset();

            // Act: con la lectura en curso; sin nada; y con un shell anterior cuyo cierre el servidor no confirma.
            Peticion conLectura = await EjecutarAsync(sesion, "uno");
            NativeSshException lecturaConLectura = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(5), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = bloqueo.Release();
            _ = await enCurso.WaitAsync(Limite);
            Peticion sinNada = await EjecutarAsync(sesion, "dos");
            fabrica.Ultima.IsRechazandoAperturas = false;
            _ = await EjecutarAsync(sesion, "tres");
            fabrica.Ultima.CanalActual!.RetenerCierre(confirmacion);
            fabrica.Ultima.IsRechazandoAperturas = true;
            Peticion conCierrePendiente;
            try
            {
                sesion.SolicitarReset();
                conCierrePendiente = await EjecutarAsync(sesion, "cuatro");
            }
            finally
            {
                confirmacion.Set();
            }

            // Assert
            _ = conLectura.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = conLectura.Aviso.Should().Contain("1 canal(es) aparte del shell").And.Contain("cuando terminen esos canales").And.NotContain("abandonado");
            _ = lecturaConLectura.Message.Should().Contain("1 canal(es) aparte del shell").And.Contain("reintenta en unos segundos").And.NotContain("abandonado");
            _ = sinNada.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = sinNada.Aviso.Should().Contain("no hay en esta conexión ningún shell ni canal aparte en curso").And.Contain("ssh_disconnect").And.NotContain("cuando terminen");
            _ = conCierrePendiente.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = conCierrePendiente.Aviso.Should().Contain("1 shell(s) anterior(es) cuyo cierre el servidor aún no ha confirmado").And.NotContain("cuando terminen");
        }
    }
}
