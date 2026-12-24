using System.Diagnostics.CodeAnalysis;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // Los errores de las herramientas por el shell dicen lo que pasó:
    // - la salida del script en un error va acotada (con 'set -x' en el shell lleva decenas de KB de traza del protocolo) y
    //   sin perder su línea de error, aunque quede en medio de la traza;
    // - el código del lanzador (79: no le llegó entero el envío) se traduce también en ssh_set_cwd;
    // - un plazo vencido es TiempoAgotado, no Cancelado (nadie canceló).
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class ErroresDeHerramientaTests : IAsyncLifetime
    {
        private const string LineaError = "Error: la ruta no existe: /srv/no";
        private static readonly string Traza = string.Concat(Enumerable.Repeat("+ printf '%s_%s_%d__\\n' __NSX 0123456789abcdef0123456789abcdef 0\n", 200));
        private RespuestaFalsa _validacion = new(string.Empty, 1);
        private readonly GestorSesiones _gestor;
        private readonly OpcionesNativeSsh _opciones;
        private readonly HerramientasSsh _herramientas;

        public ErroresDeHerramientaTests()
        {
            FabricaFalsa fabrica = new(comando => comando.Contains("command pwd -P", StringComparison.Ordinal) ? _validacion
                : comando == "colgado" ? new RespuestaFalsa("empezando\n", 0, ComportamientoFalsoEnum.Colgado)
                : new RespuestaFalsa("ok\n", 0));
            _opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, _opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => _gestor.DisposeAsync().AsTask();

        // Un rechazo limpio de una escritura (el script dio su error y salió), con la traza de 'set -x' delante y detrás.
        [Fact]
        public void MensajeError_SalidaLarga_AcotadaYConSuLineaDeError()
        {
            // Arrange
            string salida = $"{Traza}{LineaError}\n{Traza}";
            InformeEscritura informe = InformeEscritura.Leer(salida, Guid.NewGuid().ToString("N"));

            // Act
            string mensaje = informe.MensajeError("Fallo al escribir en /srv/no (código 1).", "/srv/no", 1, "0123");

            // Assert
            _ = salida.Length.Should().BeGreaterThan(20000);
            _ = mensaje.Length.Should().BeLessThan(2600);
            _ = mensaje.Should().Contain(LineaError);
        }

        [Fact]
        public async Task SetCwd_ValidacionConSalidaLarga_ErrorAcotadoYConSuLineaDeError()
        {
            // Arrange
            _validacion = new RespuestaFalsa($"{Traza}{LineaError}\n{Traza}", 1);

            // Act
            Exception? error = await Record.ExceptionAsync(() => _herramientas.FijarDirectorioAsync("servidor", "/srv/no"));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(LineaError);
            _ = error!.Message.Length.Should().BeLessThan(3000);
        }

        [Fact]
        public async Task SetCwd_LanzadorSaleCon79_DiceQueNoLeLlegoEnteroYQueNoCambioNada()
        {
            // Arrange
            _validacion = new RespuestaFalsa(string.Empty, ConstructorComando.CodigoEnvioHerramientaIncompleto);

            // Act
            Exception? error = await Record.ExceptionAsync(() => _herramientas.FijarDirectorioAsync("servidor", "/srv/app"));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("no recibió entero").And.Contain("ssh_reset_shell").And.NotContain("código 79");
        }

        // Encolada detrás de un comando que no termina: el plazo de la herramienta vence antes de que empiece.
        [Fact]
        public async Task Escritura_PlazoVencidoEnLaCola_EsTiempoAgotadoNoCancelado()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(colgado.Id).Salida.Longitud > 0);
            HerramientasSsh rapida = new(_gestor, _opciones) { TimeoutForzado = TimeSpan.FromSeconds(1) };

            // Act
            Exception? error = await Record.ExceptionAsync(() => rapida.EscribirArchivoAsync("servidor", "/srv/app/nuevo.txt", "hola\n"));

            // Assert
            Peticion peticion = _gestor.ListarPeticiones().Single(p => p.Herramienta == "ssh_write_file");
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = peticion.Aviso.Should().StartWith("Tiempo agotado");
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("estado: TiempoAgotado").And.NotContain("Cancelad").And.Contain("no se ha modificado");
            _ = await _herramientas.CancelarAsync(colgado.Id).ComoComando();
        }

        // Lo mismo con una petición de ssh_set_cwd (EjecutarHerramientaAsync).
        [Fact]
        public async Task SetCwd_PlazoVencidoEnLaCola_EsTiempoAgotadoNoCancelado()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(colgado.Id).Salida.Longitud > 0);
            HerramientasSsh rapida = new(_gestor, _opciones) { TimeoutForzado = TimeSpan.FromSeconds(1) };

            // Act
            _ = await Record.ExceptionAsync(() => rapida.FijarDirectorioAsync("servidor", "/srv/app"));

            // Assert
            Peticion peticion = _gestor.ListarPeticiones().Single(p => p.Herramienta == "ssh_set_cwd");
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = peticion.Aviso.Should().StartWith("Tiempo agotado");
            _ = await _herramientas.CancelarAsync(colgado.Id).ComoComando();
        }
    }
}
