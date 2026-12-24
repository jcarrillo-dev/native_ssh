using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // Por el binario: el script de preparación de una subida lista los temporales que encuentra en el directorio de temporales del
    // servidor ('P <bytes> <nombre>'), y ssh_status los da en temporalesSubida. El nombre es texto del servidor: con un escape del
    // terminal, un control C1, un retorno de carro, un separador de línea o una marca bidireccional, no llega crudo a lo que lee el
    // modelo. El nombre lo crea un comando del modelo en el directorio (en el sshd confinado, /var/tmp es suyo).
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class TemporalesSubidaTextoServidorBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_tempsubida_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;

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

        [Fact]
        public async Task TemporalConControlesEnElNombre_SshStatusNoLoDaCrudo()
        {
            // Arrange: la bandeja con el archivo que se sube, y en el servidor un temporal con el nombre hostil.
            string bandeja = Path.Combine(_directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directorio in (string[])[bandeja, Path.Combine(bandeja, "send"), Path.Combine(bandeja, "recv")])
                File.SetUnixFileMode(Directory.CreateDirectory(directorio).FullName, SoloDueno);
            await File.WriteAllTextAsync(Path.Combine(bandeja, "send", "sub.txt"), "contenido\n");
            _sshd = new SshdPropio(string.Empty);
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = bandeja
            });
            string destino = _sshd.Sshd.Destino.Clave;
            (bool isErrorExec, string exec) = await _cliente.LlamarAsync("ssh_exec", new JsonObject
            {
                ["destino"] = destino,
                ["comando"] = "u=$(id -un); d=/var/tmp/native_ssh-$u/subidas; mkdir -p \"$d\" && chmod 700 /var/tmp/native_ssh-$u \"$d\" && printf x > \"$d/$(printf 'viejo\\033[33m\\302\\233\\r\\342\\200\\250\\342\\200\\256.parcial')\" && echo creado"
            });
            _ = isErrorExec.Should().BeFalse(exec);
            _ = exec.Should().Contain("creado");

            // Act: una subida cualquiera (su preparación lista el temporal) y ssh_status.
            (bool isErrorSubida, string subida) = await _cliente.LlamarAsync("ssh_upload_file", new JsonObject { ["destino"] = destino, ["nombreLocal"] = "sub.txt", ["ruta"] = Path.Combine(_sshd.Sshd.HomePruebas, "subido.txt") });
            (bool _, string estado) = await _cliente.LlamarAsync("ssh_status", []);

            // Assert: lo que lee el modelo (el texto de los bloques).
            salida.WriteLine($"ssh_upload_file (error={isErrorSubida}): {subida}\nssh_status: {estado}");
            using (new AssertionScope())
            {
                _ = isErrorSubida.Should().BeFalse(subida);
                _ = estado.Should().Contain("viejo", "ssh_status lista el temporal");
                // Los controles (Cc) y los separadores, como el demás texto del servidor (EscaparTextoServidor); una marca
                // bidireccional (Cf) no es ninguno de ellos.
                _ = estado.Should().NotContainAny(["\u001b", "\u009b", "\r", "\u2028"], "el nombre del temporal llega escapado");
            }
        }

        // Una subida a una ruta con un secreto de la sesión (dado antes por ssh_input) partido por una secuencia de escape o por un
        // ESC suelto: ssh_status cita su destino (Peticion.CitarEnJson) tapado viéndolo a través antes de que el JSON lo escape.
        // Antes salían sus dos trozos con «\u001B» entre ellos.
        [Theory]
        [InlineData("\u001b[31m")]
        [InlineData("\u001b")]
        public async Task SubidaAUnaRutaConElSecretoPartido_SshStatusLoTapa(string partidor)
        {
            // Arrange
            string secreto = $"QZRUTA{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string principio = secreto[..9];
            string resto = secreto[9..];
            string bandeja = Path.Combine(_directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directorio in (string[])[bandeja, Path.Combine(bandeja, "send"), Path.Combine(bandeja, "recv")])
                File.SetUnixFileMode(Directory.CreateDirectory(directorio).FullName, SoloDueno);
            await File.WriteAllTextAsync(Path.Combine(bandeja, "send", "sub.txt"), "contenido\n");
            _sshd = new SshdPropio(string.Empty);
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = bandeja
            });
            string destino = _sshd.Sshd.Destino.Clave;
            (bool _, string lectura) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs x; printf 'bytes=%s\\n' \"$(printf %s \"$x\" | wc -c)\"; unset x", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo", TimeSpan.FromSeconds(60));
            (bool isErrorEntrada, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Act
            string ruta = Path.Combine(_sshd.Sshd.HomePruebas, principio + partidor + resto + ".txt");
            (bool isErrorSubida, string subida) = await _cliente.LlamarAsync("ssh_upload_file", new JsonObject { ["destino"] = destino, ["nombreLocal"] = "sub.txt", ["ruta"] = ruta });
            (bool _, string estado) = await _cliente.LlamarAsync("ssh_status", []);
            salida.WriteLine($"ssh_upload_file (error={isErrorSubida}): {subida}\nssh_status: {estado}");

            // Assert
            using (new AssertionScope())
            {
                _ = isErrorEntrada.Should().BeFalse(entrada);
                _ = entrada.Should().Contain($"bytes={secreto.Length}", "precondición: el comando recibió el secreto entero");
                _ = isErrorSubida.Should().BeFalse(subida);
                _ = estado.Should().Contain(NativeSsh.Buffers.TapadoSecretos.Marca + ".txt", "ssh_status lista la transferencia, con el secreto tapado");
                _ = estado.Should().NotContain(principio).And.NotContain(resto);
                _ = subida.Should().NotContain(principio).And.NotContain(resto);
            }
        }

        // Un temporal con un secreto de la sesión (dado antes por ssh_input) partido en su nombre por una secuencia de escape o por
        // un ESC suelto: ssh_status lo tapa viéndolo a través antes de que el JSON lo escape. Antes salían sus dos trozos con
        // «\u001B» entre ellos.
        [Theory]
        [InlineData("\\033[31m")]
        [InlineData("\\033")]
        public async Task TemporalConElSecretoPartidoEnElNombre_SshStatusLoTapa(string partidor)
        {
            // Arrange
            string secreto = $"QZTEMP{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string principio = secreto[..9];
            string resto = secreto[9..];
            string bandeja = Path.Combine(_directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directorio in (string[])[bandeja, Path.Combine(bandeja, "send"), Path.Combine(bandeja, "recv")])
                File.SetUnixFileMode(Directory.CreateDirectory(directorio).FullName, SoloDueno);
            await File.WriteAllTextAsync(Path.Combine(bandeja, "send", "sub.txt"), "contenido\n");
            _sshd = new SshdPropio(string.Empty);
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = bandeja
            });
            string destino = _sshd.Sshd.Destino.Clave;
            (bool isErrorExec, string exec) = await _cliente.LlamarAsync("ssh_exec", new JsonObject
            {
                ["destino"] = destino,
                ["comando"] = $"u=$(id -un); d=/var/tmp/native_ssh-$u/subidas; mkdir -p \"$d\" && chmod 700 /var/tmp/native_ssh-$u \"$d\" && printf x > \"$d/$(printf '{principio}{partidor}{resto}.parcial')\" && echo creado"
            });
            _ = isErrorExec.Should().BeFalse(exec);
            _ = exec.Should().Contain("creado");
            (bool _, string lectura) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs x; printf 'bytes=%s\\n' \"$(printf %s \"$x\" | wc -c)\"; unset x", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo", TimeSpan.FromSeconds(60));
            (bool isErrorEntrada, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Act: una subida cualquiera (su preparación lista el temporal) y ssh_status.
            (bool isErrorSubida, string subida) = await _cliente.LlamarAsync("ssh_upload_file", new JsonObject { ["destino"] = destino, ["nombreLocal"] = "sub.txt", ["ruta"] = Path.Combine(_sshd.Sshd.HomePruebas, "subido.txt") });
            (bool _, string estado) = await _cliente.LlamarAsync("ssh_status", []);
            salida.WriteLine($"ssh_upload_file (error={isErrorSubida}): {subida}\nssh_status: {estado}");

            // Assert
            using (new AssertionScope())
            {
                _ = isErrorEntrada.Should().BeFalse(entrada);
                _ = entrada.Should().Contain($"bytes={secreto.Length}", "precondición: el comando recibió el secreto entero");
                _ = isErrorSubida.Should().BeFalse(subida);
                _ = estado.Should().Contain(NativeSsh.Buffers.TapadoSecretos.Marca + ".parcial", "ssh_status lista el temporal, con el secreto tapado");
                _ = estado.Should().NotContain(principio).And.NotContain(resto);
            }
        }
    }
}
