using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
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
    // Punto 8 de la v2.5: ssh_set_readonly marca un destino como de solo lectura hasta que native_ssh se reinicie, con el
    // mismo mecanismo y los mismos rechazos que NATIVE_SSH_SOLO_LECTURA (el texto dice el origen). Solo restringe: ninguna
    // herramienta ni parámetro lo quita. ssh_status lo muestra aparte, en soloLecturaEnSesion.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class SoloLecturaEnSesionTests : IAsyncLifetime
    {
        private readonly FabricaFalsa _fabrica = new(_ => new("ok\n"));
        private readonly OpcionesNativeSsh _opciones;
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public SoloLecturaEnSesionTests()
        {
            _opciones = new() { UsuarioPorDefecto = "ana", SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(ResolverFalso) };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, _opciones);
        }

        // xUnit 2 limpia con IAsyncLifetime, no con IAsyncDisposable (LimpiezaClasesPruebaTests).
        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        // prod → 10.0.0.5 y pruebas → 10.0.0.9; cualquier otro nombre no se resuelve (y falla cerrado, como la configuración).
        private static Task<IPAddress[]> ResolverFalso(string nombre, CancellationToken _) => nombre switch
        {
            "prod" => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") }),
            "10.0.0.5" => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") }),
            "pruebas" => Task.FromResult(new[] { IPAddress.Parse("10.0.0.9") }),
            _ => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound))
        };

        [Fact]
        public async Task TrasActivarlo_LasEscriturasSeRechazanSinEnviarYConSuOrigen()
        {
            // Arrange
            _ = (await _herramientas.EjecutarAsync("ana@prod", "uptime").ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            int comandos = _fabrica.Ultima!.Comandos.Count;

            // Act
            ResultadoAccion activado = await _herramientas.ActivarSoloLectura("ana@prod");
            NativeSshException exec = (await FluentActions.Awaiting(() => _herramientas.EjecutarAsync("ana@prod", "journalctl -u app")).Should().ThrowAsync<NativeSshException>()).Which;
            NativeSshException otroUsuario = (await FluentActions.Awaiting(() => _herramientas.EjecutarAsync("root@prod:2222", "uptime")).Should().ThrowAsync<NativeSshException>()).Which;
            NativeSshException porIp = (await FluentActions.Awaiting(() => _herramientas.EscribirArchivoAsync("ana@10.0.0.5", "/tmp/x", "y", overwrite: true)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = activado.IsHecho.Should().BeTrue();
            _ = activado.Mensaje.Should().Contain("activado en esta sesión para prod (cualquier usuario y puerto)").And.Contain("ssh_exec (entero: también journalctl, pm2 logs").And.Contain("No se puede desactivar desde aquí: solo reiniciando native_ssh")
                .And.Contain("ssh_download_file y ssh_logs (salvo podman, o un docker que sea podman o del que no se pueda comprobar que no lo es).");
            _ = exec.Message.Should().Be(DestinosSoloLectura.MensajeSoloLectura("ana@prod:22", "ssh_exec", isActivado: true))
                .And.Contain("(activado en esta sesión con ssh_set_readonly, que solo se quita reiniciando native_ssh)").And.NotContain($"variable {DestinosSoloLectura.Variable})");
            _ = otroUsuario.Message.Should().StartWith("Rechazado: root@prod:2222 está en modo solo lectura");
            _ = porIp.Message.Should().StartWith("Rechazado: ana@10.0.0.5:22 está en modo solo lectura", "por las direcciones, como la configuración");
            _ = _fabrica.Ultima!.Comandos.Count.Should().Be(comandos, "no se ha enviado nada más");
        }

        [Fact]
        public async Task TrasActivarlo_LasLecturasYOtrosDestinosSiguen()
        {
            // Act
            _ = await _herramientas.ActivarSoloLectura("prod");
            ResultadoComando otro = await _herramientas.EjecutarAsync("ana@pruebas", "uptime").ComoComando();
            _ = await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("ana@prod", "/etc/hostname")).Should().NotThrowAsync<NativeSshException>("leer sigue");

            // Assert
            _ = otro.Estado.Should().Be(EstadoPeticionEnum.Completado);
        }

        [Fact]
        public async Task Asterisco_MarcaTodosLosDestinos()
        {
            // Act
            ResultadoAccion activado = await _herramientas.ActivarSoloLectura("*");

            // Assert
            _ = activado.Mensaje.Should().Contain("para todos los destinos");
            _ = (await FluentActions.Awaiting(() => _herramientas.EjecutarAsync("ana@cualquiera", "uptime")).Should().ThrowAsync<NativeSshException>()).Which.Message.Should().StartWith("Rechazado:");
        }

        [Fact]
        public async Task Status_LoMuestraAparteConSuOrigenYMarcaLaSesion()
        {
            // Arrange
            _ = _gestor.Ejecutar("ana@prod", "uptime", TimeSpan.FromSeconds(10));

            // Act
            ResultadoEstado antes = _herramientas.Estado();
            _ = await _herramientas.ActivarSoloLectura("prod");
            _ = await _herramientas.ActivarSoloLectura("prod");
            ResultadoEstado despues = _herramientas.Estado();

            // Assert
            _ = antes.SoloLecturaEnSesion.Should().BeNull();
            _ = antes.Sesiones[0].IsSoloLectura.Should().BeNull();
            _ = despues.SoloLecturaEnSesion.Should().Equal("prod");
            _ = despues.SoloLectura.Should().BeNull("las configuradas van aparte");
            _ = despues.Sesiones[0].IsSoloLectura.Should().BeTrue();
        }

        // Solo restringe y no se puede deshacer desde el MCP: la herramienta no tiene más parámetro que el destino, y ninguna
        // otra herramienta habla de quitarlo.
        [Fact]
        public void NoHayFormaDeQuitarlo()
        {
            // Arrange
            MethodInfo metodo = typeof(HerramientasSsh).GetMethod(nameof(HerramientasSsh.ActivarSoloLectura))!;

            // Assert
            _ = metodo.GetCustomAttribute<McpServerToolAttribute>()!.Name.Should().Be("ssh_set_readonly");
            _ = metodo.GetParameters().Select(p => p.Name).Should().Equal("destino", "cancellationToken");
            _ = typeof(DestinosSoloLectura).GetMethods().Should().NotContain(m => m.Name.Contains("Quitar", StringComparison.Ordinal) || m.Name.Contains("Borrar", StringComparison.Ordinal) || m.Name.Contains("Eliminar", StringComparison.Ordinal));
        }

        [Fact]
        public void ElConjuntoConfiguradoNoAdmiteEntradasEnCaliente()
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear("prod", out DestinosSoloLectura configurado, out _).Should().BeTrue();

            // Act y Assert
            _ = FluentActions.Invoking(() => configurado.TryAnadir("otro", out _)).Should().Throw<InvalidOperationException>();
            _ = FluentActions.Invoking(() => DestinosSoloLectura.Ninguno.TryAnadir("otro", out _)).Should().Throw<InvalidOperationException>();
        }

        [Theory]
        [InlineData("")]
        [InlineData("  ")]
        public async Task DestinoVacio_Error(string destino) =>
            _ = await FluentActions.Awaiting(() => _herramientas.ActivarSoloLectura(destino)).Should().ThrowAsync<NativeSshException>().WithMessage("'destino' está vacío*");

        // Un destino con un usuario que no existe (un trozo vacío entre '@': empieza o acaba por '@', o lleva '@@') no es válido,
        // como en cualquier herramienta, y no se marca nada. Partiendo en la última '@' se aceptaba y se marcaba su servidor.
        [Theory]
        [InlineData("usuario@@prod")]
        [InlineData("@ana@prod")]
        [InlineData("ana@@corp.example@prod")]
        public async Task DestinoConUnTrozoVacioEntreArrobas_NoEsValidoYNoSeMarcaNada(string destino)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ActivarSoloLectura(destino)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith($"Destino '{destino}' no válido.").And.EndWith("No se ha marcado nada.");
            _ = _herramientas.Estado().SoloLecturaEnSesion.Should().BeNull();
        }

        // En ssh_set_readonly, la frase de la regla de la '@' solo va cuando esa regla es la causa del destino no válido.
        [Theory]
        [InlineData("usuario@prod:0", false)]
        [InlineData("ana@corp.example@prod:99999", false)]
        [InlineData("usuario@@prod", true)]
        public async Task DestinoNoValido_LaFraseDeLaArroba_SoloSiEsLaCausa(string destino, bool isConFrase)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ActivarSoloLectura(destino)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith($"Destino '{destino}' no válido.").And.EndWith("No se ha marcado nada.");
            _ = error.Message.Contains("Un usuario con '@' (una cuenta de dominio) no empieza ni acaba por '@' ni lleva '@@'.", StringComparison.Ordinal).Should().Be(isConFrase, error.Message);
        }

        // Un nombre que no se resuelve se rechaza al activarlo y no se añade nada (si no, rechazaría las escrituras y ssh_set_cwd
        // a todos los destinos durante la sesión).
        [Fact]
        public async Task NombreQueNoResuelve_SeRechazaSinAnadirNada()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ActivarSoloLectura("ana@prdo")).Should().ThrowAsync<NativeSshException>()).Which;
            ResultadoComando despues = await _herramientas.EjecutarAsync("ana@pruebas", "uptime").ComoComando();

            // Assert
            _ = error.Message.Should().StartWith("No se ha marcado nada: no se resolvió prdo").And.Contain("¿una errata?").And.Contain("rechazaría las escrituras y ssh_set_cwd a todos los destinos");
            _ = _herramientas.Estado().SoloLecturaEnSesion.Should().BeNull();
            _ = despues.Estado.Should().Be(EstadoPeticionEnum.Completado, "nada quedó marcado");
        }

        // El rechazo por no poder comprobar una entrada activada da su origen real, no NATIVE_SSH_SOLO_LECTURA.
        [Fact]
        public void NoComprobado_DaElOrigenReal()
        {
            // Act
            string activado = DestinosSoloLectura.MensajeNoComprobado("ana@x:22", "ssh_exec", "prod", entrada: "prod", isActivado: true);
            string configurado = DestinosSoloLectura.MensajeNoComprobado("ana@x:22", "ssh_exec", "prod", entrada: "prod");

            // Assert
            _ = activado.Should().Contain("de la entrada 'prod' activada con ssh_set_readonly").And.Contain("(activado en esta sesión con ssh_set_readonly").And.NotContain(DestinosSoloLectura.Variable + ")").And.NotContain("de " + DestinosSoloLectura.Variable);
            _ = configurado.Should().Contain("de la entrada 'prod' de NATIVE_SSH_SOLO_LECTURA");
            _ = activado.Should().Contain("esa entrada (activada en esta sesión con ssh_set_readonly, sin usuario ni puerto) rechaza las escrituras y ssh_set_cwd a todos los destinos, y solo se quita reiniciando native_ssh");
        }
    }
}
