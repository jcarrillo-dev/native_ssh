using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Arranque
{
    // Modo HTTP con el binario (CI2/CT5): sin token configurado no arranca (ni abre el puerto); con él, solo en loopback
    // con --http, y toda petición sin 'Authorization: Bearer <token>' exacto recibe 401 con un mensaje claro, sin llegar al
    // servidor MCP. Ni el token bueno ni uno incorrecto aparecen en los logs, aunque estén en Trace.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ModoHttpTokenTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Token = "token-http-de-prueba-7f3a9c";
        private const string TokenIncorrecto = "token-http-incorrecto-5e1b2d";
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_http_{Guid.NewGuid():N}")).FullName;
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
        private ServidorHttpBinario? _servidor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            _http.Dispose();
            try
            {
                if (_servidor is not null)
                    await _servidor.DisposeAsync();
            }
            finally
            {
                Directory.Delete(_directorio, recursive: true);
            }
        }

        // El binario en modo HTTP por el emisor de las pruebas (entorno cerrado, guarda de sudo y salida limpia al pararlo), con
        // los logs en Trace salvo que la prueba pida otro nivel.
        private ServidorHttpBinario Arrancar(int puerto, Dictionary<string, string> entorno, string modo = "--http")
        {
            _ = entorno.TryAdd("NATIVE_SSH_NIVEL_LOG", "Trace");
            _servidor = ServidorHttpBinario.Arrancar(puerto, entorno, modo);
            return _servidor;
        }

        // Lo mismo en un puerto libre y ya escuchando (con su línea de listo); en otro puerto si el que dio Libre() ya estaba en
        // uso al escuchar (ServidorHttpBinario.ArrancarEnPuertoLibreAsync).
        private async Task<ServidorHttpBinario> ArrancarEscuchandoAsync(Dictionary<string, string> entorno)
        {
            _ = entorno.TryAdd("NATIVE_SSH_NIVEL_LOG", "Trace");
            _servidor = await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(entorno);
            return _servidor;
        }

        private static bool IsEscuchando(int puerto)
        {
            try
            {
                using TcpClient cliente = new();
                cliente.Connect(IPAddress.Loopback, puerto);
                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        // Hasta la línea de listo de ESTE servidor (ServidorHttpBinario.EsperarListoAsync): si termina antes (el puerto estaba
        // ocupado), falla con su stderr. Que el puerto acepte conexiones no vale: no dice quién las acepta.
        private Task EsperarListoAsync() => _servidor!.EsperarListoAsync();

        private static HttpRequestMessage Inicializar(int puerto, string? autorizacion)
        {
            HttpRequestMessage peticion = new(HttpMethod.Post, $"http://127.0.0.1:{puerto}/mcp")
            {
                Content = new StringContent(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 1,
                    ["method"] = "initialize",
                    ["params"] = new JsonObject { ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "pruebas", ["version"] = "1" } }
                }.ToJsonString(), Encoding.UTF8, "application/json")
            };
            peticion.Headers.Accept.ParseAdd("application/json");
            peticion.Headers.Accept.ParseAdd("text/event-stream");
            if (autorizacion is not null)
                _ = peticion.Headers.TryAddWithoutValidation("Authorization", autorizacion);
            return peticion;
        }

        [Theory]
        [InlineData("sin token")]
        [InlineData("fichero 0644")]
        [InlineData("token corto")]
        public async Task SinTokenValido_NoArrancaNiAbreElPuertoYDiceQueFalta(string caso)
        {
            // Arrange
            int puerto = PuertosPruebas.Libre();
            string fichero = Path.Combine(_directorio, "token");
            await File.WriteAllTextAsync(fichero, Token + "\n");
            File.SetUnixFileMode(fichero, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            Dictionary<string, string> entorno = caso switch
            {
                "fichero 0644" => new() { [TokenHttp.VariableFichero] = fichero },
                "token corto" => new() { [TokenHttp.VariableToken] = "corto123" },
                _ => []
            };

            // Act
            ServidorHttpBinario servidor = Arrancar(puerto, entorno);
            int codigo = await servidor.EsperarFinAsync(TimeSpan.FromSeconds(20));
            bool isEscuchando = IsEscuchando(puerto);
            string errores = servidor.Errores;
            salida.WriteLine(errores);

            // Assert: sin token válido el modo HTTP no arranca (si no terminara, EsperarFinAsync falla).
            _ = codigo.Should().Be(2);
            _ = errores.Should().Contain(caso switch
            {
                "fichero 0644" => "0644",
                "token corto" => "demasiado corto",
                _ => TokenHttp.VariableToken
            });
            _ = errores.Should().NotContain(Token).And.NotContain("corto123");
            _ = isEscuchando.Should().BeFalse();
        }

        [Theory]
        [InlineData("variable")]
        [InlineData("fichero")]
        public async Task ConToken_SoloLasPeticionesConElTokenExactoLleganAlServidorMcp(string fuente)
        {
            // Arrange
            string fichero = Path.Combine(_directorio, "token");
            await File.WriteAllTextAsync(fichero, Token + "\n");
            File.SetUnixFileMode(fichero, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            ServidorHttpBinario servidor = await ArrancarEscuchandoAsync(fuente == "variable" ? new() { [TokenHttp.VariableToken] = Token } : new() { [TokenHttp.VariableFichero] = fichero });
            int puerto = servidor.Puerto;

            // Act
            using HttpResponseMessage sinCabecera = await _servidor!.EnviarAsync(_http, Inicializar(puerto, null));
            string textoSinCabecera = await sinCabecera.Content.ReadAsStringAsync();
            using HttpResponseMessage incorrecto = await _servidor!.EnviarAsync(_http, Inicializar(puerto, $"Bearer {TokenIncorrecto}"));
            string textoIncorrecto = await incorrecto.Content.ReadAsStringAsync();
            using HttpResponseMessage basico = await _servidor!.EnviarAsync(_http, Inicializar(puerto, $"Basic {Token}"));
            using HttpRequestMessage get = new(HttpMethod.Get, $"http://127.0.0.1:{puerto}/mcp");
            using HttpResponseMessage getSinToken = await _servidor!.EnviarAsync(_http, get);
            using HttpRequestMessage delete = new(HttpMethod.Delete, $"http://127.0.0.1:{puerto}/mcp");
            using HttpResponseMessage deleteSinToken = await _servidor!.EnviarAsync(_http, delete);
            using HttpResponseMessage correcto = await _servidor!.EnviarAsync(_http, Inicializar(puerto, $"Bearer {Token}"));
            string textoCorrecto = await correcto.Content.ReadAsStringAsync();
            _ = await servidor.DetenerAsync();
            string errores = servidor.Errores;
            salida.WriteLine($"{textoSinCabecera}\n{textoIncorrecto}\n{textoCorrecto}\nstderr: {errores.Length} caracteres");

            // Assert
            _ = sinCabecera.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            _ = sinCabecera.Headers.WwwAuthenticate.Should().ContainSingle().Which.Scheme.Should().Be("Bearer");
            _ = textoSinCabecera.Should().Contain("falta la cabecera 'Authorization: Bearer <token>'");
            _ = incorrecto.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            _ = textoIncorrecto.Should().Contain("no es el configurado").And.NotContain(TokenIncorrecto);
            _ = basico.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            _ = getSinToken.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            _ = deleteSinToken.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            _ = correcto.StatusCode.Should().Be(HttpStatusCode.OK);
            _ = textoCorrecto.Should().Contain("\"native_ssh\"");
            // Con NATIVE_SSH_NIVEL_LOG=Trace solo bajan las categorías propias: Kestrel se queda en Warning y el resto de ASP.NET
            // Core en Information (Arranque.ConfigurarLogs). CabeceraMalFormada_ConLogsEnDebugOTrace_ElTokenNoLlegaAlLog lo fija
            // con el token en el detalle de Kestrel.
            _ = errores.Should().Contain("Petición HTTP rechazada desde 127.0.0.1: token incorrecto").And.NotContain("dbug: Microsoft.AspNetCore", "solo las categorías propias bajan de Information");
            _ = errores.Should().NotContain(Token).And.NotContain(TokenIncorrecto);
        }

        // Con el puerto ocupado por otro proceso, el servidor no arranca y lo dice: la prueba ve ese error, no al otro proceso.
        [Fact]
        public async Task ConElPuertoOcupado_NoSeDaPorListoYDiceElError()
        {
            // Arrange
            using TcpListener ocupante = PuertosPruebas.Ocupar(IPAddress.Loopback);
            int puerto = ((IPEndPoint)ocupante.LocalEndpoint).Port;

            // Act
            ServidorHttpBinario servidor = Arrancar(puerto, new() { [TokenHttp.VariableToken] = Token });
            Func<Task> esperar = EsperarListoAsync;

            // Assert
            _ = await esperar.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*Error al iniciar el servidor HTTP en el puerto {puerto}: *address already in use*");
            _ = (await servidor.EsperarFinAsync(TimeSpan.FromSeconds(30))).Should().Be(1);
        }

        // Por HTTP, la respuesta a initialize lleva las mismas instrucciones del servidor que por stdio (puede llegar como un
        // evento SSE: se toma el JSON de su línea 'data:').
        [Fact]
        public async Task ConToken_InitializeLlevaLasInstrucciones()
        {
            // Arrange
            ServidorHttpBinario servidor = await ArrancarEscuchandoAsync(new() { [TokenHttp.VariableToken] = Token });
            int puerto = servidor.Puerto;

            // Act
            using HttpResponseMessage respuesta = await _servidor!.EnviarAsync(_http, Inicializar(puerto, $"Bearer {Token}"));
            string texto = await respuesta.Content.ReadAsStringAsync();
            _ = await servidor.DetenerAsync();
            string json = texto.TrimStart().StartsWith('{') ? texto : texto.Split('\n').Single(l => l.StartsWith("data:", StringComparison.Ordinal))["data:".Length..];
            string? instrucciones = JsonNode.Parse(json)!["result"]?["instructions"]?.GetValue<string>();

            // Assert
            _ = respuesta.StatusCode.Should().Be(HttpStatusCode.OK);
            _ = instrucciones.Should().Be(NativeSsh.Configuracion.InstruccionesServidor.Texto);
        }

        // Un mensaje con un nombre repetido en un objeto (dos 'arguments' o dos 'params') se rechaza antes de llegar al SDK:
        // 400 con un error JSON-RPC -32600 y su id (antes, 500 vacío y el secreto en memoria). Lo demás pasa, también un
        // cuerpo grande sin Content-Length (por trozos), que se lee a un array propio que crece.
        [Fact]
        public async Task ConToken_MensajeConNombreRepetido_400ConErrorJsonRpc()
        {
            // Arrange
            ServidorHttpBinario servidor = await ArrancarEscuchandoAsync(new() { [TokenHttp.VariableToken] = Token });
            int puerto = servidor.Puerto;
            const string Args = "{\"id\":\"x\",\"texto\":\"QZSECRETO\",\"secreto\":true}";
            string argumentosRepetidos = $"{{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_input\",\"arguments\":{Args},\"arguments\":{Args}}}}}";
            string paramsRepetidos = $"{{\"jsonrpc\":\"2.0\",\"id\":\"ocho\",\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_input\",\"arguments\":{Args}}},\"params\":{{\"name\":\"ssh_input\",\"arguments\":{Args}}}}}";

            // Act
            (HttpStatusCode codigoArgumentos, string textoArgumentos) = await EnviarAsync(puerto, argumentosRepetidos, isPorTrozos: false);
            (HttpStatusCode codigoParams, string textoParams) = await EnviarAsync(puerto, paramsRepetidos, isPorTrozos: true);
            string conSustituto = paramsRepetidos.Replace("\"params\":{\"name\"", "\"params\":{\"\\ud800\\ud800\":0,\"name\"", StringComparison.Ordinal);
            (HttpStatusCode codigoSustituto, string textoSustituto) = await EnviarAsync(puerto, conSustituto, isPorTrozos: false);
            using HttpRequestMessage grande = Inicializar(puerto, $"Bearer {Token}");
            JsonNode inicializar = JsonNode.Parse(await grande.Content!.ReadAsStringAsync())!;
            inicializar["params"]!["clientInfo"]!["relleno"] = new string('r', 3 * 1024 * 1024);
            (HttpStatusCode codigoGrande, string textoGrande) = await EnviarAsync(puerto, inicializar.ToJsonString(), isPorTrozos: true);
            _ = await servidor.DetenerAsync();
            salida.WriteLine($"{textoArgumentos}\n{textoParams}\n{textoGrande[..Math.Min(200, textoGrande.Length)]}");

            // Assert
            _ = codigoArgumentos.Should().Be(HttpStatusCode.BadRequest);
            JsonNode errorArgumentos = JsonNode.Parse(textoArgumentos)!;
            _ = errorArgumentos["id"]!.GetValue<int>().Should().Be(7);
            _ = errorArgumentos["error"]!["code"]!.GetValue<int>().Should().Be(-32600);
            _ = errorArgumentos["error"]!["message"]!.GetValue<string>().Should().Contain("duplicate");
            _ = codigoParams.Should().Be(HttpStatusCode.BadRequest);
            _ = JsonNode.Parse(textoParams)!["id"]!.GetValue<string>().Should().Be("ocho");
            _ = conSustituto.Should().Contain("\\ud800");
            _ = codigoSustituto.Should().Be(HttpStatusCode.BadRequest, "un nombre que no se puede decodificar no se puede examinar: fallo cerrado");
            _ = JsonNode.Parse(textoSustituto)!["error"]!["code"]!.GetValue<int>().Should().Be(-32600);
            _ = codigoGrande.Should().Be(HttpStatusCode.OK);
            _ = textoGrande.Should().Contain("\"native_ssh\"");
        }

        // Cualquier forma de escribir la ruta que el enrutado del SDK acepta pasa por el filtro de entrada: el nombre repetido
        // da su 400 con el error JSON-RPC (sin el filtro, 500 vacío, con el texto del mensaje sin borrar). La petición va cruda
        // por el socket para que HttpClient no normalice la ruta.
        [Theory]
        [InlineData("/mcp")]
        [InlineData("/MCP")]
        [InlineData("/Mcp")]
        [InlineData("/mcp/")]
        [InlineData("/MCP/")]
        [InlineData("/%6Dcp")]
        [InlineData("/m%63p")]
        [InlineData("/%4DCP")]
        [InlineData("/mcp?x=1")]
        [InlineData("/./mcp")]
        [InlineData("/x/../mcp")]
        public async Task ConToken_CualquierEscrituraDeLaRuta_PasaPorElFiltroDeEntrada(string ruta)
        {
            // Arrange
            ServidorHttpBinario servidor = await ArrancarEscuchandoAsync(new() { [TokenHttp.VariableToken] = Token });
            int puerto = servidor.Puerto;
            const string Args = "{\"id\":\"x\",\"texto\":\"QZSECRETO\",\"secreto\":true}";
            byte[] cuerpo = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_input\",\"arguments\":{Args},\"arguments\":{Args}}}}}");
            string cabeceras = $"POST {ruta} HTTP/1.1\r\nHost: 127.0.0.1:{puerto}\r\nAuthorization: Bearer {Token}\r\nContent-Type: application/json\r\nAccept: application/json, text/event-stream\r\nContent-Length: {cuerpo.Length}\r\nConnection: close\r\n\r\n";

            // Act
            using TcpClient cliente = await servidor.AbrirConAsync(Encoding.ASCII.GetBytes(cabeceras), cuerpo);
            using StreamReader lector = new(cliente.GetStream(), Encoding.UTF8);
            string respuesta = await lector.ReadToEndAsync();
            _ = await servidor.DetenerAsync();
            salida.WriteLine(respuesta);

            // Assert
            _ = respuesta.Should().StartWith("HTTP/1.1 400 ").And.Contain("duplicate").And.Contain("-32600");
        }

        // Un BOM de UTF-8 delante del cuerpo: el SDK lo salta al leerlo (JsonSerializer.DeserializeAsync), así que el examen lo
        // quita antes: un mensaje con nombres repetidos se rechaza como tal y uno normal pasa.
        [Fact]
        public async Task ConToken_CuerpoConBom_SeExaminaSinElBom()
        {
            // Arrange
            ServidorHttpBinario servidor = await ArrancarEscuchandoAsync(new() { [TokenHttp.VariableToken] = Token });
            int puerto = servidor.Puerto;
            const string Args = "{\"id\":\"x\",\"texto\":\"QZSECRETO\",\"secreto\":true}";
            string paramsRepetidos = $"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_input\",\"arguments\":{Args}}},\"params\":{{\"name\":\"ssh_input\",\"arguments\":{Args}}}}}";
            using HttpRequestMessage inicial = Inicializar(puerto, $"Bearer {Token}");
            string inicializar = await inicial.Content!.ReadAsStringAsync();

            // Act
            (HttpStatusCode codigoRepetidos, string textoRepetidos) = await EnviarBytesAsync(puerto, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(paramsRepetidos)]);
            (HttpStatusCode codigoNormal, string textoNormal) = await EnviarBytesAsync(puerto, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(inicializar)]);
            _ = await servidor.DetenerAsync();
            salida.WriteLine($"{textoRepetidos}\n{textoNormal[..Math.Min(200, textoNormal.Length)]}");

            // Assert
            _ = codigoRepetidos.Should().Be(HttpStatusCode.BadRequest);
            _ = JsonNode.Parse(textoRepetidos)!["error"]!["message"]!.GetValue<string>().Should().Contain("duplicate");
            _ = JsonNode.Parse(textoRepetidos)!["id"]!.GetValue<int>().Should().Be(9);
            _ = codigoNormal.Should().Be(HttpStatusCode.OK);
            _ = textoNormal.Should().Contain("\"native_ssh\"");
        }

        // Cuerpos hostiles por HTTP (sustitutos sueltos en nombres de cada nivel, UTF-8 no válido en un nombre, dos BOM, NUL,
        // más profundidad que la del SDK): ninguno da 500 ni para el servidor; los que el examen no deja pasar, 400 con su
        // error JSON-RPC. Después, initialize sigue funcionando.
        [Fact]
        public async Task ConToken_CuerposHostiles_NingunoDa500()
        {
            // Arrange
            ServidorHttpBinario servidor = await ArrancarEscuchandoAsync(new() { [TokenHttp.VariableToken] = Token });
            int puerto = servidor.Puerto;
            byte[][] cuerpos =
            [
                Encoding.UTF8.GetBytes("""{"\ud800":1,"jsonrpc":"2.0","id":1,"method":"tools/call","params":{}}"""),
                Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_input","\udc00":0,"arguments":{"id":"a","texto":"QZSECRETO","secreto":true}}}"""),
                Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_input","arguments":{"\ud800\ud800":0,"id":"a","texto":"QZSECRETO","secreto":true}}}"""),
                [.. "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"a"u8, 0xFF, .. "\":1}}"u8],
                [0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, .. "{}"u8],
                Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\u0000\"}"),
                Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"x\",\"params\":" + new string('[', 300) + new string(']', 300) + "}"),
                Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"tools/call\ud800","params":{}}"""),
                Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":"\ud800","method":"tools/call","params":{}}"""),
            ];
            using HttpRequestMessage inicial = Inicializar(puerto, $"Bearer {Token}");
            byte[] inicializar = Encoding.UTF8.GetBytes(await inicial.Content!.ReadAsStringAsync());

            // Act
            List<(HttpStatusCode Codigo, string Texto)> respuestas = [];
            foreach (byte[] cuerpo in cuerpos)
                respuestas.Add(await EnviarBytesAsync(puerto, cuerpo));
            (HttpStatusCode codigoFinal, string _) = await EnviarBytesAsync(puerto, inicializar);
            _ = await servidor.DetenerAsync();
            foreach ((HttpStatusCode codigo, string texto) in respuestas)
                salida.WriteLine($"{(int)codigo} {texto[..Math.Min(160, texto.Length)]}");

            // Assert
            _ = respuestas.Should().OnlyContain(r => r.Codigo == HttpStatusCode.BadRequest && JsonNode.Parse(r.Texto, null, default)!["error"] != null);
            _ = codigoFinal.Should().Be(HttpStatusCode.OK);
        }

        // El tope de 64 MiB del cuerpo HTTP (Program.cs, MaxRequestBodySize = MaxBytesLinea), con
        // el binario: un initialize relleno de blancos hasta exactamente el tope se atiende; uno que anuncia un byte más se
        // rechaza con 413 sin leer el cuerpo (se envían solo las cabeceras por un socket: con HttpClient, el servidor corta la
        // conexión antes de que termine de enviarlo) y el servidor sigue atendiendo. Va con el binario y por loopback: subir un
        // cuerpo de 64 MiB al proceso cuesta décimas de segundo, así que no hace falta una prueba de unidad del límite.
        [Fact]
        public async Task CuerpoHttp_HastaElTopeSeAtiendeYConUnByteMasSeRechaza()
        {
            // Arrange
            ServidorHttpBinario servidor = await ArrancarEscuchandoAsync(new() { [TokenHttp.VariableToken] = Token });
            int puerto = servidor.Puerto;
            using HttpRequestMessage inicial = Inicializar(puerto, $"Bearer {Token}");
            byte[] inicializar = Encoding.UTF8.GetBytes(await inicial.Content!.ReadAsStringAsync());
            byte[] enElTope = new byte[TransporteStdio.MaxBytesLinea];
            Array.Fill(enElTope, (byte)' ');
            inicializar.CopyTo(enElTope, 0);

            // Act
            (HttpStatusCode codigoTope, string textoTope) = await EnviarBytesAsync(puerto, enElTope);
            string respuestaMas;
            string cabeceras = $"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{puerto}\r\nAuthorization: Bearer {Token}\r\nContent-Type: application/json\r\nAccept: application/json, text/event-stream\r\nContent-Length: {TransporteStdio.MaxBytesLinea + 1}\r\n\r\n";
            using (TcpClient cliente = await servidor.AbrirConAsync(Encoding.ASCII.GetBytes(cabeceras), inicializar))
            {
                NetworkStream flujo = cliente.GetStream();
                byte[] bufer = new byte[4096];
                using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
                int leidos = await flujo.ReadAsync(bufer, plazo.Token);
                respuestaMas = Encoding.ASCII.GetString(bufer, 0, leidos);
            }

            (HttpStatusCode codigoDespues, _) = await EnviarBytesAsync(puerto, inicializar);
            _ = await servidor.DetenerAsync();

            // Assert
            salida.WriteLine(respuestaMas);
            _ = codigoTope.Should().Be(HttpStatusCode.OK, textoTope[..Math.Min(300, textoTope.Length)]);
            _ = textoTope.Should().Contain("\"native_ssh\"");
            _ = respuestaMas.Should().StartWith("HTTP/1.1 413");
            _ = codigoDespues.Should().Be(HttpStatusCode.OK, "el servidor sigue atendiendo");
        }

        private async Task<(HttpStatusCode Codigo, string Texto)> EnviarBytesAsync(int puerto, byte[] cuerpo)
        {
            using HttpRequestMessage peticion = new(HttpMethod.Post, $"http://127.0.0.1:{puerto}/mcp") { Content = new ByteArrayContent(cuerpo) };
            peticion.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            peticion.Headers.Accept.ParseAdd("application/json");
            peticion.Headers.Accept.ParseAdd("text/event-stream");
            _ = peticion.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Token}");
            using HttpResponseMessage respuesta = await _servidor!.EnviarAsync(_http, peticion);
            return (respuesta.StatusCode, await respuesta.Content.ReadAsStringAsync());
        }

        private async Task<(HttpStatusCode Codigo, string Texto)> EnviarAsync(int puerto, string cuerpo, bool isPorTrozos)
        {
            using HttpRequestMessage peticion = new(HttpMethod.Post, $"http://127.0.0.1:{puerto}/mcp")
            {
                Content = new StringContent(cuerpo, Encoding.UTF8, "application/json")
            };
            peticion.Headers.Accept.ParseAdd("application/json");
            peticion.Headers.Accept.ParseAdd("text/event-stream");
            _ = peticion.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Token}");
            peticion.Headers.TransferEncodingChunked = isPorTrozos;
            using HttpResponseMessage respuesta = await _servidor!.EnviarAsync(_http, peticion);
            return (respuesta.StatusCode, await respuesta.Content.ReadAsStringAsync());
        }

        // Una ráfaga de peticiones rechazadas no llena el log: como mucho 10 avisos por minuto (CB2d; antes, uno por petición).
        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task RafagaDePeticionesRechazadas_ElLogTieneTope()
        {
            // Arrange
            ServidorHttpBinario servidor = await ArrancarEscuchandoAsync(new() { [TokenHttp.VariableToken] = Token });
            int puerto = servidor.Puerto;

            // Act
            for (int i = 0; i < 25; i++)
            {
                using HttpResponseMessage respuesta = await _servidor!.EnviarAsync(_http, Inicializar(puerto, i % 2 == 0 ? null : $"Bearer {TokenIncorrecto}"));
                _ = respuesta.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            }

            _ = await servidor.DetenerAsync();
            string errores = servidor.Errores;
            int avisos = errores.Split("Petición HTTP rechazada").Length - 1;
            salida.WriteLine($"avisos de rechazo en stderr: {avisos}");

            // Assert
            _ = avisos.Should().Be(10);
            _ = errores.Should().NotContain(TokenIncorrecto);
        }

        // Con --http, solo loopback: el puerto no responde en otra dirección de la máquina.
        [Fact]
        public async Task ConHttp_SoloEscuchaEnLoopback()
        {
            // Arrange
            int puerto = (await ArrancarEscuchandoAsync(new() { [TokenHttp.VariableToken] = Token })).Puerto;

            // Act: 'ss' a solas (un fallo suyo es un fallo de la prueba, con su stderr), y sus direcciones locales aquí.
            string[] escuchas = [.. BashLocal.Ejecutar($"ss -Hltn 'sport = :{puerto}'").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(linea => linea.Split(' ', StringSplitOptions.RemoveEmptyEntries)[3]).Order(StringComparer.Ordinal)];

            // Assert
            _ = escuchas.Should().Equal([$"127.0.0.1:{puerto}", $"[::1]:{puerto}"], "tras la línea de listo están abiertas las dos escuchas de loopback y ninguna más");
        }

        // Una cabecera Authorization mal formada (un espacio antes de los dos puntos, una línea plegada, un CR suelto) hace que
        // Kestrel responda 400 y meta la línea, con el token, en el detalle de su excepción. Con NATIVE_SSH_NIVEL_LOG en Debug o
        // Trace, el token no llega al log: solo las categorías propias bajan de Information; las de Kestrel, ASP.NET Core, el
        // SDK de MCP y cualquier otra no escriben nada por debajo. Tampoco si lo pide la configuración de .NET
        // (Logging__LogLevel__Default=Trace en el entorno), con NATIVE_SSH_NIVEL_LOG en Information.
        [Theory]
        [InlineData("config", "espacio")]
        [InlineData("Debug", "espacio")]
        [InlineData("Trace", "espacio")]
        [InlineData("Trace", "plegada")]
        [InlineData("Trace", "cr")]
        public async Task CabeceraMalFormada_ConLogsEnDebugOTrace_ElTokenNoLlegaAlLog(string nivel, string forma)
        {
            // Arrange
            ServidorHttpBinario servidor = await ArrancarEscuchandoAsync(nivel == "config" ? new() { [TokenHttp.VariableToken] = Token, ["NATIVE_SSH_NIVEL_LOG"] = "Information", ["Logging__LogLevel__Default"] = "Trace" } : new() { [TokenHttp.VariableToken] = Token, ["NATIVE_SSH_NIVEL_LOG"] = nivel });
            int puerto = servidor.Puerto;
            string cabecera = forma switch
            {
                "espacio" => $"Authorization : Bearer {Token}",
                "plegada" => $"Authorization: Bearer\r\n {Token}",
                _ => $"Authorization: Bearer {Token}\rX"
            };
            byte[] cabeceras = Encoding.ASCII.GetBytes($"POST /mcp HTTP/1.1\r\nHost: 127.0.0.1:{puerto}\r\n{cabecera}\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n");

            // Act
            string respuesta;
            using (TcpClient cliente = await servidor.AbrirConAsync(cabeceras, "{}"u8.ToArray()))
            {
                using StreamReader lector = new(cliente.GetStream(), Encoding.ASCII);
                respuesta = await lector.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20));
            }

            // Una petición buena después: el servidor sigue atendiendo y sus logs de esa petición también pasan por el filtro.
            using HttpResponseMessage correcto = await servidor.EnviarAsync(_http, Inicializar(puerto, $"Bearer {Token}"));
            string errores = await servidor.DetenerAsync();
            string[] ajenas = [.. errores.Split('\n').Where(linea => (linea.StartsWith("dbug: ", StringComparison.Ordinal) || linea.StartsWith("trce: ", StringComparison.Ordinal)) && !linea.AsSpan(6).StartsWith("NativeSsh", StringComparison.Ordinal))];
            salida.WriteLine($"respuesta: {respuesta.Split('\n')[0]}\nlíneas de Debug o Trace de otras categorías: {ajenas.Length}\n{string.Join('\n', ajenas.Take(5))}");

            // Assert
            _ = respuesta.Should().StartWith("HTTP/1.1 400", "Kestrel rechaza la cabecera mal formada");
            _ = correcto.StatusCode.Should().Be(HttpStatusCode.OK);
            _ = errores.Should().NotContain(Token);
            _ = ajenas.Should().BeEmpty("solo las categorías propias bajan de Information");
        }
    }
}
