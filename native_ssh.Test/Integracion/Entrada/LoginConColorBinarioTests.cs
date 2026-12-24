using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Test.Buffers;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Un perfil que imprime un secreto de la sesión (uno que se dio antes por ssh_input) con un color en medio, y se cierra
    // durante la inicialización del shell nuevo: el aviso de ssh_exec cita lo último que escribió el login, limpio de lo que
    // escribe el terminal. La limpieza quita la secuencia de escape entera, no solo su ESC, y el secreto se recompone y se tapa:
    // quitando solo el ESC quedaba «[31m» en medio y sus dos trozos salían en claro en la respuesta. Por el binario y por stdio.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class LoginConColorBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd.Dispose();
            return Task.CompletedTask;
        }

        [Fact]
        public async Task PerfilQueImprimeElSecretoConUnColorEnMedio_ElAvisoNoLlevaSusTrozos()
        {
            // Arrange
            // La parte al azar, con letras mayúsculas que no son cifras hexadecimales: la respuesta lleva el id de la petición (32
            // hexadecimales en minúscula) y, con cifras, un trozo suyo de 4 coincidía a veces con uno del secreto (un rojo falso).
            string secreto = $"QZCOLOR{string.Concat(Enumerable.Range(0, 8).Select(_ => "GHJKLMNPRSTUVWXY"[Random.Shared.Next(16)]))}SECRETOK";
            string principio = secreto[..9];
            string resto = secreto[9..];
            string destino = _sshd.Sshd.Destino.Clave;
            string perfil = Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile");
            string cola = Path.Combine(_sshd.Sshd.HomePruebas, ".nscola");
            string previo = File.Exists(perfil) ? await File.ReadAllTextAsync(perfil) : "[ -f ~/.profile ] && . ~/.profile\n";
            await File.WriteAllTextAsync(perfil, previo + "[ -f ~/.nscola ] && { s=$(cat ~/.nscola); printf 'perfil %s\\033[31m%s\\033[0m fin\\n' \"${s:0:9}\" \"${s:9}\"; exit 1; }\n");
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_NIVEL_LOG"] = "Trace"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs x; printf '%s' \"$x\" > ~/.nscola; printf 'bytes=%s\\n' \"$(printf %s \"$x\" | wc -c)\"; unset x", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo", TimeSpan.FromSeconds(60));
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Act: el shell nuevo imprime el secreto con un color en medio y se cierra al iniciarse.
            (bool _, string reset) = await cliente.LlamarAsync("ssh_reset_shell", new JsonObject { ["destino"] = destino });
            (bool _, string fallido) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo no-llega", ["esperarSegundos"] = 30 });
            File.Delete(cola);
            string log = SinTrazaInterna(await cliente.TerminarAsync());
            salida.WriteLine($"fallido: {fallido}");
            JsonNode? respuesta = JsonNode.Parse(fallido.Split('\n')[0]);
            string aviso = respuesta?["aviso"]?.GetValue<string>() ?? string.Empty;

            // Assert
            using (new AssertionScope())
            {
                _ = isError.Should().BeFalse(entrada);
                _ = entrada.Should().Contain($"bytes={secreto.Length}", "precondición: el comando recibió el secreto entero");
                _ = reset.Should().NotBeNullOrEmpty();
                _ = respuesta?["estado"]?.GetValue<string>().Should().Be("Error", fallido);
                _ = aviso.Should().Contain("lo último que escribió: «perfil " + TapadoSecretos.Marca + " fin»", "precondición: se cita lo que escribió el login, con el secreto recompuesto y tapado");
                _ = CorteSinTrozoFuzzTests.Trozo(fallido, [secreto]).Should().BeNull("ningún trozo del secreto en la respuesta");
                _ = fallido.Should().NotContain(principio).And.NotContain(resto);
                _ = log.Should().NotContain(principio).And.NotContain(resto);
            }
        }

        // El log del binario sin la traza interna de depuración (solo en Debug, con DEBUG_INTERNAL_LOG; en el AOT no existe), que
        // cita a propósito los textos en crudo para depurar: lo que se mira es el log de producción.
        private static string SinTrazaInterna(string log) =>
            string.Join('\n', log.Split('\n').Where(l => !l.StartsWith(NativeSsh.Comun.DepuracionInterna.Prefijo, StringComparison.Ordinal)));
    }
}
