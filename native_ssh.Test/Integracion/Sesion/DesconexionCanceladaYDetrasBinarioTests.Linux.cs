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
    // Por el binario y stdio, en un mismo turno: un ssh_disconnect que el cliente cancela (notifications/cancelled) cuando su
    // cierre ya empezó, con el servidor de esa conexión congelado (SIGSTOP a sus sshd-session, como en ServidorCongeladoTests),
    // y detrás, con su mismo destino, un ssh_exec que crea un archivo. Las sesiones ya salieron del gestor y su cierre sigue sin
    // esperarlo: lo de detrás es para la conexión nueva y la tiene, así que corre en ella. Antes fallaba sin enviar nada con el
    // texto de un ssh_disconnect que no se completó («correría en la que no se cerró»), falso: la conexión vieja ya no la usa
    // nadie. El control: un ssh_disconnect cancelado mientras espera en el filtro (a un ssh_reset_shell de su destino que no
    // responde: su servidor congelado) no ha sacado nada del gestor, y lo de detrás sigue fallando sin enviar nada.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class DesconexionCanceladaYDetrasBinarioTests(ITestOutputHelper salida)
    {
        private const string Marca = "Cerrando la sesión con ";
        private const int IdDesconexion = 9301;
        private const int IdDetras = 9302;

        [Fact]
        public async Task DesconexionCanceladaConSuCierreEmpezado_LoDeDetrasCorreEnLaConexionNueva()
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
            try
            {
                // Con un guardarSalida: su borrado, con el servidor congelado, retiene el cierre de la sesión hasta su tope (sin él,
                // el cierre terminaba enseguida y el ssh_disconnect respondía antes de la cancelación).
                (bool isErrorAbrir, string abrir) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo guardado", ["esperarSegundos"] = 30, ["guardarSalida"] = true });
                _ = isErrorAbrir.Should().BeFalse(abrir);
                congelados = sshd.Sshd.ProcesosDeConexion();
                _ = congelados.Should().NotBeEmpty();
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', congelados.Select(p => $"'{p}'"))}");

                // Act: las dos en una escritura; cuando el cierre de la sesión ha empezado (ya fuera del gestor), la cancelación.
                await cliente.EnviarLineasJuntasAsync(
                    Linea(IdDesconexion, "ssh_disconnect", new JsonObject { ["destino"] = destino }),
                    Linea(IdDetras, "ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"touch '{ruta}'; echo detras", ["esperarSegundos"] = 30 }));
                await EsperasPrueba.EsperarHastaAsync(() => cliente.ErroresLeidos.Contains(Marca + destino, StringComparison.Ordinal), EsperasPrueba.LimiteShell);
                await cliente.EnviarLineaSinRespuestaAsync(Cancelacion(IdDesconexion));
                HashSet<int> vistas = [];
                (bool isError, string texto) = await RespuestaAsync(cliente, IdDetras, vistas);

                // Assert
                salida.WriteLine($"DESENLACE caso=disconnect_cancelado error={isError} archivo={File.Exists(ruta)} disconnect_respondio={vistas.Contains(IdDesconexion)} texto='{texto}'");
                _ = vistas.Should().NotContain(IdDesconexion, "el ssh_disconnect se canceló con su cierre en curso: no responde");
                _ = isError.Should().BeFalse($"el ssh_disconnect cancelado ya había sacado la sesión del gestor: lo de detrás va a la conexión nueva: '{texto}'");
                _ = File.Exists(ruta).Should().BeTrue("lo de detrás corrió en la conexión nueva");

                // Después, con el servidor descongelado, el cierre de la conexión vieja termina (sus sshd-session desaparecen) sin
                // llevarse la nueva: otro ssh_exec corre en ella y queda una sola sesión, conectada.
                string[] viejos = congelados;
                _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', viejos.Select(p => $"'{p}'"))}");
                congelados = [];
                await EsperasPrueba.EsperarHastaAsync(() => !sshd.Sshd.ProcesosDeConexion().Intersect(viejos).Any(), EsperasPrueba.LimiteShell);
                (bool isErrorDespues, string despues) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo despues-del-cierre", ["esperarSegundos"] = 30 });
                (_, string estado) = await cliente.LlamarAsync("ssh_status", new JsonObject { ["destino"] = destino });
                salida.WriteLine($"DESENLACE caso=tras_el_cierre_viejo error={isErrorDespues} estado='{estado}'");
                _ = isErrorDespues.Should().BeFalse(despues);
                _ = despues.Should().Contain("despues-del-cierre");
                _ = (JsonNode.Parse(estado)?["sesiones"] as JsonArray).Should().ContainSingle(estado)
                    .Which!["isConectada"]!.GetValue<bool>().Should().BeTrue(estado);
            }
            finally
            {
                if (congelados.Length > 0)
                    _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', congelados.Select(p => $"'{p}'"))}");
            }
        }

        [Fact]
        public async Task DesconexionCanceladaEsperandoEnElFiltro_LoDeDetrasFallaSinEnviarNada()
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
            string ruta = Path.Combine(sshd.Directorio, "tras_el_disconnect_cancelado_en_el_filtro.txt");
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno, isSinLeerErrores: true);
            cliente.EmpezarALeerErrores();
            try
            {
                (bool isErrorAbrir, string abrir) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "true; echo guardado", ["esperarSegundos"] = 30, ["guardarSalida"] = true });
                _ = isErrorAbrir.Should().BeFalse(abrir);
                congelados = sshd.Sshd.ProcesosDeConexion();
                _ = congelados.Should().NotBeEmpty();
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', congelados.Select(p => $"'{p}'"))}");

                // Act: un reset (su borrado del guardarSalida no responde), el ssh_disconnect que lo espera y lo de detrás; la
                // cancelación, con el ssh_disconnect aún en el filtro (sin sacar nada del gestor: no hay «Cerrando la sesión»).
                await cliente.EnviarLineasJuntasAsync(
                    Linea(9300, "ssh_reset_shell", new JsonObject { ["destino"] = destino }),
                    Linea(IdDesconexion, "ssh_disconnect", new JsonObject { ["destino"] = destino }),
                    Linea(IdDetras, "ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"touch '{ruta}'", ["esperarSegundos"] = 30 }));
                await EsperasPrueba.EsperarHastaAsync(() => cliente.ErroresLeidos.Contains("Se cierra el canal del shell de " + destino, StringComparison.Ordinal), EsperasPrueba.LimiteShell);
                bool isCierreEmpezado = cliente.ErroresLeidos.Contains(Marca + destino, StringComparison.Ordinal);
                await cliente.EnviarLineaSinRespuestaAsync(Cancelacion(IdDesconexion));
                _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', congelados.Select(p => $"'{p}'"))}");
                congelados = [];
                (bool isError, string texto) = await RespuestaAsync(cliente, IdDetras, []);

                // Assert
                salida.WriteLine($"DESENLACE caso=disconnect_cancelado_en_el_filtro error={isError} archivo={File.Exists(ruta)} texto='{texto}'");
                _ = isCierreEmpezado.Should().BeFalse("el ssh_disconnect esperaba al reset en el filtro");
                _ = isError.Should().BeTrue(texto);
                _ = texto.Should().StartWith($"No se ha enviado nada: el ssh_disconnect de {destino} lanzado antes que esta llamada no se completó: el cliente lo canceló, sin respuesta,");
                _ = File.Exists(ruta).Should().BeFalse("lo de detrás no llegó al servidor");
            }
            finally
            {
                if (congelados.Length > 0)
                    _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', congelados.Select(p => $"'{p}'"))}");
            }
        }

        private static string Linea(int id, string herramienta, JsonObject argumentos) =>
            new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = herramienta, ["arguments"] = argumentos } }.ToJsonString();

        private static string Cancelacion(int id) =>
            new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = id, ["reason"] = "prueba" } }.ToJsonString();

        // La respuesta con ese id, pidiendo ssh_status sin destino (no espera a nada) hasta que llegue, con una pausa corta entre
        // pedidas (sin ella, la espera giraba con miles de llamadas por segundo).
        // vistas: los ids de las respuestas que pasan por aquí.
        private static async Task<(bool IsError, string Texto)> RespuestaAsync(ClienteMcpBinario cliente, int id, HashSet<int> vistas)
        {
            long limite = Environment.TickCount64 + (long)EsperasPrueba.LimiteShell.TotalMilliseconds;
            int siguiente = 9400;
            while (Environment.TickCount64 < limite)
            {
                JsonNode respuesta = await cliente.EnviarLineaAsync(Linea(siguiente++, "ssh_status", []));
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
