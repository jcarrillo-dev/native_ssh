using System.Linq;
using FluentAssertions;
using System.Diagnostics;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    public partial class SesionShellTests
    {
        [Fact]
        public async Task TiempoAgotado_RecuperaElMismoShell()
        {
            // Arrange: el shell ya abierto para que el plazo de 0,3 s mida solo la ejecución y no la apertura bajo carga.
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");

            // Act
            Peticion colgado = await EjecutarAsync(sesion, "colgado", timeoutSegundos: 0.3);
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = colgado.CodigoSalida.Should().Be(130);
            _ = Texto(colgado).Should().Contain("empezando");
            _ = Texto(colgado).Should().NotContain("__NSX");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = siguiente.Aviso.Should().BeNull();
            _ = fabrica.Ultima!.ShellsAbiertos.Should().Be(1);
        }

        // El plazo de la llamada incluye abrir el shell (SesionShell.COLA.cs): si vence con el login aún sin terminar, el comando
        // no llega a enviarse y lo dice, y el siguiente comando se ejecuta.
        // Es lo que, bajo carga, alcanzaba a las pruebas de recuperación con plazo de 0,3 s antes de abrir el shell en su
        // Arrange: aquí, con un login que tarda más que el plazo, siempre.
        [Fact]
        public async Task TiempoAgotado_MientrasSeAbreElShell_NoEnviaElComandoYElSiguienteSeEjecuta()
        {
            // Arrange: el login tarda 1 s, más que el plazo de 0,3 s de la llamada y menos que el reenvío de la inicialización.
            FabricaFalsa fabrica = new(Guion, login: LoginFalsoEnum.LentoConReadline, retrasoLogin: TimeSpan.FromSeconds(1));
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion colgado = await EjecutarAsync(sesion, "colgado", timeoutSegundos: 0.3);
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = colgado.CodigoSalida.Should().Be(130);
            _ = colgado.Aviso.Should().Contain("el comando no llegó a enviarse");
            _ = Texto(colgado).Should().BeEmpty();
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(siguiente).Should().Be("eco:hola\n");
            _ = fabrica.Ultima!.Comandos.Should().Equal(["hola"]);
        }

        [Fact]
        public async Task Cancelar_EnEjecucion()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));

            // Act
            _ = colgado.SolicitarCancelacion().Should().BeTrue();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = fabrica.Ultima!.ShellsAbiertos.Should().Be(1);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CtrlCAUnShellAnidado_NoLeEscribeNadaCierraElCanalYElSiguienteNoSeEjecutaDentro(bool isPlazo)
        {
            // Arrange: el comando deja un shell interactivo anidado (sudo -i, su -,
            // ssh a otra máquina, bash -i) que no muere con Ctrl+C.
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            Peticion anidado = Nueva("sudo -i", timeoutSegundos: isPlazo ? 0.5 : 60);
            sesion.Encolar(anidado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(anidado).Contains("root# "));

            // Act
            if (!isPlazo)
                _ = anidado.SolicitarCancelacion();
            await anidado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert: no se da la cancelación por buena en silencio; el canal se cierra y el siguiente va a un shell nuevo.
            _ = anidado.Estado.Should().Be(isPlazo ? EstadoPeticionEnum.TiempoAgotado : EstadoPeticionEnum.Cancelado);
            _ = anidado.Aviso.Should().Contain("no volvió a su prompt").And.Contain("shell interactivo anidado").And.Contain("se cerró el canal del shell (la conexión TCP sigue abierta)")
                .And.Contain("shell nuevo").And.Contain("se perderán").And.NotContain("no confirmó");
            _ = viejo.LineasEnShellAjeno.Should().Be(0, "no se le escribe nada");
            _ = viejo.IsDispuesto.Should().BeTrue();
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, $"el siguiente va a un shell nuevo (aviso: {siguiente.Aviso}; salida: {Texto(siguiente)})");
            _ = Texto(siguiente).Should().Be("eco:hola\n");
            _ = siguiente.Aviso.Should().Contain("recreado");
            _ = fabrica.Ultima.CanalActual.Should().NotBeSameAs(viejo);
            _ = fabrica.Ultima.CanalActual!.LineasEnShellAjeno.Should().Be(0);
            _ = fabrica.Conexiones.Should().Be(1);
        }

        [Fact]
        public async Task CtrlCAUnProcesoNormal_ConLaComprobacionDeIdentidad_ConservaElShellSinAviso()
        {
            // Arrange: falso positivo que no debe darse: el Ctrl+C termina el proceso y la recuperación la ejecuta el shell
            // de la sesión, también tras recrearlo (otro $$).
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            sesion.SolicitarReset();
            _ = await EjecutarAsync(sesion, "hola");
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            Peticion colgado = Nueva("colgado");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "dos");

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = colgado.Aviso.Should().Be("Cancelado: se envió Ctrl+C al proceso.");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = siguiente.Aviso.Should().BeNull();
            _ = fabrica.Ultima.CanalActual.Should().BeSameAs(canal);
            _ = canal.Pid.Should().NotBe(4242, "el shell recreado es otro bash");
            _ = canal.LineasEnShellAjeno.Should().Be(0);
            _ = fabrica.Ultima.ShellsAbiertos.Should().Be(2);
        }

        // El shell que recibe Ctrl+C tiene el mismo $$ y $PPID que el de la sesión (un shell en
        // un contenedor gemelo, al que se entró con ssh -tt, o el programa que deja un exec), pero no el testigo del canal.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CtrlCAUnShellConLaMismaIdentidadPeroSinElTestigo_NoLeEscribeNadaCierraElCanalYElSiguienteNoSeEjecutaDentro(bool isPlazo)
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            Peticion gemelo = Nueva("ssh -tt gemelo", timeoutSegundos: isPlazo ? 0.5 : 60);
            sesion.Encolar(gemelo);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(gemelo).Contains("gemelo$ "));

            // Act
            if (!isPlazo)
                _ = gemelo.SolicitarCancelacion();
            await gemelo.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = viejo.IdentidadActual.Should().StartWith($"{viejo.Pid} {viejo.PidPadre} ", "el otro shell tiene el mismo $$ y $PPID");
            _ = gemelo.Estado.Should().Be(isPlazo ? EstadoPeticionEnum.TiempoAgotado : EstadoPeticionEnum.Cancelado);
            _ = gemelo.Aviso.Should().Contain("no volvió a su prompt").And.Contain("shell interactivo anidado").And.Contain("sustituyó al de la sesión con exec").And.Contain("se cerró el canal del shell");
            _ = viejo.LineasEnShellAjeno.Should().Be(0, "no se le escribe nada");
            _ = viejo.IsDispuesto.Should().BeTrue();
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, $"el siguiente va a un shell nuevo (aviso: {siguiente.Aviso}; salida: {Texto(siguiente)})");
            _ = Texto(siguiente).Should().Be("eco:hola\n");
            _ = siguiente.Aviso.Should().Contain("recreado");
            _ = fabrica.Ultima.CanalActual.Should().NotBeSameAs(viejo);
        }

        // El aviso dice si el servidor confirmó el cierre del canal o no.
        [Fact]
        public async Task CtrlCAUnShellAnidado_ConElCierreSinConfirmar_LoDiceSinAfirmarQueTermino()
        {
            // Arrange
            using ManualResetEventSlim confirmacion = new(false);
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            fabrica.Ultima!.CanalActual!.RetenerCierre(confirmacion);
            Peticion anidado = Nueva("sudo -i");
            sesion.Encolar(anidado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(anidado).Contains("root# "));

            // Act
            try
            {
                _ = anidado.SolicitarCancelacion();
                await anidado.Finalizacion.WaitAsync(Limite);
            }
            finally
            {
                confirmacion.Set();
            }

            // Assert
            _ = anidado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = anidado.Aviso.Should().Contain("se cerró el canal del shell, pero el servidor no confirmó el cierre").And.Contain("siga vivo sin terminal").And.NotContain("sigue abierta");
        }

        [Fact]
        public async Task Cancelar_Encolada_NoLlegaAlShell()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            Peticion encolada = Nueva("hola");
            sesion.Encolar(colgado);
            sesion.Encolar(encolada);
            // Ejecutando se marca antes de abrir el shell: hay que esperar a que el comando haya llegado.
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));

            // Act
            _ = encolada.SolicitarCancelacion();
            _ = colgado.SolicitarCancelacion();
            await Task.WhenAll(colgado.Finalizacion, encolada.Finalizacion).WaitAsync(Limite);
            _ = await EjecutarAsync(sesion, "despues");

            // Assert
            _ = encolada.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = fabrica.Ultima!.Comandos.Where(c => !IsMirada(c)).Should().Equal("colgado", "despues");
        }

        [Fact]
        public async Task IgnoraCtrlC_CierraSoloElCanalYRecreaElShell()
        {
            // Arrange: el shell ya abierto para que el plazo de 0,3 s no se consuma en la apertura bajo carga.
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");

            // Act
            Peticion terco = await EjecutarAsync(sesion, "terco", timeoutSegundos: 0.3);
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = terco.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = terco.Aviso.Should().Contain("no volvió a su prompt").And.Contain("ignore el Ctrl+C").And.Contain("se cerró el canal");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = siguiente.Aviso.Should().Contain("recreado");
            _ = fabrica.Conexiones.Should().Be(1);
            _ = fabrica.Ultima!.ShellsAbiertos.Should().Be(2);
        }

        [Fact]
        public async Task Sigint_EnviaCtrlCAlCanal()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = fabrica.Ultima!.SigintsRecibidos.Should().BeGreaterThan(0);
        }

        [Fact]
        public async Task TiempoAgotado_ConElCanalCaidoSinAdmitirEscrituras_NoAfirmaQueSeEnvioCtrlCNiQueLaConexionSigueAbierta()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 1);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));

            // Act
            fabrica.Ultima!.CaerSinCerrarCanal();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = colgado.Aviso.Should().Contain("no se pudo enviar Ctrl+C").And.Contain("se perdió la conexión SSH")
                .And.NotContain("se envió Ctrl+C").And.NotContain("no volvió a su prompt").And.NotContain("sigue abierta");
        }

        [Fact]
        public async Task TiempoAgotado_SinRespuestaACtrlCYConLaConexionCaida_NoAfirmaQueLaConexionSigueAbierta()
        {
            // Arrange: 'terco' ignora Ctrl+C y la conexión cae mientras se espera a que el shell vuelva a su prompt.
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            Peticion terco = Nueva("terco", timeoutSegundos: 0.3);
            sesion.Encolar(terco);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima?.SigintsRecibidos > 0);

            // Act
            fabrica.Ultima!.CaerSinCerrarCanal();
            await terco.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = terco.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = terco.Aviso.Should().Contain("no volvió a su prompt").And.Contain("Se perdió la conexión SSH").And.NotContain("sigue abierta");
        }

        [Fact]
        public async Task TiempoAgotado_ConLaConexionCaidaEntreCtrlCYLaLineaDeRecuperacion_DiceQueNoPudoEnviarLaLinea()
        {
            // Arrange: el shell vuelve a su prompt y la conexión cae justo antes de escribirle la línea de recuperación.
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, Opciones() with
            {
                AntesDeEscribirEnElShellPrueba = (tipo, _) =>
                {
                    if (tipo == SesionShell.EscrituraEnum.Recuperacion)
                        fabrica.Ultima!.CaerSinCerrarCanal();
                }
            });
            _ = await EjecutarAsync(sesion, "hola");

            // Act
            Peticion colgado = await EjecutarAsync(sesion, "colgado", timeoutSegundos: 0.3);

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = colgado.Aviso.Should().Contain("se envió Ctrl+C").And.Contain("Se perdió la conexión SSH antes de enviar la línea").And.NotContain("no volvió");
        }

        [Fact]
        public async Task Cancelar_ConLaEntradaPropiaColgadaEnLaEscritura_VuelveSinEnviarCtrlCYLaEntradaDiceQuePasoAlCerrar()
        {
            // Arrange: el comando sigue en ejecución y su propia entrada se queda dentro de la escritura (SSH.NET con el envío
            // TCP lleno o la ventana del canal agotada), con _candadoEscritura tomado.
            FabricaFalsa fabrica = new(Guion);
            SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            fabrica.Ultima!.ColgarEscrituras();
            CanalFalso canal = fabrica.Ultima.CanalActual!;
            Task<bool> entrada = Task.Run(() => sesion.EnviarEntrada(colgado, "datos", isEnviarEnter: true));
            await EsperasPrueba.EsperarHastaAsync(() => canal.EscriturasColgadas == 1);
            Stopwatch reloj = Stopwatch.StartNew();

            // Act: ssh_cancel.
            Task<bool> solicitud = Task.Run(colgado.SolicitarCancelacion);
            bool isSolicitudVuelta = await Task.WhenAny(solicitud, Task.Delay(TimeSpan.FromSeconds(1))) == solicitud;
            bool isTerminado = await Task.WhenAny(colgado.Finalizacion, Task.Delay(Limite)) == colgado.Finalizacion;
            TimeSpan duracion = reloj.Elapsed;
            EstadoPeticionEnum estado = colgado.Estado;
            string? aviso = colgado.Aviso;
            int escriturasColgadas = canal.EscriturasColgadas;
            await sesion.DisposeAsync().AsTask().WaitAsync(Limite);
            Func<Task> entradaAlCerrar = () => entrada.WaitAsync(Limite);

            // Assert: quien cancela vuelve al momento; el comando termina al vencer la espera acotada al candado, sin
            // intentar escribir Ctrl+C y diciendo que el proceso sigue; la entrada falla con su causa real al cerrar.
            _ = isSolicitudVuelta.Should().BeTrue();
            _ = isTerminado.Should().BeTrue();
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(4));
            _ = estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = aviso.Should().Contain("no se envió Ctrl+C").And.Contain("sigue en ejecución").And.Contain("ssh_disconnect");
            _ = escriturasColgadas.Should().Be(1);
            _ = canal.SigintsRecibidos.Should().Be(0);
            _ = (await entradaAlCerrar.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("ssh_disconnect").And.Contain("parte de la entrada").And.NotContain("no admite");
        }

        [Fact]
        public async Task Cancelar_ConLaEntradaPropiaAtascada_ElSiguienteComandoAbreUnShellNuevoSinEsperarlaYElViejoSeCierraAlTerminarElla()
        {
            // Arrange: la entrada del comando se queda dentro de la escritura (el servidor deja de leer un rato) y después
            // el servidor la acepta. ssh_cancel vuelve sin poder enviar Ctrl+C.
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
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

            // Act: el comando siguiente, sin ssh_disconnect y con la entrada aún atascada.
            Peticion siguiente = Nueva("siguiente");
            sesion.Encolar(siguiente);
            bool isSiguienteTerminado = await Task.WhenAny(siguiente.Finalizacion, Task.Delay(Limite)) == siguiente.Finalizacion;
            bool isViejoDispuestoConLaEntradaAtascada = viejo.IsDispuesto;
            retencion.Set();
            bool isEntradaEnviada = await entrada.WaitAsync(Limite);
            await EsperasPrueba.EsperarHastaAsync(() => viejo.IsDispuesto);

            // Assert: el comando siguiente va a un shell nuevo de la misma conexión, no a la entrada del proceso cancelado;
            // el canal viejo no se cierra con la escritura dentro, sino cuando esta termina.
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = colgado.Aviso.Should().Contain("no se envió Ctrl+C").And.Contain("shell nuevo").And.Contain("se perderán").And.Contain("ssh_disconnect")
                .And.NotContain("esperan su turno");
            _ = isSiguienteTerminado.Should().BeTrue();
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(siguiente).Should().Be("eco:siguiente\n");
            _ = siguiente.Aviso.Should().Contain("recreado");
            _ = fabrica.Ultima.CanalActual.Should().NotBeSameAs(viejo);
            _ = fabrica.Ultima.ShellsAbiertos.Should().Be(2);
            _ = fabrica.Conexiones.Should().Be(1);
            _ = viejo.SigintsRecibidos.Should().Be(0);
            _ = isViejoDispuestoConLaEntradaAtascada.Should().BeFalse();
            _ = viejo.CierresConEscrituraEnCurso.Should().Be(0);
            _ = isEntradaEnviada.Should().BeTrue();
        }

        [Fact]
        public async Task Cancelar_EnviaCtrlCEnSuPropiaEscrituraYDespuesLaLineaDeRecuperacion()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            CanalFalso canal = fabrica.Ultima!.CanalActual!;

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert: el shell se conserva (la línea de recuperación llegó al shell, no al proceso).
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = colgado.Aviso.Should().Be("Cancelado: se envió Ctrl+C al proceso.");
            _ = canal.SigintsRecibidos.Should().Be(1);
            _ = canal.CtrlCConOtrosBytes.Should().Be(0);
            _ = Texto(siguiente).Should().Be("eco:siguiente\n");
            _ = siguiente.Aviso.Should().BeNull();
            _ = fabrica.Ultima.ShellsAbiertos.Should().Be(1);
        }

        // Como 'sudo <cmd>' con use_pty, el proceso tarda en morir y se traga lo que llega mientras tanto (o, pidiendo la contraseña, lo
        // toma por contraseñas): hasta que muere no se le escribe nada.
        [Fact]
        public async Task Cancelar_ProcesoQueSeTragaLoQueLlegaTrasCtrlC_ComoSudo_NoRecibeNadaYConservaElShell()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(3) });
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            canal.TragarTrasCtrlCDurante(TimeSpan.FromMilliseconds(600));

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = colgado.Aviso.Should().Be("Cancelado: se envió Ctrl+C al proceso.");
            _ = Texto(siguiente).Should().Be("eco:siguiente\n");
            _ = siguiente.Aviso.Should().BeNull();
            _ = fabrica.Ultima.ShellsAbiertos.Should().Be(1);
            _ = canal.SigintsRecibidos.Should().Be(1);
            _ = canal.LineasTragadas.Should().Be(0);
        }

        // pam_faildelay de CentOS Stream 10 y RHEL 10 ('delay=2000000'): 'sudo' interrumpido mientras pide la contraseña tarda en salir de
        // 1 a 3 s (base*(0,5 + media de tres uniformes): libpam/pam_delay.c de linux-pam; medido desde el Ctrl+C hasta que vuelve el
        // shell, 240 muestras, de 1,07 a 2,79 s) y toma por contraseñas lo que llega mientras tanto. La EsperaTrasCtrlC de serie lo
        // cubre con margen, y no se le escribe nada.
        [Fact]
        public async Task Cancelar_ProcesoQueSeTragaTodoDuranteElPamFaildelay_ConLaEsperaDeSerieConservaElShell()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            OpcionesNativeSsh opciones = Opciones() with { EsperaTrasCtrlC = new OpcionesNativeSsh().EsperaTrasCtrlC };
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            canal.TragarTrasCtrlCDurante(TimeSpan.FromSeconds(3));

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado, colgado.Aviso);
            _ = colgado.Aviso.Should().Be("Cancelado: se envió Ctrl+C al proceso.");
            _ = Texto(siguiente).Should().Be("eco:siguiente\n");
            _ = fabrica.Ultima.ShellsAbiertos.Should().Be(1);
            _ = canal.LineasTragadas.Should().Be(0);
        }

        [Fact]
        public async Task Cancelar_ConElMarcadorDeRecuperacionLento_ElReenvioNoDejaUnMarcadorSueltoEnLaSalidaDelSiguiente()
        {
            // Arrange: la orden acaba con el Ctrl+C. La primera línea de recuperación sí llega, pero su marcador no sale hasta que llega
            // el reenvío, y el del reenvío sale durante el comando siguiente, tras su pregunta. El orden lo fijan los mensajes
            // (BashFalso.IsMarcadoresRecuperacionEnOrden), no un retraso.
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("acaba", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            canal.IsMarcadoresRecuperacionEnOrden = true;
            canal.DisparoMarcadorReenvio = "¿Nombre?";

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion pregunta = Nueva("pregunta");
            sesion.Encolar(pregunta);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(pregunta).Contains("¿Nombre?"));
            // El marcador suelto del reenvío salió tras la pregunta: la entrada se envía cuando el lector ya lo ha tomado.
            await EsperasPrueba.EsperarHastaAsync(() => canal.MarcadoresReenvioEmitidos == 1 && canal.TrozosSalidaPendientes == 0);
            bool isEnviada = sesion.EnviarEntrada(pregunta, "ana", isEnviarEnter: true);
            await pregunta.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = colgado.Aviso.Should().Be("Cancelado: se envió Ctrl+C al proceso.");
            _ = isEnviada.Should().BeTrue();
            _ = pregunta.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(pregunta).Should().Be("¿Nombre? recibido:ana\n");
            _ = pregunta.Aviso.Should().BeNull("el reenvío empieza por el centinela: la cola de la primera recuperación no lo cuenta como tecleado");
            _ = fabrica.Ultima.ShellsAbiertos.Should().Be(1);
        }

        [Fact]
        public async Task TiempoAgotado_SinRespuestaACtrlCNiConfirmacionDelCierre_NoAfirmaQueLaConexionSigueAbierta()
        {
            // Arrange: el proceso ignora Ctrl+C y el servidor no confirma el cierre del canal (congelado, o su bash no muere
            // al perder el terminal): no se puede saber si la conexión sigue viva.
            using ManualResetEventSlim confirmacion = new(false);
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            fabrica.Ultima!.CanalActual!.RetenerCierre(confirmacion);
            Peticion terco;
            Peticion confirmado;

            try
            {
                // Act
                terco = await EjecutarAsync(sesion, "terco", timeoutSegundos: 0.3);
            }
            finally
            {
                confirmacion.Set();
            }

            // El primer 'terco' cerró el canal anterior: se abre el shell nuevo antes del plazo de 0,3 s del segundo.
            _ = await EjecutarAsync(sesion, "hola");
            confirmado = await EjecutarAsync(sesion, "terco", timeoutSegundos: 0.3);

            // Assert: solo con el cierre confirmado por el servidor se afirma que la conexión sigue abierta.
            _ = terco.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = terco.Aviso.Should().Contain("no volvió a su prompt").And.Contain("no confirmó el cierre").And.NotContain("sigue abierta");
            _ = confirmado.Aviso.Should().Contain("no volvió a su prompt").And.Contain("sigue abierta");
        }
    }
}
