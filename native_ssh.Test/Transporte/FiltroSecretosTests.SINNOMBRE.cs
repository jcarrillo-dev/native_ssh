using System.Text;
using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Segunda capa: si el transporte no apartó el texto, el filtro pone a cero el 'texto' de
    // la copia de 'params' del SDK también cuando 'name' no es ssh_input (o no está). La llamada sigue sin apartado: es una
    // herramienta desconocida, o una que no lee 'texto'.
    public sealed partial class FiltroSecretosTests
    {
        [Theory]
        [InlineData("""{"arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}""")]
        [InlineData("""{"name":"SSH_INPUT","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"texto":"QZSECRETO","secreto":"true"}}""")]
        public void ConSecretoYOtroNombreOSinNombre_BorraElTextoDeLaCopia(string parametros)
        {
            // Arrange
            JsonRpcRequest mensaje = (JsonRpcRequest)JsonSerializer.Deserialize(Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{parametros}}}"), McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)))!;
            ReadOnlySpan<byte> copia = Crudo(mensaje);

            // Act
            SecretoApartado? apartado = FiltroSecretos.Apartar(mensaje);

            // Assert
            _ = apartado.Should().BeNull();
            _ = copia.IndexOf("QZSECRETO"u8).Should().Be(-1);
        }
    }
}
