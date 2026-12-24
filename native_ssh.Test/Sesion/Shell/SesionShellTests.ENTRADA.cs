using FluentAssertions;
using System.Diagnostics;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    public partial class SesionShellTests
    {
        [Fact]
        public async Task EntradaInteractiva()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion pregunta = Nueva("pregunta");
            sesion.Encolar(pregunta);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(pregunta).Contains("¿Nombre?"));

            // Act
            _ = sesion.EnviarEntrada(pregunta, "ana", isEnviarEnter: true).Should().BeTrue();
            await pregunta.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = pregunta.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(pregunta).Should().Contain("recibido:ana");
        }

        // El búfer de escritura del canal (lo que se envía, en claro antes de cifrarse) queda a cero tras cada envío: el
        // comando y también una entrada sin secreto=true (política de búferes).
        [Fact]
        public async Task TrasEnviarElComandoYLaEntrada_ElEscritorDelCanalQuedaACero()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion pregunta = Nueva("pregunta");
            sesion.Encolar(pregunta);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(pregunta).Contains("¿Nombre?"));
            bool isACeroTrasComando = sesion.IsEscritorACeroParaPruebas;

            // Act
            _ = sesion.EnviarEntrada(pregunta, "ana", isEnviarEnter: true).Should().BeTrue();
            bool isACeroTrasEntrada = sesion.IsEscritorACeroParaPruebas;
            await pregunta.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = isACeroTrasComando.Should().BeTrue("el comando ya se envió");
            _ = isACeroTrasEntrada.Should().BeTrue("la entrada ya se envió");
            _ = Texto(pregunta).Should().Contain("recibido:ana");
        }

        [Fact]
        public async Task Entrada_EnPeticionNoActiva_SeRechaza()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion terminada = await EjecutarAsync(sesion, "hola");

            // Act & Assert
            _ = sesion.EnviarEntrada(terminada, "x", isEnviarEnter: true).Should().BeFalse();
            _ = sesion.EnviarEntrada(Nueva("nunca-encolada"), "x", isEnviarEnter: true).Should().BeFalse();
        }

        [Fact]
        public async Task EntradaConElCanalDelShellYaCerrado_SeRechazaConMensajeClaroSinEscribirEnEl()
        {
            // Arrange: el comando espera entrada y el servidor cierra el canal (exit); el cierre se detiene justo después de
            // observarse, con la petición aún en ejecución.
            using LoggerPrueba logger = new() { EventoBloqueante = 43 };
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, logger: logger);
            Peticion pregunta = Nueva("pregunta");
            sesion.Encolar(pregunta);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(pregunta).Contains("Nombre", StringComparison.Ordinal));
            CanalFalso canal = fabrica.Ultima!.CanalActual!;

            // Act
            canal.Cerrar();
            await logger.Bloqueado.WaitAsync(Limite);
            Action enviar = () => sesion.EnviarEntrada(pregunta, "hola", isEnviarEnter: true);
            NativeSshException error = enviar.Should().Throw<NativeSshException>().Which;
            EstadoPeticionEnum estadoAlRechazar = pregunta.Estado;
            logger.Liberar();
            await pregunta.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = logger.IsEsperaAgotada.Should().BeFalse();
            _ = estadoAlRechazar.Should().Be(EstadoPeticionEnum.Ejecutando);
            _ = error.Message.Should().Contain("canal del shell se cerró").And.Contain("no se envió");
            _ = canal.EscriturasTrasCerrar.Should().Be(0);
            _ = pregunta.Estado.Should().Be(EstadoPeticionEnum.ShellPerdido);
        }

        [Fact]
        public async Task EntradaMientrasLaInterrupcionCierraElCanal_SeRechazaSinAtribuirElCierreAlServidor()
        {
            // Arrange: el proceso ignora Ctrl+C y la interrupción escala al cierre del canal, que se detiene recién observado.
            using LoggerPrueba logger = new() { EventoBloqueante = 43 };
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, logger: logger);
            Peticion terco = Nueva("terco", timeoutSegundos: 1);
            sesion.Encolar(terco);

            // Act
            await logger.Bloqueado.WaitAsync(Limite);
            bool isEnviada = sesion.EnviarEntrada(terco, "hola", isEnviarEnter: true);
            logger.Liberar();
            await terco.Finalizacion.WaitAsync(Limite);

            // Assert: como en cualquier momento de la interrupción, la entrada se rechaza sin más.
            _ = logger.IsEsperaAgotada.Should().BeFalse();
            _ = isEnviada.Should().BeFalse();
            _ = terco.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
        }

        [Fact]
        public async Task EntradaTardia_NoPasaAComandoPosterior()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion primera = await EjecutarAsync(sesion, "hola");

            // Act
            bool isEnviada = sesion.EnviarEntrada(primera, "entrada_tardia", isEnviarEnter: true);
            Peticion segunda = Nueva("pregunta");
            sesion.Encolar(segunda);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(segunda).Contains("¿Nombre?"));

            // Assert
            _ = isEnviada.Should().BeFalse();
            _ = segunda.Estado.Should().Be(EstadoPeticionEnum.Ejecutando);
            _ = Texto(segunda).Should().NotContain("entrada_tardia");

            _ = sesion.EnviarEntrada(segunda, "respuesta_valida", isEnviarEnter: true).Should().BeTrue();
            await segunda.Finalizacion.WaitAsync(Limite);
            _ = Texto(segunda).Should().Contain("recibido:respuesta_valida");
        }

        [Fact]
        public async Task EnviarEntrada_ConElBucleColgadoEnUnaEscritura_NoSeCuelgaYDiceComoLiberarlo()
        {
            // Arrange: el bucle se queda dentro de la escritura del comando, con _candadoEscritura tomado.
            FabricaFalsa fabrica = new(Guion);
            SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            fabrica.Ultima!.ColgarEscrituras();
            Peticion colgado = Nueva("dos");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima.CanalActual!.EscriturasColgadas == 1);
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            Func<Task> enviar = () => Task.Run(() => sesion.EnviarEntrada(colgado, "x", isEnviarEnter: true)).WaitAsync(Limite);

            // Assert: la entrada se rechaza al vencer su espera, sin quedarse esperando a la escritura del bucle.
            _ = (await enviar.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("ssh_disconnect").And.Contain("no se envió");
            _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
            await sesion.DisposeAsync().AsTask().WaitAsync(Limite);
        }

        [Fact]
        public async Task EnviarEntrada_EsperandoAlCandadoDeEscritura_AtiendeSuTokenYElCierreDeLaSesion()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            fabrica.Ultima!.ColgarEscrituras();
            Peticion colgado = Nueva("dos");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima.CanalActual!.EscriturasColgadas == 1);
            using CancellationTokenSource cancelacion = new(TimeSpan.FromMilliseconds(200));
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            Func<Task> cancelada = () => Task.Run(() => sesion.EnviarEntrada(colgado, "x", isEnviarEnter: true, cancellationToken: cancelacion.Token)).WaitAsync(Limite);
            Task<bool> durante = Task.Run(() => sesion.EnviarEntrada(colgado, "y", isEnviarEnter: true));
            _ = await cancelada.Should().ThrowAsync<OperationCanceledException>();
            TimeSpan tiempoCancelada = reloj.Elapsed;
            await sesion.DisposeAsync().AsTask().WaitAsync(Limite);
            Func<Task> cerrada = () => durante.WaitAsync(Limite);

            // Assert: ninguna se queda esperando a que el servidor acepte la escritura del bucle.
            _ = tiempoCancelada.Should().BeLessThan(TimeSpan.FromSeconds(1.5));
            _ = (await cerrada.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("cerr");
        }

        [Fact]
        public async Task EntradaConElCanalCerradoPorElServidorSinQueLaLecturaLoVea_DiceQueElCanalDejoDeAdmitirEscrituras()
        {
            // Arrange: el servidor cerró el canal y la conexión sigue viva, pero la lectura aún no ha visto el cierre.
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion pregunta = Nueva("pregunta");
            sesion.Encolar(pregunta);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(pregunta).Contains("¿Nombre?"));
            fabrica.Ultima!.CanalActual!.RechazarEscrituras();

            // Act
            Action enviar = () => sesion.EnviarEntrada(pregunta, "ana", isEnviarEnter: true);

            // Assert
            _ = enviar.Should().Throw<NativeSshException>().Which.Message.Should().Contain("dejó de admitir escrituras").And.Contain("parte de la entrada")
                .And.NotContain("perdió la conexión");
        }

        [Fact]
        public async Task EntradaColgadaCuyoComandoTerminaComoShellPerdido_AlCerrarLaSesionNoDiceQueTerminaComoCancelado()
        {
            // Arrange: la entrada se queda dentro de la escritura y, mientras tanto, el servidor cierra el canal (el comando
            // termina como shell perdido); después, ssh_disconnect.
            FabricaFalsa fabrica = new(Guion);
            SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado", timeoutSegundos: 60);
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            fabrica.Ultima!.ColgarEscrituras();
            CanalFalso canal = fabrica.Ultima.CanalActual!;
            Task<bool> entrada = Task.Run(() => sesion.EnviarEntrada(colgado, "datos", isEnviarEnter: true));
            await EsperasPrueba.EsperarHastaAsync(() => canal.EscriturasColgadas == 1);
            canal.Cerrar();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Act
            await sesion.DisposeAsync().AsTask().WaitAsync(Limite);
            Func<Task> entradaAlCerrar = () => entrada.WaitAsync(Limite);

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.ShellPerdido);
            _ = (await entradaAlCerrar.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("ya había terminado como shell perdido")
                .And.NotContain("termina como cancelado");
        }

        [Fact]
        public async Task EntradaQueFallaAlEscribir_LanzaConLaCausaRealEnLugarDeDevolverFalse()
        {
            // Arrange: la conexión cae sin que el canal se entere (escribir en él falla).
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion pregunta = Nueva("pregunta");
            sesion.Encolar(pregunta);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(pregunta).Contains("¿Nombre?"));
            fabrica.Ultima!.CaerSinCerrarCanal();

            // Act
            Action enviar = () => sesion.EnviarEntrada(pregunta, "ana", isEnviarEnter: true);

            // Assert
            _ = enviar.Should().Throw<NativeSshException>().Which.Message.Should().Contain("perdió la conexión SSH").And.Contain("parte de la entrada");
        }
    }
}
