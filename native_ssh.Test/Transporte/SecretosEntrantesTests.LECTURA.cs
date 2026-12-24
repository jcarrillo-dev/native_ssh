using System.Linq;
using System.Text;
using FluentAssertions;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    public sealed partial class SecretosEntrantesTests
    {
        // Lo que el lector del SDK no admite (un comentario, una coma final, más de 64 niveles), llamado sin el examen de
        // delante: es lo que vería MotivoRechazo si el examen y él leyeran con opciones distintas. Un fallo de lectura ahí no
        // puede salir como excepción (por stdio tiraba el transporte; por HTTP, un 500): tiene que ser un rechazo, con el
        // mismo resultado que daría el examen (NoEsJson).
        public static TheoryData<string, string> Ilegibles() => new()
        {
            { "comentario", """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_status","arguments":{"destino":"a"} /* c */}}""" },
            { "coma_final", """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_status","arguments":{"destino":"a"},}}""" },
            { "anidado_70", """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_status","arguments":{"x":""" + string.Concat(Enumerable.Repeat("""{"a":""", 67)) + "1" + new string('}', 67) + "}}}" },
            { "anidado_70_tras_secreto", """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","texto":"QZVALOR","secreto":true}},"x":""" + string.Concat(Enumerable.Repeat("""{"a":""", 69)) + "1" + new string('}', 69) + "}" },
            { "comentario_tras_secreto", """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","texto":"QZVALOR","secreto":true}} /* c */}""" }
        };

        [Theory]
        [MemberData(nameof(Ilegibles))]
        public void MotivoRechazo_LoQueElLectorDelSdkNoLee_NoLanza(string variante, string mensaje)
        {
            // Arrange
            byte[] bytes = Encoding.UTF8.GetBytes(mensaje);
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.ResultadoEnum.Valido;
            string? motivo = "sin leer";

            // Act
            Action leer = () => motivo = SecretosEntrantes.MotivoRechazo(bytes, ref examen);

            // Assert
            _ = leer.Should().NotThrow(variante);
            _ = motivo.Should().BeNull(variante);
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.NoEsJson, variante);
        }

        // Lo ilegible detrás de lo que ya decidiría (un 'secreto' fuera de su sitio, un lote, el final de la raíz) también se lee
        // y gana: el error es el mismo que da el examen, que lo ve primero.
        [Theory]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","extra":{"secreto":true,"texto":"QZVALOR"}} /* c */}}""")]
        [InlineData("""{"id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","extra":{"secreto":true,"texto":"QZVALOR"},}}}""")]
        [InlineData("""[{"id":1,"method":"ping"},]""")]
        [InlineData("""{"id":1,"method":"ping"} x""")]
        public void MotivoRechazo_LoIlegibleDetrasDeLoQueDecide_EsNoEsJson(string mensaje)
        {
            // Arrange
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.ResultadoEnum.Valido;

            // Act
            string? motivo = SecretosEntrantes.MotivoRechazo(Encoding.UTF8.GetBytes(mensaje), ref examen);

            // Assert
            _ = motivo.Should().BeNull();
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.NoEsJson);
        }

        // Un fallo de lectura que no es de JSON (un nombre de la raíz con un escape \ud800 suelto, que el examen rechaza como
        // NoVerificable antes) tampoco sale como excepción: FalloInterno, sin motivo.
        [Fact]
        public void MotivoRechazo_ConOtroFalloDeLectura_EsFalloInterno()
        {
            // Arrange
            byte[] bytes = Encoding.UTF8.GetBytes("""{"\ud800":1,"id":1,"method":"ping"}""");
            DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.ResultadoEnum.Valido;
            string? motivo = "sin leer";

            // Act
            Action leer = () => motivo = SecretosEntrantes.MotivoRechazo(bytes, ref examen);

            // Assert
            _ = leer.Should().NotThrow();
            _ = motivo.Should().BeNull();
            _ = examen.Should().Be(DetectorClavesRepetidas.ResultadoEnum.FalloInterno);
        }
    }
}
