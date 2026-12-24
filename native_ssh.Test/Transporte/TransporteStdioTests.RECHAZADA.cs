using System.IO.Pipelines;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Una línea que el transporte rechaza antes de anotarla (aquí por su forma: un 'name' que no es texto, con 'destino' y
    // 'ruta') no se puede leer como llamada y podía ser un ssh_set_cwd: cuenta como una llegada desconocida que termina al
    // rechazarla, como una que llega al SDK y este rechaza. Lo que depende del directorio y empezó a llegar con ella en curso
    // falla sin enviar nada; lo que llega cuando ya respondió, no. Antes no quedaba rastro y lo de detrás corría en el
    // directorio anterior (medido con el binario: 20 de 20).
    public sealed partial class TransporteStdioTests
    {
        private static string LineaConNombreNumerico(int id) =>
            $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/call\",\"params\":{{\"name\":7,\"arguments\":{{\"destino\":\"{Destino}\",\"ruta\":\"/srv/b\"}}}}}}";

        [Fact]
        public async Task LineaRechazadaAntesDeAnotarla_LoQueDependeDelDirectorioYLlegaConEllaFallaCerrado()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"pwd\"}}";
            string texto = LineaConNombreNumerico(5) + "\n" + Linea(6, "ssh_exec", exec) + "\n";

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 64 * 1024, llegadas);
            await using TransporteStdio dispuesto = transporte;
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CallToolResult resultado = await llegadas.Filtro(LlegadasPeticionesTests.Inmediato(execLlamado))(LlegadasPeticionesTests.Contexto(new RequestId(6), "ssh_exec", exec), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = mensajes.Should().ContainSingle().Which.Should().BeOfType<JsonRpcRequest>().Which.Id.ToString().Should().Be("6");
            _ = respuestas.Should().ContainSingle();
            JsonNode rechazo = JsonNode.Parse(respuestas[0])!;
            _ = rechazo["id"]!.GetValue<int>().Should().Be(5);
            _ = rechazo["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.InvalidRequest);
            _ = resultado.IsError.Should().BeTrue();
            _ = ((TextContentBlock)resultado.Content[0]).Text.Should().StartWith("No se ha enviado nada: una llamada lanzada antes que esta no se pudo leer");
            _ = execLlamado.Task.IsCompleted.Should().BeFalse();
        }

        // El control: lo que llega cuando el rechazo ya salió no espera a nada y corre.
        [Fact]
        public async Task LineaRechazadaAntesDeAnotarla_LoQueLlegaCuandoYaRespondioNoLaEspera()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Pipe entrada = new();
            MemoryStream salida = new();
            await using TransporteStdio transporte = new(entrada.Reader.AsStream(), salida, llegadas, null);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"pwd\"}}";

            // Act
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(LineaConNombreNumerico(5) + "\n"), plazo.Token);
            await EsperasPrueba.EsperarHastaAsync(() => salida.Length > 0, TimeSpan.FromSeconds(10));
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(Linea(6, "ssh_exec", exec) + "\n"), plazo.Token);
            JsonRpcMessage entregado = await transporte.MessageReader.ReadAsync(plazo.Token);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CallToolResult resultado = await llegadas.Filtro(LlegadasPeticionesTests.Inmediato(execLlamado))(LlegadasPeticionesTests.Contexto(new RequestId(6), "ssh_exec", exec), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await entrada.Writer.CompleteAsync();

            // Assert
            _ = entregado.Should().BeOfType<JsonRpcRequest>().Which.Id.ToString().Should().Be("6");
            _ = resultado.IsError.Should().NotBe(true);
            _ = execLlamado.Task.IsCompleted.Should().BeTrue();
        }
    }
}
