using System.Linq;
using System.Text.Json.Nodes;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Un tools/call que repite el id de una petición aún en vuelo (un cliente que incumple MCP) se rechaza en el transporte con
    // -32600, sin entregarlo al SDK y sin tocar la llegada de la primera. Antes se entregaba sin llegada propia: el SDK lo
    // ejecutaba a la vez que la primera y lo de detrás no lo esperaba (un ssh_set_readonly respondía «activado» mientras una
    // modificación de detrás llegaba al servidor). Rechazado, ese ssh_set_readonly no marcó nada: la modificación que lo esperaba
    // en el mismo turno (las tres líneas en una escritura) tampoco se envía, como detrás de cualquier ssh_set_readonly que falla
    // antes de su herramienta.
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        private const int IdRepetido = 9041;
        private const int IdTrasElRepetido = 9042;

        [Fact]
        public async Task IdRepetidoEnVuelo_SeRechazaSinEjecutarseYLaPrimeraSigue()
        {
            // Arrange: la sesión abierta.
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            (bool isErrorApertura, string apertura) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "true", ["esperarSegundos"] = 30 });
            _ = isErrorApertura.Should().BeFalse(apertura);
            string ruta = Path.Combine(e.Sshd.Directorio, "tras_el_id_repetido");

            // Act: un ssh_exec que tarda, con IdRepetido; detrás, un ssh_set_readonly con el MISMO id; detrás, un ssh_exec que crea
            // un archivo.
            await e.Cliente.EnviarLineasJuntasAsync(
                Entorno.Linea(IdRepetido, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "sleep 2; echo largo_hecho", ["esperarSegundos"] = 30 }),
                Entorno.Linea(IdRepetido, "ssh_set_readonly", new JsonObject { ["destino"] = e.Destino }),
                Entorno.Linea(IdTrasElRepetido, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"touch '{ruta}'", ["esperarSegundos"] = 30 }));
            await e.EsperarAsync(() => e.RespuestasCon(IdRepetido).Count >= 2 && e.RespuestasCon(IdTrasElRepetido).Count >= 1);

            // Assert
            IReadOnlyList<JsonNode> conElId = e.RespuestasCon(IdRepetido);
            string visto = string.Join(" | ", e.Todas.Where(r => r["id"]?.ToJsonString() is "9041" or "9042").Select(r => r.ToJsonString()));
            JsonNode? rechazo = conElId.FirstOrDefault(r => r["error"] is not null);
            JsonNode? primera = conElId.FirstOrDefault(r => r["result"] is not null);
            _ = rechazo.Should().NotBeNull("el tools/call con el id de una petición en vuelo se rechaza en el transporte: " + visto);
            _ = rechazo!["error"]!["code"]!.GetValue<int>().Should().Be(-32600, visto);
            _ = primera.Should().NotBeNull("la primera sigue y responde como siempre: " + visto);
            _ = primera!.ToJsonString().Should().Contain("largo_hecho", visto);
            _ = visto.Should().NotContain("Modo solo lectura activado", "el ssh_set_readonly con el id repetido no se ejecuta");
            _ = e.RespuestasCon(IdTrasElRepetido).Single().ToJsonString().Should().Contain("No se ha enviado nada: el ssh_set_readonly lanzado antes que esta llamada no marc", "el ssh_set_readonly rechazado no marcó nada y lo de detrás lo esperaba: " + visto);
            _ = File.Exists(ruta).Should().BeFalse("la modificación de detrás no llega al servidor: " + visto);
        }
    }
}
