using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Una sesión de las pruebas contra el sshd de esta máquina (la cuenta de pruebas o el sshd propio) mide sudo solo en
    // los directorios de stubs (ArnesProgramas), nunca el del sistema. Solo abre el shell y mira la ruta medida: no se lanza
    // sudo.
    [Collection(ColeccionSshd.Nombre)]
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ArnesCerradoSshdTests(SshdLocal sshd) : IAsyncLifetime
    {
        private readonly GestorSesiones _gestor = Gestor(sshd);

        internal static GestorSesiones Gestor(SshdLocal sshd)
        {
            OpcionesNativeSsh opciones = sshd.Opciones();
            return new GestorSesiones(sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
        }

        // Abre el shell (un comando vacío) y devuelve las rutas medidas.
        internal static async Task<RutasShell> RutasAlAbrirAsync(GestorSesiones gestor, string destino)
        {
            ResultadoComando abierto = await new HerramientasSsh(gestor, new OpcionesNativeSsh()).EjecutarAsync(destino, "true", esperarSegundos: 20).ComoComando();
            _ = abierto.CodigoSalida.Should().Be(0);
            RutasShell? rutas = gestor.ObtenerSesion(destino).RutasParaPruebas;
            _ = rutas.Should().NotBeNull();
            return rutas!;
        }

        internal static void ExigirSudoDeStub(RutasShell rutas)
        {
            _ = RutasShell.CandidatasSudo.Should().NotContain(rutas.Sudo, "una prueba nunca puede alcanzar el sudo del sistema");
            _ = ArnesProgramas.IsStub(rutas.Sudo).Should().BeTrue($"la ruta de sudo medida ('{rutas.Sudo}') tiene que estar en un directorio de stubs ({ArnesProgramas.Raiz})");
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        [Fact]
        public async Task SesionLocal_SudoSoloEnLosStubs()
        {
            // Act
            RutasShell rutas = await RutasAlAbrirAsync(_gestor, sshd.Destino.Clave);

            // Assert
            ExigirSudoDeStub(rutas);
        }
    }
}
