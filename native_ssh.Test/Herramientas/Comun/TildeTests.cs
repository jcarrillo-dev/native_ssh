using System.Diagnostics.CodeAnalysis;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Herramientas.Comun
{
    // Punto 1 de la v2.5: '~' y '~/…' en 'ruta' son el directorio de la cuenta (el de partida de la conexión), medido en el
    // servidor (una vez por conexión) y
    // expandido antes que nada más: el script, la espera de ssh_set_cwd y los mensajes ven la ruta expandida. '~usuario' y
    // una '~' dentro de un nombre no se tocan. En una prueba de aceptación, un modelo pasó '~/app' y '~' y recibió 5 errores.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed class TildeTests : IAsyncLifetime
    {
        private const string Home = "/home/ana";
        private readonly FabricaFalsa _fabrica;
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;
        // Vacía: el falso responde a la medida del directorio de la cuenta con su HomeShell (FabricaFalsa.BloqueHome).
        private RespuestaFalsa _respuestaHome = new(string.Empty, 0);

        public TildeTests()
        {
            _fabrica = new(Guion);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => _gestor.DisposeAsync().AsTask();

        private RespuestaFalsa Guion(string comando) =>
            FabricaFalsa.IdBloqueHome(comando) is not null ? _respuestaHome
            : MetadatosFalsos.IsScript(comando) ? MetadatosFalsos.Responder(comando, _ => ("NO_EXISTE\n", 0))
            : comando.Contains("| tail -n +", StringComparison.Ordinal) ? new("[Líneas 1-1 de 1]\nx\n", 0)
            : new(string.Empty, 0);

        private string[] Scripts() => [.. _fabrica.Ultima!.Comandos];

        // El falso no imita los scripts de búsqueda, escritura ni validación: solo interesa qué script se envió.
        private static async Task IntentarAsync(Func<Task> accion)
        {
            try
            {
                await accion();
            }
            catch (NativeSshException ex)
            {
                // Flujo normal de la prueba: el falso no imita el resto del script, así que la herramienta puede fallar después de
                // enviarlo; lo que se comprueba es qué se envió.
                DepuracionInterna.Escribir($"la herramienta falló tras enviar el script (esperado con el falso): {ex.Message}");
            }
        }

        private int LecturasDeHome() => Scripts().Count(c => FabricaFalsa.IdBloqueHome(c) is not null);

        [Theory]
        [InlineData("~", "/home/ana")]
        [InlineData("~/", "/home/ana/")]
        [InlineData("~/app/x.txt", "/home/ana/app/x.txt")]
        public void ExpandirTilde_HomeYLoQueSigue(string ruta, string esperada) =>
            _ = HerramientasSsh.ExpandirTilde(ruta, Home).Should().Be(esperada);

        [Fact]
        public void ExpandirTilde_HomeRaizSinBarraDoble() =>
            _ = HerramientasSsh.ExpandirTilde("~/x", "/").Should().Be("/x");

        [Theory]
        [InlineData("~otro/x")]
        [InlineData("a~b")]
        [InlineData("dir/~")]
        [InlineData("./~")]
        [InlineData("~~")]
        [InlineData("/tmp/~/x")]
        [InlineData("")]
        public void IsConTilde_SoloLaTildeInicialSola(string ruta) =>
            _ = HerramientasSsh.IsConTilde(ruta).Should().BeFalse();

        [Fact]
        public async Task ReadFile_ConTilde_LeeLaRutaExpandidaYLeeElHomeUnaSolaVez()
        {
            // Act
            _ = await _herramientas.LeerArchivoAsync("servidor", "~/app/x.txt");
            _ = await _herramientas.LeerArchivoAsync("servidor", "~/app/y.txt");

            // Assert
            _ = Scripts().Should().Contain(c => c.Contains("'/home/ana/app/x.txt'", StringComparison.Ordinal)).And.Contain(c => c.Contains("'/home/ana/app/y.txt'", StringComparison.Ordinal));
            _ = Scripts().Should().NotContain(c => c.Contains("'~/app", StringComparison.Ordinal));
            _ = LecturasDeHome().Should().Be(1, "el $HOME se guarda en la sesión");
        }

        [Fact]
        public async Task SinTilde_NoLeeElHome()
        {
            // Act
            _ = await _herramientas.LeerArchivoAsync("servidor", "~otro/x.txt");
            _ = await _herramientas.LeerArchivoAsync("servidor", "a~b");

            // Assert: son rutas relativas: el directorio de partida se mide una vez, como para cualquier relativa; la '~' de en
            // medio no se expande.
            _ = LecturasDeHome().Should().Be(1);
            _ = Scripts().Should().Contain(c => c.Contains("'~otro/x.txt'", StringComparison.Ordinal)).And.Contain(c => c.Contains("'a~b'", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Stat_ElMensajeLlevaLaRutaExpandida()
        {
            // Act
            ResultadoMetadatos r = await _herramientas.ConsultarMetadatosAsync("servidor", "~/no_existe");

            // Assert
            _ = r.Ruta.Should().Be("/home/ana/no_existe");
            _ = r.Existe.Should().BeFalse();
        }

        [Fact]
        public async Task SearchListDirYFind_ExpandenLaRuta()
        {
            // Act
            await IntentarAsync(() => _herramientas.BuscarAsync("servidor", "x", "~/src"));
            await IntentarAsync(() => _herramientas.ListarDirectoriosAsync("servidor", "~"));
            await IntentarAsync(() => _herramientas.BuscarPorNombreAsync("servidor", "*.py", "~/src"));

            // Assert
            string[] scripts = Scripts();
            _ = scripts.Should().Contain(c => c.Contains("rg ", StringComparison.Ordinal) && c.Contains("'/home/ana/src'", StringComparison.Ordinal));
            _ = scripts.Should().Contain(c => c.Contains("find -L . -maxdepth", StringComparison.Ordinal) && c.Contains("'/home/ana'", StringComparison.Ordinal));
            _ = scripts.Should().Contain(c => c.Contains("'*.py'", StringComparison.Ordinal) && c.Contains("/home/ana/src", StringComparison.Ordinal));
            _ = LecturasDeHome().Should().Be(1);
        }

        [Fact]
        public async Task WriteFileConSudo_UsaElHomeDelUsuarioDeLaConexion()
        {
            // Act
            await IntentarAsync(() => _herramientas.EscribirArchivoAsync("servidor", "~/nota.txt", "hola", overwrite: true, sudo: true));

            // Assert
            _ = Scripts().Should().Contain(c => c.Contains("/home/ana/nota.txt", StringComparison.Ordinal));
            _ = Scripts().Should().NotContain(c => c.Contains("~/nota.txt", StringComparison.Ordinal));
        }

        [Fact]
        public async Task SetCwd_ConTilde_ValidaLaRutaExpandida()
        {
            // Act
            await IntentarAsync(() => _herramientas.FijarDirectorioAsync("servidor", "~/app"));

            // Assert
            _ = Scripts().Should().Contain(c => c.Contains("pwd -P", StringComparison.Ordinal) && c.Contains("ruta='/home/ana/app'", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("Error: algo\n", 1, "No se pudo saber el directorio de la cuenta en ana@servidor:22 (el canal que lo mide terminó con el código 1)")]
        [InlineData("__NSH_ basura sin sus marcas", 0, "'~' es el directorio de la cuenta y el canal que mide el directorio de la cuenta no dijo cuál es")]
        public async Task HomeQueNoSirve_ErrorSinEnviarLaLectura(string salida, int codigo, string motivo)
        {
            // Arrange
            _respuestaHome = new(salida, codigo);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", "~/x.txt")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain(motivo).And.Contain("asa la ruta absoluta");
            _ = Scripts().Should().HaveCount(1, "solo la medida del directorio de la cuenta");
        }

        // El shell de login salió antes del programa del canal exec (un 'exit' en ~/.bashrc) tras escribir algo que parece una
        // ruta: no se toma como el $HOME ni se guarda, y no se envía la lectura.
        [Fact]
        public async Task HomeDeUnShellQueSalioAntesDelPrograma_ErrorYNoSeGuarda()
        {
            // Arrange
            _respuestaHome = new("/ruta/falsa", 0, IsSinPrograma: true);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", "~/x.txt")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("terminó antes de ejecutar la orden de native_ssh");
            _ = _gestor.ObtenerSesion("servidor").HomeDeLaConexion.Should().BeNull();
            _ = Scripts().Should().HaveCount(1, "solo la lectura del $HOME");
        }

        // El $HOME guardado es el de la máquina y el usuario de la conexión con que se leyó (como
        // ssh_info, ligado a la huella del host). Si la conexión cae y la nueva va a otra máquina, se vuelve a leer.
        [Fact]
        public async Task TrasReconectarAOtraMaquina_VuelveALeerElHome()
        {
            // Arrange
            _fabrica.HuellaHost = "ssh-ed25519 SHA256:primera";
            _ = await _herramientas.LeerArchivoAsync("servidor", "~/x.txt");
            _fabrica.Ultima!.Caer();
            _fabrica.HuellaHost = "ssh-ed25519 SHA256:segunda";
            _fabrica.HomeShell = "/home/otra";

            // Act
            _ = await _herramientas.LeerArchivoAsync("servidor", "~/y.txt");

            // Assert
            _ = Scripts().Should().Contain(c => c.Contains("'/home/otra/y.txt'", StringComparison.Ordinal));
            _ = _gestor.ObtenerSesion("servidor").HomeDeLaConexion!.Directorio.Should().Be("/home/otra");
        }

        // La conexión se rehace con otra operación (una lectura con ruta absoluta) antes de la siguiente '~': lo medido en la
        // conexión caída no vale para la nueva aunque esté ya conectada.
        [Fact]
        public async Task TrasReconectarPorOtraOperacion_LoMedidoEnLaConexionAnteriorNoVale()
        {
            // Arrange
            _ = await _herramientas.LeerArchivoAsync("servidor", "~/x.txt");
            _fabrica.Ultima!.Caer();
            _fabrica.HomeShell = "/home/otra";
            _ = await _herramientas.LeerArchivoAsync("servidor", "/etc/hostname");

            // Act
            _ = await _herramientas.LeerArchivoAsync("servidor", "~/y.txt");

            // Assert
            _ = Scripts().Should().Contain(c => c.Contains("'/home/otra/y.txt'", StringComparison.Ordinal));
            _ = Scripts().Should().NotContain(c => c.Contains("'/home/ana/y.txt'", StringComparison.Ordinal));
        }

        // Con la misma conexión, lo guardado sirve (no se lee otra vez en cada llamada).
        [Fact]
        public async Task ConLaMismaMaquina_ElHomeSeLeeUnaVezPorConexion()
        {
            // Arrange
            _fabrica.HuellaHost = "ssh-ed25519 SHA256:misma";

            // Act
            _ = await _herramientas.LeerArchivoAsync("servidor", "~/x.txt");
            _ = await _herramientas.LeerArchivoAsync("servidor", "~/y.txt");

            // Assert
            _ = LecturasDeHome().Should().Be(1);
        }

        // '~' también en ssh_replace_file_content y en cada entrada de 'rutas' de ssh_stat.
        [Fact]
        public async Task ReplaceFileContent_ConTilde_UsaLaRutaExpandida()
        {
            // Act
            await IntentarAsync(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "~/app/c.txt", "a", "b"));

            // Assert
            _ = Scripts().Should().Contain(c => c.Contains("/home/ana/app/c.txt", StringComparison.Ordinal));
            _ = Scripts().Should().NotContain(c => c.Contains("~/app/c.txt", StringComparison.Ordinal));
        }

        [Fact]
        public async Task StatConRutas_ConTilde_ExpandeCadaRutaYLeeElHomeUnaVez()
        {
            // Act
            string texto = string.Join('\n', (await _herramientas.ConsultarMetadatosHerramientaAsync("servidor", rutas: ["~/a", "/etc/b", "~"])).Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(b => b.Text));

            // Assert
            _ = texto.Should().Contain("/home/ana/a").And.Contain("/etc/b").And.NotContain("~/a");
            _ = LecturasDeHome().Should().Be(1);
        }
    }
}
