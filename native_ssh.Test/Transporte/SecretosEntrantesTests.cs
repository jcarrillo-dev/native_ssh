using System.Text;
using System.Linq;
using System.Text.Json.Nodes;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // El secreto de ssh_input sale del mensaje en el transporte, antes de que el SDK lo lea: en el búfer queda "" (y espacios,
    // con la misma longitud y JSON válido) y el texto, apartado y atado a SU mensaje (stdio: sus Items; HTTP: su petición)
    // hasta que su llamada lo toma; por stdio se anota por id solo para rechazar los repetidos y descartar al responder.
    public sealed partial class SecretosEntrantesTests
    {
        private static byte[] Mensaje(string id, string parametros) =>
            Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",{(id.Length > 0 ? $"\"id\":{id}," : "")}\"method\":\"tools/call\",\"params\":{parametros}}}");

        private static Dictionary<string, object?> Items(SecretoRetenido? retenido) => new() { [SecretosEntrantes.ClaveItems] = retenido };

        private static JsonNode? Texto(byte[] mensaje) => JsonNode.Parse(mensaje)!["params"]!.AsObject().First(p => p.Key.Equals("arguments", StringComparison.OrdinalIgnoreCase)).Value!.AsObject().First(p => p.Key.Equals("texto", StringComparison.OrdinalIgnoreCase)).Value;

        [Theory]
        [InlineData("""{"name":"ssh_input","arguments":{"id":"a","texto":"QZ\u00e9VALOR","secreto":true}}""")]
        [InlineData("""{"Name":"ssh_input","Arguments":{"id":"a","Texto":"QZ\u00e9VALOR","SECRETO":true}}""")]
        [InlineData("""{"arguments":{"secreto":true,"texto":"QZ\u00e9VALOR","id":"a"},"name":"ssh_input"}""")]
        public void ConSecreto_SaleDelMensajeYQuedaAtadoASuMensaje(string parametros)
        {
            // Arrange
            byte[] mensaje = Mensaje("7", parametros);
            int longitud = mensaje.Length;
            SecretosEntrantes secretos = new();

            // Act
            SecretoRetenido? retenido = secretos.Apartar(mensaje);
            SecretoApartado? apartado = secretos.Tomar(Items(retenido), new RequestId(7));
            int enVuelo = secretos.Pendientes;
            secretos.Descartar(new RequestId(7));

            // Assert
            _ = retenido!.Id.Should().Be(new RequestId(7));
            _ = mensaje.Length.Should().Be(longitud);
            _ = mensaje.AsSpan().IndexOf("VALOR"u8).Should().Be(-1);
            _ = Texto(mensaje)!.GetValue<string>().Should().BeEmpty();
            _ = Encoding.UTF8.GetString(apartado!.Bytes).Should().Be("QZéVALOR", "responder a su id no toca lo que la llamada ya tomó: lo pone a cero el filtro al terminar");
            _ = enVuelo.Should().Be(1, "sigue en vuelo, tomado, hasta que se responde a su id");
            _ = secretos.Pendientes.Should().Be(0);
        }

        // Sin id que se pueda leer (una notificación, o un id que el SDK no admite): sale del mensaje y se pone a cero en el acto.
        [Theory]
        [InlineData("")]
        [InlineData("1.5")]
        public void SinIdQueSePuedaLeer_SaleDelMensajeYNoQuedaNada(string id)
        {
            // Arrange
            byte[] mensaje = Mensaje(id, """{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}""");
            SecretosEntrantes secretos = new();

            // Act
            SecretoRetenido? retenido = secretos.Apartar(mensaje);

            // Assert
            _ = mensaje.AsSpan().IndexOf("QZSECRETO"u8).Should().Be(-1);
            _ = retenido.Should().BeNull();
            _ = secretos.Pendientes.Should().Be(0);
        }

        // Con secreto=false o sin él, sea cual sea la herramienta: el mensaje no cambia.
        [Theory]
        [InlineData("""{"name":"ssh_input","arguments":{"id":"a","texto":"hola","secreto":false}}""")]
        [InlineData("""{"name":"ssh_input","arguments":{"id":"a","texto":"hola"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"texto":"hola","secreto":false}}""")]
        [InlineData("""{"arguments":{"texto":"hola"}}""")]
        public void SinSecreto_NoCambia(string parametros)
        {
            // Arrange
            byte[] mensaje = Mensaje("1", parametros);
            byte[] antes = [.. mensaje];
            SecretosEntrantes secretos = new();

            // Act
            _ = secretos.Apartar(mensaje);

            // Assert
            _ = mensaje.Should().Equal(antes);
            _ = secretos.Pendientes.Should().Be(0);
        }

        // 'secreto' de otro tipo: el texto sale (el validador rechaza 'secreto'); con secreto=true y un 'texto' que no es una
        // cadena, sale y la llamada recibe un rechazo que no lo repite.
        [Fact]
        public void SecretoDeOtroTipoOTextoQueNoEsCadena_SaleDelMensaje()
        {
            // Arrange
            byte[] otroTipo = Mensaje("1", """{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":"true"}}""");
            byte[] numero = Mensaje("2", """{"name":"ssh_input","arguments":{"id":"a","texto":987654321,"secreto":true}}""");
            SecretosEntrantes secretos = new();

            // Act
            SecretoRetenido? deOtroTipo = secretos.Apartar(otroTipo);
            SecretoRetenido? deNumero = secretos.Apartar(numero);

            // Assert
            _ = otroTipo.AsSpan().IndexOf("QZSECRETO"u8).Should().Be(-1);
            _ = numero.AsSpan().IndexOf("987654321"u8).Should().Be(-1);
            _ = Texto(numero)!.GetValue<string>().Should().BeEmpty();
            _ = deOtroTipo.Should().BeNull();
            _ = secretos.Tomar(Items(deNumero), new RequestId(2))!.Rechazo.Should().NotBeNull().And.NotContain("987654321");
        }

        // 1 y "1" son peticiones distintas; dos con el mismo id en vuelo, las dos se rechazan.
        [Fact]
        public void IdsNumeroYTexto_SonDistintos_YUnoRepetidoSeRechaza()
        {
            // Arrange
            SecretosEntrantes secretos = new();
            const string Parametros = """{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}""";

            // Act
            SecretoRetenido? deNumero = secretos.Apartar(Mensaje("1", Parametros));
            SecretoRetenido? dePrimero = secretos.Apartar(Mensaje("\"1\"", Parametros));
            SecretoRetenido? deSegundo = secretos.Apartar(Mensaje("\"1\"", Parametros));
            SecretoApartado? numero = secretos.Tomar(Items(deNumero), new RequestId(1));
            SecretoApartado? primeroTexto = secretos.Tomar(Items(dePrimero), new RequestId("1"));
            SecretoApartado? segundoTexto = secretos.Tomar(Items(deSegundo), new RequestId("1"));
            int enVuelo = secretos.Pendientes;
            secretos.Descartar(new RequestId(1));
            secretos.Descartar(new RequestId("1"));
            secretos.Descartar(new RequestId("1"));

            // Assert
            _ = numero!.Rechazo.Should().BeNull();
            _ = primeroTexto!.Rechazo.Should().Be(SecretosEntrantes.MensajeIdRepetido);
            _ = segundoTexto!.Rechazo.Should().Be(SecretosEntrantes.MensajeIdRepetido);
            _ = enVuelo.Should().Be(2, "1 y \"1\" siguen en vuelo hasta que se les responde");
            _ = secretos.Pendientes.Should().Be(0);
        }

        // Lo que ninguna llamada tomó (el SDK rechazó el mensaje antes del filtro) se pone a cero al descartarlo, y quien lo
        // tome después recibe un rechazo, nunca un texto vacío.
        [Fact]
        public void Descartar_PoneACeroLoQueNadieTomo()
        {
            // Arrange
            SecretosEntrantes secretos = new();
            SecretoRetenido? retenido = secretos.Apartar(Mensaje("5", """{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}"""));

            // Act
            secretos.Descartar(new RequestId(5));

            // Assert
            _ = secretos.Pendientes.Should().Be(0);
            _ = secretos.Tomar(Items(retenido), new RequestId(5))!.Rechazo.Should().NotBeNull();
        }

        // Dos peticiones en vuelo con el mismo id en cualquier orden de llegada: la segunda llega cuando la primera ya tomó su
        // texto y aún no ha respondido. Se rechaza, y la primera también, porque aún no lo ha empezado a usar (antes la primera
        // salía de la cuenta al tomarlo y la segunda pasaba: dos respuestas con el mismo id).
        [Fact]
        public void IdRepetidoTrasTomarLaPrimera_SeRechazanLasDos()
        {
            // Arrange
            SecretosEntrantes secretos = new();
            const string Parametros = """{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}""";
            SecretoRetenido? dePrimera = secretos.Apartar(Mensaje("7", Parametros));
            SecretoApartado? primera = secretos.Tomar(Items(dePrimera), new RequestId(7));

            // Act
            SecretoRetenido? deSegunda = secretos.Apartar(Mensaje("7", Parametros));
            SecretoApartado? segunda = secretos.Tomar(Items(deSegunda), new RequestId(7));

            // Assert
            _ = segunda!.Rechazo.Should().Be(SecretosEntrantes.MensajeIdRepetido);
            _ = primera!.Rechazo.Should().Be(SecretosEntrantes.MensajeIdRepetido, "la primera aún no había empezado a usar su texto");
            _ = primera.Bytes.ToArray().Should().OnlyContain(b => b == 0, "su texto ya no se envía: a cero");
        }

        // Si la primera ya empezó a usar su texto (la herramienta lo reclamó: puede estar ya enviado, a su propio shell), sigue
        // con él; la segunda, con el mismo id, se rechaza igual. Mientras no se responda a la primera, una tercera también.
        [Fact]
        public void IdRepetidoTrasReclamarLaPrimera_LaPrimeraSigueYLasDemasSeRechazan()
        {
            // Arrange
            SecretosEntrantes secretos = new();
            const string Parametros = """{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}""";
            SecretoApartado primera = secretos.Tomar(Items(secretos.Apartar(Mensaje("7", Parametros))), new RequestId(7))!;
            string? alReclamar = primera.Reclamar();

            // Act
            SecretoApartado? segunda = secretos.Tomar(Items(secretos.Apartar(Mensaje("7", Parametros))), new RequestId(7));
            SecretoApartado? tercera = secretos.Tomar(Items(secretos.Apartar(Mensaje("7", Parametros))), new RequestId(7));
            secretos.Descartar(new RequestId(7));
            secretos.Descartar(new RequestId(7));
            secretos.Descartar(new RequestId(7));

            // Assert
            _ = alReclamar.Should().BeNull();
            _ = primera.Rechazo.Should().BeNull("ya empezó a usar su texto");
            _ = System.Text.Encoding.UTF8.GetString(primera.Bytes).Should().Be("QZSECRETO");
            _ = segunda!.Reclamar().Should().Be(SecretosEntrantes.MensajeIdRepetido);
            _ = tercera!.Reclamar().Should().Be(SecretosEntrantes.MensajeIdRepetido);
            _ = secretos.Pendientes.Should().Be(0, "respondidas las tres, no queda ninguna en vuelo");
        }

        // Por stdio, dos peticiones con el mismo id en vuelo; responder a una (la que rechazó el SDK) no deja a la otra sin
        // su apartado: la otra recibe un rechazo, nunca "" como secreto.
        [Fact]
        public void ResponderAUnaConIdRepetido_LaOtraRecibeUnRechazoNoUnTextoVacio()
        {
            // Arrange
            SecretosEntrantes secretos = new();
            const string Parametros = """{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}""";
            _ = secretos.Apartar(Mensaje("5", Parametros));
            SecretoRetenido? deLaOtra = secretos.Apartar(Mensaje("5", Parametros));

            // Act
            secretos.Descartar(new RequestId(5));
            SecretoApartado? apartado = secretos.Tomar(Items(deLaOtra), new RequestId(5));

            // Assert
            _ = apartado!.Rechazo.Should().Be(SecretosEntrantes.MensajeIdRepetido);
            _ = apartado.Bytes.Length.Should().Be(0);
        }

        // Por stdio: el SDK recibe el mensaje sin el secreto, y responder a esa petición (aquí, un error) pone a cero lo que
        // nadie tomó.
        [Fact]
        public async Task PorStdio_ElSdkNoVeElSecretoYResponderLoDescarta()
        {
            // Arrange
            SecretosEntrantes secretos = new();
            string linea = """{"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}}""" + "\n";
            MemoryStream salida = new();
            TransporteStdio transporte = new(new NativeSsh.Test.Utilidades.EntradaEnTrozosStream(Encoding.UTF8.GetBytes(linea), 7), salida, null, null, secretos);
            List<JsonRpcMessage> mensajes = [];
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);
            int pendientes = secretos.Pendientes;

            // Act
            await transporte.SendMessageAsync(new JsonRpcError { Id = new RequestId(9), Error = new JsonRpcErrorDetail { Code = -32603, Message = "x" } });
            await transporte.DisposeAsync();

            // Assert
            _ = pendientes.Should().Be(1);
            _ = mensajes[0].Context!.Items![SecretosEntrantes.ClaveItems].Should().BeOfType<SecretoRetenido>("el apartado va atado a su mensaje");
            _ = ((JsonRpcRequest)mensajes[0]).Params!.ToJsonString().Should().NotContain("QZSECRETO").And.Contain("\"texto\":\"\"");
            _ = secretos.Pendientes.Should().Be(0);
        }

        // Un rechazo que no es por un id repetido (lo toma una llamada con otro id, o se toma dos veces) lleva su propio
        // mensaje, no el de los ids repetidos.
        [Fact]
        public void TomarConOtroIdODosVeces_RechazaConSuPropioMensaje()
        {
            // Arrange
            SecretosEntrantes secretos = new();
            const string Parametros = """{"name":"ssh_input","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}""";
            SecretoRetenido? deOtro = SecretosEntrantes.Extraer(Mensaje("5", Parametros));
            SecretoRetenido? dosVeces = SecretosEntrantes.Extraer(Mensaje("6", Parametros));

            // Act
            SecretoApartado? conOtroId = secretos.Tomar(Items(deOtro), new RequestId(7));
            _ = secretos.Tomar(Items(dosVeces), new RequestId(6));
            SecretoApartado? segunda = secretos.Tomar(Items(dosVeces), new RequestId(6));

            // Assert
            _ = conOtroId!.Rechazo.Should().Be(SecretosEntrantes.MensajeNoEsDeEstaLlamada);
            _ = conOtroId.Bytes.Length.Should().Be(0);
            _ = segunda!.Rechazo.Should().Be(SecretosEntrantes.MensajeNoEsDeEstaLlamada);
        }

        // Por stdio, el almacén por id anotaba todo mensaje con un secreto apartable, también una respuesta del cliente (sus
        // ids son otro espacio: responde a una petición del servidor) o una petición que no es tools/call. Uno con el id de un
        // ssh_input con secreto=true en vuelo y unos 'params' con forma de ssh_input chocaba con él y lo convertía en
        // rechazo: el cliente tumbaba su propia llamada. Ahora solo se anotan las peticiones tools/call. Por el transporte,
        // en trozos: una respuesta, un error y un 'ping' con el id de una llamada en vuelo no la tumban; dos tools/call con
        // el mismo id siguen siendo rechazo; un id de texto ("8") es otro que el número.
        [Fact]
        public async Task PorStdio_OtrosMensajesConElIdDeUnaLlamadaEnVuelo_NoLaTumban_YDosToolsCallConElMismoIdSeRechazan()
        {
            // Arrange
            static string Input(string id, string texto) =>
                "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"ssh_input\",\"arguments\":{\"id\":\"p\",\"texto\":\"" + texto + "\",\"secreto\":true}}}";
            const string Forma = ",\"params\":{\"name\":\"ssh_input\",\"arguments\":{\"texto\":\"r\",\"secreto\":true}}}";
            string texto = string.Join("\n",
                Input("5", "QZCINCO"),
                "{\"jsonrpc\":\"2.0\",\"id\":5,\"result\":{}" + Forma,
                "{\"jsonrpc\":\"2.0\",\"id\":5,\"error\":{\"code\":1,\"message\":\"x\"}" + Forma,
                Input("6", "QZSEIS"),
                Input("6", "QZSEISB"),
                Input("7", "QZSIETE"),
                "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"ping\"" + Forma,
                Input("8", "QZOCHO"),
                Input("\"8\"", "QZOCHOTEXTO")) + "\n";
            SecretosEntrantes secretos = new();
            MemoryStream salida = new();
            await using TransporteStdio transporte = new(new NativeSsh.Test.Utilidades.EntradaEnTrozosStream(Encoding.UTF8.GetBytes(texto), 9), salida, null, null, secretos);
            List<JsonRpcMessage> mensajes = [];
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));

            // Act
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);
            List<string> vistos = [];
            foreach (JsonRpcRequest llamada in mensajes.OfType<JsonRpcRequest>().Where(m => m.Method == RequestMethods.ToolsCall))
            {
                SecretoApartado? tomado = secretos.Tomar(llamada.Context?.Items, llamada.Id);
                vistos.Add($"{llamada.Id}: {(tomado is null ? "sin apartado" : tomado.Rechazo is not null ? "rechazo" : Encoding.UTF8.GetString(tomado.Bytes))}");
            }

            // Las respuestas de este lado (aquí no hay SDK que las mande).
            int enVuelo = secretos.Pendientes;
            foreach (JsonRpcRequest llamada in mensajes.OfType<JsonRpcRequest>().Where(m => m.Method == RequestMethods.ToolsCall))
                secretos.Descartar(llamada.Id);

            // Assert
            _ = vistos.Should().Equal(["5: QZCINCO", "6: rechazo", "6: rechazo", "7: QZSIETE", "8: QZOCHO", "8: QZOCHOTEXTO"]);
            _ = enVuelo.Should().Be(5, "5, 6, 7, 8 y \"8\" siguen en vuelo hasta que se les responde (las respuestas del cliente con el id 5 no cuentan)");
            _ = secretos.Pendientes.Should().Be(0);
        }
    }
}
