using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Por el binario y stdio, la reutilización de un id en cuanto llega su respuesta: el id deja de estar en vuelo justo antes
    // de escribirse la respuesta, así que quien lo reutiliza al recibirla nunca se encuentra con un rechazo (-32600), sea un
    // tools/call o un ping. 200 rondas: un ssh_status con el id k; al llegar su respuesta, un ping con k; al llegar la del ping,
    // otro ssh_status con k (400 reutilizaciones). Sin servidor SSH: ssh_status sin destino no conecta.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class IdReutilizadoBinarioTests
    {
        private static string Estado(int id) =>
            $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_status\",\"arguments\":{{}}}}}}";

        [Fact]
        public async Task IdReutilizadoEnCuantoLlegaSuRespuesta_NuncaSeRechaza()
        {
            // Arrange
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>());
            List<string> distintas = [];
            int respuestas = 0;

            // Act
            for (int ronda = 0; ronda < 200; ronda++)
            {
                int id = 5000 + ronda;
                foreach (string linea in (string[])[Estado(id), $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"ping\"}}", Estado(id)])
                {
                    JsonNode respuesta = await cliente.EnviarLineaAsync(linea);
                    respuestas++;
                    if (respuesta["error"] is not null || respuesta["result"] is null || respuesta["id"]?.GetValue<int>() != id)
                        distintas.Add(respuesta.ToJsonString());
                }
            }

            _ = await cliente.TerminarAsync();

            // Assert
            _ = respuestas.Should().Be(600);
            _ = distintas.Should().BeEmpty("el id ya no estaba en vuelo cuando llegó su respuesta");
        }
    }
}
