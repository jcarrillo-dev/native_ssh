using FluentAssertions;
using NativeSsh.Buffers;

namespace NativeSsh.Test.Buffers
{
    // Los arrays de lo que lleva contenido (la salida del terminal, el archivo de ssh_replace_file_content) salen de un pool de
    // arrays fijados: el recolector no los mueve mientras tienen datos, así que no deja copias viejas, y vuelven a cero.
    public sealed class PoolFijadoTests
    {
        // La generación que el recolector da a un array fijado recién creado (el montón de objetos fijados cuenta como la mayor)
        // y a uno normal recién creado (la 0).
        private static readonly int GeneracionFijado = GC.GetGeneration(GC.AllocateArray<byte>(2048, pinned: true));
        private static readonly int GeneracionFijadoCaracteres = GC.GetGeneration(GC.AllocateArray<char>(2048, pinned: true));

        [Fact]
        public void Devolver_PoneElArrayEnteroACero()
        {
            // Arrange: un tamaño que el pool no guarda (no es potencia de dos), para que nadie más lo reciba.
            byte[] array = new byte[3000];
            array.AsSpan().Fill(0x5A);

            // Act
            PoolFijado.Devolver(array);

            // Assert
            _ = array.Should().OnlyContain(b => b == 0);
        }

        [Theory]
        [InlineData(0, 1024)]
        [InlineData(1, 1024)]
        [InlineData(1024, 1024)]
        [InlineData(1025, 2048)]
        [InlineData(16 * 1024, 16 * 1024)]
        [InlineData(27668, 32768)]
        [InlineData(1024 * 1024, 1024 * 1024)]
        [InlineData((1024 * 1024) + 1, (1024 * 1024) + 1)]
        public void Alquilar_DaUnArrayACeroDelTamanoDelPool(int minimo, int esperado)
        {
            // Act
            byte[] array = PoolFijado.Alquilar(minimo);

            // Assert
            _ = array.Length.Should().Be(esperado);
            _ = array.Should().OnlyContain(b => b == 0);
            PoolFijado.Devolver(array);
        }

        // Más arrays de los que el pool guarda de un tamaño: los últimos son recién creados, y tienen que estar en el montón de
        // objetos fijados (un array normal recién creado está en la generación 0).
        [Fact]
        public void Alquilar_LosArraysNuevosEstanFijados()
        {
            // Arrange
            _ = GeneracionFijado.Should().NotBe(GC.GetGeneration(new byte[2048]), "la prueba distingue un array fijado de uno normal por su generación");
            byte[][] alquilados = new byte[1100][];

            // Act
            for (int i = 0; i < alquilados.Length; i++)
                alquilados[i] = PoolFijado.Alquilar(2048);
            int generacion = GC.GetGeneration(alquilados[^1]);
            foreach (byte[] array in alquilados)
                PoolFijado.Devolver(array);

            // Assert
            _ = generacion.Should().Be(GeneracionFijado);
        }

        [Fact]
        public void DevolverCaracteres_PoneElArrayEnteroACero()
        {
            // Arrange: un tamaño que el pool no guarda (no es potencia de dos), para que nadie más lo reciba.
            char[] array = new char[1500];
            array.AsSpan().Fill('S');

            // Act
            PoolFijado.DevolverCaracteres(array);

            // Assert
            _ = array.Should().OnlyContain(c => c == '\0');
        }

        [Theory]
        [InlineData(0, 512)]
        [InlineData(1, 512)]
        [InlineData(512, 512)]
        [InlineData(513, 1024)]
        [InlineData(4000, 4096)]
        [InlineData(512 * 1024, 512 * 1024)]
        [InlineData((512 * 1024) + 1, (512 * 1024) + 1)]
        public void AlquilarCaracteres_DaUnArrayACeroDelTamanoDelPool(int minimo, int esperado)
        {
            // Act
            char[] array = PoolFijado.AlquilarCaracteres(minimo);

            // Assert
            _ = array.Length.Should().Be(esperado);
            _ = array.Should().OnlyContain(c => c == '\0');
            PoolFijado.DevolverCaracteres(array);
        }

        [Fact]
        public void AlquilarCaracteres_LosArraysNuevosEstanFijados()
        {
            // Arrange
            _ = GeneracionFijadoCaracteres.Should().NotBe(GC.GetGeneration(new char[2048]), "la prueba distingue un array de caracteres fijado de uno normal por su generación");
            char[][] alquilados = new char[600][];

            // Act
            for (int i = 0; i < alquilados.Length; i++)
                alquilados[i] = PoolFijado.AlquilarCaracteres(2048);
            int generacion = GC.GetGeneration(alquilados[^1]);
            foreach (char[] array in alquilados)
                PoolFijado.DevolverCaracteres(array);

            // Assert
            _ = generacion.Should().Be(GeneracionFijadoCaracteres);
        }
    }
}
