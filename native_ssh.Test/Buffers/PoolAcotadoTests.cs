using System.Buffers;
using FluentAssertions;
using NativeSsh.Buffers;

namespace NativeSsh.Test.Buffers
{
    // El pool compartido guarda lo último devuelto en la caché del hilo: un array que no vuelve a salir no se quedó en él.
    public sealed class PoolAcotadoTests
    {
        [Fact]
        public void Devolver_UnArrayGrandeNoSeQuedaEnElPoolYSaleACero()
        {
            // Arrange
            byte[] grande = new byte[2 * PoolAcotado.MaxBytesEnPool];
            grande.AsSpan().Fill(0x5A);

            // Act
            PoolAcotado.Devolver(grande, isACero: true);
            byte[] siguiente = ArrayPool<byte>.Shared.Rent(grande.Length);
            ArrayPool<byte>.Shared.Return(siguiente);

            // Assert
            _ = siguiente.Should().NotBeSameAs(grande);
            _ = grande.AsSpan().IndexOfAnyExcept((byte)0).Should().Be(-1);
        }

        [Fact]
        public void Devolver_UnArrayPequenoVuelveAlPool()
        {
            // Arrange
            byte[] pequeno = ArrayPool<byte>.Shared.Rent(PoolAcotado.MaxBytesEnPool / 8);

            // Act
            PoolAcotado.Devolver(pequeno);
            byte[] siguiente = ArrayPool<byte>.Shared.Rent(PoolAcotado.MaxBytesEnPool / 8);
            ArrayPool<byte>.Shared.Return(siguiente);

            // Assert
            _ = siguiente.Should().BeSameAs(pequeno);
        }
    }
}
