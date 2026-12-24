using FluentAssertions;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Sesion
{
    // El canal sftp de una transferencia lo cierran a la vez la cancelación
    // (token.Register) y el final de UsarSftpAsync (CerrarSftpAsync). El cierre se hace una sola vez y quien lo pide después
    // espera a que termine: la plaza del cupo no se suelta con el canal aún cerrándose.
    public sealed class CierreUnicoTests
    {
        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task DosPeticionesALaVez_CierranUnaVezYAmbasEsperanElCierre()
        {
            for (int i = 0; i < 200; i++)
            {
                // Arrange
                int cierres = 0;
                bool isTerminado = false;
                CierreUnico cierre = new(() =>
                {
                    _ = Interlocked.Increment(ref cierres);
                    Thread.Sleep(5);
                    Volatile.Write(ref isTerminado, true);
                });
                using Barrier salida = new(2);

                // Act
                Task<bool> primera = Task.Run(async () => { salida.SignalAndWait(); await cierre.CerrarAsync(); return Volatile.Read(ref isTerminado); });
                Task<bool> segunda = Task.Run(async () => { salida.SignalAndWait(); await cierre.CerrarAsync(); return Volatile.Read(ref isTerminado); });
                _ = await Task.WhenAll(primera, segunda);

                // Assert
                _ = cierres.Should().Be(1);
                _ = (await segunda).Should().BeTrue("quien pide el cierre después espera a que termine");
            }
        }

        [Fact]
        public async Task UnCierreQueFalla_SeObservaYNoSeRepite()
        {
            // Arrange
            int cierres = 0;
            CierreUnico cierre = new(() =>
            {
                _ = Interlocked.Increment(ref cierres);
                throw new ObjectDisposedException("canal");
            });

            // Act
            Func<Task> primera = cierre.CerrarAsync;
            Func<Task> segunda = cierre.CerrarAsync;

            // Assert
            _ = await primera.Should().ThrowAsync<ObjectDisposedException>();
            _ = await segunda.Should().ThrowAsync<ObjectDisposedException>();
            _ = cierres.Should().Be(1);
        }
    }
}
