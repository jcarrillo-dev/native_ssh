using System.Linq;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Una línea de más de MaxBytesLinea se descarta sin leerla y cuenta como una llegada desconocida que termina al rechazarla,
    // como las demás líneas que el transporte rechaza antes de anotarlas: lo que empezó a llegar con ella en curso (en la misma
    // lectura que su final) y depende del directorio falla sin enviar nada. Antes se fechaba después del rechazo, aunque
    // llegó en la última lectura del descarte, y corría.
    public sealed partial class TransporteStdioTests
    {
        [Fact]
        public async Task LineaDescartadaPorGrande_LoQueDependeDelDirectorioYLlegaEnSuUltimaLecturaFallaCerrado()
        {
            // Arrange: la línea enorme (un ssh_write_file de más de MaxBytesLinea) y, en la misma lectura que su '\n' (en trozos
            // de 1 MiB, que no acaban en ese '\n'), un ssh_exec.
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"pwd\"}}";
            byte[] enorme = [.. Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":41,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"contenido\":\""), .. Enumerable.Repeat((byte)'a', TransporteStdio.MaxBytesLinea), .. Encoding.UTF8.GetBytes("\"}}}\n")];
            byte[] detras = Encoding.UTF8.GetBytes(Linea(42, "ssh_exec", exec) + "\n");
            _ = (enorme.Length % (1 << 20)).Should().BeGreaterThan(0, "el '\\n' de la línea enorme no cae al final de un trozo");

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream _) = await LeerTodoAsync([.. enorme, .. detras], 1 << 20, llegadas);
            await using TransporteStdio dispuesto = transporte;
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CallToolResult resultado = await llegadas.Filtro(LlegadasPeticionesTests.Inmediato(execLlamado))(LlegadasPeticionesTests.Contexto(new RequestId(42), "ssh_exec", exec), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = mensajes.Should().ContainSingle().Which.Should().BeOfType<JsonRpcRequest>().Which.Id.ToString().Should().Be("42");
            _ = resultado.IsError.Should().BeTrue();
            _ = ((TextContentBlock)resultado.Content[0]).Text.Should().StartWith("No se ha enviado nada: una llamada lanzada antes que esta no se pudo leer");
            _ = execLlamado.Task.IsCompleted.Should().BeFalse();
        }
    }
}
