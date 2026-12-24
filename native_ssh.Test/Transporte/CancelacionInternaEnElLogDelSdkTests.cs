using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Configuracion;
using NativeSsh.Ssh;
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;
using Renci.SshNet.Messages.Transport;

namespace NativeSsh.Test.Transporte
{
    // Con el SDK de MCP de verdad (por un transporte de flujos en el proceso de pruebas): una herramienta que tocó una sesión con
    // secretos termina con una cancelación de un token interno (no la del cliente), con texto del servidor en su mensaje y en la
    // de dentro. El SDK la registra entera («threw an unhandled exception») después de que la llamada deja de contar en su
    // sesión; aquí la sesión se libera justo entonces (un filtro por fuera del de las respuestas, en su finally: la carrera con
    // ssh_disconnect). Antes FiltroTapado dejaba pasar toda cancelación tal cual y el secreto salía en claro en el log. Al modelo
    // le llega lo mismo: el error genérico del SDK.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class CancelacionInternaEnElLogDelSdkTests
    {
        private const string Secreto = "Oc7Kx-Tq2Wn-9Jm";
        private const string Herramienta = "herramienta_cancelada";

        [Fact]
        public async Task CancelacionDeUnTokenInterno_ConLaSesionLiberadaAlTerminar_NoSaleEnElLog()
        {
            // Arrange
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Captura captura = new();
            Pipe entrada = new();
            Pipe salida = new();
            HostApplicationBuilder constructor = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
            _ = constructor.Logging.ClearProviders();
            _ = constructor.Logging.AddProvider(new ProveedorLogsTapado(captura));
            _ = constructor.Logging.SetMinimumLevel(LogLevel.Trace);
            _ = constructor.Services
                .AddMcpServer()
                .WithStreamServerTransport(entrada.Reader.AsStream(), salida.Writer.AsStream())
                .WithTools([McpServerTool.Create(string (CancellationToken _) =>
                {
                    ContextoTapado.Anotar(sesion);
                    using CancellationTokenSource interno = new();
                    interno.Cancel();
                    throw new OperationCanceledException($"plazo en /srv/{Secreto}", new ConexionCerradaPorElServidorException($"bye:{Secreto}", DisconnectReason.ByApplication), interno.Token);
                }, new McpServerToolCreateOptions { Name = Herramienta })])
                .WithRequestFilters(filtros =>
                {
                    _ = filtros.AddCallToolFilter(siguiente => async (contexto, token) =>
                    {
                        try
                        {
                            return await siguiente(contexto, token);
                        }
                        finally
                        {
                            // El de las respuestas, por dentro, ya soltó la llamada: el cierre de la sesión la libera aquí.
                            sesion.Liberar();
                        }
                    });
                    _ = filtros.AddCallToolFilter(FiltroTapado.Filtro);
                });
            using IHost host = constructor.Build();
            await host.StartAsync();
            using StreamReader lector = new(salida.Reader.AsStream(), Encoding.UTF8);
            Stream escritor = entrada.Writer.AsStream();
            try
            {
                await EscribirAsync(escritor, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"prueba","version":"1"}}}""");
                _ = await RespuestaAsync(lector, 1);
                await EscribirAsync(escritor, """{"jsonrpc":"2.0","method":"notifications/initialized"}""");

                // Act
                await EscribirAsync(escritor, "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"" + Herramienta + "\",\"arguments\":{}}}");
                JsonNode respuesta = await RespuestaAsync(lector, 2);
                await EsperasPrueba.EsperarHastaAsync(() => captura.Contiene("threw an unhandled exception"), TimeSpan.FromSeconds(20));

                // Assert
                string lineas = captura.Todas();
                using (new AssertionScope())
                {
                    _ = sesion.IsLiberado.Should().BeTrue("precondición: la sesión se liberó al terminar la llamada");
                    _ = respuesta["result"]?["isError"]?.GetValue<bool>().Should().BeTrue();
                    _ = respuesta["result"]?["content"]?[0]?["text"]?.GetValue<string>().Should().Be($"An error occurred invoking '{Herramienta}'.", "al modelo le llega el error genérico del SDK");
                    _ = respuesta.ToJsonString().Should().NotContain(Secreto);
                    _ = lineas.Should().Contain("threw an unhandled exception", "precondición: el SDK registró el error");
                    _ = lineas.Should().NotContain(Secreto);
                }
            }
            finally
            {
                await entrada.Writer.CompleteAsync();
                await host.StopAsync();
                sesion.Liberar();
            }
        }

        private static async Task EscribirAsync(Stream escritor, string mensaje)
        {
            await escritor.WriteAsync(Encoding.UTF8.GetBytes(mensaje + "\n"));
            await escritor.FlushAsync();
        }

        // La respuesta con 'id' (se saltan las notificaciones del servidor).
        private static async Task<JsonNode> RespuestaAsync(StreamReader lector, int id)
        {
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(20));
            while (true)
            {
                string linea = await lector.ReadLineAsync(plazo.Token) ?? throw new InvalidOperationException("el servidor cerró sin responder");
                JsonNode? mensaje = JsonNode.Parse(linea);
                if (mensaje?["id"] is { } valor && valor.GetValueKind() == System.Text.Json.JsonValueKind.Number && valor.GetValue<int>() == id)
                    return mensaje;
            }
        }

        // Lo que recibe la consola, con la excepción detrás como la escribe ella.
        private sealed class Captura : ILoggerProvider
        {
            private readonly List<string> _lineas = [];

            public bool Contiene(string texto)
            {
                lock (_lineas)
                    return _lineas.Exists(l => l.Contains(texto, StringComparison.Ordinal));
            }

            public string Todas()
            {
                lock (_lineas)
                    return string.Join("\n", _lineas);
            }

            public ILogger CreateLogger(string categoryName) => new Registrador(this);

            public void Dispose()
            {
            }

            private sealed class Registrador(Captura captura) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    string linea = formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception);
                    lock (captura._lineas)
                        captura._lineas.Add(linea);
                }
            }
        }
    }
}
