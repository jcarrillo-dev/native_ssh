using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // ssh_set_readonly «solo se quita reiniciando native_ssh», por conducta y no solo por la forma de
    // la herramienta (SoloLecturaEnSesionTests.NoHayFormaDeQuitarlo): tras activarlo, ni ssh_disconnect, ni ssh_reset_shell
    // (con y sin perfil), ni una conexión nueva, ni volver a llamar a ssh_set_readonly con otro destino lo quitan.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class SoloLecturaPermanenteTests : IAsyncLifetime
    {
        private readonly FabricaFalsa _fabrica = new(_ => new("ok\n"));
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public SoloLecturaPermanenteTests()
        {
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(ResolverFalso) };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        // xUnit 2 limpia con IAsyncLifetime, no con IAsyncDisposable (LimpiezaClasesPruebaTests).
        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        private static Task<IPAddress[]> ResolverFalso(string nombre, CancellationToken _) => nombre switch
        {
            "prod" or "10.0.0.5" => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") }),
            "pruebas" => Task.FromResult(new[] { IPAddress.Parse("10.0.0.9") }),
            _ => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound))
        };

        private async Task ExigirRechazoAsync(string momento)
        {
            int comandos = _fabrica.Ultima?.Comandos.Count ?? 0;
            _ = (await FluentActions.Awaiting(() => _herramientas.EjecutarAsync("ana@prod", "touch /tmp/x")).Should().ThrowAsync<NativeSshException>(momento)).Which.Message.Should().StartWith("Rechazado: ana@prod:22 está en modo solo lectura", momento);
            _ = (await FluentActions.Awaiting(() => _herramientas.EscribirArchivoAsync("ana@prod", "/tmp/x", "y", overwrite: true)).Should().ThrowAsync<NativeSshException>(momento)).Which.Message.Should().StartWith("Rechazado:", momento);
            _ = (_fabrica.Ultima?.Comandos.Count ?? 0).Should().Be(comandos, $"{momento}: no se envía nada");
        }

        // Una lectura abre una conexión nueva con el destino (el falso no imita su script: lo que importa es que conecta).
        private async Task LeerAsync(string destino)
        {
            int conexiones = _fabrica.Conexiones;
            try
            {
                _ = await _herramientas.LeerArchivoAsync(destino, "/etc/hostname");
            }
            catch (NativeSshException ex)
            {
                DepuracionInterna.Escribir($"la lectura falló tras conectar (esperado con el falso): {ex.Message}");
            }

            _ = _fabrica.Conexiones.Should().BeGreaterThan(conexiones, "la lectura abrió una conexión nueva");
        }

        [Fact]
        public async Task TrasActivarlo_NingunaHerramientaNiReconexionLoQuita()
        {
            // Arrange
            _ = (await _herramientas.EjecutarAsync("ana@prod", "uptime").ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = (await _herramientas.ActivarSoloLectura("prod")).IsHecho.Should().BeTrue();
            await ExigirRechazoAsync("recién activado");

            // Act y Assert, paso a paso
            _ = await _herramientas.DesconectarAsync("ana@prod");
            await ExigirRechazoAsync("tras ssh_disconnect");

            _ = (await _herramientas.EjecutarAsync("ana@pruebas", "uptime").ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            await LeerAsync("ana@prod");
            await ExigirRechazoAsync("con una conexión nueva");

            _ = _herramientas.ReiniciarShell("ana@prod");
            await ExigirRechazoAsync("tras ssh_reset_shell");

            _ = _herramientas.ReiniciarShell("ana@prod", sinPerfil: true);
            await ExigirRechazoAsync("tras ssh_reset_shell con sinPerfil");

            _ = await _herramientas.ActivarSoloLectura("pruebas");
            await ExigirRechazoAsync("tras activar otro destino");

            _ = await _herramientas.DesconectarAsync("ana@pruebas");
            _ = await _herramientas.DesconectarAsync("ana@prod");
            await ExigirRechazoAsync("tras desconectar todos");

            _ = _herramientas.Estado().SoloLecturaEnSesion.Should().Equal("prod", "pruebas");
        }
    }
}
