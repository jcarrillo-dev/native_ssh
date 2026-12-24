using System.Diagnostics.CodeAnalysis;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // El lanzador de una herramienta sale con 79 (ConstructorComando.CodigoEnvioHerramientaIncompleto) sin ejecutar nada si
    // del terminal no le llegaron enteros el script, sus argumentos o sus datos. La escritura, el reemplazo y la colocación lo
    // dicen con un mensaje propio, que no hizo nada, en vez de un «código 79» sin explicar.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class EnvioHerramientaIncompletoTests : IAsyncLifetime
    {
        private readonly FabricaFalsa _fabrica = new(_ => new RespuestaFalsa(string.Empty, ConstructorComando.CodigoEnvioHerramientaIncompleto));
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public EnvioHerramientaIncompletoTests()
        {
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => _gestor.DisposeAsync().AsTask();

        // El código del lanzador no puede ser uno de los que dan los scripts de las herramientas: con el de «la ruta es un
        // directorio» de la lectura de ssh_replace_file_content, ese error se contaba como un envío incompleto.
        [Fact]
        public void CodigoDelLanzador_NoEsNingunoDeLosDeLosScripts()
        {
            // Arrange
            int[] deLosScripts = [.. Enum.GetValues<HerramientasSsh.CodigoErrorLecturaEnum>().Select(c => (int)c), HerramientasSsh.CodigoContenidoNoIntegro, HerramientasSsh.CodigoSinVerificador];

            // Assert
            _ = deLosScripts.Should().NotContain(ConstructorComando.CodigoEnvioHerramientaIncompleto);
        }

        [Theory]
        [InlineData("Directorio", "Error: la ruta es un directorio: /srv/a")]
        [InlineData("NoExiste", "Error: el archivo no existe: /srv/a")]
        public void ErrorDeLaLecturaDeReplace_DiceSuCausa(string codigo, string esperado)
        {
            // Act
            string mensaje = HerramientasSsh.MensajeErrorLecturaReplace((int)Enum.Parse<HerramientasSsh.CodigoErrorLecturaEnum>(codigo), "/srv/a", isSudo: false, 1024);

            // Assert
            _ = mensaje.Should().Be(esperado);
        }

        [Theory]
        [InlineData(false, "No se ha modificado '/srv/a.txt'.")]
        [InlineData(true, "No se ha anexado nada a '/srv/a.txt'.")]
        public async Task Escritura_ConEl82_DiceQueNoLeLlegoEnteroYQueNoHizoNada(bool isAnexar, string nadaHecho)
        {
            // Act
            Exception? error = await Record.ExceptionAsync(() => _herramientas.EscribirArchivoAsync("servidor", "/srv/a.txt", "hola\n", overwrite: !isAnexar, append: isAnexar));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be($"Error: el proceso de native_ssh no recibió entero lo que se le mandó por el terminal (el script, sus argumentos o sus datos), así que no empezó a trabajar y no hizo nada. {nadaHecho} Causa posible: otro proceso que lee del terminal (p. ej. uno lanzado en segundo plano con '&' que lee la entrada) se comió parte del envío, o el servidor se quedó un momento sin archivos o sin procesos libres. Repite la llamada; si vuelve a pasar, usa ssh_reset_shell (abre un shell nuevo y cierra el anterior con lo que dejó).");
        }
    }
}
