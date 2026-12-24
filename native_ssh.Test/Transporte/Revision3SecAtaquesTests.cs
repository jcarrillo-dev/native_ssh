using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Por stdio, un mensaje con 'params' de ssh_input y secreto=true que el SDK no trata como una
    // petición (una respuesta o un error del cliente: lleva 'result' o 'error' y no 'method') se aparta y se anota por su id,
    // pero el SDK nunca responde a ese id: el apartado (array fijado con el secreto) se queda en _porId hasta que otra petición
    // con el mismo id se responda o se cierre el transporte (medido con el binario: sonda i_resp_params, 1 copia de A en
    // reposo tras 20 ssh_exec).
    public sealed class Revision3SecAtaquesTests
    {
        [Theory]
        [InlineData("""{"jsonrpc":"2.0","id":9,"result":{},"params":{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}}""")]
        [InlineData("""{"jsonrpc":"2.0","id":9,"error":{"code":1,"message":"x"},"params":{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}}""")]
        public async Task MensajeQueNoEsPeticion_NoDejaElSecretoPendiente(string linea)
        {
            // Arrange
            SecretosEntrantes secretos = new();
            MemoryStream salida = new();
            TransporteStdio transporte = new(new EntradaEnTrozosStream(Encoding.UTF8.GetBytes(linea + "\n"), 7), salida, null, null, secretos);
            List<JsonRpcMessage> mensajes = [];

            // Act
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);
            int pendientes = secretos.Pendientes;
            await transporte.DisposeAsync();

            // Assert
            _ = mensajes.Should().ContainSingle().Which.Should().NotBeOfType<JsonRpcRequest>();
            _ = pendientes.Should().Be(0, "el SDK no responde a una respuesta ni a un error: nadie lo pondrá a cero");
        }

        // Lo mismo con una petición que no es tools/call (el SDK la responde, pero el apartado no es suyo) y con una línea que
        // el SDK no puede convertir en mensaje: el apartado se rechaza en el acto, a cero, y no queda pendiente.
        [Theory]
        [InlineData("""{"jsonrpc":"2.0","id":9,"method":"ping","params":{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}}""", true)]
        [InlineData("""{"jsonrpc":"2.0","id":9,"params":{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}}""", false)]
        public async Task PeticionQueNoEsToolsCallOLineaQueNoEsMensaje_NoDejaElSecretoPendiente(string linea, bool isMensaje)
        {
            // Arrange
            SecretosEntrantes secretos = new();
            MemoryStream salida = new();
            TransporteStdio transporte = new(new EntradaEnTrozosStream(Encoding.UTF8.GetBytes(linea + "\n"), 7), salida, null, null, secretos);
            List<JsonRpcMessage> mensajes = [];

            // Act
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);
            int pendientes = secretos.Pendientes;
            await transporte.DisposeAsync();

            // Assert
            _ = mensajes.Count.Should().Be(isMensaje ? 1 : 0);
            _ = pendientes.Should().Be(0);
            if (isMensaje)
                _ = mensajes[0].Context?.Items?.ContainsKey(SecretosEntrantes.ClaveItems).Should().NotBe(true, "el apartado solo se ata a un tools/call");
        }
    }
}
