using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // Por el binario, de punta a punta, en la respuesta y en el log: un login que escribe secretos de ssh_input partidos por un
    // separador de Unicode y sale. Lo último que escribió el login se cita sin los separadores (RespuestaSinBash.Limpiar), y al
    // quitarlos el secreto se recompone: native_ssh no puede dejar ninguna forma suya.
    // - S1, partido por un U+2028 justo en el corte a 300: sin volver a tapar tras quitar, el corte se quedaba con su principio;
    // - S2, que lleva su propio U+2028, partido por un U+2029: quitados los dos, quedaba S2 sin su U+2028;
    // - S2 entero, de control.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class SecretoPartidoEnErroresBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string S1 = "Zq8mK3vR7tLp";
        private const string S2 = "Qx7v\"Wz\u2028n-k9";
        private const string Marca = "[native_ssh: secreto oculto]";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_partidobinario_{Guid.NewGuid():N}")).FullName;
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
        public async Task LoginQueEscribeSecretosPartidos_NingunaFormaSaleEnClaro_EnLaRespuestaYEnElLog()
        {
            // Arrange: los dos secretos, por ssh_input con secreto=true; el shell los deja partidos en archivos de su home (el
            // servidor los conoce: se teclearon en su shell). Después, el login escribe las tres líneas y sale.
            _sshd = new SshdPropio(string.Empty);
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Path.Combine(_directorio, "bandeja")
            });
            string destino = _sshd.Sshd.Destino.Clave;
            await RegistrarAsync(destino, S1, "printf 'clave: '; read -r -s V; printf %s \"${V:0:6}\" > \"$HOME/a1\"; printf %s \"${V:6}\" > \"$HOME/a2\"; echo ok");
            await RegistrarAsync(destino, S2, "printf 'clave: '; read -r -s V; printf %s \"${V:0:4}\" > \"$HOME/b1\"; printf %s \"${V:4}\" > \"$HOME/b2\"; printf %s \"$V\" > \"$HOME/b3\"; echo ok");
            await File.WriteAllTextAsync(Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile"),
                "printf '" + new string('a', 290) + "%s\\342\\200\\250%s cola\\n' \"$(cat \"$HOME/a1\")\" \"$(cat \"$HOME/a2\")\"\n"
                + "printf 'q3 %s\\342\\200\\251%s fin\\n' \"$(cat \"$HOME/b1\")\" \"$(cat \"$HOME/b2\")\"\n"
                + "printf 'control2 %s fin\\n' \"$(cat \"$HOME/b3\")\"\n"
                + "exit 3\n");

            // Act
            _ = await _cliente.LlamarAsync("ssh_reset_shell", new JsonObject { ["destino"] = destino });
            (bool _, string exec) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo hola" });
            (bool _, string escritura) = await _cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = destino, ["ruta"] = Path.Combine(_directorio, "n.txt"), ["contenido"] = "x\n" });
            string log = await _cliente.TerminarAsync();

            // Assert
            salida.WriteLine($"ssh_exec: {exec}\nssh_write_file: {escritura}");
            string sinTraza = string.Join('\n', log.Split('\n').Where(static l => !l.Contains("[DEBUG-INTERNAL]", StringComparison.Ordinal)));
            using (new AssertionScope())
            {
                foreach (string texto in new[] { exec, escritura, sinTraza })
                {
                    for (int i = 0; i + 4 <= S1.Length; i++)
                        _ = texto.Should().NotContain(S1.Substring(i, 4), $"el trozo {i} de S1");
                    _ = texto.Should().NotContain("Qx7v").And.NotContain("n-k9").And.NotContain("Wzn");
                }

                _ = exec.Should().Contain(Marca);
                _ = escritura.Should().Contain(Marca);
            }
        }

        // Un comando que pide el secreto y lo lee: se espera a que lo pida (que ya esté leyendo) y se manda con secreto=true.
        private async Task RegistrarAsync(string destino, string secreto, string comando)
        {
            (bool _, string lanzada) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = comando, ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lanzada.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "clave:");

            (bool isError, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isError.Should().BeFalse(entrada);
        }
    }
}
