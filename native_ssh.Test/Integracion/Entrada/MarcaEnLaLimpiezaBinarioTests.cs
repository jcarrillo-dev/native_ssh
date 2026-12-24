using System.Diagnostics.CodeAnalysis;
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
    // Por el binario, de punta a punta: el servidor escribe una secuencia de escape a medias justo antes del eco de un secreto
    // enviado con ssh_input y secreto=true. La salida de ssh_exec lleva la marca entera (la limpieza de la página no se come
    // su principio: '\e' + '[n' era una CSI, como '\e[1;' + '[', y '\e(' se comía el '['; una OSC sin terminar, '\e]0;…', se
    // comía la marca entera con lo que la seguía) y el control lleva el aviso.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class MarcaEnLaLimpiezaBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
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

        [Theory]
        [InlineData("\\033")]
        [InlineData("\\033[1;")]
        [InlineData("\\033]0;TITULO")]
        [InlineData("\\033(")]
        public async Task SecuenciaAMediasAntesDelEcoDelSecreto_LaMarcaSaleEnteraConSuAviso(string secuencia)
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
            (bool isError, IReadOnlyList<(string Tipo, string Texto)> bloques) = await _cliente.LlamarBloquesAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"printf '{secuencia}%s\\n' \"$PW\"; echo FIN", ["esperarSegundos"] = 10 });
            string control = bloques[0].Texto;
            string texto = bloques.Count > 1 ? bloques[1].Texto : string.Empty;
            salida.WriteLine($"control: {control}\nsalida: {texto.Replace("\u001b", "\\e", StringComparison.Ordinal)}");

            // Assert
            _ = isError.Should().BeFalse();
            _ = bloques.Should().HaveCount(2);
            _ = texto.Should().NotContain(Secreto).And.Contain(Marca, "la marca sale entera");
            _ = texto.Replace(Marca, string.Empty, StringComparison.Ordinal).Should().NotContainAny(["native", "secreto", "oculto", "ssh:"]);
            _ = Veces(JsonNode.Parse(control)!["aviso"]?.GetValue<string>() ?? string.Empty, AvisoMarca).Should().Be(1);
        }
    }
}
