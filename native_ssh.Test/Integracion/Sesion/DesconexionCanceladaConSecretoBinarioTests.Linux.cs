using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Un ssh_disconnect que el cliente cancela con el cierre de su sesión ya empezado, en una sesión con un secreto de ssh_input
    // (secreto=true) y ese secreto en la salida de su guardarSalida, cuyo borrado, con el servidor congelado, retiene el cierre
    // hasta su tope: lo que llegó detrás sigue (desde que el ssh_disconnect sacó sus sesiones, el cambio está hecho y corre en
    // la conexión nueva), y ni su respuesta, ni las de ssh_status mientras se espera, ni el log (stderr, nivel Debug) desde que
    // se envía el secreto hasta que termina el cierre de la conexión vieja, llevan el secreto ni un trozo suyo de 4 caracteres:
    // la sesión que se cierra libera sus secretos y lo que se registra o se compone después ya no puede citarlo en claro. El
    // secreto no comparte ningún trozo de 4 con lo demás de la prueba.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class DesconexionCanceladaConSecretoBinarioTests(ITestOutputHelper salida)
    {
        private const string Marca = "Cerrando la sesión con ";
        private const string Secreto = "Zq8Wx3Kv-Pn7Jt4Ry";
        private const int IdDesconexion = 9301;
        private const int IdDetras = 9302;

        [Fact]
        public async Task DesconexionCanceladaConSuCierreEmpezadoYUnSecreto_LoDeDetrasCorreSinElSecretoNiUnTrozo()
        {
            // Arrange
            using SshdPropio sshd = new(string.Empty);
            string[] congelados = [];
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = sshd.Sshd.RutaClave,
                ["NATIVE_SSH_NIVEL_LOG"] = "Debug"
            };
            string destino = sshd.Sshd.Destino.Clave;
            string ruta = Path.Combine(sshd.Directorio, "tras_el_disconnect_cancelado.txt");
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno, isSinLeerErrores: true);
            cliente.EmpezarALeerErrores();
            List<string> respuestas = [];
            try
            {
                (bool _, string lectura) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs PW; echo leida", ["esperarSegundos"] = 0 });
                string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
                await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");
                (bool isErrorEntrada, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = Secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
                _ = isErrorEntrada.Should().BeFalse(entrada);
                respuestas.Add(entrada);
                int inicioLog = cliente.ErroresLeidos.Length;

                // El guardarSalida lleva el secreto: su borrado, con el servidor congelado, retiene el cierre hasta su tope.
                (bool isErrorAbrir, string abrir) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "printf 'guardado-%s\\n' \"$PW\"", ["esperarSegundos"] = 30, ["guardarSalida"] = true });
                _ = isErrorAbrir.Should().BeFalse(abrir);
                respuestas.Add(abrir);
                congelados = sshd.Sshd.ProcesosDeConexion();
                _ = congelados.Should().NotBeEmpty();
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', congelados.Select(p => $"'{p}'"))}");

                // Act
                await cliente.EnviarLineasJuntasAsync(
                    Linea(IdDesconexion, "ssh_disconnect", new JsonObject { ["destino"] = destino }),
                    Linea(IdDetras, "ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"touch '{ruta}'; echo detras", ["esperarSegundos"] = 30 }));
                await EsperasPrueba.EsperarHastaAsync(() => cliente.ErroresLeidos.Contains(Marca + destino, StringComparison.Ordinal), EsperasPrueba.LimiteShell);
                await cliente.EnviarLineaSinRespuestaAsync(Cancelacion(IdDesconexion));
                HashSet<int> vistas = [];
                (bool isError, string texto) = await RespuestaAsync(cliente, IdDetras, vistas, respuestas);

                string[] viejos = congelados;
                _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', viejos.Select(p => $"'{p}'"))}");
                congelados = [];
                await EsperasPrueba.EsperarHastaAsync(() => !sshd.Sshd.ProcesosDeConexion().Intersect(viejos).Any(), EsperasPrueba.LimiteShell);
                (bool isErrorDespues, string despues) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo despues-del-cierre", ["esperarSegundos"] = 30 });
                (_, string estado) = await cliente.LlamarAsync("ssh_status", new JsonObject { ["destino"] = destino });
                respuestas.Add(despues);
                respuestas.Add(estado);
                string log = cliente.ErroresLeidos[inicioLog..];

                // Assert
                salida.WriteLine($"DESENLACE caso=disconnect_cancelado_con_secreto error={isError} archivo={File.Exists(ruta)} disconnect_respondio={vistas.Contains(IdDesconexion)} texto='{texto}'");
                salida.WriteLine($"guardado='{abrir}'");
                salida.WriteLine($"LOG desde el secreto ({log.Length} caracteres):\n{log}");
                _ = vistas.Should().NotContain(IdDesconexion, "el ssh_disconnect se canceló con su cierre en curso: no responde");
                _ = isError.Should().BeFalse($"lo de detrás va a la conexión nueva: '{texto}'");
                _ = File.Exists(ruta).Should().BeTrue("lo de detrás corrió en la conexión nueva");
                _ = texto.Should().Contain("detras");
                _ = abrir.Should().Contain("[native_ssh: secreto oculto]", "la salida del guardarSalida se tapa con la sesión abierta");
                _ = isErrorDespues.Should().BeFalse(despues);
                _ = log.Should().Contain(Marca + destino, "el log del cierre se ha leído");
                SinTrozos(texto, "la respuesta de lo de detrás");
                for (int i = 0; i < respuestas.Count; i++)
                    SinTrozos(respuestas[i], $"la respuesta {i}");
                SinTrozos(log, "el log desde que se envió el secreto");
            }
            finally
            {
                if (congelados.Length > 0)
                    _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', congelados.Select(p => $"'{p}'"))}");
            }
        }

        private static void SinTrozos(string texto, string que)
        {
            for (int inicio = 0; inicio + 4 <= Secreto.Length; inicio++)
            {
                string trozo = Secreto[inicio..(inicio + 4)];
                _ = texto.Should().NotContain(trozo, $"{que}: lleva el trozo del secreto desde el carácter {inicio}");
            }
        }

        private static string Linea(int id, string herramienta, JsonObject argumentos) =>
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = herramienta, ["arguments"] = argumentos } }.ToJsonString();

        private static string Cancelacion(int id) =>
            new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = id, ["reason"] = "prueba" } }.ToJsonString();

        private static async Task<(bool IsError, string Texto)> RespuestaAsync(ClienteMcpBinario cliente, int id, HashSet<int> vistas, List<string> respuestas)
        {
            long limite = Environment.TickCount64 + (long)EsperasPrueba.LimiteShell.TotalMilliseconds;
            int siguiente = 9400;
            while (Environment.TickCount64 < limite)
            {
                JsonNode respuesta = await cliente.EnviarLineaAsync(Linea(siguiente++, "ssh_status", []));
                respuestas.Add(respuesta.ToJsonString());
                int idRespuesta = respuesta["id"] is JsonValue valor && valor.GetValueKind() == System.Text.Json.JsonValueKind.Number ? valor.GetValue<int>() : -1;
                _ = vistas.Add(idRespuesta);
                if (idRespuesta == id)
                {
                    JsonNode? resultado = respuesta["result"];
                    string texto = string.Join("\n", resultado?["content"]?.AsArray().Select(b => b?["text"]?.GetValue<string>()) ?? []);
                    return (resultado is null || (resultado["isError"]?.GetValue<bool>() ?? false), texto);
                }

                await Task.Delay(EsperasPrueba.PausaSondeo);
            }

            throw new TimeoutException($"Sin respuesta para {id} (respuestas vistas: {string.Join(", ", vistas)}).");
        }
    }
}
