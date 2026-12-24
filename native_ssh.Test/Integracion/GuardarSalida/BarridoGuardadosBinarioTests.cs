using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Configuracion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // Por el binario, contra el sshd de las pruebas (con el mismo usuario): el primer guardarSalida de un shell barre en el base
    // de serie (/tmp/native_ssh-<usuario>, el prefijo fijo del binario) solo los directorios de shell sin nada modificado en
    // 24 h. Un directorio que no es de un shell (como la bandeja local de un native_ssh del mismo usuario con el temporal de
    // serie, que vive en ese mismo directorio) sigue. El sshd de las pruebas va confinado, con su /tmp propio: los dos
    // directorios viejos los crea el shell de la sesión (un ssh_exec sin guardarSalida, que no barre) y la prueba los mira desde
    // fuera por el espacio de nombres del sshd (SshdLocal.RutaEnLasSesiones). Nada toca el /tmp/native_ssh-<usuario> de quien
    // pasa las pruebas, que es también la bandeja local de su native_ssh.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class BarridoGuardadosBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // El base tal como lo ven las sesiones del sshd (y el binario en sus respuestas).
        private readonly string _base = $"{new OpcionesNativeSsh().PrefijoGuardado}-{Environment.UserName}";
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_cliente is not null)
                    await _cliente.DisposeAsync();
            }
            finally
            {
                // Lo que creó la sesión está en el /tmp propio del sshd: se va con él.
                _sshd?.Dispose();
            }
        }

        [Fact]
        public async Task PrimerGuardarSalidaDeUnShell_SoloBarreDirectoriosDeShellViejos()
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            string ajeno = $"{_base}/ns_prueba_ajeno_{Guid.NewGuid():N}";
            string shellViejo = $"{_base}/{Guid.NewGuid():N}";
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
            };
            _cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            string destino = _sshd.Sshd.Destino.Clave;
            // El base como lo crea native_ssh (0700) y, en él, cada directorio con un archivo y nada modificado en 3 días. En un
            // subshell: ni el umask ni la salida de un fallo llegan al shell de la sesión.
            string preparar = $"( umask 077 && mkdir -p '{_base}' && for d in '{ajeno}' '{shellViejo}'; do mkdir \"$d\" && printf x > \"$d/x.out\" && touch -d \"@$(( $(date +%s) - 259200 ))\" \"$d/x.out\" \"$d\" || exit 1; done )";
            (bool isErrorPreparar, string preparado) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = preparar, ["esperarSegundos"] = 30 });
            salida.WriteLine(preparado);
            _ = isErrorPreparar.Should().BeFalse(preparado);
            _ = JsonNode.Parse(preparado.Split('\n')[0])!["codigoSalida"]!.GetValue<int>().Should().Be(0, preparado);
            _ = Directory.Exists(_sshd.Sshd.RutaEnLasSesiones(shellViejo)).Should().BeTrue("la sesión creó el directorio del shell viejo");

            // Act
            (bool isError, string texto) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo guardado", ["esperarSegundos"] = 30, ["guardarSalida"] = true });

            // Assert
            salida.WriteLine(texto);
            JsonNode control = JsonNode.Parse(texto.Split('\n')[0])!;
            _ = isError.Should().BeFalse(texto);
            _ = control["estado"]!.GetValue<string>().Should().Be("Completado", texto);
            _ = control["archivo"]!.GetValue<string>().Should().StartWith(_base + "/", "el binario guarda en el base de serie");
            _ = Directory.Exists(_sshd.Sshd.RutaEnLasSesiones(shellViejo)).Should().BeFalse("el directorio de un shell sin nada modificado en 24 h se barre");
            _ = Directory.Exists(_sshd.Sshd.RutaEnLasSesiones(ajeno)).Should().BeTrue("un directorio que no es de un shell no se barre");
            _ = File.Exists(_sshd.Sshd.RutaEnLasSesiones($"{ajeno}/x.out")).Should().BeTrue();
        }
    }
}
