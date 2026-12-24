using FluentAssertions;
using Microsoft.Extensions.Logging;
using NativeSsh.Buffers;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Buffers
{
    // El pool es de todo el proceso: estas pruebas vacían un tamaño de sus colas y miran qué dan dos alquileres seguidos, así
    // que corren sin otras pruebas a la vez.
    [CollectionDefinition(Nombre, DisableParallelization = true)]
    public sealed class ColeccionPoolFijado
    {
        public const string Nombre = "pool de arrays fijados";
    }

    // Una devolución doble (el mismo array devuelto dos veces sin alquilarse entre medias) lo dejaba dos veces en la cola, y dos
    // alquileres de cualquier sesión lo recibían a la vez. El pool no lo guarda otra vez y lo registra como error, con quién
    // devuelve.
    [Collection(ColeccionPoolFijado.Nombre)]
    public sealed class PoolFijadoDevolucionDobleTests
    {
        // Un tamaño que casi nada usa (256 KiB): el pool guarda como mucho 8 de él (2 MiB por tamaño).
        private const int Bytes = 256 * 1024;
        private const int Caracteres = 128 * 1024;
        private const int GuardadosPorTamano = 8;

        [Fact]
        public void Devolver_DosVeces_DosAlquileresNoRecibenElMismoArray()
        {
            // Arrange: la cola de ese tamaño, vacía.
            byte[][] vaciado = new byte[GuardadosPorTamano][];
            for (int i = 0; i < vaciado.Length; i++)
                vaciado[i] = PoolFijado.Alquilar(Bytes);
            byte[] array = PoolFijado.Alquilar(Bytes);
            byte[]? primero = null;
            byte[]? segundo = null;
            try
            {
                // Act
                PoolFijado.Devolver(array);
                PoolFijado.Devolver(array);
                primero = PoolFijado.Alquilar(Bytes);
                segundo = PoolFijado.Alquilar(Bytes);

                // Assert
                _ = ReferenceEquals(primero, segundo).Should().BeFalse("un array devuelto dos veces no puede tener dos dueños");
            }
            finally
            {
                if (primero is not null)
                    PoolFijado.Devolver(primero);
                if (segundo is not null && !ReferenceEquals(primero, segundo))
                    PoolFijado.Devolver(segundo);
                foreach (byte[] guardado in vaciado)
                    PoolFijado.Devolver(guardado);
            }
        }

        [Fact]
        public void DevolverCaracteres_DosVeces_DosAlquileresNoRecibenElMismoArray()
        {
            // Arrange
            char[][] vaciado = new char[GuardadosPorTamano][];
            for (int i = 0; i < vaciado.Length; i++)
                vaciado[i] = PoolFijado.AlquilarCaracteres(Caracteres);
            char[] array = PoolFijado.AlquilarCaracteres(Caracteres);
            char[]? primero = null;
            char[]? segundo = null;
            try
            {
                // Act
                PoolFijado.DevolverCaracteres(array);
                PoolFijado.DevolverCaracteres(array);
                primero = PoolFijado.AlquilarCaracteres(Caracteres);
                segundo = PoolFijado.AlquilarCaracteres(Caracteres);

                // Assert
                _ = ReferenceEquals(primero, segundo).Should().BeFalse("un array devuelto dos veces no puede tener dos dueños");
            }
            finally
            {
                if (primero is not null)
                    PoolFijado.DevolverCaracteres(primero);
                if (segundo is not null && !ReferenceEquals(primero, segundo))
                    PoolFijado.DevolverCaracteres(segundo);
                foreach (char[] guardado in vaciado)
                    PoolFijado.DevolverCaracteres(guardado);
            }
        }

        [Fact]
        public void Devolver_DosVeces_RegistraElErrorConQuienDevuelve()
        {
            // Arrange
            using LoggerPrueba registro = new();
            ILogger? anterior = PoolFijado.Registro;
            byte[][] vaciado = new byte[GuardadosPorTamano][];
            for (int i = 0; i < vaciado.Length; i++)
                vaciado[i] = PoolFijado.Alquilar(Bytes);
            byte[] array = PoolFijado.Alquilar(Bytes);
            PoolFijado.Registro = registro;
            try
            {
                // Act
                PoolFijado.Devolver(array);
                PoolFijado.Devolver(array);
            }
            finally
            {
                PoolFijado.Registro = anterior;
                // Lo que quedó en la cola de ese tamaño (una o dos veces el mismo array) sale, y vuelve lo vaciado.
                byte[] primero = PoolFijado.Alquilar(Bytes);
                byte[] segundo = PoolFijado.Alquilar(Bytes);
                PoolFijado.Devolver(primero);
                if (!ReferenceEquals(primero, segundo))
                    PoolFijado.Devolver(segundo);
                foreach (byte[] guardado in vaciado)
                    PoolFijado.Devolver(guardado);
            }

            // Assert: un error, con el tamaño y la pila de quien devolvió (esta prueba).
            EntradaLog error = registro.Entradas.Should().ContainSingle(e => e.Nivel == LogLevel.Error).Which;
            _ = error.Mensaje.Should().Contain("262144").And.Contain(nameof(Devolver_DosVeces_RegistraElErrorConQuienDevuelve));
        }
    }
}
