using System.Text;
using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Por stdio, el orden de llegada de las llamadas (LlegadasPeticiones; la lectura de stdin la hace TransporteStdio). Lo
    // que depende del directorio de trabajo espera a los ssh_set_cwd del mismo destino que llegaron antes, aunque el SDK
    // empiece a atenderlos en otro orden.
    public sealed partial class LlegadasPeticionesTests
    {
        private const string Destino = "ana@servidor";

        internal static string Linea(object id, string herramienta, string argumentos) =>
            $"{{\"jsonrpc\":\"2.0\",\"id\":{JsonSerializer.Serialize(id)},\"method\":\"tools/call\",\"params\":{{\"name\":\"{herramienta}\",\"arguments\":{argumentos}}}}}";

        // El contexto exige un servidor; no se arranca (nadie lee su transporte).
        private static readonly McpServer Servidor = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        internal static RequestContext<CallToolRequestParams> Contexto(RequestId id, string herramienta, string argumentos)
        {
            Dictionary<string, JsonElement> valores = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(argumentos)!;
            JsonRpcRequest peticion = new() { Id = id, Method = "tools/call" };
            return new RequestContext<CallToolRequestParams>(Servidor, peticion, new CallToolRequestParams { Name = herramienta, Arguments = valores });
        }

        // Un siguiente del filtro que no termina hasta que la prueba lo suelta.
        private static (McpRequestHandler<CallToolRequestParams, CallToolResult> Siguiente, TaskCompletionSource Soltar, TaskCompletionSource Llamado) Retenido()
        {
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return (async (_, _) =>
            {
                _ = llamado.TrySetResult();
                await soltar.Task;
                return new CallToolResult();
            }, soltar, llamado);
        }

        internal static McpRequestHandler<CallToolRequestParams, CallToolResult> Inmediato(TaskCompletionSource llamado) =>
            (_, _) =>
            {
                _ = llamado.TrySetResult();
                return ValueTask.FromResult(new CallToolResult());
            };

        [Theory]
        [InlineData(7, "n:7")]
        [InlineData("abc", "s:abc")]
        public void TryLeerLlamada_SacaIdHerramientaYDestino(object id, string esperado)
        {
            // Act
            bool isLlamada = LlegadasPeticiones.TryLeerLlamada(Encoding.UTF8.GetBytes(Linea(id, "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}")), out string? leido, out string? herramienta, out string? destino);

            // Assert
            _ = isLlamada.Should().BeTrue();
            RequestId delSdk = id is int numero ? new RequestId(numero) : new RequestId((string)id);
            _ = leido.Should().Be(esperado).And.Be(LlegadasPeticiones.Clave(delSdk), "la misma clave que en el filtro");
            _ = herramienta.Should().Be("ssh_set_cwd");
            _ = destino.Should().Be(Destino);
        }

        [Theory]
        [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}")]
        [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}")]
        [InlineData("no es json")]
        [InlineData("[1,2]")]
        public void TryLeerLlamada_OtrosMensajes_NoSonLlamadas(string linea) =>
            _ = LlegadasPeticiones.TryLeerLlamada(Encoding.UTF8.GetBytes(linea), out _, out _, out _).Should().BeFalse();

        [Theory]
        [InlineData("ssh_exec", "{\"comando\":\"ls\"}", true)]
        [InlineData("ssh_set_cwd", "{\"ruta\":\"/srv\"}", true)]
        [InlineData("ssh_info", "{\"destino\":\"ana@srv\"}", true)]
        [InlineData("ssh_read_file", "{\"ruta\":\"f.txt\"}", true)]
        [InlineData("ssh_read_file", "{\"ruta\":\"/etc/f.txt\"}", false)]
        [InlineData("ssh_read_file", "{\"ruta\":\"~/f.txt\"}", false)]
        [InlineData("ssh_read_file", "{\"ruta\":\"~\"}", false)]
        [InlineData("ssh_read_file", "{\"ruta\":\"~otro/f.txt\"}", true)]
        [InlineData("ssh_stat", "{\"rutas\":[\"/a\",\"~/b\"]}", false)]
        [InlineData("ssh_search", "{\"patron\":\"x\"}", true)]
        [InlineData("ssh_stat", "{\"rutas\":[\"/a\",\"/b\"]}", false)]
        [InlineData("ssh_stat", "{\"rutas\":[\"/a\",\"b\"]}", true)]
        [InlineData("ssh_upload_file", "{\"nombreLocal\":\"a\",\"ruta\":\"a.bin\"}", true)]
        [InlineData("ssh_upload_file", "{\"nombreLocal\":\"a\",\"ruta\":\"/srv/a.bin\"}", false)]
        [InlineData("ssh_upload_file", "{\"nombreLocal\":\"a\",\"ruta\":\"~/a.bin\"}", false)]
        [InlineData("ssh_download_file", "{\"ruta\":\"b.bin\",\"nombreLocal\":\"b\"}", true)]
        [InlineData("ssh_download_file", "{\"ruta\":\"/srv/b.bin\",\"nombreLocal\":\"b\"}", false)]
        [InlineData("ssh_status", "{}", false)]
        [InlineData("ssh_output", "{\"id\":\"x\"}", false)]
        [InlineData("ssh_cancel", "{\"id\":\"x\"}", false)]
        public void DependeDelDirectorio(string herramienta, string argumentos, bool isEsperado) =>
            _ = LlegadasPeticiones.DependeDelDirectorio(herramienta, JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(argumentos)).Should().Be(isEsperado);

        // El SDK empieza la lectura (llegó la segunda) antes que el ssh_set_cwd (llegó el primero): la lectura espera.
        [Fact]
        public async Task LecturaRelativaQueEmpiezaAntes_EsperaAlSetCwdQueLlegoAntes()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}")));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_read_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"f.txt\"}}")));
            TaskCompletionSource lecturaLlamada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            (McpRequestHandler<CallToolRequestParams, CallToolResult> cambio, TaskCompletionSource soltar, TaskCompletionSource cambioLlamado) = Retenido();

            // Act
            Task<CallToolResult> lectura = llegadas.Filtro(Inmediato(lecturaLlamada))(Contexto(new RequestId(2), "ssh_read_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"f.txt\"}}"), default).AsTask();
            await Task.Delay(100);
            bool isAntes = lecturaLlamada.Task.IsCompleted;
            Task<CallToolResult> setCwd = llegadas.Filtro(cambio)(Contexto(new RequestId(1), "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}"), default).AsTask();
            await cambioLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            bool isDuranteElCambio = lecturaLlamada.Task.IsCompleted;
            soltar.SetResult();
            _ = await setCwd;
            _ = await lectura.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isAntes.Should().BeFalse();
            _ = isDuranteElCambio.Should().BeFalse("la lectura espera a que ssh_set_cwd responda");
            _ = lecturaLlamada.Task.IsCompleted.Should().BeTrue();
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // El «sándwich»: 'set_cwd a; X; set_cwd b' en el mismo lote. Si el SDK empieza 'set_cwd b'
        // antes que X, b espera a que X termine (barrera): X nunca cae en b.
        [Fact]
        public async Task SetCwdPosterior_EsperaALaDependienteQueLlegoAntes()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            static string cwd(string r) => $"{{\"destino\":\"{Destino}\",\"ruta\":\"{r}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", cwd("/a"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", $"{{\"destino\":\"{Destino}\",\"comando\":\"pwd\"}}")));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_set_cwd", cwd("/b"))));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> cambioA, TaskCompletionSource soltarA, TaskCompletionSource llamadoA) = Retenido();
            (McpRequestHandler<CallToolRequestParams, CallToolResult> exec, TaskCompletionSource soltarX, TaskCompletionSource llamadoX) = Retenido();
            TaskCompletionSource llamadoB = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act: el SDK empieza b, luego X, luego a.
            Task<CallToolResult> b = llegadas.Filtro(Inmediato(llamadoB))(Contexto(new RequestId(3), "ssh_set_cwd", cwd("/b")), default).AsTask();
            Task<CallToolResult> x = llegadas.Filtro(exec)(Contexto(new RequestId(2), "ssh_exec", $"{{\"destino\":\"{Destino}\",\"comando\":\"pwd\"}}"), default).AsTask();
            Task<CallToolResult> a = llegadas.Filtro(cambioA)(Contexto(new RequestId(1), "ssh_set_cwd", cwd("/a")), default).AsTask();
            await llamadoA.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            bool isXAntesDeA = llamadoX.Task.IsCompleted;
            soltarA.SetResult();
            await llamadoX.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            bool isBDuranteX = llamadoB.Task.IsCompleted;
            soltarX.SetResult();
            _ = await Task.WhenAll(a, x, b).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isXAntesDeA.Should().BeFalse("X espera al set_cwd a, que llegó antes");
            _ = isBDuranteX.Should().BeFalse("set_cwd b espera a X, que llegó antes");
            _ = llamadoB.Task.IsCompleted.Should().BeTrue();
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // ssh_info dice el directorio de trabajo y sondea en él: un ssh_set_cwd que llega después la espera aunque el SDK lo
        // empiece antes (no le cambia el directorio a mitad).
        [Fact]
        public async Task SetCwdPosterior_EsperaASshInfoQueLlegoAntes()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string info = $"{{\"destino\":\"{Destino}\"}}";
            string cwd = $"{{\"destino\":\"{Destino}\",\"ruta\":\"/b\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_info", info)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_set_cwd", cwd)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> sondeo, TaskCompletionSource soltarInfo, TaskCompletionSource llamadoInfo) = Retenido();
            TaskCompletionSource llamadoCwd = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act: el SDK empieza el ssh_set_cwd y después ssh_info.
            Task<CallToolResult> b = llegadas.Filtro(Inmediato(llamadoCwd))(Contexto(new RequestId(2), "ssh_set_cwd", cwd), default).AsTask();
            Task<CallToolResult> i = llegadas.Filtro(sondeo)(Contexto(new RequestId(1), "ssh_info", info), default).AsTask();
            await llamadoInfo.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            bool isCwdDuranteInfo = llamadoCwd.Task.IsCompleted;
            soltarInfo.SetResult();
            _ = await Task.WhenAll(i, b).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isCwdDuranteInfo.Should().BeFalse("el ssh_set_cwd espera a ssh_info, que llegó antes");
            _ = llamadoCwd.Task.IsCompleted.Should().BeTrue();
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // Otro destino, una ruta absoluta o lo que no depende del directorio no esperan al ssh_set_cwd. (Lo que llegó antes
        // que él no lo espera y él lo espera a ello: SetCwdPosterior_EsperaALaDependienteQueLlegoAntes.)
        [Theory]
        [InlineData(3, "ssh_read_file", "otro@servidor", "f.txt")]
        [InlineData(3, "ssh_read_file", Destino, "/etc/f.txt")]
        [InlineData(3, "ssh_status", Destino, "f.txt")]
        public async Task LoQueNoDependeDelCambio_NoEspera(int id, string herramienta, string destino, string ruta)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string argumentos = $"{{\"destino\":\"{destino}\",\"ruta\":\"{ruta}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}")));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(id, herramienta, argumentos)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> cambio, TaskCompletionSource soltar, TaskCompletionSource cambioLlamado) = Retenido();
            Task<CallToolResult> setCwd = llegadas.Filtro(cambio)(Contexto(new RequestId(1), "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}"), default).AsTask();
            await cambioLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            _ = await llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(id), herramienta, argumentos), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            soltar.SetResult();
            _ = await setCwd;

            // Assert
            _ = llamado.Task.IsCompleted.Should().BeTrue();
        }

        // Una llamada sin llegada propia (su línea no se entendió) espera a todos los ssh_set_cwd en curso de su destino.
        [Fact]
        public async Task SinLlegadaPropia_EsperaATodosLosSetCwdEnCursoDelDestino()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}")));
            llegadas.AnotarLinea("{no es json"u8);
            (McpRequestHandler<CallToolRequestParams, CallToolResult> cambio, TaskCompletionSource soltar, TaskCompletionSource cambioLlamado) = Retenido();
            Task<CallToolResult> setCwd = llegadas.Filtro(cambio)(Contexto(new RequestId(1), "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}"), default).AsTask();
            await cambioLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> escritura = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_write_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"g.txt\"}}"), default).AsTask();
            await Task.Delay(100);
            bool isAntes = llamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await setCwd;
            _ = await escritura.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isAntes.Should().BeFalse();
        }

        // Una llegada de ssh_set_cwd cuya llamada nunca pasa por el filtro (el SDK la rechazó) no caduca por tiempo: lo que
        // depende de ella la espera hasta que sale su respuesta, y entonces falla sin llamar a su herramienta (no se fijó).
        // Nadie espera por ella indefinidamente: la suelta su respuesta (o su cancelación, en SINCADUCIDAD). Antes caducaba a
        // los 10 s y, si el SDK la entregaba después, lo de detrás ya había seguido sin ella.
        [Fact]
        public async Task SetCwdQueNoLlegaAlFiltro_NoCaducaYLaSueltaSuRespuesta()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}")));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_read_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"f.txt\"}}")));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> lectura = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_read_file", $"{{\"destino\":\"{Destino}\",\"ruta\":\"f.txt\"}}"), default).AsTask();
            bool isAntes = llamado.Task.IsCompleted;
            reloj.Disparar();
            int pendientesTrasDisparar = llegadas.Pendientes;
            bool isTrasDisparar = lectura.IsCompleted;
            llegadas.Responder(new RequestId(1));
            CallToolResult resultado = await lectura.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isAntes.Should().BeFalse();
            _ = pendientesTrasDisparar.Should().Be(2, "la llegada del ssh_set_cwd no caduca por tiempo");
            _ = isTrasDisparar.Should().BeFalse();
            _ = llamado.Task.IsCompleted.Should().BeFalse("el ssh_set_cwd no se fijó: no se llama a la herramienta de la lectura");
            _ = resultado.IsError.Should().BeTrue();
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // El tope corto de las esperas del filtro (lo que depende del directorio esperando a un ssh_set_cwd en curso) es de 120 s
        // y corre con el reloj de la clase, como el del turno y la caducidad: su temporizador es de 120 s y, al vencer, la espera
        // termina con el mensaje del tope.
        [Fact]
        public async Task TopeCorto_LaEsperaAUnSetCwdEsDe120sConElRelojDeLaClase()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            string setCwd = $"{{\"destino\":\"{Destino}\",\"ruta\":\"/b\"}}";
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"ls\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", setCwd)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", exec)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> largo, TaskCompletionSource soltar, TaskCompletionSource llamado) = Retenido();
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult> cwd = llegadas.Filtro(largo)(Contexto(new RequestId(1), "ssh_set_cwd", setCwd), default).AsTask();
            await llamado.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Act
            Task<CallToolResult> b = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", exec), default).AsTask();
            await EsperarHastaAsync(() => reloj.Plazos.Contains(TimeSpan.FromSeconds(120)));
            reloj.Disparar();
            CallToolResult resultado = await b.WaitAsync(TimeSpan.FromSeconds(5));
            soltar.SetResult();
            _ = await cwd;

            // Assert
            _ = resultado.IsError.Should().BeTrue();
            _ = ((TextContentBlock)resultado.Content[0]).Text.Should().StartWith($"Hay un ssh_set_cwd de {Destino} lanzado antes que esta llamada que sigue en curso 120 s después de empezar a ejecutarse");
            _ = execLlamado.Task.IsCompleted.Should().BeFalse();
        }

        // Reloj cuyos temporizadores solo vencen cuando la prueba lo dice (Disparar).
        private sealed class RelojDeTemporizadores : TimeProvider
        {
            private readonly List<(TimerCallback Accion, object? Estado)> _temporizadores = [];
            private readonly List<TimeSpan> _plazos = [];

            // El plazo de cada temporizador creado, en orden (las pruebas miran qué tope usa cada espera).
            public TimeSpan[] Plazos
            {
                get
                {
                    lock (_temporizadores)
                        return [.. _plazos];
                }
            }

            // Cuántos temporizadores se han creado (para esperar, sin pausas fijas, a que alguien cree el suyo).
            public int Creados
            {
                get
                {
                    lock (_temporizadores)
                        return _temporizadores.Count;
                }
            }

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                lock (_temporizadores)
                {
                    _temporizadores.Add((callback, state));
                    _plazos.Add(dueTime);
                }

                return new TemporizadorInerte();
            }

            public void Disparar()
            {
                (TimerCallback Accion, object? Estado)[] copia;
                lock (_temporizadores)
                    copia = [.. _temporizadores];
                foreach ((TimerCallback accion, object? estado) in copia)
                    accion(estado);
            }

            private sealed class TemporizadorInerte : ITimer
            {
                public bool Change(TimeSpan dueTime, TimeSpan period) => true;

                public void Dispose()
                {
                }

                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }

        // Una línea de más de 64 KiB (un ssh_write_file o un ssh_exec grandes) también tiene su
        // llegada. En 'set_cwd a; X; set_cwd b', con X grande y el destino detrás de su texto largo, b espera a X.
        [Theory]
        [InlineData("ssh_write_file", 70 * 1024, 4096)]
        [InlineData("ssh_write_file", 1024 * 1024, 65536)]
        [InlineData("ssh_exec", 70 * 1024, 7)]
        [InlineData("ssh_exec", 1024 * 1024, 4093)]
        public async Task Sandwich_ConLineaGrande_SetCwdPosteriorEsperaALaGrande(string herramienta, int tamano, int trozo)
        {
            // Arrange
            static string cwd(string r) => $"{{\"destino\":\"{Destino}\",\"ruta\":\"{r}\"}}";
            string grande = Grande(tamano);
            string argumentos = herramienta == "ssh_write_file"
                ? $"{{\"contenido\":{JsonSerializer.Serialize(grande)},\"ruta\":\"w.txt\",\"destino\":\"{Destino}\"}}"
                : $"{{\"comando\":{JsonSerializer.Serialize("echo " + grande)},\"destino\":\"{Destino}\"}}";
            string texto = Linea(1, "ssh_set_cwd", cwd("/a")) + "\n" + Linea(2, herramienta, argumentos) + "\r\n" + Linea(3, "ssh_set_cwd", cwd("/b")) + "\n";
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            (TransporteStdio transporte, List<JsonRpcMessage> _, MemoryStream _) = await TransporteStdioTests.LeerTodoAsync(Encoding.UTF8.GetBytes(texto), trozo, llegadas);
            await transporte.DisposeAsync();
            (McpRequestHandler<CallToolRequestParams, CallToolResult> cambioA, TaskCompletionSource soltarA, TaskCompletionSource llamadoA) = Retenido();
            (McpRequestHandler<CallToolRequestParams, CallToolResult> x, TaskCompletionSource soltarX, TaskCompletionSource llamadoX) = Retenido();
            TaskCompletionSource llamadoB = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int pendientes = llegadas.Pendientes;

            // Act: el SDK empieza b, luego X, luego a.
            Task<CallToolResult> b = llegadas.Filtro(Inmediato(llamadoB))(Contexto(new RequestId(3), "ssh_set_cwd", cwd("/b")), default).AsTask();
            Task<CallToolResult> tareaX = llegadas.Filtro(x)(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask();
            Task<CallToolResult> a = llegadas.Filtro(cambioA)(Contexto(new RequestId(1), "ssh_set_cwd", cwd("/a")), default).AsTask();
            await llamadoA.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            bool isXAntesDeA = llamadoX.Task.IsCompleted;
            soltarA.SetResult();
            await llamadoX.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(100);
            bool isBDuranteX = llamadoB.Task.IsCompleted;
            soltarX.SetResult();
            _ = await Task.WhenAll(a, tareaX, b).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = pendientes.Should().Be(3, "también la línea grande tiene su llegada");
            _ = isXAntesDeA.Should().BeFalse("X espera al set_cwd a, que llegó antes");
            _ = isBDuranteX.Should().BeFalse("set_cwd b espera a X, que llegó antes");
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // SEC: el búfer de trabajo del lector (por el que pasa la línea entera, también un secreto) queda a cero al terminar
        // cada línea, y solo se crean strings de lo que se lee (no del texto de los demás argumentos).
        [Theory]
        [InlineData(7)]
        [InlineData(20000)]
        public void LectorLlamada_TrasCadaLinea_ElBuferDeTrabajoQuedaACero(int trozo)
        {
            // Arrange
            LectorLlamada lector = new();
            byte[] linea = Encoding.UTF8.GetBytes(Linea(1, "ssh_input", $"{{\"id\":\"x\",\"texto\":\"SECRETO-{new string('s', 3000)}\",\"secreto\":true,\"destino\":\"{Destino}\"}}"));

            // Act
            for (int i = 0; i < linea.Length; i += trozo)
                lector.Anadir(linea.AsSpan(i, Math.Min(trozo, linea.Length - i)));
            LectorLlamada.Llamada llamada = lector.Terminar();

            // Assert
            _ = llamada.IsLlamada.Should().BeTrue();
            _ = lector.TrabajoParaPruebas.IndexOfAnyExcept((byte)0).Should().Be(-1);
        }

        // La lectura en streaming da lo mismo que JsonDocument con la línea entera, partida en trozos de cualquier tamaño:
        // escapes y comillas en el borde de un trozo, cadenas largas antes y después de lo que se lee, nombres de propiedad
        // largos, anidados, el destino en otro nivel, ids de texto, número y otro tipo, y líneas que no son llamadas.
        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(4095)]
        [InlineData((16 * 1024) + 1)]
        [InlineData(1 << 20)]
        public void LectorLlamada_EnTrozos_DaLoMismoQueJsonDocument(int trozo)
        {
            string g = JsonSerializer.Serialize(Grande(9000));
            string[] lineas =
            [
                Linea(7, "ssh_exec", $"{{\"destino\":\"{Destino}\"}}"),
                Linea("x\"y", "ssh_write_file", $"{{\"contenido\":{g},\"destino\":\"{Destino}\",\"otro\":{g}}}"),
                $"{{\"params\":{{\"arguments\":{{\"a\":[{g},{{\"destino\":\"no\"}}],\"destino\":\"{Destino}\"}},\"name\":\"ssh_exec\"}},\"id\":\"s\",\"z\":1,\"method\":\"tools/call\"}}",
                $"{{{g}:1,\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_stat\",{g}:{g},\"arguments\":{{\"destino\":\"d\\\"e\"}}}}}}",
                $"{{\"jsonrpc\":\"2.0\",\"id\":{{\"a\":1}},\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_exec\",\"arguments\":{{}}}}}}",
                $"{{\"jsonrpc\":\"2.0\",\"id\":1.5,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_exec\",\"arguments\":{{\"destino\":{g}}}}}}}",
                $"{{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{{\"requestId\":1,\"reason\":{g}}}}}",
                $"{{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_exec\",\"arguments\":{{\"comando\":{g}",
                "[1,2]",
                "{\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"ssh_exec\"}} {\"basura\"",
            ];

            foreach (string linea in lineas)
            {
                // Arrange
                byte[] bytes = Encoding.UTF8.GetBytes(linea);
                bool isEsperada = Esperado(bytes, out string? idEsperado, out string? herramientaEsperada, out string? destinoEsperado);
                LectorLlamada lector = new();

                // Act
                for (int i = 0; i < bytes.Length; i += trozo)
                    lector.Anadir(bytes.AsSpan(i, Math.Min(trozo, bytes.Length - i)));
                LectorLlamada.Llamada llamada = lector.Terminar();

                // Assert
                _ = (llamada.IsLlamada, llamada.Id, llamada.Herramienta, llamada.Destino).Should().Be((isEsperada, idEsperado, herramientaEsperada, destinoEsperado), linea[..Math.Min(linea.Length, 120)]);
            }
        }

        // Lo que leía JsonDocument con la línea entera (la versión anterior de TryLeerLlamada, sin el límite de 64 KiB).
        private static bool Esperado(byte[] linea, out string? id, out string? herramienta, out string? destino)
        {
            id = herramienta = destino = null;
            try
            {
                Utf8JsonReader lector = new(linea, new JsonReaderOptions { MaxDepth = 256 });
                using JsonDocument documento = JsonDocument.ParseValue(ref lector);
                JsonElement raiz = documento.RootElement;
                if (raiz.ValueKind != JsonValueKind.Object
                    || !raiz.TryGetProperty("method", out JsonElement metodo) || metodo.ValueKind != JsonValueKind.String || metodo.GetString() != "tools/call"
                    || !raiz.TryGetProperty("id", out JsonElement valorId)
                    || !raiz.TryGetProperty("params", out JsonElement parametros) || parametros.ValueKind != JsonValueKind.Object
                    || !parametros.TryGetProperty("name", out JsonElement nombre) || nombre.ValueKind != JsonValueKind.String)
                    return false;

                id = valorId.ValueKind == JsonValueKind.String ? "s:" + valorId.GetString()
                    : valorId.ValueKind == JsonValueKind.Number && valorId.TryGetInt64(out long numero) ? "n:" + numero.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : null;
                herramienta = nombre.GetString();
                if (parametros.TryGetProperty("arguments", out JsonElement argumentos) && argumentos.ValueKind == JsonValueKind.Object
                    && argumentos.TryGetProperty("destino", out JsonElement valorDestino) && valorDestino.ValueKind == JsonValueKind.String)
                    destino = valorDestino.GetString();
                if (id is not null)
                    return true;

                herramienta = destino = null;
                return false;
            }
            catch (JsonException)
            {
                id = herramienta = destino = null;
                return false;
            }
        }

        // Texto con comillas, barras, saltos y caracteres no ASCII, para que los escapes caigan en cualquier sitio.
        private static string Grande(int tamano)
        {
            StringBuilder texto = new(tamano + 16);
            while (texto.Length < tamano)
                _ = texto.Append("ab\"c\\d\né\u0001€ ");
            return texto.ToString(0, tamano);
        }

        // El tope cuenta desde que la llamada esperada empieza a ejecutarse. 'X (largo); set_cwd b;
        // Y': b espera a X como barrera; Y espera a b, y su tope no corre mientras b sigue esperando a X.
        [Fact]
        public async Task Tope_CuentaDesdeQueLaEsperadaEmpieza()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System) { TopeEspera = TimeSpan.FromMilliseconds(300) };
            static string cwd(string r) => $"{{\"destino\":\"{Destino}\",\"ruta\":\"{r}\"}}";
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"sleep 140\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", exec)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_set_cwd", cwd("/b"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", exec)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> largo, TaskCompletionSource soltar, TaskCompletionSource llamado) = Retenido();
            TaskCompletionSource llamadoB = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamadoY = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act: X dura más que el tope de Y.
            Task<CallToolResult> x = llegadas.Filtro(largo)(Contexto(new RequestId(1), "ssh_exec", exec), default).AsTask();
            await llamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<CallToolResult> b = llegadas.Filtro(Inmediato(llamadoB))(Contexto(new RequestId(2), "ssh_set_cwd", cwd("/b")), default).AsTask();
            Task<CallToolResult> y = llegadas.Filtro(Inmediato(llamadoY))(Contexto(new RequestId(3), "ssh_exec", exec), default).AsTask();
            await Task.Delay(800);
            soltar.SetResult();
            CallToolResult[] resultados = await Task.WhenAll(x, b, y).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = resultados[2].IsError.Should().NotBe(true, "el tope de Y empieza cuando b empieza, no cuando Y llega");
            _ = llamadoY.Task.IsCompleted.Should().BeTrue();
        }

        // El mensaje del tope da el plazo de verdad y qué sigue en curso.
        [Fact]
        public async Task Tope_MensajeConElPlazoYLoQueSigueEnCurso()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System) { TopeEspera = TimeSpan.FromMilliseconds(200), TopeBarrera = TimeSpan.FromMilliseconds(300) };
            static string cwd(string r) => $"{{\"destino\":\"{Destino}\",\"ruta\":\"{r}\"}}";
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"sleep 600\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", exec)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_set_cwd", cwd("/b"))));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> largo, TaskCompletionSource soltar, TaskCompletionSource llamado) = Retenido();
            TaskCompletionSource llamadoB = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult> x = llegadas.Filtro(largo)(Contexto(new RequestId(1), "ssh_exec", exec), default).AsTask();
            await llamado.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Act
            CallToolResult b = await llegadas.Filtro(Inmediato(llamadoB))(Contexto(new RequestId(2), "ssh_set_cwd", cwd("/b")), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            soltar.SetResult();
            _ = await x;

            // Assert
            string texto = ((TextContentBlock)b.Content[0]).Text;
            _ = b.IsError.Should().BeTrue();
            _ = llamadoB.Task.IsCompleted.Should().BeFalse();
            _ = texto.Should().StartWith("Este ssh_set_cwd espera a que respondan las llamadas de ana@servidor que llegaron antes")
                .And.Contain("0 s después de empezar a ejecutarse (ssh_exec)").And.Contain("No se ha cambiado el directorio")
                .And.NotContain("Hay un ssh_set_cwd");
            _ = LlegadasPeticiones.PlazoBarrera.TotalSeconds.Should().Be(480);
        }

        // El id numérico de la llegada es el mismo texto que da RequestId.ToString() al filtro, con signo, cero negativo y
        // números que el SDK no acepta como id (exponente, decimales, desbordamiento: el mensaje entero se rechaza y su llegada
        // no se anota). Así se empareja cada llegada con su llamada.
        [Theory]
        [InlineData("-1")]
        [InlineData("0")]
        [InlineData("-0")]
        [InlineData("9223372036854775807")]
        [InlineData("-9223372036854775808")]
        [InlineData("1e0")]
        [InlineData("1.0")]
        [InlineData("9223372036854775808")]
        public void IdNumerico_ElDeLaLlegadaEsElDelFiltro(string id)
        {
            // Arrange
            byte[] linea = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_stat\",\"arguments\":{{\"destino\":\"{Destino}\"}}}}}}");
            string? delSdk;
            try
            {
                delSdk = LlegadasPeticiones.Clave(((JsonRpcRequest)JsonSerializer.Deserialize(linea, ModelContextProtocol.McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)))!).Id);
            }
            catch (JsonException)
            {
                delSdk = null;
            }

            // Act
            _ = LlegadasPeticiones.TryLeerLlamada(linea, out string? deLaLlegada, out _, out _);

            // Assert
            _ = deLaLlegada.Should().Be(delSdk, "con un id que el SDK no admite, el mensaje se rechaza y la llegada tampoco tiene id");
        }

        // Un escape \ud800 suelto (una mitad de un par sustituto) en un valor o en un nombre que lee el lector de llegadas no
        // lo puede convertir a texto: la línea queda sin llegada (como una que no se entiende) y el lector no lanza. Antes la
        // excepción salía del transporte por stdio y paraba el servidor.
        [Theory]
        [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_exec","arguments":{"destino":"x\ud800","comando":"echo"}}}""")]
        [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_exec","arguments":{"\ud800\ud800":0,"destino":"x","comando":"echo"}}}""")]
        [InlineData("""{"jsonrpc":"2.0","id":"\udc00","method":"tools/call","params":{"name":"ssh_exec","arguments":{"destino":"x"}}}""")]
        [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_\ud800","arguments":{"destino":"x"}}}""")]
        public void LectorLlamada_ConSustitutoSuelto_NoLanzaYLaLineaQuedaSinLlegada(string linea)
        {
            // Arrange
            LectorLlamada lector = new();
            LectorLlamada.Llamada llamada = default;

            // Act
            Action leer = () =>
            {
                lector.Anadir(Encoding.UTF8.GetBytes(linea));
                llamada = lector.Terminar();
            };

            // Assert
            _ = leer.Should().NotThrow();
            _ = llamada.IsLlamada.Should().BeFalse();
            _ = lector.TrabajoParaPruebas.IndexOfAnyExcept((byte)0).Should().Be(-1, "el búfer de trabajo vuelve a cero también tras el fallo");
        }

        // Como CallToolRequestParams (que el SDK enlaza sin distinguir mayúsculas), "Name" y "Arguments" son 'name' y
        // 'arguments': un ssh_set_cwd escrito así tiene su llegada y su destino (si no, lo que llegara después no lo esperaría).
        // Los nombres del sobre JSON-RPC (method, id, params) sí las distinguen, como el SDK; 'destino' también (las herramientas
        // lo reciben en un diccionario que las distingue).
        [Theory]
        [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"Name":"ssh_set_cwd","Arguments":{"destino":"d","ruta":"/a"}}}""", true, "d")]
        [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"NAME":"ssh_set_cwd","arguments":{"destino":"d"}}}""", true, "d")]
        [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","Params":{"name":"ssh_set_cwd","arguments":{"destino":"d"}}}""", false, null)]
        [InlineData("""{"jsonrpc":"2.0","id":1,"Method":"tools/call","params":{"name":"ssh_set_cwd","arguments":{"destino":"d"}}}""", false, null)]
        public void LectorLlamada_NombresDeParamsSinDistinguirMayusculas(string linea, bool isLlamada, string? destino)
        {
            // Act
            bool isLeida = LlegadasPeticiones.TryLeerLlamada(Encoding.UTF8.GetBytes(linea), out _, out string? herramienta, out string? leido);

            // Assert
            _ = isLeida.Should().Be(isLlamada);
            if (isLlamada)
                _ = (herramienta, leido).Should().Be(("ssh_set_cwd", destino));
        }

        // 1 y "1" son peticiones distintas (como para RequestId): sus llegadas no se pisan.
        [Fact]
        public void IdNumeroYTexto_TienenLlegadasDistintas()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);

            // Act
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/a\"}}")));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea("1", "ssh_exec", $"{{\"destino\":\"{Destino}\"}}")));

            // Assert
            _ = llegadas.Pendientes.Should().Be(2);
        }

        // Una llegada desconocida (un tools/call cuya herramienta o destino no se pudieron leer) es una barrera para todos los
        // destinos: lo que depende del directorio y llegó después la espera.
        [Fact]
        public async Task LlegadaDesconocida_EsBarreraParaCualquierDestino()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.Anotar(new LectorLlamada.Llamada(true, "s:x", null, null, IsDesconocida: true));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", $"{{\"destino\":\"{Destino}\"}}")));
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            (McpRequestHandler<CallToolRequestParams, CallToolResult> desconocida, TaskCompletionSource soltar, TaskCompletionSource desconocidaLlamada) = Retenido();

            // Act
            Task<CallToolResult> primera = llegadas.Filtro(desconocida)(Contexto(new RequestId("x"), "ssh_set_cwd", "{\"destino\":\"otro@sitio\",\"ruta\":\"/a\"}"), default).AsTask();
            await desconocidaLlamada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<CallToolResult> exec = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", $"{{\"destino\":\"{Destino}\"}}"), default).AsTask();
            await Task.Delay(100);
            bool isDuranteLaDesconocida = execLlamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await primera;
            _ = await exec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isDuranteLaDesconocida.Should().BeFalse();
            _ = execLlamado.Task.IsCompleted.Should().BeTrue();
        }

        // Otra petición con el mismo id que una en curso no se apropia de su llegada (la trata como sin llegada propia: espera
        // a los ssh_set_cwd en curso de su destino), ni la da por terminada al acabar.
        [Fact]
        public async Task MismoIdQueUnaEnCurso_NoSeApropiaDeSuLlegada()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}")));
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            (McpRequestHandler<CallToolRequestParams, CallToolResult> cambio, TaskCompletionSource soltar, TaskCompletionSource cambioLlamado) = Retenido();

            // Act
            Task<CallToolResult> setCwd = llegadas.Filtro(cambio)(Contexto(new RequestId(1), "ssh_set_cwd", $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}"), default).AsTask();
            await cambioLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<CallToolResult> exec = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(1), "ssh_exec", $"{{\"destino\":\"{Destino}\"}}"), default).AsTask();
            await Task.Delay(100);
            bool isDuranteElCambio = execLlamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await setCwd;
            _ = await exec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isDuranteElCambio.Should().BeFalse("espera al ssh_set_cwd en curso en lugar de apropiarse de su llegada");
        }

        // Lo que llega después de un ssh_reset_shell al mismo destino, sea la herramienta que sea, espera a que el reset responda:
        // es para el shell de después del reset (con el shell libre, un ssh_exec detrás del reset salía de la cola antes de que
        // el reset decidiera y el reset lo cortaba con el shell viejo).
        [Theory]
        [InlineData("ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}")]
        [InlineData("ssh_read_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/f.txt\"}")]
        [InlineData("ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}")]
        [InlineData("ssh_set_cwd", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv\"}")]
        [InlineData("ssh_upload_file", "{\"destino\":\"ana@servidor\",\"nombreLocal\":\"a\",\"ruta\":\"/srv/a.bin\"}")]
        [InlineData("ssh_status", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}")]
        public async Task TrasUnResetDelMismoDestino_LaLlamadaEsperaASuRespuesta(string herramienta, string argumentos)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string reset = $"{{\"destino\":\"{Destino}\",\"vaciarCola\":true}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_reset_shell", reset)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> reinicio, TaskCompletionSource soltar, TaskCompletionSource reinicioLlamado) = Retenido();
            Task<CallToolResult> enCurso = llegadas.Filtro(reinicio)(Contexto(new RequestId(1), "ssh_reset_shell", reset), default).AsTask();
            await reinicioLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act: la llamada de detrás pasa por el filtro mientras el reset sigue en curso.
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask();
            bool isDuranteElReset = llamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await enCurso;
            _ = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isDuranteElReset.Should().BeFalse("lo que llega después del reset espera a que responda");
            _ = llamado.Task.IsCompleted.Should().BeTrue();
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // El reset no espera a nadie: ni al ssh_exec que llegó antes y sigue en curso (lo corta al momento), ni a otro reset
        // anterior del mismo destino.
        [Theory]
        [InlineData("ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"sleep 600\"}")]
        [InlineData("ssh_set_cwd", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv\"}")]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}")]
        public async Task UnReset_NoEsperaALoQueLlegoAntes(string herramienta, string argumentos)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string reset = $"{{\"destino\":\"{Destino}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, herramienta, argumentos)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_reset_shell", reset)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> anterior, TaskCompletionSource soltar, TaskCompletionSource anteriorLlamado) = Retenido();
            Task<CallToolResult> enCurso = llegadas.Filtro(anterior)(Contexto(new RequestId(1), herramienta, argumentos), default).AsTask();
            await anteriorLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> reinicio = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_reset_shell", reset), default).AsTask();
            bool isConLoAnteriorEnCurso = llamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await enCurso;
            _ = await reinicio.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isConLoAnteriorEnCurso.Should().BeTrue("el reset no espera a nadie");
        }

        // Un reset de otro destino (otro texto) no hace esperar.
        [Fact]
        public async Task TrasUnResetDeOtroDestino_NoEspera()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            const string Reset = "{\"destino\":\"otro@servidor\"}";
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"ls\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_reset_shell", Reset)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", exec)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> reinicio, TaskCompletionSource soltar, TaskCompletionSource reinicioLlamado) = Retenido();
            Task<CallToolResult> enCurso = llegadas.Filtro(reinicio)(Contexto(new RequestId(1), "ssh_reset_shell", Reset), default).AsTask();
            await reinicioLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_exec", exec), default).AsTask();
            bool isDuranteElReset = llamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await enCurso;
            _ = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isDuranteElReset.Should().BeTrue("el reset es de otro destino");
        }

        // Si el reset no responde en el tope, lo de detrás responde un error que dice que espera a ese reset (no a un ssh_set_cwd).
        [Fact]
        public async Task Tope_TrasUnResetQueNoResponde_ElMensajeLoDice()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System) { TopeEspera = TimeSpan.FromMilliseconds(200) };
            string reset = $"{{\"destino\":\"{Destino}\"}}";
            string lectura = $"{{\"destino\":\"{Destino}\",\"ruta\":\"/etc/f.txt\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_reset_shell", reset)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_read_file", lectura)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> reinicio, TaskCompletionSource soltar, TaskCompletionSource reinicioLlamado) = Retenido();
            Task<CallToolResult> enCurso = llegadas.Filtro(reinicio)(Contexto(new RequestId(1), "ssh_reset_shell", reset), default).AsTask();
            await reinicioLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            CallToolResult detras = await llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_read_file", lectura), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            soltar.SetResult();
            _ = await enCurso;

            // Assert
            string texto = ((TextContentBlock)detras.Content[0]).Text;
            _ = detras.IsError.Should().BeTrue();
            _ = llamado.Task.IsCompleted.Should().BeFalse();
            _ = texto.Should().StartWith("Hay un ssh_reset_shell de ana@servidor lanzado antes que esta llamada").And.Contain("No se ha ejecutado nada").And.NotContain("ssh_set_cwd");
        }

        // Lo que llega después de un ssh_disconnect con su mismo texto de destino espera a que responda: es para la conexión
        // nueva (sin esto, un ssh_exec lanzado detrás en el mismo turno entraba en la sesión que se cerraba y el cierre lo
        // cancelaba).
        [Theory]
        [InlineData("ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}")]
        [InlineData("ssh_read_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/f.txt\"}")]
        [InlineData("ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}")]
        [InlineData("ssh_set_cwd", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv\"}")]
        [InlineData("ssh_upload_file", "{\"destino\":\"ana@servidor\",\"nombreLocal\":\"a\",\"ruta\":\"/srv/a.bin\"}")]
        [InlineData("ssh_status", "{\"destino\":\"ana@servidor\"}")]
        public async Task TrasUnDisconnectDelMismoDestino_LaLlamadaEsperaASuRespuesta(string herramienta, string argumentos)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string desconexion = $"{{\"destino\":\"{Destino}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_disconnect", desconexion)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> cierre, TaskCompletionSource soltar, TaskCompletionSource cierreLlamado) = Retenido();
            Task<CallToolResult> enCurso = llegadas.Filtro(cierre)(Contexto(new RequestId(1), "ssh_disconnect", desconexion), default).AsTask();
            await cierreLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act: la llamada de detrás pasa por el filtro mientras el ssh_disconnect sigue en curso.
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask();
            bool isDuranteElCierre = llamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await enCurso;
            _ = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isDuranteElCierre.Should().BeFalse("lo que llega después del ssh_disconnect espera a que responda");
            _ = llamado.Task.IsCompleted.Should().BeTrue();
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // Quién no espera: ssh_reset_shell y ssh_cancel, a nada (tampoco un ssh_cancel con un destino de más, que el validador
        // rechaza después); ssh_disconnect y ssh_set_readonly, a lo que llegó antes ni a un ssh_disconnect (solo a un reset de su
        // texto); y lo de otro texto de destino, a un ssh_disconnect.
        [Theory]
        [InlineData("ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"sleep 600\"}", "ssh_disconnect", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"sleep 600\"}", "ssh_set_readonly", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_reset_shell", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "ssh_cancel", "{\"id\":\"abc\",\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_cancel", "{\"id\":\"abc\",\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_disconnect", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_set_readonly", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_disconnect", "{\"destino\":\"otro@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_read_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/f.txt\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_download_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/a.bin\",\"nombreLocal\":\"a\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_status", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_logs", "{\"destino\":\"ana@servidor\",\"fuente\":\"systemd\",\"nombre\":\"nginx\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_logs", "{\"destino\":\"ana@servidor\",\"fuente\":\"pm2\",\"nombre\":\"web\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_set_readonly", "{\"destino\":\"otro@servidor\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_output", "{\"id\":\"abc\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_reset_shell", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"*\"}", "ssh_cancel", "{\"id\":\"abc\"}")]
        [InlineData("ssh_disconnect", "{}", "ssh_output", "{\"id\":\"abc\"}")]
        public async Task QuienNoEspera_SigueConLoAnteriorEnCurso(string anterior, string argumentosAnterior, string herramienta, string argumentos)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, anterior, argumentosAnterior)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> retenida, TaskCompletionSource soltar, TaskCompletionSource retenidaLlamada) = Retenido();
            Task<CallToolResult> enCurso = llegadas.Filtro(retenida)(Contexto(new RequestId(1), anterior, argumentosAnterior), default).AsTask();
            await retenidaLlamada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask();
            bool isConLoAnteriorEnCurso = llamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await enCurso;
            _ = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isConLoAnteriorEnCurso.Should().BeTrue($"{herramienta} no espera a {anterior}");
        }

        // Si el ssh_disconnect no responde en el tope, lo de detrás responde un error que dice que espera a ese ssh_disconnect.
        [Fact]
        public async Task Tope_TrasUnDisconnectQueNoResponde_ElMensajeLoDice()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System) { TopeEspera = TimeSpan.FromMilliseconds(200) };
            string desconexion = $"{{\"destino\":\"{Destino}\"}}";
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"ls\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_disconnect", desconexion)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", exec)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> cierre, TaskCompletionSource soltar, TaskCompletionSource cierreLlamado) = Retenido();
            Task<CallToolResult> enCurso = llegadas.Filtro(cierre)(Contexto(new RequestId(1), "ssh_disconnect", desconexion), default).AsTask();
            await cierreLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            CallToolResult detras = await llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_exec", exec), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            soltar.SetResult();
            _ = await enCurso;

            // Assert
            _ = llamado.Task.IsCompleted.Should().BeFalse("espera al ssh_disconnect en curso");
            _ = detras.IsError.Should().BeTrue();
            _ = ((TextContentBlock)detras.Content[0]).Text.Should().StartWith("Hay un ssh_disconnect de ana@servidor lanzado antes que esta llamada").And.Contain("No se ha ejecutado nada").And.NotContain("ssh_set_cwd");
        }

        // Lo que llega después de un ssh_set_readonly y cuyo efecto en el servidor depende de la marca espera a que responda,
        // sea cual sea su destino (el modo protege el servidor, no el texto): lo que el modo rechaza (ssh_exec, ssh_write_file,
        // ssh_replace_file_content, ssh_upload_file, ssh_input, que no lleva destino, y ssh_logs de podman o docker), lo que
        // en solo lectura deja de borrar lo que native_ssh dejó en el servidor (ssh_disconnect) y ssh_info, cuyo sondeo solo
        // prueba el candado de las escrituras (un temporal) fuera de solo lectura.
        [Theory]
        [InlineData("ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"touch x\"}")]
        [InlineData("ssh_exec", "{\"destino\":\"alias-del-mismo\",\"comando\":\"touch x\"}")]
        [InlineData("ssh_write_file", "{\"destino\":\"otro@servidor:2222\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}")]
        [InlineData("ssh_replace_file_content", "{\"destino\":\"otro@servidor\",\"ruta\":\"/srv/f.txt\",\"targetContent\":\"a\",\"replacementContent\":\"b\"}")]
        [InlineData("ssh_upload_file", "{\"destino\":\"otro@servidor\",\"nombreLocal\":\"a\",\"ruta\":\"/srv/a.bin\"}")]
        [InlineData("ssh_input", "{\"id\":\"abc\",\"texto\":\"s\"}")]
        [InlineData("ssh_logs", "{\"destino\":\"ana@servidor\",\"fuente\":\"podman\",\"nombre\":\"web\"}")]
        [InlineData("ssh_logs", "{\"destino\":\"ana@servidor\",\"fuente\":\"docker\",\"nombre\":\"web\"}")]
        [InlineData("ssh_disconnect", "{\"destino\":\"otro@servidor\"}")]
        [InlineData("ssh_info", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_set_cwd", "{\"destino\":\"otro@servidor\",\"ruta\":\"/srv\"}")]
        public async Task TrasUnSoloLectura_LoQueDependeDeLaMarcaEsperaASuRespuesta(string herramienta, string argumentos)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string marca = $"{{\"destino\":\"{Destino}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_readonly", marca)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> marcado, TaskCompletionSource soltar, TaskCompletionSource marcadoLlamado) = Retenido();
            Task<CallToolResult> enCurso = llegadas.Filtro(marcado)(Contexto(new RequestId(1), "ssh_set_readonly", marca), default).AsTask();
            await marcadoLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act: la llamada de detrás pasa por el filtro mientras el ssh_set_readonly sigue en curso.
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask();
            bool isDuranteLaMarca = llamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await enCurso;
            _ = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isDuranteLaMarca.Should().BeFalse("lo que depende de la marca espera a que ssh_set_readonly responda");
            _ = llamado.Task.IsCompleted.Should().BeTrue();
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // Si el ssh_set_readonly no responde en el tope, lo de detrás responde un error que dice que espera a ese ssh_set_readonly.
        [Fact]
        public async Task Tope_TrasUnSoloLecturaQueNoResponde_ElMensajeLoDice()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System) { TopeEspera = TimeSpan.FromMilliseconds(200) };
            string marca = $"{{\"destino\":\"{Destino}\"}}";
            const string Exec = "{\"destino\":\"otro@servidor\",\"comando\":\"touch x\"}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_readonly", marca)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", Exec)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> marcado, TaskCompletionSource soltar, TaskCompletionSource marcadoLlamado) = Retenido();
            Task<CallToolResult> enCurso = llegadas.Filtro(marcado)(Contexto(new RequestId(1), "ssh_set_readonly", marca), default).AsTask();
            await marcadoLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            CallToolResult detras = await llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_exec", Exec), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            soltar.SetResult();
            _ = await enCurso;

            // Assert
            _ = llamado.Task.IsCompleted.Should().BeFalse("espera al ssh_set_readonly en curso");
            _ = detras.IsError.Should().BeTrue();
            _ = ((TextContentBlock)detras.Content[0]).Text.Should().StartWith("Hay un ssh_set_readonly lanzado antes que esta llamada").And.Contain("No se ha ejecutado nada").And.NotContain("ssh_set_cwd");
        }

        // El tope de un ssh_set_cwd que espera a una llamada que cambia el estado (reset, ssh_disconnect, ssh_set_readonly) es el
        // corto, el de cualquier otra llamada, con su mensaje: el de 480 s es el de la barrera, para las llamadas dependientes
        // que llegaron antes.
        [Theory]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "Hay un ssh_reset_shell de ana@servidor lanzado antes que esta llamada")]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "Hay un ssh_disconnect de ana@servidor lanzado antes que esta llamada")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"*\"}", "Hay un ssh_set_readonly lanzado antes que esta llamada")]
        public async Task Tope_SetCwdTrasUnaQueCambiaElEstado_EsElCortoYLoDice(string primera, string argumentosPrimera, string mensaje)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System) { TopeEspera = TimeSpan.FromMilliseconds(200), TopeBarrera = TimeSpan.FromHours(1) };
            string setCwd = $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, primera, argumentosPrimera)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_set_cwd", setCwd)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> retenida, TaskCompletionSource soltar, TaskCompletionSource retenidaLlamada) = Retenido();
            Task<CallToolResult> enCurso = llegadas.Filtro(retenida)(Contexto(new RequestId(1), primera, argumentosPrimera), default).AsTask();
            await retenidaLlamada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            CallToolResult detras = await llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_set_cwd", setCwd), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            soltar.SetResult();
            _ = await enCurso;

            // Assert
            _ = llamado.Task.IsCompleted.Should().BeFalse($"el ssh_set_cwd espera a {primera}");
            _ = detras.IsError.Should().BeTrue();
            _ = ((TextContentBlock)detras.Content[0]).Text.Should().StartWith(mensaje).And.Contain("sigue en curso 0 s después").And.Contain("No se ha ejecutado nada");
        }

        // Sin ciclos con la barrera: ssh_set_readonly, un ssh_set_cwd y un ssh_exec del mismo destino, lanzados a la vez. El
        // ssh_set_cwd espera al ssh_set_readonly (que solo espera a un reset de su texto) y el ssh_exec, a los dos: se atienden en
        // ese orden.
        [Fact]
        public async Task Cadena_SoloLecturaSetCwdYExec_SeAtiendenEnOrden()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string marca = $"{{\"destino\":\"{Destino}\"}}";
            string setCwd = $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}";
            string exec = $"{{\"destino\":\"{Destino}\",\"comando\":\"ls\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_readonly", marca)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_set_cwd", setCwd)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", exec)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> marcado, TaskCompletionSource soltarMarca, TaskCompletionSource marcaLlamada) = Retenido();
            (McpRequestHandler<CallToolRequestParams, CallToolResult> fijado, TaskCompletionSource soltarSetCwd, TaskCompletionSource setCwdLlamado) = Retenido();
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> enMarca = llegadas.Filtro(marcado)(Contexto(new RequestId(1), "ssh_set_readonly", marca), default).AsTask();
            await marcaLlamada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<CallToolResult> enSetCwd = llegadas.Filtro(fijado)(Contexto(new RequestId(2), "ssh_set_cwd", setCwd), default).AsTask();
            Task<CallToolResult> enExec = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(3), "ssh_exec", exec), default).AsTask();
            bool isSetCwdConLaMarcaEnCurso = setCwdLlamado.Task.IsCompleted;
            bool isExecConLaMarcaEnCurso = execLlamado.Task.IsCompleted;
            soltarMarca.SetResult();
            _ = await enMarca;
            await setCwdLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool isExecConElSetCwdEnCurso = execLlamado.Task.IsCompleted;
            soltarSetCwd.SetResult();
            _ = await enSetCwd.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await enExec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isSetCwdConLaMarcaEnCurso.Should().BeFalse("el ssh_set_cwd espera al ssh_set_readonly");
            _ = isExecConLaMarcaEnCurso.Should().BeFalse("el ssh_exec espera al ssh_set_readonly");
            _ = isExecConElSetCwdEnCurso.Should().BeFalse("el ssh_exec espera también al ssh_set_cwd de su destino");
            _ = execLlamado.Task.IsCompleted.Should().BeTrue();
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // Una llamada sin el destino que necesita (un ssh_exec sin destino, que el validador rechaza después) no depende del
        // directorio de ningún destino: no espera a una llegada desconocida, aunque esta sea una barrera para todos los destinos.
        [Fact]
        public async Task LlegadaDesconocida_UnaLlamadaSinDestinoNoLaEspera()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            const string ExecSinDestino = "{\"comando\":\"ls\"}";
            llegadas.Anotar(new LectorLlamada.Llamada(true, "s:x", null, null, IsDesconocida: true));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecSinDestino)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> desconocida, TaskCompletionSource soltar, TaskCompletionSource desconocidaLlamada) = Retenido();
            Task<CallToolResult> primera = llegadas.Filtro(desconocida)(Contexto(new RequestId("x"), "ssh_set_cwd", "{\"destino\":\"otro@sitio\",\"ruta\":\"/a\"}"), default).AsTask();
            await desconocidaLlamada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> exec = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", ExecSinDestino), default).AsTask();
            bool isConLaDesconocidaEnCurso = execLlamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await primera;
            _ = await exec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isConLaDesconocidaEnCurso.Should().BeTrue("una llamada sin destino no depende del directorio de ningún destino");
        }
    }
}
