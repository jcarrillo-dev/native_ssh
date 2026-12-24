using System.Diagnostics.CodeAnalysis;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Exec
{
    // El estado, el aviso y el código de una respuesta salen del mismo instante: si la petición termina entre que se lee su estado y se
    // compone la respuesta, la respuesta no dice a la vez «Ejecutando» y el aviso del final («Cancelado: …»). El gancho de las
    // pruebas termina la petición justo después de leer el estado, que es la carrera que se vio en ssh_cancel (1 de 16).
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed class EstadoYAvisoCoherentesTests : IAsyncLifetime
    {
        private const string AvisoFinal = "Cancelado: aviso del final de la prueba.";
        private readonly FabricaFalsa _fabrica = new(_ => new RespuestaFalsa("empezando\n", 0, ComportamientoFalsoEnum.Colgado));
        private GestorSesiones? _gestor;
        private volatile bool _isArmado;
        private int _terminadas;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
        }

        private HerramientasSsh Herramientas()
        {
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300),
                // Una sola vez: la petición termina entre la lectura del estado y la del aviso.
                EstadoLeidoPrueba = peticion =>
                {
                    if (_isArmado && !peticion.IsFinalizada && Interlocked.Exchange(ref _terminadas, 1) == 0)
                        _ = peticion.TryFinalizar(EstadoPeticionEnum.Cancelado, 130, AvisoFinal);
                }
            };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        [Fact]
        public async Task TerminaAlLeerElEstado_LaRespuestaNoMezclaEstadoYAviso()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            ResultadoComando lanzado = await herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, lanzado.Id);
            _isArmado = true;

            // Act
            ResultadoComando leido = await herramientas.LeerSalidaAsync(lanzado.Id).ComoComando();

            // Assert
            if (leido.Estado == EstadoPeticionEnum.Ejecutando)
            {
                _ = (leido.Aviso ?? string.Empty).Should().NotContain("Cancelado:", "con el estado de antes de terminar no va el aviso del final");
                _ = leido.CodigoSalida.Should().BeNull("con el estado de antes de terminar no va el código del final");
            }
            else
                _ = leido.Aviso.Should().Contain(AvisoFinal);
        }

        // Lo mismo en la respuesta de ssh_input a una petición interna (la escritura de ssh_write_file, colgada): la entrada se
        // envía y la respuesta dice el estado leído sin la salida (MensajePeticionInterna). La petición sigue en ejecución al
        // leerlo (el comando no lee la entrada y no termina), así que el gancho la termina justo después: la respuesta tiene que
        // decir el estado de antes sin el aviso del final.
        [Fact]
        public async Task EntradaAUnaPeticionInterna_TerminaAlLeerElEstado_LaRespuestaNoMezclaEstadoYAviso()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            Task<ResultadoEscritura> escritura = herramientas.EscribirArchivoAsync("servidor", "/home/ana/colgada.txt", "hola");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarPeticiones().Any(p => p.IsHerramienta));
            string id = herramientas.Estado().Peticiones.First(p => p.Comando.StartsWith("[ssh_write_file]", StringComparison.Ordinal)).Id;
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, id);
            _isArmado = true;

            // Act
            CallToolResult respuesta = await herramientas.EnviarEntradaAsync(id, "x", esperarSegundos: 0);
            string texto = string.Concat(respuesta.Content.OfType<TextContentBlock>().Select(b => b.Text));
            Exception? errorEscritura = await Record.ExceptionAsync(() => escritura);

            // Assert: el gancho llegó a terminarla (si no, la prueba no habría forzado nada) y la respuesta es de un solo instante.
            _ = Volatile.Read(ref _terminadas).Should().Be(1, "el gancho de la respuesta de ssh_input terminó la petición tras leer su estado");
            _ = texto.Should().Contain("interna de ssh_write_file").And.Contain("(estado: Ejecutando)");
            _ = texto.Should().NotContain(AvisoFinal, "con el estado de antes de terminar no va el aviso del final");
            _ = errorEscritura.Should().NotBeNull("la escritura terminó cancelada por el gancho");
        }

        // Lo mismo en la respuesta de ssh_cancel a una petición interna (la escritura de ssh_write_file): el Ctrl+C no llega a
        // escribirse (el canal retiene la escritura), así que la petición sigue en ejecución cuando ssh_cancel deja de esperar y
        // lee su estado, y el gancho la termina justo después: la respuesta dice el estado de antes sin el aviso del final.
        [Fact]
        public async Task CancelarUnaPeticionInterna_TerminaAlLeerElEstado_LaRespuestaNoMezclaEstadoYAviso()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            Task<ResultadoEscritura> escritura = herramientas.EscribirArchivoAsync("servidor", "/home/ana/colgada.txt", "hola");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarPeticiones().Any(p => p.IsHerramienta));
            string id = herramientas.Estado().Peticiones.First(p => p.Comando.StartsWith("[ssh_write_file]", StringComparison.Ordinal)).Id;
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, id);
            CanalFalso canal = _fabrica.Ultima!.CanalActual!;
            using ManualResetEventSlim retencion = new(false);
            canal.RetenerEscrituras(retencion);
            _isArmado = true;
            string texto;
            try
            {
                // Act
                CallToolResult respuesta = await herramientas.CancelarAsync(id);
                texto = string.Concat(respuesta.Content.OfType<TextContentBlock>().Select(b => b.Text));
            }
            finally
            {
                retencion.Set();
            }

            Exception? errorEscritura = await Record.ExceptionAsync(() => escritura);

            // Assert: el gancho llegó a terminarla y la respuesta es de un solo instante.
            _ = Volatile.Read(ref _terminadas).Should().Be(1, "el gancho de la respuesta de ssh_cancel terminó la petición tras leer su estado");
            _ = texto.Should().Contain("interna de ssh_write_file").And.Contain("(estado: Ejecutando)");
            _ = texto.Should().NotContain(AvisoFinal, "con el estado de antes de terminar no va el aviso del final");
            _ = errorEscritura.Should().NotBeNull("la escritura terminó cancelada por el gancho");
        }
    }
}
