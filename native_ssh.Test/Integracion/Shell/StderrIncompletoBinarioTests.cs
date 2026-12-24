using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // Por el binario (también el publicado con AOT, con NATIVE_SSH_BINARIO), de punta a punta: una bajada cuyo stderr pasa de
    // los 16 KiB que guarda el canal con flujo, con un secreto de ssh_input partido justo en el corte (el perfil, el BASH_ENV
    // que lee el 'bash -c' de los canales exec, escribe relleno y después el secreto). El error no deja ver ningún trozo del
    // secreto y termina lo citado en « […]»: lo que tiró el tope se llevó la línea de fin de stderr.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class StderrIncompletoBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Secreto = "Gw3Tn8Ry5Uk1Hs6Mq9";
        private const string Delante = "Error del perfil: ";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_stderrbinario_{Guid.NewGuid():N}")).FullName;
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

        // Un trozo del secreto de 4 bytes o más en 'texto'.
        private static string? Trozo(string texto)
        {
            for (int i = 0; i + 4 <= Secreto.Length; i++)
                if (texto.Contains(Secreto.Substring(i, 4), StringComparison.Ordinal))
                    return Secreto.Substring(i, 4);
            return null;
        }

        [Theory]
        [InlineData(6)]
        [InlineData(17)]
        public async Task Bajada_StderrDeMasDe16KiBConElSecretoEnElCorte_ElErrorNoDejaVerSuPrincipio(int bytesDelSecreto)
        {
            // Arrange: relleno en líneas de 100 bytes y después 'Error del perfil: ' + el secreto, que queda partido en el byte
            // 16384 tras 'bytesDelSecreto' bytes.
            int relleno = (16 * 1024) - Delante.Length - bytesDelSecreto;
            StringBuilder texto = new(relleno);
            while (texto.Length + 100 <= relleno)
                _ = texto.Append('X', 99).Append('\n');
            _ = texto.Append('X', relleno - texto.Length - 1).Append('\n');
            string archivoRelleno = Path.Combine(_directorio, "relleno.txt");
            await File.WriteAllTextAsync(archivoRelleno, texto.ToString());
            string perfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(perfil, $"cat '{archivoRelleno}' >&2\nprintf '%s%s\\n' '{Delante}' '{Secreto}' >&2\n");
            _sshd = new SshdPropio($"SetEnv BASH_ENV={perfil}");
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Path.Combine(_directorio, "bandeja")
            };
            _cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            string destino = _sshd.Sshd.Destino.Clave;
            (bool _, string lectura) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -r PW; echo leida", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");
            (bool isErrorEntrada, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = Secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isErrorEntrada.Should().BeFalse(entrada);

            // Act
            (bool isError, string mensaje) = await _cliente.LlamarAsync("ssh_download_file", new JsonObject { ["destino"] = destino, ["ruta"] = Path.Combine(_directorio, "no_existe.bin"), ["nombreLocal"] = "no_existe.bin", ["esperarSegundos"] = 60 });

            // Assert
            salida.WriteLine($"{mensaje.Length} caracteres; el final: «{mensaje[Math.Max(0, mensaje.Length - 300)..]}»");
            _ = isError.Should().BeTrue();
            _ = Trozo(mensaje).Should().BeNull("ningún trozo del secreto");
            _ = mensaje.Should().Contain($"{Delante}[…]", "lo que tiró el tope no lo avisa nada más");
        }
    }
}
