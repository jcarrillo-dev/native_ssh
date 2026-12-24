using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Un tools/call que repite el id de una petición aún en vuelo (su llegada sigue anotada) se rechaza en el transporte con
    // -32600, sin entregarlo al SDK: antes se entregaba sin llegada propia y lo de detrás no lo esperaba. Se responde sin tocar
    // la llegada de la primera, que sigue en vuelo, y lo que llegó apartado con el repetido se suelta. El secreto de la primera
    // queda envenenado, como un id repetido en vuelo. El repetido rechazado es un ssh_set_readonly que no marcó nada:
    // lo que lo esperaba con él en curso (el ssh_exec de detrás) espera a la primera y después falla sin llamar a su herramienta.
    public sealed partial class TransporteStdioTests
    {
        [Fact]
        public async Task IdEnVuelo_SeRechazaConInvalidRequestSinEntregarYLaPrimeraSigueEnVuelo()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string setCwd = $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}";
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"ls\"}}";
            string texto = Linea(7, "ssh_set_cwd", setCwd) + "\n" + Linea(7, "ssh_set_readonly", "{\"destino\":\"*\"}") + "\n" + Linea(8, "ssh_exec", exec) + "\n";
            // Con trozos de 9 bytes, la línea del ssh_exec empieza a llegar en la lectura que cierra la del ssh_set_readonly
            // repetido: lo tuvo en curso (se rechaza después de esa lectura). Si un cambio del texto la hiciera empezar en la
            // lectura siguiente, contaría como llegada después del rechazo («ya respondió») y no lo esperaría.
            int inicioDelExec = Encoding.UTF8.GetByteCount(texto) - Encoding.UTF8.GetByteCount(Linea(8, "ssh_exec", exec) + "\n");

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 9, llegadas);
            await using TransporteStdio dispuesto = transporte;
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult> enExec = llegadas.Filtro(LlegadasPeticionesTests.Inmediato(execLlamado))(LlegadasPeticionesTests.Contexto(new RequestId(8), "ssh_exec", exec), default).AsTask();
            bool isExecConLaPrimeraEnVuelo = execLlamado.Task.IsCompleted;
            TaskCompletionSource setCwdLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = await llegadas.Filtro(LlegadasPeticionesTests.Inmediato(setCwdLlamado))(LlegadasPeticionesTests.Contexto(new RequestId(7), "ssh_set_cwd", setCwd), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            _ = await enExec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = (inicioDelExec % 9).Should().NotBe(0, "el ssh_exec empieza a llegar en la misma lectura que cierra el ssh_set_readonly repetido");
            _ = mensajes.Select(m => ((JsonRpcRequest)m).Id.ToString()).Should().Equal("7", "8");
            _ = ((JsonRpcRequest)mensajes[0]).Params!["name"]!.GetValue<string>().Should().Be("ssh_set_cwd", "se entrega la primera, no la repetida");
            _ = respuestas.Should().ContainSingle();
            JsonNode rechazo = JsonNode.Parse(respuestas[0])!;
            _ = rechazo["id"]!.GetValue<int>().Should().Be(7);
            _ = rechazo["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.InvalidRequest);
            _ = rechazo["error"]!["message"]!.GetValue<string>().Should().Contain("same id is still in progress");
            _ = isExecConLaPrimeraEnVuelo.Should().BeFalse("la llegada del ssh_set_cwd de la primera sigue, y el ssh_exec de detrás la espera");
            CallToolResult resultadoExec = await enExec;
            _ = execLlamado.Task.IsCompleted.Should().BeFalse("el ssh_set_readonly repetido, rechazado, no marcó nada: lo de detrás no sigue");
            _ = ((TextContentBlock)resultadoExec.Content[0]).Text.Should().StartWith("No se ha enviado nada: el ssh_set_readonly lanzado antes que esta llamada no marcó nada");
            _ = transporte.BuferParaPruebas.IndexOfAnyExcept((byte)0).Should().Be(-1);
        }

        // No solo un tools/call: cualquier petición con el id de una llamada en vuelo (un ping, un tools/list) se rechaza igual, porque
        // su respuesta también terminaría la llegada de la primera si aún no hubiera empezado.
        [Theory]
        [InlineData("ping")]
        [InlineData("tools/list")]
        public async Task IdEnVueloEnOtraPeticion_SeRechazaSinEntregarYLaPrimeraSigueEnVuelo(string metodo)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string setCwd = $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}";
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"ls\"}}";
            string texto = Linea(7, "ssh_set_cwd", setCwd) + "\n" + $"{{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"{metodo}\"}}" + "\n" + Linea(8, "ssh_exec", exec) + "\n";

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 9, llegadas);
            await using TransporteStdio dispuesto = transporte;
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult> enExec = llegadas.Filtro(LlegadasPeticionesTests.Inmediato(execLlamado))(LlegadasPeticionesTests.Contexto(new RequestId(8), "ssh_exec", exec), default).AsTask();
            bool isExecConLaPrimeraEnVuelo = execLlamado.Task.IsCompleted;
            TaskCompletionSource setCwdLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = await llegadas.Filtro(LlegadasPeticionesTests.Inmediato(setCwdLlamado))(LlegadasPeticionesTests.Contexto(new RequestId(7), "ssh_set_cwd", setCwd), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            _ = await enExec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = mensajes.Select(m => ((JsonRpcRequest)m).Method).Should().Equal("tools/call", "tools/call");
            _ = respuestas.Should().ContainSingle();
            JsonNode rechazo = JsonNode.Parse(respuestas[0])!;
            _ = rechazo["id"]!.GetValue<int>().Should().Be(7);
            _ = rechazo["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.InvalidRequest);
            _ = isExecConLaPrimeraEnVuelo.Should().BeFalse("la llegada del ssh_set_cwd de la primera sigue");
            _ = execLlamado.Task.IsCompleted.Should().BeTrue();
        }

        [Fact]
        public async Task IdEnVueloConSecreto_LaPrimeraQuedaEnvenenadaYElRepetidoSeRechaza()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            SecretosEntrantes secretos = new();
            string texto = Linea(9, "ssh_input", "{\"id\":\"x\",\"texto\":\"SECRETO-UNO\",\"secreto\":true}") + "\n" + Linea(9, "ssh_input", "{\"id\":\"x\",\"texto\":\"SECRETO-DOS\",\"secreto\":true}") + "\n";
            MemoryStream salida = new();
            await using TransporteStdio transporte = new(new EntradaEnTrozosStream(Encoding.UTF8.GetBytes(texto), 5), salida, llegadas, null, secretos);
            List<JsonRpcMessage> mensajes = [];
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));

            // Act
            await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                mensajes.Add(mensaje);
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            SecretoApartado? apartado = secretos.Tomar(mensajes.Single().Context?.Items, new RequestId(9));

            // Assert
            _ = respuestas.Should().ContainSingle();
            _ = JsonNode.Parse(respuestas[0])!["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.InvalidRequest);
            _ = apartado.Should().NotBeNull();
            _ = apartado!.Rechazo.Should().Be(SecretosEntrantes.MensajeIdRepetido, "con un id repetido en vuelo se rechazan los dos");
            _ = transporte.BuferParaPruebas.IndexOfAnyExcept((byte)0).Should().Be(-1);
        }

        // Lo que se apartó con el repetido se suelta al rechazarlo: su contenido volcado sale de la bandeja y su secreto, de lo
        // anotado; lo de la primera sigue (su volcado y su secreto, hasta que se le responda).
        [Fact]
        public async Task IdEnVuelo_LoApartadoConElRepetidoSeSuelta()
        {
            // Arrange
            string raiz = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_stdio_idenvuelo_{Guid.NewGuid():N}")).FullName;
            try
            {
                string rutaBandeja = Path.Combine(raiz, "bandeja");
                BandejaLocal.Crear(rutaBandeja, raiz, Environment.UserName).Asegurar();
                LlegadasPeticiones llegadas = new(TimeProvider.System);
                SecretosEntrantes secretos = new();
                ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(rutaBandeja, raiz, Environment.UserName), umbral: 1024);
                string entrada =
                    Linea(5, "ssh_write_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/tmp/x\",\"contenido\":\"{new string('A', 2048)}\"}}") + "\n"
                    + Linea(5, "ssh_write_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/tmp/y\",\"contenido\":\"{new string('B', 2048)}\"}}") + "\n"
                    + Linea(6, "ssh_input", "{\"id\":\"1\",\"texto\":\"SECRETO-UNO\",\"secreto\":true}") + "\n"
                    + Linea(6, "ssh_input", "{\"id\":\"1\",\"texto\":\"SECRETO-DOS\",\"secreto\":true}") + "\n"
                    + Linea(7, "ssh_read_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"f\"}}") + "\n";
                MemoryStream salida = new();
                await using TransporteStdio transporte = new(new EntradaEnTrozosStream(Encoding.UTF8.GetBytes(entrada), 128, isSinFin: true), salida, llegadas, null, secretos, contenidos);
                using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));

                // Act: llegan al SDK la primera de cada id y la lectura (que dice que el transporte ya leyó todo lo de antes).
                JsonRpcRequest escritura = (JsonRpcRequest)await transporte.MessageReader.ReadAsync(plazo.Token);
                JsonRpcRequest entradaSecreta = (JsonRpcRequest)await transporte.MessageReader.ReadAsync(plazo.Token);
                JsonRpcRequest lectura = (JsonRpcRequest)await transporte.MessageReader.ReadAsync(plazo.Token);
                // Los rechazos de los repetidos se pidieron antes de entregar la lectura, pero salen en otro hilo: se espera a que
                // salgan antes de mirar la salida.
                await transporte.RespuestaDelLectorParaPruebas.WaitAsync(plazo.Token);
                JsonNode[] respuestas = [.. Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(r => JsonNode.Parse(r)!)];

                // Assert
                _ = new[] { escritura.Id, entradaSecreta.Id, lectura.Id }.Should().Equal(new RequestId(5), new RequestId(6), new RequestId(7));
                _ = contenidos.Vivos.Should().Be(1, "el volcado del repetido sale de la bandeja; el de la primera sigue");
                _ = secretos.Pendientes.Should().Be(1, "solo sigue anotado el secreto de la primera");
                _ = llegadas.Pendientes.Should().Be(3);
                _ = respuestas.Select(r => r["id"]!.GetValue<int>()).Should().Equal(5, 6);
                _ = respuestas.Select(r => r["error"]!["code"]!.GetValue<int>()).Should().AllBeEquivalentTo((int)McpErrorCode.InvalidRequest);

                // Y al responder a las primeras no queda nada del repetido (ni otra anotación de su secreto con ese id).
                await transporte.SendMessageAsync(new JsonRpcError { Id = new RequestId(5), Error = new JsonRpcErrorDetail { Code = (int)McpErrorCode.InvalidParams, Message = "rechazado" } }, plazo.Token);
                await transporte.SendMessageAsync(new JsonRpcError { Id = new RequestId(6), Error = new JsonRpcErrorDetail { Code = (int)McpErrorCode.InvalidParams, Message = "rechazado" } }, plazo.Token);
                _ = contenidos.Vivos.Should().Be(0);
                _ = secretos.Pendientes.Should().Be(0, "el secreto del repetido no siguió anotado con el id de la primera");
            }
            finally
            {
                Directory.Delete(raiz, recursive: true);
            }
        }
        // Al revés: un ping (o cualquier otra petición entregada) sigue en vuelo y llega un tools/call con su mismo id. Se
        // rechaza con -32600 sin entregarse ni anotar su llegada: si no, la respuesta del ping la daba por terminada antes de que
        // empezara, y lo de detrás dejaba de esperarla (medido con un ssh_set_readonly: el ssh_exec de detrás llegó al servidor
        // antes de la marca de solo lectura).
        [Fact]
        public async Task IdDeUnPingEnVuelo_UnToolsCallConEseIdSeRechazaSinEntregarNiAnotar()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"ls\"}}";
            string texto = "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"ping\"}\n" + Linea(7, "ssh_set_readonly", $"{{\"destino\":\"{Destino}\"}}") + "\n" + Linea(8, "ssh_exec", exec) + "\n";

            // Act
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream salida) = await LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 9, llegadas);
            await using TransporteStdio dispuesto = transporte;
            string[] respuestas = Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            int anotadas = llegadas.Pendientes;

            // Assert
            _ = mensajes.Select(m => ((JsonRpcRequest)m).Method).Should().Equal("ping", "tools/call");
            _ = ((JsonRpcRequest)mensajes[1]).Id.ToString().Should().Be("8");
            _ = respuestas.Should().ContainSingle();
            JsonNode rechazo = JsonNode.Parse(respuestas[0])!;
            _ = rechazo["id"]!.GetValue<int>().Should().Be(7);
            _ = rechazo["error"]!["code"]!.GetValue<int>().Should().Be((int)McpErrorCode.InvalidRequest);
            _ = anotadas.Should().Be(1, "solo se anota la llegada del ssh_exec: la del tools/call rechazado, no");
        }

        // Reutilizar un id en cuanto sale la respuesta de su petición (un ping o un tools/call) no se rechaza: el id deja de
        // estar en vuelo al salir su respuesta, antes de escribirla.
        [Fact]
        public async Task IdReutilizadoTrasLaRespuesta_PingYToolsCall_NoSeRechaza()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Pipe entrada = new();
            MemoryStream salida = new();
            await using TransporteStdio transporte = new(entrada.Reader.AsStream(), salida, llegadas, null);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));
            string lectura = $"{{\"destino\":\"{Destino}\",\"ruta\":\"f\"}}";
            string[] lineas =
            [
                "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"ping\"}",
                Linea(7, "ssh_read_file", lectura),
                "{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"ping\"}",
                Linea(7, "ssh_read_file", lectura)
            ];
            List<string> entregadas = [];

            // Act: cada línea llega cuando ya salió la respuesta de la anterior, con el mismo id.
            foreach (string linea in lineas)
            {
                _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(linea + "\n"), plazo.Token);
                JsonRpcRequest entregada = (JsonRpcRequest)await transporte.MessageReader.ReadAsync(plazo.Token);
                entregadas.Add(entregada.Method);
                await transporte.SendMessageAsync(new JsonRpcResponse { Id = entregada.Id, Result = new JsonObject() }, plazo.Token);
            }

            await entrada.Writer.CompleteAsync();
            string[] rechazos = [.. Encoding.UTF8.GetString(salida.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(r => JsonNode.Parse(r)!["error"] is not null)];

            // Assert
            _ = entregadas.Should().Equal("ping", "tools/call", "ping", "tools/call");
            _ = rechazos.Should().BeEmpty();
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // El rechazo de una petición con el id de otra en vuelo queda en el log como aviso (EventId 123), sin su contenido.
        [Fact]
        public async Task IdEnVuelo_ElRechazoQuedaEnElLogSinSuContenido()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            using LoggerPrueba logger = new();
            string setCwd = $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}";
            string texto = Linea(7, "ssh_set_cwd", setCwd) + "\n" + Linea(7, "ssh_exec", $"{{\"destino\":\"{Destino}\",\"comando\":\"echo CONTENIDO_DEL_REPETIDO\"}}") + "\n";
            MemoryStream salida = new();
            List<JsonRpcMessage> mensajes = [];
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));

            // Act
            await using (TransporteStdio transporte = new(new EntradaEnTrozosStream(Encoding.UTF8.GetBytes(texto), 9), salida, llegadas, new FabricaLogsPrueba(logger)))
                await foreach (JsonRpcMessage mensaje in transporte.MessageReader.ReadAllAsync(plazo.Token))
                    mensajes.Add(mensaje);

            // Assert
            _ = mensajes.Should().ContainSingle();
            EntradaLog registro = logger.Entradas.Should().ContainSingle(e => e.Evento == 123).Which;
            _ = registro.Nivel.Should().Be(LogLevel.Warning);
            _ = registro.Mensaje.Should().Be("Se rechazó una petición JSON-RPC con el id de otra que sigue en curso (Invalid Request); su contenido no se registra.");
            _ = logger.Entradas.Should().NotContain(e => e.Mensaje.Contains("CONTENIDO_DEL_REPETIDO", StringComparison.Ordinal));
        }

        // Las pruebas del log del transporte: toda categoría escribe en el mismo registro de prueba.
        private sealed class FabricaLogsPrueba(LoggerPrueba logger) : ILoggerFactory
        {
            public void AddProvider(ILoggerProvider provider)
            {
            }

            public ILogger CreateLogger(string categoryName) => logger;

            public void Dispose()
            {
            }
        }
    }
}
