using System.Linq;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Detrás de un ssh_reset_shell que no se completa, el texto de cada herramienta dice lo que de verdad pasó con ella: lo que
    // va por el shell era para el de después del reset y espera a que se complete; ssh_disconnect no corre en el shell (lo
    // cierra) y lo demás va por canales aparte: no dependen del reset y basta con repetirlas. Antes todas recibían el texto del
    // shell. Ninguno dice cómo quedó el shell: si el reset no se completó porque un ssh_disconnect lanzado después cortó su
    // destino, ese ssh_disconnect cerró el shell, y antes decían que seguía como estaba («correría en el que no se cerró»). La
    // cola de cada una está en la tabla (una fila por herramienta que falla detrás del reset), y la teoría de las clases la
    // exige; aquí, además, con el reset cancelado por el cliente.
    public sealed partial class LlegadasPeticionesTests
    {
        private const string ColaResetShell = "y esta llamada era para el shell de después del reset. Cuando ssh_reset_shell responda sin error, repite esta llamada.";
        private const string ColaResetDesconexion = "y esta llamada lo esperaba, así que no ha cerrado nada. ssh_disconnect no depende del reset: repite esta llamada.";
        private const string ColaResetCanal = "y esta llamada lo esperaba. Esta llamada va por un canal aparte, no por el shell, y no depende del reset: repítela.";

        // Por herramienta que falla detrás de un reset: la cola de su texto (las de la cola del shell; ssh_disconnect; las de
        // canales aparte).
        private static readonly Dictionary<string, string> ColasTrasResetDelContrato = new(StringComparer.Ordinal)
        {
            ["ssh_exec"] = ColaResetShell,
            ["ssh_set_cwd"] = ColaResetShell,
            ["ssh_write_file"] = ColaResetShell,
            ["ssh_replace_file_content"] = ColaResetShell,
            ["ssh_upload_file"] = ColaResetShell,
            ["ssh_disconnect"] = ColaResetDesconexion,
            ["ssh_read_file"] = ColaResetCanal,
            ["ssh_search"] = ColaResetCanal,
            ["ssh_find"] = ColaResetCanal,
            ["ssh_list_dir"] = ColaResetCanal,
            ["ssh_stat"] = ColaResetCanal,
            ["ssh_download_file"] = ColaResetCanal,
            ["ssh_logs"] = ColaResetCanal,
            ["ssh_logs systemd"] = ColaResetCanal,
            ["ssh_info"] = ColaResetCanal
        };

        [Fact]
        public void ColasTrasReset_UnaPorCadaHerramientaQueFallaDetrasDelReset()
        {
            // Arrange
            string[] fallan = [.. ClasesDelContrato.Where(p => p.Value.TrasReset == Falla).Select(p => p.Key)];

            // Act & Assert
            _ = fallan.Should().NotBeEmpty();
            _ = ColasTrasResetDelContrato.Keys.Should().BeEquivalentTo(fallan);
        }

        // El reset lo cancela el cliente mientras su herramienta corre: no tiene respuesta, y el texto de lo de detrás lo dice,
        // con la cola de su clase.
        [Theory]
        [InlineData("ssh_exec")]
        [InlineData("ssh_disconnect")]
        [InlineData("ssh_read_file")]
        public async Task ResetCanceladoPorElCliente_LoDeDetrasLoDiceConLaColaDeSuClase(string herramienta)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string reset = $"{{\"destino\":\"{Destino}\"}}";
            string argumentos = ClasesDelContrato[herramienta].Argumentos;
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_reset_shell", reset)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)));
            TaskCompletionSource resetLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource cancelacion = new();
            TaskCompletionSource nunca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            async ValueTask<CallToolResult> HastaCancelar(RequestContext<CallToolRequestParams> contexto, CancellationToken token)
            {
                _ = resetLlamado.TrySetResult();
                await nunca.Task.WaitAsync(token);
                return new CallToolResult();
            }

            Task<CallToolResult> enReset = llegadas.Filtro(HastaCancelar)(Contexto(new RequestId(1), "ssh_reset_shell", reset), cancelacion.Token).AsTask();
            await resetLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Act
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask();
            bool isConElResetEnCurso = llamado.Task.IsCompleted;
            await cancelacion.CancelAsync();
            _ = await Record.ExceptionAsync(() => enReset.WaitAsync(TimeSpan.FromSeconds(5)));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isConElResetEnCurso.Should().BeFalse($"{herramienta} espera al reset");
            _ = llamado.Task.IsCompleted.Should().BeFalse();
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(FraseResetFallido + ": el cliente lo canceló, sin respuesta, ")
                .And.EndWith(ColasTrasResetDelContrato[herramienta])
                .And.NotContain("su respuesta");
            _ = llegadas.Pendientes.Should().Be(0);
        }
    }
}
