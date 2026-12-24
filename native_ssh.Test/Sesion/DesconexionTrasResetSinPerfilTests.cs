using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion
{
    // Lo que deja ssh_disconnect en lugar de la sesión de un ssh_reset_shell con sinPerfil que llegó después que él y ya se aplicó
    // (GestorSesiones.DejarSinPerfilSiLoPidioUnResetPosterior), con la conexión falsa y sin conectar nada: la sustituta hereda el
    // reset (otro ssh_disconnect que también llegó antes la sustituye otra vez), conserva los alias con que se usó la sesión (un
    // ssh_disconnect del alias posterior la cierra) y, si un destino cierra varias así, la respuesta lo dice en plural.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se libera en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class DesconexionTrasResetSinPerfilTests : IAsyncLifetime
    {
        private const string Servidor = "10.9.8.7";
        private const string PorElServidor = "ana@" + Servidor;

        // "web" es un alias de ana@10.9.8.7 con su propio IdentityFile (otra clave de sesión); lo demás, tal cual.
        private sealed class ResolutorConAlias : IResolutorDestino
        {
            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) =>
                destino.Servidor == "web" ? DestinoSsh.Resuelto("ana", Servidor, 22, ["/claves/id_web"], alias: "web") : destino;

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => null;
        }

        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public DesconexionTrasResetSinPerfilTests()
        {
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            _gestor = new(new FabricaFalsa(comando => new RespuestaFalsa($"eco:{comando}\n")), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorConAlias());
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        // Una sesión que queda: SIN PERFIL y sin conectar.
        private static readonly (bool IsSinPerfil, bool IsConectada)[] UnaSinPerfil = [(true, false)];
        private static readonly (bool IsSinPerfil, bool IsConectada)[] DosSinPerfil = [(true, false), (true, false)];

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        // ssh_disconnect por su herramienta, con la llegada 'llegada' (anterior a lo que se llamó después de crearla), en un flujo
        // propio.
        private ResultadoAccion Desconectar(string destino, ILlegadaLlamada llegada) => Task.Run(async () =>
        {
            InstantesLlamadas.FijarLlegada(llegada);
            return await _herramientas.DesconectarAsync(destino);
        }).WaitAsync(EsperasPrueba.LimiteShell).GetAwaiter().GetResult();

        // La sesión que el ssh_disconnect cierra tenía un secreto registrado y la sustituye la
        // SIN PERFIL del reset posterior: la cerrada libera sus secretos (el sellado al liberar), la sustituta no los hereda y
        // la respuesta no lleva el secreto.
        [Fact]
        public void ConUnSecretoEnLaSesion_LaCerradaLoLiberaYLaSustitutaNoLoHereda()
        {
            // Arrange
            const string Secreto = "Secreto-D1-Qx7Wz";
            LlegadaQueAnota anterior = new();
            _ = _herramientas.ReiniciarShell(PorElServidor, sinPerfil: true).IsHecho.Should().BeTrue();
            SesionShell original = _gestor.ListarSesiones().Single();
            _ = original.Secretos.Registrar(System.Text.Encoding.UTF8.GetBytes(Secreto));

            // Act
            ResultadoAccion corte = Desconectar(PorElServidor, anterior);
            SesionShell sustituta = _gestor.ListarSesiones().Single();

            // Assert
            using AssertionScope condiciones = new();
            _ = corte.Mensaje.Should().Contain("queda en su lugar una sesión sin conectar SIN PERFIL").And.NotContain(Secreto);
            _ = sustituta.Should().NotBeSameAs(original);
            _ = original.Secretos.IsLiberado.Should().BeTrue("la sesión cerrada libera sus secretos");
            _ = sustituta.Secretos.HasRegistrado.Should().BeFalse("la sustituta es una sesión nueva, sin los secretos de la cerrada");
            _ = NativeSsh.Buffers.SecretosVivos.Instantanea.Should().NotContain(original.Secretos, "un secreto liberado deja de buscarse");
        }

        [Fact]
        public void DosDisconnectAnterioresAlReset_ElSegundoTambienDejaLaSesionSinPerfil()
        {
            // Arrange
            LlegadaQueAnota primero = new();
            LlegadaQueAnota segundo = new();
            _ = _herramientas.ReiniciarShell(PorElServidor, sinPerfil: true).IsHecho.Should().BeTrue();

            // Act
            ResultadoAccion uno = Desconectar(PorElServidor, primero);
            ResultadoAccion dos = Desconectar(PorElServidor, segundo);
            SesionShell[] quedan = _gestor.ListarSesiones();

            // Assert
            using AssertionScope condiciones = new();
            _ = uno.Mensaje.Should().Contain("queda en su lugar una sesión sin conectar SIN PERFIL");
            _ = dos.Mensaje.Should().Contain("queda en su lugar una sesión sin conectar SIN PERFIL", "la sustituta hereda el reset, que también llegó después que este");
            _ = quedan.Select(s => (s.IsSinPerfil, s.IsConectada)).Should().Equal(UnaSinPerfil);
        }

        [Fact]
        public void LaSustituta_ConservaElAliasYUnDisconnectPosteriorDelAliasLaCierra()
        {
            // Arrange
            LlegadaQueAnota anterior = new();
            _ = _herramientas.ReiniciarShell("web", sinPerfil: true).IsHecho.Should().BeTrue();
            _ = Desconectar("web", anterior).Mensaje.Should().Contain("queda en su lugar una sesión sin conectar SIN PERFIL");
            SesionShell sustituta = _gestor.ListarSesiones().Single();

            // Act
            string[] alias = _gestor.AliasDe(sustituta);
            ResultadoAccion posterior = Desconectar("web", new LlegadaQueAnota());

            // Assert
            using AssertionScope condiciones = new();
            _ = alias.Should().ContainSingle().Which.Should().Be("web", "la sustituta recuerda el alias con que se usó la sesión");
            _ = posterior.IsHecho.Should().BeTrue(posterior.Mensaje);
            _ = posterior.Mensaje.Should().NotContain("queda en su lugar", "este ssh_disconnect llegó después del reset");
            _ = _gestor.ListarSesiones().Should().BeEmpty();
        }

        // Lo que llega detrás del ssh_disconnect en el mismo turno (por stdio, desde MarcarCambioRegistrado) puede cambiar la
        // sustituta mientras se cierra la anterior: conectarla (un comando), cerrarla (otro ssh_disconnect) o quitarle SIN PERFIL
        // (ssh_reset_shell sin sinPerfil). La respuesta la describe como está al responder, no como quedó al retirar la sesión:
        // antes decía «queda en su lugar una sesión sin conectar SIN PERFIL (ssh_status la muestra con isConectada=false e
        // isSinPerfil=true)» aunque ssh_status ya mostrara otra cosa. La llamada posterior se hace en el gancho de justo después de
        // retirar las sesiones, antes de esperar a su cierre: la ventana sin carreras.
        [Theory]
        [InlineData("comando")]
        [InlineData("disconnect")]
        [InlineData("reset")]
        public async Task UnaLlamadaPosteriorCambiaLaSustituta_LaRespuestaLaDescribeComoEstaAlResponder(string llamada)
        {
            // Arrange
            HerramientasSsh? herramientas = null;
            int hecha = 0;
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                TrasRetirarSesionesPrueba = () =>
                {
                    if (Interlocked.Exchange(ref hecha, 1) == 0)
                        Task.Run(() => LlamadaPosteriorAsync(herramientas!, llamada)).WaitAsync(EsperasPrueba.LimiteShell).GetAwaiter().GetResult();
                }
            };
            await using GestorSesiones gestor = new(new FabricaFalsa(comando => new RespuestaFalsa($"eco:{comando}\n")), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorConAlias());
            herramientas = new HerramientasSsh(gestor, opciones);
            LlegadaQueAnota anterior = new();
            _ = herramientas.ReiniciarShell(PorElServidor, sinPerfil: true).IsHecho.Should().BeTrue();

            // Act
            ResultadoAccion corte = await Task.Run(async () =>
            {
                InstantesLlamadas.FijarLlegada(anterior);
                return await herramientas.DesconectarAsync(PorElServidor);
            }).WaitAsync(EsperasPrueba.LimiteShell);
            SesionShell[] quedan = gestor.ListarSesiones();

            // Assert
            using AssertionScope condiciones = new();
            _ = Interlocked.CompareExchange(ref hecha, 1, 1).Should().Be(1, "precondición: la llamada posterior se hizo en la ventana");
            (bool IsSinPerfil, bool IsConectada)[] esperadas = llamada switch
            {
                "comando" => [(true, true)],
                "reset" => [(false, false)],
                _ => []
            };
            _ = quedan.Select(s => (s.IsSinPerfil, s.IsConectada)).Should().Equal(esperadas, "precondición: la llamada posterior cambió la sustituta");
            _ = corte.Mensaje.Should().NotContain("queda en su lugar una sesión sin conectar SIN PERFIL")
                .And.Contain(" Un ssh_reset_shell con sinPerfil=true lanzado después de este ssh_disconnect ya se había aplicado y dejó en su lugar una sesión SIN PERFIL, que una llamada posterior ya ha usado o cambiado: ssh_status dice cómo está.");
        }

        // La respuesta entera, por la frontera de las respuestas (como la ve el modelo), con un secreto en la sesión que se cierra
        // y otro en una sesión abierta de otro destino: el cierre ya liberó los de la primera cuando se compone, y una sesión
        // liberada en el contexto de la llamada tapa el texto entero con una sola marca. La respuesta sigue siendo su JSON, dice
        // cómo queda la sustituta (también si una llamada posterior la cambió) y no lleva ni la marca ni los secretos.
        [Theory]
        [InlineData("ninguna")]
        [InlineData("comando")]
        [InlineData("disconnect")]
        [InlineData("reset")]
        public async Task ConSecretosEnLaCerradaYEnOtraAbierta_LaRespuestaDiceComoQuedaLaSustitutaSinMarcas(string llamada)
        {
            // Arrange
            const string SecretoCerrada = "Secreto-Cerrada-Qx7Wz";
            const string SecretoAbierta = "Secreto-Abierta-Kp4Tm";
            HerramientasSsh? herramientas = null;
            int hecha = 0;
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                TrasRetirarSesionesPrueba = () =>
                {
                    if (Interlocked.Exchange(ref hecha, 1) == 0 && llamada != "ninguna")
                        Task.Run(() => LlamadaPosteriorAsync(herramientas!, llamada)).WaitAsync(EsperasPrueba.LimiteShell).GetAwaiter().GetResult();
                }
            };
            await using GestorSesiones gestor = new(new FabricaFalsa(comando => new RespuestaFalsa($"eco:{comando}\n")), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            herramientas = new HerramientasSsh(gestor, opciones);
            LlegadaQueAnota anterior = new();
            _ = herramientas.ReiniciarShell(PorElServidor, sinPerfil: true).IsHecho.Should().BeTrue();
            SesionShell cerrada = gestor.ListarSesiones().Single();
            _ = cerrada.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoCerrada)).Should().NotBeNull();
            SesionShell abierta = gestor.ObtenerSesion("ana@10.9.8.8");
            _ = abierta.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoAbierta)).Should().NotBeNull();

            // Act
            CallToolResult respuesta = await Task.Run(() =>
            {
                InstantesLlamadas.FijarLlegada(anterior);
                return FiltroPrueba.PorElFiltro(async () => new CallToolResult
                {
                    Content = [new TextContentBlock { Text = JsonSerializer.Serialize(await herramientas.DesconectarAsync(PorElServidor), ContextoJsonNativeSsh.OpcionesHerramientas) }]
                });
            }).WaitAsync(EsperasPrueba.LimiteShell);
            string texto = string.Join('\n', respuesta.Content.OfType<TextContentBlock>().Select(b => b.Text));

            // Assert
            using AssertionScope condiciones = new();
            _ = Interlocked.CompareExchange(ref hecha, 1, 1).Should().Be(1, "precondición: se pasó por la ventana");
            _ = cerrada.Secretos.IsLiberado.Should().BeTrue("precondición: la respuesta se compone con la sesión cerrada ya liberada");
            _ = abierta.Secretos.IsLiberado.Should().BeFalse("precondición: la otra sigue abierta");
            _ = respuesta.Content.Should().ContainSingle("sin marca, la frontera no añade su aviso");
            _ = texto.Should().NotContain(FiltroPrueba.Marca).And.NotContain(SecretoCerrada).And.NotContain(SecretoAbierta);
            using JsonDocument json = JsonDocument.Parse(texto);
            _ = json.RootElement.GetProperty("isHecho").GetBoolean().Should().BeTrue();
            _ = json.RootElement.GetProperty("mensaje").GetString().Should().Contain(llamada == "ninguna"
                ? "queda en su lugar una sesión sin conectar SIN PERFIL"
                : "que una llamada posterior ya ha usado o cambiado: ssh_status dice cómo está.");
        }

        // La llamada de después del reset (otra llegada, posterior), por su herramienta y en un flujo propio.
        private static async Task LlamadaPosteriorAsync(HerramientasSsh herramientas, string llamada)
        {
            InstantesLlamadas.FijarLlegada(new LlegadaQueAnota());
            bool isHecha = llamada switch
            {
                "comando" => (await herramientas.EjecutarAsync(PorElServidor, "echo ya", esperarSegundos: 10).ComoComando()).Estado == EstadoPeticionEnum.Completado,
                "disconnect" => (await herramientas.DesconectarAsync(PorElServidor)).IsHecho,
                _ => herramientas.ReiniciarShell(PorElServidor, sinPerfil: false).IsHecho
            };
            _ = isHecha.Should().BeTrue($"precondición: la llamada posterior ({llamada}) se hizo");
        }

        [Fact]
        public void UnDestinoQueCierraVarias_DiceEnPluralLasQueDeja()
        {
            // Arrange: dos sesiones de ana@10.9.8.7 con claves distintas (la del alias y las de native_ssh), las dos SIN PERFIL por
            // un reset que llegó después que el ssh_disconnect del servidor real, que cierra las dos.
            LlegadaQueAnota anterior = new();
            _ = _herramientas.ReiniciarShell("web", sinPerfil: true).IsHecho.Should().BeTrue();
            _ = _herramientas.ReiniciarShell(PorElServidor, sinPerfil: true).IsHecho.Should().BeTrue();

            // Act
            ResultadoAccion corte = Desconectar(PorElServidor, anterior);

            // Assert
            using AssertionScope condiciones = new();
            _ = corte.Mensaje.Should().Contain(" Varios ssh_reset_shell con sinPerfil=true lanzados después de este ssh_disconnect ya se habían aplicado: quedan en su lugar 2 sesiones sin conectar SIN PERFIL (ssh_status las muestra con isConectada=false e isSinPerfil=true), que se conectarán con el próximo comando de cada una.");
            _ = _gestor.ListarSesiones().Select(s => (s.IsSinPerfil, s.IsConectada)).Should().Equal(DosSinPerfil);
        }
    }
}
