using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Un nombre de archivo del servidor (y la salida de un comando) que lleva un secreto de la sesión (uno que se dio antes por ssh_input) partido por una
    // secuencia de escape (un color) o por un ESC suelto: ssh_list_dir lo cita escapado, y el tapado de antes de escapar lo ve a
    // través del control y de la secuencia. Antes salían sus trozos con «\u001B[31m» a la vista entre ellos, en la respuesta y en
    // el log. Por el binario y por stdio.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class NombreConSecuenciaBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd.Dispose();
            return Task.CompletedTask;
        }

        [Theory]
        [InlineData("\u001b[31m")]
        [InlineData("\u001b")]
        public async Task ListadoConUnNombreQueLlevaElSecretoPartido_NoSaleEnLaRespuestaNiEnElLog(string partidor)
        {
            // Arrange
            string secreto = $"QZLISTA{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string principio = secreto[..9];
            string resto = secreto[9..];
            string destino = _sshd.Sshd.Destino.Clave;
            string directorio = Path.Combine(_sshd.Sshd.HomePruebas, "listado_" + Guid.NewGuid().ToString("N")[..8]);
            _ = Directory.CreateDirectory(directorio);
            await File.WriteAllTextAsync(Path.Combine(directorio, principio + partidor + resto + ".txt"), "x\n");
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_NIVEL_LOG"] = "Trace"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs x; printf 'bytes=%s\\n' \"$(printf %s \"$x\" | wc -c)\"; unset x", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo", TimeSpan.FromSeconds(60));
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Act
            (bool isErrorListado, string listado) = await cliente.LlamarAsync("ssh_list_dir", new JsonObject { ["destino"] = destino, ["ruta"] = directorio, ["incluirArchivos"] = true });
            string log = SinTrazaInterna(await cliente.TerminarAsync());
            salida.WriteLine($"listado: {listado}");

            // Assert
            using (new AssertionScope())
            {
                _ = isError.Should().BeFalse(entrada);
                _ = entrada.Should().Contain($"bytes={secreto.Length}", "precondición: el comando recibió el secreto entero");
                _ = isErrorListado.Should().BeFalse(listado);
                _ = listado.Should().Contain(TapadoSecretos.Marca + ".txt", "el nombre lleva el secreto, tapado");
                _ = listado.Should().NotContain(principio).And.NotContain(resto);
                _ = log.Should().NotContain(principio).And.NotContain(resto);
            }
        }

        // ssh_stat de un enlace cuyo destino lleva el secreto partido por una secuencia o por un ESC suelto: el JSON de la respuesta
        // escapa el control («\u001B»), y la frontera ya no reconocía el secreto; se tapa antes, viéndolo a través.
        [Theory]
        [InlineData("\u001b[31m")]
        [InlineData("\u001b")]
        public async Task EnlaceConElSecretoPartidoEnSuDestino_SshStatLoTapa(string partidor)
        {
            // Arrange
            string secreto = $"QZENLACE{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string principio = secreto[..9];
            string resto = secreto[9..];
            string destino = _sshd.Sshd.Destino.Clave;
            string enlace = Path.Combine(_sshd.Sshd.HomePruebas, "enlace_" + Guid.NewGuid().ToString("N")[..8]);
            _ = File.CreateSymbolicLink(enlace, "/srv/" + principio + partidor + resto);
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs x; printf 'bytes=%s\\n' \"$(printf %s \"$x\" | wc -c)\"; unset x", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo", TimeSpan.FromSeconds(60));
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Act
            (bool isErrorStat, string stat) = await cliente.LlamarAsync("ssh_stat", new JsonObject { ["destino"] = destino, ["ruta"] = enlace });
            salida.WriteLine($"stat: {stat}");

            // Assert
            using (new AssertionScope())
            {
                _ = isError.Should().BeFalse(entrada);
                _ = entrada.Should().Contain($"bytes={secreto.Length}", "precondición: el comando recibió el secreto entero");
                _ = isErrorStat.Should().BeFalse(stat);
                _ = stat.Should().Contain("/srv/" + TapadoSecretos.Marca, "el destino lleva el secreto, tapado");
                _ = stat.Should().NotContain(principio).And.NotContain(resto);
            }
        }

        // La salida de un comando que imprime el secreto con un ESC suelto en medio: la limpieza de la salida toma el ESC y la
        // letra de detrás por una secuencia de dos bytes y se come esa letra; la página busca también sin los ESC sueltos
        // (TapadoSecretos.TramosConLimpieza), y sale la marca. Antes salían sus dos trozos, sin la letra.
        [Fact]
        public async Task SalidaConElSecretoPartidoPorUnEscSuelto_LaPaginaLoTapa()
        {
            // Arrange
            string secreto = $"QZSALIDA{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string destino = _sshd.Sshd.Destino.Clave;
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs x; printf '%s' \"$x\" > ~/.nsesc; unset x; echo guardado", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo", TimeSpan.FromSeconds(60));
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Act
            (bool _, string salidaComando) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "s=$(cat ~/.nsesc); rm -f ~/.nsesc; printf 'antes %s\\033%s despues\\n' \"${s:0:10}\" \"${s:10}\"", ["esperarSegundos"] = 30 });
            salida.WriteLine($"salida: {salidaComando}");

            // Assert
            using (new AssertionScope())
            {
                _ = isError.Should().BeFalse(entrada);
                _ = entrada.Should().Contain("guardado", "precondición: el comando guardó el secreto");
                _ = salidaComando.Should().Contain("antes " + TapadoSecretos.Marca, "el secreto, recompuesto sin el ESC, sale como la marca");
                _ = salidaComando.Should().NotContain(secreto[..10]).And.NotContain(secreto[11..]);
            }
        }

        // El log del binario sin la traza interna de depuración (solo en Debug, con DEBUG_INTERNAL_LOG; en el AOT no existe), que
        // cita a propósito los textos en crudo para depurar: lo que se mira es el log de producción.
        private static string SinTrazaInterna(string log) =>
            string.Join('\n', log.Split('\n').Where(l => !l.StartsWith(NativeSsh.Comun.DepuracionInterna.Prefijo, StringComparison.Ordinal)));
    }
}
