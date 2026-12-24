using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // El transporte solo sabe apartar el 'texto' de un ssh_input con secreto=true en su sitio: 'params.arguments', con 'params'
    // y 'arguments' objetos. Todo lo demás (un lote, una raíz que no es un objeto, unos 'params' o 'arguments' que no son
    // objetos, un 'secreto' en otro sitio, o, con 'secreto', una propiedad que no es de ssh_input) llegaba entero al SDK, que
    // lo leía en strings y en sus búferes: el secreto quedaba en claro en la memoria del proceso (medido con este escáner). Se
    // rechaza en el transporte, antes del SDK: búfer a cero, un error que dice qué estaba mal sin repetir el valor, y nada del
    // mensaje en memoria, en la respuesta ni en el log. Por el binario y por stdio, como SecretoEnMemoriaTests.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class SecretoFueraDeSitioTests(ITestOutputHelper salida)
    {
        internal const string MensajeNoEsObjeto = "Invalid Request: the message must be a single JSON object, so it was discarded without processing it.";
        internal const string MensajeParams = "Invalid Request: 'params' must be a JSON object, so the message was discarded without processing it.";
        internal const string MensajeArguments = "Invalid Request: 'params.arguments' must be a JSON object, so the message was discarded without processing it.";
        internal const string MensajeSecretoFuera = "Invalid Request: 'secreto' is only accepted directly in 'params.arguments' (an argument of ssh_input), so the message was discarded without processing it.";
        internal const string MensajeConSecreto = "Invalid Request: with 'secreto', 'params.arguments' only accepts the arguments of ssh_input (id, texto, enter, esperarSegundos and secreto), and only 'texto' may be an object or a list, so the message was discarded without processing it.";
        internal const string MensajeRepetido = "Invalid Request: duplicate JSON property name.";
        internal const string MensajeNoEsJson = "Failed to parse the JSON-RPC request.";
        internal const string MensajeLote = "Invalid Request: JSON-RPC batches (a JSON array) are not supported; send each message as a single JSON object on its own line.";
        private static readonly Dictionary<string, string> EntornoConEscaner = new() { [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1" };

        // Cada variante, con el error que debe dar. __SEC__ es el secreto.
        public static TheoryData<string, string, string> Variantes() => new()
        {
            { "lote", """[{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","texto":"__SEC__","secreto":true}}}]""", MensajeLote },
            { "raiz_texto", "\"__SEC__\"", MensajeNoEsObjeto },
            { "params_lista", """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":[{"name":"ssh_input","arguments":{"id":"1","texto":"__SEC__","secreto":true}}]}""", MensajeParams },
            { "params_texto", """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":"__SEC__"}""", MensajeParams },
            { "arguments_lista", """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"name":"ssh_input","arguments":[{"id":"1","texto":"__SEC__","secreto":true}]}}""", MensajeArguments },
            { "arguments_anidado", """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"name":"ssh_input","arguments":{"extra":{"texto":"__SEC__","secreto":true}}}}""", MensajeSecretoFuera },
            { "anidado_mayusculas", """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","extra":{"SECRETO":true,"texto":"__SEC__"}}}}""", MensajeSecretoFuera },
            { "anidado_escapado", """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","extra":{"secreto":true,"texto":"__SEC__"}}}}""", MensajeSecretoFuera },
            { "secreto_en_la_raiz", """{"jsonrpc":"2.0","id":901,"method":"tools/call","secreto":true,"params":{"name":"ssh_input","arguments":{"id":"1","texto":"__SEC__"}}}""", MensajeSecretoFuera },
            { "secreto_en_meta", """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"_meta":{"secreto":true},"name":"ssh_input","arguments":{"id":"1","texto":"__SEC__"}}}""", MensajeSecretoFuera },
            { "params_con_otra_grafia", """{"jsonrpc":"2.0","id":901,"method":"tools/call","Params":{"name":"ssh_input","arguments":{"id":"1","texto":"__SEC__","secreto":true}}}""", MensajeSecretoFuera },
            { "text_en_vez_de_texto", """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","text":"__SEC__","secreto":true}}}""", MensajeConSecreto },
            { "otra_propiedad", """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","texto":"x","nota":"__SEC__","secreto":true}}}""", MensajeConSecreto },
            { "id_objeto", """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":{"x":"__SEC__"},"texto":"x","secreto":true}}}""", MensajeConSecreto },
            { "otra_herramienta", """{"jsonrpc":"2.0","id":901,"method":"tools/call","params":{"name":"ssh_exec","arguments":{"destino":"a@b","comando":"__SEC__","secreto":true}}}""", MensajeConSecreto }
        };

        [Theory]
        [MemberData(nameof(Variantes))]
        public async Task SecretoFueraDeSuSitio_SeRechazaEnElTransporteSinDejarCopias(string variante, string plantilla, string esperado)
        {
            // Arrange
            string secreto = $"QZF{variante}{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(EntornoConEscaner);

            // Act
            JsonNode respuesta = await cliente.EnviarLineaAsync(plantilla.Replace("__SEC__", secreto, StringComparison.Ordinal));
            _ = await cliente.ListarHerramientasAsync();
            List<string> apariciones = EscanerMemoria.Buscar(cliente.Pid, secreto);
            foreach (string aparicion in apariciones)
                salida.WriteLine(aparicion);
            string errores = await cliente.TerminarAsync();

            // Assert
            salida.WriteLine(respuesta.ToJsonString());
            _ = respuesta["result"].Should().BeNull("el mensaje no debe llegar a la herramienta");
            _ = (respuesta["error"]?["code"]?.GetValue<int>()).Should().Be(-32600);
            _ = (respuesta["error"]?["message"]?.GetValue<string>()).Should().Be(esperado);
            _ = respuesta.ToJsonString().Should().NotContain(secreto);
            _ = errores.Should().NotContain(secreto);
            _ = apariciones.Should().BeEmpty("lo rechazado en el transporte no debe dejar el secreto en la memoria de native_ssh");
        }

        // Un ssh_input con secreto=true cuyo 'name' no es ssh_input: otra herramienta que existe y cuyos argumentos son también
        // de ssh_input ('id'), la misma con otra grafía, null, sin 'name' o uno que no es de ninguna herramienta. El 'texto'
        // sale del mensaje igual (SecretosEntrantes, «sea cual sea 'name'») y la llamada no ejecuta nada: otra herramienta la
        // rechaza porque 'texto' y 'secreto' no son argumentos suyos (resultado con isError), un nombre que no es de ninguna
        // falla como herramienta desconocida (-32602) y sin 'name' el SDK da un error interno (-32603). Medido así por stdio y
        // por HTTP (docs/seguridad.md). 'esperado': «herramienta|<texto del resultado>» o «<código>|<mensaje del error>».
        public static TheoryData<string, string, string> NombresQueNoSonSshInput() => new()
        {
            { "ssh_cancel", "\"name\":\"ssh_cancel\",", "herramienta|Argumentos no válidos para ssh_cancel: no se ha ejecutado nada. Argumentos desconocidos: texto (texto), secreto (booleano). Admitidos: id (texto, obligatorio)." },
            { "ssh_output", "\"name\":\"ssh_output\",", "herramienta|Argumentos no válidos para ssh_output: no se ha ejecutado nada. Argumentos desconocidos: texto (texto), secreto (booleano). Admitidos: id (texto, obligatorio), desdeByte (entero), esperarSegundos (entero)." },
            { "SSH_INPUT", "\"name\":\"SSH_INPUT\",", "-32602|Unknown tool: 'SSH_INPUT'" },
            { "null", "\"name\":null,", "-32602|Unknown tool: ''" },
            { "sin_name", string.Empty, "-32603|An error occurred." },
            { "no_existe", "\"name\":\"no_existe\",", "-32602|Unknown tool: 'no_existe'" }
        };

        // Lo que respondió la llamada, en la forma de 'esperado' de NombresQueNoSonSshInput.
        internal static string Respuesta(JsonNode respuesta) => respuesta["result"] is { } resultado
            ? (resultado["isError"]?.GetValue<bool>() == true ? "herramienta|" : "resultado sin error|") + string.Join("\n", resultado["content"]!.AsArray().Select(b => b?["text"]?.GetValue<string>()))
            : $"{respuesta["error"]?["code"]?.GetValue<int>()}|{respuesta["error"]?["message"]?.GetValue<string>()}";

        internal static string LlamadaConOtroNombre(int id, string nombre, string secreto) =>
            "{\"jsonrpc\":\"2.0\",\"id\":" + id.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"method\":\"tools/call\",\"params\":{" + nombre + "\"arguments\":{\"id\":\"noexiste\",\"texto\":\"" + secreto + "\",\"secreto\":true}}}";

        [Theory]
        [MemberData(nameof(NombresQueNoSonSshInput))]
        public async Task SecretoConOtroNombre_LaLlamadaSigueSinElSecretoYNoEjecutaNada(string variante, string nombre, string esperado)
        {
            // Arrange
            string secreto = $"QZO{variante}{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(EntornoConEscaner);

            // Act
            JsonNode respuesta = await cliente.EnviarLineaAsync(LlamadaConOtroNombre(906, nombre, secreto));
            _ = await cliente.ListarHerramientasAsync();
            List<string> apariciones = EscanerMemoria.Buscar(cliente.Pid, secreto);
            foreach (string aparicion in apariciones)
                salida.WriteLine(aparicion);
            string errores = await cliente.TerminarAsync();

            // Assert
            salida.WriteLine($"RESPUESTA {variante}: {respuesta.ToJsonString()}");
            _ = Respuesta(respuesta).Should().Be(esperado);
            _ = (respuesta["id"]?.GetValue<int>()).Should().Be(906);
            _ = respuesta.ToJsonString().Should().NotContain(secreto);
            _ = errores.Should().NotContain(secreto);
            _ = apariciones.Should().BeEmpty("el texto sale del mensaje sea cual sea 'name'");
        }

        // Las mismas variantes como notificación (sin 'id'): no hay respuesta que lleve el error (salvo el lote y la
        // raíz que no es un objeto, que se responden con id null), así que el rechazo queda en el log: un aviso con el
        // motivo y el byte en que se decidió, una vez y sin ningún valor ni nombre del mensaje. Antes no dejaba ningún
        // rastro. El secreto no queda en la memoria, en la salida ni en el log.
        [Theory]
        [MemberData(nameof(Variantes))]
        public async Task SecretoFueraDeSuSitio_ComoNotificacion_QuedaEnElLogSinElSecreto(string variante, string plantilla, string esperado)
        {
            // Arrange
            string secreto = $"QZL{variante}{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string notificacion = plantilla.Replace("\"id\":901,", string.Empty, StringComparison.Ordinal).Replace("__SEC__", secreto, StringComparison.Ordinal);
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(EntornoConEscaner);

            // Act
            await cliente.EnviarLineaSinRespuestaAsync(notificacion);
            _ = await cliente.ListarHerramientasAsync();
            List<string> apariciones = EscanerMemoria.Buscar(cliente.Pid, secreto);
            foreach (string aparicion in apariciones)
                salida.WriteLine(aparicion);
            string errores = await cliente.TerminarAsync();

            // Assert
            salida.WriteLine(errores);
            string[] avisos = [.. errores.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("Se rechazó un mensaje JSON-RPC por su forma", StringComparison.Ordinal))];
            _ = notificacion.Should().NotContain("\"id\":901");
            _ = avisos.Should().ContainSingle("el rechazo de una notificación tiene que quedar en el log, una vez").Which.Should().MatchRegex(@"^Se rechazó un mensaje JSON-RPC por su forma \(en el byte \d+\); su contenido no se registra\. Motivo: ")
                .And.EndWith(esperado);
            const string Byte = "(en el byte ";
            int inicioByte = avisos[0].IndexOf(Byte, StringComparison.Ordinal) + Byte.Length;
            int byteDecision = int.Parse(avisos[0].AsSpan(inicioByte, avisos[0].IndexOf(')', inicioByte) - inicioByte), System.Globalization.CultureInfo.InvariantCulture);
            _ = byteDecision.Should().BeLessThan(System.Text.Encoding.UTF8.GetByteCount(notificacion));
            _ = errores.Should().NotContain(secreto);
            _ = cliente.Salida.Should().NotContain(secreto);
            _ = cliente.Salida.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(plantilla.StartsWith('{') ? 2 : 3, "initialize y tools/list, y el error con id null del lote o de la raíz que no es un objeto");
            _ = apariciones.Should().BeEmpty("lo rechazado en el transporte no debe dejar el secreto en la memoria de native_ssh");
        }

        // Lo que el serializador del SDK no admite (un comentario, una coma final, más de 64 niveles de anidado), con un secreto
        // fuera de su sitio o en él, y 'texto' o 'secreto' dos veces con distinta grafía en su sitio (el apartado tomaría solo uno): lo rechaza el
        // examen de nombres repetidos, que lee con las opciones del SDK y sin distinguir mayúsculas, antes de mirar la forma;
        // tampoco llega al SDK ni deja el secreto en memoria, en la respuesta ni en el log.
        public static TheoryData<string, string, bool> NoAdmitidas() => new()
        {
            { "comentario", """{"jsonrpc":"2.0","id":905,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","extra":{"secreto":true,"texto":"__SEC__"}} /* c */}}""", false },
            { "coma_final", """{"jsonrpc":"2.0","id":905,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","extra":{"secreto":true,"texto":"__SEC__"},}}}""", false },
            // 66 objetos 'a' dentro de 'extra': el del secreto queda en el nivel 70.
            { "anidado_70", """{"jsonrpc":"2.0","id":905,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","extra":""" + string.Concat(Enumerable.Repeat("""{"a":""", 66)) + """{"secreto":true,"texto":"__SEC__"}""" + new string('}', 66) + "}}}", false },
            // El secreto en su sitio y, detrás, lo que el SDK no lee: si el examen dejara pasar el mensaje, quien lo lee después ya
            // habría pasado por el secreto cuando falla.
            { "anidado_70_tras_secreto", """{"jsonrpc":"2.0","id":905,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","texto":"__SEC__","secreto":true}},"x":""" + string.Concat(Enumerable.Repeat("""{"a":""", 69)) + "1" + new string('}', 69) + "}", false },
            { "comentario_tras_secreto", """{"jsonrpc":"2.0","id":905,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","texto":"__SEC__","secreto":true}} /* c */}""", false },
            { "texto_dos_grafias", """{"jsonrpc":"2.0","id":905,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","Texto":"__SEC__","texto":"x","secreto":true}}}""", true },
            { "texto_dos_grafias_al_reves", """{"jsonrpc":"2.0","id":905,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","texto":"x","Texto":"__SEC__","secreto":true}}}""", true },
            { "secreto_dos_grafias", """{"jsonrpc":"2.0","id":905,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"1","texto":"__SEC__","secreto":true,"SECRETO":false}}}""", true }
        };

        [Theory]
        [MemberData(nameof(NoAdmitidas))]
        public async Task NoAdmitidoPorElSdk_SeRechazaSinDejarCopias(string variante, string plantilla, bool isRepetido)
        {
            // Arrange
            string secreto = $"QZN{variante}{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(EntornoConEscaner);

            // Act
            JsonNode respuesta = await cliente.EnviarLineaAsync(plantilla.Replace("__SEC__", secreto, StringComparison.Ordinal));
            _ = await cliente.ListarHerramientasAsync();
            List<string> apariciones = EscanerMemoria.Buscar(cliente.Pid, secreto);
            foreach (string aparicion in apariciones)
                salida.WriteLine(aparicion);
            string errores = await cliente.TerminarAsync();

            // Assert
            salida.WriteLine(respuesta.ToJsonString());
            _ = respuesta["result"].Should().BeNull("el mensaje no debe llegar a la herramienta");
            _ = (respuesta["error"]?["code"]?.GetValue<int>()).Should().Be(isRepetido ? -32600 : -32700);
            _ = (respuesta["error"]?["message"]?.GetValue<string>()).Should().Be(isRepetido ? MensajeRepetido : MensajeNoEsJson);
            _ = respuesta.ToJsonString().Should().NotContain(secreto);
            _ = errores.Should().NotContain(secreto);
            _ = apariciones.Should().BeEmpty("lo rechazado en el transporte no debe dejar el secreto en la memoria de native_ssh");
        }

        // Lo que sí pasa: un ssh_input con secreto=false, uno con secreto=true y un '_meta' sin 'secreto', una herramienta sin
        // 'arguments', un 'params' null y los argumentos de ssh_input en su sitio con otra grafía (ID, Texto, SECRETO). Ninguno es
        // un error JSON-RPC (llegan a la herramienta, que responde lo suyo). Los de otra grafía la herramienta no los toma (el
        // validador los da por desconocidos) y el secreto no queda en memoria: es una prueba del conjunto de punta a punta. El
        // apartado de 'Texto' en el transporte lo fijan las de SecretosEntrantesTests con otra grafía; aquí, sin él, la copia
        // de 'params' la pone a cero después FiltroSecretos.
        public static TheoryData<string, string> Controles() => new()
        {
            { "secreto_false", """{"jsonrpc":"2.0","id":902,"method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"noexiste","texto":"hola","secreto":false}}}""" },
            { "secreto_con_meta", """{"jsonrpc":"2.0","id":902,"method":"tools/call","params":{"_meta":{"progressToken":"t1"},"name":"ssh_input","arguments":{"id":"noexiste","texto":"__SEC__","secreto":true}}}""" },
            { "sin_arguments", """{"jsonrpc":"2.0","id":902,"method":"tools/call","params":{"name":"ssh_status"}}""" },
            { "arguments_null", """{"jsonrpc":"2.0","id":902,"method":"tools/call","params":{"name":"ssh_status","arguments":null}}""" },
            { "params_null", """{"jsonrpc":"2.0","id":902,"method":"tools/list","params":null}""" },
            { "grafia_en_su_sitio", """{"jsonrpc":"2.0","id":902,"method":"tools/call","params":{"name":"ssh_input","arguments":{"ID":"noexiste","Texto":"__SEC__","SECRETO":true}}}""" }
        };

        [Theory]
        [MemberData(nameof(Controles))]
        public async Task MensajeEnSuSitio_LlegaALaHerramienta(string variante, string plantilla)
        {
            // Arrange
            string secreto = $"QZC{variante}{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(EntornoConEscaner);

            // Act
            JsonNode respuesta = await cliente.EnviarLineaAsync(plantilla.Replace("__SEC__", secreto, StringComparison.Ordinal));
            _ = await cliente.ListarHerramientasAsync();
            List<string> apariciones = EscanerMemoria.Buscar(cliente.Pid, secreto);

            // Assert
            salida.WriteLine(respuesta.ToJsonString());
            _ = respuesta["error"].Should().BeNull();
            _ = respuesta["result"].Should().NotBeNull();
            _ = respuesta.ToJsonString().Should().NotContain(secreto);
            _ = apariciones.Should().BeEmpty();
        }

        // Un id de cadena vacía ("") es un RequestId válido en JSON-RPC 2.0 y en el SDK de MCP: el binario responde con
        // "id": "", descarta secretos y contenidos volcados sin dejar copias ni descriptores abiertos, y no atasca las llegadas.
        [Fact]
        public async Task IdCadenaVacia_PorStdio_RespondeConIdVacioYSinDejarCopiasNiVolcados()
        {
            // Arrange
            string raiz = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_idvacio_{Guid.NewGuid():N}")).FullName;
            try
            {
                string bandeja = Directory.CreateDirectory(Path.Combine(raiz, "bandeja")).FullName;
                File.SetUnixFileMode(bandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                string secretoHerramienta = $"QZIDV1{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
                string secretoRechazadoSdk = $"QZIDV2{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
                string contenidoGrande = new('V', 330 * 1024);
                await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
                {
                    [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1",
                    ["NATIVE_SSH_BANDEJA"] = bandeja
                });

                // Act
                JsonNode respuestaEntrada = await cliente.EnviarLineaAsync("""{"jsonrpc":"2.0","id":"","method":"tools/call","params":{"name":"ssh_input","arguments":{"id":"noexiste","texto":"__SEC__","secreto":true}}}""".Replace("__SEC__", secretoHerramienta, StringComparison.Ordinal));
                JsonNode respuestaSinNombre = await cliente.EnviarLineaAsync("""{"jsonrpc":"2.0","id":"","method":"tools/call","params":{"name":null,"arguments":{"id":"noexiste","texto":"__SEC__","secreto":true}}}""".Replace("__SEC__", secretoRechazadoSdk, StringComparison.Ordinal));
                JsonNode respuestaVolcada = await cliente.EnviarLineaAsync("""{"jsonrpc":"2.0","id":"","method":"tools/call","params":{"name":"ssh_write_file","arguments":{"destino":"a@b","ruta":"/tmp/x","contenido":"__CONT__","desconocido":1}}}""".Replace("__CONT__", contenidoGrande, StringComparison.Ordinal));
                JsonNode respuestaSetCwd = await cliente.EnviarLineaAsync("""{"jsonrpc":"2.0","id":"","method":"tools/call","params":{"name":"ssh_set_cwd","arguments":{"destino":"a@b","ruta":null}}}""");
                string[] herramientas = await cliente.ListarHerramientasAsync();
                List<string> apariciones1 = EscanerMemoria.Buscar(cliente.Pid, secretoHerramienta);
                List<string> apariciones2 = EscanerMemoria.Buscar(cliente.Pid, secretoRechazadoSdk);
                string prefijoEscritura = Path.Combine(bandeja, "write");
                List<string> descriptoresVolcado = [];
                foreach (string entrada in Directory.EnumerateFileSystemEntries($"/proc/{cliente.Pid}/fd"))
                    try
                    {
                        if (File.ResolveLinkTarget(entrada, returnFinalTarget: false)?.Name is { } destino && destino.StartsWith(prefijoEscritura, StringComparison.Ordinal))
                            descriptoresVolcado.Add(destino);
                    }
                    catch (IOException)
                    {
                        // El descriptor pudo cerrarse entre enumerarlo y leer su destino.
                    }

                string errores = await cliente.TerminarAsync();

                // Assert
                foreach (JsonNode respuesta in (JsonNode[])[respuestaEntrada, respuestaSinNombre, respuestaVolcada, respuestaSetCwd])
                    _ = (respuesta["id"]?.GetValue<string>()).Should().Be(string.Empty, $"toda respuesta a id vacío debe llevar id:\"\" ({respuesta.ToJsonString()})");
                _ = (respuestaSinNombre["error"]?["code"]?.GetValue<int>()).Should().Be(-32602);
                _ = herramientas.Should().Contain("ssh_exec");
                _ = apariciones1.Should().BeEmpty("el secreto de una llamada con id vacío no debe quedar en memoria");
                _ = apariciones2.Should().BeEmpty("el secreto de una llamada con id vacío rechazada por el SDK debe descartarse al responder");
                _ = descriptoresVolcado.Should().BeEmpty("el archivo efímero volcado con id vacío debe soltarse al terminar la llamada");
                _ = errores.Should().NotContain(secretoHerramienta).And.NotContain(secretoRechazadoSdk);
            }
            finally
            {
                Directory.Delete(raiz, recursive: true);
            }
        }
    }
}
