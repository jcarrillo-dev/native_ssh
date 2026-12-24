using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Core;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Buffers
{
    // Un secreto dentro de una respuesta estructurada sale escapado por el serializador de las respuestas (el codificador de
    // ContextoJsonNativeSsh): la frontera lo reconoce en esa forma, sea cual sea el carácter que el codificador escape ('"', '\',
    // los de fuera del plano básico, los separadores de línea de Unicode), y lo cambia entero por la marca.
    public sealed class FormaJsonTests
    {
        private static JsonTypeInfo<ResultadoMetadatos> Tipo => (JsonTypeInfo<ResultadoMetadatos>)ContextoJsonNativeSsh.OpcionesHerramientas.GetTypeInfo(typeof(ResultadoMetadatos));

        [Theory]
        [InlineData("Cl\"ave-9x1")]
        [InlineData("Cl\\a've-9x2")]
        [InlineData("Cla\\vé-ñ-9x3")]
        [InlineData("Emo😀ji\"-9x4")]
        [InlineData("Sep\u2028ara\"-9x5")]
        [InlineData("Bom\ufeffte\\-9x6")]
        public void Frontera_UnSecretoEscritoPorElSerializador_SeReconoceYSeTapa(string secreto)
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(secreto));
            string json = JsonSerializer.Serialize(new ResultadoMetadatos("/srv/enlace", true, Tipo: "enlace simbólico", DestinoEnlace: $"/srv/x_{secreto}_y"), Tipo);

            // Act
            string tapado = FiltroTapado.TaparTexto(json, [secretos], out int tapados);

            // Assert
            _ = tapado.Should().Contain("/srv/x_[native_ssh: secreto oculto]_y");
            _ = tapados.Should().Be(1);
            using JsonDocument documento = JsonDocument.Parse(tapado);
            _ = documento.RootElement.GetProperty("destinoEnlace").GetString().Should().Be("/srv/x_[native_ssh: secreto oculto]_y", "decodificado tampoco lo lleva");
        }
    }
}
