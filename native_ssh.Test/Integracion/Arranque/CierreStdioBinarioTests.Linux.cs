using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Arranque
{
    // Por el binario y stdio: al cerrarse stdin (o con SIGTERM) native_ssh termina en un plazo acotado aunque el cliente no lea
    // lo que queda en stdout ni en stderr, y no responde lo pendiente. Antes se quedaba escribiendo una respuesta en un stdout que
    // nadie leía (también con SIGTERM: solo salía con SIGKILL, sin su limpieza) y una llamada que aún esperaba retrasaba la salida
    // hasta el final de su espera. Cada prueba abre una sesión con un guardarSalida en el sshd confinado y comprueba la limpieza
    // de salida por lo que deja en el servidor (el guardado borrado) y en el log («Cerrando la sesión con …», en Debug), no solo
    // que el proceso salga. El tubo lleno se espera por condición (FIONREAD igual a su capacidad), nunca por tiempo.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class CierreStdioBinarioTests(ITestOutputHelper salida)
    {
        // Lo que se espera a que salga antes de matarlo (y dar la prueba por roja): más que la espera de la llamada larga que
        // hace la prueba de la llamada en curso no haría falta, pero así una salida que espera a esa llamada también es roja.
        private static readonly TimeSpan PlazoEspera = TimeSpan.FromSeconds(20);

        // Lo más que puede tardar en salir con lo pendiente: el tope de lo que sigue en vuelo tras el cierre, la limpieza de la
        // sesión (un sshd local) y el vaciado de stderr, con holgura para una máquina cargada. Por debajo de los 10 s con que el
        // arnés da por colgado un binario al cerrarlo (TerminarAsync).
        private static readonly TimeSpan MaximoSalida = TimeSpan.FromSeconds(8);

        // El ssh_exec que sigue en marcha al cerrar: dura más que PlazoEspera y su llamada espera su resultado otro tanto.
        private const int EsperaLarga = 60;

        private const string Marca = "Cerrando la sesión con ";

        // Una sesión abierta con un guardarSalida en el servidor (su archivo, tal como lo ven las sesiones del sshd confinado) y
        // el log en Debug, donde queda el cierre de la sesión.
        private sealed class Entorno(SshdPropio sshd, ClienteMcpBinario cliente, string guardado) : IAsyncDisposable
        {
            public SshdPropio Sshd { get; } = sshd;

            public ClienteMcpBinario Cliente { get; } = cliente;

            public string Destino => Sshd.Sshd.Destino.Clave;

            public bool IsGuardadoEnElServidor => File.Exists(Sshd.Sshd.RutaEnLasSesiones(guardado));

            public static async Task<Entorno> CrearAsync(bool isSinLeerErrores = false)
            {
                SshdPropio sshd = new(string.Empty);
                ClienteMcpBinario? cliente = null;
                try
                {
                    _ = sshd.Sshd.IsConfinado.Should().BeTrue("el guardado se mira por el espacio de nombres del sshd confinado");
                    Dictionary<string, string> entorno = new()
                    {
                        ["NATIVE_SSH_DIRECTORIO_SSH"] = sshd.Sshd.DirectorioEstado,
                        ["NATIVE_SSH_IDENTIDADES"] = sshd.Sshd.RutaClave,
                        ["NATIVE_SSH_NIVEL_LOG"] = "Debug"
                    };
                    cliente = await ClienteMcpBinario.IniciarAsync(entorno, isSinLeerErrores: isSinLeerErrores);
                    (bool isError, string texto) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = sshd.Sshd.Destino.Clave, ["comando"] = "echo guardado", ["esperarSegundos"] = 30, ["guardarSalida"] = true });
                    _ = isError.Should().BeFalse(texto);
                    string guardado = JsonNode.Parse(texto.Split('\n')[0])!["archivo"]!.GetValue<string>();
                    Entorno creado = new(sshd, cliente, guardado);
                    _ = creado.IsGuardadoEnElServidor.Should().BeTrue("el guardarSalida está en el servidor antes de cerrar");
                    return creado;
                }
                catch
                {
                    if (cliente is not null)
                        await cliente.DisposeAsync();
                    sshd.Dispose();
                    throw;
                }
            }

            // Un tools/list (más de 64 KiB de respuesta) que nadie lee, y la espera a que el binario llene con ella el tubo de
            // stdout: desde entonces está parado escribiéndola.
            public async Task DejarUnaRespuestaSinLeerAsync()
            {
                await Cliente.EnviarLineaSinRespuestaAsync("{\"jsonrpc\":\"2.0\",\"id\":900,\"method\":\"tools/list\",\"params\":{}}");
                await EsperasPrueba.EsperarHastaAsync(() => Cliente.TuboStdout() is { Bytes: > 0 } tubo && tubo.Bytes == tubo.Capacidad, EsperasPrueba.LimiteShell);
            }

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
        }

        private void Anotar(string caso, bool isSalio, TimeSpan tardo, Entorno e) =>
            salida.WriteLine($"RESULTADO {caso}: salio={isSalio} tardo={tardo.TotalSeconds:0.00}s guardado_en_el_servidor={e.IsGuardadoEnElServidor}");

        // El control: con todo leído, cerrar stdin cierra la sesión y borra el guardado (la comprobación de la limpieza funciona).
        [Fact]
        public async Task CierreDeStdin_ConTodoLeido_SaleYLimpia()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync();

            // Act
            (bool isSalio, TimeSpan tardo, string errores) = await e.Cliente.CerrarEntradaYEsperarAsync(PlazoEspera);

            // Assert
            Anotar("todo_leido", isSalio, tardo, e);
            _ = isSalio.Should().BeTrue(errores);
            _ = e.IsGuardadoEnElServidor.Should().BeFalse("la limpieza de salida borra el guardarSalida del servidor");
            _ = errores.Should().Contain(Marca + e.Destino);
        }

        // Una respuesta mayor que el tubo de stdout, que el cliente no lee, y el cierre de stdin.
        [Fact]
        public async Task CierreDeStdin_ConUnaRespuestaQueNadieLee_SaleATiempoYLimpia()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync();
            await e.DejarUnaRespuestaSinLeerAsync();

            // Act
            (bool isSalio, TimeSpan tardo, string errores) = await e.Cliente.CerrarEntradaYEsperarAsync(PlazoEspera);

            // Assert
            Anotar("respuesta_sin_leer", isSalio, tardo, e);
            _ = isSalio.Should().BeTrue($"sale aunque nadie lea stdout; stderr:\n{errores}");
            _ = tardo.Should().BeLessThan(MaximoSalida);
            _ = e.IsGuardadoEnElServidor.Should().BeFalse("la limpieza de salida borra el guardarSalida del servidor");
            _ = errores.Should().Contain(Marca + e.Destino);
        }

        // Una llamada que aún espera (un ssh_exec largo con su espera larga) y el cierre de stdin: no espera a que acabe.
        [Fact]
        public async Task CierreDeStdin_ConUnaLlamadaQueEspera_SaleATiempoYLimpia()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync();
            await e.Cliente.EnviarLineaSinRespuestaAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 901,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "ssh_exec", ["arguments"] = new JsonObject { ["destino"] = e.Destino, ["comando"] = $"sleep {EsperaLarga}", ["esperarSegundos"] = EsperaLarga } }
            }.ToJsonString());
            await EsperarComandoEnMarchaAsync(e, 901);

            // Act
            (bool isSalio, TimeSpan tardo, string errores) = await e.Cliente.CerrarEntradaYEsperarAsync(PlazoEspera);

            // Assert
            Anotar("llamada_en_curso", isSalio, tardo, e);
            _ = isSalio.Should().BeTrue($"no espera a que acabe la espera de la llamada; stderr:\n{errores}");
            _ = tardo.Should().BeLessThan(MaximoSalida);
            _ = e.IsGuardadoEnElServidor.Should().BeFalse("la limpieza de salida borra el guardarSalida del servidor");
            _ = errores.Should().Contain(Marca + e.Destino);
        }

        // SIGTERM con stdin abierto y la escritura de una respuesta parada en un stdout que nadie lee: lo mismo que al cerrar stdin.
        [Fact]
        public async Task Sigterm_ConUnaRespuestaQueNadieLee_SaleATiempoYLimpia()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync();
            await e.DejarUnaRespuestaSinLeerAsync();

            // Act
            (bool isSalio, TimeSpan tardo, string errores) = await e.Cliente.PararConSigtermYEsperarAsync(PlazoEspera);

            // Assert
            Anotar("sigterm_respuesta_sin_leer", isSalio, tardo, e);
            _ = isSalio.Should().BeTrue($"sale con SIGTERM aunque nadie lea stdout; stderr:\n{errores}");
            _ = tardo.Should().BeLessThan(MaximoSalida);
            _ = e.IsGuardadoEnElServidor.Should().BeFalse("la limpieza de salida borra el guardarSalida del servidor");
            _ = errores.Should().Contain(Marca + e.Destino);
        }

        // SIGTERM con stdin abierto y una llamada que espera: sale sin responder lo pendiente (ni con el error de la cancelación),
        // igual que al cerrar stdin.
        [Fact]
        public async Task Sigterm_ConUnaLlamadaQueEspera_NoRespondeLoPendiente()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync();
            await e.Cliente.EnviarLineaSinRespuestaAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 902,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "ssh_exec", ["arguments"] = new JsonObject { ["destino"] = e.Destino, ["comando"] = $"sleep {EsperaLarga}", ["esperarSegundos"] = EsperaLarga } }
            }.ToJsonString());
            await EsperarComandoEnMarchaAsync(e, 902);

            // Act
            (bool isSalio, TimeSpan tardo, string errores) = await e.Cliente.PararConSigtermYEsperarAsync(PlazoEspera);
            string resto = await e.Cliente.LeerRestoDeStdoutAsync();

            // Assert
            Anotar("sigterm_llamada_en_curso", isSalio, tardo, e);
            _ = isSalio.Should().BeTrue(errores);
            _ = tardo.Should().BeLessThan(MaximoSalida);
            _ = resto.Should().NotContain("\"id\":902", "con SIGTERM no se responde lo pendiente");
            _ = e.IsGuardadoEnElServidor.Should().BeFalse("la limpieza de salida borra el guardarSalida del servidor");
        }

        // Ni stdout ni stderr se leen: con los dos tubos llenos, cerrar stdin también termina, con la limpieza hecha.
        [Fact]
        public async Task CierreDeStdin_SinLeerStdoutNiStderr_SaleATiempoYLimpia()
        {
            // Arrange: el log (Debug) llena el tubo de stderr, que nadie lee, hasta que deja de crecer durante 20 llamadas seguidas
            // (el log está parado esperando a poder escribir); las respuestas se siguen leyendo hasta entonces.
            await using Entorno e = await Entorno.CrearAsync(isSinLeerErrores: true);
            int sinCrecer = 0;
            int anterior = -1;
            for (int i = 0; i < 4000 && sinCrecer < 20; i++)
            {
                _ = await e.Cliente.LlamarAsync("ssh_status", new JsonObject { ["destino"] = e.Destino }, TimeSpan.FromSeconds(10));
                int ahora = e.Cliente.TuboStderr().Bytes;
                sinCrecer = ahora == anterior ? sinCrecer + 1 : 0;
                anterior = ahora;
            }

            _ = sinCrecer.Should().BeGreaterThanOrEqualTo(20, "el log se quedó parado en el tubo de stderr que nadie lee");
            await e.DejarUnaRespuestaSinLeerAsync();

            // Act
            (bool isSalio, TimeSpan tardo, string errores) = await e.Cliente.CerrarEntradaYEsperarAsync(PlazoEspera);

            // Assert
            Anotar("sin_leer_stdout_ni_stderr", isSalio, tardo, e);
            _ = isSalio.Should().BeTrue($"sale aunque nadie lea stdout ni stderr; stderr:\n{errores[..Math.Min(4000, errores.Length)]}");
            _ = tardo.Should().BeLessThan(MaximoSalida);
            _ = e.IsGuardadoEnElServidor.Should().BeFalse("la limpieza de salida borra el guardarSalida del servidor");
        }

        // El camino hermano, en el propio transporte: con stdout lleno, llega una línea que rechaza (no es JSON, con su id).
        // Su error no puede salir, y el lector no se queda esperando a escribirlo: ve igual el cierre de stdin.
        [Fact]
        public async Task CierreDeStdin_ConElErrorDeUnaLineaRechazadaSinSalir_SaleATiempoYLimpia()
        {
            // Arrange: stderr se lee desde el principio, para ver cuándo el transporte ha rechazado la línea.
            await using Entorno e = await Entorno.CrearAsync(isSinLeerErrores: true);
            e.Cliente.EmpezarALeerErrores();
            await e.DejarUnaRespuestaSinLeerAsync();
            await e.Cliente.EnviarLineaSinRespuestaAsync("{\"jsonrpc\":\"2.0\",\"id\":903,");
            await EsperasPrueba.EsperarHastaAsync(() => e.Cliente.ErroresLeidos.Contains("Se descartó una línea de stdin que no es un mensaje JSON-RPC", StringComparison.Ordinal), EsperasPrueba.LimiteShell);

            // Act
            (bool isSalio, TimeSpan tardo, string errores) = await e.Cliente.CerrarEntradaYEsperarAsync(PlazoEspera);

            // Assert
            Anotar("error_del_lector_sin_salir", isSalio, tardo, e);
            _ = isSalio.Should().BeTrue($"el lector ve el cierre de stdin aunque no pueda escribir el error; stderr:\n{errores}");
            _ = tardo.Should().BeLessThan(MaximoSalida);
            _ = e.IsGuardadoEnElServidor.Should().BeFalse("la limpieza de salida borra el guardarSalida del servidor");
            _ = errores.Should().Contain(Marca + e.Destino);
        }

        // El presupuesto del transporte, con su valor: con una respuesta que nadie lee, sale en el tope de lo pendiente (1 s) más
        // medio segundo (la limpieza de la sesión, un sshd local, y la vuelta). Con un tope de 4 s salía a los 4,07 s y las
        // pruebas de arriba, con MaximoSalida (8 s, la holgura para la carga), pasaban igual. Cota de reloj real: Tiempos.
        [Fact]
        [Trait("Categoria", "Tiempos")]
        public async Task CierreDeStdin_ConUnaRespuestaQueNadieLee_SaleEnUnSegundoYMedio()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync();
            await e.DejarUnaRespuestaSinLeerAsync();

            // Act
            (bool isSalio, TimeSpan tardo, string errores) = await e.Cliente.CerrarEntradaYEsperarAsync(PlazoEspera);

            // Assert
            Anotar("tope_respuesta_sin_leer", isSalio, tardo, e);
            _ = isSalio.Should().BeTrue(errores);
            _ = tardo.Should().BeLessThan(TimeSpan.FromSeconds(1.5), "1 s para lo pendiente y medio segundo de margen");
            _ = e.IsGuardadoEnElServidor.Should().BeFalse("la limpieza de salida borra el guardarSalida del servidor");
        }

        // Lo mismo con una llamada que aún espera: el tope de 1 s y, al agotarse, se para el host y se cancela la llamada.
        [Fact]
        [Trait("Categoria", "Tiempos")]
        public async Task CierreDeStdin_ConUnaLlamadaQueEspera_SaleEnUnSegundoYMedio()
        {
            // Arrange
            await using Entorno e = await Entorno.CrearAsync();
            await e.Cliente.EnviarLineaSinRespuestaAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 904,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "ssh_exec", ["arguments"] = new JsonObject { ["destino"] = e.Destino, ["comando"] = $"sleep {EsperaLarga}", ["esperarSegundos"] = EsperaLarga } }
            }.ToJsonString());
            await EsperarComandoEnMarchaAsync(e, 904);

            // Act
            (bool isSalio, TimeSpan tardo, string errores) = await e.Cliente.CerrarEntradaYEsperarAsync(PlazoEspera);

            // Assert
            Anotar("tope_llamada_en_curso", isSalio, tardo, e);
            _ = isSalio.Should().BeTrue(errores);
            _ = tardo.Should().BeLessThan(TimeSpan.FromSeconds(1.5), "1 s para lo pendiente y medio segundo de margen");
            _ = e.IsGuardadoEnElServidor.Should().BeFalse("la limpieza de salida borra el guardarSalida del servidor");
        }

        // Hasta que ssh_status enseña el comando en marcha (peticionActual), sin pausas fijas.
        // Hasta que ssh_status enseña el ssh_exec largo (id) en marcha, con una pausa entre llamadas; si ya respondió, no va a
        // estar en marcha: falla al momento con su respuesta.
        private static async Task EsperarComandoEnMarchaAsync(Entorno e, int id)
        {
            long limite = Environment.TickCount64 + (long)EsperasPrueba.LimiteShell.TotalMilliseconds;
            string estado = string.Empty;
            while (Environment.TickCount64 < limite)
            {
                (_, estado) = await e.Cliente.LlamarAsync("ssh_status", new JsonObject { ["destino"] = e.Destino });
                if (estado.Contains("\"peticionActual\":\"", StringComparison.Ordinal))
                    return;
                if (e.Cliente.RespuestaA(id) is { } respuesta)
                    throw new InvalidOperationException($"El ssh_exec largo ya respondió sin estar en marcha: {respuesta}");
                await Task.Delay(EsperasPrueba.PausaSondeo);
            }

            throw new TimeoutException($"El ssh_exec largo no llegó a estar en marcha. Último ssh_status: {estado}");
        }
    }
}
