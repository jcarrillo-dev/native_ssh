using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Un 'texto' de un solo byte (un número de un dígito) con 'secreto': no cabe "" en su sitio. Antes, CopyTo lanzaba y por
    // stdio el transporte se desconectaba con todas las sesiones; ahora el valor se sustituye por otro de un byte que no es
    // texto y, con secreto=true, la llamada recibe el rechazo de siempre (el texto no es una cadena).
    public sealed partial class SecretosEntrantesTests
    {
        [Theory]
        [InlineData("true")]
        [InlineData("\"true\"")]
        [InlineData("1")]
        public void TextoDeUnByte_SaleDelMensajeSinLanzar(string secreto)
        {
            // Arrange
            byte[] mensaje = Mensaje("2", "{\"name\":\"ssh_input\",\"arguments\":{\"id\":\"x\",\"texto\":7,\"secreto\":" + secreto + "}}");
            int longitud = mensaje.Length;
            SecretosEntrantes secretos = new();

            // Act
            SecretoRetenido? retenido = secretos.Apartar(mensaje);
            int enVuelo = secretos.Pendientes;
            secretos.Descartar(new RequestId(2));

            // Assert
            _ = enVuelo.Should().Be(secreto == "true" ? 1 : 0, "solo un ssh_input con secreto=true deja algo en vuelo hasta la respuesta");
            _ = mensaje.Length.Should().Be(longitud);
            _ = Texto(mensaje)!.GetValueKind().Should().Be(System.Text.Json.JsonValueKind.Number);
            _ = Texto(mensaje)!.GetValue<int>().Should().NotBe(7, "el valor sale del mensaje");
            if (secreto == "true")
                _ = secretos.Tomar(Items(retenido), new RequestId(2))!.Rechazo.Should().Be(FiltroSecretos.MensajeTextoNoEsCadena);
            else
                _ = retenido.Should().BeNull("con 'secreto' de otro tipo lo rechaza el validador");
            _ = secretos.Pendientes.Should().Be(0);
        }

        // HTTP: la misma petición no tumba el filtro (antes, la excepción salía de FiltroEntradaHttp: un 500 sin cuerpo JSON-RPC).
        [Fact]
        public async Task FiltroEntradaHttp_TextoDeUnByte_LlegaAlSdkSinElValor()
        {
            // Arrange
            byte[] cuerpo = Mensaje("2", """{"name":"ssh_input","arguments":{"id":"x","texto":7,"secreto":true}}""");
            Microsoft.AspNetCore.Http.DefaultHttpContext contexto = new();
            contexto.Request.Method = "POST";
            contexto.Request.Body = new MemoryStream(cuerpo);
            contexto.Request.ContentLength = cuerpo.Length;
            string? leido = null;
            string? rechazo = null;

            // Act
            await FiltroEntradaHttp.ProcesarAsync(contexto, async () =>
            {
                using StreamReader lector = new(contexto.Request.Body);
                leido = await lector.ReadToEndAsync();
                rechazo = new SecretosEntrantes().Tomar(null, new RequestId(2))?.Rechazo;
            });

            // Assert
            _ = Texto(Encoding.UTF8.GetBytes(leido!))!.GetValue<int>().Should().NotBe(7);
            _ = rechazo.Should().Be(FiltroSecretos.MensajeTextoNoEsCadena);
        }
    }
}
