using System.Diagnostics.CodeAnalysis;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // Los argumentos (la ruta y las huellas) y los datos (el contenido en base64) del script de una herramienta
    // (Peticion.ScriptHerramienta) se ponen a cero en cuanto se escriben al terminal, y también si la petición termina sin
    // enviarse (cancelada en la cola, rechazada…): el registro conserva hasta 64 peticiones terminadas (ssh_status), y con
    // ellas lo que no se borrara.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class ScriptHerramientaBorradoTests : IAsyncLifetime
    {
        private const string Contenido = "CLAVE_SECRETA=valor-de-prueba\n";
        private readonly SemaphoreSlim _enElShell = new(0);
        private readonly SemaphoreSlim _soltar = new(0);
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public ScriptHerramientaBorradoTests()
        {
            // El shell falso se detiene en el script de la escritura y en 'bloquear' hasta que la prueba lo suelta.
            FabricaFalsa fabrica = new(comando =>
            {
                if (comando.Contains("verificar_contenido", StringComparison.Ordinal) || comando == "bloquear")
                {
                    _ = _enElShell.Release();
                    _ = _soltar.Wait(TimeSpan.FromSeconds(20));
                }

                return new RespuestaFalsa(string.Empty, 0);
            });
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            _ = _soltar.Release(4);
            await _gestor.DisposeAsync();
            _enElShell.Dispose();
            _soltar.Dispose();
        }

        private Peticion PeticionEscritura() => _gestor.ListarPeticiones().Single(p => p.Herramienta == "ssh_write_file" && p.ScriptHerramienta is not null);

        // Enviada: mientras el script corre (el shell aún no ha respondido) sus bytes ya están a cero.
        [Fact]
        public async Task EscrituraEnviada_ArgumentosYDatosACeroMientrasCorre()
        {
            // Arrange
            Task escritura = _herramientas.EscribirArchivoAsync("servidor", "/srv/app/.env", Contenido, overwrite: true);

            // Act
            _ = await _enElShell.WaitAsync(TimeSpan.FromSeconds(20));
            Peticion peticion = PeticionEscritura();
            EstadoPeticionEnum estado = peticion.Estado;
            byte[] argumentos = [.. peticion.ScriptHerramienta!.Argumentos];
            byte[] datos = [.. peticion.ScriptHerramienta.Datos];
            _ = _soltar.Release();
            _ = await Record.ExceptionAsync(() => escritura);

            // Assert
            _ = estado.Should().Be(EstadoPeticionEnum.Ejecutando);
            _ = argumentos.Should().NotBeEmpty().And.OnlyContain(b => b == 0);
            _ = datos.Should().NotBeEmpty().And.OnlyContain(b => b == 0);
        }

        // Sin enviarse: cancelada mientras esperaba en la cola detrás de otro comando.
        [Fact]
        public async Task EscrituraCanceladaEnLaCola_ArgumentosYDatosACero()
        {
            // Arrange
            Task<ModelContextProtocol.Protocol.CallToolResult> bloqueo = _herramientas.EjecutarAsync("servidor", "bloquear", 1, 30);
            _ = await _enElShell.WaitAsync(TimeSpan.FromSeconds(20));
            Task escritura = _herramientas.EscribirArchivoAsync("servidor", "/srv/app/.env", Contenido, overwrite: true);
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.Herramienta == "ssh_write_file" && p.ScriptHerramienta is not null));
            Peticion peticion = PeticionEscritura();

            // Act
            _ = peticion.SolicitarCancelacion();
            _ = await Record.ExceptionAsync(() => escritura);
            _ = _soltar.Release();
            _ = await bloqueo;

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = peticion.IsEnvioIniciado.Should().BeFalse();
            _ = peticion.ScriptHerramienta!.Argumentos.Should().NotBeEmpty().And.OnlyContain(b => b == 0);
            _ = peticion.ScriptHerramienta.Datos.Should().NotBeEmpty().And.OnlyContain(b => b == 0);
        }
    }
}
