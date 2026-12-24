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

namespace NativeSsh.Test.Integracion.Shell
{
    // Las variables del protocolo del shell en el entorno del servidor (SetEnv hace de perfil): la primera línea y la cola no
    // leen ninguna sin asignarla antes, así que un perfil no puede impedir que el shell se abra ni cambiar sus marcadores.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class VariablesHeredadasShellTests : IAsyncLifetime
    {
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

        [Theory]
        [InlineData("__ns_n=abc")]
        [InlineData("__ns_n=7")]
        [InlineData("__ns_rc=abc __ns_d=abc __ns_b=abc __ns_k=abc")]
        [InlineData("__ns_c=abc __ns_v=abc __ns_e=abc __ns_f=abc __ns_s=abc __ns_g=abc __ns_x=abc __ns_t=abc")]
        public async Task VariableDelProtocoloHeredada_ElShellSeAbreYElComandoTermina(string entorno)
        {
            // Arrange
            _sshd = new SshdPropio($"SetEnv {entorno}");
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);

            // Act
            ResultadoComando resultado = await herramientas.EjecutarAsync(_sshd.Sshd.Destino.Clave, "echo hola", 15, 15).ComoComando();

            // Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Completado, resultado.Aviso);
            _ = resultado.Salida.Trim().Should().Be("hola");
            _ = resultado.Aviso.Should().BeNullOrEmpty();
        }

        // Las variables con las que bash escribe por su cuenta en el terminal: nada de lo que traigan entra en la salida del
        // comando. La línea de inicialización y la de captura las encuentran aún con su valor; las líneas de cada comando, no.
        [Theory]
        [InlineData("PS0=PS0X")]
        [InlineData("PS1=PS1X PS2=PS2X")]
        [InlineData("PS4=PS4X SHELLOPTS=xtrace")]
        [InlineData("PROMPT_COMMAND=\"echo PCX\"")]
        public async Task VariableDePresentacionHeredada_NoEntraEnLaSalida(string entorno)
        {
            // Arrange
            _sshd = new SshdPropio($"SetEnv {entorno}");
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);

            // Act
            ResultadoComando primero = await herramientas.EjecutarAsync(_sshd.Sshd.Destino.Clave, "echo hola", 15, 15).ComoComando();
            ResultadoComando segundo = await herramientas.EjecutarAsync(_sshd.Sshd.Destino.Clave, "echo adios", 15, 15).ComoComando();

            // Assert
            _ = primero.Salida.Trim().Should().Be("hola");
            _ = segundo.Salida.Trim().Should().Be("adios");
        }

        // PS0 se vacía en cada shell que se abre, no solo en el primero: tras ssh_reset_shell, con perfil o sin él, y tras una
        // conexión nueva.
        [Fact]
        public async Task Ps0Heredada_NoEntraEnLaSalidaTrasReiniciarNiTrasReconectar()
        {
            // Arrange
            _sshd = new SshdPropio("SetEnv PS0=PS0X");
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;

            // Act
            ResultadoComando primero = await herramientas.EjecutarAsync(destino, "echo hola", 15, 15).ComoComando();
            _ = herramientas.ReiniciarShell(destino).Should().NotBeNull();
            ResultadoComando reiniciado = await herramientas.EjecutarAsync(destino, "echo hola", 15, 15).ComoComando();
            _ = herramientas.ReiniciarShell(destino, sinPerfil: true).Should().NotBeNull();
            ResultadoComando sinPerfil = await herramientas.EjecutarAsync(destino, "echo hola", 15, 15).ComoComando();
            _ = await herramientas.DesconectarAsync(destino);
            ResultadoComando reconectado = await herramientas.EjecutarAsync(destino, "echo hola", 15, 15).ComoComando();

            // Assert
            _ = new[] { primero, reiniciado, sinPerfil, reconectado }.Should().AllSatisfy(r => r.Salida.Trim().Should().Be("hola"));
        }
    }
}
