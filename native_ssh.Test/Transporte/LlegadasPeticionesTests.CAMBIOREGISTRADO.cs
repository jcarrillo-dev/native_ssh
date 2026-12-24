using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Sesion;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Un ssh_disconnect que ya sacó sus sesiones del gestor (MarcarCambioRegistrado, en GestorSesiones.DesconectarConLimpiezaAsync)
    // y después no termina bien (el cliente lo cancela mientras espera su cierre, o el cierre falla) sí cambió el estado: lo de
    // detrás es para la conexión nueva y la tiene, así que llama a su herramienta. Antes fallaba con el texto de un ssh_disconnect
    // que no se completó («correría en la que no se cerró»), falso. El control: sin el registro (cancelado o rechazado antes de
    // sacar nada), lo de detrás sigue fallando sin llamar a su herramienta.
    public sealed partial class LlegadasPeticionesTests
    {
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task DesconexionQueNoTerminaBien_ConSuCambioRegistrado_LoDeDetrasLlamaASuHerramienta(bool isRegistrado, bool isCancelada)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string desconexion = $"{{\"destino\":\"{Destino}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_disconnect", desconexion)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            TaskCompletionSource enCierre = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource cierre = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource cancelacion = new();

            // La herramienta de ssh_disconnect: registra su cambio (si toca) y espera a su cierre, que no termina; cancelada, lanza
            // la cancelación, y si no, falla.
            async ValueTask<CallToolResult> Desconectar(RequestContext<CallToolRequestParams> contexto, CancellationToken token)
            {
                if (isRegistrado)
                    InstantesLlamadas.Llegada!.MarcarCambioRegistrado();
                _ = enCierre.TrySetResult();
                await cierre.Task.WaitAsync(token);
                throw new InvalidOperationException("el cierre de la sesión falló");
            }

            Task<CallToolResult> enDesconexion = llegadas.Filtro(Desconectar)(Contexto(new RequestId(1), "ssh_disconnect", desconexion), cancelacion.Token).AsTask();
            await enCierre.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Act
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            bool isConLaDesconexionEnCurso = llamado.Task.IsCompleted;
            if (isCancelada)
                await cancelacion.CancelAsync();
            else
                cierre.SetResult();
            _ = await Record.ExceptionAsync(() => enDesconexion.WaitAsync(TimeSpan.FromSeconds(5)));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isConLaDesconexionEnCurso.Should().BeFalse("ssh_exec espera al ssh_disconnect de su destino");
            _ = llamado.Task.IsCompleted.Should().Be(isRegistrado, Texto(resultado));
            _ = (resultado.IsError == true).Should().Be(!isRegistrado, Texto(resultado));
            if (!isRegistrado)
                _ = Texto(resultado).Should().StartWith(FraseDesconexionFallida);
            _ = llegadas.Pendientes.Should().Be(0);
        }
    }
}
