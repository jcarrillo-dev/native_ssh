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
    // Por el binario, de punta a punta: un secreto enviado con ssh_input y secreto=true, y un comando con guardarSalida=true
    // que lo imprime con algo delante, en medio o detrás. La vista previa (las primeras líneas del archivo, que no pasa por el
    // tapado de la salida) no enseña el secreto ni un trozo: una secuencia de escape a medias justo delante ('\e', '\e(' o una
    // CSI cuyo byte final es la primera letra del secreto) se comía al limpiar su primer byte, y el resto ya no se reconocía.
    // Un CR seguido de texto (como terminal) se lleva la línea entera; uno o dos retrocesos detrás no la tocan; y un secreto
    // con una secuencia en medio sigue saliendo tapado.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class VistaPreviaSecretoBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // Empieza por 'L' (0x4C), un byte final de CSI.
        private const string Secreto = "Lz7Kq2Wm9Pd4Rb";

        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_cliente is not null)
                await _cliente.DisposeAsync();
            _sshd?.Dispose();
        }

        // Un trozo del secreto de 4 bytes o más en 'texto'.
        private static string? Trozo(string texto)
        {
            for (int i = 0; i + 4 <= Secreto.Length; i++)
                if (texto.Contains(Secreto.Substring(i, 4), StringComparison.Ordinal))
                    return Secreto.Substring(i, 4);
            return null;
        }

        // 'orden': lo que se ejecuta con PW en la sesión. isMarca: si la vista previa debe enseñar la marca (no, si un CR
        // reescribe la línea).
        [Theory]
        [InlineData("esc", "printf '\\033%s\\n' \"$PW\"", true)]
        [InlineData("esc (", "printf '\\033(%s\\n' \"$PW\"", true)]
        [InlineData("csi a medias", "printf '\\033[%s\\n' \"$PW\"", true)]
        [InlineData("csi con parámetros", "printf '\\033[1;%s\\n' \"$PW\"", true)]
        [InlineData("cr y dos caracteres", "printf '%s\\r12\\n' \"$PW\"", false)]
        [InlineData("dos retrocesos", "printf '%s\\b\\b\\n' \"$PW\"", true)]
        [InlineData("secuencia en medio", "printf '%s\\033[0m%s\\n' \"${PW:0:7}\" \"${PW:7}\"", true)]
        public async Task GuardarSalida_LaVistaPreviaNoEnsenaElSecretoNiUnTrozo(string caso, string orden, bool isMarca)
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            };
            _cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            string destino = _sshd.Sshd.Destino.Clave;
            (bool _, string lectura) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -r PW; echo leida", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");
            (bool isErrorEntrada, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = Secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isErrorEntrada.Should().BeFalse(entrada);

            // Act
            (bool isError, IReadOnlyList<(string Tipo, string Texto)> bloques) = await _cliente.LlamarBloquesAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"{orden}; echo FIN", ["esperarSegundos"] = 10, ["guardarSalida"] = true });
            string control = bloques[0].Texto;
            string vista = bloques.Count > 1 ? bloques[1].Texto : string.Empty;
            salida.WriteLine($"{caso}\ncontrol: {control}\nvista previa: {vista.Replace("\u001b", "\\e", StringComparison.Ordinal)}");

            // Assert
            _ = isError.Should().BeFalse();
            _ = vista.Should().StartWith("[vista previa:", "hay vista previa").And.Contain("FIN");
            _ = Trozo(string.Join('\n', bloques.Select(b => b.Texto))).Should().BeNull("ningún trozo del secreto en la respuesta");
            _ = vista.Contains(Marca, StringComparison.Ordinal).Should().Be(isMarca);
            _ = Veces(JsonNode.Parse(control)!["aviso"]?.GetValue<string>() ?? string.Empty, AvisoMarca).Should().Be(isMarca ? 1 : 0);
        }

        // El comando termina sin salto en el principio del secreto, en crudo o con un color en medio: la vista previa, que es el
        // archivo entero, lo da como la marca, como la salida del comando. Antes salía en claro.
        [Theory]
        [InlineData("en crudo", "printf 'A:%s' \"${PW:0:6}\"")]
        [InlineData("con un color en medio", "printf 'A:%s\\033[31m%s' \"${PW:0:3}\" \"${PW:3:3}\"")]
        public async Task GuardarSalida_QueAcabaEnElPrincipioDelSecreto_LaVistaPreviaLoDaComoLaMarca(string caso, string orden)
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            };
            _cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            string destino = _sshd.Sshd.Destino.Clave;
            (bool _, string lectura) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -r PW; echo leida", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");
            (bool isErrorEntrada, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = Secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isErrorEntrada.Should().BeFalse(entrada);

            // Act
            (bool isError, IReadOnlyList<(string Tipo, string Texto)> bloques) = await _cliente.LlamarBloquesAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = orden, ["esperarSegundos"] = 10, ["guardarSalida"] = true });
            string control = bloques[0].Texto;
            string vista = bloques.Count > 1 ? bloques[1].Texto : string.Empty;
            salida.WriteLine($"{caso}\ncontrol: {control}\nvista previa: {vista.Replace("\u001b", "\\e", StringComparison.Ordinal)}");

            // Assert
            _ = isError.Should().BeFalse();
            _ = vista.Should().StartWith("[vista previa:", "hay vista previa").And.EndWith("A:" + Marca);
            _ = Trozo(string.Join('\n', bloques.Select(b => b.Texto))).Should().BeNull("ningún trozo del secreto en la respuesta");
            _ = Veces(JsonNode.Parse(control)!["aviso"]?.GetValue<string>() ?? string.Empty, AvisoMarca).Should().Be(1);
        }
    }
}
