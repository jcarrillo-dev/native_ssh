using System.Text.Json.Nodes;
using FluentAssertions;

namespace NativeSsh.Test.Utilidades
{
    // EsperasPrueba.EsperarSalidaPorMcpAsync con una llamada falsa: deja de esperar en cuanto la respuesta dice que el comando
    // terminó sin el texto (o no es la de un comando), con esa respuesta en el error; antes repetía la llamada sin pausa hasta
    // agotar LimiteShell y salía con una OperationCanceledException sin decir qué había visto.
    public sealed class EsperasPruebaTests
    {
        private static string Control(string estado) =>
            new JsonObject { ["id"] = "p1", ["destino"] = "ana@servidor:22", ["estado"] = estado, ["desdeByte"] = 0, ["siguienteByte"] = 3 }.ToJsonString();

        [Theory]
        [InlineData("Completado")]
        [InlineData("Error")]
        [InlineData("Cancelado")]
        [InlineData("TiempoAgotado")]
        [InlineData("ShellPerdido")]
        public async Task ComandoTerminadoSinElTexto_FallaALaPrimeraConLaRespuesta(string estado)
        {
            // Arrange
            int llamadas = 0;
            string respuesta = Control(estado) + "\notra cosa";
            Task<string> Llamar(string herramienta, JsonObject argumentos)
            {
                llamadas++;
                return Task.FromResult(respuesta);
            }

            // Act
            Func<Task> espera = () => EsperasPrueba.EsperarSalidaPorMcpAsync(Llamar, "p1", "listo");

            // Assert
            _ = (await espera.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(respuesta);
            _ = llamadas.Should().Be(1, "tras un estado final no llega más salida");
        }

        // Una respuesta que no es la de un comando (p. ej. el error de un id que no existe) tampoco va a cambiar.
        [Fact]
        public async Task RespuestaQueNoEsLaDeUnComando_FallaALaPrimeraConSuTexto()
        {
            // Arrange
            int llamadas = 0;
            const string Respuesta = "No existe ninguna petición con el id p1.";
            Task<string> Llamar(string herramienta, JsonObject argumentos)
            {
                llamadas++;
                return Task.FromResult(Respuesta);
            }

            // Act
            Func<Task> espera = () => EsperasPrueba.EsperarSalidaPorMcpAsync(Llamar, "p1", "listo");

            // Assert
            _ = (await espera.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(Respuesta);
            _ = llamadas.Should().Be(1);
        }

        // Con el comando en marcha sigue pidiendo la salida (desde 0) hasta que trae el texto, también si el texto llega en la
        // misma respuesta que el estado final.
        [Theory]
        [InlineData("Ejecutando")]
        [InlineData("Completado")]
        public async Task TextoQueLlegaTrasVariasRespuestas_TerminaEnLaQueLoTrae(string estadoFinal)
        {
            // Arrange
            List<JsonObject> pedidas = [];
            string[] respuestas = [Control("Encolado"), Control("Ejecutando") + "\nesperando", Control(estadoFinal) + "\nesperando\nlisto"];
            Task<string> Llamar(string herramienta, JsonObject argumentos)
            {
                _ = herramienta.Should().Be("ssh_output");
                pedidas.Add(argumentos);
                return Task.FromResult(respuestas[pedidas.Count - 1]);
            }

            // Act
            await EsperasPrueba.EsperarSalidaPorMcpAsync(Llamar, "p1", "listo");

            // Assert
            _ = pedidas.Should().HaveCount(3);
            _ = pedidas.Should().OnlyContain(a => a["id"]!.GetValue<string>() == "p1" && a["desdeByte"]!.GetValue<int>() == 0);
        }
    }
}
