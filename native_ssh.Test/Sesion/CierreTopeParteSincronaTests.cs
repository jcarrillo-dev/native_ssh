using System.Linq;
using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion
{
    // El tope del cierre de native_ssh (TopeCierreProceso) cubre también la parte síncrona del cierre de cada sesión
    // (SesionShell.CerrarAsync, hasta su primera espera que ceda): vencido el tope, la sesión se sella y libera y el cierre
    // termina aunque esa parte siga retenida. Antes el tope se aplicaba a la tarea que devolvía el cierre de la sesión, y esa
    // tarea no existía hasta que la parte síncrona volvía: si se bloqueaba (con el bucle de la sesión ya terminado, todo el
    // cierre, hasta el Dispose de la conexión, corre en síncrono), el cierre de native_ssh la esperaba sin tope (en la suite,
    // FalloDelCierreTests 7-8 de 30 en un filtro de 4). Aquí esa parte se retiene con un gancho (lo que se ejecuta al cancelarse
    // el token de cierre de la sesión, dentro de ella) hasta que la prueba lo suelta, y el reloj es el falso: sin esperas por
    // tiempo.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class CierreTopeParteSincronaTests : IAsyncLifetime
    {
        private readonly OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana", MaxConexionesPorVentana = 16 };
        private readonly FabricaFalsa _fabrica = new(comando => new RespuestaFalsa($"eco:{comando}\n", 0));
        private readonly RelojManual _reloj = new();
        private readonly ManualResetEventSlim _soltar = new(false);
        private readonly ManualResetEventSlim _retenida = new(false);
        private CancellationTokenRegistration _gancho;
        private GestorSesiones _gestor = null!;

        public Task InitializeAsync()
        {
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, _reloj, NullLoggerFactory.Instance);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            _soltar.Set();
            try
            {
                await _gestor.DisposeAsync();
            }
            finally
            {
                _gancho.Dispose();
                _soltar.Dispose();
                _retenida.Dispose();
            }
        }

        // Una sesión conectada (con un comando) cuya parte síncrona del cierre se retiene hasta que la prueba la suelta.
        private async Task<SesionShell> AbrirRetenidaAsync(string destino)
        {
            ResultadoComando comando = await new HerramientasSsh(_gestor, _opciones).EjecutarAsync(destino, "a", esperarSegundos: 10).ComoComando();
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado, comando.Salida);
            SesionShell sesion = _gestor.ListarSesiones().Single(s => s.Destino.Clave == $"{destino}:22");
            _gancho = sesion.TokenCierre.Register(() =>
            {
                _retenida.Set();
                _ = _soltar.Wait(EsperasPrueba.LimiteShell * 2);
            });
            return sesion;
        }

        [Fact]
        public async Task CierreDelProceso_ConLaParteSincronaDeUnCierreRetenida_ElTopeLaSellaYLiberaYElCierreTermina()
        {
            // Arrange
            SesionShell retenida = await AbrirRetenidaAsync("ana@uno");
            ResultadoComando deLaOtra = await new HerramientasSsh(_gestor, _opciones).EjecutarAsync("ana@dos", "b", esperarSegundos: 10).ComoComando();
            _ = deLaOtra.Estado.Should().Be(EstadoPeticionEnum.Completado, deLaOtra.Salida);
            SesionShell otra = _gestor.ListarSesiones().Single(s => s.Destino.Clave == "ana@dos:22");

            // Act: en otra tarea, porque sin el arreglo el gancho retiene a quien llama.
            Task cierre = Task.Run(() => _gestor.DisposeAsync().AsTask());
            _ = _retenida.Wait(EsperasPrueba.LimiteShell).Should().BeTrue("precondición: el cierre de la sesión llega a su parte retenida");
            _reloj.Avanzar(GestorSesiones.TopeCierreProceso);
            bool isTerminado = await CumpleAsync(() => cierre.IsCompleted);
            bool isLiberada = retenida.Secretos.IsLiberado;
            bool isRetenidaAun = !_soltar.IsSet;
            _soltar.Set();

            // Assert
            using AssertionScope condiciones = new();
            _ = isTerminado.Should().BeTrue("vencido su tope, el cierre de native_ssh termina aunque la parte síncrona del cierre de una sesión siga retenida");
            _ = isLiberada.Should().BeTrue("vencido el tope, la sesión retenida queda sellada y con sus secretos a cero");
            _ = isRetenidaAun.Should().BeTrue("precondición: la parte síncrona seguía retenida al comprobarlo");
            _ = otra.Secretos.IsLiberado.Should().BeTrue("la otra sesión se cierra sin esperar a la retenida");
        }

        // Si la condición se cumple antes del límite de las pruebas del shell (sin lanzar si no: la prueba lo dice con su motivo).
        private static async Task<bool> CumpleAsync(Func<bool> condicion)
        {
            try
            {
                await EsperasPrueba.EsperarHastaAsync(condicion, EsperasPrueba.LimiteShell);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }
}
