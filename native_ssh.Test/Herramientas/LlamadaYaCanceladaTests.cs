using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas
{
    // Una llamada que llega ya cancelada (el cliente mandó notifications/cancelled antes de que se compusiera su respuesta) no
    // compone nada ni mueve lo dado (Peticion.SiguienteSinDar): su respuesta no llegará, y la siguiente sin desdeByte empieza
    // donde estaba. Antes, sin espera (esperarSegundos=0) o con el comando ya terminado, la espera no miraba el token: la
    // respuesta se componía, lo dado avanzaba y el SDK la descartaba, y la siguiente empezaba detrás, con un hueco.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class LlamadaYaCanceladaTests : IAsyncLifetime
    {
        private const string Destino = "ana@10.0.0.5";

        // Más de una página (64 KiB): la respuesta de ssh_exec da solo la primera, y queda salida sin dar.
        private const int Tamano = 100_000;

        private readonly OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana" };
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
        }

        private HerramientasSsh Crear()
        {
            FabricaFalsa fabrica = new(comando => comando == "sigue"
                ? new RespuestaFalsa(new string('x', Tamano) + "\n", 0, ComportamientoFalsoEnum.PideEntrada)
                : new RespuestaFalsa(new string('x', Tamano) + "\n", 0));
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, _opciones);
        }

        [Theory]
        [InlineData("terminado", 0)]
        [InlineData("terminado", 5)]
        [InlineData("sigue", 0)]
        public async Task SshOutputYaCancelada_NoComponeNiMueveLoDado(string comando, int esperarSegundos)
        {
            // Arrange: la primera página ya dada y el resto de la salida en el búfer, sin dar.
            HerramientasSsh herramientas = Crear();
            ResultadoComando exec = await herramientas.EjecutarAsync(Destino, comando, esperarSegundos: 0).ComoComando();
            Peticion peticion = _gestor!.BuscarPeticion(exec.Id);
            await EsperasPrueba.EsperarHastaAsync(() => peticion.Salida.Longitud >= Tamano + 1, EsperasPrueba.LimiteShell);
            if (comando == "terminado")
                await EsperasPrueba.EsperarFinAsync(_gestor, exec.Id);
            long dadoAntes = peticion.SiguienteSinDar;
            using CancellationTokenSource cancelada = new();
            await cancelada.CancelAsync();

            // Act
            Func<Task> leer = () => herramientas.LeerSalidaAsync(exec.Id, esperarSegundos: esperarSegundos, cancellationToken: cancelada.Token);

            // Assert
            using (new AssertionScope())
            {
                _ = dadoAntes.Should().BeLessThan(Tamano, "la respuesta de ssh_exec da como mucho una página");
                _ = await leer.Should().ThrowAsync<OperationCanceledException>();
                _ = peticion.SiguienteSinDar.Should().Be(dadoAntes, "una llamada cancelada no da nada");
                ResultadoComando siguiente = await herramientas.LeerSalidaAsync(exec.Id).ComoComando();
                _ = siguiente.DesdeByte.Should().Be(dadoAntes, "la siguiente sin desdeByte empieza donde estaba lo dado, sin hueco");
            }

            if (comando == "sigue")
                _ = await herramientas.CancelarAsync(exec.Id);
        }
    }
}
