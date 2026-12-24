using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    // Cuándo se manda el Ctrl+C de una interrupción y qué se escribe después. Antes de que conste que el shell empezó la orden, un
    // Ctrl+C puede dejar el shell sin recuperar o la orden viva; después de él, lo que se escriba lo puede leer la orden si aún no
    // consta que ya no lee (CancelarSinContestarTests, con bash real).
    public partial class SesionShellTests
    {
        private static (OpcionesNativeSsh Opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> Escrituras) Anotando(TimeSpan esperaTrasCtrlC)
        {
            ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras = new();
            return (Opciones() with { EsperaTrasCtrlC = esperaTrasCtrlC, AntesDeEscribirEnElShellPrueba = (tipo, _) => escrituras.Enqueue(tipo) }, escrituras);
        }

        // Lo escrito en el shell desde el primer Ctrl+C, él incluido, hasta que se abre otro.
        private static SesionShell.EscrituraEnum?[] DesdeElCtrlC(IEnumerable<SesionShell.EscrituraEnum?> escrituras) =>
            [.. escrituras.SkipWhile(e => e != SesionShell.EscrituraEnum.CtrlC).TakeWhile(e => e is not (SesionShell.EscrituraEnum.Inicializacion or SesionShell.EscrituraEnum.Comando))];

        // Si la condición llega a cumplirse en 'ventana': para lo que no tiene que pasar.
        private static async Task<bool> PasaAsync(Func<bool> condicion, TimeSpan ventana)
        {
            try
            {
                await EsperasPrueba.EsperarHastaAsync(condicion, ventana);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        // Una orden enviada cuya salida, desde el recuento de la cola anterior y la marca de inicio, aún no le llega a native_ssh.
        private static async Task<(Peticion Peticion, CanalFalso Canal)> EnviarSinQueLlegueSuInicioAsync(SesionShell sesion, FabricaFalsa fabrica, string comando, double timeoutSegundos = 60)
        {
            _ = await EjecutarAsync(sesion, "previo");
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            canal.RetenerSalidaDesdeElSiguienteEnvio();
            Peticion peticion = Nueva(comando, timeoutSegundos);
            sesion.Encolar(peticion);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima.Comandos.Contains(comando));
            return (peticion, canal);
        }

        [Fact]
        public async Task Cancelar_AntesDeLaMarcaDeInicio_ElCtrlCNoSaleHastaQueLlega()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(10) });
            (Peticion colgado, CanalFalso canal) = await EnviarSinQueLlegueSuInicioAsync(sesion, fabrica, "colgado");

            // Act
            _ = colgado.SolicitarCancelacion();
            bool isCtrlCAntes = await PasaAsync(() => canal.SigintsRecibidos > 0, TimeSpan.FromMilliseconds(400));
            long inicio = Stopwatch.GetTimestamp();
            canal.SoltarSalida();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = isCtrlCAntes.Should().BeFalse("sin la marca de inicio, bash puede estar leyendo aún la línea o lanzando el programa");
            _ = (colgado.Estado, colgado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso."));
            _ = canal.SigintsRecibidos.Should().Be(1);
            // Un mínimo, que la carga de la máquina no cambia: 90 ms, por la resolución del reloj de Task.Delay.
            _ = Stopwatch.GetElapsedTime(inicio, canal.InstanteCtrlC).Should().BeGreaterThan(TimeSpan.FromMilliseconds(90), "PausaTrasInicio, desde la marca: con menos, el programa aún podía estar arrancando");
            _ = (Texto(siguiente), siguiente.Aviso).Should().Be(("eco:siguiente\n", null));
        }

        // Al vencer el plazo de la orden, la entrada se rechaza desde que empieza la interrupción, no desde el Ctrl+C: con la marca de inicio
        // recién llegada, en la pausa que lo precede, ya no se teclea nada en una orden que se está parando.
        [Fact]
        public async Task Interrumpir_PorSuPlazo_RechazaLaEntradaDesdeAntesDelCtrlC()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(10) });
            (Peticion colgado, CanalFalso canal) = await EnviarSinQueLlegueSuInicioAsync(sesion, fabrica, "colgado", timeoutSegundos: 0.5);
            await EsperasPrueba.EsperarHastaAsync(() => colgado.TiempoEjecucion > TimeSpan.FromSeconds(0.8));

            // Act: desde que llega la marca hasta que sale el Ctrl+C.
            int admitidas = 0;
            long desde = Stopwatch.GetTimestamp();
            canal.SoltarSalida();
            while (canal.SigintsRecibidos == 0 && Stopwatch.GetElapsedTime(desde) < Limite)
            {
                admitidas += sesion.EnviarEntrada(colgado, "x", isEnviarEnter: true) ? 1 : 0;
                await Task.Yield();
            }

            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = (canal.SigintsRecibidos, admitidas).Should().Be((1, 0));
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
        }

        // La marca de inicio no llega nunca (otro proceso que lee del terminal se comió parte del envío): el Ctrl+C sale igual, pasada la
        // espera. La vuelta al prompt del propio envío ya había llegado, así que la siguiente dice que quien lee es la red: el shell se
        // conserva. (Sin la del envío delante no vale: EscanerMarcadorTests.)
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Interrumpir_SinQueLlegueLaMarcaDeInicio_ConservaElShellConLaSegundaVueltaAlPrompt(bool isPlazo)
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(1));
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, opciones);
            _ = await EjecutarAsync(sesion, "hola");
            Peticion sinInicio = Nueva("sin-inicio", timeoutSegundos: isPlazo ? 1 : 60);
            sesion.Encolar(sinInicio);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima!.Comandos.Contains("sin-inicio"));

            // Act
            if (!isPlazo)
                _ = sinInicio.SolicitarCancelacion();
            await sinInicio.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = (sinInicio.Estado, sinInicio.Aviso).Should().Be(isPlazo ? (EstadoPeticionEnum.TiempoAgotado, "Tiempo agotado (1 s): se envió Ctrl+C al proceso.") : (EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso."));
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC, SesionShell.EscrituraEnum.Recuperacion);
            _ = (Texto(siguiente), siguiente.Aviso).Should().Be(("eco:siguiente\n", null));
        }

        // Si mientras se espera a su marca de inicio la orden acaba, o bash abandona su línea, ya no hay nada que interrumpir: termina con
        // su resultado, sin Ctrl+C, y el shell sigue como tras cualquier orden.
        [Theory]
        [InlineData("hola", EstadoPeticionEnum.Completado, 0, "eco:hola\n")]
        [InlineData("falla", EstadoPeticionEnum.Completado, 3, "error\n")]
        [InlineData("abandona", EstadoPeticionEnum.Error, -1, "antes\n")]
        public async Task Cancelar_LaOrdenAcabaAntesDelCtrlC_TerminaConSuResultadoSinEl(string comando, EstadoPeticionEnum estado, int codigo, string salida)
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(10) });
            (Peticion peticion, CanalFalso canal) = await EnviarSinQueLlegueSuInicioAsync(sesion, fabrica, comando);

            // Act
            _ = peticion.SolicitarCancelacion();
            _ = await PasaAsync(() => canal.SigintsRecibidos > 0, TimeSpan.FromMilliseconds(200));
            canal.SoltarSalida();
            await peticion.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = (peticion.Estado, peticion.CodigoSalida, Texto(peticion)).Should().Be((estado, codigo, salida), peticion.Aviso);
            _ = canal.SigintsRecibidos.Should().Be(0);
            _ = (Texto(siguiente), siguiente.Aviso).Should().Be(("eco:siguiente\n", null));
        }

        // Lo mismo si acaba cuando la interrupción ya espera para escribir (una entrada de ssh_input ocupa el terminal).
        [Fact]
        public async Task Cancelar_LaOrdenAcabaMientrasSeEsperaParaEscribir_TerminaConSuResultadoSinCtrlC()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => colgado.IsInicioVisto);
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            canal.RetenerEscrituras(retencion);
            Task<bool> entrada = Task.Run(() => sesion.EnviarEntrada(colgado, "datos", isEnviarEnter: true));
            await EsperasPrueba.EsperarHastaAsync(() => canal.EscriturasRetenidas == 1);

            // Act
            _ = colgado.SolicitarCancelacion();
            bool isTerminada = await PasaAsync(() => colgado.IsFinalizada, TimeSpan.FromMilliseconds(300));
            canal.AcabarElComandoEnCurso(7);
            await EsperasPrueba.EsperarHastaAsync(() => colgado.IsFinRecibido);
            retencion.Set();
            _ = await entrada.WaitAsync(Limite);
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = isTerminada.Should().BeFalse("la interrupción espera al candado de escritura");
            _ = (colgado.Estado, colgado.CodigoSalida).Should().Be((EstadoPeticionEnum.Completado, 7), colgado.Aviso);
            _ = canal.SigintsRecibidos.Should().Be(0);
        }

        // Una orden que ya lleva en marcha más que la pausa recibe el Ctrl+C al momento: la pausa cuenta desde su marca de inicio, no desde
        // que se pide cancelar. La mediana de quince, para que no dependa de una pasada con carga.
        [Fact]
        public async Task Cancelar_UnaOrdenQueYaEstaEnMarcha_ElCtrlCSaleAlMomento()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            List<double> tardaron = [];

            // Act
            for (int i = 1; i <= 15; i++)
            {
                Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
                sesion.Encolar(colgado);
                await EsperasPrueba.EsperarHastaAsync(() => colgado.IsInicioVisto);
                // El tiempo que lleva en marcha es la condición de la prueba.
                await Task.Delay(TimeSpan.FromMilliseconds(170));
                long pedida = Stopwatch.GetTimestamp();
                _ = colgado.SolicitarCancelacion();
                while (canal.SigintsRecibidos < i && Stopwatch.GetElapsedTime(pedida) < Limite)
                    await Task.Yield();
                tardaron.Add(Stopwatch.GetElapsedTime(pedida).TotalMilliseconds);
                await colgado.Finalizacion.WaitAsync(Limite);
            }

            // Assert
            _ = tardaron.Order().ElementAt(7).Should().BeLessThan(20, "ms: {0}", string.Join(' ', tardaron.Select(t => $"{t:0.0}")));
        }

        [Fact]
        public async Task Cancelar_DosVeces_MandaUnSoloCtrlC()
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromMilliseconds(600));
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion terco = Nueva("terco", timeoutSegundos: 60);
            sesion.Encolar(terco);
            await EsperasPrueba.EsperarHastaAsync(() => terco.IsInicioVisto);

            // Act
            _ = terco.SolicitarCancelacion();
            await EsperasPrueba.EsperarHastaAsync(() => escrituras.Contains(SesionShell.EscrituraEnum.CtrlC));
            _ = terco.SolicitarCancelacion();
            await terco.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = terco.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC);
        }

        // ssh_reset_shell y el cierre de la sesión (ssh_disconnect, el fin de native_ssh) cortan la espera a la marca de inicio al momento:
        // con 60 s de EsperaTrasCtrlC, la petición termina enseguida y no llega a mandarse ningún Ctrl+C. El cierre no tiene que liberar la
        // conexión para sacar al bucle de ahí (EsperaFinBucleAlCerrar, 2 s después).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ResetOCierreMientrasSeEsperaLaMarcaDeInicio_TerminaAlMomentoSinCtrlC(bool isCierre)
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            using LoggerPrueba logger = new();
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(60) }, logger);
            (Peticion colgado, CanalFalso canal) = await EnviarSinQueLlegueSuInicioAsync(sesion, fabrica, "colgado");
            _ = colgado.SolicitarCancelacion();
            _ = await PasaAsync(() => canal.SigintsRecibidos > 0, TimeSpan.FromMilliseconds(200));

            // Act
            if (isCierre)
                await sesion.DisposeAsync().AsTask().WaitAsync(Limite);
            else
                _ = sesion.SolicitarResetConLimpieza();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = (colgado.Estado, colgado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, isCierre ? "La sesión se cerró durante la ejecución." : SesionShell.AvisoCerradoPorReset));
            _ = canal.SigintsRecibidos.Should().Be(0);
            _ = logger.Entradas.Should().NotContain(e => e.Evento == 42, "es BucleBloqueadoAlCerrar");
            if (!isCierre)
                _ = Texto(await EjecutarAsync(sesion, "siguiente")).Should().Be("eco:siguiente\n");
        }

        // Y la espera de después del Ctrl+C, a que el shell vuelva a su prompt (la del reset, en ResetMientrasSeInterrumpe_…).
        [Fact]
        public async Task CierreMientrasSeEsperaAlPrompt_TerminaAlMomentoSinEscribirNada()
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(60));
            FabricaFalsa fabrica = new(Guion);
            using LoggerPrueba logger = new();
            await using SesionShell sesion = Crear(fabrica, opciones, logger);
            Peticion terco = Nueva("terco", timeoutSegundos: 60);
            sesion.Encolar(terco);
            await EsperasPrueba.EsperarHastaAsync(() => terco.IsInicioVisto);
            _ = terco.SolicitarCancelacion();
            await EsperasPrueba.EsperarHastaAsync(() => escrituras.Contains(SesionShell.EscrituraEnum.CtrlC));

            // Act
            await sesion.DisposeAsync().AsTask().WaitAsync(Limite);
            await terco.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = terco.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC);
            _ = logger.Entradas.Should().NotContain(e => e.Evento == 42, "es BucleBloqueadoAlCerrar");
        }

        // La orden atrapa el Ctrl+C y acaba bien: el terminal lo lee ya su cola, y se le escribe la línea de recuperación, una vez.
        [Fact]
        public async Task Cancelar_LaOrdenAcabaConElCtrlC_ConservaElShellConUnaSolaLinea()
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(3));
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion acaba = Nueva("acaba", timeoutSegundos: 60);
            sesion.Encolar(acaba);
            await EsperasPrueba.EsperarHastaAsync(() => acaba.IsInicioVisto);

            // Act
            _ = acaba.SolicitarCancelacion();
            await acaba.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = (acaba.Estado, acaba.CodigoSalida, acaba.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, 130, "Cancelado: se envió Ctrl+C al proceso."));
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC, SesionShell.EscrituraEnum.Recuperacion);
            _ = (Texto(siguiente), siguiente.Aviso).Should().Be(("eco:siguiente\n", null));
        }

        // El Ctrl+C cae justo cuando el shell lanza la cola de la orden, que queda viva junto a la red: entre las dos se reparten la línea de
        // recuperación y no contesta nadie. Con la orden acabada, se reenvía, y ya solo la lee una.
        [Fact]
        public async Task Cancelar_LaColaDeLaOrdenQuedaVivaJuntoALaRed_ElReenvioConservaElShell()
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(3));
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion acaba = Nueva("cola-viva", timeoutSegundos: 60);
            sesion.Encolar(acaba);
            await EsperasPrueba.EsperarHastaAsync(() => acaba.IsInicioVisto);

            // Act
            _ = acaba.SolicitarCancelacion();
            await acaba.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = (acaba.Estado, acaba.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso."));
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC, SesionShell.EscrituraEnum.Recuperacion, SesionShell.EscrituraEnum.Recuperacion);
            _ = (Texto(siguiente), siguiente.Aviso).Should().Be(("eco:siguiente\n", null));
            _ = fabrica.Ultima!.ShellsAbiertos.Should().Be(1);
        }

        // El Ctrl+C cae justo antes de que empiece la cola de la orden: el shell vuelve a su prompt y la cola, huérfana, empieza a leer después,
        // con el marcador que daría la de otro shell. La línea de recuperación espera a que esté leyendo (PausaTrasCtrlC): escrita en
        // cuanto volvía el prompt, la leía la red, la cancelación se daba por buena y la cola se comía después parte de la orden
        // siguiente, que se quedaba sin empezar.
        [Fact]
        public async Task Cancelar_LaColaDeLaOrdenQuedaHuerfana_LaOrdenSiguienteSaleLimpia()
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(4));
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion orden = Nueva("cola-huerfana", timeoutSegundos: 60);
            sesion.Encolar(orden);
            await EsperasPrueba.EsperarHastaAsync(() => orden.IsInicioVisto);
            CanalFalso canal = fabrica.Ultima!.CanalActual!;

            // Act
            _ = orden.SolicitarCancelacion();
            await orden.Finalizacion.WaitAsync(Limite);
            await EsperasPrueba.EsperarHastaAsync(() => canal.ColasHuerfanasLeyendo == 1);
            Peticion siguiente = Nueva("siguiente", timeoutSegundos: 3);
            sesion.Encolar(siguiente);
            await siguiente.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = (orden.Estado, orden.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso."));
            _ = (siguiente.Estado, Texto(siguiente), siguiente.Aviso).Should().Be((EstadoPeticionEnum.Completado, "eco:siguiente\n", null));
            _ = DesdeElCtrlC(escrituras).TakeWhile(e => e != SesionShell.EscrituraEnum.Comando).Should().Equal(SesionShell.EscrituraEnum.CtrlC, SesionShell.EscrituraEnum.Recuperacion, SesionShell.EscrituraEnum.Recuperacion);
            _ = fabrica.Ultima.CanalActual.Should().BeSameAs(canal);
        }

        // Sin constancia de que la orden acabara (bash abandonó su línea), la línea no se reenvía aunque su respuesta tarde: un programa suyo
        // que hubiera quedado vivo la leería. La respuesta llega después y el shell se conserva, sin nada suelto en la orden siguiente.
        [Fact]
        public async Task Cancelar_ConLaRespuestaLenta_SinQueConsteElFinalDeLaOrdenNoSeReenvia()
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(4));
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => colgado.IsInicioVisto);
            fabrica.Ultima!.CanalActual!.RetrasoMarcadorRecuperacion = TimeSpan.FromMilliseconds(1200);

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = (colgado.Estado, colgado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso."));
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC, SesionShell.EscrituraEnum.Recuperacion);
            _ = (Texto(siguiente), siguiente.Aviso).Should().Be(("eco:siguiente\n", null));
        }

        // El canal por el que va el SIGHUP antes de cerrar (TryColgarAsync) no responde: se deja de esperar enseguida, el del shell se cierra
        // igual y el aviso dice lo que puede pasar. Si el shell se cerró mientras tanto (el SIGHUP llegó y su confirmación no), es el cierre
        // que se pidió, y con él muerto no sigue nada.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Cancelar_ElCanalDelSighupNoResponde_CierraElDelShellIgual(bool isCerradoMientras)
        {
            // Arrange
            using SemaphoreSlim sinRespuesta = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoExec = sinRespuesta };
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) });
            Peticion terco = Nueva("terco", timeoutSegundos: 60);
            sesion.Encolar(terco);
            await EsperasPrueba.EsperarHastaAsync(() => terco.IsInicioVisto);
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            int antes = fabrica.Ultima.ComandosExec.Count;

            // Act
            long desde = Stopwatch.GetTimestamp();
            _ = terco.SolicitarCancelacion();
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima.ComandosExec.Count > antes);
            if (isCerradoMientras)
                canal.Cerrar();
            await terco.Finalizacion.WaitAsync(Limite);
            TimeSpan duracion = Stopwatch.GetElapsedTime(desde);

            // Assert
            _ = terco.Aviso.Should().Contain(": se cerró el canal del shell (la conexión TCP sigue abierta). " + (isCerradoMientras ? "El siguiente comando" : "El programa, o parte de lo que va detrás de una orden que espera algo del terminal (un read, o un programa que lo lee), puede seguir en marcha: compruébalo con ps. El siguiente comando"));
            _ = canal.IsDispuesto.Should().BeTrue();
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(4.5), "1 s de espera y 1,75 para el SIGHUP; el límite propio de ese canal son tres más");
        }

        // La conexión cae mientras se manda el SIGHUP: el aviso dice eso y que lo de detrás puede seguir en marcha, no que lo cerrara native_ssh.
        [Fact]
        public async Task Cancelar_LaConexionCaeMientrasSeMandaElSighup_LoDice()
        {
            // Arrange
            using SemaphoreSlim sinRespuesta = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoExec = sinRespuesta };
            await using SesionShell sesion = Crear(fabrica);
            Peticion terco = Nueva("terco", timeoutSegundos: 60);
            sesion.Encolar(terco);
            await EsperasPrueba.EsperarHastaAsync(() => terco.IsInicioVisto);
            ConexionFalsa conexion = fabrica.Ultima!;
            int antes = conexion.ComandosExec.Count;

            // Act
            _ = terco.SolicitarCancelacion();
            await EsperasPrueba.EsperarHastaAsync(() => conexion.ComandosExec.Count > antes);
            conexion.Caer();
            await terco.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = terco.Aviso.Should().Contain("Se perdió la conexión SSH y se cerró el canal del shell. El programa, o parte de lo que va detrás de una orden que espera algo del terminal")
                .And.NotContain("sigue abierta");
        }

        // Lo que contesta el guion del SIGHUP: 0, el shell ha muerto; 1, sigue ahí o no pudo mandársela; 3, ha muerto, pero queda un guion que
        // ignora la señal y lee del terminal. isCerradoMientras: el servidor cierra el canal antes que native_ssh, al morir el shell o solo el
        // líder del terminal: manda lo que vio el guion.
        [Theory]
        [InlineData(0, false, false)]
        [InlineData(0, true, false)]
        [InlineData(1, false, true)]
        [InlineData(1, true, true)]
        [InlineData(3, false, true)]
        [InlineData(3, true, true)]
        public async Task Cancelar_SegunLoQueContesteElGuionDelSighup_ElAvisoLoDice(int codigo, bool isCerradoMientras, bool isAunPuedeSeguir)
        {
            // Arrange
            CanalFalso? canal = null;
            FabricaFalsa fabrica = new(comando =>
            {
                if (!comando.Contains("kill -HUP", StringComparison.Ordinal))
                    return Guion(comando);
                if (isCerradoMientras)
                {
                    canal!.Cerrar();
                    _ = SpinWait.SpinUntil(() => canal.IsDispuesto, Limite);
                }

                return new RespuestaFalsa("", codigo);
            });
            await using SesionShell sesion = Crear(fabrica);
            Peticion terco = Nueva("terco", timeoutSegundos: 60);
            sesion.Encolar(terco);
            await EsperasPrueba.EsperarHastaAsync(() => terco.IsInicioVisto);
            canal = fabrica.Ultima!.CanalActual!;

            // Act
            _ = terco.SolicitarCancelacion();
            await terco.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = terco.Aviso.Should().Contain("se cerró el canal del shell (la conexión TCP sigue abierta). " + (isAunPuedeSeguir ? "El programa, o parte de lo que va detrás" : "El siguiente comando"));
        }

        // El canal del shell se cierra tras el Ctrl+C, solo (el shell acaba con él) o porque cae la conexión: el terminal se cierra, y el aviso dice lo que recibe
        // un programa de la orden que siguiera preguntando.
        [Theory]
        [InlineData(false, "El shell se cerró al interrumpir; el siguiente comando abrirá uno nuevo y las variables exportadas se perderán.")]
        [InlineData(true, "El shell se cerró al interrumpir porque se perdió la conexión SSH; el siguiente comando reconectará y abrirá uno nuevo, y las variables exportadas se perderán.")]
        public async Task Cancelar_ElShellSeCierraTrasElCtrlC_ElAvisoDiceQueElProgramaRecibeElFinDeLaEntrada(bool isPorLaConexion, string cierre)
        {
            // Arrange: 'terco' ignora el Ctrl+C.
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = Limite });
            Peticion terco = Nueva("terco", timeoutSegundos: 60);
            sesion.Encolar(terco);
            await EsperasPrueba.EsperarHastaAsync(() => terco.IsInicioVisto);

            // Act
            _ = terco.SolicitarCancelacion();
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima!.SigintsRecibidos > 0);
            if (isPorLaConexion)
                fabrica.Ultima!.Caer();
            else
                fabrica.Ultima!.CanalActual!.Cerrar();
            await terco.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = (terco.Estado, terco.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, $"Cancelado: se envió Ctrl+C al proceso. {cierre} Si un programa de la orden seguía preguntando algo, recibe el fin de la entrada: compruébalo antes de seguir."));
        }

        // El canal deja de admitir escrituras, con la conexión viva o porque se perdió, antes del Ctrl+C o entre él y la línea de recuperación: se cierra, y el
        // terminal con él.
        [Theory]
        [InlineData(false, false, "no se pudo enviar Ctrl+C al proceso. El canal del shell ya no admitía escrituras: se cerró. El siguiente comando abrirá un shell nuevo sobre la misma conexión y las variables exportadas se perderán.")]
        [InlineData(false, true, "no se pudo enviar Ctrl+C al proceso. El canal del shell ya no admitía escrituras porque se perdió la conexión SSH: se cerró. El siguiente comando reconectará y abrirá un shell nuevo, y las variables exportadas se perderán.")]
        [InlineData(true, false, "se envió Ctrl+C al proceso. El canal del shell dejó de admitir escrituras antes de la línea que lo devuelve a un estado conocido: se cerró. El siguiente comando abrirá un shell nuevo sobre la misma conexión y las variables exportadas se perderán.")]
        [InlineData(true, true, "se envió Ctrl+C al proceso. Se perdió la conexión SSH antes de enviar la línea que devuelve el shell a un estado conocido: se cerró el canal del shell. El siguiente comando reconectará y abrirá un shell nuevo, y las variables exportadas se perderán.")]
        public async Task Cancelar_ElCanalNoAdmiteEscrituras_ElAvisoDiceQueElProgramaRecibeElFinDeLaEntrada(bool isTrasElCtrlC, bool isPorLaConexion, string cierre)
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            SesionShell.EscrituraEnum falla = isTrasElCtrlC ? SesionShell.EscrituraEnum.Recuperacion : SesionShell.EscrituraEnum.CtrlC;
            await using SesionShell sesion = Crear(fabrica, Opciones() with
            {
                EsperaTrasCtrlC = Limite,
                AntesDeEscribirEnElShellPrueba = (tipo, _) =>
                {
                    if (tipo != falla)
                        return;
                    if (isPorLaConexion)
                        fabrica.Ultima!.CaerSinCerrarCanal();
                    else
                        fabrica.Ultima!.CanalActual!.RechazarEscrituras();
                }
            });
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => colgado.IsInicioVisto);

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = (colgado.Estado, colgado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, $"Cancelado: {cierre} Si un programa de la orden seguía preguntando algo, recibe el fin de la entrada: compruébalo antes de seguir."));
        }

        // El shell vuelve a su prompt y no contesta nunca a la línea de recuperación: pasado el margen de su respuesta se cierra el canal, y el
        // aviso dice lo que pasó, no que el shell no volviera ni que una orden espere una respuesta.
        [Fact]
        public async Task Cancelar_ElShellVuelveYNoContesta_CierraElCanalYLoDice()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(1) });
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => colgado.IsInicioVisto);
            fabrica.Ultima!.CanalActual!.RetrasoMarcadorRecuperacion = TimeSpan.FromMinutes(5);

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = (colgado.Estado, colgado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso. El shell volvió a su prompt tras el Ctrl+C, pero no contestó a la línea que lo devuelve a un estado conocido: se cerró el canal del shell (la conexión TCP sigue abierta). El siguiente comando abrirá un shell nuevo sobre la misma conexión y las variables exportadas se perderán. Esa línea puede haberla leído un programa lanzado con la orden: si estaba preguntando algo, compruébalo antes de seguir."));
            _ = Texto(siguiente).Should().Be("eco:siguiente\n");
            _ = siguiente.Aviso.Should().Contain("recreado");
        }

        // El shell vuelve a su prompt cuando EsperaTrasCtrlC está a punto de agotarse (un 'sudo' con pam_faildelay): la respuesta de la línea de
        // recuperación tiene su propio margen, y no se cierra un shell sano.
        [Fact]
        public async Task Cancelar_ElShellVuelveAlFinalDelPlazo_LaRespuestaTieneSuMargen()
        {
            // Arrange: el shell vuelve a los 2,2 s de los 3, y su respuesta tarda 1,1 s más.
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(3));
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, opciones);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => colgado.IsInicioVisto);
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            canal.TragarTrasCtrlCDurante(TimeSpan.FromSeconds(2.2));
            canal.RetrasoMarcadorRecuperacion = TimeSpan.FromSeconds(1.1);

            // Act
            _ = colgado.SolicitarCancelacion();
            await colgado.Finalizacion.WaitAsync(TimeSpan.FromSeconds(15));
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = (colgado.Estado, colgado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, "Cancelado: se envió Ctrl+C al proceso."));
            _ = DesdeElCtrlC(escrituras).Should().Equal(SesionShell.EscrituraEnum.CtrlC, SesionShell.EscrituraEnum.Recuperacion);
            _ = (Texto(siguiente), siguiente.Aviso).Should().Be(("eco:siguiente\n", null));
        }

        // Defensa en profundidad: del mismo terminal lee otro shell (uno interactivo en segundo plano). 'otro-shell': el de la sesión vuelve a
        // su prompt, pero la línea de recuperación la ejecuta el otro, y su marcador lo dice. 'acaba-en-otro': la cola de la orden la lanzó el
        // otro, y su marcador no dice que lea la del shell de la sesión, que no vuelve a su prompt: no se escribe nada detrás, que lo
        // ejecutaría él. En los dos, el canal se cierra en lugar de dar la cancelación por buena.
        [Theory]
        [InlineData("otro-shell", 1)]
        [InlineData("acaba-en-otro", 0)]
        public async Task Cancelar_OtroShellLeeDelTerminal_CierraElCanalLoDiceYElSiguienteNoSeEjecutaDentro(string comando, int recuperaciones)
        {
            // Arrange
            (OpcionesNativeSsh opciones, ConcurrentQueue<SesionShell.EscrituraEnum?> escrituras) = Anotando(TimeSpan.FromSeconds(1.5));
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, opciones);
            _ = await EjecutarAsync(sesion, "hola");
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            Peticion otro = Nueva(comando, timeoutSegundos: 60);
            sesion.Encolar(otro);
            await EsperasPrueba.EsperarHastaAsync(() => otro.IsInicioVisto);

            // Act
            _ = otro.SolicitarCancelacion();
            await otro.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = otro.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = otro.Aviso.Should().Contain("no lo recibió el shell de la sesión sino otro").And.Contain("se cerró el canal del shell").And.Contain("SIGHUP")
                .And.Contain("tmux").And.Contain("shell nuevo").And.Contain("se perderán").And.Contain("ssh_set_cwd").And.NotContain("no confirmó");
            _ = DesdeElCtrlC(escrituras).Should().Equal([SesionShell.EscrituraEnum.CtrlC, .. Enumerable.Repeat<SesionShell.EscrituraEnum?>(SesionShell.EscrituraEnum.Recuperacion, recuperaciones)]);
            _ = viejo.IsDispuesto.Should().BeTrue();
            _ = Texto(siguiente).Should().Be("eco:siguiente\n");
            _ = siguiente.Aviso.Should().Contain("recreado");
        }

        // Lo mismo sin que el servidor confirme el cierre: el aviso lo dice, y no afirma que lo de dentro terminara.
        [Fact]
        public async Task Cancelar_OtroShellLeeDelTerminal_ConElCierreSinConfirmar_LoDiceSinAfirmarQueTermino()
        {
            // Arrange
            using ManualResetEventSlim confirmacion = new(false);
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion otro = Nueva("otro-shell", timeoutSegundos: 60);
            sesion.Encolar(otro);
            await EsperasPrueba.EsperarHastaAsync(() => otro.IsInicioVisto);
            fabrica.Ultima!.CanalActual!.RetenerCierre(confirmacion);

            // Act
            try
            {
                _ = otro.SolicitarCancelacion();
                await otro.Finalizacion.WaitAsync(Limite);
            }
            finally
            {
                confirmacion.Set();
            }

            // Assert
            _ = otro.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = otro.Aviso.Should().Contain("no lo recibió el shell de la sesión sino otro")
                .And.Contain("se cerró el canal del shell de ssh_exec, aunque el servidor no confirmó el cierre en 1 s: puede que lo de dentro siga vivo sin terminal")
                .And.NotContain("normalmente termina");
        }
    }
}
