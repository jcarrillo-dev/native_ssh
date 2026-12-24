using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using FluentAssertions;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // La primera capa contra las copias de un secreto en un mensaje malformado: un nombre repetido en un mismo objeto, en
    // cualquier nivel y también con escapes distintos; los mismos nombres en objetos distintos no cuentan. Falla cerrado: lo
    // que no es JSON (NoEsJson) o no se puede examinar entero (NoVerificable) también se rechaza.
    public sealed class DetectorClavesRepetidasTests
    {
        [Theory]
        [InlineData("""{"jsonrpc":"2.0","id":1,"params":{"a":1},"params":{"a":2}}""")]
        [InlineData("""{"params":{"name":"x","arguments":{"texto":"a","texto":"b"}}}""")]
        [InlineData("""{"params":{"name":"x","name":"x"}}""")]
        [InlineData("""{"a":[{"b":1},{"c":{"d":1,"d":2}}]}""")]
        [InlineData("""{"a":1,"\u0061":2}""")]
        [InlineData("""{"\u00f1":1,"ñ":2}""")]
        [InlineData("""{"id":1,"id":2}""")]
        public void ConNombreRepetidoEnUnObjeto_LoDetecta(string json)
        {
            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(json));

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.NombreRepetido);
        }

        // Sin distinguir mayúsculas, como el SDK (JsonSerializerDefaults.Web: sus JsonObject usan OrdinalIgnoreCase y sus tipos
        // enlazan sin distinguirlas): "x" y "X" en 'params', "arguments" y "Arguments", "targetContent" y "TargetContent" en una
        // edición, o "texto" y "TEXTO", son nombres repetidos. El SDK lanzaba al materializar
        // 'params' (antes del filtro de secretos) o se quedaba con el último.
        [Theory]
        [InlineData("""{"params":{"x":1,"X":2,"name":"ssh_input"}}""")]
        [InlineData("""{"params":{"arguments":{},"Arguments":{}}}""")]
        [InlineData("""{"params":{"arguments":{"ediciones":[{"targetContent":"a","TargetContent":"b"}]}}}""")]
        [InlineData("""{"params":{"arguments":{"texto":"a","TEXTO":"b"}}}""")]
        [InlineData("""{"a":1,"\u0041":2}""")]
        public void ConNombresQueSoloDifierenEnMayusculas_EsRepetido(string json)
        {
            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(json));

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.NombreRepetido);
        }

        // Lo que el SDK SÍ distingue (OrdinalIgnoreCase de .NET) sigue sin ser repetido: nombres distintos aunque se parezcan (el
        // signo Kelvin no es la 'k', ni la 'ſ' la 's').
        [Theory]
        [InlineData("""{"secreto":true,"ſecreto":false}""")]
        [InlineData("""{"k":1,"\u212A":2}""")]
        [InlineData("""{"texto":1,"textos":2}""")]
        public void ConNombresDistintosSinMayusculas_NoEsRepetido(string json)
        {
            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(json));

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.Valido);
        }

        // El hecho del SDK que obliga a esto: 'params' con "x" y "X" lanza al materializarse (lo hace el SDK con params["_meta"]
        // antes de los filtros), y CallToolRequestParams enlaza "Arguments" como 'arguments'.
        [Fact]
        public void Sdk_NoDistingueMayusculasEnParams()
        {
            // Arrange
            byte[] conX = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"x":1,"X":2,"name":"ssh_input"}}""");
            byte[] conArguments = Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"Name":"ssh_exec","Arguments":{"destino":"d"}}}""");

            // Act
            JsonObject parametros = (JsonObject)((JsonRpcRequest)JsonSerializer.Deserialize(conX, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)))!).Params!;
            Action materializar = () => _ = parametros["_meta"];
            JsonNode llamada = ((JsonRpcRequest)JsonSerializer.Deserialize(conArguments, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)))!).Params!;
            CallToolRequestParams enlazado = llamada.Deserialize(McpJsonUtilities.DefaultOptions.GetTypeInfo<CallToolRequestParams>())!;

            // Assert
            _ = materializar.Should().Throw<ArgumentException>();
            _ = enlazado.Name.Should().Be("ssh_exec");
            _ = enlazado.Arguments.Should().ContainKey("destino");
        }

        [Theory]
        [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"x","texto":"t","secreto":true}}}""")]
        [InlineData("""{"a":{"x":1},"b":{"x":1},"c":[{"x":1},{"x":2}]}""")]
        [InlineData("""{"a":{"a":{"a":1}}}""")]
        [InlineData("""{"a":1,"b":2,"a ":3}""")]
        [InlineData("""[{"a":1},{"a":1}]""")]
        [InlineData("""{"a":"\"a\":1,\"a\":2"}""")]
        [InlineData("{}")]
        public void SinNombresRepetidosEnUnMismoObjeto_NoDetectaNada(string json)
        {
            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(json));

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.Valido);
        }

        // JSON inválido, comentarios o comas finales (el serializador del SDK no los admite) o un BOM delante (por stdio el
        // transporte lo quita antes; el SDK no lo admite en un ReadOnlySpan): NoEsJson, y el transporte lo rechaza con el
        // error de análisis sin entregarlo al SDK.
        [Theory]
        [InlineData("""{"a":1,""")]
        [InlineData("""{"a":1,}""")]
        [InlineData("""{"a":1 /* x */}""")]
        [InlineData("no")]
        [InlineData("\uFEFF{}")]
        public void ConJsonQueElSdkNoAdmite_NoEsJson(string json)
        {
            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(json));

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.NoEsJson);
        }

        // Fallo cerrado: un nombre que no se puede decodificar (un escape \ud800 o \udc00 suelto, o UTF-8 no válido) no se
        // puede comparar, y el SDK SÍ admite un mensaje así (lo deja en un JsonNode perezoso y se queda con el último 'params'):
        // NoVerificable, que se rechaza. Antes se devolvía «no repetido» suponiendo que el SDK lo rechazaría.
        [Theory]
        [InlineData("""{"\ud800":1,"\ud800":2}""")]
        [InlineData("""{"params":{"\ud800\ud800":0,"name":"ssh_input"},"params":{"name":"ssh_input"}}""")]
        [InlineData("""{"x":{"\udc00":0},"params":{},"params":{}}""")]
        [InlineData("""{"a":{"\ud800":0}}""")]
        public void ConUnNombreQueNoSePuedeDecodificar_NoVerificable(string json)
        {
            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(json));

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.NoVerificable);
        }

        // Los valores de texto también: con un escape de UTF-16 suelto (alto sin bajo, bajo solo, alto seguido de otro escape) o
        // UTF-8 no válido, el SDK los acepta y quien los lee después lanza (el validador, las llegadas, las herramientas).
        [Theory]
        [InlineData("""{"a":"x\ud800"}""")]
        [InlineData("""{"a":"\udc00"}""")]
        [InlineData("""{"a":"\ud800\u0041"}""")]
        [InlineData("""{"a":["ok","\ud800\n"]}""")]
        [InlineData("""{"params":{"arguments":{"ruta":"\ud800"}}}""")]
        public void ConUnTextoQueNoSePuedeDecodificar_NoVerificable(string json)
        {
            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(json));

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.NoVerificable);
        }

        [Theory]
        [InlineData("""{"a":"\ud83d\ude00 y \u00e9\n\"x\" ñ"}""")]
        [InlineData("""{"a":"\\ud800"}""")]
        public void ConTextosQueSePuedenDecodificar_Valido(string json)
        {
            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(json));

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.Valido);
        }

        [Fact]
        public void ConUnValorConUtf8NoValido_NoVerificable()
        {
            // Arrange
            byte[] json = [.. "{\"a\":\"x"u8, 0xC3, 0x28, .. "\"}"u8];

            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(json);

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.NoVerificable);
        }

        [Fact]
        public void ConUnNombreConUtf8NoValido_NoVerificable()
        {
            // Arrange: "a\xff" como nombre, sin escapes.
            byte[] json = [.. "{\"a"u8, 0xFF, .. "\":1}"u8];

            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(json);

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.NoVerificable);
        }

        // Lo que hace que el fallo cerrado haga falta: el SDK admite un nombre con un \ud800 suelto dentro de 'params' y se
        // queda con el último 'params' (el primero, con su secreto, queda huérfano).
        [Fact]
        public void Sdk_AdmiteUnNombreConSustitutoSueltoYSeQuedaConElUltimoParams()
        {
            // Arrange
            const string DosParams = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"\ud800\ud800":0,"name":"ssh_input","arguments":{"id":"a","texto":"SECRETO","secreto":true}},"params":{"name":"ssh_input","arguments":{"id":"a","texto":"otro","secreto":true}}}""";

            // Act
            JsonRpcMessage? mensaje = (JsonRpcMessage?)JsonSerializer.Deserialize(Encoding.UTF8.GetBytes(DosParams), McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)));

            // Assert
            _ = mensaje.Should().BeOfType<JsonRpcRequest>();
            _ = ((JsonObject)((JsonRpcRequest)mensaje!).Params!)["arguments"]!["texto"]!.GetValue<string>().Should().Be("otro");
            _ = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(DosParams)).Should().Be(DetectorClavesRepetidas.ResultadoEnum.NoVerificable);
        }

        [Fact]
        public void MasProfundoQueElSdk_NoEsJson()
        {
            // Arrange
            string json = new string('[', 70) + """{"a":1,"a":2}""" + new string(']', 70);

            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(json));

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.NoEsJson, "con más de 64 niveles el SDK rechaza el mensaje");
        }

        // Muchos nombres (la tabla pasa de la pila al pool y crece varias veces) y nombres largos con escapes.
        [Theory]
        [InlineData(100_000, false)]
        [InlineData(100_000, true)]
        public void ConMuchosNombres_LoDetectaIgual(int cuantos, bool isRepetido)
        {
            // Arrange
            StringBuilder json = new("{");
            for (int i = 0; i < cuantos; i++)
                _ = json.Append(i == 0 ? "" : ",").Append("\"k").Append(i).Append("\":{\"v\":1}");
            if (isRepetido)
                _ = json.Append(",\"k").Append(cuantos / 2).Append("\":0");
            _ = json.Append(",\"").Append(new string('n', 300)).Append("\\u0041\":1,\"").Append(new string('n', 300)).Append("B\":2}");

            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(json.ToString()));

            // Assert
            _ = examen.Should().Be(isRepetido ? DetectorClavesRepetidas.ResultadoEnum.NombreRepetido : DetectorClavesRepetidas.ResultadoEnum.Valido);
        }

        [Fact]
        public void NombreLargoConEscapesRepetido_LoDetecta()
        {
            // Arrange
            string largo = new('n', 300);
            string json = $"{{\"{largo}\\u0041\":1,\"{largo}A\":2}}";

            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes(json));

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.NombreRepetido);
        }

        // Un fallo inesperado del examen se rechaza (fallo cerrado) con su propio error, que no culpa al mensaje de no poderse
        // decodificar.
        [Fact]
        public void FalloInterno_TieneSuPropioError()
        {
            // Act
            (McpErrorCode codigo, string texto) = TransporteStdio.ErrorDe(DetectorClavesRepetidas.ResultadoEnum.FalloInterno);

            // Assert
            _ = codigo.Should().Be(McpErrorCode.InternalError);
            _ = texto.Should().Be(TransporteStdio.MensajeFalloInterno).And.NotBe(TransporteStdio.MensajeNoVerificable);
        }

        // 'ſ' y 's', o el signo Kelvin y 'k', son nombres distintos para OrdinalIgnoreCase (como para el SDK): no son repetidos.
        [Theory]
        [InlineData("\u017f", "s")]
        [InlineData("\u212a", "k")]
        public void NombresQueOrdinalIgnoreCaseNoIguala_NoSonRepetidos(string uno, string otro)
        {
            // Act
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(Encoding.UTF8.GetBytes($"{{\"{uno}\":1,\"{otro}\":2}}"));

            // Assert
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.Valido);
        }
    }
}
