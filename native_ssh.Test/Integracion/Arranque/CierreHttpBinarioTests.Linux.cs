using System.Diagnostics;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Arranque
{
    // El cierre del proceso en modo HTTP: con SIGTERM, native_ssh cierra sus sesiones (y borra su guardarSalida del servidor) al
    // empezar la parada, y no sale hasta que ese cierre termina (con su tope), porque libera la aplicación al salir. Antes no
    // la liberaba (desde la v2.0.0): con SIGTERM ninguna sesión se cerraba y su guardarSalida se quedaba en el servidor.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class CierreHttpBinarioTests(ITestOutputHelper salida)
    {
        private const string Token = "token-http-cierre-r21-4k9z";

        private const string Marca = "Cerrando la sesión con ";

        // La línea del log (Debug) con que termina el cierre de las sesiones de native_ssh.
        private const string FinDelCierre = "Cierre de native_ssh terminado: ";

        // Desde SIGTERM: el mismo presupuesto que por stdio desde el cierre de stdin.
        private static readonly TimeSpan Presupuesto = TimeSpan.FromSeconds(4);

        private int _siguienteId;

        // Con SIGTERM y una sesión con un guardarSalida: el guardado se borra y el log dice que la sesión se cerró.
        [Fact]
        public async Task Sigterm_CierraLaSesionYBorraSuGuardarSalida()
        {
            // Arrange
            using SshdPropio sshd = new(string.Empty);
            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };
            await using ServidorHttpBinario servidor = await ArrancarAsync(sshd.Sshd.DirectorioEstado, sshd.Sshd.RutaClave);
            string destino = sshd.Sshd.Destino.Clave;
            string guardado = sshd.Sshd.RutaEnLasSesiones(await GuardarAsync(servidor, http, destino));

            // Act
            string errores = await servidor.DetenerAsync();

            // Assert
            salida.WriteLine($"RESULTADO guardado_tras_salir={File.Exists(guardado)}");
            using AssertionScope condiciones = new();
            _ = File.Exists(guardado).Should().BeFalse($"al pararse, native_ssh cierra la sesión y borra su guardarSalida; stderr:\n{errores}");
            _ = errores.Should().Contain(Marca + destino);
        }

        // Con SIGTERM, una sesión cuyo servidor responde (A) y otra cuyo servidor no responde (B, SIGSTOP a sus sshd-session): A se
        // limpia antes de los 4 s, y native_ssh no sale hasta terminar el cierre de las dos (la línea con que termina, en el log),
        // con B en su tope. Cotas de reloj real: carril de Tiempos.
        [Fact]
        [Trait("Categoria", "Tiempos")]
        public async Task Sigterm_ConUnServidorCongelado_LaOtraSeLimpiaATiempo_YSaleTrasTerminarElCierre()
        {
            // Arrange
            using SshdPropio b = new(string.Empty);
            using SshdPropio a = new(string.Empty);
            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cierrehttp_{Guid.NewGuid():N}")).FullName;
            string[] congelados = [];
            try
            {
                File.WriteAllText(Path.Combine(directorio, "known_hosts"), File.ReadAllText(a.Sshd.RutaKnownHosts) + File.ReadAllText(b.Sshd.RutaKnownHosts));
                await using ServidorHttpBinario servidor = await ArrancarAsync(directorio, $"{a.Sshd.RutaClave}:{b.Sshd.RutaClave}");
                _ = await GuardarAsync(servidor, http, b.Sshd.Destino.Clave);
                string guardadoA = a.Sshd.RutaEnLasSesiones(await GuardarAsync(servidor, http, a.Sshd.Destino.Clave));
                congelados = b.Sshd.ProcesosDeConexion();
                _ = congelados.Should().NotBeEmpty();
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', congelados.Select(p => $"'{p}'"))}");

                // Act
                Stopwatch reloj = Stopwatch.StartNew();
                ServidorHttpBinario.MandarSigterm(servidor.Pid);
                bool isBorradoATiempo = await CumpleAntesAsync(() => !File.Exists(guardadoA), Presupuesto);
                TimeSpan borrado = reloj.Elapsed;
                int codigo = await servidor.EsperarFinAsync(TimeSpan.FromSeconds(20));
                string errores = servidor.Errores;
                salida.WriteLine($"RESULTADO guardado_A_borrado_antes_de_4s={isBorradoATiempo} ({borrado.TotalSeconds:0.000}s) codigo={codigo} salio_a={reloj.Elapsed.TotalSeconds:0.000}s");

                // Assert
                using AssertionScope condiciones = new();
                _ = isBorradoATiempo.Should().BeTrue($"el guardarSalida de A se borra antes de 4 s desde SIGTERM; stderr:\n{errores}");
                _ = codigo.Should().Be(0, errores);
                _ = errores.Should().Contain(Marca + a.Sshd.Destino.Clave).And.Contain(Marca + b.Sshd.Destino.Clave);
                _ = errores.Should().Contain(FinDelCierre, "native_ssh espera al cierre de sus sesiones antes de salir");
            }
            finally
            {
                if (congelados.Length > 0)
                    _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', congelados.Select(p => $"'{p}'"))}");
                Directory.Delete(directorio, recursive: true);
            }
        }

        // Lo mismo con una llamada a B en curso (ssh_disconnect, ssh_reset_shell o ssh_write_file): A se limpia antes de los 4 s
        // desde SIGTERM, aunque esa llamada siga. Por HTTP el SDK no cancela un POST en curso al pararse el host (solo cuando se
        // corta la petición), así que la salida espera a que esa llamada termine sola: la prueba la anota y solo exige que salga
        // con 0 (la limpieza no depende de ella). Cotas de reloj real: carril de Tiempos.
        [Theory]
        [Trait("Categoria", "Tiempos")]
        [InlineData("ssh_disconnect")]
        [InlineData("ssh_reset_shell")]
        [InlineData("ssh_write_file")]
        public async Task Sigterm_ConUnaLlamadaEnCursoAUnServidorCongelado_LaOtraSeLimpiaATiempo(string herramienta)
        {
            // Arrange
            using SshdPropio b = new(string.Empty);
            using SshdPropio a = new(string.Empty);
            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(60) };
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cierrehttp_{Guid.NewGuid():N}")).FullName;
            string[] congelados = [];
            try
            {
                File.WriteAllText(Path.Combine(directorio, "known_hosts"), File.ReadAllText(a.Sshd.RutaKnownHosts) + File.ReadAllText(b.Sshd.RutaKnownHosts));
                await using ServidorHttpBinario servidor = await ArrancarAsync(directorio, $"{a.Sshd.RutaClave}:{b.Sshd.RutaClave}");
                string destinoB = b.Sshd.Destino.Clave;
                _ = await GuardarAsync(servidor, http, destinoB);
                string guardadoA = a.Sshd.RutaEnLasSesiones(await GuardarAsync(servidor, http, a.Sshd.Destino.Clave));
                congelados = b.Sshd.ProcesosDeConexion();
                _ = congelados.Should().NotBeEmpty();
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', congelados.Select(p => $"'{p}'"))}");
                JsonObject argumentos = herramienta == "ssh_write_file"
                    ? new JsonObject { ["destino"] = destinoB, ["ruta"] = "/tmp/ns_cierre_http.txt", ["contenido"] = "hola" }
                    : new JsonObject { ["destino"] = destinoB };
                Task<(bool IsError, string Texto)> enCurso = LlamarAsync(servidor, http, herramienta, argumentos);
                await EsperarEnCursoAsync(servidor, http, herramienta, destinoB, enCurso);

                // Act
                Stopwatch reloj = Stopwatch.StartNew();
                ServidorHttpBinario.MandarSigterm(servidor.Pid);
                bool isBorradoATiempo = await CumpleAntesAsync(() => !File.Exists(guardadoA), Presupuesto);
                TimeSpan borrado = reloj.Elapsed;
                int codigo = await servidor.EsperarFinAsync(TimeSpan.FromSeconds(30));
                TimeSpan salioA = reloj.Elapsed;
                Exception? errorEnCurso = await Record.ExceptionAsync(() => enCurso.WaitAsync(TimeSpan.FromSeconds(30)));
                string errores = servidor.Errores;
                salida.WriteLine($"RESULTADO http {herramienta}: guardado_A_borrado_antes_de_4s={isBorradoATiempo} ({borrado.TotalSeconds:0.000}s) codigo={codigo} salio_a={salioA.TotalSeconds:0.000}s llamada_en_curso={(errorEnCurso is null ? "respondió" : errorEnCurso.GetType().Name)}");

                // Assert
                using AssertionScope condiciones = new();
                _ = isBorradoATiempo.Should().BeTrue($"el guardarSalida de A se borra antes de 4 s desde SIGTERM; stderr:\n{errores}");
                _ = codigo.Should().Be(0, errores);
                _ = errores.Should().Contain(FinDelCierre, "native_ssh espera al cierre de sus sesiones antes de salir");
            }
            finally
            {
                if (congelados.Length > 0)
                    _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', congelados.Select(p => $"'{p}'"))}");
                Directory.Delete(directorio, recursive: true);
            }
        }

        // Hasta que la llamada a B está en curso: su cierre de B empezó (ssh_disconnect), cerró el canal del shell de B
        // (ssh_reset_shell) o su petición es la del shell de B (ssh_write_file, por ssh_status, otra petición sin estado).
        // Si la llamada (enCurso) ya respondió, no va a estar en curso: falla al momento con su respuesta.
        private async Task EsperarEnCursoAsync(ServidorHttpBinario servidor, HttpClient http, string herramienta, string destinoB, Task<(bool IsError, string Texto)> enCurso)
        {
            if (herramienta == "ssh_disconnect")
            {
                await EsperasPrueba.EsperarHastaAsync(() => servidor.Errores.Contains(Marca + destinoB, StringComparison.Ordinal), EsperasPrueba.LimiteShell);
                return;
            }

            if (herramienta == "ssh_reset_shell")
            {
                await EsperasPrueba.EsperarHastaAsync(() => servidor.Errores.Contains("Se cierra el canal del shell de " + destinoB, StringComparison.Ordinal), EsperasPrueba.LimiteShell);
                return;
            }

            long limite = Environment.TickCount64 + (long)EsperasPrueba.LimiteShell.TotalMilliseconds;
            string estado = string.Empty;
            while (Environment.TickCount64 < limite)
            {
                (_, estado) = await LlamarAsync(servidor, http, "ssh_status", []);
                if (JsonNode.Parse(estado)?["sesiones"] is JsonArray sesiones)
                    foreach (JsonNode? sesion in sesiones)
                        if (sesion?["destino"]?.GetValue<string>() == destinoB && sesion?["peticionActual"] is not null)
                            return;
                if (enCurso.IsCompleted)
                    throw new InvalidOperationException($"La llamada a B ya respondió sin llegar a estar en curso: {(enCurso.IsCompletedSuccessfully ? enCurso.Result.Texto : enCurso.Exception?.Message)}");
                await Task.Delay(EsperasPrueba.PausaSondeo);
            }

            throw new TimeoutException($"La llamada a B no llegó a estar en curso. Último ssh_status: {estado}");
        }

        private static Task<ServidorHttpBinario> ArrancarAsync(string directorioSsh, string identidades) =>
            ServidorHttpBinario.ArrancarEnPuertoLibreAsync(new Dictionary<string, string>
            {
                [TokenHttp.VariableToken] = Token,
                ["NATIVE_SSH_DIRECTORIO_SSH"] = directorioSsh,
                ["NATIVE_SSH_IDENTIDADES"] = identidades,
                ["NATIVE_SSH_NIVEL_LOG"] = "Debug"
            });

        // Un ssh_exec con guardarSalida en el destino: la ruta del archivo en el servidor.
        private async Task<string> GuardarAsync(ServidorHttpBinario servidor, HttpClient http, string destino)
        {
            (bool isError, string texto) = await LlamarAsync(servidor, http, "ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo guardado", ["esperarSegundos"] = 30, ["guardarSalida"] = true });
            _ = isError.Should().BeFalse(texto);
            return JsonNode.Parse(texto.Split('\n')[0])!["archivo"]!.GetValue<string>();
        }

        private async Task<(bool IsError, string Texto)> LlamarAsync(ServidorHttpBinario servidor, HttpClient http, string herramienta, JsonObject argumentos)
        {
            string cuerpo = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = Interlocked.Increment(ref _siguienteId),
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = herramienta, ["arguments"] = argumentos }
            }.ToJsonString();
            using HttpRequestMessage peticion = new(HttpMethod.Post, $"http://127.0.0.1:{servidor.Puerto}/mcp") { Content = new StringContent(cuerpo, Encoding.UTF8, "application/json") };
            peticion.Headers.Accept.ParseAdd("application/json");
            peticion.Headers.Accept.ParseAdd("text/event-stream");
            _ = peticion.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Token}");
            using HttpResponseMessage respuesta = await servidor.EnviarAsync(http, peticion);
            string texto = await respuesta.Content.ReadAsStringAsync();
            string json = texto.Split('\n').FirstOrDefault(l => l.StartsWith("data: ", StringComparison.Ordinal)) is { } dato ? dato["data: ".Length..] : texto;
            JsonNode resultado = JsonNode.Parse(json)!["result"] ?? throw new InvalidOperationException($"Respuesta sin 'result' ({(int)respuesta.StatusCode}): {texto}");
            string bloques = string.Join('\n', resultado["content"]!.AsArray().Select(b => b!["text"]?.GetValue<string>() ?? string.Empty));
            return (resultado["isError"]?.GetValue<bool>() ?? false, bloques);
        }

        // Si la condición se cumple antes de 'limite' (sin lanzar si no: la prueba lo dice con su motivo).
        private static async Task<bool> CumpleAntesAsync(Func<bool> condicion, TimeSpan limite)
        {
            try
            {
                await EsperasPrueba.EsperarHastaAsync(condicion, limite);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }
}
