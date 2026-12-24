using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Buffers;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Por el binario (también el publicado con AOT, con NATIVE_SSH_BINARIO), de punta a punta y con el dato que da el servidor:
    // ningún sitio que corta, recorta o limpia lo que devolvió el servidor antes de taparlo deja salir un secreto de ssh_input
    // de la sesión, ni entero ni en trozo. El perfil que leen los 'bash -c' de los canales exec (BASH_ENV, detrás de una
    // bandera que la prueba crea cuando el secreto ya está registrado) escribe el texto del servidor. Un sitio por prueba: el
    // stderr incompleto de un canal con flujo, el shell que terminó antes de la orden, la vista previa de guardarSalida, el
    // archivo local de guardarLocal y su vista previa, el error de find, el recorte de la descripción de una petición y la
    // línea de un servidor sin bash.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class CorteSinTrozoBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Delante = "Error del perfil: ";
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(60);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cortebinario_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;

        private string Bandeja => Path.Combine(_directorio, "bandeja");
        private string Bandera => Path.Combine(_directorio, "bandera");

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_cliente is not null)
                    await _cliente.DisposeAsync();
                _sshd?.Dispose();
            }
            finally
            {
                Directory.Delete(_directorio, recursive: true);
            }
        }

        // El sshd con 'perfil' detrás de la bandera como BASH_ENV (y 'variables' además, en la misma línea SetEnv: sshd se queda
        // con la primera), el binario y los secretos registrados con ssh_input en el shell (por orden). Devuelve el destino; la
        // bandera la crea quien llama, ya con los secretos registrados.
        private async Task<string> PrepararAsync(string perfil, string[] secretos, string variables = "", bool isSinRegistrar = false)
        {
            string rutaPerfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(rutaPerfil, $"if [ -e '{Bandera}' ]; then\n{perfil}\nfi\n");
            _sshd = new SshdPropio($"SetEnv BASH_ENV={rutaPerfil} {variables}".TrimEnd());
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Bandeja
            };
            _cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            string destino = _sshd.Sshd.Destino.Clave;
            if (!isSinRegistrar)
                foreach (string secreto in secretos)
                    await RegistrarAsync(destino, secreto);
            return destino;
        }

        private async Task RegistrarAsync(string destino, string secreto)
        {
            string id = await LanzarLecturaAsync(destino);
            (bool isError, string entrada) = await _cliente!.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isError.Should().BeFalse(entrada);
        }

        // Lanza una lectura y espera, por su salida, a que el comando ya la esté pidiendo: antes, la entrada se rechaza (la orden
        // aún no ha llegado al shell). Antes se esperaba un tiempo, y con carga ssh_input llegaba antes que la orden.
        private async Task<string> LanzarLecturaAsync(string destino)
        {
            (bool _, string lectura) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo pidiendo; read -r PW; echo leida", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "pidiendo", Limite);
            return id;
        }

        private static string Visible(string texto) => texto.Replace("\u001b", "\\e", StringComparison.Ordinal).Replace("\u0007", "\\a", StringComparison.Ordinal);

        // (a) El stderr de una bajada pasa de los 16 KiB que guarda el canal con flujo y acaba justo en un secreto ENTERO (lo
        // que tira el tope se lleva la línea de fin): un secreto que acaba como empieza, o uno que acaba como empieza otro de
        // la sesión. Antes se quitaba su final como «principio de un secreto» y lo demás salía en claro.
        [Theory]
        [InlineData("Rk4Tq8Wz2R")]
        [InlineData("ClaveAdminA", "AlphaKey99")]
        public async Task StderrIncompletoQueAcabaEnUnSecretoEntero_SaleLaMarca(params string[] secretos)
        {
            // Arrange: relleno en líneas de 100 bytes y 'Error del perfil: ' + el primer secreto, que acaba en el byte 16384.
            string secreto = secretos[0];
            int relleno = (16 * 1024) - Delante.Length - secreto.Length;
            StringBuilder texto = new(relleno);
            while (texto.Length + 100 <= relleno)
                _ = texto.Append('X', 99).Append('\n');
            _ = texto.Append('X', relleno - texto.Length - 1).Append('\n');
            string archivoRelleno = Path.Combine(_directorio, "relleno.txt");
            await File.WriteAllTextAsync(archivoRelleno, texto.ToString());
            string destino = await PrepararAsync($"cat '{archivoRelleno}' >&2\nprintf '%s%s\\n' '{Delante}' '{secreto}' >&2", secretos);
            await File.WriteAllTextAsync(Bandera, string.Empty);

            // Act
            (bool isError, string mensaje) = await _cliente!.LlamarAsync("ssh_download_file", new JsonObject { ["destino"] = destino, ["ruta"] = Path.Combine(_directorio, "no_existe.bin"), ["nombreLocal"] = "no_existe.bin", ["esperarSegundos"] = 60 });

            // Assert
            salida.WriteLine($"el final: «{mensaje[Math.Max(0, mensaje.Length - 300)..]}»");
            _ = isError.Should().BeTrue();
            _ = CorteSinTrozoFuzzTests.Trozo(mensaje, secretos).Should().BeNull("ningún trozo del secreto");
            _ = mensaje.Should().Contain($"{Delante}{Marca} […]");
        }

        // (a) El shell de login termina antes de la orden de un canal exec y su última línea de stderr lleva un secreto entero
        // que acaba como empieza (o como empieza otro): antes, siempre, se le quitaba el final y lo demás salía en claro.
        [Theory]
        [InlineData("Rk4Tq8Wz2R")]
        [InlineData("ClaveAdminA", "AlphaKey99")]
        public async Task ShellQueTerminaAntesDeLaOrden_SuStderrConUnSecretoEntero_SaleLaMarca(params string[] secretos)
        {
            // Arrange
            string archivo = Path.Combine(_directorio, "leible.txt");
            await File.WriteAllTextAsync(archivo, "hola\n");
            string destino = await PrepararAsync($"printf 'perfil: token=%s\\n' '{secretos[0]}' >&2\nexit 1", secretos);
            await File.WriteAllTextAsync(Bandera, string.Empty);

            // Act
            (bool isError, string mensaje) = await _cliente!.LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivo });

            // Assert
            salida.WriteLine(mensaje);
            _ = isError.Should().BeTrue();
            _ = mensaje.Should().Contain("terminó antes de ejecutar la orden");
            _ = CorteSinTrozoFuzzTests.Trozo(mensaje, secretos).Should().BeNull("ningún trozo del secreto");
            _ = mensaje.Should().Contain($"perfil: token={Marca}");
        }

        // (a) El shell de login muere a mitad de escribir un secreto en su stderr: lo que queda al final es su principio, que ni
        // el tapado ni la frontera reconocen; no sale.
        [Fact]
        public async Task ShellQueTerminaAntesDeLaOrden_SuStderrAcabaEnElPrincipioDeUnSecreto_NoLoDeja()
        {
            // Arrange
            const string Secreto = "Rk4Tq8Wz2R";
            string archivo = Path.Combine(_directorio, "leible.txt");
            await File.WriteAllTextAsync(archivo, "hola\n");
            string destino = await PrepararAsync($"printf 'perfil: token=%s' '{Secreto[..6]}' >&2\nexit 1", [Secreto]);
            await File.WriteAllTextAsync(Bandera, string.Empty);

            // Act
            (bool isError, string mensaje) = await _cliente!.LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivo });

            // Assert
            salida.WriteLine(mensaje);
            _ = isError.Should().BeTrue();
            _ = mensaje.Should().Contain("perfil: token=");
            _ = CorteSinTrozoFuzzTests.Trozo(mensaje, [Secreto]).Should().BeNull("ningún trozo del secreto");
        }

        // (g) La salida de un comando que imprimió el secreto antes de que llegara por ssh_input (estaba en un archivo), leída
        // después con ssh_output por páginas de 64 KiB: el corte de la primera cae dentro del secreto. Ninguna página deja un
        // trozo (tampoco una pedida desde la mitad del secreto), y seguidas no pierden ni repiten nada. Antes la primera acababa
        // en su principio y la segunda empezaba por su resto, en claro: la frontera no reconoce ninguno de los dos.
        [Fact]
        public async Task SalidaAnteriorAlSecretoLeidaPorPaginas_NingunaPaginaDejaUnTrozo()
        {
            // Arrange
            const string Secreto = "Pq9Zt4Lm2Wx7";
            const int Pagina = 64 * 1024;
            string archivo = Path.Combine(_directorio, "datos.txt");
            await File.WriteAllTextAsync(archivo, new string('x', Pagina - 6) + Secreto + "\nfin\n");
            string destino = await PrepararAsync(":", [Secreto], isSinRegistrar: true);
            (bool isErrorCat, string lanzado) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"cat '{archivo}'", ["esperarSegundos"] = 30 });
            _ = isErrorCat.Should().BeFalse(lanzado[..Math.Min(lanzado.Length, 300)]);
            string id = JsonNode.Parse(lanzado.Split('\n')[0])!["id"]!.GetValue<string>();
            await RegistrarAsync(destino, Secreto);

            // Act
            (bool _, string primera) = await _cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 0 });
            long siguiente = JsonNode.Parse(primera.Split('\n')[0])!["siguienteByte"]!.GetValue<long>();
            (bool _, string segunda) = await _cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = siguiente });
            (bool _, string aMitad) = await _cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = Pagina - 3 });

            // Assert
            salida.WriteLine($"primera: {primera.Split('\n')[0]} … {primera[^Math.Min(primera.Length, 80)..]}\nsegunda: {segunda[..Math.Min(segunda.Length, 400)]}\na mitad: {aMitad[..Math.Min(aMitad.Length, 400)]}");
            foreach ((string que, string texto) in new[] { ("primera", primera), ("segunda", segunda), ("desde la mitad del secreto", aMitad) })
                _ = CorteSinTrozoFuzzTests.Trozo(texto, [Secreto]).Should().BeNull(que);
            string juntas = Cuerpo(primera) + Cuerpo(segunda);
            _ = juntas.Count(c => c == 'x').Should().Be(Pagina - 6, "seguidas no pierden ni repiten nada");
            _ = juntas.Should().Contain(Marca).And.Contain("fin");
        }

        // Lo que hay tras el bloque de control (la primera línea) de una respuesta de ssh_exec o ssh_output.
        private static string Cuerpo(string respuesta) => respuesta[(respuesta.IndexOf('\n', StringComparison.Ordinal) + 1)..];

        // (b) La vista previa de guardarSalida de un archivo del servidor con un secreto partido por una secuencia de escape
        // justo en el corte de 513 bytes: antes, un comando que terminó con 0 quedaba en Error con -1 («Error interno») o el
        // secreto desaparecía sin marca. Termina Completado, con 0, y la vista previa lleva la marca y ningún trozo.
        [Theory]
        [InlineData(496, "aX9k\u001b[0mLm7Qa\u001b[0m")]
        [InlineData(500, "aX9k\u001b[0mLm7Qa")]
        public async Task VistaPreviaGuardarSalida_SecretoPartidoPorUnEscapeEnElCorte_CompletadoConLaMarca(int relleno, string final)
        {
            // Arrange
            string archivo = Path.Combine(_directorio, "linea.txt");
            await File.WriteAllTextAsync(archivo, new string('x', relleno) + final + "\nsegunda\n");
            string destino = await PrepararAsync(string.Empty, ["aX9kLm7Qa"]);

            // Act
            (bool isError, IReadOnlyList<(string Tipo, string Texto)> bloques) = await _cliente!.LlamarBloquesAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"cat '{archivo}'", ["esperarSegundos"] = 20, ["guardarSalida"] = true });
            string control = bloques[0].Texto;
            string vista = bloques.Count > 1 ? bloques[1].Texto : string.Empty;
            salida.WriteLine($"control: {control}\nvista previa: {Visible(vista)}");

            // Assert
            JsonNode estado = JsonNode.Parse(control)!;
            _ = isError.Should().BeFalse(control);
            _ = estado["estado"]!.GetValue<string>().Should().Be("Completado");
            _ = estado["codigoSalida"]!.GetValue<int>().Should().Be(0);
            _ = CorteSinTrozoFuzzTests.Trozo(vista, ["aX9kLm7Qa"]).Should().BeNull("ningún trozo del secreto");
            _ = vista.Should().Contain(new string('x', relleno) + Marca + " […]").And.Contain("segunda");
        }

        // (c) El archivo local de guardarLocal de un log de pm2 de 1,6 MB con dos secretos de la sesión que se solapan (uno
        // principio del otro): las lecturas del canal caen en cualquier byte, también detrás del corto. Antes quedaba
        // «[marca]-prod-2024» en el archivo; ahora una sola marca por línea.
        [Fact]
        public async Task ArchivoLocalDeGuardarLocal_SecretosSolapadosEnUnLogGrande_UnaMarcaPorLinea()
        {
            // Arrange
            const int Lineas = 60_000;
            string pm2 = Directory.CreateDirectory(Path.Combine(_directorio, "pm2", "logs")).Parent!.FullName;
            await File.WriteAllTextAsync(Path.Combine(pm2, "logs", "app-out.log"), string.Concat(Enumerable.Repeat("PASS=hunter2-prod-2024 fin\n", Lineas)));
            string destino = await PrepararAsync(string.Empty, ["hunter2", "hunter2-prod-2024"], $"PM2_HOME={pm2}");

            // Act
            (bool isError, string respuesta) = await _cliente!.LlamarAsync("ssh_logs", new JsonObject { ["destino"] = destino, ["fuente"] = "pm2", ["nombre"] = "app", ["filtro"] = "PASS", ["guardarLocal"] = true });

            // Assert
            _ = isError.Should().BeFalse(respuesta);
            int inicio = respuesta.IndexOf("archivo local: ", StringComparison.Ordinal) + "archivo local: ".Length;
            string archivo = await File.ReadAllTextAsync(respuesta[inicio..respuesta.IndexOf('\n', inicio)]);
            int conTrozo = archivo.Split('\n').Count(l => l.Length > 0 && CorteSinTrozoFuzzTests.Trozo(l, ["hunter2", "hunter2-prod-2024"]) is not null);
            salida.WriteLine($"{archivo.Length} caracteres; líneas con un trozo: {conTrozo}");
            _ = conTrozo.Should().Be(0, "ninguna línea del archivo local lleva un trozo de un secreto");
            _ = archivo.Split('\n').Count(l => l == $"PASS={Marca} fin").Should().Be(Lineas);
        }

        // (c2) La vista previa del archivo local de guardarLocal con un secreto de 151 bytes repetido 18 veces por línea, que el
        // log trae antes de que el modelo lo envíe con ssh_input: el archivo se escribe con el secreto tal cual y la vista previa
        // se compone con el secreto ya registrado. El corte en bytes de antes de taparla partía la aparición siguiente. Un
        // podman del PATH de la prueba da el log y espera a que la prueba quite una compuerta; ssh_logs va sin esperar respuesta
        // (stdio admite varias peticiones a la vez) y su respuesta se busca después en lo que escribió el binario.
        [Fact]
        public async Task VistaPreviaDeGuardarLocal_SecretoRegistradoTrasEscribirElArchivo_SinTrozo()
        {
            // Arrange
            // 151 bytes, sin trozos de 4 letras en común con los textos de la respuesta (el aviso dice «secretos»).
            string secreto = "TOK_" + string.Concat(Enumerable.Range(0, 11).Select(i => $"Bloque{i:D2}Qzxw_")) + "FIN!";
            string linea = string.Join(' ', Enumerable.Repeat(secreto, 18));
            string lineas = Path.Combine(_directorio, "lineas.txt");
            await File.WriteAllTextAsync(lineas, string.Concat(Enumerable.Repeat(linea + "\n", 12)));
            string compuerta = Path.Combine(_directorio, "compuerta");
            await File.WriteAllTextAsync(compuerta, string.Empty);
            string bin = Directory.CreateDirectory(Path.Combine(_directorio, "bin")).FullName;
            string podman = Path.Combine(bin, "podman");
            await File.WriteAllTextAsync(podman, $"#!/bin/bash\ncase \"$1\" in\n  container) echo 'running|0|2026-12-04T03:00:00Z' ;;\n  logs) cat '{lineas}'; while [ -e '{compuerta}' ]; do sleep 0.05; done ;;\nesac\nexit 0\n");
            ArchivoEjecutable.Reinstalar(podman, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string destino = await PrepararAsync(string.Empty, [secreto], $"PATH={bin}:/usr/bin:/bin", isSinRegistrar: true);
            string idLectura = await LanzarLecturaAsync(destino);
            await _cliente!.EnviarLineaSinRespuestaAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 9001,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "ssh_logs", ["arguments"] = new JsonObject { ["destino"] = destino, ["fuente"] = "podman", ["nombre"] = "app", ["lineas"] = 20, ["guardarLocal"] = true } }
            }.ToJsonString());
            string logs = Path.Combine(Bandeja, "logs");
            // Espera (con un plazo) a que el archivo local tenga el log: cada vuelta es una llamada a ssh_status.
            using (CancellationTokenSource plazo = new(Limite))
                while (!Directory.Exists(logs) || !Directory.EnumerateFiles(logs).Any(f => new FileInfo(f).Length >= 16 * 1024))
                {
                    plazo.Token.ThrowIfCancellationRequested();
                    _ = await _cliente.LlamarAsync("ssh_status", []);
                    await Task.Delay(EsperasPrueba.PausaSondeo, plazo.Token);
                }

            // Act: el secreto llega con el archivo ya escrito; después, la compuerta se quita y ssh_logs compone la vista previa.
            (bool isErrorEntrada, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = idLectura, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isErrorEntrada.Should().BeFalse(entrada);
            File.Delete(compuerta);
            using (CancellationTokenSource plazo = new(Limite))
                while (_cliente.RespuestaA(9001) is null)
                {
                    plazo.Token.ThrowIfCancellationRequested();
                    _ = await _cliente.LlamarAsync("ssh_status", []);
                    await Task.Delay(EsperasPrueba.PausaSondeo, plazo.Token);
                }

            // Assert
            string respuesta = _cliente.Salida.Split('\n').First(l => l.Contains("\"id\":9001", StringComparison.Ordinal));
            string texto = string.Join('\n', JsonNode.Parse(respuesta)!["result"]!["content"]!.AsArray().Select(b => b!["text"]!.GetValue<string>()));
            salida.WriteLine(texto);
            _ = texto.Should().Contain("[vista previa").And.Contain(Marca);
            _ = CorteSinTrozoFuzzTests.Trozo(texto, [secreto]).Should().BeNull("ningún trozo del secreto en la vista previa");
        }

        // (d) find (uno del PATH de la prueba) sale con 2 tras escribir en stderr más de 1000 bytes, con un directorio que lleva el secreto cerca del
        // principio y una secuencia de escape al final: antes, el script cortaba en el servidor los primeros bytes (tail -c 1000)
        // por mitad del secreto y el error dejaba ver su final, y la secuencia llegaba cruda.
        [Fact]
        public async Task FindQueFalla_StderrLargoConUnSecretoCercaDelPrincipio_SinTrozoNiEscapes()
        {
            // Arrange: el corte de los últimos 1000 bytes cae 5 bytes dentro del secreto.
            // Sin cuatro cifras hexadecimales en minúscula seguidas: la respuesta puede llevar rutas con un Guid y ids de petición.
            const string Secreto = "TOK_FIND_S3cr3t0_Largo_De_Sesion_MMXX_ABCDEF";
            const string Escape = "\u001b[31mrojo\u001b[0m\n";
            string a = string.Concat(Enumerable.Repeat("find: './a': Permission denied\n", 8));
            int largoB = 983 - Secreto.Length - Escape.Length;
            StringBuilder b = new();
            while (b.Length + 40 <= largoB)
                _ = b.Append('Y', 39).Append('\n');
            _ = b.Append('Y', largoB - b.Length - 1).Append('\n');
            string errores = Path.Combine(_directorio, "find_errores.txt");
            await File.WriteAllTextAsync(errores, $"{a}find: './dir_{Secreto}': Permission denied\n{b}{Escape}");
            string busqueda = Directory.CreateDirectory(Path.Combine(_directorio, "busqueda")).FullName;
            // Un find del PATH de la prueba que, con la bandera, escribe ese stderr y sale con 2; sin ella, el de verdad.
            string bin = Directory.CreateDirectory(Path.Combine(_directorio, "bin")).FullName;
            string find = Path.Combine(bin, "find");
            await File.WriteAllTextAsync(find, $"#!/bin/bash\n[ -e '{Bandera}' ] || exec /usr/bin/find \"$@\"\ncat '{errores}' >&2\nexit 2\n");
            ArchivoEjecutable.Reinstalar(find, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string destino = await PrepararAsync(string.Empty, [Secreto], $"PATH={bin}:/usr/bin:/bin");
            await File.WriteAllTextAsync(Bandera, string.Empty);

            // Act
            (bool isError, string mensaje) = await _cliente!.LlamarAsync("ssh_find", new JsonObject { ["destino"] = destino, ["patron"] = "*.conf", ["ruta"] = busqueda });

            // Assert
            salida.WriteLine(Visible(mensaje));
            _ = isError.Should().BeTrue();
            _ = mensaje.Should().Contain("find no terminó bien (código 2)");
            _ = CorteSinTrozoFuzzTests.Trozo(mensaje, [Secreto]).Should().BeNull("ningún trozo del secreto");
            _ = mensaje.Should().NotContain("\u001b", "la secuencia de escape no llega cruda");
        }

        // (e) La descripción de una escritura con ruta relativa, guardada antes de que llegue el secreto, lleva la ruta que
        // resolvió el servidor (pwd -P de un enlace) con el secreto a caballo del carácter 119: ssh_status y ssh_output de la
        // petición interna la recortan a 120 caracteres. Antes, sin taparla primero, salía su principio en claro.
        [Fact]
        public async Task RecorteDeLaDescripcion_RutaDelServidorConElSecretoEnElCorte_SinTrozo()
        {
            // Arrange: «[ssh_write_file] » (17) + <real>/ + relleno/ deja el secreto en el carácter 113.
            // Sin trozos de 4 letras en común con los textos de la respuesta ni con la ruta de la prueba, ni cuatro cifras
            // hexadecimales en minúscula seguidas, que podrían coincidir con un id de petición de ssh_status.
            const string Secreto = "Sq7w3tQzk_ABCDEFWXYZ";
            string real = Path.GetFullPath(_directorio);
            int relleno = 113 - "[ssh_write_file] ".Length - real.Length - 2;
            _ = relleno.Should().BePositive("el directorio temporal cabe delante del secreto");
            string conSecreto = Directory.CreateDirectory(Path.Combine(real, new string('r', relleno), Secreto)).FullName;
            string enlace = Path.Combine(_directorio, "enlace");
            _ = File.CreateSymbolicLink(enlace, conSecreto);
            string destino = await PrepararAsync(string.Empty, [Secreto], isSinRegistrar: true);
            (bool isErrorCwd, string cwd) = await _cliente!.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = destino, ["ruta"] = enlace });
            _ = isErrorCwd.Should().BeFalse(cwd);
            (bool isErrorEscritura, string escritura) = await _cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = destino, ["ruta"] = "f.txt", ["contenido"] = "hola\n" });
            _ = isErrorEscritura.Should().BeFalse(escritura);
            (bool _, string antes) = await _cliente.LlamarAsync("ssh_status", []);
            _ = antes.Should().Contain($"/{Secreto[..6]}…", "el recorte cae a mitad del secreto (antes de registrarlo se ve)");
            string interna = JsonNode.Parse(antes)!["peticiones"]!.AsArray().First(p => p!["comando"]!.GetValue<string>().StartsWith("[ssh_write_file]", StringComparison.Ordinal))!["id"]!.GetValue<string>();
            await RegistrarAsync(destino, Secreto);

            // Act
            (bool _, string estado) = await _cliente.LlamarAsync("ssh_status", []);
            (bool _, string deLaInterna) = await _cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = interna });

            // Assert
            salida.WriteLine($"ssh_status: {estado}\nssh_output: {deLaInterna}");
            foreach ((string que, string texto) in new[] { ("ssh_status", estado), ("ssh_output", deLaInterna) })
            {
                _ = texto.Should().Contain("[ssh_write_file] ", que);
                _ = CorteSinTrozoFuzzTests.Trozo(texto, [Secreto]).Should().BeNull($"{que}: ningún trozo del secreto");
            }
        }

        // (f) La línea con que el shell del usuario dice que falta bash lleva un control (BEL) dentro de un secreto justo en el
        // corte de 300 caracteres: al quitar el control el secreto se recomponía y el corte lo partía.
        [Fact]
        public async Task LineaDeServidorSinBash_ControlDentroDeUnSecretoEnElCorte_SinTrozo()
        {
            // Arrange
            const string Secreto = "S3cr3tPass99";
            string archivo = Path.Combine(_directorio, "leible.txt");
            await File.WriteAllTextAsync(archivo, "hola\n");
            string linea = Path.Combine(_directorio, "sin_bash.txt");
            await File.WriteAllTextAsync(linea, $"ash: bash: not found - {new string('x', 271)}S3cr3t\u0007Pass99\n");
            string destino = await PrepararAsync($"cat '{linea}' >&2\nexit 127", [Secreto]);
            await File.WriteAllTextAsync(Bandera, string.Empty);

            // Act
            (bool isError, string mensaje) = await _cliente!.LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivo });

            // Assert
            salida.WriteLine(Visible(mensaje));
            _ = isError.Should().BeTrue();
            _ = mensaje.Should().Contain("no tiene bash");
            _ = CorteSinTrozoFuzzTests.Trozo(mensaje, [Secreto]).Should().BeNull("ningún trozo del secreto");
        }
    }
}
