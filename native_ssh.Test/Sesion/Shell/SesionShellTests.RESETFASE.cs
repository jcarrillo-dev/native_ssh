using System.Diagnostics;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    // ssh_reset_shell frente a la petición que tiene el bucle de la cola, fase a fase, cuando aún no tiene shell: lo que el reset
    // da por cancelado no llega a ningún shell, y lo que el bucle esperaba sin canal (la conexión, la apertura del shell) se
    // corta. Y la apertura del shell en curso o ya terminada sin nadie que la recogiera no sobrevive al reset.
    public partial class SesionShellTests
    {
        // El reset llega mientras el bucle abre el shell de la petición que ya tomó (aún sin canal) y la cancelación que lo
        // despierta se retrasa (como un grupo de hilos cargado) hasta que la cola ya ha pasado a la petición siguiente: la
        // apertura termina antes, y el comando que el reset dio por cancelado no se escribe en ningún shell.
        [Fact]
        public async Task ResetMientrasSeAbreElShell_ConLaCancelacionRetrasada_ElComandoNoLlegaANingunShell()
        {
            for (int i = 0; i < 5; i++)
            {
                // Arrange
                using SemaphoreSlim apertura = new(0);
                TaskCompletionSource puerta = new(TaskCreationOptions.RunContinuationsAsynchronously);
                FabricaFalsa fabrica = new(Guion) { BloqueoAperturaShell = apertura };
                await using SesionShell sesion = Crear(fabrica, Opciones() with { AntesDeInterrumpirTrasResetPrueba = () => puerta.Task });
                string comando = $"orden_{i}";
                Peticion peticion = Nueva(comando);
                Peticion siguiente = Nueva("adios");
                try
                {
                    sesion.Encolar(peticion);
                    await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima?.AperturasShellRetenidas == 1);

                    // Act
                    _ = sesion.SolicitarResetConLimpieza();
                    bool isTerminadaAlVolver = peticion.IsFinalizada;
                    _ = apertura.Release(10);
                    sesion.Encolar(siguiente);
                    await siguiente.Finalizacion.WaitAsync(Limite);

                    // Assert
                    string[] comandos = [.. fabrica.Ultima!.Comandos];
                    string visto = $"vuelta {i}: comandos=[{string.Join(" | ", comandos)}] peticion={peticion.Estado} '{peticion.Aviso}' siguiente={siguiente.Estado}";
                    _ = isTerminadaAlVolver.Should().BeTrue(visto);
                    _ = (peticion.Estado, peticion.CodigoSalida, peticion.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, 130, (string?)SesionShell.AvisoNoEnviadaPorReset), visto);
                    _ = comandos.Should().NotContain(comando, "el reset la dio por cancelada: no llega a ningún shell, tampoco al nuevo; " + visto);
                    _ = (peticion.IsEnvioIniciado, peticion.IsComandoEnviado).Should().Be((false, false), visto);
                    _ = (siguiente.Estado, Texto(siguiente)).Should().Be((EstadoPeticionEnum.Completado, "eco:adios\n"), visto);
                }
                finally
                {
                    _ = puerta.TrySetResult();
                }
            }
        }

        // El reset llega con la petición tomada y conectando (sin canal todavía, como con un login lento o una red que no
        // responde): termina Cancelado con el aviso del reset al volver, no se ejecuta después en el shell nuevo y el bucle deja
        // de esperar la conexión sin que esta termine (Peticion.Interrumpir): la cola no se queda colgada en ella.
        [Fact]
        public async Task ResetConLaPeticionConectando_NoSeEjecutaDespuesYLaColaDejaDeEsperarLaConexion()
        {
            // Arrange: la conexión no termina hasta que se libera (atiende el token, como la de SSH.NET con su plazo).
            using SemaphoreSlim conexion = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoConexion = conexion };
            await using SesionShell sesion = Crear(fabrica);
            Peticion conectando = Nueva("hola");
            sesion.Encolar(conectando);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.ConexionesRetenidas == 1);

            // Act
            _ = sesion.SolicitarResetConLimpieza();
            bool isTerminadaAlVolver = conectando.IsFinalizada;
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.ConexionesRetenidas == 0);
            _ = conexion.Release(10);
            Peticion siguiente = Nueva("adios");
            sesion.Encolar(siguiente);
            await siguiente.Finalizacion.WaitAsync(Limite);
            string[] comandos = [.. fabrica.Ultima!.Comandos];

            // Assert
            string visto = $"comandos=[{string.Join(" | ", comandos)}] conectando={conectando.Estado} '{conectando.Aviso}' siguiente={siguiente.Estado} '{Texto(siguiente)}'";
            _ = isTerminadaAlVolver.Should().BeTrue(visto);
            _ = (conectando.Estado, conectando.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, (string?)SesionShell.AvisoNoEnviadaPorReset), visto);
            _ = comandos.Should().NotContain(c => c.Contains("hola", StringComparison.Ordinal), "el comando que el reset dio por Cancelado no se ejecuta en el shell nuevo: " + visto);
            _ = (siguiente.Estado, Texto(siguiente)).Should().Be((EstadoPeticionEnum.Completado, "eco:adios\n"), visto);
        }

        // La apertura del shell de un comando que se cortó mientras se abría (ssh_cancel, su plazo) sigue en segundo plano y
        // termina antes del reset sin que nadie recoja su canal: el reset la cierra, y el comando siguiente abre un shell nuevo en
        // lugar de usar el que se abrió antes del reset.
        [Fact]
        public async Task Reset_ConLaAperturaDeUnComandoCortadoYaTerminada_ElSiguienteAbreUnShellNuevo()
        {
            // Arrange
            using SemaphoreSlim apertura = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoAperturaShell = apertura };
            await using SesionShell sesion = Crear(fabrica);
            Peticion cortada = Nueva("hola");
            sesion.Encolar(cortada);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima?.AperturasShellRetenidas == 1);
            _ = cortada.SolicitarCancelacion();
            await cortada.Finalizacion.WaitAsync(Limite);
            _ = apertura.Release();
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima!.ShellsAbiertos == 1);
            CanalFalso deAntes = fabrica.Ultima!.CanalActual!;

            // Act
            _ = sesion.SolicitarResetConLimpieza();
            _ = apertura.Release(10);
            Peticion siguiente = await EjecutarAsync(sesion, "despues");

            // Assert
            _ = cortada.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = (siguiente.Estado, Texto(siguiente)).Should().Be((EstadoPeticionEnum.Completado, "eco:despues\n"));
            _ = fabrica.Ultima.AperturasShell.Should().Be(2, "el comando siguiente al reset abre un shell nuevo");
            _ = fabrica.Ultima.CanalActual.Should().NotBeSameAs(deAntes);
            _ = deAntes.IsCerrado.Should().BeTrue("el reset cierra el canal de la apertura que nadie recogió");
        }
        // El reset llega con la petición conectando y la cancelación que despierta al bucle se retrasa hasta que la cola ya ha
        // pasado a la siguiente: la conexión termina antes, el bucle abre un shell nuevo para ella y no le envía su comando (el
        // reset ya se había quedado con su final).
        [Fact]
        public async Task ResetConLaPeticionConectando_ConLaCancelacionRetrasada_NoLlegaAlShellQueSeAbreDespues()
        {
            // Arrange
            using SemaphoreSlim conexion = new(0);
            TaskCompletionSource puerta = new(TaskCreationOptions.RunContinuationsAsynchronously);
            FabricaFalsa fabrica = new(Guion) { BloqueoConexion = conexion };
            await using SesionShell sesion = Crear(fabrica, Opciones() with { AntesDeInterrumpirTrasResetPrueba = () => puerta.Task });
            Peticion conectando = Nueva("hola");
            Peticion siguiente = Nueva("adios");
            try
            {
                sesion.Encolar(conectando);
                await EsperasPrueba.EsperarHastaAsync(() => fabrica.ConexionesRetenidas == 1);

                // Act
                _ = sesion.SolicitarResetConLimpieza();
                _ = conexion.Release(10);
                sesion.Encolar(siguiente);
                await siguiente.Finalizacion.WaitAsync(Limite);
            }
            finally
            {
                _ = puerta.TrySetResult();
            }

            // Assert
            string[] comandos = [.. fabrica.Ultima!.Comandos];
            string visto = $"comandos=[{string.Join(" | ", comandos)}] conectando={conectando.Estado} '{conectando.Aviso}'";
            _ = (conectando.Estado, conectando.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, (string?)SesionShell.AvisoNoEnviadaPorReset), visto);
            _ = comandos.Should().NotContain("hola", visto);
            _ = (siguiente.Estado, Texto(siguiente)).Should().Be((EstadoPeticionEnum.Completado, "eco:adios\n"), visto);
        }

        // Con un comando en marcha, quien espera su respuesta no despierta antes de que el reset cierre su canal: mientras el
        // cierre espera la confirmación del servidor (retenida), la petición sigue sin terminar; al confirmarse, termina
        // Cancelado con el aviso del reset.
        [Fact]
        public async Task ResetConUnComandoEnMarcha_LaPeticionTerminaTrasCerrarseElCanal()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim confirmacion = new(false);
            viejo.RetenerCierre(confirmacion);
            Task reset = Task.Run(() => sesion.SolicitarResetConLimpieza());
            bool isTerminadaMientrasSeCierra;
            try
            {
                // Act
                await EsperasPrueba.EsperarHastaAsync(() => viejo.IsDispuesto);
                isTerminadaMientrasSeCierra = colgado.IsFinalizada;
            }
            finally
            {
                confirmacion.Set();
            }

            await reset.WaitAsync(Limite);

            // Assert
            _ = isTerminadaMientrasSeCierra.Should().BeFalse("quien espera la respuesta no despierta antes de que se cierre el canal");
            _ = (colgado.Estado, colgado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, (string?)SesionShell.AvisoCerradoPorReset));
        }

        // El reset llega mientras ssh_cancel espera la línea de recuperación de un proceso que no responde a Ctrl+C: el reset se
        // queda con la petición (Cancelado con su aviso), no se escribe nada más en el canal viejo y el comando siguiente va a un
        // shell nuevo.
        [Fact]
        public async Task ResetMientrasSeInterrumpe_SeQuedaConLaPeticionYNoEscribeMasEnElCanalViejo()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, Opciones() with { EsperaTrasCtrlC = TimeSpan.FromSeconds(30) });
            Peticion terco = Nueva("terco", timeoutSegundos: 60);
            sesion.Encolar(terco);
            await EsperasPrueba.EsperarHastaAsync(() => terco.IsInicioVisto);
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            _ = terco.SolicitarCancelacion();
            await EsperasPrueba.EsperarHastaAsync(() => viejo.SigintsRecibidos == 1);

            // Act
            _ = sesion.SolicitarResetConLimpieza();
            int escriturasTrasElReset = viejo.EscriturasRecibidas;
            Peticion siguiente = await EjecutarAsync(sesion, "adios");

            // Assert
            _ = (terco.Estado, terco.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, (string?)SesionShell.AvisoCerradoPorReset));
            _ = viejo.EscriturasRecibidas.Should().Be(escriturasTrasElReset, "tras el reset no se escribe nada más en el canal viejo (ni la recuperación)");
            _ = viejo.IsCerrado.Should().BeTrue();
            _ = (siguiente.Estado, Texto(siguiente)).Should().Be((EstadoPeticionEnum.Completado, "eco:adios\n"));
        }

        // El reset llega mientras el shell de la petición se inicializa (el canal ya está abierto y el login no ha respondido):
        // el reset cierra ese canal y se queda con la petición, cuyo comando no se envía.
        [Fact]
        public async Task ResetDuranteLaInicializacionDelShell_CierraElCanalYNoEnviaElComando()
        {
            // Arrange: un login que se traga lo que le llega mientras arranca (más que el plazo de la prueba).
            FabricaFalsa fabrica = new(Guion, login: LoginFalsoEnum.ComeInicializacion, retrasoLogin: TimeSpan.FromMinutes(5));
            await using SesionShell sesion = Crear(fabrica, Opciones(timeoutInicializacionSegundos: 60));
            Peticion abriendo = Nueva("hola", timeoutSegundos: 60);
            sesion.Encolar(abriendo);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima?.CanalActual is { EscriturasRecibidas: > 0 });
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;

            // Act
            _ = sesion.SolicitarResetConLimpieza();

            // Assert
            _ = (abriendo.Estado, abriendo.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, (string?)SesionShell.AvisoNoEnviadaPorReset));
            _ = (abriendo.IsEnvioIniciado, abriendo.IsComandoEnviado).Should().Be((false, false));
            _ = viejo.IsCerrado.Should().BeTrue();
            _ = fabrica.Ultima.Comandos.Should().NotContain("hola");
        }

        // El reset llega con una entrada de ssh_input atascada en el envío (el servidor no la acepta): no espera a esa escritura
        // más de lo acotado y cierra el shell igual; la petición termina Cancelado con el aviso del reset y dice que su comando
        // llegó al shell (pudo ejecutarse).
        [Fact]
        public async Task ResetConUnaEntradaAtascada_NoEsperaMasDeLoAcotadoYCierraElShell()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion pregunta = Nueva("pregunta", timeoutSegundos: 60);
            sesion.Encolar(pregunta);
            await EsperasPrueba.EsperarHastaAsync(() => pregunta.IsInicioVisto);
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            viejo.RetenerEscrituras(retencion);
            Task<bool> entrada = Task.Run(() => sesion.EnviarEntrada(pregunta, "ana", isEnviarEnter: true));
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => viejo.EscriturasRetenidas == 1);

                // Act
                Stopwatch reloj = Stopwatch.StartNew();
                _ = sesion.SolicitarResetConLimpieza();
                TimeSpan duracion = reloj.Elapsed;

                // Assert
                _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(10), "la espera a la escritura atascada está acotada");
                _ = (pregunta.Estado, pregunta.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, (string?)SesionShell.AvisoCerradoPorReset));
                _ = pregunta.IsEnvioIniciado.Should().BeTrue();
            }
            finally
            {
                retencion.Set();
            }

            _ = await Record.ExceptionAsync(() => entrada.WaitAsync(Limite));
        }
        // Justo tras el reset, la sesión ya no enseña como petición en curso (ssh_status, peticionActual) la que el reset dio por
        // cancelada, aunque el bucle aún no se haya enterado (aquí, con la cancelación que lo despierta retrasada).
        [Fact]
        public async Task ResetConLaPeticionConectando_LaSesionYaNoLaEnsenaEnCurso()
        {
            // Arrange
            using SemaphoreSlim conexion = new(0);
            TaskCompletionSource puerta = new(TaskCreationOptions.RunContinuationsAsynchronously);
            FabricaFalsa fabrica = new(Guion) { BloqueoConexion = conexion };
            await using SesionShell sesion = Crear(fabrica, Opciones() with { AntesDeInterrumpirTrasResetPrueba = () => puerta.Task });
            Peticion conectando = Nueva("hola");
            sesion.Encolar(conectando);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.ConexionesRetenidas == 1 && sesion.PeticionActual is not null);
            Peticion? actual;
            try
            {
                // Act
                _ = sesion.SolicitarResetConLimpieza();
                actual = sesion.PeticionActual;
            }
            finally
            {
                _ = puerta.TrySetResult();
                _ = conexion.Release(10);
            }

            // Assert
            _ = conectando.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = actual.Should().BeNull("la petición que el reset dio por cancelada ya no es la del bucle");
        }
        // ssh_input al comando que el reset ya dio por cancelado, mientras el reset espera a que el servidor confirme el cierre
        // de su canal: no se admite, y no se dice de él lo que no le pasará (que el canal se cerró desde el servidor y que
        // terminará como shell perdido): termina Cancelado con el aviso del reset.
        [Fact]
        public async Task ResetConUnComandoEnMarcha_LaEntradaMientrasSeCierra_NoSeAdmiteNiSeDaPorShellPerdido()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion pregunta = Nueva("pregunta", timeoutSegundos: 60);
            sesion.Encolar(pregunta);
            await EsperasPrueba.EsperarHastaAsync(() => pregunta.IsInicioVisto);
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim confirmacion = new(false);
            viejo.RetenerCierre(confirmacion);
            Task reset = Task.Run(() => sesion.SolicitarResetConLimpieza());
            Exception? error;
            bool isEnviada = false;
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => viejo.IsDispuesto);

                // Act
                error = Record.Exception(() => isEnviada = sesion.EnviarEntrada(pregunta, "ana", isEnviarEnter: true));
            }
            finally
            {
                confirmacion.Set();
            }

            await reset.WaitAsync(Limite);

            // Assert
            _ = error.Should().BeNull("la entrada no se admite, sin decir que el canal se cerró desde el servidor");
            _ = isEnviada.Should().BeFalse();
            _ = (pregunta.Estado, pregunta.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, (string?)SesionShell.AvisoCerradoPorReset));
        }
    }
}
