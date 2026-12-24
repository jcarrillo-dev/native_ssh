using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Los cortes que llegan DESPUÉS de lo que depende del directorio no cuentan para él, aunque terminen antes de que decida:
    // lo que llegó detrás de un ssh_set_cwd que no se fijó, sin un ssh_disconnect de su texto entre los dos, sigue fallando con
    // el texto de SinFijar (el corte posterior es para lo que llegó detrás de él). Y un corte posterior no desplaza al que sí
    // cuenta mientras quepa entre los últimos que se guardan por texto (MaxCortesPorDestino): con más cortes posteriores que
    // ese tope antes de decidir, el que contaba ya no está y falla cerrado, como antes del corte (de más, nunca de menos).
    public sealed partial class LlegadasPeticionesTests
    {
        private const int CortesGuardadosPorTexto = 64;

        [Theory]
        [InlineData("solo_posterior", 1, false)]
        [InlineData("uno_entre_y_uno_posterior", 1, true)]
        [InlineData("uno_entre_y_los_que_caben_despues", CortesGuardadosPorTexto - 1, true)]
        [InlineData("uno_entre_y_mas_de_los_que_caben_despues", CortesGuardadosPorTexto, false)]
        public async Task SetCwdSinFijar_ConCortesQueLleganDespuesDeLoDeDetras_SoloCuentaElDeEnMedio(string caso, int posteriores, bool isSigue)
        {
            // Arrange: [1] ssh_set_cwd que falla antes de registrar su cambio, [2] ssh_disconnect de su texto (salvo en
            // «solo_posterior»), [3] lo de detrás, y después de él los ssh_disconnect posteriores.
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string setCwd = SetCwd("/srv/no_existe");
            string corte = $"{{\"destino\":\"{Destino}\"}}";
            bool isConCorteEnMedio = caso != "solo_posterior";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", setCwd)));
            if (isConCorteEnMedio)
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_disconnect", corte)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", ExecLs)));
            for (int i = 0; i < posteriores; i++)
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(100 + i, "ssh_disconnect", corte)));
            TaskCompletionSource soltarCwd = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act: los ssh_disconnect terminan (no esperan a lo que llegó antes) con el ssh_set_cwd aún en curso; lo de detrás
            // decide cuando el ssh_set_cwd termina.
            Task<CallToolResult> cwd = llegadas.Filtro(Rechazado(soltarCwd.Task, isExcepcion: false))(Contexto(new RequestId(1), "ssh_set_cwd", setCwd), default).AsTask();
            if (isConCorteEnMedio)
                _ = await llegadas.Filtro(Responde(isError: false))(Contexto(new RequestId(2), "ssh_disconnect", corte), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask();
            for (int i = 0; i < posteriores; i++)
                _ = await llegadas.Filtro(Responde(isError: false))(Contexto(new RequestId(100 + i), "ssh_disconnect", corte), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            _ = soltarCwd.TrySetResult();
            _ = await cwd.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = llamado.Task.IsCompleted.Should().Be(isSigue, $"{caso}: {Texto(resultado)}");
            if (!isSigue)
                _ = Texto(resultado).Should().StartWith(FraseSinFijar, caso);
            _ = llegadas.Pendientes.Should().Be(0);
        }
    }
}
