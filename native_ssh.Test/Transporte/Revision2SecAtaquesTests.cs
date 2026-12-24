using NativeSsh.Test.Utilidades;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // El apartado del transporte era global y se buscaba solo por el id de la petición. Por HTTP
    // (modo sin estado: cada cliente numera sus ids desde 1) dos peticiones de clientes distintos llevan el mismo id.
    public sealed class Revision2SecAtaquesTests
    {
        private static readonly McpServer Servidor = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        private static byte[] Linea(string argumentos) =>
            Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"ssh_input\",\"arguments\":" + argumentos + "}}");

        private static JsonRpcRequest Peticion(string argumentos) =>
            new() { Id = new RequestId(5), Method = RequestMethods.ToolsCall, Params = JsonNode.Parse("{\"name\":\"ssh_input\",\"arguments\":" + argumentos + "}") };

        // La petición Y (sin secreto, mismo id) se lleva en su llamada el secreto apartado para X: ssh_input lo envía a SU
        // comando (medido con el binario: sonda h_sesiones, «PY recibió la A de X»).
        [Fact]
        public async Task OtraPeticionSinSecretoConElMismoId_NoRecibeElSecretoDeX()
        {
            // Arrange
            SecretosEntrantes secretos = new();
            _ = secretos.Apartar(Linea("{\"id\":\"px\",\"texto\":\"QZSECRETOX\",\"secreto\":true}"));
            JsonRpcRequest peticionY = Peticion("{\"id\":\"py\",\"texto\":\"y\"}");
            string? visto = null;
            Task Siguiente(MessageContext c, CancellationToken _)
            {
                SecretoApartado? apartado = FiltroSecretos.Obtener(c.Items);
                visto = apartado is null ? null : Encoding.UTF8.GetString(apartado.Bytes);
                return Task.CompletedTask;
            }

            // Act
            await FiltroSecretos.Filtro(Siguiente, secretos)(new MessageContext(Servidor, peticionY), default);

            // Assert
            _ = visto.Should().BeNull("la llamada de Y no llevaba secreto");
        }

        // Al terminar la petición HTTP de Y (sin secreto, mismo id), FiltroEntradaHttp descartaba por ese id y ponía a cero
        // el apartado de X: X enviaba "" (medido: «lector X=vacio»). Ahora cada petición pone a cero solo lo suyo.
        [Fact]
        public void TerminarUnaPeticionSinSecretoConElMismoId_NoBorraElSecretoDeOtra()
        {
            // Arrange
            SecretoRetenido? deX = SecretosEntrantes.Extraer(Linea("{\"id\":\"px\",\"texto\":\"QZSECRETOX\",\"secreto\":true}"));
            SecretoRetenido? deY = SecretosEntrantes.Extraer(Linea("{\"id\":\"py\",\"texto\":\"y\"}"));
            SecretosEntrantes secretos = new();

            // Act (lo que hace FiltroEntradaHttp al terminar la petición de Y, y después la llamada de X)
            deY?.Rechazar(SecretosEntrantes.MensajeIdRepetido);
            SecretoApartado? apartado = secretos.Tomar(new Dictionary<string, object?> { [SecretosEntrantes.ClaveItems] = deX }, new RequestId(5));

            // Assert
            _ = deY.Should().BeNull();
            _ = apartado!.Rechazo.Should().BeNull();
            _ = Encoding.UTF8.GetString(apartado.Bytes).Should().Be("QZSECRETOX");
        }

        // Las dos de arriba, por HTTP: el apartado de cada petición viaja en su flujo asíncrono (ActualHttp); dos peticiones con el mismo id
        // a la vez, cada llamada toma SOLO el suyo.
        [Fact]
        public async Task DosPeticionesHttpConElMismoId_CadaUnaTomaElSuyo()
        {
            // Arrange
            SecretosEntrantes secretos = new();
            TaskCompletionSource ambasApartadas = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int apartadas = 0;
            async Task<string?> PeticionAsync(string argumentos)
            {
                await Task.Yield();
                SecretosEntrantes.ActualHttp.Value = SecretosEntrantes.Extraer(Linea(argumentos));
                if (Interlocked.Increment(ref apartadas) == 2)
                    ambasApartadas.SetResult();
                await ambasApartadas.Task.WaitAsync(EsperasPrueba.LimiteShell);
                SecretoApartado? apartado = secretos.Tomar(null, new RequestId(5));
                return apartado is null ? null : Encoding.UTF8.GetString(apartado.Bytes);
            }

            // Act
            Task<string?> x = PeticionAsync("{\"id\":\"px\",\"texto\":\"QZSECRETOX\",\"secreto\":true}");
            Task<string?> y = PeticionAsync("{\"id\":\"py\",\"texto\":\"y\"}");

            // Assert: las dos a la vez, con plazo (si una falla, se ve su fallo sin esperar a la otra para siempre).
            string?[] tomados = await Task.WhenAll(x, y).WaitAsync(EsperasPrueba.LimiteShell);
            _ = tomados[0].Should().Be("QZSECRETOX");
            _ = tomados[1].Should().BeNull();
        }
    }
}
