using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // El coste de un comando por el shell persistente (p50 de 10-12 ms): ida y vuelta de ssh_exec(':') con el
    // sshd propio, 3 rondas de 100 en el mismo shell tras uno de calentamiento. Solo mide (fuera de la suite: Tiempos): la
    // cifra va a la salida de la prueba.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "Tiempos")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class CosteComandoTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
        private GestorSesiones? _gestor;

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

        [Fact]
        public async Task Comando_CostePorIdaYVuelta()
        {
            // Arrange
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            _ = (await h.EjecutarAsync(destino, ":", 20, 20).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            List<double> tiempos = [];

            // Act
            for (int i = 0; i < 300; i++)
            {
                long inicio = Stopwatch.GetTimestamp();
                ResultadoComando r = await h.EjecutarAsync(destino, ":", 20, 20).ComoComando();
                tiempos.Add(Stopwatch.GetElapsedTime(inicio).TotalMilliseconds);
                _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Aviso);
            }

            // Assert
            tiempos.Sort();
            salida.WriteLine(string.Create(CultureInfo.InvariantCulture, $"COSTE n={tiempos.Count} p50={tiempos[tiempos.Count / 2]:F1} ms p95={tiempos[(int)(tiempos.Count * 0.95)]:F1} p99={tiempos[(int)(tiempos.Count * 0.99)]:F1} min={tiempos[0]:F1} max={tiempos[^1]:F1}"));
            _ = tiempos.Should().HaveCount(300);
        }
    }
}
