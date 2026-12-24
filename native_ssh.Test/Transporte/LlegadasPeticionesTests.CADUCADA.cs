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
    // Una llegada que no pasa por el filtro no caduca por tiempo: sigue anotada, y su id en vuelo en el transporte, hasta que
    // sale su respuesta. Una petición que reutiliza el id antes se rechaza con -32600 sin anotarla, y la respuesta de la
    // primera suelta la llegada de la primera. Antes la llegada caducaba a los 10 s (y, antes aún, el transporte daba entonces
    // el id por libre aunque su respuesta no hubiera salido).
    public sealed partial class LlegadasPeticionesTests
    {
        [Fact]
        public async Task LlegadaQueNoLlegaAlFiltro_SuIdSigueEnVueloYSuLlegadaAnotadaHastaQueSaleSuRespuesta()
        {
            // Arrange
            const string PingMarca = "{\"jsonrpc\":\"2.0\",\"id\":99,\"method\":\"ping\"}";
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            Pipe entrada = new();
            MemoryStream salida = new();
            await using TransporteStdio transporte = new(entrada.Reader.AsStream(), salida, llegadas, null);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"pwd\"}}";
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Linea(7, "ssh_exec", exec) + "\n"), plazo.Token);
            _ = await transporte.MessageReader.ReadAsync(plazo.Token);
            reloj.Disparar();
            int anotadasTrasDisparar = llegadas.Pendientes;

            // Act: X' (id 7) con la llegada de X sin empezar y su respuesta sin salir, con un ping de marca detrás; después, la
            // respuesta de X y X''.
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Linea(7, "ssh_exec", exec) + "\n" + PingMarca + "\n"), plazo.Token);
            JsonRpcMessage trasLaReutilizacion = await transporte.MessageReader.ReadAsync(plazo.Token);
            int anotadasTrasLaReutilizacion = llegadas.Pendientes;
            await transporte.SendMessageAsync(new JsonRpcResponse { Id = new RequestId(7), Result = new JsonObject() }, plazo.Token);
            int anotadasTrasLaRespuesta = llegadas.Pendientes;
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Linea(7, "ssh_exec", exec) + "\n"), plazo.Token);
            JsonRpcMessage trasLaRespuesta = await transporte.MessageReader.ReadAsync(plazo.Token);
            await entrada.Writer.CompleteAsync();
            string[] rechazos = [.. Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(r => JsonNode.Parse(r)!["error"] is not null)];

            // Assert
            _ = anotadasTrasDisparar.Should().Be(1, "la llegada de X no caduca por tiempo");
            _ = trasLaReutilizacion.Should().BeOfType<JsonRpcRequest>().Which.Method.Should().Be("ping", "X' no se entrega: el id de X sigue en vuelo hasta su respuesta");
            _ = anotadasTrasLaReutilizacion.Should().Be(1, "X' no se anota, y la de X sigue");
            _ = anotadasTrasLaRespuesta.Should().Be(0, "la respuesta de X suelta su llegada");
            _ = rechazos.Should().ContainSingle();
            JsonNode rechazo = JsonNode.Parse(rechazos[0])!;
            _ = (rechazo["id"]!.GetValue<int>(), rechazo["error"]!["code"]!.GetValue<int>()).Should().Be((7, (int)McpErrorCode.InvalidRequest));
            _ = trasLaRespuesta.Should().BeOfType<JsonRpcRequest>().Which.Id.ToString().Should().Be("7", "después de la respuesta, el id se puede reutilizar");
        }
    }
}
