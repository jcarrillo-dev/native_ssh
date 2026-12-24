using FluentAssertions;
using System.Collections.Concurrent;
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
        public async Task Dispose_ConElBucleColgadoEnUnaEscritura_LiberaLaConexionYElComandoTerminaCancelado()
        {
            // Arrange: escribir en el shell no vuelve hasta que se libera la conexión (SSH.NET con la ventana del servidor
            // agotada); el bucle se queda dentro al enviar el comando.
            FabricaFalsa fabrica = new(Guion);
            SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            fabrica.Ultima!.ColgarEscrituras();
            Peticion colgado = Nueva("dos");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima.CanalActual!.EscriturasColgadas == 1);
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            await sesion.DisposeAsync().AsTask().WaitAsync(Limite);

            // Assert
            _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = fabrica.Ultima.IsConectada.Should().BeFalse();
        }

        [Fact]
        public async Task Reset_AbreShellNuevoSinAviso()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");

            // Act
            sesion.SolicitarReset();
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = siguiente.Aviso.Should().BeNull();
            _ = fabrica.Ultima!.ShellsAbiertos.Should().Be(2);
        }

        // Lo que dice la descripción de ssh_reset_shell: cancela el comando en ejecución, y el que espera en la cola no se
        // cancela y se ejecuta en el shell nuevo.
        [Fact]
        public async Task Reset_CancelaElEnEjecucion_YElEncoladoSeEjecutaEnElShellNuevo()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            Peticion encolada = Nueva("hola");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            sesion.Encolar(encolada);

            // Act
            sesion.SolicitarReset();
            await colgado.Finalizacion.WaitAsync(Limite);
            await encolada.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = encolada.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(encolada).Should().Be("eco:hola\n");
            _ = fabrica.Ultima!.ShellsAbiertos.Should().BeGreaterThanOrEqualTo(2);
        }

        // ssh_reset_shell con un comando en marcha: al volver, el canal del shell ya está cerrado, no se le escribió nada (ni
        // Ctrl+C ni la línea de recuperación) y la petición ya terminó, Cancelado con el aviso del reset. El comando siguiente
        // va a un shell nuevo.
        [Fact]
        public async Task Reset_ConUnComandoEnMarcha_CierraElCanalAlMomentoSinEscribirleNadaYTerminaLaPeticion()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            int escrituras = viejo.EscriturasRecibidas;

            // Act
            sesion.SolicitarReset();
            bool isCerradoAlVolver = viejo.IsCerrado;
            bool isTerminadaAlVolver = colgado.IsFinalizada;
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = isCerradoAlVolver.Should().BeTrue();
            _ = isTerminadaAlVolver.Should().BeTrue();
            _ = (colgado.Estado, colgado.CodigoSalida, colgado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, 130, (string?)SesionShell.AvisoCerradoPorReset));
            _ = viejo.EscriturasRecibidas.Should().Be(escrituras, "el reset no escribe nada en el shell que cierra: ni Ctrl+C ni la línea de recuperación");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = fabrica.Ultima.CanalActual.Should().NotBeSameAs(viejo);
            _ = fabrica.Conexiones.Should().Be(1, "el reset conserva la conexión");
        }

        // El comando que muere es el que el shell tenía al cerrarse, no el que la cola toma mientras el reset espera a que el
        // servidor confirme el cierre (aquí, retenido hasta agotar esa espera): el encolado se ejecuta en el shell nuevo, que
        // la cola abre cuando el reset termina, y el reset no cierra ese shell nuevo.
        [Fact]
        public async Task Reset_ConElCierreSinConfirmar_MuereElQueTeniaElShellYElEncoladoSigueEnElNuevo()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            Peticion encolada = Nueva("hola");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            sesion.Encolar(encolada);
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim confirmacion = new(false);
            viejo.RetenerCierre(confirmacion);

            // Act
            try
            {
                sesion.SolicitarReset();
            }
            finally
            {
                confirmacion.Set();
            }

            await encolada.Finalizacion.WaitAsync(Limite);
            CanalFalso? nuevo = fabrica.Ultima.CanalActual;

            // Assert
            _ = (colgado.Estado, colgado.Aviso).Should().Be((EstadoPeticionEnum.Cancelado, (string?)SesionShell.AvisoCerradoPorReset));
            _ = (encolada.Estado, Texto(encolada)).Should().Be((EstadoPeticionEnum.Completado, "eco:hola\n"));
            _ = nuevo.Should().NotBeSameAs(viejo);
            _ = nuevo!.IsCerrado.Should().BeFalse("el shell que abrió la cola después del reset no cae por él");
        }

        // Una petición que esperaba al reset para abrir el shell nuevo y se corta (ssh_cancel, su plazo) no se lleva la espera: la
        // siguiente tampoco abre el shell hasta que el reset termina (aquí, con el cierre retenido, cuando agota su espera de la
        // confirmación, 1 s). Con MaxSessions 1, abrirlo antes le quitaba la sesión al cierre o al borrado del reset.
        [Fact]
        public async Task Reset_LaSiguienteAUnaCortadaMientrasEsperabaAlReset_TampocoAbreElShellAntesDeQueTermine()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            Peticion cortada = Nueva("hola");
            Peticion siguiente = Nueva("adios");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            sesion.Encolar(cortada);
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim confirmacion = new(false);
            viejo.RetenerCierre(confirmacion);
            Stopwatch reloj = Stopwatch.StartNew();
            Task reset = Task.Run(sesion.SolicitarReset);
            TimeSpan transcurrido;
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => cortada.Estado == EstadoPeticionEnum.Ejecutando);
                _ = cortada.SolicitarCancelacion();
                await cortada.Finalizacion.WaitAsync(Limite);

                // Act
                sesion.Encolar(siguiente);
                await siguiente.Finalizacion.WaitAsync(Limite);
                transcurrido = reloj.Elapsed;
            }
            finally
            {
                confirmacion.Set();
            }

            await reset.WaitAsync(Limite);

            // Assert
            _ = cortada.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = (siguiente.Estado, Texto(siguiente)).Should().Be((EstadoPeticionEnum.Completado, "eco:adios\n"));
            _ = transcurrido.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(900), "el shell nuevo se abre cuando el reset termina, y el reset espera 1 s la confirmación del cierre retenido");
            _ = fabrica.Ultima.CanalActual.Should().NotBeSameAs(viejo);
        }

        // vaciarCola=true quita la cola antes de cerrar, bajo el candado con que el bucle toma cada petición: con el cierre
        // retenido (el reset espera su confirmación), la cola no llega a tomar la encolada y ejecutarla en el shell nuevo.
        [Fact]
        public async Task ResetConVaciarCola_ConElCierreSinConfirmar_LaEncoladaNoEmpiezaEnElShellNuevo()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            Peticion encolada = Nueva("hola");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            sesion.Encolar(encolada);
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim confirmacion = new(false);
            viejo.RetenerCierre(confirmacion);

            // Act
            LimpiezaGuardados limpieza;
            try
            {
                limpieza = sesion.SolicitarResetConLimpieza(isVaciarCola: true);
            }
            finally
            {
                confirmacion.Set();
            }

            await encolada.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "adios");

            // Assert
            _ = (encolada.Estado, encolada.Aviso, Texto(encolada)).Should().Be((EstadoPeticionEnum.Cancelado, (string?)SesionShell.AvisoQuitadaDeLaCola, ""));
            _ = limpieza.QuitadasDeLaCola.Should().Equal(encolada.IdTexto);
            _ = (siguiente.Estado, Texto(siguiente)).Should().Be((EstadoPeticionEnum.Completado, "eco:adios\n"));
        }

        // vaciarCola solo toca la cola de su sesión: la de otro destino sigue esperando.
        [Fact]
        public async Task ResetConVaciarCola_NoTocaLaColaDeOtraSesion()
        {
            // Arrange
            FabricaFalsa fabricaA = new(Guion);
            FabricaFalsa fabricaB = new(Guion);
            await using SesionShell sesionA = Crear(fabricaA);
            await using SesionShell sesionB = Crear(fabricaB);
            Peticion colgadoA = Nueva("colgado");
            Peticion colgadoB = Nueva("colgado");
            Peticion encoladaA = Nueva("hola");
            Peticion encoladaB = Nueva("hola");
            sesionA.Encolar(colgadoA);
            sesionB.Encolar(colgadoB);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgadoA).Contains("empezando") && Texto(colgadoB).Contains("empezando"));
            sesionA.Encolar(encoladaA);
            sesionB.Encolar(encoladaB);

            // Act
            LimpiezaGuardados limpieza = sesionA.SolicitarResetConLimpieza(isVaciarCola: true);

            // Assert
            _ = limpieza.QuitadasDeLaCola.Should().Equal(encoladaA.IdTexto);
            _ = encoladaA.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = (encoladaB.Estado, colgadoB.Estado).Should().Be((EstadoPeticionEnum.Encolado, EstadoPeticionEnum.Ejecutando));
        }

        [Fact]
        public async Task Dispose_CancelaLoPendiente()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            Peticion encolada = Nueva("hola");
            sesion.Encolar(colgado);
            sesion.Encolar(encolada);
            await EsperasPrueba.EsperarHastaAsync(() => colgado.Estado == EstadoPeticionEnum.Ejecutando);

            // Act
            await sesion.DisposeAsync();
            await sesion.DisposeAsync();
            Peticion tardia = Nueva("tarde");
            sesion.Encolar(tardia);

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = encolada.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = tardia.Estado.Should().Be(EstadoPeticionEnum.Error);
        }

        [Fact]
        public async Task Dispose_ConUnComandoEnCurso_NuncaLoTerminaComoError()
        {
            // Arrange: la carrera (el bucle ve la sesión cerrada antes de que se cancele su token) es muy estrecha, así
            // que se repite muchas veces en paralelo.
            ConcurrentQueue<string> fallos = new();

            // Act
            await Parallel.ForAsync(0, 4000, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (_, _) =>
            {
                SesionShell sesion = Crear(new FabricaFalsa(Guion));
                Peticion colgado = Nueva("colgado");
                sesion.Encolar(colgado);
                await EsperasPrueba.EsperarHastaAsync(() => colgado.Estado == EstadoPeticionEnum.Ejecutando);
                await sesion.DisposeAsync();
                if (colgado.Estado != EstadoPeticionEnum.Cancelado)
                    fallos.Enqueue($"{colgado.Estado}: {colgado.Aviso}");
            });

            // Assert
            _ = fallos.Should().BeEmpty();
        }

        [Fact]
        public async Task Dispose_EnLaVentanaEntreMarcarElCierreYCancelarlo_ElComandoQueIbaAConectarTerminaCancelado()
        {
            // Arrange: una lectura está conectando y retiene el candado de conexión; un comando espera ese candado.
            using LoggerPrueba logger = new() { EventoBloqueante = 40 };
            using SemaphoreSlim conexion = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoConexion = conexion };
            SesionShell sesion = Crear(fabrica, logger: logger);
            Task<ResultadoCanalExec> lectura = sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.ConexionesRetenidas == 1);
            Peticion comando = Nueva("hola");
            sesion.Encolar(comando);
            await EsperasPrueba.EsperarHastaAsync(() => comando.Estado == EstadoPeticionEnum.Ejecutando);

            // Act: el cierre se detiene recién marcado, con _cierre aún sin cancelar; en esa ventana la lectura termina de
            // conectar y el comando obtiene el candado, ve la sesión cerrada y falla.
            Task cierre = Task.Run(() => sesion.DisposeAsync().AsTask());
            await logger.Bloqueado.WaitAsync(Limite);
            _ = conexion.Release();
            await comando.Finalizacion.WaitAsync(Limite);
            EstadoPeticionEnum estadoEnLaVentana = comando.Estado;
            logger.Liberar();
            await cierre.WaitAsync(Limite);
            _ = await Record.ExceptionAsync(() => lectura);

            // Assert: el fallo se atribuye al cierre aunque _cierre no estuviera cancelado.
            _ = logger.IsEsperaAgotada.Should().BeFalse();
            _ = estadoEnLaVentana.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = comando.Aviso.Should().Contain("se cerró");
        }
    }
}
