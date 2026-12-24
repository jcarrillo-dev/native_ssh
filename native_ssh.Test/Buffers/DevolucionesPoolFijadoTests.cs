using FluentAssertions;
using NativeSsh.Buffers;

namespace NativeSsh.Test.Buffers
{
    // Las capturas de lo que se devuelve al pool (DevolucionesPoolFijado) anotan solo durante la acción: una tarea que la acción
    // dejó en marcha hereda el gancho (AsyncLocal) y, si devuelve algo después, no lo anota en una captura ya cerrada.
    public sealed class DevolucionesPoolFijadoTests
    {
        [Fact]
        public async Task CapturarDetalladoAsync_UnaTareaQueSigueTrasLaCaptura_NoAnotaNada()
        {
            // Arrange
            TaskCompletionSource seguir = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? tardia = null;
            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos = await DevolucionesPoolFijado.CapturarDetalladoAsync(() =>
            {
                tardia = Task.Run(async () =>
                {
                    await seguir.Task;
                    PoolFijado.Devolver(new byte[3000]);
                });
                return Task.CompletedTask;
            });
            int alCerrar = devueltos.Count;

            // Act: la tarea devuelve con la captura ya cerrada.
            seguir.SetResult();
            await tardia!;

            // Assert
            _ = devueltos.Count.Should().Be(alCerrar, "lo que se devuelve tras cerrar la captura no es de la acción");
        }

        [Fact]
        public async Task Capturar_UnaTareaQueSigueTrasLaCaptura_NoAnotaNada()
        {
            // Arrange
            using ManualResetEventSlim seguir = new();
            Task? tardia = null;
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => tardia = Task.Run(() =>
            {
                _ = seguir.Wait(TimeSpan.FromSeconds(30));
                PoolFijado.Devolver(new byte[3000]);
            }));
            int alCerrar = devueltos.Count;

            // Act
            seguir.Set();
            await tardia!.WaitAsync(TimeSpan.FromSeconds(30));

            // Assert
            _ = devueltos.Count.Should().Be(alCerrar, "lo que se devuelve tras cerrar la captura no es de la acción");
        }
    }
}
