using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // ssh_input decide si envía con el candado de escritura del canal ya tomado, que puede tardar (el bucle lo retiene mientras
    // escribe): lo que cambie durante esa espera cuenta. Si entretanto el destino pasa a solo lectura (ssh_set_readonly ya
    // respondió) o se pide cancelar el comando (ssh_reset_shell, ssh_cancel), la entrada no se envía: el comando no la lee y
    // el rechazo dice por qué. Contra el sshd de las pruebas: lo que cambia se coloca en la espera con el gancho de las
    // opciones (OpcionesNativeSsh.EntradaPrueba), no con plazos.
    // Que no se envía se mira en lo que native_ssh escribe en el terminal, y no en lo que leyó el comando: un read que acaba con la
    // variable vacía no dice quién le contestó. Pudo ser el Enter de la entrada rechazada, pero también el salto con que empieza la
    // línea de recuperación, si se escribe tras el Ctrl+C sin saber quién lee el terminal (medido: 1 de 400, con la máquina
    // cargada), o el cierre del terminal, tras el que bash aún puede seguir con la línea (ResetCierraAlMomentoTests).
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class EntradaRecomprobadaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // El comando espera una línea del terminal.
        private const string ComandoQueLee = "read -r x; echo leido=$x";

        private readonly SshdPropio _sshd = new(string.Empty);

        // El origen de cada escritura de native_ssh en el terminal, en orden.
        private readonly ConcurrentQueue<SesionShell.EscrituraEnum?> _escrituras = new();
        private GestorSesiones? _gestor;
        private OpcionesNativeSsh? _opciones;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd.Dispose();
            }
        }

        // Las herramientas con 'enLaEspera' colocado entre la comprobación de la herramienta y el candado de escritura (una vez).
        private HerramientasSsh Herramientas(Action<Peticion> enLaEspera)
        {
            Action<Peticion>? pendiente = enLaEspera;
            _opciones = _sshd.Sshd.Opciones() with
            {
                AntesDeEscribirEnElShellPrueba = (origen, _) => _escrituras.Enqueue(origen),
                EntradaPrueba = (peticion, isDecidida) =>
                {
                    if (!isDecidida)
                        Interlocked.Exchange(ref pendiente, null)?.Invoke(peticion);
                }
            };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(_opciones), new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, _opciones);
        }

        // De la entrada rechazada no se escribió nada, tampoco su Enter; el comando, sí.
        private void ComprobarQueNoSeTecleoNada()
        {
            salida.WriteLine($"escrito en el terminal: {string.Join(' ', _escrituras)}");
            _ = _escrituras.Should().Contain(SesionShell.EscrituraEnum.Comando, "se ve lo que se escribe").And.NotContain(SesionShell.EscrituraEnum.Tecleado, "la entrada se rechazó");
        }

        [Fact]
        public async Task SoloLecturaActivadoMientrasLaEntradaEsperaElCandado_NoSeEnvia()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas(_ => _opciones!.SoloLecturaEnSesion.TryAnadir("*", out string? _).Should().BeTrue());
            string destino = _sshd.Sshd.Destino.Clave;
            ResultadoComando lectura = await herramientas.EjecutarAsync(destino, ComandoQueLee, esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, lectura.Id);

            // Act
            Func<Task> entrada = () => herramientas.EnviarEntradaAsync(lectura.Id, "TARDIA", esperarSegundos: 5);

            // Assert
            NativeSshException error = (await entrada.Should().ThrowAsync<NativeSshException>()).Which;
            salida.WriteLine(error.Message);
            _ = error.Message.Should().Contain("solo lectura").And.Contain("ssh_set_readonly").And.Contain("ssh_input");
            _ = _gestor!.BuscarPeticion(lectura.Id).Estado.Should().Be(EstadoPeticionEnum.Ejecutando, "el comando sigue esperando su línea: no la recibió");
            ComprobarQueNoSeTecleoNada();
            _ = await herramientas.CancelarAsync(lectura.Id);
        }

        // La cancelación pedida desde fuera del bucle (ssh_reset_shell responde al momento; ssh_cancel la pide y espera): hasta que
        // el bucle la atiende, la petición sigue en ejecución, pero ya no admite entrada.
        [Theory]
        [InlineData("reset")]
        [InlineData("cancel")]
        public async Task CancelacionPedidaAntesDeLaEntrada_NoSeEnvia(string modo)
        {
            // Arrange
            HerramientasSsh? herramientas = null;
            string destino = _sshd.Sshd.Destino.Clave;
            herramientas = Herramientas(peticion =>
            {
                if (modo == "reset")
                    _ = herramientas!.ReiniciarShell(destino);
                else
                    _ = peticion.SolicitarCancelacion();
            });
            ResultadoComando lectura = await herramientas.EjecutarAsync(destino, ComandoQueLee, esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, lectura.Id);

            // Act
            Func<Task> entrada = () => herramientas.EnviarEntradaAsync(lectura.Id, "TARDIA", esperarSegundos: 5);

            // Assert
            NativeSshException error = (await entrada.Should().ThrowAsync<NativeSshException>()).Which;
            salida.WriteLine(error.Message);
            _ = error.Message.Should().StartWith("No se envió la entrada");
            await EsperasPrueba.EsperarFinAsync(_gestor!, lectura.Id);
            ResultadoComando final = await herramientas.LeerSalidaAsync(lectura.Id, 0).ComoComando();
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = final.Salida.Should().NotContain("TARDIA");
            ComprobarQueNoSeTecleoNada();
        }
    }

    // El texto del rechazo dice lo que la sesión vio al decidir, no lo que haya después: si la marca de inicio llega justo tras el
    // rechazo, la causa sigue siendo que aún no constaba el inicio (y no «se está interrumpiendo, cerrando o ya no ocupa el shell»).
    [Trait("Categoria", "Integracion")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class EntradaRechazoCausaTests : IAsyncLifetime
    {
        private readonly FabricaFalsa _fabrica = new(comando => comando == "sin_inicio" ? new(string.Empty, 0, ComportamientoFalsoEnum.ColgadoSinInicio)
            : comando == "rechazado" ? new(string.Empty, 0, CodigoInicio: NativeSsh.Protocolo.Comando.MarcadorFin.CodigoEvalNoFiable)
            : new($"eco:{comando}\n", 0));
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
        }

        [Fact]
        public async Task MarcaDeInicioQueLlegaTrasElRechazo_ElTextoDiceLaCausaDelRechazo()
        {
            // Arrange
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300),
                EntradaPrueba = (peticion, isDecidida) =>
                {
                    if (isDecidida)
                        peticion.MarcarInicioVisto();
                }
            };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);
            ResultadoComando comando = await herramientas.EjecutarAsync("servidor", "sin_inicio", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(comando.Id).IsComandoEnviado);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EnviarEntradaAsync(comando.Id, "NO_DEBE_LLEGAR", esperarSegundos: 0)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("pero el shell aún no ha confirmado que lo empezó").And.NotContain("ya no es el comando que ocupa el shell");
        }

        // La marca de inicio con un código (el shell no va a ejecutar el comando) queda anotada en la petición, que nunca
        // consta como empezada: el rechazo de ssh_input lo dice en vez de mandar reintentar (MensajeEntradaNoEnviada).
        [Fact]
        public async Task MarcaDeInicioConCodigo_LaPeticionQuedaComoRechazadaPorElShell()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);

            // Act
            ResultadoComando comando = await herramientas.EjecutarAsync("servidor", "rechazado", esperarSegundos: 10).ComoComando();

            // Assert
            Peticion peticion = _gestor.BuscarPeticion(comando.Id);
            _ = peticion.IsFinalizada.Should().BeTrue();
            _ = peticion.IsInicioRechazado.Should().BeTrue();
            _ = peticion.IsInicioVisto.Should().BeFalse();
        }
    }
}
