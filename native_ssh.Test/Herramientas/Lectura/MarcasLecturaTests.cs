using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Lectura
{
    // Las cuatro lecturas (ssh_read_file, ssh_search, ssh_find, ssh_list_dir) exigen la marca con nonce que su script escribe
    // siempre que se ejecuta: sin ella no responden «vacío» ni «no se encontraron», sino un error. Con ella, la respuesta es
    // la de siempre (la marca no llega al cliente) y lo que el perfil escribiera en stdout antes del script no se toma por
    // el contenido. El falso ya pone la marca de inicio del programa del canal exec: aquí falla solo la de la lectura.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed class MarcasLecturaTests : IAsyncLifetime
    {
        public enum LecturaEnum
        {
            Archivo,
            Busqueda,
            Nombre,
            Directorios
        }

        private const string MensajeSinMarca = "no trae la marca de su resultado";

        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;
        private bool _isConMarca = true;
        private string _ruido = string.Empty;
        private RespuestaFalsa? _error;

        public MarcasLecturaTests()
        {
            FabricaFalsa fabrica = new(Guion);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
            _gestor = new GestorSesiones(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => _gestor.DisposeAsync().AsTask();

        // Lo que respondería cada script: '[Líneas…]' y el contenido; la línea del motor y una coincidencia; un nombre.
        // Sin _isConMarca, la respuesta va sin la marca de la lectura (IsSinMarcaLectura); con ella la pone el falso, salvo en
        // la lectura con ruido, que la lleva detrás del ruido.
        private RespuestaFalsa Guion(string comando) =>
            _error is { } error ? error
            : comando.Contains("explorar_montajes", StringComparison.Ordinal) ? new("a.txt\0", IsSinMarcaLectura: !_isConMarca)
            : comando.Contains("find -L . -maxdepth", StringComparison.Ordinal) ? new("sub\0", IsSinMarcaLectura: !_isConMarca)
            : comando.Contains("__NS_MOTOR", StringComparison.Ordinal) ? (_isConMarca ? new(_ruido + "__NS_MOTOR:grep -E\nf.txt\u00001:hola\n") : new(_ruido, 1, IsSinMarcaLectura: true))
            : comando.Contains("wc -l", StringComparison.Ordinal) ? new(_ruido + (_isConMarca ? MarcasLecturaFalsas.Lectura(comando) : string.Empty) + "[Líneas 1-1 de 1]\nhola\n", IsSinMarcaLectura: true)
            : new(string.Empty);

        private Task<string> LeerAsync(LecturaEnum lectura) => lectura switch
        {
            LecturaEnum.Archivo => _herramientas.LeerArchivoAsync("servidor", "/etc/f.txt"),
            LecturaEnum.Busqueda => _herramientas.BuscarAsync("servidor", "hola", "/etc"),
            LecturaEnum.Nombre => _herramientas.BuscarPorNombreAsync("servidor", "*.txt", "/etc"),
            LecturaEnum.Directorios => _herramientas.ListarDirectoriosAsync("servidor", "/etc"),
            _ => throw new ArgumentOutOfRangeException(nameof(lectura), lectura, null)
        };

        [Theory]
        [InlineData(LecturaEnum.Archivo)]
        [InlineData(LecturaEnum.Busqueda)]
        [InlineData(LecturaEnum.Nombre)]
        [InlineData(LecturaEnum.Directorios)]
        public async Task SinLaMarcaDeLaLectura_ErrorYNuncaVacio(LecturaEnum lectura)
        {
            // Arrange
            _isConMarca = false;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => LeerAsync(lectura)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain(MensajeSinMarca).And.NotContain("hola").And.NotContain("a.txt");
        }

        [Theory]
        [InlineData(LecturaEnum.Archivo, "[Líneas 1-1 de 1]\nhola\n")]
        [InlineData(LecturaEnum.Busqueda, "f.txt:1:hola\n\n[motor: grep -E]")]
        [InlineData(LecturaEnum.Nombre, "a.txt")]
        [InlineData(LecturaEnum.Directorios, "sub")]
        public async Task ConLaMarca_LaRespuestaDeSiempreSinLaMarca(LecturaEnum lectura, string esperada)
        {
            // Act
            string respuesta = await LeerAsync(lectura);

            // Assert
            _ = respuesta.Should().Be(esperada);
        }

        // Lo que el perfil escribió en stdout antes del script (un 'echo' en ~/.bashrc, que la familia Red Hat lee en todo
        // comando de sshd) no es el contenido del archivo ni una coincidencia.
        [Theory]
        [InlineData(LecturaEnum.Archivo, "[Líneas 1-1 de 1]\nhola\n")]
        [InlineData(LecturaEnum.Busqueda, "f.txt:1:hola\n\n[motor: grep -E]")]
        public async Task RuidoDelPerfilAntesDeLaMarca_NoSeDevuelve(LecturaEnum lectura, string esperada)
        {
            // Arrange
            _ruido = "Bienvenido al servidor\n";

            // Act
            string respuesta = await LeerAsync(lectura);

            // Assert
            _ = respuesta.Should().Be(esperada);
        }

        // Un error del propio script (código distinto de 0 con su mensaje en stderr, antes de llegar a la marca) sigue siendo
        // ese error, no el de la marca.
        [Theory]
        [InlineData(LecturaEnum.Busqueda)]
        [InlineData(LecturaEnum.Nombre)]
        [InlineData(LecturaEnum.Directorios)]
        public async Task ErrorDelScriptSinMarca_ElErrorDelScript(LecturaEnum lectura)
        {
            // Arrange
            _error = new("Error: la ruta no existe: /etc\n", 1, IsSinMarcaLectura: true);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => LeerAsync(lectura)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("la ruta no existe").And.NotContain(MensajeSinMarca);
        }
    }
}
