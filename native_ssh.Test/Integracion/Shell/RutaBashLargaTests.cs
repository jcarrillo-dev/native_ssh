using System.Diagnostics.CodeAnalysis;
using System.Linq;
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
    // El bash de la sesión en una ruta larga: spack, mise o EasyBuild ponen su directorio delante del PATH en el perfil y el
    // 'exec bash' de la apertura toma ese bash. Las líneas del protocolo llevan la ruta de bash (con su grafía) para lanzar los
    // procesos limpios, y una línea del terminal en modo canónico no pasa de 4095 bytes: con cuatro apariciones, un bash de 9
    // componentes y 108 caracteres hacía que el terminal cortara cada línea principal y que cada comando agotara su plazo sin
    // ejecutarse, con un «se envió Ctrl+C» falso. Ahora cabe; y uno que no cabe impide abrir el shell con
    // un error que lo dice, en vez de abrirlo y agotar cada plazo. Con sshd propio (bash y terminal reales).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class RutaBashLargaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_bashlargo_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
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
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        // Una copia del bash del sistema en '<_directorio>/<componentes de 'largo' caracteres…>/bin/bash' (con la cuenta de
        // los componentes de _directorio, la ruta tiene 'componentes' en total) y un perfil que pone su directorio delante del
        // PATH. Devuelve la ruta.
        private string BashEn(int componentes, int largo)
        {
            int propios = _directorio.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;
            string directorio = _directorio;
            for (int i = propios; i < componentes - 2; i++)
                directorio = Path.Combine(directorio, $"{(char)('a' + (i % 26))}{new string('x', largo - 1)}");
            directorio = Directory.CreateDirectory(Path.Combine(directorio, "bin")).FullName;
            string bash = Path.Combine(directorio, "bash");
            File.Copy("/usr/bin/bash", bash);
            ArchivoEjecutable.Reinstalar(bash, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            _sshd = new SshdPropio(string.Empty);
            File.WriteAllText(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"), $"export PATH='{directorio}':$PATH\n");
            return bash;
        }

        private HerramientasSsh Herramientas()
        {
            OpcionesNativeSsh opciones = _sshd!.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones) { TimeoutForzado = TimeSpan.FromSeconds(20) };
        }

        // Una ruta como las de spack (9 componentes, 108 caracteres), una como las de mise (10
        // componentes cortos) y una de 240 caracteres en pocos componentes. El shell abre con ese bash y los comandos, una
        // escritura y ssh_set_cwd van, todos (la grafía es aleatoria: cerca del límite fallaba uno de cada nueve).
        [Theory]
        [InlineData(9, 12)]
        [InlineData(10, 6)]
        [InlineData(6, 170)]
        public async Task BashEnRutaLarga_LosComandosCorren(int componentes, int largo)
        {
            // Arrange
            string bash = BashEn(componentes, largo);
            HerramientasSsh h = Herramientas();
            string destino = _sshd!.Sshd.Destino.Clave;
            string trabajo = Directory.CreateDirectory(Path.Combine(_directorio, "trabajo")).FullName;
            salida.WriteLine($"bash: {bash} ({bash.Length} caracteres)");

            // Act
            List<ResultadoComando> comandos = [];
            for (int i = 0; i < 12; i++)
                comandos.Add(await h.EjecutarAsync(destino, $"echo UNO_{i} \"$BASH\"", 10, 10).ComoComando());
            ResultadoEscritura escritura = await h.EscribirArchivoAsync(destino, Path.Combine(trabajo, "nuevo.txt"), "contenido\n");
            ResultadoDirectorioTrabajo cwd = await h.FijarDirectorioAsync(destino, trabajo);
            ResultadoComando relativo = await h.EjecutarAsync(destino, "cat nuevo.txt", 10, 10).ComoComando();

            // Assert
            _ = comandos.Should().AllSatisfy(c => c.Estado.Should().Be(EstadoPeticionEnum.Completado, c.Aviso));
            _ = comandos.Select(c => c.Salida).Should().Equal(Enumerable.Range(0, 12).Select(i => $"UNO_{i} {bash}\n"));
            _ = escritura.Mensaje.Should().Contain("correctamente");
            _ = File.ReadAllText(Path.Combine(trabajo, "nuevo.txt")).Should().Be("contenido\n");
            _ = cwd.Directorio.Should().Be(trabajo);
            _ = relativo.Salida.Should().Be("contenido\n");
        }

        // Un bash en una ruta con la que alguna línea del protocolo no cabe en 4095 bytes (40 componentes): el shell no abre y
        // el error dice por qué, con la ruta y el límite y cómo seguir; no se envía ningún comando (antes la apertura se
        // colgaba hasta su plazo: la línea de la red, que lleva dos veces la ruta, ya no cabía).
        [Fact]
        public async Task BashEnRutaQueNoCabe_ElShellNoAbreYLoDice()
        {
            // Arrange
            string bash = BashEn(40, 8);
            HerramientasSsh h = Herramientas();
            string testigo = Path.Combine(_directorio, "ejecutado");

            // Act
            ResultadoComando r = await h.EjecutarAsync(_sshd!.Sshd.Destino.Clave, $"touch '{testigo}'", 20, 20).ComoComando();

            // Assert
            salida.WriteLine($"{r.Estado}: {r.Aviso}");
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = r.Aviso.Should().Contain("no se ha abierto").And.Contain(bash[..80]).And.Contain("40 componentes").And.Contain("4095").And.Contain("sinPerfil=true");
            _ = File.Exists(testigo).Should().BeFalse();
        }
    }
}
