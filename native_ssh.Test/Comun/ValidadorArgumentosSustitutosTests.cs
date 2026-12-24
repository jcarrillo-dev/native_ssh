using System.Text.Json;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Comun
{
    // Un texto que no se puede decodificar (un escape \ud800 suelto) en un argumento: el validador y el filtro de las llegadas
    // no lanzan (antes, GetString lanzaba y el SDK respondía -32603 sin más). El transporte ya rechaza esos mensajes
    // (DetectorClavesRepetidas); esto es la segunda capa, para lo que llegue por otra vía.
    public sealed class ValidadorArgumentosSustitutosTests
    {
        private static readonly JsonElement Esquema = JsonDocument.Parse("""{"type":"object","properties":{"esperarSegundos":{"type":"integer"},"ruta":{"type":"string"}}}""").RootElement;

        private static Dictionary<string, JsonElement> Argumentos(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

        [Theory]
        [InlineData("""{"esperarSegundos":"\ud800"}""")]
        [InlineData("""{"ruta":"\ud800"}""")]
        public void Validar_ConUnTextoQueNoSePuedeDecodificar_RechazaSinLanzar(string argumentos)
        {
            // Act
            string? error = null;
            Exception? excepcion = Record.Exception(() => error = ValidadorArgumentos.Validar("ssh_exec", Esquema, Argumentos(argumentos)));

            // Assert
            _ = excepcion.Should().BeNull();
            _ = error.Should().NotBeNull().And.Contain("no se puede decodificar");
        }

        [Theory]
        [InlineData("""{"ruta":"\ud800"}""")]
        [InlineData("""{"rutas":["\ud800"]}""")]
        [InlineData("""{"destino":"\ud800"}""")]
        public void DependeDelDirectorio_ConUnTextoQueNoSePuedeDecodificar_NoLanzaYEspera(string argumentos)
        {
            // Act
            bool isDepende = false;
            Exception? excepcion = Record.Exception(() => isDepende = LlegadasPeticiones.DependeDelDirectorio("ssh_read_file", Argumentos(argumentos)));

            // Assert
            _ = excepcion.Should().BeNull();
            _ = isDepende.Should().BeTrue("si no se puede leer la ruta, se toma como relativa: espera, de más nunca de menos");
        }
    }
}
