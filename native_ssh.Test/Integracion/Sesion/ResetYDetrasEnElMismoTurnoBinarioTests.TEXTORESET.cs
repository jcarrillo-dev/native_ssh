using System.Linq;
using System.Text.Json.Nodes;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Detrás de un ssh_reset_shell del mismo turno que no se completa (un argumento desconocido, o sinPerfil como texto), lo que
    // lo esperaba falla sin enviar nada, y su texto dice lo que de verdad pasó con ella: qué no se hizo y qué hacer. Lo que va por
    // el shell (ssh_exec) era para el shell de después del reset: espera a que el reset responda sin error. ssh_disconnect no
    // corre en el shell (lo cierra) y una lectura va por un canal aparte: no dependen del reset, y repetirlas funciona. Antes las
    // tres recibían el texto del shell, falso para las dos últimas («correría en el que no se cerró», «cuando ssh_reset_shell
    // responda sin error»). Ninguno dice cómo quedó el shell (si el reset no se completó porque lo cortó un ssh_disconnect, ese
    // lo cerró); aquí no se cerró nada, y el estado lo comprueba. Las dos llamadas, en una sola escritura de stdin; después se
    // comprueba lo que dice el texto: el estado, y repetir la llamada.
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        private const string FraseShellReset = "y esta llamada era para el shell de después del reset. Cuando ssh_reset_shell responda sin error, repite esta llamada.";

        [Theory]
        // Con ssh_disconnect, cada ronda abre una conexión nueva: native_ssh no abre más de 4 cada 30 s a un destino.
        [InlineData("reset_arg_desconocido", "ssh_disconnect", 4)]
        [InlineData("reset_sin_perfil_texto", "ssh_disconnect", 4)]
        [InlineData("reset_arg_desconocido", "ssh_read_file", 5)]
        [InlineData("reset_sin_perfil_texto", "ssh_read_file", 5)]
        [InlineData("reset_arg_desconocido", "ssh_exec", 5)]
        public async Task ResetQueFalla_ElTextoDeLoDeDetrasDiceLoQueLePaso(string variante, string herramienta, int rondas)
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            string archivo = Path.Combine(e.Sshd.Directorio, "leido_tras_el_reset.txt");
            await File.WriteAllTextAsync(archivo, "contenido-leido\n");
            Dictionary<string, int> desenlaces = [];
            List<string> vistos = [];

            // Act
            for (int r = 0; r < rondas; r++)
            {
                (bool isErrorAbrir, string abrir) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "true", ["esperarSegundos"] = 30 });
                _ = isErrorAbrir.Should().BeFalse(abrir);
                int idA = 61000 + (r * 2);
                int idB = idA + 1;
                JsonObject reset = variante == "reset_arg_desconocido"
                    ? new JsonObject { ["destino"] = e.Destino, ["vaciarcola"] = true }
                    : new JsonObject { ["destino"] = e.Destino, ["sinPerfil"] = "si" };
                // Un objeto nuevo en cada uso: un nodo JSON no puede estar en dos mensajes.
                JsonObject Argumentos() => herramienta switch
                {
                    "ssh_disconnect" => new JsonObject { ["destino"] = e.Destino },
                    "ssh_read_file" => new JsonObject { ["destino"] = e.Destino, ["ruta"] = archivo },
                    _ => new JsonObject { ["destino"] = e.Destino, ["comando"] = "echo detras", ["esperarSegundos"] = 30 }
                };
                await e.Cliente.EnviarLineasJuntasAsync(Entorno.Linea(idA, "ssh_reset_shell", reset), Entorno.Linea(idB, herramienta, Argumentos()));
                await e.EsperarAsync(() => e.RespuestasCon(idA).Count > 0 && e.RespuestasCon(idB).Count > 0);
                (bool isErrorA, string a) = e.Respuesta(idA);
                (bool isErrorB, string b) = e.Respuesta(idB);

                // Lo que dice el texto, comprobado: el estado de después (nada se cerró) y, si dice que se repita, la repetición.
                // Por su id: la respuesta que lee PedirEstadoAsync puede ser la de un ssh_status anterior.
                int idEstado = 62000 + r;
                await e.Cliente.EnviarLineasJuntasAsync(Entorno.Linea(idEstado, "ssh_status", new JsonObject { ["destino"] = e.Destino }));
                await e.EsperarRespuestasAsync(idEstado);
                (_, string textoEstado) = e.Respuesta(idEstado);
                bool isNadaCerrado = textoEstado.Contains("\"isConectada\":true", StringComparison.Ordinal) && textoEstado.Contains("\"isShellActivo\":true", StringComparison.Ordinal);
                (bool isErrorRepetida, string repetida) = herramienta == "ssh_exec" ? (false, string.Empty) : await e.Cliente.LlamarAsync(herramienta, Argumentos());
                string desenlace = !abrir.Contains("\"estado\":\"Completado\"", StringComparison.Ordinal) ? "apertura_fallida"
                    : !isErrorA ? "reset_sin_error"
                    : !isErrorB || !b.StartsWith($"No se ha enviado nada: el ssh_reset_shell de {e.Destino} lanzado antes que esta llamada no se completó", StringComparison.Ordinal) ? "otro"
                    : !isNadaCerrado ? "algo_cerrado"
                    : herramienta == "ssh_exec" ? (b.EndsWith(FraseShellReset, StringComparison.Ordinal) ? "texto_del_shell" : "texto_falso")
                    : b.Contains("correría en el que no se cerró", StringComparison.Ordinal) || b.Contains("Cuando ssh_reset_shell responda sin error", StringComparison.Ordinal) ? "texto_falso"
                    : b.Contains("sigue como estaba", StringComparison.Ordinal) || b.Contains("siguen como estaban", StringComparison.Ordinal) ? "texto_falso"
                    : !(b.Contains("repite esta llamada", StringComparison.Ordinal) || b.Contains("repítela", StringComparison.Ordinal)) ? "texto_incompleto"
                    : isErrorRepetida || (herramienta == "ssh_read_file" && !repetida.Contains("contenido-leido", StringComparison.Ordinal)) ? "repetida_sin_efecto"
                    : "texto_cierto";
                desenlaces[desenlace] = desenlaces.GetValueOrDefault(desenlace) + 1;
                vistos.Add($"ronda {r}: {desenlace}: B='{b}' repetida='{repetida}'{(isNadaCerrado ? string.Empty : $" estado='{textoEstado}' abrir='{abrir}'")}");
            }

            // Assert
            string esperado = herramienta == "ssh_exec" ? "texto_del_shell" : "texto_cierto";
            _salida.WriteLine($"RESULTADO texto_reset variante={variante} herramienta={herramienta}: {string.Join("; ", desenlaces.Select(p => $"{p.Key}={p.Value}"))}");
            _ = desenlaces.GetValueOrDefault(esperado).Should().Be(rondas, $"desenlaces: {string.Join("; ", desenlaces.Select(p => $"{p.Key}={p.Value}"))}; {string.Join(" | ", vistos.Where(v => !v.Contains($": {esperado}:", StringComparison.Ordinal)).OrderBy(v => v.Contains(": texto_falso:", StringComparison.Ordinal)).Take(3))}");
        }
    }
}
