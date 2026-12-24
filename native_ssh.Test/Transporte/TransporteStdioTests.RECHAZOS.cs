using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Lo que el transporte rechaza o no puede apartar no lo desconecta ni toca lo de otras peticiones.
    public sealed partial class TransporteStdioTests
    {
        private static async Task<(List<JsonRpcMessage> Mensajes, string[] Respuestas)> LeerConSecretosAsync(string texto, SecretosEntrantes secretos, LlegadasPeticiones? llegadas)
        {
            MemoryStream salida = new();
            await using TransporteStdio transporte = new(new EntradaEnTrozosStream(Encoding.UTF8.GetBytes(texto), 11), salida, llegadas, null, secretos);
            List<JsonRpcMessage> mensajes = [];
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);
            return (mensajes, Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }

        // Un ssh_input con secreto y un 'texto' de un byte desconectaba el transporte (CopyTo lanzaba en SecretosEntrantes
        // y la excepción salía de la lectura): el mensaje siguiente no llegaba nunca. Ahora el mensaje llega sin el valor y el
        // siguiente también.
        [Theory]
        [InlineData("true")]
        [InlineData("\"true\"")]
        [InlineData("1")]
        public async Task SshInputConTextoDeUnByte_NoDesconectaYElSiguienteLlega(string secreto)
        {
            // Arrange
            string texto = Linea(2, "ssh_input", "{\"id\":\"x\",\"texto\":7,\"secreto\":" + secreto + "}") + "\n" + Linea(3, "ssh_status", "{}") + "\n";

            // Act
            (List<JsonRpcMessage> mensajes, string[] _) = await LeerConSecretosAsync(texto, new SecretosEntrantes(), null);

            // Assert
            _ = mensajes.Select(m => ((JsonRpcRequest)m).Id.ToString()).Should().Equal("2", "3");
        }

        // El transporte responde con su propio error a una línea que rechaza (aquí, que no es un mensaje) aunque lleve el id
        // de una petición en vuelo. Esa respuesta no es la de la petición en vuelo: su secreto se lo sigue llevando su llamada y
        // la llegada de un ssh_set_cwd en vuelo no se da por terminada.
        [Fact]
        public async Task LineaRechazadaConElIdDeUnaPeticionEnVuelo_NoTocaSuSecretoNiSuLlegada()
        {
            // Arrange
            SecretosEntrantes secretos = new();
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string texto = Linea(5, "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}") + "\n"
                + Linea(6, "ssh_input", """{"id":"x","texto":"QZSECRETO","secreto":true}""") + "\n"
                + "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":[}\n"
                + "{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"tools/call\",\"params\":[}\n";

            // Act (el transporte, vivo hasta tomar el secreto: al cerrarlo, todo lo pendiente pasa a rechazo)
            MemoryStream salida = new();
            await using TransporteStdio transporte = new(new EntradaEnTrozosStream(Encoding.UTF8.GetBytes(texto), 11), salida, llegadas, null, secretos);
            List<JsonRpcMessage> mensajes = [];
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            JsonRpcRequest entrada = mensajes.OfType<JsonRpcRequest>().Single(m => m.Id.ToString() == "6");
            SecretoApartado? apartado = secretos.Tomar(entrada.Context?.Items, entrada.Id);

            // Assert
            _ = respuestas.Select(r => JsonNode.Parse(r)!["error"]!["code"]!.GetValue<int>()).Should().Equal((int)McpErrorCode.ParseError, (int)McpErrorCode.ParseError);
            _ = apartado!.Rechazo.Should().BeNull("la respuesta del transporte a la línea rechazada no es la de la llamada 6");
            _ = Encoding.UTF8.GetString(apartado.Bytes).Should().Be("QZSECRETO");
            _ = llegadas.Pendientes.Should().Be(2, "la llegada del ssh_set_cwd 5 sigue sin terminar (y la del ssh_input 6)");
        }
    }
}
