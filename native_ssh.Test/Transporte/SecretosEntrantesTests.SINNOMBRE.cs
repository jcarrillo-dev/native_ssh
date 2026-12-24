using FluentAssertions;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Con 'secreto' presente y distinto de false, el 'texto' sale del mensaje sea cual sea
    // 'name': sin él, null, otra herramienta o «SSH_INPUT» (el SDK compara el nombre exacto, así que es una herramienta
    // desconocida). Antes solo se apartaba si 'name' podía ser ssh_input, y el SDK guardaba el resto con el secreto en claro
    // en su copia de 'params' hasta rechazar la llamada. (Con "name": null el texto queda apartado, como siempre: no se sabe
    // si es un ssh_input; lo pone a cero la respuesta a su id.)
    public sealed partial class SecretosEntrantesTests
    {
        [Theory]
        [InlineData("""{"arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}""")]
        [InlineData("""{"name":null,"arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}""")]
        [InlineData("""{"name":"SSH_INPUT","arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"texto":"QZSECRETO","secreto":true}}""")]
        [InlineData("""{"Arguments":{"Texto":"QZSECRETO","SECRETO":"si"},"name":"otra"}""")]
        public void ConSecretoYOtroNombreOSinNombre_SaleDelMensaje(string parametros)
        {
            // Arrange
            byte[] mensaje = Mensaje("4", parametros);
            int longitud = mensaje.Length;
            SecretosEntrantes secretos = new();

            // Act
            _ = secretos.Apartar(mensaje);

            // Assert
            _ = mensaje.AsSpan().IndexOf("QZSECRETO"u8).Should().Be(-1);
            _ = mensaje.Length.Should().Be(longitud);
            _ = Texto(mensaje)!.GetValue<string>().Should().BeEmpty();
        }
    }
}
