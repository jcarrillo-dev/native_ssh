using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using NativeSsh.Seguridad;
using NativeSsh.Seguridad.Bandeja;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Cliente MCP mínimo por stdio contra el binario (el NativeSsh que se compila junto a las pruebas, o el de
    // NATIVE_SSH_BINARIO, p. ej. el publicado con AOT): initialize y tools/call, con plazo por respuesta. Guarda todo lo que
    // el servidor escribió en stdout (las respuestas) y en stderr (los logs) para buscar en ellos. Con isSinLeerErrores, stderr no
    // se lee hasta que la prueba lo pide (EmpezarALeerErrores) o hasta cerrarlo: un cliente que no vacía el log.
    public sealed partial class ClienteMcpBinario : IAsyncDisposable
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(90);

        // Con isSinEscapar, el texto que no es ASCII va tal cual en UTF-8 (como lo manda un cliente en JavaScript), sin \uXXXX.
        private static readonly JsonSerializerOptions SinEscapar = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        private readonly Process _proceso;
        private readonly StringBuilder _erroresLeidos = new();
        private Task<string>? _errores;
        private readonly StringBuilder _salida = new();
        private readonly JsonSerializerOptions? _opcionesEscritura;
        private readonly bool _isServidorAjeno;
        private readonly string? _bandeja;
        private int _siguienteId;
        private bool _isTerminado;

        private ClienteMcpBinario(Process proceso, bool isSinEscapar, bool isServidorAjeno, string? bandeja, bool isSinLeerErrores)
        {
            _proceso = proceso;
            _isServidorAjeno = isServidorAjeno;
            _bandeja = bandeja;
            _opcionesEscritura = isSinEscapar ? SinEscapar : null;
            if (!isSinLeerErrores)
                _errores = EnHiloPropio(proceso.StandardError.ReadToEnd);
        }

        // Lee el stderr del binario en un hilo propio, no en el grupo de hilos, que con la máquina cargada puede tardar más de lo que el
        // binario espera al salir a que se lea lo que queda (SalidaErrores.PlazoVaciado): si es más de lo que cabe en el tubo, se pierden
        // las últimas líneas, y la prueba que las busca en el log sale roja.
        internal static Task<string> EnHiloPropio(Func<string> leer) => Task.Factory.StartNew(leer, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        // Con isSinLeerErrores: empieza a leer stderr, línea a línea y en segundo plano (ErroresLeidos), cuando la prueba lo pide.
        public void EmpezarALeerErrores() => _errores ??= EnHiloPropio(LeerErrores);

        // Lo leído de stderr hasta ahora con EmpezarALeerErrores.
        public string ErroresLeidos
        {
            get
            {
                lock (_erroresLeidos)
                    return _erroresLeidos.ToString();
            }
        }

        // stderr entero, hasta que el binario lo cierra: si aún no se leía (isSinLeerErrores), desde ahora.
        private Task<string> ErroresAsync() => _errores ??= EnHiloPropio(LeerErrores);

        // Cuánto se espera al final de stderr con el binario ya terminado: se cierra con él, salvo que un proceso que lanzó lo
        // herede abierto y siga vivo.
        private static readonly TimeSpan EsperaErroresTrasSalir = TimeSpan.FromSeconds(10);

        // stderr entero con el binario ya terminado, con plazo: un proceso que lanzó y que lo heredó abierto lo mantendría abierto
        // y la prueba esperaría para siempre (antes, ReadToEndAsync sin plazo).
        private async Task<string> ErroresTrasSalirAsync()
        {
            try
            {
                return await ErroresAsync().WaitAsync(EsperaErroresTrasSalir);
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"El binario {_proceso.Id} terminó y su stderr sigue abierto tras {EsperaErroresTrasSalir.TotalSeconds:0} s: algún proceso que lanzó lo heredó y sigue vivo.", ex);
            }
        }

        private string LeerErrores()
        {
            while (_proceso.StandardError.ReadLine() is { } linea)
                lock (_erroresLeidos)
                    _ = _erroresLeidos.Append(linea).Append('\n');

            return ErroresLeidos;
        }

        // El binario corre en esta máquina: sin NATIVE_SSH_BANDEJA, su bandeja local sería la de serie,
        // <temporal>/native_ssh-<usuario>, que con el temporal de serie es la de quien pasa las pruebas (send, recv, logs y los
        // volcados del transporte en write). Si la prueba no da la suya en 'entorno', lleva una nueva en el temporal de las
        // pruebas (la crea el binario, 0700, si la usa), también si quien lanza las pruebas tiene la variable puesta, y se
        // devuelve para borrarla al cerrarlo; la de la prueba es suya y no se toca (null).
        internal static string? PonerBandeja(IDictionary<string, string?> variables, IReadOnlyDictionary<string, string> entorno)
        {
            if (entorno.ContainsKey(BandejaLocal.Variable))
                return null;

            string bandeja = Path.Combine(Path.GetTempPath(), $"ns_bandeja_{Guid.NewGuid():N}");
            variables[BandejaLocal.Variable] = bandeja;
            return bandeja;
        }

        // Borra la bandeja que puso PonerBandeja, con lo que el binario dejara en ella.
        internal static void BorrarBandeja(string? bandeja)
        {
            if (bandeja is not null && Directory.Exists(bandeja))
                Directory.Delete(bandeja, recursive: true);
        }

        public static string RutaBinario => Environment.GetEnvironmentVariable("NATIVE_SSH_BINARIO") is { Length: > 0 } ruta ? ruta : Path.Combine(AppContext.BaseDirectory, "NativeSsh");

        // El pid del servidor (para mirar su memoria: EscanerMemoria).
        public int Pid => _proceso.Id;

        // Todo lo que el servidor escribió en stdout hasta ahora (una línea JSON-RPC por mensaje).
        public string Salida => _salida.ToString();

        // El campo 'instructions' de la respuesta a initialize (null si no vino).
        public string? Instrucciones { get; private set; }

        // isServidorAjeno: el binario solo va a hablar con contenedores, y sus mensajes pueden pedir sudo (GuardaSudoBinario).
        // envoltorio: un programa con sus argumentos que ejecuta el binario en su lugar, con execv (el mismo pid), p. ej. para
        // ponerle un filtro seccomp; el binario va detrás, como su último argumento.
        // isSinLeerErrores: stderr no se lee hasta que la prueba lo pide (EmpezarALeerErrores) o hasta cerrarlo.
        public static async Task<ClienteMcpBinario> IniciarAsync(IReadOnlyDictionary<string, string> entorno, bool isSinEscapar = false, bool isServidorAjeno = false, IReadOnlyList<string>? envoltorio = null, bool isSinLeerErrores = false)
        {
            ProcessStartInfo inicio = new(envoltorio is null ? RutaBinario : envoltorio[0])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (envoltorio is not null)
            {
                for (int i = 1; i < envoltorio.Count; i++)
                    inicio.ArgumentList.Add(envoltorio[i]);
                inicio.ArgumentList.Add(RutaBinario);
            }

            _ = inicio.Environment.Remove("NATIVE_SSH_PASSWORD");
            _ = inicio.Environment.Remove("NATIVE_SSH_PASSPHRASE");
            _ = inicio.Environment.Remove("NATIVE_SSH_PASSPHRASE_FICHERO");
            _ = inicio.Environment.Remove(ProteccionMemoria.VariablePermitirVolcadosPrueba);

            // Nunca la configuración de ssh real del usuario (nombra servidores reales): la prueba que la quiera pone la suya.
            inicio.Environment["NATIVE_SSH_CONFIG_SSH"] = "none";
            _ = inicio.Environment.Remove("NATIVE_SSH_DIRECTORIO_SSH");
            foreach ((string clave, string valor) in entorno)
                inicio.Environment[clave] = valor;
            string? bandeja = PonerBandeja(inicio.Environment, entorno);

            // Solo contra sshd confinados (o un contenedor): sin stubs, un shell de esta máquina fuera del confinamiento
            // llegaría al sudo real.
            if (!isServidorAjeno)
                SshdConfinados.CerrarEntorno(inicio.Environment);
            ClienteMcpBinario cliente = new(Process.Start(inicio)!, isSinEscapar, isServidorAjeno, bandeja, isSinLeerErrores);
            JsonNode inicializacion = await cliente.EnviarAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "pruebas", ["version"] = "1" }
            });
            if (inicializacion["result"]?["serverInfo"]?["name"]?.GetValue<string>() != "native_ssh")
                throw new InvalidOperationException($"initialize inesperado: {inicializacion.ToJsonString()}");

            cliente.Instrucciones = inicializacion["result"]?["instructions"]?.GetValue<string>();

            await cliente.EscribirAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
            return cliente;
        }

        // Resultado de tools/call: si es error y el texto de sus bloques, unidos con '\n'.
        // Los nombres de las herramientas de tools/list, en su orden.
        public async Task<string[]> ListarHerramientasAsync()
        {
            JsonNode respuesta = await EnviarAsync("tools/list", []);
            JsonArray herramientas = respuesta["result"]?["tools"]?.AsArray() ?? throw new InvalidOperationException($"tools/list sin 'tools': {respuesta.ToJsonString()}");
            string[] nombres = new string[herramientas.Count];
            for (int i = 0; i < nombres.Length; i++)
                nombres[i] = herramientas[i]!["name"]!.GetValue<string>();
            return nombres;
        }

        // La respuesta (la línea entera) con ese id que ya llegó entre las leídas (también las que se saltó una llamada que
        // esperaba otra: stdio responde en orden de terminación), o null si aún no.
        public string? RespuestaA(int id)
        {
            foreach (string linea in Salida.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (JsonNode.Parse(linea) is JsonObject mensaje && mensaje["id"] is JsonValue valor && valor.GetValueKind() == System.Text.Json.JsonValueKind.Number && valor.GetValue<int>() == id)
                    return linea;
            return null;
        }

        // plazo: lo que se espera la respuesta (por defecto, Limite).
        public async Task<(bool IsError, string Texto)> LlamarAsync(string herramienta, JsonObject argumentos, TimeSpan? plazo = null)
        {
            JsonNode respuesta = await EnviarAsync("tools/call", new JsonObject { ["name"] = herramienta, ["arguments"] = argumentos }, plazo);
            JsonNode resultado = respuesta["result"] ?? throw new InvalidOperationException($"{herramienta}: respuesta sin 'result': {respuesta.ToJsonString()}");
            StringBuilder texto = new();
            foreach (JsonNode? bloque in resultado["content"]!.AsArray())
                _ = texto.Append(texto.Length == 0 ? string.Empty : "\n").Append(bloque?["text"]?.GetValue<string>());
            return (resultado["isError"]?.GetValue<bool>() ?? false, texto.ToString());
        }

        // Resultado de tools/call con sus bloques de contenido por separado: el tipo y el texto de cada uno, en orden.
        public async Task<(bool IsError, IReadOnlyList<(string Tipo, string Texto)> Bloques)> LlamarBloquesAsync(string herramienta, JsonObject argumentos)
        {
            JsonNode respuesta = await EnviarAsync("tools/call", new JsonObject { ["name"] = herramienta, ["arguments"] = argumentos });
            JsonNode resultado = respuesta["result"] ?? throw new InvalidOperationException($"{herramienta}: respuesta sin 'result': {respuesta.ToJsonString()}");
            List<(string Tipo, string Texto)> bloques = [];
            foreach (JsonNode? bloque in resultado["content"]!.AsArray())
                bloques.Add((bloque?["type"]?.GetValue<string>() ?? string.Empty, bloque?["text"]?.GetValue<string>() ?? string.Empty));
            return (resultado["isError"]?.GetValue<bool>() ?? false, bloques);
        }

        // Escribe 'linea' tal cual, sin pasar por el serializador (un lote, un 'params' que no es un objeto…), y devuelve la
        // primera línea que responda el servidor. Solo para mensajes que tienen respuesta.
        public async Task<JsonNode> EnviarLineaAsync(string linea)
        {
            GuardaSudoBinario.Exigir(linea, _isServidorAjeno);
            await _proceso.StandardInput.WriteLineAsync(linea);
            await _proceso.StandardInput.FlushAsync();
            using CancellationTokenSource plazo = new(Limite);
            string respuesta = await _proceso.StandardOutput.ReadLineAsync(plazo.Token) ?? throw new InvalidOperationException("El binario cerró stdout sin responder a la línea.");
            _ = _salida.AppendLine(respuesta);
            return JsonNode.Parse(respuesta)!;
        }

        // Escribe 'linea' tal cual y no espera respuesta (una notificación). Para saber que el servidor ya la leyó, la llamada
        // siguiente con respuesta: stdio las lee en orden.
        public async Task EnviarLineaSinRespuestaAsync(string linea)
        {
            GuardaSudoBinario.Exigir(linea, _isServidorAjeno);
            await _proceso.StandardInput.WriteLineAsync(linea);
            await _proceso.StandardInput.FlushAsync();
        }

        // Como EnviarLineaSinRespuestaAsync, varias líneas de una vez, en una sola escritura: las llamadas de un mismo turno que el
        // cliente lanza a la vez llegan juntas (el principio de cada una, en la misma lectura que el final de la anterior), sin
        // que el servidor termine la primera antes de leer la segunda. Antes iban línea a línea, y la entrada estándar del
        // proceso (AutoFlush) vaciaba cada una por separado: la segunda, si era de varios MiB, empezaba a llegar cuando la
        // primera ya había terminado (visto en la traza del binario).
        public async Task EnviarLineasJuntasAsync(params string[] lineas)
        {
            StringBuilder todas = new();
            foreach (string linea in lineas)
            {
                GuardaSudoBinario.Exigir(linea, _isServidorAjeno);
                _ = todas.Append(linea).Append('\n');
            }

            await _proceso.StandardInput.WriteAsync(todas.ToString());
            await _proceso.StandardInput.FlushAsync();
        }

        // Cierra stdin (el servidor termina, como en pruebas/humo-stdio.sh) y devuelve stderr; si no sale en 10 s, se mata y es
        // un TimeoutException con su stderr. Tiene que terminar con el código 0: uno distinto (o la muerte por una señal, que
        // .NET da como 128 + la señal) es un fallo que se dice con su stderr, también si ocurre después de la última respuesta.
        public async Task<string> TerminarAsync()
        {
            _isTerminado = true;
            _proceso.StandardInput.Close();
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(10));
            try
            {
                await _proceso.WaitForExitAsync(plazo.Token);
            }
            catch (OperationCanceledException ex)
            {
                // Un servidor por stdio termina al cerrarse stdin: si no lo hace en 10 s, es un fallo que se dice (antes se
                // mataba sin más y la prueba seguía), con su stderr para ver dónde se quedó.
                NativeSsh.Comun.DepuracionInterna.Escribir($"el binario {_proceso.Id} no terminó en 10 s tras cerrar stdin: {ex.Message}");
                _proceso.Kill(entireProcessTree: true);
                await _proceso.WaitForExitAsync();
                throw new TimeoutException($"El binario no terminó en 10 s tras cerrar stdin (se ha matado). stderr:\n{await ErroresTrasSalirAsync()}");
            }

            string errores = await ErroresTrasSalirAsync();
            ExigirSalidaLimpia(_proceso, "al cerrar stdin", errores);
            return errores;
        }

        // Un binario que no termina con 0 (o que muere por una señal) es un fallo de la prueba que lo lanzó, con su stderr.
        internal static void ExigirSalidaLimpia(Process proceso, string cuando, string errores)
        {
            int codigo = proceso.ExitCode;
            if (codigo == 0)
                return;

            string senal = codigo > 128 ? $" (la señal {codigo - 128})" : string.Empty;
            throw new InvalidOperationException($"El binario terminó {cuando} con el código {codigo}{senal}, no con 0. stderr:\n{errores}");
        }

        private async Task<JsonNode> EnviarAsync(string metodo, JsonObject parametros, TimeSpan? limite = null)
        {
            int id = ++_siguienteId;
            await EscribirAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = metodo, ["params"] = parametros });
            using CancellationTokenSource plazo = new(limite ?? Limite);
            while (true)
            {
                string? linea;
                try
                {
                    linea = await _proceso.StandardOutput.ReadLineAsync(plazo.Token);
                }
                catch (OperationCanceledException ex)
                {
                    NativeSsh.Comun.DepuracionInterna.Escribir($"el binario {_proceso.Id} no respondió a {metodo} ({id}): {ex.Message}");
                    throw new TimeoutException($"El binario no respondió a {metodo} en {(limite ?? Limite).TotalSeconds:0} s.");
                }

                if (linea is null)
                    throw new InvalidOperationException($"El binario cerró stdout sin responder a {metodo}.");

                _ = _salida.AppendLine(linea);
                JsonNode mensaje = JsonNode.Parse(linea)!;
                if (mensaje["id"]?.GetValue<int>() == id)
                    return mensaje;
            }
        }

        private async Task EscribirAsync(JsonObject mensaje)
        {
            string linea = mensaje.ToJsonString(_opcionesEscritura);
            GuardaSudoBinario.Exigir(linea, _isServidorAjeno);
            await _proceso.StandardInput.WriteLineAsync(linea);
            await _proceso.StandardInput.FlushAsync();
        }

        // Si la prueba no lo terminó, se termina aquí con la misma exigencia; si ya había terminado solo (murió antes), también
        // se mira cómo.
        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_isTerminado)
                {
                    if (!_proceso.HasExited)
                        _ = await TerminarAsync();
                    else
                        ExigirSalidaLimpia(_proceso, "antes de que la prueba lo cerrara", await ErroresTrasSalirAsync());
                }
            }
            finally
            {
                _proceso.Dispose();
                BorrarBandeja(_bandeja);
            }
        }
    }
}
