using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Transporte
{
    // Por HTTP no hay orden de llegada: el instante de cada llamada (InstantesLlamadas), con el que ssh_disconnect corta lo que
    // llegó antes que él, es el de su entrada en la herramienta, el mismo para todas, antes de resolver el destino. Antes cada
    // herramienta lo tomaba en un sitio distinto (ssh_reset_shell al empezar; ssh_disconnect y las demás tras resolver el
    // destino, que con un alias es 'ssh -G' y puede tardar): una llamada que empezó después recibía un instante anterior, y el
    // corte iba al revés. Con los filtros de las llamadas que monta Arranque por HTTP (sin llegadas) y la resolución del
    // destino retenida con un gancho (IResolutorDestino), sin esperas por tiempo.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class InstanteDeEntradaHttpTests : IAsyncLifetime
    {
        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        private readonly OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
        private readonly FabricaFalsa _fabrica = new(comando => new RespuestaFalsa($"eco:{comando}\n", 0));
        private readonly ResolutorConPuertas _resolutor = new();
        private ServiceProvider _proveedor = null!;
        private IList<McpRequestFilter<CallToolRequestParams, CallToolResult>> _filtros = null!;
        private GestorSesiones _gestor = null!;
        private HerramientasSsh _h = null!;

        public Task InitializeAsync()
        {
            ServiceCollection servicios = new();
            _ = servicios.AddLogging();
            // Por HTTP: sin llegadas.
            _ = Arranque.RegistrarServicios(servicios);
            _proveedor = servicios.BuildServiceProvider();
            _filtros = _proveedor.GetRequiredService<IOptions<McpServerOptions>>().Value.Filters.Request.CallToolFilters;
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, _resolutor);
            _h = new HerramientasSsh(_gestor, _opciones);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            try
            {
                await _gestor.DisposeAsync();
            }
            finally
            {
                await _proveedor.DisposeAsync();
            }
        }

        // Un ssh_disconnect por un alias cuya resolución tarda empieza antes que un ssh_reset_shell (con sinPerfil) del mismo
        // servidor, y corta cuando el reset ya empezó: el reset llegó después del corte, así que no queda cortado y se aplica
        // (crea la sesión SIN PERFIL). Antes el reset tomaba su instante al empezar y el ssh_disconnect al terminar de resolver,
        // y el reset decía que un ssh_disconnect «lanzado después» lo había cortado.
        [Fact]
        public async Task ResetQueEmpiezaDespuesDeUnDisconnectLento_NoQuedaCortado()
        {
            // Arrange
            using Puerta delDisconnect = _resolutor.Armar("lento");
            using Puerta delReset = _resolutor.Armar("uno");
            ResultadoAccion? reinicio = null;

            // Act
            Task<Exception?> desconexion = Task.Run(() => Record.ExceptionAsync(() => LlamarAsync("ssh_disconnect", "lento", async () => _ = await _h.DesconectarAsync("lento"))));
            await delDisconnect.Entro.Task.WaitAsync(EsperasPrueba.LimiteShell);
            Task<Exception?> reset = Task.Run(() => Record.ExceptionAsync(() => LlamarAsync("ssh_reset_shell", "ana@uno", () =>
            {
                reinicio = _h.ReiniciarShell("ana@uno", sinPerfil: true);
                return Task.CompletedTask;
            })));
            await delReset.Entro.Task.WaitAsync(EsperasPrueba.LimiteShell);
            delDisconnect.Sigue.Set();
            Exception? errorDisconnect = await desconexion.WaitAsync(EsperasPrueba.LimiteShell);
            delReset.Sigue.Set();
            Exception? errorReset = await reset.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = errorDisconnect.Should().BeNull();
            _ = errorReset.Should().BeNull("el reset empezó después del ssh_disconnect: no lo corta");
            _ = reinicio?.IsHecho.Should().BeTrue(reinicio.Mensaje);
            _ = _gestor.ListarSesiones().Should().ContainSingle().Which.IsSinPerfil.Should().BeTrue("el reset creó la sesión SIN PERFIL");
        }

        // Un ssh_exec que empieza antes que un ssh_disconnect del mismo servidor (por un alias) y aún no se ha atado a ninguna
        // sesión cuando el ssh_disconnect corta (su destino tarda en resolverse) no se conecta después del corte: lo lanzado
        // antes de un ssh_disconnect no abre ninguna conexión después de él. Antes tomaba su instante al terminar de resolver,
        // después del corte, y se conectaba.
        [Fact]
        public async Task ExecQueEmpiezaAntesDeUnDisconnect_NoSeConectaDespuesDelCorte()
        {
            // Arrange
            using Puerta delExec = _resolutor.Armar("uno");

            // Act
            Task<Exception?> exec = Task.Run(() => Record.ExceptionAsync(() => LlamarAsync("ssh_exec", "ana@uno", async () => _ = await _h.EjecutarAsync("ana@uno", "echo tarde", esperarSegundos: 10))));
            await delExec.Entro.Task.WaitAsync(EsperasPrueba.LimiteShell);
            Exception? errorDisconnect = await Record.ExceptionAsync(() => LlamarAsync("ssh_disconnect", "lento", async () => _ = await _h.DesconectarAsync("lento")));
            delExec.Sigue.Set();
            Exception? errorExec = await exec.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = errorDisconnect.Should().BeNull();
            _ = errorExec.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("lanzado después de esta llamada cortó ese destino antes de que esta llamada se conectara");
            _ = _fabrica.Conexiones.Should().Be(0, "lo lanzado antes del corte no se conecta después de él");
        }

        // La llamada por la cadena de filtros de las llamadas que monta Arranque (FiltroTapado, el validador, el rechazo de los
        // contenidos y lo que haya), con 'herramienta' como la herramienta.
        private async Task LlamarAsync(string nombre, string destino, Func<Task> herramienta)
        {
            McpRequestHandler<CallToolRequestParams, CallToolResult> cadena = async (_, _) =>
            {
                await herramienta().ConfigureAwait(false);
                return new CallToolResult();
            };
            for (int i = _filtros.Count - 1; i >= 0; i--)
                cadena = _filtros[i](cadena);

            CallToolRequestParams parametros = new() { Name = nombre, Arguments = new Dictionary<string, JsonElement> { ["destino"] = JsonSerializer.SerializeToElement(destino) } };
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(1), Method = RequestMethods.ToolsCall }, parametros);
            _ = await cadena(contexto, CancellationToken.None).ConfigureAwait(false);
        }

        // La resolución de un destino: 'lento' es un alias de ana@uno:22 y 'uno', el servidor sin alias. La primera resolución de
        // un servidor armado (Armar) avisa (Entro) y espera a que se le deje seguir (Sigue), como un 'ssh -G' que tarda.
        private sealed class ResolutorConPuertas : IResolutorDestino
        {
            private readonly ConcurrentDictionary<string, Puerta> _puertas = new(StringComparer.Ordinal);

            public Puerta Armar(string servidor)
            {
                Puerta puerta = new();
                _puertas[servidor] = puerta;
                return puerta;
            }

            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito)
            {
                if (_puertas.TryRemove(destino.Servidor, out Puerta? puerta))
                {
                    _ = puerta.Entro.TrySetResult();
                    _ = puerta.Sigue.Wait(EsperasPrueba.LimiteShell);
                }

                return DestinoSsh.Resuelto("ana", "uno", DestinoSsh.PuertoPorDefecto, identidades: null, alias: destino.Servidor == "lento" ? "lento" : null);
            }

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => null;
        }

        private sealed class Puerta : IDisposable
        {
            public TaskCompletionSource Entro { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public ManualResetEventSlim Sigue { get; } = new(false);

            public void Dispose() => Sigue.Dispose();
        }
    }
}
