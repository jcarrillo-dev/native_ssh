using System.Diagnostics.CodeAnalysis;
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
    // Por el binario, de punta a punta: un programa escribe un secreto de ssh_input partido por un código de color, y una
    // página que empezaría dentro de él no da su final.
    // - Sin elegir ningún desdeByte: el programa escribe la mitad y un código de color, pide entrada (read) y escribe la otra
    //   mitad. ssh_exec retiene lo que puede ser el principio del secreto; la respuesta de ssh_input empieza en lo que esa no
    //   dio (no en el envío), así que el secreto queda entero en ella y sale como la marca.
    // - Con desdeByte justo detrás del código de color de grep --color: la página mira hacia atrás lo bastante para ver su
    //   principio.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class PaginaDesdeDentroDeUnSecretoBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string S1 = "Zq8mK3vR7tLp";
        private const string Marca = "[native_ssh: secreto oculto]";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_paginadentro_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;
        private string _destino = string.Empty;

        public async Task InitializeAsync()
        {
            _sshd = new SshdPropio(string.Empty);
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Path.Combine(_directorio, "bandeja")
            });
            _destino = _sshd.Sshd.Destino.Clave;

            // El secreto, por ssh_input con secreto=true; el shell deja sus dos mitades en archivos de su home.
            (bool _, string lanzada) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _destino, ["comando"] = "printf 'clave: '; read -r -s V; printf %s \"${V:0:6}\" > \"$HOME/a1\"; printf %s \"${V:6}\" > \"$HOME/a2\"; echo ok", ["esperarSegundos"] = 0 });
            string id = Control(lanzada)["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "clave:");

            (bool isError, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = S1, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isError.Should().BeFalse(entrada);
        }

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

        private static JsonNode Control(string respuesta) => JsonNode.Parse(respuesta.Split('\n')[0])!;

        // Hasta que el comando escribió algo, mirado con una página más allá del final, que no mueve lo dado (su desdeByte es
        // lo que hay); falla si el comando termina sin escribir nada.
        private Task<string> EsperarSalidaSinMoverLoDadoAsync(string id) =>
            EsperasPrueba.EsperarRespuestaPorMcpAsync(async () => (await _cliente!.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 1L << 40 })).Texto, r => Control(r)["desdeByte"]!.GetValue<long>() > 0, $"salida de {id}");

        private static void SinTrozos(string texto, string que)
        {
            for (int i = 0; i + 4 <= S1.Length; i++)
                _ = texto.Should().NotContain(S1.Substring(i, 4), $"{que}: el trozo {i} del secreto");
        }

        [Fact]
        public async Task SinDesdeByte_LaRespuestaDeSshInputEmpiezaEnLoNoDado_YElSecretoSaleComoLaMarca()
        {
            // Act
            (bool _, string exec) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _destino, ["comando"] = "printf \"inicio %s\\033[38;5;196m\" \"$(cat \"$HOME/a1\")\"; read -r X; printf \"%s fin\\n\" \"$(cat \"$HOME/a2\")\"", ["esperarSegundos"] = 1 });
            JsonNode control = Control(exec);
            // La orden ya llegó al shell (escribió su principio) antes de la entrada, mirado con una página más allá del final,
            // que no mueve lo dado: con carga, el segundo de ssh_exec podía acabar antes.
            _ = await EsperarSalidaSinMoverLoDadoAsync(control["id"]!.GetValue<string>());
            (bool _, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = control["id"]!.GetValue<string>(), ["texto"] = "sigue", ["esperarSegundos"] = 5 });

            // Assert
            salida.WriteLine($"ssh_exec: {exec}\nssh_input: {entrada}");
            using (new AssertionScope())
            {
                SinTrozos(exec, "ssh_exec");
                SinTrozos(entrada, "ssh_input");
                _ = entrada.Should().Contain(Marca);
                _ = Control(entrada)["desdeByte"]!.GetValue<long>().Should().Be(control["siguienteByte"]!.GetValue<long>(), "empieza en lo que ssh_exec no dio");
            }
        }

        [Fact]
        public async Task ConDesdeByteJustoDetrasDelColorDeGrep_LaPaginaNoDaElFinalDelSecreto()
        {
            // Arrange: «inicio » (7) + la mitad (6) + ESC[01;31m ESC[K (11) + la otra mitad + ESC[m ESC[K + « fin».
            (bool _, string exec) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _destino, ["comando"] = "printf \"inicio %s\\033[01;31m\\033[K%s\\033[m\\033[K fin\\n\" \"$(cat \"$HOME/a1\")\" \"$(cat \"$HOME/a2\")\"", ["esperarSegundos"] = 5 });
            string id = Control(exec)["id"]!.GetValue<string>();

            // Act
            (bool _, string detras) = await _cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 7 + 6 + 11, ["esperarSegundos"] = 2 });
            (bool _, string desdeCero) = await _cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 0, ["esperarSegundos"] = 2 });

            // Assert
            salida.WriteLine($"desde 24: {detras}\ndesde 0: {desdeCero}");
            using (new AssertionScope())
            {
                SinTrozos(exec, "ssh_exec");
                SinTrozos(detras, "ssh_output desde detrás del color");
                SinTrozos(desdeCero, "ssh_output desde 0");
                _ = detras.Should().Contain(Marca);
                _ = desdeCero.Should().Contain(Marca);
            }
        }

        // Un comando que imprime el secreto con un color en medio y lo corta con «head -c» (como «grep --color … | head -c»): la
        // salida termina en su principio, y la respuesta lo da como la marca, igual que en crudo. Antes salía en claro.
        [Fact]
        public async Task SalidaCortadaPorHeadDentroDelSecretoColoreado_LaRespuestaLoDaComoLaMarca()
        {
            // Act: «token=» (6) + ESC[1;31m (7) + la mitad (6) + ESC[0m (4) + 3 bytes de la otra mitad: 26 bytes.
            (bool _, string exec) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _destino, ["comando"] = "printf 'token=\\033[1;31m%s\\033[0m%s\\n' \"$(cat \"$HOME/a1\")\" \"$(cat \"$HOME/a2\")\" | head -c 26", ["esperarSegundos"] = 10 });
            (bool _, string desdeCero) = await _cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = Control(exec)["id"]!.GetValue<string>(), ["desdeByte"] = 0 });

            // Assert
            salida.WriteLine($"ssh_exec: {exec}\nssh_output desde 0: {desdeCero}");
            using (new AssertionScope())
            {
                SinTrozos(exec, "ssh_exec");
                SinTrozos(desdeCero, "ssh_output desde 0");
                _ = exec.Should().EndWith("token=" + Marca);
                _ = desdeCero.Should().EndWith("token=" + Marca);
            }
        }

        // ssh_cancel, o el plazo vencido, con un programa parado (sleep) tras imprimir el principio del secreto, en crudo o con un
        // color en medio: bash escribe un salto tras matarlo, y ese salto soltaba lo retenido en claro. Sale como la marca.
        [Theory]
        [InlineData("printf 'A:%s' \"$(cat \"$HOME/a1\")\"; sleep 60", 0)]
        [InlineData("printf 'A:%s\\033[31m%s' \"$(cut -c1-3 \"$HOME/a1\")\" \"$(cut -c4-6 \"$HOME/a1\")\"; sleep 60", 0)]
        [InlineData("printf 'A:%s' \"$(cat \"$HOME/a1\")\"; sleep 60", 3)]
        public async Task InterrupcionConElPrincipioDelSecretoRetenido_LaRespuestaLoDaComoLaMarca(string comando, int plazo)
        {
            // Act
            JsonObject argumentos = new() { ["destino"] = _destino, ["comando"] = comando, ["esperarSegundos"] = 1 };
            if (plazo > 0)
                argumentos["timeoutSegundos"] = plazo;
            (bool _, string exec) = await _cliente!.LlamarAsync("ssh_exec", argumentos);
            string id = Control(exec)["id"]!.GetValue<string>();
            if (plazo == 0)
                _ = await EsperarSalidaSinMoverLoDadoAsync(id);
            (bool _, string final) = plazo > 0
                ? await _cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["esperarSegundos"] = plazo + 15 })
                : await _cliente.LlamarAsync("ssh_cancel", new JsonObject { ["id"] = id });
            (bool _, string desdeCero) = await _cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 0 });

            // Assert
            salida.WriteLine($"ssh_exec: {exec}\nal acabar: {final}\ndesde 0: {desdeCero}");
            using (new AssertionScope())
            {
                SinTrozos(exec, "ssh_exec");
                SinTrozos(final, "al acabar");
                SinTrozos(desdeCero, "ssh_output desde 0");
                _ = desdeCero.Should().Contain("A:" + Marca);
            }
        }

        // ssh_cancel sin nada escrito antes del Ctrl+C: el manejador de la señal escribe el principio del secreto y un salto, y
        // sale. Lo de delante del salto sale como la marca aunque el byte anotado sea el 0.
        [Fact]
        public async Task InterrupcionSinNadaAntes_ElPrincipioQueLlegaDetrasSaleComoLaMarca()
        {
            // Act
            string testigo = Path.Combine(_sshd!.Sshd.HomePruebas, "trap_listo");
            (bool _, string exec) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _destino, ["comando"] = "( trap 'printf \"%s\\n\" \"$(cat \"$HOME/a1\")\"; exit 1' INT; : > \"$HOME/trap_listo\"; sleep 60 )", ["esperarSegundos"] = 1 });
            string id = Control(exec)["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarHastaAsync(() => File.Exists(testigo), EsperasPrueba.LimiteShell);
            (bool _, string cancelado) = await _cliente.LlamarAsync("ssh_cancel", new JsonObject { ["id"] = id });
            (bool _, string desdeCero) = await _cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 0 });

            // Assert
            salida.WriteLine($"ssh_exec: {exec}\nssh_cancel: {cancelado}\ndesde 0: {desdeCero}");
            using (new AssertionScope())
            {
                SinTrozos(cancelado, "ssh_cancel");
                SinTrozos(desdeCero, "ssh_output desde 0");
                _ = desdeCero.Should().Contain(Marca);
            }
        }
    }
}
