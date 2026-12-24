using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Sesion
{
    // El orden de la cola del shell por stdio, con el mismo texto de destino: lo que entra en la cola ve el efecto de todo lo
    // que llegó antes a ese shell, aunque el SDK atienda cada llamada en su propia tarea, en cualquier orden. Cada prueba
    // cuenta sus rondas en la salida («RESULTADO …»). Antes, con el binario: cinco ssh_exec fuera de orden 91 de 100; una
    // escritura y un ssh_exec que la lee, lo de antes 294 de 300; «copia y después modifica», el original perdido 57 de 200.
    // Y lo que no cambia: una llamada detrás de un comando largo responde dentro de su propia espera, con su id, sale en
    // ssh_status, ssh_cancel la cancela y vaciarCola la quita (lo que la distingue de una barrera, que esperaría a la respuesta
    // de la anterior).
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        [GeneratedRegex("ORDEN:(?<o>[0-9 ]*)")]
        private static partial Regex RegexOrden();

        [GeneratedRegex("CONTENIDO:(?<c>[a-z0-9]*)")]
        private static partial Regex RegexContenido();

        [GeneratedRegex("\"id\":\"(?<id>[0-9a-f]{32})\"")]
        private static partial Regex RegexIdPeticion();

        // Las llamadas del mismo turno, una línea tras otra sin esperar respuesta, y después todas sus respuestas.
        private static async Task MismoTurnoAsync(Entorno e, params (int Id, string Herramienta, JsonObject Argumentos)[] llamadas)
        {
            foreach ((int id, string herramienta, JsonObject argumentos) in llamadas)
                await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(id, herramienta, argumentos));
            await e.EsperarAsync(() => llamadas.All(l => e.RespuestasCon(l.Id).Count > 0));
        }

        private static string TextoDe(JsonNode respuesta) =>
            string.Join("\n", respuesta["result"]?["content"]?.AsArray().Select(b => b?["text"]?.GetValue<string>()) ?? []);

        private static async Task<string> HomeDelShellAsync(Entorno e)
        {
            string home = await HomeAsync(e);
            _ = home.Should().NotBeEmpty();
            return home;
        }

        [Fact]
        public async Task CincoExec_CorrenEnElOrdenEnQueLlegan()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            int fueraDeOrden = 0;
            List<string> vistos = [];

            // Act
            for (int r = 0; r < 30; r++)
            {
                (bool isError, string texto) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "O=", ["esperarSegundos"] = 30 });
                _ = isError.Should().BeFalse(texto);
                int id = 60000 + (r * 5);
                (int, string, JsonObject)[] llamadas = [.. Enumerable.Range(1, 5).Select(i => (id + i - 1, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"O=\"$O {i}\"; echo \"ORDEN:$O\"", ["esperarSegundos"] = 30 }))];
                await MismoTurnoAsync(e, llamadas);
                string orden = string.Empty;
                foreach ((int idLlamada, _, _) in llamadas)
                    foreach (Match m in RegexOrden().Matches(TextoDe(e.RespuestasCon(idLlamada)[0])))
                        if (m.Groups["o"].Value.Trim().Length > orden.Length)
                            orden = m.Groups["o"].Value.Trim();
                if (orden != "1 2 3 4 5")
                {
                    fueraDeOrden++;
                    vistos.Add($"ronda {r}: '{orden}'");
                }
            }

            // Assert
            _salida.WriteLine($"RESULTADO cinco_exec: fuera_de_orden={fueraDeOrden} de 30 {string.Join(" | ", vistos.Take(5))}");
            _ = fueraDeOrden.Should().Be(0, "los ssh_exec del mismo turno corren en el orden en que llegan: " + string.Join(" | ", vistos.Take(5)));
        }

        [Fact]
        public async Task EscrituraYExecQueLaLee_ElExecVeLoEscrito()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string ruta = $"{await HomeDelShellAsync(e)}/orden_escritura_exec.txt";
            int antes = 0;
            List<string> vistos = [];

            // Act
            for (int r = 0; r < 30; r++)
            {
                int id = 61000 + (r * 2);
                await MismoTurnoAsync(e,
                    (id, "ssh_write_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["contenido"] = $"v{r}", ["overwrite"] = true }),
                    (id + 1, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"printf 'CONTENIDO:%s\\n' \"$(cat '{ruta}')\"", ["esperarSegundos"] = 30 }));
                string leido = RegexContenido().Match(TextoDe(e.RespuestasCon(id + 1)[0])).Groups["c"].Value;
                if (leido != $"v{r}")
                {
                    antes++;
                    vistos.Add($"ronda {r}: leyó '{leido}'");
                }
            }

            // Assert
            _salida.WriteLine($"RESULTADO escritura_exec: lo_de_antes={antes} de 30 {string.Join(" | ", vistos.Take(5))}");
            _ = antes.Should().Be(0, "el ssh_exec de detrás de la escritura lee lo escrito: " + string.Join(" | ", vistos.Take(5)));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CopiaYDespuesModifica_LaCopiaGuardaElOriginal(bool isModificaConEscritura)
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string home = await HomeDelShellAsync(e);
            string datos = $"{home}/orden_datos.txt";
            string copia = $"{home}/orden_datos.bak";
            int perdidos = 0;
            List<string> vistos = [];

            // Act: «copia y después modifica» en el mismo turno; si la copia corre detrás, el original se pierde.
            for (int r = 0; r < 30; r++)
            {
                _ = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"printf '%s' 'original{r}' > '{datos}'; rm -f '{copia}'", ["esperarSegundos"] = 30 });
                int id = 62000 + (r * 2);
                JsonObject modifica = isModificaConEscritura
                    ? new JsonObject { ["destino"] = e.Destino, ["ruta"] = datos, ["contenido"] = $"nuevo{r}", ["overwrite"] = true }
                    : new JsonObject { ["destino"] = e.Destino, ["comando"] = $"printf '%s' 'nuevo{r}' > '{datos}'", ["esperarSegundos"] = 30 };
                await MismoTurnoAsync(e,
                    (id, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"cp '{datos}' '{copia}'", ["esperarSegundos"] = 30 }),
                    (id + 1, isModificaConEscritura ? "ssh_write_file" : "ssh_exec", modifica));
                (_, string texto) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"printf 'CONTENIDO:%s\\n' \"$(cat '{copia}' 2>/dev/null)\"", ["esperarSegundos"] = 30 });
                string enLaCopia = RegexContenido().Match(texto).Groups["c"].Value;
                if (enLaCopia != $"original{r}")
                {
                    perdidos++;
                    vistos.Add($"ronda {r}: la copia tiene '{enLaCopia}'");
                }
            }

            // Assert
            _salida.WriteLine($"RESULTADO copia_modifica escritura={isModificaConEscritura}: original_perdido={perdidos} de 30 {string.Join(" | ", vistos.Take(5))}");
            _ = perdidos.Should().Be(0, "la copia corre antes que la modificación que llegó detrás: " + string.Join(" | ", vistos.Take(5)));
        }

        // ssh_replace_file_content lee por el shell y escribe después por el shell: el ssh_exec de detrás no se cuela entre los dos.
        [Fact]
        public async Task ReemplazoYExecQueLoLee_ElExecVeLoReemplazado()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string ruta = $"{await HomeDelShellAsync(e)}/orden_reemplazo.txt";
            int antes = 0;
            List<string> vistos = [];

            // Act
            for (int r = 0; r < 20; r++)
            {
                (bool isError, string texto) = await e.Cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["contenido"] = $"antes{r}\n", ["overwrite"] = true });
                _ = isError.Should().BeFalse(texto);
                int id = 63000 + (r * 2);
                await MismoTurnoAsync(e,
                    (id, "ssh_replace_file_content", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["targetContent"] = $"antes{r}", ["replacementContent"] = $"despues{r}" }),
                    (id + 1, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"printf 'CONTENIDO:%s\\n' \"$(cat '{ruta}')\"", ["esperarSegundos"] = 30 }));
                string leido = RegexContenido().Match(TextoDe(e.RespuestasCon(id + 1)[0])).Groups["c"].Value;
                if (leido != $"despues{r}")
                {
                    antes++;
                    vistos.Add($"ronda {r}: leyó '{leido}'; reemplazo='{TextoDe(e.RespuestasCon(id)[0])}'");
                }
            }

            // Assert
            _salida.WriteLine($"RESULTADO reemplazo_exec: lo_de_antes={antes} de 20 {string.Join(" | ", vistos.Take(3))}");
            _ = antes.Should().Be(0, "el ssh_exec de detrás del reemplazo lee lo reemplazado: " + string.Join(" | ", vistos.Take(3)));
        }

        // Dos ssh_replace_file_content sobre el mismo archivo en el mismo turno: el segundo lee lo que escribió el primero (su
        // lectura entra en la cola cuando el primero ya dejó su escritura), así que encuentra su texto y el archivo acaba con los
        // dos cambios.
        [Fact]
        public async Task DosReemplazosDelMismoArchivo_ElSegundoLeeLoQueEscribioElPrimero()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string ruta = $"{await HomeDelShellAsync(e)}/orden_dos_reemplazos.txt";
            int fallos = 0;
            List<string> vistos = [];

            // Act
            for (int r = 0; r < 10; r++)
            {
                (bool isError, string texto) = await e.Cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["contenido"] = $"uno{r}\n", ["overwrite"] = true });
                _ = isError.Should().BeFalse(texto);
                int id = 67000 + (r * 2);
                await MismoTurnoAsync(e,
                    (id, "ssh_replace_file_content", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["targetContent"] = $"uno{r}", ["replacementContent"] = $"dos{r}" }),
                    (id + 1, "ssh_replace_file_content", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["targetContent"] = $"dos{r}", ["replacementContent"] = $"tres{r}" }));
                (_, string contenido) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"printf 'CONTENIDO:%s\\n' \"$(cat '{ruta}')\"", ["esperarSegundos"] = 30 });
                string leido = RegexContenido().Match(contenido).Groups["c"].Value;
                bool isErrorSegundo = e.RespuestasCon(id + 1)[0]["result"]?["isError"]?.GetValue<bool>() == true;
                if (leido != $"tres{r}" || isErrorSegundo)
                {
                    fallos++;
                    vistos.Add($"ronda {r}: el archivo tiene '{leido}'; segundo='{TextoDe(e.RespuestasCon(id + 1)[0])}'");
                }
            }

            // Assert
            _salida.WriteLine($"RESULTADO dos_reemplazos: fallos={fallos} de 10 {string.Join(" | ", vistos.Take(3))}");
            _ = fallos.Should().Be(0, "el segundo reemplazo lee lo que escribió el primero: " + string.Join(" | ", vistos.Take(3)));
        }

        // Una escritura con un contenido grande va volcada: sube el contenido por un canal aparte y lo coloca después por el
        // shell. El ssh_exec de detrás corre después de la colocación.
        [Fact]
        public async Task EscrituraVolcadaYExecQueLaLee_ElExecVeLoEscrito()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string ruta = $"{await HomeDelShellAsync(e)}/orden_volcada.txt";
            string relleno = new('x', 400 * 1024);
            int antes = 0;
            List<string> vistos = [];

            // Act
            for (int r = 0; r < 5; r++)
            {
                int id = 64000 + (r * 2);
                await MismoTurnoAsync(e,
                    (id, "ssh_write_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["contenido"] = $"{relleno}\nfin{r}", ["overwrite"] = true }),
                    (id + 1, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"printf 'CONTENIDO:%s\\n' \"$(tail -n 1 '{ruta}' 2>/dev/null)\"", ["esperarSegundos"] = 30 }));
                string escritura = TextoDe(e.RespuestasCon(id)[0]);
                string leido = RegexContenido().Match(TextoDe(e.RespuestasCon(id + 1)[0])).Groups["c"].Value;
                if (leido != $"fin{r}")
                {
                    antes++;
                    vistos.Add($"ronda {r}: leyó '{leido}'; escritura='{escritura[..Math.Min(300, escritura.Length)]}'");
                }
            }

            // Assert
            _salida.WriteLine($"RESULTADO volcada_exec: lo_de_antes={antes} de 5 {string.Join(" | ", vistos.Take(3))}");
            _ = antes.Should().Be(0, "el ssh_exec de detrás de la escritura volcada lee lo escrito: " + string.Join(" | ", vistos.Take(3)));
        }

        // Lo que distingue este orden de una barrera: con un ssh_exec largo delante (responde a los 30 s), el segundo del mismo
        // turno responde dentro de su propia espera, antes que el largo, con su id; entra en la cola del shell (comandosEnCola)
        // antes de que el largo responda, sale en ssh_status y ssh_cancel lo cancela. isConEscrituraEnMedio: una escritura entre
        // los dos, que también entra en la cola (comandosEnCola, 2): ni ella ni el segundo esperan a que el largo responda, ni a
        // que la escritura termine, para entrar.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ExecLargoYOtroDetras_ElSegundoRespondeDentroDeSuEsperaConSuIdYSeCancela(bool isConEscrituraEnMedio)
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string ruta = $"{await HomeDelShellAsync(e)}/orden_en_medio.txt";
            const int IdLargo = 65000;
            const int IdEscritura = 65001;
            const int IdSegundo = 65002;

            // Act
            await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(IdLargo, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "sleep 40; echo largo", ["esperarSegundos"] = 30 }));
            if (isConEscrituraEnMedio)
                await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(IdEscritura, "ssh_write_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["contenido"] = "en medio", ["overwrite"] = true }));
            await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(IdSegundo, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "echo segundo", ["esperarSegundos"] = 1 }));
            await e.EsperarAsync(() => e.RespuestasCon(IdSegundo).Count > 0 || e.RespuestasCon(IdLargo).Count > 0);
            bool isSegundoAntes = e.RespuestasCon(IdSegundo).Count > 0 && e.RespuestasCon(IdLargo).Count == 0;
            await e.EsperarAsync(() => e.RespuestasCon(IdSegundo).Count > 0);
            string segundo = TextoDe(e.RespuestasCon(IdSegundo)[0]);
            string idPeticion = RegexIdPeticion().Match(segundo).Groups["id"].Value;
            string estadoConElSegundo = string.Empty;
            string enCola = isConEscrituraEnMedio ? "\"comandosEnCola\":2" : "\"comandosEnCola\":1";
            bool isEnColaAntesDelLargo = false;
            await e.EsperarAsync(() =>
            {
                JsonNode? ultimo = e.Todas.LastOrDefault(r => r["id"] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.GetValue<int>() is >= 9100 and < 60000);
                estadoConElSegundo = ultimo is null ? string.Empty : TextoDe(ultimo);
                bool isVisto = estadoConElSegundo.Contains(idPeticion, StringComparison.Ordinal) && estadoConElSegundo.Contains(enCola, StringComparison.Ordinal);
                isEnColaAntesDelLargo = isVisto && e.RespuestasCon(IdLargo).Count == 0;
                return isVisto;
            });
            (bool isErrorCancelacion, string cancelacion) = await e.Cliente.LlamarAsync("ssh_cancel", new JsonObject { ["id"] = idPeticion });
            (_, string salidaSegundo) = await e.Cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = idPeticion });
            _ = await e.Cliente.LlamarAsync("ssh_reset_shell", new JsonObject { ["destino"] = e.Destino });

            // Assert
            string visto = $"segundo='{segundo}' estado='{estadoConElSegundo[..Math.Min(600, estadoConElSegundo.Length)]}' cancelacion='{cancelacion}' salida='{salidaSegundo}'";
            _ = isSegundoAntes.Should().BeTrue("el segundo responde dentro de su propia espera, sin esperar a la respuesta del largo: " + visto);
            _ = segundo.Should().Contain("\"estado\":\"Encolado\"", visto);
            _ = idPeticion.Should().NotBeEmpty(visto);
            _ = estadoConElSegundo.Should().Contain(idPeticion, "ssh_status lo enseña: " + visto);
            _ = estadoConElSegundo.Should().Contain(enCola, "lo de detrás del largo espera ya en la cola del shell, no a su respuesta: " + visto);
            _ = isEnColaAntesDelLargo.Should().BeTrue("entra en la cola antes de que el largo responda: " + visto);
            _ = isErrorCancelacion.Should().BeFalse(visto);
            _ = salidaSegundo.Should().Contain("\"estado\":\"Cancelado\"", "ssh_cancel lo cancela por su id: " + visto);
        }

        // Y vaciarCola lo quita igual: con el largo aún sin responder, el reset nombra al segundo entre lo que quitó de la cola.
        [Fact]
        public async Task ExecLargoYOtroDetras_ElResetConVaciarColaQuitaAlSegundo()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            _ = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "true", ["esperarSegundos"] = 30 });
            const int IdLargo = 66000;
            const int IdSegundo = 66001;

            // Act
            await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(IdLargo, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "sleep 15; echo largo", ["esperarSegundos"] = 10 }));
            await e.Cliente.EnviarLineaSinRespuestaAsync(Entorno.Linea(IdSegundo, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "echo segundo", ["esperarSegundos"] = 1 }));
            await e.EsperarAsync(() => e.RespuestasCon(IdSegundo).Count > 0);
            string segundo = TextoDe(e.RespuestasCon(IdSegundo)[0]);
            string idPeticion = RegexIdPeticion().Match(segundo).Groups["id"].Value;
            (bool isErrorReset, string reset) = await e.Cliente.LlamarAsync("ssh_reset_shell", new JsonObject { ["destino"] = e.Destino, ["vaciarCola"] = true });

            // Assert
            string visto = $"segundo='{segundo}' reset='{reset}'";
            _ = idPeticion.Should().NotBeEmpty(visto);
            _ = isErrorReset.Should().BeFalse(visto);
            _ = segundo.Should().Contain("\"estado\":\"Encolado\"", "el segundo espera en la cola detrás del largo: " + visto);
            _ = reset.Should().Contain(idPeticion, "vaciarCola quita de la cola la segunda llamada del turno: " + visto);
        }
    }
}
