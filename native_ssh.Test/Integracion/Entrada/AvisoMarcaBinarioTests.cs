using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Por el binario, con el SDK delante: toda respuesta que lleva la marca de un secreto tapado lleva el aviso, una vez, venga
    // la marca de donde venga: tapada ahora o antes, o la que escribe el servidor tal cual; y el rechazo de ssh_write_file y
    // ssh_replace_file_content, que la cita porque el modelo la escribió. Los textos propios de native_ssh que solo la nombran no
    // lo llevan: el tema 'secretos' de ssh_guide (no tapa nada) y el aviso de ssh_input con secreto=true, que la describe sin
    // escribirla (antes cada ssh_input con secreto decía que su respuesta llevaba un secreto tapado, también sin ninguno). En
    // las respuestas de dos bloques (ssh_exec, ssh_input) va en el aviso del control; sin la marca, no hay aviso.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class AvisoMarcaBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Secreto = "Av1soMarca-Kq8Wd3Ln";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_avisomarca_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_cliente is not null)
                await _cliente.DisposeAsync();
            _sshd?.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        private async Task<(ClienteMcpBinario Cliente, string Destino)> IniciarAsync()
        {
            _sshd = new SshdPropio(string.Empty);
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            };
            _cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            return (_cliente, _sshd.Sshd.Destino.Clave);
        }

        private static string Todo(IReadOnlyList<(string Tipo, string Texto)> bloques) => string.Join('\n', bloques.Select(b => b.Texto));

        private static string AvisoDelControl(IReadOnlyList<(string Tipo, string Texto)> bloques) => JsonNode.Parse(bloques[0].Texto)!["aviso"]?.GetValue<string>() ?? string.Empty;

        // Una respuesta de dos bloques: sigue con dos, y el aviso va una vez, en el aviso del control.
        private static void AvisoEnElControl(IReadOnlyList<(string Tipo, string Texto)> bloques, string que)
        {
            _ = bloques.Should().HaveCount(2, que);
            _ = Veces(AvisoDelControl(bloques), AvisoMarca).Should().Be(1, que);
            _ = Veces(Todo(bloques), AvisoMarca).Should().Be(1, que);
        }

        // Lanza 'comando' (escribe «pidiendo» y después lee) y espera, por su salida, a que ya esté leyendo: antes, la entrada se
        // rechaza (la orden aún no ha llegado al shell).
        private static async Task<string> LanzarLecturaAsync(ClienteMcpBinario cliente, string destino, string comando)
        {
            (bool _, string lectura) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = comando, ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "pidiendo");
            return id;
        }

        [Fact]
        public async Task SshGuideSecretos_NombraLaMarca_SinElAviso()
        {
            // Arrange
            (ClienteMcpBinario cliente, string _) = await IniciarAsync();

            // Act
            (bool isError, IReadOnlyList<(string Tipo, string Texto)> bloques) = await cliente.LlamarBloquesAsync("ssh_guide", new JsonObject { ["tema"] = "secretos" });
            (bool isErrorLista, IReadOnlyList<(string Tipo, string Texto)> lista) = await cliente.LlamarBloquesAsync("ssh_guide", []);

            // Assert
            _ = isError.Should().BeFalse();
            _ = bloques[0].Texto.Should().Contain(Marca, "el tema dice cómo sale un secreto tapado");
            _ = bloques.Should().ContainSingle("es el tema, sin el aviso: no tapa nada");
            _ = Todo(bloques).Should().NotContain(AvisoMarca);
            _ = isErrorLista.Should().BeFalse();
            _ = Todo(lista).Should().NotContain(Marca, "la lista de temas no la nombra").And.NotContain(AvisoMarca);
        }

        [Fact]
        public async Task SshInputConSecreto_SinLaMarcaEnLaSalida_SinElAviso()
        {
            // Arrange
            (ClienteMcpBinario cliente, string destino) = await IniciarAsync();
            string id = await LanzarLecturaAsync(cliente, destino, "echo pidiendo; read -r PW; echo leida");

            // Act
            (bool isError, IReadOnlyList<(string Tipo, string Texto)> bloques) = await cliente.LlamarBloquesAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = Secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            salida.WriteLine(Todo(bloques));

            // Assert
            _ = isError.Should().BeFalse(Todo(bloques));
            _ = AvisoDelControl(bloques).Should().StartWith("Entrada enviada como secreto");
            _ = bloques.Should().HaveCount(2);
            _ = Todo(bloques).Should().NotContain(Marca, "el programa no escribió el secreto").And.NotContain(AvisoMarca);
        }

        [Fact]
        public async Task SshInputConSecreto_ElProgramaLoEscribe_LlevaElAvisoEnElControl()
        {
            // Arrange
            (ClienteMcpBinario cliente, string destino) = await IniciarAsync();
            string id = await LanzarLecturaAsync(cliente, destino, "echo pidiendo; read -r PW; echo \"leida: $PW\"");

            // Act
            (bool isError, IReadOnlyList<(string Tipo, string Texto)> bloques) = await cliente.LlamarBloquesAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = Secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            salida.WriteLine(Todo(bloques));

            // Assert
            _ = isError.Should().BeFalse(Todo(bloques));
            _ = bloques[1].Texto.Should().Contain($"leida: {Marca}");
            AvisoEnElControl(bloques, "ssh_input con secreto=true y el secreto en la salida");
        }

        [Fact]
        public async Task EscrituraConLaMarca_ElRechazoLlevaElAvisoUnaVez()
        {
            // Arrange
            (ClienteMcpBinario cliente, string destino) = await IniciarAsync();
            string ruta = Path.Combine(_directorio, "w.txt");
            await File.WriteAllTextAsync(ruta, "clave=valor\n");

            // Act
            (bool isErrorEscritura, string escritura) = await cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = destino, ["ruta"] = ruta, ["contenido"] = $"clave={Marca}\n", ["overwrite"] = true });
            (bool isErrorReemplazo, string reemplazo) = await cliente.LlamarAsync("ssh_replace_file_content", new JsonObject { ["destino"] = destino, ["ruta"] = ruta, ["targetContent"] = "valor", ["replacementContent"] = Marca });
            salida.WriteLine($"escritura: {escritura}\nreemplazo: {reemplazo}");

            // Assert
            foreach ((bool isError, string texto, string que) in new[] { (isErrorEscritura, escritura, "ssh_write_file"), (isErrorReemplazo, reemplazo, "ssh_replace_file_content") })
            {
                _ = isError.Should().BeTrue(que);
                // El SDK pone delante «An error occurred invoking '<herramienta>': ».
                _ = texto.Should().Contain("No se ha escrito nada", que);
                _ = Veces(texto, AvisoMarca).Should().Be(1, que);
            }

            _ = (await File.ReadAllTextAsync(ruta)).Should().Be("clave=valor\n");
        }

        // La marca que escribe el servidor tal cual (sin secreto de por medio) también lleva el aviso: se mira la respuesta, no
        // de dónde salió. Y sin la marca, no hay aviso.
        [Fact]
        public async Task SshExec_ConLaMarcaEscritaPorElServidor_LlevaElAvisoEnElControl_YSinElla_No()
        {
            // Arrange
            (ClienteMcpBinario cliente, string destino) = await IniciarAsync();

            // Act
            (bool isError, IReadOnlyList<(string Tipo, string Texto)> conMarca) = await cliente.LlamarBloquesAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"printf '%s\\n' '{Marca}'", ["esperarSegundos"] = 10 });
            (bool isErrorSin, IReadOnlyList<(string Tipo, string Texto)> sinMarca) = await cliente.LlamarBloquesAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo sin nada", ["esperarSegundos"] = 10 });
            salida.WriteLine($"{Todo(conMarca)}\n{Todo(sinMarca)}");

            // Assert
            _ = isError.Should().BeFalse();
            _ = conMarca[1].Texto.Should().Be($"{Marca}\n");
            AvisoEnElControl(conMarca, "ssh_exec con la marca en la salida");
            _ = isErrorSin.Should().BeFalse();
            _ = sinMarca.Should().HaveCount(2);
            _ = Todo(sinMarca).Should().NotContain(AvisoMarca);
        }

        // Un secreto con la forma del JSON del control (su principio, '{"id":"') deja tapado sin poder leerse el control de toda
        // respuesta de dos bloques de la sesión: el aviso va aparte, una vez. Por el binario (también con NATIVE_SSH_BINARIO
        // apuntando al publicado con AOT: el control se lee con el JsonTypeInfo generado).
        [Fact]
        public async Task SecretoConLaFormaDelControl_ElAvisoVaAparteUnaVez()
        {
            // Arrange
            (ClienteMcpBinario cliente, string destino) = await IniciarAsync();
            string id = await LanzarLecturaAsync(cliente, destino, "echo pidiendo; read -r PW; echo leida");
            (bool isErrorEntrada, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = "{\"id\":\"", ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isErrorEntrada.Should().BeFalse(entrada);

            // Act
            (bool isError, IReadOnlyList<(string Tipo, string Texto)> bloques) = await cliente.LlamarBloquesAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo hecho", ["esperarSegundos"] = 10 });
            salida.WriteLine(Todo(bloques));

            // Assert
            _ = isError.Should().BeFalse();
            _ = bloques.Should().HaveCount(3);
            _ = bloques[0].Texto.Should().StartWith(Marca);
            _ = bloques[1].Texto.Should().Be("hecho\n");
            _ = bloques[2].Texto.Should().Be($"[{AvisoMarca}]");
            _ = Veces(Todo(bloques), AvisoMarca).Should().Be(1);
        }
    }
}
