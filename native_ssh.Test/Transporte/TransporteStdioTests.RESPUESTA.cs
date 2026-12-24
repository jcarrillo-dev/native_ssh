using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // El id de un tools/call sigue en vuelo hasta que sale su respuesta, no solo mientras dura su filtro: una petición que lo
    // reutiliza antes se rechaza con -32600 sin anotarla ni entregarla, y la respuesta de la primera no termina la llegada de
    // otra. Antes el filtro lo sacaba al salir, antes de la respuesta: la reutilización se anotaba, la respuesta vieja
    // (Responder) terminaba su llegada antes de que empezara y lo de detrás dejaba de esperarla. Reutilizarlo en cuanto sale la
    // respuesta no se rechaza (IdReutilizadoTrasLaRespuesta_PingYToolsCall_NoSeRechaza).
    public sealed partial class TransporteStdioTests
    {
        private const string LineaPingMarca = "{\"jsonrpc\":\"2.0\",\"id\":99,\"method\":\"ping\"}";

        private static string[] Rechazos(MemoryStream salida) =>
            [.. Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(r => JsonNode.Parse(r)!["error"] is not null)];

        // X (id 7) llega y pasa su filtro entero antes de que salga su respuesta; X' reutiliza su id en ese hueco y se rechaza;
        // después de la respuesta de X, X'' con el mismo id se entrega.
        [Fact]
        public async Task IdDeUnToolsCallCuyoFiltroYaSalio_SeRechazaHastaQueSaleSuRespuesta()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Pipe entrada = new();
            MemoryStream salida = new();
            await using TransporteStdio transporte = new(entrada.Reader.AsStream(), salida, llegadas, null);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"pwd\"}}";
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Linea(7, "ssh_exec", exec) + "\n"), plazo.Token);
            _ = await transporte.MessageReader.ReadAsync(plazo.Token);
            TaskCompletionSource llamadoX = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = await llegadas.Filtro(LlegadasPeticionesTests.Inmediato(llamadoX))(LlegadasPeticionesTests.Contexto(new RequestId(7), "ssh_exec", exec), default);

            // Act: X' (id 7) antes de la respuesta de X, con un ping de marca detrás; después, la respuesta de X y X''.
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Linea(7, "ssh_exec", exec) + "\n" + LineaPingMarca + "\n"), plazo.Token);
            JsonRpcMessage trasLaReutilizacion = await transporte.MessageReader.ReadAsync(plazo.Token);
            // El rechazo de X' se pidió antes de entregar el ping, pero sale en otro hilo: se espera a que salga antes de mirarlo.
            await transporte.RespuestaDelLectorParaPruebas.WaitAsync(plazo.Token);
            string[] rechazosAntesDeLaRespuesta = Rechazos(salida);
            await transporte.SendMessageAsync(new JsonRpcResponse { Id = new RequestId(7), Result = new JsonObject() }, plazo.Token);
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Linea(7, "ssh_exec", exec) + "\n"), plazo.Token);
            JsonRpcMessage trasLaRespuesta = await transporte.MessageReader.ReadAsync(plazo.Token);
            await entrada.Writer.CompleteAsync();

            // Assert
            _ = trasLaReutilizacion.Should().BeOfType<JsonRpcRequest>().Which.Method.Should().Be("ping", "X' no se entrega: su id sigue en vuelo hasta la respuesta de X");
            _ = rechazosAntesDeLaRespuesta.Should().ContainSingle();
            JsonNode rechazo = JsonNode.Parse(rechazosAntesDeLaRespuesta[0])!;
            _ = (rechazo["id"]!.GetValue<int>(), rechazo["error"]!["code"]!.GetValue<int>()).Should().Be((7, (int)McpErrorCode.InvalidRequest));
            _ = trasLaRespuesta.Should().BeOfType<JsonRpcRequest>().Which.Id.ToString().Should().Be("7", "después de la respuesta, el id se puede reutilizar");
        }

        // La ventana entre lo que hace la respuesta de X con su petición (Responder) y escribirla: una X' con su id que llega
        // justo entonces se rechaza, y la respuesta de X no termina ninguna llegada de X'.
        [Fact]
        public async Task IdReutilizadoMientrasSaleLaRespuesta_SeRechazaYLaRespuestaNoTerminaOtraLlegada()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Pipe entrada = new();
            MemoryStream salida = new();
            using ManualResetEventSlim enLaVentana = new(false);
            using ManualResetEventSlim seguir = new(false);
            using CancellationTokenSource plazoVentana = new(TimeSpan.FromSeconds(10));
            await using TransporteStdio transporte = new(entrada.Reader.AsStream(), salida, llegadas, null)
            {
                AntesDeEscribirRespuestaPrueba = _ =>
                {
                    enLaVentana.Set();
                    seguir.Wait(plazoVentana.Token);
                }
            };
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"pwd\"}}";
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Linea(7, "ssh_exec", exec) + "\n"), plazo.Token);
            _ = await transporte.MessageReader.ReadAsync(plazo.Token);

            // Act: sale la respuesta de X; en la ventana llegan X' (id 7) y un ping de marca.
            Task respuesta = Task.Run(() => transporte.SendMessageAsync(new JsonRpcResponse { Id = new RequestId(7), Result = new JsonObject() }, plazo.Token));
            _ = enLaVentana.Wait(TimeSpan.FromSeconds(10));
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Linea(7, "ssh_exec", exec) + "\n" + LineaPingMarca + "\n"), plazo.Token);
            JsonRpcMessage trasLaReutilizacion = await transporte.MessageReader.ReadAsync(plazo.Token);
            int anotadas = llegadas.Pendientes;
            seguir.Set();
            await respuesta.WaitAsync(TimeSpan.FromSeconds(10));
            await entrada.Writer.CompleteAsync();

            // Assert
            _ = trasLaReutilizacion.Should().BeOfType<JsonRpcRequest>().Which.Method.Should().Be("ping", "X' llegó antes de que saliera la respuesta de X: se rechaza");
            _ = anotadas.Should().Be(0, "X' no se anota: ninguna respuesta de X puede terminar su llegada");
            _ = Rechazos(salida).Should().ContainSingle();
        }
    }
}
