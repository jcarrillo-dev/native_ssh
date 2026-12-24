using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // El servidor que monta Arranque avisa a las llegadas de cada cancelación del cliente (notifications/cancelled): el SDK
    // llama a su manejador de esa notificación después de cancelar la petición, y la llegada que aún no empezó se suelta. Sin
    // esto, ahora que la llegada no caduca por tiempo, una llamada cancelada que no llegara al filtro ni tuviera respuesta
    // dejaría su llegada para siempre, y lo que la espera esperaría sin fin.
    public sealed partial class LlegadasPeticionesTests
    {
        [Theory]
        [InlineData("7", 1)]
        [InlineData("\"siete\"", 1)]
        [InlineData("8", 0)]
        public async Task Arranque_LaCancelacionDelClienteSueltaLaLlegadaQueNoEmpezo(string idCancelado, int sueltas)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            ServiceCollection servicios = new();
            _ = servicios.AddLogging();
            _ = Arranque.RegistrarServicios(servicios, llegadas);
            await using ServiceProvider proveedor = servicios.BuildServiceProvider();
            McpServerOptions opciones = proveedor.GetRequiredService<IOptions<McpServerOptions>>().Value;
            object idAnotado = idCancelado.StartsWith('"') ? "siete" : 7;
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(idAnotado, "ssh_exec", ExecLs)));
            JsonRpcNotification cancelacion = new() { Method = NotificationMethods.CancelledNotification, Params = JsonNode.Parse($"{{\"requestId\":{idCancelado},\"reason\":\"prueba\"}}") };
            int manejadores = 0;

            // Act
            int antes = llegadas.Pendientes;
            foreach (KeyValuePair<string, Func<JsonRpcNotification, CancellationToken, ValueTask>> manejador in opciones.Handlers.NotificationHandlers ?? [])
                if (manejador.Key == NotificationMethods.CancelledNotification)
                {
                    manejadores++;
                    await manejador.Value(cancelacion, default);
                }

            // Assert
            _ = manejadores.Should().Be(1, "Arranque registra un manejador de notifications/cancelled");
            _ = antes.Should().Be(1);
            _ = llegadas.Pendientes.Should().Be(1 - sueltas, sueltas == 1 ? "la cancelación de su id suelta la llegada" : "la de otro id no la toca");
        }

        // Una cancelación que no se entiende (sin requestId, o con uno que no es un id) se ignora, como manda MCP: no lanza ni
        // toca ninguna llegada.
        [Theory]
        [InlineData("{}")]
        [InlineData("{\"requestId\":true}")]
        [InlineData("[1]")]
        public async Task Arranque_UnaCancelacionQueNoSeEntiendeSeIgnora(string parametros)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            ServiceCollection servicios = new();
            _ = servicios.AddLogging();
            _ = Arranque.RegistrarServicios(servicios, llegadas);
            await using ServiceProvider proveedor = servicios.BuildServiceProvider();
            McpServerOptions opciones = proveedor.GetRequiredService<IOptions<McpServerOptions>>().Value;
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(7, "ssh_exec", ExecLs)));
            JsonRpcNotification cancelacion = new() { Method = NotificationMethods.CancelledNotification, Params = JsonNode.Parse(parametros) };
            int manejadores = 0;

            // Act
            Exception? error = null;
            foreach (KeyValuePair<string, Func<JsonRpcNotification, CancellationToken, ValueTask>> manejador in opciones.Handlers.NotificationHandlers ?? [])
                if (manejador.Key == NotificationMethods.CancelledNotification)
                {
                    manejadores++;
                    error = await Record.ExceptionAsync(async () => await manejador.Value(cancelacion, default));
                }

            // Assert
            _ = manejadores.Should().Be(1);
            _ = error.Should().BeNull();
            _ = llegadas.Pendientes.Should().Be(1);
        }
    }
}
