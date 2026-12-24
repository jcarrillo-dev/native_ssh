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

namespace NativeSsh.Test.Integracion.Shell
{
    // Recién abierto, el shell de la sesión tiene las opciones de un bash interactivo con el mismo entorno, salvo las que
    // native_ssh apaga a propósito (sin perfil que las encienda, el historial y el control de trabajos). La apertura pasa por el
    // modo POSIX de bash, que al entrar enciende 'inherit_errexit' y al salir la deja encendida y apaga 'shift_verbose': con la
    // primera, 'x=$(false; echo hola)' tras 'set -e' cierra el shell en vez de dar 'hola'. Con sshd propio (bash y terminal
    // reales).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class OpcionesShellTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string EncenderShiftVerbose = "builtin shopt -s shift_verbose; export BASHOPTS";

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
            }
        }

        private HerramientasSsh Herramientas(string perfil)
        {
            _sshd = new SshdPropio(string.Empty);
            File.WriteAllText(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"), OpcionesBash.Perfil(perfil));
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones) { TimeoutForzado = TimeSpan.FromSeconds(20) };
        }

        private string Destino => _sshd!.Sshd.Destino.Clave;

        // Lo que el perfil deja encendido sigue como en un bash normal: 'inherit_errexit' y 'shift_verbose' en BASHOPTS, y el modo
        // POSIX de la cuenta con lo que ese modo enciende (también con un valor vacío, con nombres de opciones o con uno que empieza como
        // la marca de native_ssh). Con 'errexit' o 'nounset' heredadas, y con una función del perfil llamada como las órdenes de esas líneas, tampoco cambia nada. Con
        // SHELLOPTS exportado, el normal hereda además la edición de línea del shell de login ('emacs'), que la sesión no tiene.
        [Theory]
        [InlineData(":", "history monitor")]
        [InlineData("set -e; export SHELLOPTS", "emacs history monitor")]
        [InlineData("set -u; export SHELLOPTS", "emacs history monitor")]
        [InlineData("set -eu; set -o pipefail; export SHELLOPTS; " + EncenderShiftVerbose, "emacs history monitor")]
        [InlineData("shopt -s inherit_errexit; export BASHOPTS", "history monitor")]
        [InlineData(EncenderShiftVerbose, "history monitor")]
        [InlineData("shopt -s inherit_errexit; " + EncenderShiftVerbose, "history monitor")]
        [InlineData("shopt() { return 1; }; export -f shopt; " + EncenderShiftVerbose, "history monitor")]
        [InlineData("unset() { return 1; }; export -f unset; " + EncenderShiftVerbose, "history monitor")]
        [InlineData("command() { return 1; }; export -f command; " + EncenderShiftVerbose, "history monitor")]
        [InlineData("export POSIXLY_CORRECT=y", "history monitor")]
        [InlineData("export POSIXLY_CORRECT=", "history monitor")]
        [InlineData("export POSIXLY_CORRECT=y:shift_verbose", "history monitor")]
        [InlineData("export POSIXLY_CORRECT=:shift_verbose:inherit_errexit", "history monitor")]
        [InlineData("export POSIXLY_CORRECT=__nsx", "history monitor")]
        [InlineData("set -o posix; export SHELLOPTS", "emacs history monitor")]
        [InlineData("set -o posix; export SHELLOPTS; " + EncenderShiftVerbose, "emacs history monitor")]
        public async Task ShellRecienAbierto_TieneLasOpcionesDeUnBashNormal(string perfil, string cambiadas)
        {
            // Arrange
            HerramientasSsh h = Herramientas(perfil);

            // Act
            ResultadoComando sesion = await h.EjecutarAsync(Destino, OpcionesBash.Orden, 20, 20).ComoComando();
            string normal = await File.ReadAllTextAsync(Path.Combine(_sshd!.Sshd.HomePruebas, OpcionesBash.Archivo));

            // Assert
            salida.WriteLine($"{perfil}\n{sesion.Estado} {sesion.Aviso}\nnormal:\n{normal}\nsesión:\n{sesion.Salida}");
            _ = sesion.Estado.Should().Be(EstadoPeticionEnum.Completado, sesion.Aviso);
            _ = OpcionesBash.Cambiadas(normal, sesion.Salida).Should().Equal(cambiadas.Split(' '));
        }

        // 'set -e' dentro de un subshell: la sustitución de comandos no lo hereda (es lo que hace bash fuera del modo POSIX), así
        // que sigue tras el primer fallo. También en un shell abierto sin el perfil, que recibe las mismas líneas.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SetEEnUnSubshell_LaSustitucionSigueTrasUnFallo(bool isSinPerfil)
        {
            // Arrange
            HerramientasSsh h = Herramientas(":");
            if (isSinPerfil)
                _ = h.ReiniciarShell(Destino, sinPerfil: true);

            // Act
            ResultadoComando r = await h.EjecutarAsync(Destino, "(set -e; x=$(false; echo hola); echo \"x=$x\")", 20, 20).ComoComando();

            // Assert
            salida.WriteLine($"{r.Estado} rc={r.CodigoSalida} [{r.Salida}] {r.Aviso}");
            _ = (r.Estado, r.CodigoSalida, r.Salida).Should().Be((EstadoPeticionEnum.Completado, 0, "x=hola\n"));
        }

        // Y sin el paréntesis: el fallo dentro de la sustitución no cierra el shell de la sesión.
        [Fact]
        public async Task SetEEnElShellDeLaSesion_UnFalloDentroDeUnaSustitucionNoLoCierra()
        {
            // Arrange
            HerramientasSsh h = Herramientas(":");
            _ = await h.EjecutarAsync(Destino, "ns_propia=1", 20, 20).ComoComando();

            // Act
            ResultadoComando r = await h.EjecutarAsync(Destino, "set -e; x=$(false; echo hola); echo \"x=$x\"; set +e", 20, 20).ComoComando();
            ResultadoComando siguiente = await h.EjecutarAsync(Destino, "echo \"propia=$ns_propia\"", 20, 20).ComoComando();

            // Assert
            salida.WriteLine($"{r.Estado} rc={r.CodigoSalida} [{r.Salida}] {r.Aviso}\n{siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}");
            _ = (r.Estado, r.CodigoSalida, r.Salida).Should().Be((EstadoPeticionEnum.Completado, 0, "x=hola\n"));
            _ = siguiente.Salida.Should().Be("propia=1\n");
        }
    }
}
