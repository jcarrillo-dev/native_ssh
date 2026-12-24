using FluentAssertions;
using NativeSsh.Buffers;

namespace NativeSsh.Test.Buffers
{
    // El oráculo de «fijado» de las pruebas (DevolucionesPoolFijado) es el origen del array: PoolFijado.IsCreadoFijado dice si
    // lo creó el pool, de cualquier tamaño, también uno del montón de objetos grandes, que por su generación no se distingue de
    // uno normal del mismo tamaño.
    public sealed class PoolFijadoOrigenTests
    {
        [Theory]
        [InlineData(2048)]
        [InlineData(PoolFijado.MaxBytesEnPool)]
        [InlineData(PoolFijado.MaxBytesEnPool + 1)]
        public void ArrayDelPool_EsCreadoFijado_YUnoNormalDelMismoTamanoNo(int bytes)
        {
            // Arrange
            byte[] delPool = PoolFijado.Alquilar(bytes);
            byte[] normal = new byte[delPool.Length];
            byte[] fijadoAjeno = GC.AllocateArray<byte>(delPool.Length, pinned: true);

            // Act
            bool[] creados = [PoolFijado.IsCreadoFijado(delPool), PoolFijado.IsCreadoFijado(normal), PoolFijado.IsCreadoFijado(fijadoAjeno)];
            PoolFijado.Devolver(delPool);

            // Assert
            _ = creados.Should().Equal([true, false, false]);
            _ = (bytes < 85000 || GC.GetGeneration(normal) == GC.GetGeneration(fijadoAjeno)).Should().BeTrue("por encima del tamaño de los objetos grandes la generación no distingue un array normal de uno fijado");
        }

        [Fact]
        public void CaracteresDelPool_EsCreadoFijado_YUnoNormalNo()
        {
            // Arrange
            char[] delPool = PoolFijado.AlquilarCaracteres(4096);

            // Act
            bool[] creados = [PoolFijado.IsCreadoFijado(delPool), PoolFijado.IsCreadoFijado(new char[delPool.Length])];
            PoolFijado.DevolverCaracteres(delPool);

            // Assert
            _ = creados.Should().Equal([true, false]);
        }
    }
}
