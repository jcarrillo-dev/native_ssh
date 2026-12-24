using System.Diagnostics;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Arranque
{
    // El cierre del proceso por stdio con un servidor que deja de responder (SIGSTOP a los sshd-session de B, como en
    // ServidorCongeladoTests, sin ningún gancho) y una llamada a B en curso que no termina sola enseguida (ssh_disconnect,
    // ssh_reset_shell, ssh_write_file o ssh_set_cwd): la otra sesión (A, cuyo servidor responde) se cierra y borra su
    // guardarSalida antes de los 4 s del SIGKILL que mandan los clientes de MCP de TypeScript y Python tras cerrar stdin (2 s
    // hasta SIGTERM y 2 s más), y el proceso sale antes de ese SIGKILL. Antes el cierre de las sesiones esperaba a que terminara
    // cada manejador del SDK, y esas tres llamadas no atendían la cancelación: A empezaba a cerrarse a los 4–7,4 s y el proceso
    // salía a los 6–9,8 s. Las dos sesiones llevan un secreto de ssh_input (su cierre espera a las llamadas que las anotan) y un
    // guardarSalida. Cotas de reloj real: carril de Tiempos.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "Tiempos")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class CierreConServidorCongeladoBinarioTests(ITestOutputHelper salida)
    {
        // Desde que el cliente cierra stdin hasta su SIGKILL (TypeScript, stdio.ts; Python, stdio.py): 2 s + 2 s.
        private static readonly TimeSpan Sigkill = TimeSpan.FromSeconds(4);

        // Lo que se espera a que salga antes de matarlo: más que el peor caso medido antes (9,8 s), para que la prueba lo mida.
        private static readonly TimeSpan PlazoEspera = TimeSpan.FromSeconds(20);

        private const string Marca = "Cerrando la sesión con ";

        [Theory]
        [InlineData("ssh_disconnect")]
        [InlineData("ssh_reset_shell")]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_set_cwd")]
        public async Task CierreDeStdin_ConUnaLlamadaEnCursoAUnServidorCongelado_LaOtraSesionSeLimpiaAntesDelSigkill(string herramienta)
        {
            // Arrange
            using SshdPropio b = new(string.Empty);
            using SshdPropio a = new(string.Empty);
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cierrecongelado_{Guid.NewGuid():N}")).FullName;
            string[] congelados = [];
            try
            {
                File.WriteAllText(Path.Combine(directorio, "known_hosts"), File.ReadAllText(a.Sshd.RutaKnownHosts) + File.ReadAllText(b.Sshd.RutaKnownHosts));
                Dictionary<string, string> entorno = new()
                {
                    ["NATIVE_SSH_DIRECTORIO_SSH"] = directorio,
                    ["NATIVE_SSH_IDENTIDADES"] = $"{a.Sshd.RutaClave}:{b.Sshd.RutaClave}",
                    ["NATIVE_SSH_NIVEL_LOG"] = "Debug"
                };
                string destinoA = a.Sshd.Destino.Clave;
                string destinoB = b.Sshd.Destino.Clave;
                await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno, isSinLeerErrores: true);
                cliente.EmpezarALeerErrores();
                // B se abre la primera: un cierre que fuera de una sesión en otra, en el orden en que se abrieron, se quedaría en B
                // antes de llegar a A.
                _ = await PrepararSesionAsync(cliente, destinoB, "SecretoB-9Wd4Kz");
                string guardadoA = a.Sshd.RutaEnLasSesiones(await PrepararSesionAsync(cliente, destinoA, "SecretoA-7Qp2Lx"));
                congelados = b.Sshd.ProcesosDeConexion();
                _ = congelados.Should().NotBeEmpty();
                _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', congelados.Select(p => $"'{p}'"))}");
                await LanzarEnCursoAsync(cliente, herramienta, destinoB);

                // Act
                Stopwatch reloj = Stopwatch.StartNew();
                Task<(bool IsSalio, TimeSpan Tardo, string Errores)> cierre = cliente.CerrarEntradaYEsperarAsync(PlazoEspera);
                bool isBorradoATiempo = await CumpleAntesAsync(() => !File.Exists(guardadoA), Sigkill - reloj.Elapsed);
                TimeSpan borrado = reloj.Elapsed;
                (bool isSalio, TimeSpan tardo, string errores) = await cierre;
                salida.WriteLine($"RESULTADO {herramienta}: guardado_A_borrado_antes_de_4s={isBorradoATiempo} ({borrado.TotalSeconds:0.000}s) salio={isSalio} tardo={tardo.TotalSeconds:0.000}s guardado_A_al_final={File.Exists(guardadoA)}");

                // Assert
                using AssertionScope condiciones = new();
                _ = isBorradoATiempo.Should().BeTrue($"el guardarSalida de A se borra antes del SIGKILL de los 4 s; stderr:\n{errores}");
                _ = errores.Should().Contain(Marca + destinoA);
                _ = isSalio.Should().BeTrue(errores);
                _ = tardo.Should().BeLessThan(Sigkill, "todo el cierre, con el tope de la sesión de B, cabe antes del SIGKILL");
            }
            finally
            {
                if (congelados.Length > 0)
                    _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', congelados.Select(p => $"'{p}'"))}");
                Directory.Delete(directorio, recursive: true);
            }
        }

        // Tres sesiones cuyo servidor no responde (SIGSTOP a sus sshd-session), abiertas antes que A y cada una con un ssh_exec en
        // curso, y A, cuyo servidor responde, con un guardarSalida: el cierre de A no espera al de las de delante, así que su
        // guardarSalida se borra antes del SIGKILL de los 4 s y el proceso sale antes. Antes los cierres se lanzaban uno detrás de
        // otro en el mismo hilo, y la espera síncrona de hasta 1 s de cada sesión de delante a que su servidor confirmara el cierre
        // del canal del shell retrasaba el de A a 1+k s: con k = 3 su guardarSalida seguía en el servidor al salir (medido con el
        // binario: 2 de 2 con k = 3 y con k = 4).
        [Fact]
        public async Task CierreDeStdin_ConTresServidoresCongeladosDelante_LaSesionQueRespondeSeLimpiaAntesDelSigkill()
        {
            // Arrange
            const int Congeladas = 3;
            List<SshdPropio> bs = [];
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cierrecongeladas_{Guid.NewGuid():N}")).FullName;
            List<string> congelados = [];
            try
            {
                for (int i = 0; i < Congeladas; i++)
                    bs.Add(new SshdPropio(string.Empty));
                using SshdPropio a = new(string.Empty);
                File.WriteAllText(Path.Combine(directorio, "known_hosts"), string.Concat(bs.Select(b => File.ReadAllText(b.Sshd.RutaKnownHosts))) + File.ReadAllText(a.Sshd.RutaKnownHosts));
                Dictionary<string, string> entorno = new()
                {
                    ["NATIVE_SSH_DIRECTORIO_SSH"] = directorio,
                    ["NATIVE_SSH_IDENTIDADES"] = string.Join(':', bs.Select(b => b.Sshd.RutaClave).Append(a.Sshd.RutaClave)),
                    ["NATIVE_SSH_NIVEL_LOG"] = "Debug"
                };
                string destinoA = a.Sshd.Destino.Clave;
                await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno, isSinLeerErrores: true);
                cliente.EmpezarALeerErrores();
                // Las congeladas se abren antes que A (el orden en que el cierre recorre las sesiones), cada una con su shell.
                foreach (SshdPropio b in bs)
                {
                    (bool isError, string texto) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = b.Sshd.Destino.Clave, ["comando"] = "echo abierta", ["esperarSegundos"] = 30 });
                    _ = isError.Should().BeFalse(texto);
                }

                (bool isErrorA, string textoA) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destinoA, ["comando"] = "echo guardadoA", ["esperarSegundos"] = 30, ["guardarSalida"] = true });
                _ = isErrorA.Should().BeFalse(textoA);
                string guardadoA = a.Sshd.RutaEnLasSesiones(JsonNode.Parse(textoA.Split('\n')[0])!["archivo"]!.GetValue<string>());
                _ = File.Exists(guardadoA).Should().BeTrue("el guardarSalida de A está en su servidor");
                foreach (SshdPropio b in bs)
                {
                    string[] pids = b.Sshd.ProcesosDeConexion();
                    _ = pids.Should().NotBeEmpty();
                    congelados.AddRange(pids);
                    _ = BashLocal.Ejecutar($"kill -STOP {string.Join(' ', pids.Select(p => $"'{p}'"))}");
                }

                // Un ssh_exec a cada congelada, sin esperar su respuesta, hasta que ssh_status lo muestra en curso en las tres (si la
                // de una ya respondió, no va a estar en curso: falla al momento con su respuesta).
                int id = 9701;
                foreach (SshdPropio b in bs)
                    await cliente.EnviarLineaSinRespuestaAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id++, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = "ssh_exec", ["arguments"] = new JsonObject { ["destino"] = b.Sshd.Destino.Clave, ["comando"] = "echo hola", ["esperarSegundos"] = 60 } } }.ToJsonString());
                int idB = 9701;
                foreach (SshdPropio b in bs)
                    await EsperarConLlamadasAsync(cliente, b.Sshd.Destino.Clave, idB++);

                // Act
                Stopwatch reloj = Stopwatch.StartNew();
                Task<(bool IsSalio, TimeSpan Tardo, string Errores)> cierre = cliente.CerrarEntradaYEsperarAsync(PlazoEspera);
                bool isBorradoATiempo = await CumpleAntesAsync(() => !File.Exists(guardadoA), Sigkill - reloj.Elapsed);
                TimeSpan borrado = reloj.Elapsed;
                (bool isSalio, TimeSpan tardo, string errores) = await cierre;
                salida.WriteLine($"RESULTADO congeladas={Congeladas}: guardado_A_borrado_antes_de_4s={isBorradoATiempo} ({borrado.TotalSeconds:0.000}s) salio={isSalio} tardo={tardo.TotalSeconds:0.000}s guardado_A_al_final={File.Exists(guardadoA)}");

                // Assert
                using AssertionScope condiciones = new();
                _ = isBorradoATiempo.Should().BeTrue($"el cierre de A no espera al de las congeladas: su guardarSalida se borra antes del SIGKILL de los 4 s; stderr:\n{errores}");
                _ = errores.Should().Contain(Marca + destinoA);
                _ = isSalio.Should().BeTrue(errores);
                _ = tardo.Should().BeLessThan(Sigkill, "todo el cierre, con el tope único de las sesiones, cabe antes del SIGKILL");
            }
            finally
            {
                if (congelados.Count > 0)
                    _ = BashLocal.Ejecutar($"kill -CONT {string.Join(' ', congelados.Select(p => $"'{p}'"))}");
                foreach (SshdPropio b in bs)
                    b.Dispose();
                Directory.Delete(directorio, recursive: true);
            }
        }

        // Una sesión con un secreto de ssh_input ya enviado (el read lo leyó) y un guardarSalida en el servidor: la ruta del guardado.
        private static async Task<string> PrepararSesionAsync(ClienteMcpBinario cliente, string destino, string secreto)
        {
            (bool isError, string texto) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "read -rs PW; echo leida", ["esperarSegundos"] = 0 });
            _ = isError.Should().BeFalse(texto);
            string id = JsonNode.Parse(texto.Split('\n')[0])!["id"]!.GetValue<string>();
            string? ultimo = null;
            // ssh_input se rechaza hasta que el shell empieza el comando: se repite hasta que lo acepta, con ssh_output esperando
            // su avance entre medias (la condición, no un tiempo).
            for (int i = 0; i < 40; i++)
            {
                (bool isRechazado, string respuesta) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["secreto"] = true, ["esperarSegundos"] = 10 });
                ultimo = respuesta;
                if (!isRechazado)
                    break;
                _ = await cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["esperarSegundos"] = 1 });
            }

            _ = ultimo.Should().Contain("Completado", "el secreto se envió y el read terminó");
            (bool isErrorGuardado, string guardado) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo guardado", ["esperarSegundos"] = 30, ["guardarSalida"] = true });
            _ = isErrorGuardado.Should().BeFalse(guardado);
            return JsonNode.Parse(guardado.Split('\n')[0])!["archivo"]!.GetValue<string>();
        }

        // La llamada a B, sin esperar su respuesta, y la espera (por lo que deja en el log o en ssh_status) a que esté en curso.
        private static async Task LanzarEnCursoAsync(ClienteMcpBinario cliente, string herramienta, string destinoB)
        {
            JsonObject argumentos = herramienta switch
            {
                "ssh_write_file" => new JsonObject { ["destino"] = destinoB, ["ruta"] = "/tmp/ns_cierre_congelado.txt", ["contenido"] = "hola" },
                "ssh_set_cwd" => new JsonObject { ["destino"] = destinoB, ["ruta"] = "/tmp" },
                _ => new JsonObject { ["destino"] = destinoB }
            };
            int canalesAntes = Contar(cliente.ErroresLeidos, "Se cierra el canal del shell de " + destinoB);
            await cliente.EnviarLineaSinRespuestaAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 9001, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = herramienta, ["arguments"] = argumentos } }.ToJsonString());
            switch (herramienta)
            {
                case "ssh_disconnect":
                    // Su cierre de B ha empezado (y B ya no está en el gestor).
                    await EsperasPrueba.EsperarHastaAsync(() => cliente.ErroresLeidos.Contains(Marca + destinoB, StringComparison.Ordinal), EsperasPrueba.LimiteShell);
                    break;
                case "ssh_reset_shell":
                    // Ha cerrado el canal del shell de B y espera su confirmación (y después el borrado de su guardarSalida).
                    await EsperasPrueba.EsperarHastaAsync(() => Contar(cliente.ErroresLeidos, "Se cierra el canal del shell de " + destinoB) > canalesAntes, EsperasPrueba.LimiteShell);
                    break;
                default:
                    // Su petición es la del shell de B (ssh_status sin destino no toca B ni espera a nada).
                    await EsperarConLlamadasAsync(cliente, destinoB, 9001);
                    break;
            }
        }

        // Hasta que ssh_status enseña la petición en curso del shell de B, con una pausa entre llamadas; si la llamada a B (idB)
        // ya respondió, no va a estar en curso: falla al momento con su respuesta.
        private static async Task EsperarConLlamadasAsync(ClienteMcpBinario cliente, string destinoB, int idB)
        {
            long limite = Environment.TickCount64 + (long)EsperasPrueba.LimiteShell.TotalMilliseconds;
            string estado = string.Empty;
            while (Environment.TickCount64 < limite)
            {
                (_, estado) = await cliente.LlamarAsync("ssh_status", []);
                if (JsonNode.Parse(estado)?["sesiones"] is JsonArray sesiones)
                    foreach (JsonNode? sesion in sesiones)
                        if (sesion?["destino"]?.GetValue<string>() == destinoB && sesion?["peticionActual"] is not null)
                            return;
                if (cliente.RespuestaA(idB) is { } respuesta)
                    throw new InvalidOperationException($"La llamada a B ya respondió sin llegar a estar en curso: {respuesta}");
                await Task.Delay(EsperasPrueba.PausaSondeo);
            }

            throw new TimeoutException($"La llamada a B no llegó a estar en curso. Último ssh_status: {estado}");
        }

        // Si la condición se cumple antes de 'limite' (sin lanzar si no: la prueba lo dice con su motivo).
        private static async Task<bool> CumpleAntesAsync(Func<bool> condicion, TimeSpan limite)
        {
            try
            {
                await EsperasPrueba.EsperarHastaAsync(condicion, limite > TimeSpan.Zero ? limite : TimeSpan.Zero);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        private static int Contar(string texto, string patron)
        {
            int n = 0;
            for (int i = texto.IndexOf(patron, StringComparison.Ordinal); i >= 0; i = texto.IndexOf(patron, i + 1, StringComparison.Ordinal))
                n++;
            return n;
        }
    }
}
