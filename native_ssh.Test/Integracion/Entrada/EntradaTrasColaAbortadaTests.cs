using System.Diagnostics.CodeAnalysis;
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

namespace NativeSsh.Test.Integracion.Entrada
{
    // Una variable de la cola del protocolo de antes que un comando deja de solo lectura ('readonly __ns_f=1'): antes la línea
    // se abortaba al asignarla y lo tecleado después llegaba al prompt del shell como orden; después, la limpieza cerraba el
    // shell. Las líneas ya no usan variables del shell de la sesión (la cola es un proceso limpio): el comando termina como
    // siempre, lo tecleado al siguiente no se ejecuta como orden y el shell sigue. Con el sshd local (bash real, terminal real).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class EntradaTrasColaAbortadaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly string _testigos = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cola_abortada_{Guid.NewGuid():N}")).FullName;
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
                Directory.Delete(_testigos, recursive: true);
            }
        }

        private HerramientasSsh Herramientas()
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        [Theory]
        [InlineData("__ns_f")]
        [InlineData("__ns_c")]
        public async Task VariableDeLaColaDeSoloLectura_ElComandoTerminaYLoTecleadoNoSeEjecuta(string variable)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            string testigo = Path.Combine(_testigos, "testigo");
            _ = (await h.EjecutarAsync(destino, "true", 60, 60).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando previo = await h.EjecutarAsync(destino, $"readonly {variable}=1; true", 5, 30).ComoComando();
            ResultadoComando largo = await h.EjecutarAsync(destino, "sleep 2; echo DOS", 30, 0).ComoComando();
            // ssh_input se rechaza mientras el comando sigue encolado o el shell aún no lo ha empezado (su marca de inicio).
            await EsperasPrueba.EsperarHastaAsync(() => _gestor!.BuscarPeticion(largo.Id).IsInicioVisto || _gestor.BuscarPeticion(largo.Id).IsFinalizada, TimeSpan.FromSeconds(30));
            ResultadoComando entrada = await h.EnviarEntradaAsync(largo.Id, $"command touch {testigo}", true).ComoComando();
            ResultadoComando dos = await h.LeerSalidaAsync(largo.Id, 0, 20).ComoComando();
            ResultadoComando tres = await h.EjecutarAsync(destino, "echo TRES", 30, 30).ComoComando();

            // Assert
            salida.WriteLine($"previo: {previo.Estado} {previo.Aviso}\nentrada: {entrada.Estado} {entrada.Aviso}\ndos: {dos.Estado} {dos.Salida}\ntres: {tres.Estado} {tres.Salida} {tres.Aviso}");
            _ = (previo.Estado, previo.CodigoSalida).Should().Be((EstadoPeticionEnum.Completado, 0), previo.Aviso);
            _ = File.Exists(testigo).Should().BeFalse("lo tecleado que ningún comando lee no se ejecuta como orden");
            _ = dos.Salida.Should().Be("DOS\n");
            _ = tres.Estado.Should().Be(EstadoPeticionEnum.Completado, tres.Aviso);
        }
    }
}
