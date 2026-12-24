using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // ssh_set_readonly con un alias de la configuración de ssh. Guardaba el alias sin
    // usuario ni puerto y lo volvía a resolver en cada comprobación con ssh -G sin ellos: con un 'Match user' (o 'port'),
    // (A) un alias que sin usuario no resuelve rechazaba las escrituras a TODOS los destinos el resto de la sesión, y (B)
    // marcaba otro HostName que el pedido. (C) Un alias con ProxyJump o ProxyCommand se rechazaba al activarlo, cuando en
    // NATIVE_SSH_SOLO_LECTURA vale. La configuración de ssh la imita un resolutor falso:
    // - prod: con el usuario deploy lleva a 10.0.0.5; sin usuario, a 10.0.0.7 (B) o a ningún sitio (A: se queda en «prod»,
    //   que no se resuelve);
    // - salto: un alias con ProxyJump hacia 10.0.0.9 (ParsearDestino lo rechaza, como la configuración real).
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class SoloLecturaAliasTests : IAsyncLifetime
    {
        private readonly FabricaFalsa _fabrica = new(_ => new("ok\n"));
        private readonly ResolutorFalso _resolutor = new();
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public SoloLecturaAliasTests()
        {
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(ResolverFalso) };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, _resolutor);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        // xUnit 2 limpia con IAsyncLifetime, no con IAsyncDisposable (LimpiezaClasesPruebaTests).
        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        private static Task<IPAddress[]> ResolverFalso(string nombre, CancellationToken _) => nombre switch
        {
            "10.0.0.5" or "10.0.0.7" or "10.0.0.9" => Task.FromResult(new[] { IPAddress.Parse(nombre) }),
            "otra" => Task.FromResult(new[] { IPAddress.Parse("10.0.0.7") }),
            "pruebas" => Task.FromResult(new[] { IPAddress.Parse("10.0.0.20") }),
            _ => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound))
        };

        private sealed class ResolutorFalso : IResolutorDestino
        {
            public bool IsSinUsuarioNoResuelve { get; set; }

            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) => destino.Servidor switch
            {
                "prod" => DestinoSsh.Resuelto(destino.Usuario, HostNameDeEntrada(isUsuarioExplicito ? destino.Usuario : null, "prod", null) ?? "prod", destino.Puerto, null, "prod"),
                "salto" => throw new NativeSshException("La configuración de ssh de 'salto' usa ProxyJump, que native_ssh no admite."),
                _ => destino
            };

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => servidor switch
            {
                "prod" when usuario == "deploy" => "10.0.0.5",
                "prod" => IsSinUsuarioNoResuelve ? null : "10.0.0.7",
                "salto" => "10.0.0.9",
                "roto" => throw new NativeSshException("'ssh -G' no devolvió un único HostName de 'roto' (para el modo solo lectura)."),
                "mala" => throw new NativeSshException("'ssh -G' no pudo leer la configuración de ssh de 'mala' (código 255): config: terminating, 1 bad configuration options"),
                _ => null
            };
        }

        private async Task<bool> IsEscrituraRechazadaAsync(string destino)
        {
            try
            {
                _ = await _herramientas.EjecutarAsync(destino, "touch /tmp/x").ComoComando();
                return false;
            }
            catch (NativeSshException ex) when (ex.Message.StartsWith("Rechazado:", StringComparison.Ordinal) || ex.Message.Contains("solo lectura", StringComparison.Ordinal))
            {
                return true;
            }
        }

        // (A) Un alias que sin su usuario no lleva a ningún sitio no deja una entrada que rechace las escrituras a todo.
        [Fact]
        public async Task AliasQueSinUsuarioNoResuelve_NoBloqueaOtrosDestinos()
        {
            // Arrange
            _resolutor.IsSinUsuarioNoResuelve = true;

            // Act
            _ = (await _herramientas.ActivarSoloLectura("deploy@prod")).IsHecho.Should().BeTrue();

            // Assert
            _ = (await IsEscrituraRechazadaAsync("ana@pruebas")).Should().BeFalse("pruebas no es el servidor marcado");
            _ = (await IsEscrituraRechazadaAsync("deploy@prod")).Should().BeTrue("el destino marcado sigue protegido");
            _ = (await IsEscrituraRechazadaAsync("ana@10.0.0.5")).Should().BeTrue("por su HostName, con cualquier usuario");
        }

        // (B) Se marca el HostName del destino pedido, con su usuario: no el que da el alias sin usuario.
        [Fact]
        public async Task AliasConMatchUser_MarcaElHostNameDelDestinoPedido()
        {
            // Act
            _ = (await _herramientas.ActivarSoloLectura("deploy@prod")).IsHecho.Should().BeTrue();

            // Assert
            _ = (await IsEscrituraRechazadaAsync("ana@otra")).Should().BeFalse("otra (10.0.0.7) es la máquina del alias sin usuario, no la pedida");
            _ = (await IsEscrituraRechazadaAsync("root@10.0.0.5:2222")).Should().BeTrue("el servidor pedido, con cualquier usuario y puerto");
            _ = (await IsEscrituraRechazadaAsync("deploy@prod")).Should().BeTrue();
        }

        // (C) Un alias con ProxyJump o ProxyCommand se acepta, como en NATIVE_SSH_SOLO_LECTURA: solo restringe.
        [Fact]
        public async Task AliasConSalto_SeAceptaYMarcaSuHostName()
        {
            // Act
            ResultadoAccion activado = await _herramientas.ActivarSoloLectura("salto");

            // Assert
            _ = activado.IsHecho.Should().BeTrue(activado.Mensaje);
            _ = (await IsEscrituraRechazadaAsync("ana@10.0.0.9")).Should().BeTrue();
            _ = _herramientas.Estado().SoloLecturaEnSesion.Should().Contain("salto").And.Contain("10.0.0.9");
        }

        // Un alias cuyo ssh -G falla o no da un único HostName se rechaza diciendo, como los demás rechazos, que no se
        // marcó nada (y no se marca nada). Lo que dice ssh no acaba en punto.
        [Theory]
        [InlineData("roto", "'ssh -G' no devolvió un único HostName de 'roto' (para el modo solo lectura). No se ha marcado nada.")]
        [InlineData("mala", "'ssh -G' no pudo leer la configuración de ssh de 'mala' (código 255): config: terminating, 1 bad configuration options. No se ha marcado nada.")]
        public async Task AliasQueSshGNoPuedeLeer_SeRechazaDiciendoQueNoSeMarcoNada(string alias, string mensaje)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ActivarSoloLectura(alias)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(mensaje);
            _ = _herramientas.Estado().SoloLecturaEnSesion.Should().BeNullOrEmpty();
        }
    }
}
