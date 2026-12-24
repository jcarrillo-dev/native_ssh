using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Exec
{
    // El script de una herramienta, sus argumentos y sus datos llegan a la petición por separado (Peticion.ScriptHerramienta)
    // y solo desde las herramientas: ningún texto del modelo (el comando de ssh_exec, una ruta) se interpreta como un script
    // de herramienta, lleve lo que lleve. Antes se separaban del texto de cualquier petición por unas marcas
    // ('\u0001ns-herramienta\u0001', '\u0001ns-argumentos\u0001', '\u0001ns-datos\u0001'): un comando con ellas corría por el
    // lanzador, fuera del shell de la sesión y con otro texto en ssh_status, y una ruta con ellas cortaba el script y mandaba
    // el resto al terminal como datos.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class EnvoltorioFueraDeBandaTests : IAsyncLifetime
    {
        private const string MarcaHerramienta = "\u0001ns-herramienta\u0001";
        private const string MarcaArgumentos = "\u0001ns-argumentos\u0001";
        private const string MarcaDatos = "\u0001ns-datos\u0001";
        private readonly FabricaFalsa _fabrica = new(_ => new RespuestaFalsa("hecho\n", 0));
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public EnvoltorioFueraDeBandaTests()
        {
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => _gestor.DisposeAsync().AsTask();

        // El comando de ssh_exec con las marcas se evalúa tal cual en el shell de la sesión, como cualquier otro.
        [Fact]
        public async Task ComandoDeSshExecConLasMarcas_SeEvaluaEnElShellTalCual()
        {
            // Arrange
            string comando = $"{MarcaHerramienta}neval \"$1\"{MarcaArgumentos}'echo OCULTO'{MarcaDatos}";

            // Act
            ResultadoComando resultado = await _herramientas.EjecutarAsync("servidor", comando, 10, 10).ComoComando();

            // Assert
            Peticion peticion = _gestor.BuscarPeticion(resultado.Id);
            _ = peticion.ScriptHerramienta.Should().BeNull();
            _ = peticion.Comando.Should().Be(comando);
            _ = _fabrica.Ultima!.Lanzamientos.Should().BeEmpty("no corre por el lanzador de las herramientas");
            _ = _fabrica.Ultima.Comandos.Should().Contain(comando);
        }

        // Una ruta con las marcas va entera en el script de la validación de ssh_set_cwd (y en los argumentos de una
        // escritura): nada se corta ni va al terminal como datos.
        [Theory]
        [InlineData(MarcaArgumentos)]
        [InlineData(MarcaDatos)]
        public async Task RutaConLasMarcas_ViajaEnteraEnElScript(string marca)
        {
            // Arrange
            string ruta = $"/srv/a{marca}b";

            // Act
            _ = await Record.ExceptionAsync(() => _herramientas.FijarDirectorioAsync("servidor", ruta));
            _ = await Record.ExceptionAsync(() => _herramientas.EscribirArchivoAsync("servidor", ruta, "x\n", overwrite: true));

            // Assert
            LanzamientoFalso[] lanzados = [.. _fabrica.Ultima!.Lanzamientos];
            _ = lanzados.Should().HaveCount(2);
            foreach (LanzamientoFalso lanzado in lanzados)
                _ = lanzado.Comando.Should().Contain(ruta, "la ruta llega entera al proceso de la herramienta");
        }
    }
}
