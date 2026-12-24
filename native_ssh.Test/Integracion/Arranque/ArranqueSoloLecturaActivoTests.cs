using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Arranque
{
    // NATIVE_SSH_SOLO_LECTURA_ACTIVO (v2.5, petición del usuario): true por defecto (también vacía); con false la lista se
    // conserva pero no se aplica y ssh_status lo dice; cualquier otro valor impide arrancar. Lo activado con
    // ssh_set_readonly no depende de él. Por el binario, con el entorno de cada caso.
    [Trait("Categoria", "Integracion")]
    public sealed class ArranqueSoloLecturaActivoTests
    {
        private const string Destino = "ana@prod.native-ssh.invalid:22";

        private static Dictionary<string, string> Entorno(string? activo) => new()
        {
            [DestinosSoloLectura.Variable] = "prod.native-ssh.invalid",
            [DestinosSoloLectura.VariableActivo] = activo ?? string.Empty
        };

        [Theory]
        [InlineData(null)]
        [InlineData("true")]
        [InlineData("TRUE")]
        public async Task ActivoOVacia_LaListaSeAplica(string? activo)
        {
            // Arrange
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(Entorno(activo));

            // Act
            (bool isErrorExec, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = Destino, ["comando"] = "true" });
            (_, string estado) = await cliente.LlamarAsync("ssh_status", []);

            // Assert
            _ = isErrorExec.Should().BeTrue();
            _ = exec.Should().Contain("Rechazado: ana@prod.native-ssh.invalid:22 está en modo solo lectura (configuración local de native_ssh");
            _ = estado.Should().Contain("\"soloLectura\":[\"prod.native-ssh.invalid\"]").And.NotContain("soloLecturaDesactivado");
        }

        [Fact]
        public async Task Falso_LaListaSeConservaSinAplicarseYStatusLoDice_YLoDelModeloSigue()
        {
            // Arrange
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(Entorno("false"));

            // Act
            (bool isErrorExec, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = Destino, ["comando"] = "true", ["esperarSegundos"] = 30 });
            (_, string estado) = await cliente.LlamarAsync("ssh_status", []);
            // ssh_set_readonly exige que el nombre se resuelva: una IP.
            _ = await cliente.LlamarAsync("ssh_set_readonly", new JsonObject { ["destino"] = "ana@127.0.0.1:1" });
            (bool isErrorTras, string tras) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = "ana@127.0.0.1:1", ["comando"] = "true" });

            // Assert: sin el modo, el comando intenta conectar (y falla porque el nombre no existe), no se rechaza.
            _ = exec.Should().NotContain("Rechazado:");
            _ = estado.Should().Contain(HerramientasSsh.DescribirSoloLecturaDesactivada(["prod.native-ssh.invalid"])).And.NotContain("\"soloLectura\":");
            _ = estado.Should().Contain("pero DESACTIVADO (NATIVE_SSH_SOLO_LECTURA_ACTIVO=false)");
            _ = isErrorTras.Should().BeTrue();
            _ = tras.Should().Contain("(activado en esta sesión con ssh_set_readonly");
            _ = isErrorExec.Should().BeFalse("el rechazo de solo lectura es un error de la herramienta; sin él, ssh_exec responde con el estado");
        }

        [Theory]
        [InlineData("si")]
        [InlineData("0")]
        [InlineData("falso")]
        public async Task ValorNoValido_NoArrancaYLoDice(string activo)
        {
            // Arrange
            ProcessStartInfo inicio = new(ClienteMcpBinario.RutaBinario)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            };
            inicio.Environment[DestinosSoloLectura.VariableActivo] = activo;
            _ = DestinosSoloLectura.TryParsearActivo(activo, out _, out string? esperado).Should().BeFalse();

            // Act
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            await proceso.WaitForExitAsync(plazo.Token);

            // Assert
            _ = proceso.ExitCode.Should().Be(2);
            _ = (await errores).Should().Be(esperado + Environment.NewLine).And.Contain("NATIVE_SSH_SOLO_LECTURA_ACTIVO: 'si'".Replace("si", activo, StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData("", true)]
        [InlineData(" true ", true)]
        [InlineData("False", false)]
        public void TryParsearActivo(string? texto, bool isEsperado)
        {
            // Act
            bool isValido = DestinosSoloLectura.TryParsearActivo(texto, out bool isActivo, out string? error);

            // Assert
            _ = (isValido, isActivo).Should().Be((true, isEsperado));
            _ = error.Should().BeNull();
        }
    }
}
