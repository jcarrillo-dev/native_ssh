using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Con el sshd propio y la cuenta de quien pasa las pruebas (la del incidente): la sesión mide sudo solo en los
    // directorios de stubs (ArnesProgramas), nunca el del sistema. Solo abre el shell y mira la ruta medida: no se lanza sudo.
    [Collection(ColeccionSshdAislado.Nombre)]
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ArnesCerradoAisladoTests(SshdLocalAislado aislado) : IAsyncLifetime
    {
        private readonly GestorSesiones _gestor = ArnesCerradoSshdTests.Gestor(aislado.Sshd);

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        [Fact]
        public async Task SesionLocalAislada_SudoSoloEnLosStubs()
        {
            // Act
            RutasShell rutas = await ArnesCerradoSshdTests.RutasAlAbrirAsync(_gestor, aislado.Sshd.Destino.Clave);

            // Assert
            ArnesCerradoSshdTests.ExigirSudoDeStub(rutas);
        }

        // Cerrado por defecto: una sesión de esta máquina que buscara sudo donde producción (como si el producto dejara de
        // hacer caso al gancho) mide el sudo del sistema y el shell no abre: la prueba falla con el motivo antes de enviar nada
        // que lo lance. Solo se abre el shell.
        [Fact]
        public async Task SesionLocalConLasCandidatasDeProduccion_NoAbre()
        {
            // Arrange
            OpcionesNativeSsh opciones = aislado.Sshd.Opciones() with { ProgramasPrueba = new ProgramasPrueba(RutasShell.CandidatasSudo) };
            await using GestorSesiones gestor = new(aislado.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);

            // Act
            ResultadoComando resultado = await new HerramientasSsh(gestor, opciones).EjecutarAsync(aislado.Sshd.Destino.Clave, "true", esperarSegundos: 20).ComoComando();

            // Assert
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = resultado.Aviso.Should().Contain("Arnés de pruebas cerrado: ").And.Contain("'/usr/bin/sudo'");
            _ = gestor.ObtenerSesion(aislado.Sshd.Destino.Clave).RutasParaPruebas.Should().BeNull("el shell no abrió");
        }

        // Los ganchos están puestos antes de cualquier prueba (el inicializador del módulo).
        [Fact]
        public void Ganchos_PuestosEnTodaLaSuite()
        {
            // Assert
            _ = SesionShell.ProgramasPruebaPorDefecto.Should().NotBeNull();
            _ = ArnesProgramas.IsStub(SesionShell.ProgramasPruebaPorDefecto!.CandidatasSudo.Should().ContainSingle().Subject).Should().BeTrue();
            _ = SesionShell.ComprobacionRutasPrueba.Should().NotBeNull();
        }
    }
}
