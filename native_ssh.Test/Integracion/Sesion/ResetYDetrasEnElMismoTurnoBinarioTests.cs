using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Por el binario y stdio, en un mismo turno: una herramienta que cambia el estado de la sesión o del destino
    // (ssh_reset_shell, ssh_disconnect, ssh_set_readonly) y, detrás, otra llamada. Lo que llega después del reset es para el
    // shell de después del reset: un ssh_exec corre en el shell nuevo (ni en el viejo, ni cortado con él, ni quitado de la
    // cola), una escritura se hace, y con MaxSessions 1 una lectura no choca con el shell que el reset cierra. Las de
    // ssh_disconnect y ssh_set_readonly, en DESCONEXION. Cada prueba deja su desenlace en la salida («DESENLACE …»), para
    // contar cuántas veces pasa cada cosa en varias pasadas.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests(ITestOutputHelper salida)
    {
        private const int IdPrimera = 9031;

        // La salida de la prueba, para todas las partes de la clase (el parámetro del constructor solo se ve en esta).
        private readonly ITestOutputHelper _salida = salida;
        private const int IdDetras = 9032;
        private static readonly TimeSpan LimiteRespuestas = TimeSpan.FromSeconds(60);

        [GeneratedRegex("\"estado\":\"(?<estado>[A-Za-z]+)\"")]
        private static partial Regex RegexEstado();

        // El sshd, el binario y las respuestas que van llegando (stdio responde en orden de terminación).
        private sealed class Entorno(SshdPropio sshd, ClienteMcpBinario cliente, string? alias) : IAsyncDisposable
        {
            private readonly Dictionary<int, JsonNode> _respuestas = [];
            private readonly List<JsonNode> _todas = [];
            private int _siguienteEstado = 9100;

            public SshdPropio Sshd { get; } = sshd;

            public ClienteMcpBinario Cliente { get; } = cliente;

            public string Destino => Sshd.Sshd.Destino.Clave;

            // Un alias de una configuración de ssh propia para el mismo servidor (otro texto de destino), si se pidió.
            public string Alias => alias ?? throw new InvalidOperationException("Este entorno no tiene alias.");

            // extra: más variables para el binario (p. ej. el nivel de log o la traza interna de una prueba que guarda su diagnóstico).
            public static async Task<Entorno> CrearAsync(string configuracion, bool isConAlias = false, IReadOnlyDictionary<string, string>? extra = null)
            {
                SshdPropio sshd = new(configuracion);
                try
                {
                    Dictionary<string, string> entorno = new()
                    {
                        ["NATIVE_SSH_DIRECTORIO_SSH"] = sshd.Sshd.DirectorioEstado,
                        ["NATIVE_SSH_IDENTIDADES"] = sshd.Sshd.RutaClave
                    };
                    foreach ((string clave, string valor) in extra ?? new Dictionary<string, string>())
                        entorno[clave] = valor;
                    string? nombreAlias = null;
                    if (isConAlias)
                    {
                        // La configuración de ssh de la prueba (nunca la del usuario): el alias lleva al mismo servidor.
                        nombreAlias = "alias-mismo-servidor";
                        string config = Path.Combine(sshd.Directorio, "ssh_config_prueba");
                        await File.WriteAllTextAsync(config, $"Host {nombreAlias}\n  HostName {sshd.Sshd.Host}\n  Port {sshd.Sshd.Puerto}\n  User {sshd.Sshd.Usuario}\n  IdentityFile {sshd.Sshd.RutaClave}\n");
                        entorno["NATIVE_SSH_CONFIG_SSH"] = config;
                    }

                    ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
                    return new Entorno(sshd, cliente, nombreAlias);
                }
                catch
                {
                    sshd.Dispose();
                    throw;
                }
            }

            // Las respuestas de ssh_status que EsperarAsync dejó sin leer se quedan sin leer: al cerrarse stdin, el binario
            // termina sin esperar a que nadie las lea (CierreStdioBinarioTests).
            public async ValueTask DisposeAsync()
            {
                try
                {
                    await Cliente.DisposeAsync();
                }
                finally
                {
                    Sshd.Dispose();
                }
            }

            public static string Linea(int id, string herramienta, JsonObject argumentos) =>
                new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = herramienta, ["arguments"] = argumentos } }.ToJsonString();

            // Un ssh_status más, y lo que responda el servidor (la respuesta de cualquier llamada anterior, o la de este), por su id.
            public async Task<JsonNode> PedirEstadoAsync()
            {
                JsonNode respuesta = await Cliente.EnviarLineaAsync(Linea(_siguienteEstado++, "ssh_status", new JsonObject { ["destino"] = Destino }));
                _todas.Add(respuesta);
                if (respuesta["id"] is JsonValue id && id.GetValueKind() == System.Text.Json.JsonValueKind.Number)
                    _respuestas[id.GetValue<int>()] = respuesta;
                return respuesta;
            }

            // Todas las respuestas llegadas, en orden (también varias con el mismo id).
            public IReadOnlyList<JsonNode> Todas => _todas;

            // Las respuestas con ese id, en el orden en que llegaron.
            public IReadOnlyList<JsonNode> RespuestasCon(int id) =>
                [.. _todas.Where(r => r["id"] is JsonValue valor && valor.GetValueKind() == System.Text.Json.JsonValueKind.Number && valor.GetValue<int>() == id)];

            // Sigue pidiendo el estado hasta que se cumple 'condicion', sin pausas fijas, como mucho LimiteRespuestas.
            public async Task EsperarAsync(Func<bool> condicion)
            {
                long limite = Environment.TickCount64 + (long)LimiteRespuestas.TotalMilliseconds;
                while (!condicion() && Environment.TickCount64 < limite)
                    _ = await PedirEstadoAsync();
            }

            // Sigue pidiendo el estado hasta tener las respuestas de 'ids', sin pausas fijas, como mucho LimiteRespuestas.
            public async Task EsperarRespuestasAsync(params int[] ids)
            {
                long limite = Environment.TickCount64 + (long)LimiteRespuestas.TotalMilliseconds;
                while (!ids.All(_respuestas.ContainsKey) && Environment.TickCount64 < limite)
                    _ = await PedirEstadoAsync();
            }

            // Hasta que ssh_status enseña una petición tomada por la cola (peticionActual), sin pausas fijas. Ojo: la cola la toma
            // antes de conectar y de abrir el shell, así que no dice que el comando ya esté en el servidor (para eso,
            // EsperarArrancadoAsync). Si se agota el plazo, falla con el último estado: antes volvía sin decir nada y la prueba
            // seguía sin su precondición.
            public async Task EsperarComandoEnMarchaAsync()
            {
                long limite = Environment.TickCount64 + (long)LimiteRespuestas.TotalMilliseconds;
                string ultimo = string.Empty;
                while (Environment.TickCount64 < limite)
                {
                    JsonNode estado = await PedirEstadoAsync();
                    if (estado["id"]!.GetValue<int>() >= 9100)
                    {
                        ultimo = Respuesta(estado["id"]!.GetValue<int>()).Texto;
                        if (ultimo.Contains("\"peticionActual\":\"", StringComparison.Ordinal))
                            return;
                    }
                }

                throw new TimeoutException($"ssh_status no enseñó ninguna petición en marcha en {LimiteRespuestas.TotalSeconds:0} s. Último ssh_status: {ultimo}");
            }

            // Hasta que el comando de 'id' está de verdad en marcha en el servidor: ha creado 'arrancado' (lo primero que hace).
            // Si termina antes, falla al momento con su salida; si se agota el plazo, con la última.
            public async Task EsperarArrancadoAsync(string id, string arrancado)
            {
                long limite = Environment.TickCount64 + (long)LimiteRespuestas.TotalMilliseconds;
                while (!File.Exists(arrancado))
                {
                    (_, string ultima) = await Cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 0 });
                    if (EsperasPrueba.EstadoFinal(ultima) is { } final)
                        throw new InvalidOperationException($"El comando {id} terminó ({final}) sin llegar a arrancar en el servidor: {ultima}");
                    if (Environment.TickCount64 >= limite)
                        throw new TimeoutException($"El comando {id} no arrancó en el servidor en {LimiteRespuestas.TotalSeconds:0} s. Última salida: {ultima}");
                    await Task.Delay(EsperasPrueba.PausaSondeo);
                }
            }

            // Lo que explica una roja de las pruebas de MaxSessions 1, antes de que Dispose borre el directorio del sshd: el
            // ssh_output del comando de bloqueo, todas las respuestas de ssh_status, todo lo que dio el binario por stdout, las
            // líneas de la conexión (DiagnosticoConexion: los EventId 15 y 16 y la penalización del sshd), el log del sshd
            // (LogLevel DEBUG en esas pruebas) y, si se pidió, la traza interna del binario (solo la escribe el Debug: el AOT no la
            // compila) y su stderr, que es el log con el nivel de NATIVE_SSH_NIVEL_LOG. Termina el binario para tener su stderr
            // entero.
            public async Task<string> DiagnosticoAsync(string idBloqueo, string? traza)
            {
                (_, string salidaBloqueo) = await Cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = idBloqueo, ["desdeByte"] = 0 });
                string log = File.Exists(Sshd.Sshd.RutaLog) ? await File.ReadAllTextAsync(Sshd.Sshd.RutaLog) : "(sin sshd.log)";
                string lineasTraza = traza is null ? "(sin traza)"
                    : string.Join("\n", Directory.EnumerateFiles(Path.GetDirectoryName(traza)!, Path.GetFileName(traza) + ".*").SelectMany(File.ReadLines).Where(l => l.Contains("conex", StringComparison.OrdinalIgnoreCase) || l.Contains("plazo", StringComparison.OrdinalIgnoreCase) || l.Contains("retenida", StringComparison.OrdinalIgnoreCase)));
                string errores = await Cliente.TerminarAsync();
                return $"\n## ssh_output del comando de bloqueo ({idBloqueo})\n{salidaBloqueo}\n## ssh_status (todas las respuestas)\n{string.Join("\n", Todas.Select(r => r.ToJsonString()))}\n## stdout del binario (todo lo recibido, también las respuestas de las esperas)\n{Cliente.Salida}\n## conexiones (EventId 15 y 16 del binario; PerSourcePenalties del sshd)\n{DiagnosticoConexion.Lineas(log, errores)}\n## sshd.log\n{log}\n## traza interna (conexión, plazo, retenida)\n{lineasTraza}\n## stderr del binario\n{errores}";
            }

            // isError: el de la respuesta (sin el campo, false: el SDK lo omite en una correcta); sin respuesta, true.
            public (bool IsError, string Texto) Respuesta(int id)
            {
                JsonNode? resultado = _respuestas.GetValueOrDefault(id)?["result"];
                string texto = string.Join("\n", resultado?["content"]?.AsArray().Select(b => b?["text"]?.GetValue<string>()) ?? []);
                return (resultado is null || (resultado["isError"]?.GetValue<bool>() ?? false), texto);
            }

            // El reset y, detrás, la otra llamada, sin esperar a la respuesta del reset; después, las dos respuestas.
            public Task ResetYDetrasAsync(bool isVaciarCola, string herramienta, JsonObject argumentos) =>
                PrimeraYDetrasAsync("ssh_reset_shell", new JsonObject { ["destino"] = Destino, ["vaciarCola"] = isVaciarCola }, herramienta, argumentos);

            // La primera llamada y, detrás, la otra, sin esperar a la respuesta de la primera; después, las dos respuestas.
            public async Task PrimeraYDetrasAsync(string primera, JsonObject argumentosPrimera, string herramienta, JsonObject argumentos)
            {
                await Cliente.EnviarLineaSinRespuestaAsync(Linea(IdPrimera, primera, argumentosPrimera));
                await Cliente.EnviarLineaSinRespuestaAsync(Linea(IdDetras, herramienta, argumentos));
                await EsperarRespuestasAsync(IdPrimera, IdDetras);
            }
        }

        // Lo que le pasó al ssh_exec de detrás: en el shell nuevo, terminado en el viejo, cortado con el viejo, quitado de la cola,
        // con error o sin respuesta.
        private static string DesenlaceExec(bool isError, string texto, bool isLento)
        {
            string estado = RegexEstado().Match(texto).Groups["estado"].Value;
            return isError && texto.Length == 0 ? "sin_respuesta"
                : isError ? "error"
                : estado == "Completado" && texto.Contains("huella=viejo", StringComparison.Ordinal) ? "viejo_terminado"
                : estado == "Completado" && texto.Contains("huella=nueva", StringComparison.Ordinal) && (!isLento || texto.Contains("hecho", StringComparison.Ordinal)) ? "nuevo"
                : texto.Contains("cerró el shell de este comando", StringComparison.Ordinal) ? "viejo_cortado"
                : texto.Contains("quitó de la cola", StringComparison.Ordinal) || texto.Contains("Cancelada antes de empezar", StringComparison.Ordinal) ? "quitado"
                : $"otro_{estado}";
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ShellLibre_ResetYUnExecDetras_ElExecCorreEnElShellNuevo(bool isVaciarCola, bool isLento)
        {
            // Arrange: el shell abierto y libre, con una variable exportada en él (la huella del shell viejo).
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            (bool isErrorHuella, string huella) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "export NS_HUELLA=viejo", ["esperarSegundos"] = 30 });
            _ = isErrorHuella.Should().BeFalse(huella);
            string comando = (isLento ? "sleep 3; echo hecho; " : string.Empty) + "echo huella=${NS_HUELLA:-nueva}";

            // Act
            await e.ResetYDetrasAsync(isVaciarCola, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = comando, ["esperarSegundos"] = 30 });

            // Assert
            (bool isError, string exec) = e.Respuesta(IdDetras);
            string desenlace = DesenlaceExec(isError, exec, isLento);
            string visto = $"desenlace={desenlace} exec='{exec}' reset='{e.Respuesta(IdPrimera).Texto}'";
            _salida.WriteLine($"DESENLACE caso=exec vaciarCola={isVaciarCola} lento={isLento} desenlace={desenlace}");
            _ = desenlace.Should().Be("nuevo", "lo que llega después del reset es para el shell nuevo: " + visto);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ShellLibre_ResetYUnaEscrituraAbsolutaDetras_SeEscribe(bool isVaciarCola)
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            (bool isErrorAbrir, string abrir) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "true", ["esperarSegundos"] = 30 });
            _ = isErrorAbrir.Should().BeFalse(abrir);
            string ruta = Path.Combine(e.Sshd.Directorio, "escrito_tras_el_reset.txt");

            // Act
            await e.ResetYDetrasAsync(isVaciarCola, "ssh_write_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = ruta, ["contenido"] = "tras_el_reset\n" });

            // Assert
            (bool isError, string escritura) = e.Respuesta(IdDetras);
            bool isEscrito = File.Exists(ruta) && File.ReadAllText(ruta) == "tras_el_reset\n";
            string desenlace = !isError && isEscrito ? "escrita"
                : isError && escritura.Length == 0 ? "sin_respuesta"
                : escritura.Contains("cerró el shell", StringComparison.Ordinal) ? "cortada"
                : escritura.Contains("quitó de la cola", StringComparison.Ordinal) || escritura.Contains("Cancelada antes de empezar", StringComparison.Ordinal) ? "quitada"
                : "otro";
            string visto = $"desenlace={desenlace} escritura='{escritura}' reset='{e.Respuesta(IdPrimera).Texto}'";
            _salida.WriteLine($"DESENLACE caso=escritura vaciarCola={isVaciarCola} desenlace={desenlace}");
            _ = desenlace.Should().Be("escrita", "lo que llega después del reset es para el shell nuevo: " + visto);
        }

        // Con MaxSessions 1, un comando de verdad en marcha en el servidor (ya creó su archivo «arrancado») ocupa la única sesión
        // con su shell; en el mismo turno, ssh_reset_shell y una lectura (la receta de MaxSessions 1): el reset corta el comando
        // ya enviado y la lectura no choca con el shell que el reset cierra. Antes la espera miraba peticionActual, que la cola
        // fija antes de conectar: el reset llegaba siempre mientras el comando se conectaba y lo quitaba sin enviarlo, y la prueba
        // no tenía nunca un comando en marcha (40 de 40). Esa otra ventana es MaxSessions1_ResetMientrasConecta_….
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MaxSessions1_ComandoEnMarcha_ResetYUnaLecturaDetras_LaLecturaNoChocaConElShellViejo(bool isVaciarCola)
        {
            // Arrange: con MaxSessions 1, un comando en marcha ocupa la única sesión con su shell.
            await using Entorno e = await Entorno.CrearAsync("MaxSessions 1\nLogLevel DEBUG", extra: new Dictionary<string, string> { ["NATIVE_SSH_NIVEL_LOG"] = "Debug" });
            string archivo = Path.Combine(e.Sshd.Directorio, "leer.txt");
            await File.WriteAllTextAsync(archivo, "contenido_de_la_lectura\n");
            string liberar = Path.Combine(e.Sshd.Directorio, "liberar");
            string arrancado = Path.Combine(e.Sshd.Directorio, "arrancado");
            (bool isErrorBloqueo, string bloqueo) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"touch '{arrancado}'; until [ -f '{liberar}' ]; do sleep 0.1; done", ["esperarSegundos"] = 0 });
            _ = isErrorBloqueo.Should().BeFalse(bloqueo);
            string idBloqueo = JsonNode.Parse(bloqueo.Split('\n', 2)[0])!["id"]!.GetValue<string>();
            await e.EsperarArrancadoAsync(idBloqueo, arrancado);

            // Act: la receta de MaxSessions 1 (ssh_reset_shell y la lectura), en el mismo turno.
            await e.ResetYDetrasAsync(isVaciarCola, "ssh_read_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = archivo });

            // Assert
            (bool isError, string lectura) = e.Respuesta(IdDetras);
            (_, string trasReset) = await e.Cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = idBloqueo, ["desdeByte"] = 0 });
            bool isCortado = trasReset.Contains("ssh_reset_shell cerró el shell de este comando", StringComparison.Ordinal);
            string desenlace = !isError && lectura.Contains("contenido_de_la_lectura", StringComparison.Ordinal) ? "leida"
                : isError && lectura.Length == 0 ? "sin_respuesta"
                : lectura.Contains("MaxSessions", StringComparison.Ordinal) || lectura.Contains("sesiones", StringComparison.Ordinal) ? "rechazada_sesion"
                : "otro";
            _salida.WriteLine($"DESENLACE caso=lectura_maxsessions1 vaciarCola={isVaciarCola} desenlace={desenlace} comando={(isCortado ? "cortado" : "no_cortado")}");
            string visto = $"desenlace={desenlace} lectura='{lectura}' reset='{e.Respuesta(IdPrimera).Texto}' comando tras el reset='{trasReset}'";
            if (desenlace != "leida" || !isCortado)
            {
                visto += await e.DiagnosticoAsync(idBloqueo, null);
                _salida.WriteLine(visto);
            }

            _ = isCortado.Should().BeTrue("el comando estaba en marcha en el servidor y el reset cerró su shell (no lo quitó sin enviarlo): " + visto);
            _ = desenlace.Should().Be("leida", "la lectura de después del reset no choca con el shell que el reset cierra: " + visto);
        }

        // La otra ventana: el reset llega mientras la sesión del comando se conecta (la cola ya lo tomó: peticionActual), y lo
        // quita o lo cancela sin enviarlo; la lectura de detrás se lee. Es la ventana en que salió una roja en una pasada de la suite
        // entera (la lectura, «retenida localmente tras 1 intento fallido»: un intento de conexión había fallado), sin causa medida.
        // Por eso, si falla, guarda el log del sshd (LogLevel DEBUG), los ssh_status, el ssh_output del comando, el stderr del
        // binario con NATIVE_SSH_NIVEL_LOG=Debug (el EventId 15 dice el tipo de cada intento fallido, con el código del socket o
        // el motivo de la desconexión, y el 16 el cancelado; también con el AOT) y la traza interna (solo con el Debug).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MaxSessions1_ResetMientrasConecta_ResetYUnaLecturaDetras_LaLecturaSeLee(bool isVaciarCola)
        {
            // Arrange: la cola toma el comando y empieza a conectar.
            string traza = Path.Combine(Path.GetTempPath(), $"ns_traza_p11_{Guid.NewGuid():N}", "t");
            _ = Directory.CreateDirectory(Path.GetDirectoryName(traza)!);
            try
            {
                await using Entorno e = await Entorno.CrearAsync("MaxSessions 1\nLogLevel DEBUG", extra: new Dictionary<string, string> { ["NATIVE_SSH_NIVEL_LOG"] = "Debug", ["NATIVE_SSH_TRAZA_INTERNA"] = traza });
                string archivo = Path.Combine(e.Sshd.Directorio, "leer.txt");
                await File.WriteAllTextAsync(archivo, "contenido_de_la_lectura\n");
                string liberar = Path.Combine(e.Sshd.Directorio, "liberar");
                (bool isErrorBloqueo, string bloqueo) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = $"until [ -f '{liberar}' ]; do sleep 0.1; done", ["esperarSegundos"] = 0 });
                _ = isErrorBloqueo.Should().BeFalse(bloqueo);
                string idBloqueo = JsonNode.Parse(bloqueo.Split('\n', 2)[0])!["id"]!.GetValue<string>();
                await e.EsperarComandoEnMarchaAsync();

                // Act
                await e.ResetYDetrasAsync(isVaciarCola, "ssh_read_file", new JsonObject { ["destino"] = e.Destino, ["ruta"] = archivo });

                // Assert
                (bool isError, string lectura) = e.Respuesta(IdDetras);
                string reset = e.Respuesta(IdPrimera).Texto;
                (_, string trasReset) = await e.Cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = idBloqueo, ["desdeByte"] = 0 });
                bool isSinEnviar = trasReset.Contains("sin enviarse", StringComparison.Ordinal) || (reset.Contains("sin enviarla", StringComparison.Ordinal) && reset.Contains(idBloqueo, StringComparison.Ordinal));
                string desenlace = !isError && lectura.Contains("contenido_de_la_lectura", StringComparison.Ordinal) ? "leida"
                    : isError && lectura.Length == 0 ? "sin_respuesta"
                    : lectura.Contains("retenida localmente", StringComparison.Ordinal) ? "retenida"
                    : lectura.Contains("MaxSessions", StringComparison.Ordinal) || lectura.Contains("sesiones", StringComparison.Ordinal) ? "rechazada_sesion"
                    : "otro";
                _salida.WriteLine($"DESENLACE caso=lectura_maxsessions1_reset_mientras_conecta vaciarCola={isVaciarCola} desenlace={desenlace} comando={(isSinEnviar ? "sin_enviar" : "enviado")}");
                string visto = $"desenlace={desenlace} lectura='{lectura}' reset='{reset}' comando tras el reset='{trasReset}'";
                if (desenlace != "leida" || !isSinEnviar)
                {
                    visto += await e.DiagnosticoAsync(idBloqueo, traza);
                    _salida.WriteLine(visto);
                }

                _ = isSinEnviar.Should().BeTrue("precondición: el reset llegó mientras el comando se conectaba y lo quitó o lo canceló sin enviarlo (si no, esta prueba no pasó por su ventana): " + visto);
                _ = desenlace.Should().Be("leida", "la lectura de después del reset no choca con la apertura que el reset cortó: " + visto);
            }
            finally
            {
                foreach (string fichero in Directory.EnumerateFiles(Path.GetDirectoryName(traza)!))
                    File.Delete(fichero);
                Directory.Delete(Path.GetDirectoryName(traza)!);
            }
        }
    }
}
