using System.Text.Json.Nodes;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Sesion
{
    // ssh_status y ssh_set_readonly no envían nada al servidor ni corren en una conexión: detrás de un ssh_disconnect, un
    // ssh_reset_shell o un ssh_set_readonly del mismo turno que no se completa, o de una llamada a una herramienta que no existe,
    // no fallan cerrados como lo que correría en la conexión o el shell que no se cerraron (fallar no protegería nada, y ese texto
    // no sería cierto para ellas): esperan igual y responden. ssh_status da el estado de ese momento (aquí, la
    // sesión abierta y nada marcado) y ssh_set_readonly marca. Las dos llamadas, en una sola escritura de stdin.
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        [Theory]
        [InlineData("disconnect_arg_desconocido")]
        [InlineData("reset_arg_desconocido")]
        [InlineData("arg_desconocido")]
        [InlineData("nombre_herramienta")]
        public async Task EstadoDetrasDeUnCambioQueFalla_RespondeConElEstadoDeEseMomento(string variante)
        {
            // Arrange: la sesión y su shell, abiertos, para que ssh_disconnect y ssh_reset_shell tengan qué cerrar.
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            (bool isErrorAbrir, string abrir) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "true", ["esperarSegundos"] = 30 });
            _ = isErrorAbrir.Should().BeFalse(abrir);
            (string herramienta, JsonObject argumentos) = PrimeraQueFalla(variante, e.Destino)!.Value;

            // Act
            await e.Cliente.EnviarLineasJuntasAsync(
                Entorno.Linea(IdPrimera, herramienta, argumentos),
                Entorno.Linea(IdDetras, "ssh_status", new JsonObject { ["destino"] = e.Destino }));
            await e.EsperarAsync(() => e.RespuestasCon(IdPrimera).Count > 0 && e.RespuestasCon(IdDetras).Count > 0);

            // Assert
            (bool isErrorA, string a) = e.Respuesta(IdPrimera);
            (bool isErrorB, string b) = e.Respuesta(IdDetras);
            _salida.WriteLine($"DESENLACE caso=estado variante={variante} primera_error={isErrorA} estado_error={isErrorB} estado='{b}'");
            _ = isErrorA.Should().BeTrue($"la primera no se completa: '{a}'");
            _ = isErrorB.Should().BeFalse($"ssh_status no envía nada al servidor: responde con el estado de ese momento: '{b}'");
            _ = b.Should().Contain("\"isConectada\":true", "la sesión sigue abierta: nada la cerró")
                .And.NotContain("soloLecturaEnSesion", "el modo no cambió: nada se marcó");
            if (variante == "reset_arg_desconocido")
                _ = b.Should().Contain("\"isShellActivo\":true", "el shell sigue abierto: el reset no se completó");
        }

        [Theory]
        [InlineData("reset_arg_desconocido")]
        [InlineData("nombre_herramienta")]
        public async Task SoloLecturaDetrasDeUnCambioQueFalla_Marca(string variante)
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            (bool isErrorAbrir, string abrir) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "true", ["esperarSegundos"] = 30 });
            _ = isErrorAbrir.Should().BeFalse(abrir);
            (string herramienta, JsonObject argumentos) = PrimeraQueFalla(variante, e.Destino)!.Value;
            string ruta = Path.Combine(e.Sshd.Directorio, $"tras_la_marca_{variante}.txt");

            // Act: las dos en una escritura; después, ya con las dos respuestas, una escritura a ese destino.
            await e.Cliente.EnviarLineasJuntasAsync(
                Entorno.Linea(IdPrimera, herramienta, argumentos),
                Entorno.Linea(IdDetras, "ssh_set_readonly", new JsonObject { ["destino"] = e.Destino }));
            await e.EsperarAsync(() => e.RespuestasCon(IdPrimera).Count > 0 && e.RespuestasCon(IdDetras).Count > 0);
            (bool isErrorB, string b) = e.Respuesta(IdDetras);
            (bool isErrorEscritura, string escritura) = await e.Cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["contenido"] = "x\n" });

            // Assert
            _salida.WriteLine($"DESENLACE caso=marca variante={variante} marca_error={isErrorB} escritura_error={isErrorEscritura} archivo={File.Exists(ruta)} marca='{b}'");
            _ = isErrorB.Should().BeFalse($"ssh_set_readonly no envía nada al servidor: marca aunque lo de delante no se completara: '{b}'");
            _ = b.Should().Contain("Modo solo lectura activado");
            _ = isErrorEscritura.Should().BeTrue($"el destino quedó en solo lectura: '{escritura}'");
            _ = File.Exists(ruta).Should().BeFalse("la escritura de después se rechaza sin enviar nada");
        }
    }
}
