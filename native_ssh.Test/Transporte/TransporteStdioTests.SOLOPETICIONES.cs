using System.Linq;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Solo una petición deja su llegada: una notificación, una respuesta o un error del cliente con la forma de un tools/call
    // (method, id, params.name) no se anota. Una llegada sin petición no la suelta ninguna respuesta ni empieza nunca, y desde
    // que no caduca lo de detrás la esperaría sin fin. Con el SDK 2.2.0 el lector de la línea y el convertidor del SDK coinciden:
    // lo que el lector toma por un tools/call con id llega como JsonRpcRequest; la guarda del transporte no depende de ello.
    public sealed partial class TransporteStdioTests
    {
        private const string ParamsSetCwd = "{\"name\":\"ssh_set_cwd\",\"arguments\":{\"destino\":\"ana@servidor\",\"ruta\":\"/srv\"}}";

        [Theory]
        [InlineData("notificacion", "{\"jsonrpc\":\"2.0\",\"method\":\"tools/call\",\"params\":" + ParamsSetCwd + "}")]
        [InlineData("respuesta", "{\"jsonrpc\":\"2.0\",\"id\":5,\"result\":{}}")]
        [InlineData("error", "{\"jsonrpc\":\"2.0\",\"id\":5,\"error\":{\"code\":-32603,\"message\":\"x\"}}")]
        [InlineData("hibrida_result", "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":" + ParamsSetCwd + ",\"result\":{}}")]
        [InlineData("hibrida_error", "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":" + ParamsSetCwd + ",\"error\":{\"code\":1,\"message\":\"x\"}}")]
        [InlineData("result_delante", "{\"jsonrpc\":\"2.0\",\"result\":{},\"id\":5,\"method\":\"tools/call\",\"params\":" + ParamsSetCwd + "}")]
        [InlineData("id_null", "{\"jsonrpc\":\"2.0\",\"id\":null,\"method\":\"tools/call\",\"params\":" + ParamsSetCwd + "}")]
        [InlineData("id_mayusculas", "{\"jsonrpc\":\"2.0\",\"ID\":5,\"method\":\"tools/call\",\"params\":" + ParamsSetCwd + "}")]
        [InlineData("method_mayusculas", "{\"jsonrpc\":\"2.0\",\"id\":5,\"Method\":\"tools/call\",\"params\":" + ParamsSetCwd + "}")]
        [InlineData("id_escapado", "{\"jsonrpc\":\"2.0\",\"\\u0069d\":5,\"method\":\"tools/call\",\"params\":" + ParamsSetCwd + "}")]
        [InlineData("method_escapado", "{\"jsonrpc\":\"2.0\",\"id\":5,\"\\u006dethod\":\"tools/call\",\"params\":" + ParamsSetCwd + "}")]
        [InlineData("valor_escapado", "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools\\/call\",\"params\":" + ParamsSetCwd + "}")]
        [InlineData("jsonrpc_1", "{\"jsonrpc\":\"1.0\",\"id\":5,\"method\":\"tools/call\",\"params\":" + ParamsSetCwd + "}")]
        [InlineData("sin_jsonrpc", "{\"id\":5,\"method\":\"tools/call\",\"params\":" + ParamsSetCwd + "}")]
        [InlineData("id_texto_vacio", "{\"jsonrpc\":\"2.0\",\"id\":\"\",\"method\":\"tools/call\",\"params\":" + ParamsSetCwd + "}")]
        [InlineData("peticion", "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":" + ParamsSetCwd + "}")]
        public async Task SoloUnaPeticionDejaSuLlegada(string caso, string linea)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream _) = await LeerTodoAsync(Encoding.UTF8.GetBytes(linea + "\n"), 7, llegadas);
            await using TransporteStdio dispuesto = transporte;
            int peticiones = mensajes.Count(m => m is JsonRpcRequest { Method: "tools/call" });

            // Assert
            string entregados = string.Join(", ", mensajes.Select(m => m.GetType().Name));
            _ = llegadas.Pendientes.Should().Be(peticiones, $"{caso}: solo una petición entregada deja su llegada (entregados: {entregados})");
            if (caso == "peticion")
                _ = peticiones.Should().Be(1);
        }
    }
}
