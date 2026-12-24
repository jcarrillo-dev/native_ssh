using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // El filtro de mensaje entrante que aparta el texto de ssh_input con secreto=true antes de que el SDK lo copie.
    public sealed partial class FiltroSecretosTests
    {
        private static readonly McpServer Servidor = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        private static JsonRpcRequest Mensaje(string argumentos, string herramienta = "ssh_input") =>
            (JsonRpcRequest)JsonSerializer.Deserialize(Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{{\"name\":\"{herramienta}\",\"arguments\":{argumentos}}}}}"), McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)))!;

        private static JsonObject Argumentos(JsonRpcRequest mensaje) => (JsonObject)((JsonObject)mensaje.Params!)["arguments"]!;

        // La copia del texto que trae el mensaje (la copia P del SDK), antes de que el filtro la toque.
        private static JsonElement Original(JsonRpcRequest mensaje)
        {
            _ = ((JsonValue)Argumentos(mensaje)["texto"]!).TryGetValue(out JsonElement elemento);
            return elemento;
        }

        private static bool IsACero(JsonElement elemento) => JsonMarshal.GetRawUtf8Value(elemento)[1..^1].IndexOfAnyExcept((byte)0) < 0;

        // Con secreto=true: el texto sale sin escapes en el apartado, en el mensaje queda "" y la copia P queda a cero (sin
        // las comillas). El resto de los argumentos no cambia.
        [Theory]
        [InlineData("\"cla\\\"ve\\\\x\\u00e9ñ€\"", "cla\"ve\\xéñ€")]
        [InlineData("\"\"", "")]
        [InlineData("\"\\ud83d\\ude00 ok\"", "😀 ok")]
        public void ConSecreto_ApartaElTextoYBorraLaCopiaDelMensaje(string textoJson, string esperado)
        {
            // Arrange
            JsonRpcRequest mensaje = Mensaje($"{{\"id\":\"abc\",\"texto\":{textoJson},\"secreto\":true,\"enter\":false}}");
            JsonElement original = Original(mensaje);

            // Act
            SecretoApartado? apartado = FiltroSecretos.Apartar(mensaje);

            // Assert
            _ = apartado.Should().NotBeNull();
            _ = apartado!.Rechazo.Should().BeNull();
            _ = Encoding.UTF8.GetString(apartado.Bytes).Should().Be(esperado);
            _ = Argumentos(mensaje)["texto"]!.GetValue<string>().Should().BeEmpty();
            _ = Argumentos(mensaje)["id"]!.GetValue<string>().Should().Be("abc");
            _ = Argumentos(mensaje)["enter"]!.GetValue<bool>().Should().BeFalse();
            _ = IsACero(original).Should().BeTrue();
        }

        // Sin secreto=true (false o ausente, también en otra herramienta) o con un texto null, el mensaje no se toca.
        [Theory]
        [InlineData("{\"id\":\"a\",\"texto\":\"hola\",\"secreto\":false}", "ssh_input")]
        [InlineData("{\"id\":\"a\",\"texto\":\"hola\"}", "ssh_input")]
        [InlineData("{\"id\":\"a\",\"texto\":null,\"secreto\":true}", "ssh_input")]
        [InlineData("{\"id\":\"a\",\"texto\":\"hola\",\"secreto\":false}", "ssh_exec")]
        public void SinSecretoOTextoNull_NoTocaElMensaje(string argumentos, string herramienta)
        {
            // Arrange
            JsonRpcRequest mensaje = Mensaje(argumentos, herramienta);
            string antes = mensaje.Params!.ToJsonString();

            // Act
            SecretoApartado? apartado = FiltroSecretos.Apartar(mensaje);

            // Assert
            _ = apartado.Should().BeNull();
            _ = mensaje.Params!.ToJsonString().Should().Be(antes);
        }

        // Los bytes de 'params' tal como llegaron (la copia P), sin materializar nada.
        private static ReadOnlySpan<byte> Crudo(JsonRpcRequest mensaje) => JsonMarshal.GetRawUtf8Value(FiltroSecretos.ElementoDe((JsonObject)mensaje.Params!)!.Value);

        // Con 'secreto' de un tipo que no es booleano ("true" como texto, 1, null): el texto no llega a ninguna parte (pasa a
        // "", y el validador rechaza 'secreto' con su mensaje de siempre) y la copia P queda a cero.
        [Theory]
        [InlineData("\"true\"")]
        [InlineData("1")]
        [InlineData("null")]
        public void ConSecretoDeOtroTipo_QuitaElTextoYBorraLaCopia(string secreto)
        {
            // Arrange
            JsonRpcRequest mensaje = Mensaje($"{{\"id\":\"a\",\"texto\":\"QZSECRETO\",\"secreto\":{secreto}}}");
            ReadOnlySpan<byte> crudo = Crudo(mensaje);

            // Act
            SecretoApartado? apartado = FiltroSecretos.Apartar(mensaje);

            // Assert
            _ = apartado.Should().BeNull();
            _ = crudo.IndexOf("QZSECRETO"u8).Should().Be(-1);
            _ = Argumentos(mensaje)["texto"]!.GetValue<string>().Should().BeEmpty();
            _ = (Argumentos(mensaje)["secreto"]?.ToJsonString() ?? "null").Should().Be(secreto);
        }

        // Nombres repetidos en los argumentos ('texto', 'secreto' u otro): no se sabe cuál usaría el SDK sin dejar copias; se
        // rechaza (el texto no llega a la herramienta) y todos los 'texto' de la copia P quedan a cero.
        [Theory]
        [InlineData("{\"id\":\"a\",\"texto\":\"QZUNO\",\"texto\":\"QZSECRETO\",\"secreto\":true}")]
        [InlineData("{\"id\":\"a\",\"texto\":\"QZUNO\",\"secreto\":true,\"secreto\":false,\"texto\":\"QZSECRETO\"}")]
        [InlineData("{\"id\":\"a\",\"id\":\"b\",\"texto\":\"QZSECRETO\",\"secreto\":true}")]
        [InlineData("{\"id\":\"a\",\"texto\":\"QZSECRETO\",\"texto\":\"QZUNO\"}")]
        public void ArgumentosRepetidos_SeRechazaYBorraLaCopia(string argumentos)
        {
            // Arrange
            JsonRpcRequest mensaje = Mensaje(argumentos);
            ReadOnlySpan<byte> crudo = Crudo(mensaje);

            // Act
            SecretoApartado? apartado = FiltroSecretos.Apartar(mensaje);

            // Assert
            _ = apartado!.Rechazo.Should().Be(FiltroSecretos.MensajeArgumentosRepetidos);
            _ = apartado.Bytes.IsEmpty.Should().BeTrue();
            _ = crudo.IndexOf("QZSECRETO"u8).Should().Be(-1);
            _ = crudo.IndexOf("QZUNO"u8).Should().Be(-1);
            _ = mensaje.Params!.ToJsonString().Should().NotContain("QZ");
        }

        // Sin distinguir mayúsculas, como el JsonObject del SDK: "Texto", "SECRETO" o "Arguments" son 'texto', 'secreto' y
        // 'arguments'. Antes, con "Secreto":true el texto pasaba como uno normal (copias W, E y S en el SDK) y con "Texto" no se
        // apartaba ni se borraba.
        [Theory]
        [InlineData("{\"id\":\"a\",\"Texto\":\"QZSECRETO\",\"secreto\":true}")]
        [InlineData("{\"id\":\"a\",\"texto\":\"QZSECRETO\",\"Secreto\":true}")]
        [InlineData("{\"id\":\"a\",\"TEXTO\":\"QZSECRETO\",\"SECRETO\":true}")]
        [InlineData("{\"id\":\"a\",\"T\\u0065xto\":\"QZSECRETO\",\"secreto\":true}")]
        public void NombresConMayusculas_SeApartaYSeBorraLaCopia(string argumentos)
        {
            // Arrange
            JsonRpcRequest mensaje = Mensaje(argumentos);
            ReadOnlySpan<byte> crudo = Crudo(mensaje);

            // Act
            SecretoApartado? apartado = FiltroSecretos.Apartar(mensaje);

            // Assert
            _ = apartado.Should().NotBeNull();
            _ = apartado!.Rechazo.Should().BeNull();
            _ = Encoding.UTF8.GetString(apartado.Bytes).Should().Be("QZSECRETO");
            _ = crudo.IndexOf("QZSECRETO"u8).Should().Be(-1);
        }

        // Con secreto=true, un 'texto' que no es una cadena (un PIN sin comillas, una lista) se rechaza, queda a cero en la copia
        // P y no llega al validador (que lo repetía en su mensaje de error: «'texto' llegó como número (987654321)»).
        [Theory]
        [InlineData("987654321", "987654321")]
        [InlineData("[\"QZSECRETO\"]", "QZSECRETO")]
        [InlineData("{\"a\":\"QZSECRETO\"}", "QZSECRETO")]
        public void ConSecretoYTextoQueNoEsCadena_SeRechazaYBorraLaCopia(string texto, string patron)
        {
            // Arrange
            JsonRpcRequest mensaje = Mensaje($"{{\"id\":\"a\",\"texto\":{texto},\"secreto\":true}}");
            ReadOnlySpan<byte> crudo = Crudo(mensaje);

            // Act
            SecretoApartado? apartado = FiltroSecretos.Apartar(mensaje);

            // Assert
            _ = apartado!.Rechazo.Should().NotBeNull().And.NotContain(patron);
            _ = crudo.IndexOf(Encoding.UTF8.GetBytes(patron)).Should().Be(-1);
            _ = Argumentos(mensaje)["texto"]!.GetValue<string>().Should().BeEmpty();
        }

        // Con 'secreto' de otro tipo y un 'texto' que no es cadena: igual, a cero y fuera del mensaje (el validador rechaza
        // 'secreto' con su mensaje, sin el valor del texto).
        [Fact]
        public void ConSecretoDeOtroTipoYTextoNumero_QuitaElTextoYBorraLaCopia()
        {
            // Arrange
            JsonRpcRequest mensaje = Mensaje("{\"id\":\"a\",\"texto\":987654321,\"secreto\":\"si\"}");
            ReadOnlySpan<byte> crudo = Crudo(mensaje);

            // Act
            SecretoApartado? apartado = FiltroSecretos.Apartar(mensaje);

            // Assert
            _ = apartado.Should().BeNull();
            _ = crudo.IndexOf("987654321"u8).Should().Be(-1);
            _ = Argumentos(mensaje)["texto"]!.GetValue<string>().Should().BeEmpty();
        }

        // Un nombre repetido en 'params' (no llega por los transportes, que lo rechazan antes): no se sabe qué herramienta es
        // ni qué haría el SDK; los 'texto' de todos los 'arguments' quedan a cero y la petición entera se rechaza (fallo
        // cerrado: la excepción sale del filtro y el SDK no ejecuta ninguna herramienta).
        [Fact]
        public void NombreRepetidoEnParams_SeRechazaYBorraLaCopia()
        {
            // Arrange
            JsonObject parametros = JsonNode.Parse("{\"name\":\"ssh_input\",\"arguments\":{\"id\":\"a\",\"texto\":\"QZUNO\",\"secreto\":true},\"arguments\":{\"id\":\"a\",\"texto\":\"QZSECRETO\",\"secreto\":true}}")!.AsObject();
            JsonRpcRequest mensaje = new() { Id = new RequestId(1), Method = RequestMethods.ToolsCall, Params = parametros };
            ReadOnlySpan<byte> crudo = Crudo(mensaje);

            // Act
            Exception? error = Record.Exception(() => FiltroSecretos.Apartar(mensaje));

            // Assert
            _ = error.Should().BeOfType<McpProtocolException>();
            _ = crudo.IndexOf("QZSECRETO"u8).Should().Be(-1);
            _ = crudo.IndexOf("QZUNO"u8).Should().Be(-1);
        }

        // Un argumento con un nombre que no se puede decodificar (un escape \ud800 suelto), sin nada repetido: Apartar no lanza
        // fuera de su finally (antes, JsonProperty.NameEquals o materializar los argumentos lanzaban y la copia P quedaba sin
        // borrar); la llamada se rechaza y la copia P queda a cero.
        [Theory]
        [InlineData("{\"\\ud800\\ud800\":0,\"id\":\"a\",\"texto\":\"QZSECRETO\",\"secreto\":true}")]
        [InlineData("{\"id\":\"a\",\"texto\":\"QZSECRETO\",\"\\udc00\":1,\"secreto\":true}")]
        [InlineData("{\"id\":\"a\",\"t\\u0065xto\":\"QZSECRETO\",\"secreto\":true,\"\\ud800\":0}")]
        [InlineData("{\"x\\ud800\":1,\"id\":\"s1\",\"texto\":\"QZSECRETO\",\"secreto\":true}")]
        [InlineData("{\"\\ud800\":1,\"id\":\"s1\",\"texto\":\"QZSECRETO\",\"secreto\":true}")]
        [InlineData("{\"id\":\"s1\",\"ID\":\"s2\",\"texto\":\"QZSECRETO\",\"secreto\":true}")]
        public void ArgumentoConNombreQueNoSePuedeDecodificar_SeRechazaSinLanzarYBorraLaCopia(string argumentos)
        {
            // Arrange
            JsonRpcRequest mensaje = Mensaje(argumentos);
            ReadOnlySpan<byte> crudo = Crudo(mensaje);
            _ = crudo.IndexOf("QZSECRETO"u8).Should().BeGreaterThan(0);
            SecretoApartado? apartado = null;

            // Act
            Exception? error = Record.Exception(() => apartado = FiltroSecretos.Apartar(mensaje));

            // Assert
            _ = error.Should().BeNull();
            _ = apartado!.Rechazo.Should().NotBeNull();
            _ = apartado.Bytes.IsEmpty.Should().BeTrue();
            _ = crudo.IndexOf("QZSECRETO"u8).Should().Be(-1);
        }

        // Un 'name' con un \ud800 suelto: no se sabe qué herramienta es; los 'texto' de 'params' quedan a cero y la llamada se
        // rechaza (sin lanzar fuera del filtro con la copia sin borrar).
        [Fact]
        public void NombreDeHerramientaQueNoSePuedeDecodificar_SeRechazaYBorraLaCopia()
        {
            // Arrange
            JsonRpcRequest mensaje = Mensaje("{\"id\":\"s1\",\"texto\":\"QZSECRETO\",\"secreto\":true}", "\\ud800");
            ReadOnlySpan<byte> crudo = Crudo(mensaje);

            // Act
            SecretoApartado? apartado = null;
            Exception? error = Record.Exception(() => apartado = FiltroSecretos.Apartar(mensaje));

            // Assert
            _ = error.Should().BeNull();
            _ = apartado!.Rechazo.Should().NotBeNull();
            _ = crudo.IndexOf("QZSECRETO"u8).Should().Be(-1);
        }

        // El campo privado de System.Text.Json que se lee con UnsafeAccessor existe y es el JsonElement del objeto sin
        // materializar (si cambiara de nombre, MissingFieldException).
        [Fact]
        public void ElementoDe_EsElJsonElementDelObjetoSinMaterializar()
        {
            // Arrange
            JsonObject objeto = JsonNode.Parse("{\"a\":1}")!.AsObject();

            // Act
            JsonElement? antes = FiltroSecretos.ElementoDe(objeto);
            _ = objeto["a"];
            JsonElement? despues = FiltroSecretos.ElementoDe(objeto);

            // Assert
            _ = antes!.Value.GetRawText().Should().Be("{\"a\":1}");
            _ = despues.Should().BeNull();
        }

        // Un escape que no es UTF-16 válido (el SDK tampoco lo admite): se rechaza y la copia del mensaje queda a cero.
        [Fact]
        public void EscapeNoValido_SeRechazaYBorraLaCopia()
        {
            // Arrange
            JsonRpcRequest mensaje = Mensaje("{\"id\":\"a\",\"texto\":\"SECRETO\\ud800\",\"secreto\":true}");
            JsonElement original = Original(mensaje);

            // Act
            SecretoApartado? apartado = FiltroSecretos.Apartar(mensaje);

            // Assert
            _ = apartado!.Rechazo.Should().Be(FiltroSecretos.MensajeTextoNoValido);
            _ = IsACero(original).Should().BeTrue();
            _ = Argumentos(mensaje)["texto"]!.GetValue<string>().Should().BeEmpty();
        }

        // El apartado llega a la herramienta por los Items y se pone a cero al terminar la llamada, también si falla.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Filtro_DaElApartadoALaLlamadaYLoBorraAlTerminar(bool isFalla)
        {
            // Arrange
            JsonRpcRequest mensaje = Mensaje("{\"id\":\"a\",\"texto\":\"SECRETO\",\"secreto\":true}");
            MessageContext contexto = new(Servidor, mensaje);
            SecretoApartado? visto = null;
            string? dentro = null;
            Task Siguiente(MessageContext c, CancellationToken _)
            {
                visto = FiltroSecretos.Obtener(c.Items);
                dentro = Encoding.UTF8.GetString(visto!.Bytes);
                return isFalla ? throw new InvalidOperationException("falla") : Task.CompletedTask;
            }

            // Act
            Func<Task> llamada = () => FiltroSecretos.Filtro(Siguiente)(contexto, default);

            // Assert
            if (isFalla)
                _ = await llamada.Should().ThrowAsync<InvalidOperationException>();
            else
                await llamada();
            _ = dentro.Should().Be("SECRETO");
            _ = visto!.Bytes.IndexOfAnyExcept((byte)0).Should().Be(-1);
        }
    }
}
