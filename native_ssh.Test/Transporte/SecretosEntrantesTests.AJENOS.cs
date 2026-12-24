using System.Text;
using FluentAssertions;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    public sealed partial class SecretosEntrantesTests
    {
        private const string MotivoAjenosSshInput = "Invalid Request: 'params.arguments' of ssh_input only accepts its arguments (id, texto, enter, esperarSegundos and secreto), and only 'texto' may be an object or a list, so the message was discarded without processing it.";

        // Un ssh_input con un argumento que no es suyo se rechaza en el transporte, haya o no 'secreto': con una errata en
        // 'secreto' (secret, secretos, isSecret, ſecreto) el texto no se aparta y, si pasara al SDK, quedaría en su memoria
        // aunque la herramienta lo rechace después («Argumento desconocido»). También con 'name' detrás de 'arguments' y con
        // un 'name' que no es texto (puede ser ssh_input: fallo cerrado). Las demás herramientas no llevan secretos que aparte
        // el transporte: su argumento desconocido lo rechaza la validación de la herramienta sin ejecutar nada.
        [Theory]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":"SEC","secret":true}}}""", MotivoAjenosSshInput)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":"SEC","secretos":true}}}""", MotivoAjenosSshInput)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":"SEC","isSecret":true}}}""", MotivoAjenosSshInput)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":"SEC","ſecreto":true}}}""", MotivoAjenosSshInput)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"arguments":{"id":"a","texto":"SEC","secret":true},"name":"ssh_input"}}""", MotivoAjenosSshInput)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":7,"arguments":{"id":"a","texto":"SEC","secret":true}}}""", MotivoAjenosSshInput)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":{"a":1},"texto":"SEC"}}}""", MotivoAjenosSshInput)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":"SEC","enter":true,"esperarSegundos":2}}}""", null)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":{"o":1}}}}""", null)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_exec","arguments":{"destino":"a","comando":"b","secret":true}}}""", null)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"arguments":{"destino":"a","comando":"b","secret":true}}}""", null)]
        public void MotivoRechazo_SshInputConArgumentoAjeno_SeRechazaConOSinSecreto(string mensaje, string? esperado)
        {
            // Arrange
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.ResultadoEnum.Valido;

            // Act
            string? motivo = SecretosEntrantes.MotivoRechazo(Encoding.UTF8.GetBytes(mensaje), ref examen);

            // Assert
            _ = motivo.Should().Be(esperado);
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.Valido);
        }
    }
}
