using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // El transporte stdio propio (TransporteStdio): lee bytes, anota las llegadas en la misma lectura, entrega los
    // mensajes al SDK y no deja nada de las líneas en su búfer.
    public sealed partial class TransporteStdioTests
    {
        private const string Destino = "ana@servidor";

        internal static string Linea(object id, string herramienta, string argumentos) =>
            $"{{\"jsonrpc\":\"2.0\",\"id\":{JsonSerializer.Serialize(id)},\"method\":\"tools/call\",\"params\":{{\"name\":\"{herramienta}\",\"arguments\":{argumentos}}}}}";

        // Lee toda la entrada con el transporte (en trozos de 'trozo' bytes) y devuelve los mensajes entregados y lo escrito en
        // la salida; el transporte se devuelve vivo (ya desconectado: la entrada terminó) para mirar su búfer.
        internal static async Task<(TransporteStdio Transporte, List<JsonRpcMessage> Mensajes, MemoryStream Salida)> LeerTodoAsync(byte[] entrada, int trozo, LlegadasPeticiones? llegadas)
        {
            MemoryStream salida = new();
            TransporteStdio transporte = new(new EntradaEnTrozosStream(entrada, trozo), salida, llegadas, null);
            List<JsonRpcMessage> mensajes = [];
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);
            return (transporte, mensajes, salida);
        }

        // Cada línea completa se anota antes de entregarla, también partida entre lecturas, una de más de 64 KiB que no es un
        // mensaje y la última sin '\n' (al cerrarse la entrada). Antes lo hacía EntradaConLlegadasStream delante del lector del SDK.
        [Fact]
        public async Task AnotaYEntregaLasLineasAunquePartanEntreLecturas()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string texto = Linea(1, "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}") + "\n" + Linea(2, "ssh_read_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"f\"}}") + "\r\n" + new string('x', 70 * 1024) + "\n\n   \n" + Linea(3, "ssh_exec", $"{{\"destino\":\"{Destino}\"}}");

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream _) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 7, llegadas);
            await using TransporteStdio dispuesto = transporte;

            // Assert
            _ = mensajes.Select(m => ((JsonRpcRequest)m).Id.ToString()).Should().Equal("1", "2", "3");
            _ = llegadas.Pendientes.Should().Be(3, "las tres llamadas, también la última sin '\\n' al cerrarse la entrada");
        }

        // Nada de lo leído queda en el búfer del transporte: cada línea se pone a cero en cuanto se deserializa, también la que
        // hizo crecer el búfer y la que no era un mensaje.
        [Theory]
        [InlineData(1, 4096)]
        [InlineData(300 * 1024, 65536)]
        [InlineData(300 * 1024, 7777)]
        public async Task TrasEntregar_ElBuferQuedaACero(int relleno, int trozo)
        {
            // Arrange
            string secreto = "SECRETO-" + Guid.NewGuid().ToString("N");
            string texto = Linea(1, "ssh_input", $"{{\"id\":\"x{new string('r', relleno)}\",\"texto\":\"{secreto}\",\"secreto\":true}}") + "\n{no es json " + secreto + "\n";

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream _) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), trozo, new LlegadasPeticiones(TimeProvider.System));
            await using TransporteStdio dispuesto = transporte;

            // Assert
            _ = mensajes.Should().HaveCount(1);
            _ = transporte.BuferParaPruebas.IndexOfAnyExcept((byte)0).Should().Be(-1, "el búfer de entrada vuelve a cero");
            _ = transporte.BuferParaPruebas.Length.Should().BeLessThanOrEqualTo(TransporteStdio.MaxBytesRetenidos, "tras una línea grande vuelve a su tamaño");
        }

        // Como el transporte del SDK: una línea que no es un mensaje pero lleva un 'id' recuperable recibe un error de análisis
        // con ese id (el cliente no se queda esperando); sin id, no se responde (se registra). Las líneas en blanco se saltan.
        [Fact]
        public async Task LineaQueNoSeEntiende_RespondeErrorDeAnalisisConSuId()
        {
            // Arrange
            string texto = "{\"jsonrpc\":\"2.0\",\"id\":41,\"method\":\"tools/call\",\"params\":[}\n{\"jsonrpc\":\"2.0\",\"id\":\"cuarenta\",\"method\":3}\n{basura}\n  \n";

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 5, null);
            await using TransporteStdio dispuesto = transporte;
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

            // Assert
            _ = mensajes.Should().BeEmpty();
            _ = respuestas.Should().HaveCount(2);
            JsonNode primera = JsonNode.Parse(respuestas[0])!;
            _ = primera["id"]!.GetValue<int>().Should().Be(41);
            _ = primera["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.ParseError);
            _ = JsonNode.Parse(respuestas[1])!["id"]!.GetValue<string>().Should().Be("cuarenta");
        }

        // Un lote (un array JSON, que MCP no admite) o una petición con un 'id' que no es texto ni un entero (18.0, 1e3, true,
        // un objeto) no se pueden responder con su id: antes se descartaban sin respuesta y el cliente esperaba para siempre.
        // Ahora reciben un error Invalid Request con id null (JSON-RPC 2.0, §5), que dice qué pasó. Sin 'id' sigue sin
        // respuesta (una notificación no se responde), y el transporte sigue leyendo.
        [Theory]
        [InlineData("[{\"jsonrpc\":\"2.0\",\"id\":13,\"method\":\"tools/call\",\"params\":{\"name\":\"ssh_exec\"}}]", TransporteStdio.MensajeLote)]
        [InlineData("[]", TransporteStdio.MensajeLote)]
        [InlineData("{\"jsonrpc\":\"2.0\",\"id\":18.0,\"method\":\"tools/call\",\"params\":{\"name\":\"ssh_exec\"}}", TransporteStdio.MensajeIdNoValido)]
        [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1e3,\"method\":\"ping\"}", TransporteStdio.MensajeIdNoValido)]
        [InlineData("{\"jsonrpc\":\"2.0\",\"id\":99999999999999999999,\"method\":\"ping\"}", TransporteStdio.MensajeIdNoValido)]
        [InlineData("{\"jsonrpc\":\"2.0\",\"id\":true,\"method\":\"ping\"}", TransporteStdio.MensajeIdNoValido)]
        [InlineData("{\"jsonrpc\":\"2.0\",\"id\":{\"a\":1},\"method\":\"ping\"}", TransporteStdio.MensajeIdNoValido)]
        public async Task LoteOIdQueNoSePuedeLeer_RespondeInvalidRequestConIdNull(string linea, string esperado)
        {
            // Arrange
            string texto = linea + "\n{\"jsonrpc\":\"2.0\",\"method\":\"notifications/x\",\"params\":[}\n" + Linea(2, "ssh_exec", $"{{\"destino\":\"{Destino}\"}}") + "\n";

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 5, null);
            await using TransporteStdio dispuesto = transporte;
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

            // Assert
            _ = mensajes.Select(m => ((JsonRpcRequest)m).Id.ToString()).Should().Equal(["2"], "el transporte sigue leyendo");
            _ = respuestas.Should().HaveCount(1, "una respuesta para la línea sin id legible y ninguna para la notificación rota");
            JsonNode respuesta = JsonNode.Parse(respuestas[0])!;
            _ = respuesta.AsObject().ContainsKey("id").Should().BeTrue();
            _ = respuesta["id"].Should().BeNull("JSON-RPC 2.0: si no se pudo saber el id, null");
            _ = respuesta["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.InvalidRequest);
            _ = respuesta["error"]!["message"]!.GetValue<string>().Should().Be(esperado);
        }

        // Un mensaje que no pasa el examen (un nombre repetido, también el propio 'id') y cuyo id no se puede leer responde
        // el error del examen con id null, no el de id no válido: {"id":18.0,"id":5} es un nombre repetido.
        [Theory]
        [InlineData("{\"jsonrpc\":\"2.0\",\"id\":18.0,\"id\":5,\"method\":\"ping\"}", McpErrorCode.InvalidRequest, TransporteStdio.MensajeNombreRepetido)]
        [InlineData("{\"jsonrpc\":\"2.0\",\"id\":true,\"method\":\"ping\",\"params\":{\"a\":1,\"a\":2}}", McpErrorCode.InvalidRequest, TransporteStdio.MensajeNombreRepetido)]
        public async Task ExamenFallidoConIdIlegible_RespondeElErrorDelExamenConIdNull(string linea, McpErrorCode codigo, string esperado)
        {
            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(Encoding.UTF8.GetBytes(linea + "\n"), 7, null);
            await using TransporteStdio dispuesto = transporte;
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

            // Assert
            _ = mensajes.Should().BeEmpty();
            _ = respuestas.Should().ContainSingle();
            JsonNode respuesta = JsonNode.Parse(respuestas[0])!;
            _ = respuesta["id"].Should().BeNull();
            _ = respuesta["error"]!["code"]!.GetValue<int>().Should().Be((int)codigo);
            _ = respuesta["error"]!["message"]!.GetValue<string>().Should().Be(esperado);
        }

        // Un mensaje con un nombre repetido en un objeto (dos 'params' en la raíz, dos 'arguments', dos 'texto'…) se rechaza
        // antes de deserializarlo, sin anotar su llegada: con su id, un error -32600 (Invalid Request); sin id, nada. Con dos
        // 'params', el SDK se quedaba con el último y el primero (con su secreto) quedaba en memoria sin que nadie pudiera
        // borrarlo. Lo demás sigue como siempre y la línea rechazada no queda en el búfer.
        [Fact]
        public async Task LineaConNombreRepetido_SeRechazaConInvalidRequestYNoSeEntrega()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string secreto = "SECRETO-" + Guid.NewGuid().ToString("N");
            string args = $"{{\"id\":\"x\",\"texto\":\"{secreto}\",\"secreto\":true}}";
            string texto =
                $"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_input\",\"arguments\":{args}}},\"params\":{{\"name\":\"ssh_input\",\"arguments\":{args}}}}}\n"
                + $"{{\"jsonrpc\":\"2.0\",\"id\":\"b\",\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_input\",\"arguments\":{args},\"arguments\":{args}}}}}\n"
                + $"{{\"jsonrpc\":\"2.0\",\"method\":\"notifications/x\",\"params\":{{\"a\":1,\"\\u0061\":2}}}}\n"
                + Linea(3, "ssh_exec", $"{{\"destino\":\"{Destino}\"}}") + "\n";

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 11, llegadas);
            await using TransporteStdio dispuesto = transporte;
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

            // Assert
            _ = mensajes.Select(m => ((JsonRpcRequest)m).Id.ToString()).Should().Equal("3");
            _ = llegadas.Pendientes.Should().Be(1, "solo se anota la llegada de lo que se entrega");
            _ = respuestas.Should().HaveCount(2);
            JsonNode primera = JsonNode.Parse(respuestas[0])!;
            _ = primera["id"]!.GetValue<int>().Should().Be(9);
            _ = primera["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.InvalidRequest);
            _ = primera["error"]!["message"]!.GetValue<string>().Should().Contain("duplicate");
            _ = JsonNode.Parse(respuestas[1])!["id"]!.GetValue<string>().Should().Be("b");
            _ = transporte.BuferParaPruebas.IndexOfAnyExcept((byte)0).Should().Be(-1);
        }

        // Un \ud800 suelto en un valor (aquí 'destino', que lee el lector de llegadas) no para el transporte: el mensaje se
        // rechaza en el examen (-32600, con su id; el SDK lo habría aceptado y quien lo leyera después lanzaría) y la lectura
        // sigue con la línea siguiente. Antes, la excepción del lector desconectaba el transporte y el servidor terminaba (la
        // 2.0.0 respondía -32603 y seguía).
        [Fact]
        public async Task SustitutoSueltoEnUnValor_NoParaElTransporte()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string texto = Linea(1, "ssh_exec", "{\"destino\":\"x\\ud800\",\"comando\":\"echo\"}") + "\n" + Linea(2, "ssh_exec", $"{{\"destino\":\"{Destino}\"}}") + "\n";

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 13, llegadas);
            await using TransporteStdio dispuesto = transporte;
            JsonNode respuesta = JsonNode.Parse(Encoding.UTF8.GetString(salida.ToArray()))!;

            // Assert
            _ = mensajes.Select(m => ((JsonRpcRequest)m).Id.ToString()).Should().Equal("2");
            _ = respuesta["id"]!.GetValue<int>().Should().Be(1);
            _ = respuesta["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.InvalidRequest);
            _ = llegadas.Pendientes.Should().Be(1);
        }

        // Fallo cerrado: un mensaje con un nombre que no se puede decodificar (un \ud800 suelto) delante de un segundo 'params'
        // no se puede examinar entero y se rechaza (-32600) sin entregarlo, aunque el SDK lo admitiría y se quedaría con el
        // último 'params'. Uno que no es JSON, con el error de análisis de siempre.
        [Fact]
        public async Task LineaQueNoSePuedeExaminar_SeRechazaSinEntregarla()
        {
            // Arrange
            string args = "{\"id\":\"x\",\"texto\":\"SECRETO\",\"secreto\":true}";
            string texto =
                $"{{\"jsonrpc\":\"2.0\",\"id\":21,\"method\":\"tools/call\",\"params\":{{\"\\ud800\\ud800\":0,\"name\":\"ssh_input\",\"arguments\":{args}}},\"params\":{{\"name\":\"ssh_input\",\"arguments\":{args}}}}}\n"
                + "{\"jsonrpc\":\"2.0\",\"id\":22,\"method\":\"tools/call\",\"params\":[}\n"
                + Linea(23, "ssh_exec", $"{{\"destino\":\"{Destino}\"}}") + "\n";

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 9, null);
            await using TransporteStdio dispuesto = transporte;
            JsonNode[] respuestas = [.. Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!)];

            // Assert
            _ = mensajes.Select(m => ((JsonRpcRequest)m).Id.ToString()).Should().Equal("23");
            _ = respuestas.Should().HaveCount(2);
            _ = respuestas[0]["id"]!.GetValue<int>().Should().Be(21);
            _ = respuestas[0]["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.InvalidRequest);
            _ = respuestas[1]["id"]!.GetValue<int>().Should().Be(22);
            _ = respuestas[1]["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.ParseError);
        }

        // Un BOM de UTF-8 delante de una línea se quita antes de examinarla, como por HTTP: la normal se entrega y la de nombres
        // repetidos se rechaza como tal, con su id.
        [Fact]
        public async Task LineaConBom_SeExaminaSinElBom()
        {
            // Arrange
            byte[] bom = [0xEF, 0xBB, 0xBF];
            byte[] repetida = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":31,\"method\":\"x\",\"params\":{},\"params\":{}}\n");
            byte[] normal = Encoding.UTF8.GetBytes(Linea(32, "ssh_exec", $"{{\"destino\":\"{Destino}\"}}") + "\n");

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync([.. bom, .. repetida, .. bom, .. normal], 5, null);
            await using TransporteStdio dispuesto = transporte;
            JsonNode respuesta = JsonNode.Parse(Encoding.UTF8.GetString(salida.ToArray()))!;

            // Assert
            _ = mensajes.Select(m => ((JsonRpcRequest)m).Id.ToString()).Should().Equal("32");
            _ = respuesta["id"]!.GetValue<int>().Should().Be(31);
            _ = respuesta["error"]!["message"]!.GetValue<string>().Should().Contain("duplicate");
        }

        // Un nombre con un sustituto UTF-16 suelto delante de "id" no impide recuperar el id: la petición
        // rechazada recibe su error con id 7 (antes no se respondía nada y el cliente esperaba para siempre). Lo mismo con el
        // principio de una línea que no llegó entera.
        [Fact]
        public async Task NombreConSustitutoSueltoDelanteDelId_SeRespondeConSuId()
        {
            // Arrange
            const string Hostil = """{"\ud800":1,"jsonrpc":"2.0","id":7,"method":"tools/call","params":{}}""";
            byte[] bytes = Encoding.UTF8.GetBytes(Hostil + "\n");

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(bytes, 4096, null);
            await using TransporteStdio dispuesto = transporte;
            bool isRecuperado = TransporteStdio.TryRecuperarId(Encoding.UTF8.GetBytes(Hostil), out RequestId id);
            bool isRecuperadoParcial = TransporteStdio.TryRecuperarIdParcial(Encoding.UTF8.GetBytes(Hostil[..^10]), out RequestId idParcial);

            // Assert
            _ = mensajes.Should().BeEmpty();
            _ = isRecuperado.Should().BeTrue();
            _ = id.ToString().Should().Be("7");
            _ = isRecuperadoParcial.Should().BeTrue();
            _ = idParcial.ToString().Should().Be("7");
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            _ = respuestas.Should().ContainSingle();
            JsonNode respuesta = JsonNode.Parse(respuestas[0])!;
            _ = respuesta["id"]!.GetValue<int>().Should().Be(7);
            _ = respuesta["error"]!["code"].Should().NotBeNull();
        }

        // Una petición rechazada cuyo id no se puede leer (un texto con un sustituto suelto, que no se puede desescapar, o
        // null) recibe su error con id null (JSON-RPC 2.0, §5). Antes se daba por legible, no se respondía nada y el cliente
        // esperaba para siempre.
        [Theory]
        [InlineData("""{"jsonrpc":"2.0","id":"\ud800","method":"tools/call","params":{"name":"ssh_exec","arguments":{"destino":"x"}}}""")]
        [InlineData("""{"jsonrpc":"2.0","id":"\ud800","method":"tools/call","params":{"a":1,"a":2}}""")]
        [InlineData("""{"jsonrpc":"2.0","id":null,"method":"tools/call","params":{"a":1,"a":2}}""")]
        [InlineData("""{"\ud800":1,"jsonrpc":"2.0","id":null,"method":"tools/call","params":{}}""")]
        public async Task RechazadaConIdIlegible_SeRespondeConIdNull(string hostil)
        {
            // Arrange
            byte[] bytes = Encoding.UTF8.GetBytes(hostil + "\n");

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(bytes, 4096, null);
            await using TransporteStdio dispuesto = transporte;

            // Assert
            _ = mensajes.Should().BeEmpty();
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            _ = respuestas.Should().ContainSingle("la petición rechazada tiene respuesta");
            JsonNode respuesta = JsonNode.Parse(respuestas[0])!;
            _ = respuesta.AsObject().ContainsKey("id").Should().BeTrue();
            _ = respuesta["id"].Should().BeNull();
            _ = respuesta["error"]!["code"].Should().NotBeNull();
        }

        // Líneas hostiles (sustitutos sueltos en nombres y valores de cada nivel, BOM, NUL, UTF-8 no válido, números enormes,
        // la profundidad máxima y una más): ninguna para el transporte, ninguna llega al SDK sin pasar el examen, y la línea
        // normal del final se entrega. Cada una se entrega o se rechaza con su error (con id null si su id no se puede leer); solo
        // una sin id (o que no es JSON) se descarta.
        public static TheoryData<string> LineasHostiles =>
        [
            """{"jsonrpc":"2.0","id":1,"method":"tools/call\ud800","params":{"name":"ssh_exec","arguments":{"destino":"x"}}}""",
            """{"jsonrpc":"2.0\udc00","id":1,"method":"tools/call","params":{"name":"ssh_exec","arguments":{"destino":"x"}}}""",
            """{"jsonrpc":"2.0","id":"\ud800","method":"tools/call","params":{"name":"ssh_exec","arguments":{"destino":"x"}}}""",
            """{"\ud800":1,"jsonrpc":"2.0","id":1,"method":"tools/call","params":{}}""",
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_\ud800","arguments":{"destino":"x\udfff"}}}""",
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":"x\ud800","secreto":true}}}""",
            """{"jsonrpc":"2.0","id":1e999,"method":"tools/call","params":{}}""",
            """{"jsonrpc":"2.0","id":123456789012345678901234567890,"method":"ping"}""",
            """{"jsonrpc":"2.0","id":-0.0,"method":"ping"}""",
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\u0000\"}",
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"x\",\"params\":{\"a\\u0000b\":1}}",
            "\uFEFF\uFEFF{}",
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"x\",\"params\":" + new string('[', 62) + new string(']', 62) + "}",
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"x\",\"params\":" + new string('[', 63) + new string(']', 63) + "}",
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"x\",\"params\":" + new string('[', 300) + new string(']', 300) + "}",
        ];

        [Theory]
        [MemberData(nameof(LineasHostiles))]
        public async Task LineaHostil_NoParaElTransporte(string hostil)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string texto = hostil + "\n" + Linea(99, "ssh_exec", $"{{\"destino\":\"{Destino}\"}}") + "\n";

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream _) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 7, llegadas);
            await using TransporteStdio dispuesto = transporte;

            // Assert
            _ = mensajes.Should().NotBeEmpty();
            _ = ((JsonRpcRequest)mensajes[^1]).Id.ToString().Should().Be("99", "el transporte sigue leyendo tras la línea hostil");
            _ = transporte.BuferParaPruebas.IndexOfAnyExcept((byte)0).Should().Be(-1);
        }

        [Fact]
        public async Task LineaConUtf8NoValido_NoParaElTransporte()
        {
            // Arrange
            byte[] hostil = [.. "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"ssh_exec\",\"arguments\":{\"destino\":\"x"u8, 0xC3, 0x28, .. "\",\"a"u8, 0xFF, .. "\":1}}}\n"u8];
            byte[] normal = Encoding.UTF8.GetBytes(Linea(99, "ssh_exec", $"{{\"destino\":\"{Destino}\"}}") + "\n");

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream _) = await LeerTodoAsync([.. hostil, .. normal], 7, new LlegadasPeticiones(TimeProvider.System));
            await using TransporteStdio dispuesto = transporte;

            // Assert
            _ = mensajes.Select(m => ((JsonRpcRequest)m).Id.ToString()).Should().Equal("99");
        }

        // Un tools/call que el SDK acepta tiene siempre su llegada, aunque el lector de llegadas no lo entienda (un id de más de
        // 4096 bytes, más de 4096 espacios entre tokens, un número enorme en un campo que no se lee): se lee del mensaje ya
        // deserializado. Antes, un ssh_set_cwd así quedaba sin llegada y lo que llegaba después no lo esperaba.
        [Theory]
        [InlineData("id_largo")]
        [InlineData("espacios")]
        [InlineData("numero")]
        public async Task ToolsCallQueElLectorNoEntiende_TieneSuLlegada(string caso)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string argumentos = $"{{\"destino\":\"{Destino}\",\"ruta\":\"/a\"}}";
            string linea = caso switch
            {
                "id_largo" => Linea(new string('a', 16400), "ssh_set_cwd", argumentos),
                "espacios" => "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":" + new string(' ', 16400) + $"{{\"name\":\"ssh_set_cwd\",\"arguments\":{argumentos}}}}}",
                _ => "{\"jsonrpc\":\"2.0\",\"id\":1,\"x\":1" + new string('0', 16400) + $",\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_set_cwd\",\"arguments\":{argumentos}}}}}"
            };

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream _) = await LeerTodoAsync(Encoding.UTF8.GetBytes(linea + "\n"), 4096, llegadas);
            await using TransporteStdio dispuesto = transporte;

            // Assert
            _ = mensajes.Should().ContainSingle();
            _ = llegadas.Pendientes.Should().Be(1);
        }

        // Una llegada cuya llamada no pasa por el filtro (el SDK la rechaza antes: un '_meta' o un 'task' que no entiende) se
        // termina al responder a su id: no hace esperar 10 s a lo que dependa de ella.
        [Fact]
        public async Task AlResponderAUnaPeticion_SuLlegadaSinEmpezarTermina()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string linea = "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"_meta\":123,\"name\":\"ssh_set_cwd\",\"arguments\":{\"destino\":\"d\",\"ruta\":\"/a\"}}}\n";
            (TransporteStdio transporte, List<JsonRpcMessage> _, MemoryStream _) = await LeerTodoAsync(Encoding.UTF8.GetBytes(linea), 64, llegadas);
            await using TransporteStdio dispuesto = transporte;
            int antes = llegadas.Pendientes;

            // Act
            llegadas.Responder(new RequestId(3));

            // Assert
            _ = antes.Should().Be(1);
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // La llegada se anota solo si la línea es un mensaje: un ssh_set_cwd que el lector de llegadas entiende pero que el SDK
        // rechaza (basura tras la llave final) dejaba una llegada que nunca empezaba, y el ssh_exec siguiente del mismo
        // destino esperaba los 10 s de PlazoSinEmpezar (medido con el binario).
        [Fact]
        public async Task LineaQueNoEsMensaje_NoAnotaSuLlegada()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string texto = Linea(5, "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/tmp\"}}") + " x\n";

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 64, llegadas);
            await using TransporteStdio dispuesto = transporte;

            // Assert
            _ = mensajes.Should().BeEmpty();
            _ = llegadas.Pendientes.Should().Be(0);
            _ = JsonNode.Parse(Encoding.UTF8.GetString(salida.ToArray()))!["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.ParseError);
        }

        [Theory]
        [InlineData("{\"id\":7,\"x\":[[[[]]]]", true, "7")]
        [InlineData("{\"x\":{\"id\":1},\"id\":\"a\"}", true, "a")]
        [InlineData("{\"id\":1.5}", false, null)]
        [InlineData("[1,2]", false, null)]
        [InlineData("no", false, null)]
        public void TryRecuperarId_SoloElDePrimerNivel(string linea, bool isRecuperado, string? esperado)
        {
            // Act
            bool isResultado = TransporteStdio.TryRecuperarId(Encoding.UTF8.GetBytes(linea), out RequestId id);

            // Assert
            _ = isResultado.Should().Be(isRecuperado);
            if (isRecuperado)
                _ = id.ToString().Should().Be(esperado);
        }

        // Una lectura de la consola no atiende el token: al cerrar, la pendiente se abandona y puede terminar después,
        // escribiendo en el búfer cuando la lectura ya lo había puesto a cero. El cierre lo vuelve a poner a cero después de
        // cerrar la entrada y esperar a la lectura.
        [Fact]
        public async Task AlCerrar_LoQueEscribeUnaLecturaAbandonadaQuedaACero()
        {
            // Arrange
            LecturaQueEscribeAlCerrarse entrada = new();
            TransporteStdio transporte = new(entrada, new MemoryStream(), null, null);
            entrada.Transporte = transporte;
            await EsperasPrueba.EsperarHastaAsync(() => entrada.IsLeyendo, TimeSpan.FromSeconds(10));

            // Act
            await transporte.DisposeAsync();

            // Assert
            _ = entrada.IsEscrito.Should().BeTrue();
            _ = transporte.BuferParaPruebas.IndexOf("SECRETO"u8).Should().Be(-1);
        }

        // Su lectura no termina hasta que se cierra; entonces, cuando el transporte ya se ha desconectado (su lectura terminó y
        // puso el búfer a cero), escribe en el búfer que le dieron, como una lectura de la consola que llega tarde.
        private sealed class LecturaQueEscribeAlCerrarse : Stream
        {
            private Memory<byte> _destino;

            public TransporteStdio? Transporte { get; set; }

            public bool IsLeyendo { get; private set; }

            public bool IsEscrito { get; private set; }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _destino = buffer;
                IsLeyendo = true;
                return new ValueTask<int>(new TaskCompletionSource<int>().Task);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && !IsEscrito && Transporte is not null)
                {
                    _ = SpinWait.SpinUntil(() => !Transporte.IsConnected, TimeSpan.FromSeconds(10));
                    "SECRETO"u8.CopyTo(_destino.Span);
                    IsEscrito = true;
                }

                base.Dispose(disposing);
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        // La salida: un mensaje por línea, en UTF-8, como el transporte del SDK.
        [Fact]
        public async Task SendMessage_EscribeUnaLineaPorMensaje()
        {
            // Arrange
            MemoryStream salida = new();
            await using TransporteStdio transporte = new(new EntradaEnTrozosStream([], 1, isSinFin: true), salida, null, null);

            // Act
            await transporte.SendMessageAsync(new JsonRpcResponse { Id = new RequestId(5), Result = new JsonObject { ["texto"] = "ñé€" } });

            // Assert
            string escrito = Encoding.UTF8.GetString(salida.ToArray());
            _ = escrito.Should().EndWith("\n").And.Contain("\"id\":5");
            _ = JsonNode.Parse(escrito)!["result"]!["texto"]!.GetValue<string>().Should().Be("ñé€");
        }

        // Un id de cadena vacía ("") es un RequestId válido: TransporteStdio anota su llegada y su secreto (isVolcado=false) o su
        // contenido volcado (isVolcado=true) y, al responder a id="", SendMessageAsync los descarta y cierra su llegada sin fugas.
        // El secreto y el volcado van en dos pasadas: dos peticiones en vuelo con el mismo id ya no llegan las dos al SDK (la
        // segunda se rechaza en el transporte: IdEnVuelo_…).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task IdCadenaVacia_SecretaOVolcadaYLlegada_SeDescartanYRespondenSinFugas(bool isVolcado)
        {
            // Arrange
            string raiz = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_stdio_idvacio_{Guid.NewGuid():N}")).FullName;
            try
            {
                string rutaBandeja = Path.Combine(raiz, "bandeja");
                BandejaLocal.Crear(rutaBandeja, raiz, Environment.UserName).Asegurar();
                LlegadasPeticiones llegadas = new(TimeProvider.System);
                SecretosEntrantes secretos = new();
                ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(rutaBandeja, raiz, Environment.UserName), umbral: 1024);
                string entrada =
                    (isVolcado
                        ? Linea(string.Empty, "ssh_write_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/tmp/x\",\"contenido\":\"{new string('W', 2048)}\"}}")
                        : Linea(string.Empty, "ssh_input", "{\"id\":\"1\",\"texto\":\"SECRETO_ID_VACIO\",\"secreto\":true}")) + "\n"
                    + Linea(2, "ssh_read_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"f\"}}") + "\n";
                MemoryStream salida = new();
                await using TransporteStdio transporte = new(new EntradaEnTrozosStream(Encoding.UTF8.GetBytes(entrada), 128, isSinFin: true), salida, llegadas, null, secretos, contenidos);
                using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));

                // Act: leer las 2 peticiones y responder a id="" (simulando rechazo previo del SDK que no toma secreto/volcado).
                JsonRpcRequest peticionVacia = (JsonRpcRequest)await transporte.MessageReader.ReadAsync(plazo.Token);
                JsonRpcRequest peticionLectura = (JsonRpcRequest)await transporte.MessageReader.ReadAsync(plazo.Token);
                int secretosAntes = secretos.Pendientes;
                int volcadosAntes = contenidos.Vivos;
                int llegadasAntes = llegadas.Pendientes;

                await transporte.SendMessageAsync(new JsonRpcError
                {
                    Id = new RequestId(string.Empty),
                    Error = new JsonRpcErrorDetail { Code = (int)McpErrorCode.InvalidParams, Message = "rechazado" }
                }, plazo.Token);

                // Assert
                _ = peticionVacia.Id.Should().Be(new RequestId(string.Empty));
                _ = peticionLectura.Id.Should().Be(new RequestId(2));
                _ = secretosAntes.Should().Be(isVolcado ? 0 : 1);
                _ = volcadosAntes.Should().Be(isVolcado ? 1 : 0);
                _ = llegadasAntes.Should().Be(2, "llegadas agrupa por clave de id (s: y n:2)");
                _ = secretos.Pendientes.Should().Be(0, "responder a id=\"\" descarta el secreto pendiente");
                _ = contenidos.Vivos.Should().Be(0, "responder a id=\"\" descarta y cierra el volcado pendiente");
                _ = llegadas.Pendientes.Should().Be(1, "solo queda pendiente la llegada de id=2");
                _ = Encoding.UTF8.GetString(salida.ToArray()).Should().Contain("\"id\":\"\"");
            }
            finally
            {
                Directory.Delete(raiz, recursive: true);
            }
        }
    }
}
