using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    public sealed partial class SecretosEntrantesTests
    {
        // Con 'secreto', 'params.arguments' solo admite los argumentos de ssh_input: la lista del transporte es la de la firma
        // de la herramienta (los parámetros con descripción: los que ve el modelo). Si ssh_input gana o pierde un argumento, esta prueba lo dice antes de
        // que el transporte rechace llamadas buenas o deje pasar uno que ya no es suyo.
        [Fact]
        public void ArgumentosSshInput_SonLosDeLaFirmaDeLaHerramienta()
        {
            // Arrange
            MethodInfo metodo = typeof(HerramientasSsh).GetMethod(nameof(HerramientasSsh.EnviarEntradaAsync))!;

            // Act
            string[] firma = [.. metodo.GetParameters().Where(p => p.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>() is not null).Select(p => p.Name!)];

            // Assert
            _ = SecretosEntrantes.ArgumentosSshInput.Should().BeEquivalentTo(firma);
        }

        // La forma, sin el binario: lo que se rechaza y lo que pasa (las variantes con su secreto y el escáner de memoria están
        // en SecretoFueraDeSitioTests).
        [Theory]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":"x","secreto":true,"enter":false,"esperarSegundos":3}}}""", null)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":{"o":1},"secreto":true}}}""", null)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_exec","arguments":{"destino":"a","comando":"b"}}}""", null)]
        [InlineData("""{"id":1,"method":"ping"}""", null)]
        [InlineData("""{"id":1,"method":"tools/list","params":null}""", null)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_status","arguments":null}}""", null)]
        [InlineData("""[]""", TransporteStdio.MensajeLote)]
        [InlineData("""3""", SecretosEntrantes.MensajeNoEsObjeto)]
        [InlineData("""{"id":1,"method":"tools/call","params":true}""", SecretosEntrantes.MensajeParamsNoObjeto)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"arguments":"x"}}""", SecretosEntrantes.MensajeArgumentosNoObjeto)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":"x","secreto":true,"extra":[{"Secreto":false}]}}}""", SecretosEntrantes.MensajeSecretoFuera)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":{"secreto":true}}}}""", SecretosEntrantes.MensajeSecretoFuera)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"secreto":false,"arguments":{}}}""", SecretosEntrantes.MensajeSecretoFuera)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"secreto":true,"enter":[true]}}}""", SecretosEntrantes.MensajeArgumentosConSecreto)]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"ID":"a","Texto":"x","SECRETO":true}}}""", null)]
        public void MotivoRechazo_SoloLaFormaQueSeSabeApartar(string mensaje, string? esperado)
        {
            // Arrange
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.ResultadoEnum.Valido;

            // Act
            string? motivo = SecretosEntrantes.MotivoRechazo(Encoding.UTF8.GetBytes(mensaje), ref examen);

            // Assert
            _ = motivo.Should().Be(esperado);
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.Valido);
        }

        // El byte que da el aviso del log (evento 75): donde estaba el lector al decidir (el valor que no es un objeto, el valor
        // del 'secreto' fuera de sitio o el final del valor que se miró entero), sin ningún valor ni nombre del mensaje.
        [Theory]
        [InlineData("""[]""", "[")]
        [InlineData("""3""", "3")]
        [InlineData("""{"id":1,"method":"tools/call","params":true}""", "true")]
        [InlineData("""{"id":1,"method":"tools/call","params":{"arguments":"x"}}""", "\"x\"")]
        [InlineData("""{"id":1,"method":"tools/call","params":{"secreto":false,"arguments":{}}}""", "false")]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"a","texto":"x","secreto":true,"extra":[{"Secreto":false}]}}}""", "]")]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"secreto":true,"enter":[true]}}}""", "}}}")]
        public void MotivoRechazo_DaElByteDondeSeDecidio(string mensaje, string marca)
        {
            // Arrange
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.ResultadoEnum.Valido;

            // Act
            string? motivo = SecretosEntrantes.MotivoRechazo(Encoding.UTF8.GetBytes(mensaje), ref examen, out long posicion);

            // Assert
            _ = motivo.Should().NotBeNull();
            _ = posicion.Should().Be(mensaje.IndexOf(marca, StringComparison.Ordinal));
        }
    }
}
