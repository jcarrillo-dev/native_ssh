using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using FluentAssertions;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // La entrada de una conexión HTTP: lo consumido se pone a cero al avanzar y lo que quede sin consumir, al completar. Con
    // un pool que conserva sus arrays, para mirar lo que quedaría en los bloques de Kestrel.
    public sealed class EntradaConexionBorrableTests
    {
        // Un pool que entrega arrays propios y los guarda para mirarlos después.
        private sealed class PoolQueGuarda : MemoryPool<byte>
        {
            public List<byte[]> Arrays { get; } = [];

            public override int MaxBufferSize => 4096;

            public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
            {
                byte[] array = new byte[Math.Max(minBufferSize, 64)];
                Arrays.Add(array);
                return new Propietario(array);
            }

            protected override void Dispose(bool disposing)
            {
            }

            private sealed class Propietario(byte[] array) : IMemoryOwner<byte>
            {
                public Memory<byte> Memory => array;

                public void Dispose()
                {
                }
            }
        }

        [Fact]
        public async Task LoConsumidoYLoQueQuedaAlCompletar_QuedanACero()
        {
            // Arrange
            PoolQueGuarda pool = new();
            Pipe pipe = new(new PipeOptions(pool: pool, minimumSegmentSize: 64));
            byte[] datos = Encoding.UTF8.GetBytes("POST /mcp HTTP/1.1\r\n\r\n" + new string('x', 100) + "QZSECRETO1" + new string('y', 100) + "QZSECRETO2");
            _ = await pipe.Writer.WriteAsync(datos);
            await pipe.Writer.CompleteAsync();
            EntradaConexionBorrable entrada = new(pipe.Reader);

            // Act: consume hasta pasado el primer secreto y deja el segundo sin consumir (como un Content-Length corto).
            ReadResult leido = await entrada.ReadAsync();
            int corte = datos.AsSpan().IndexOf("QZSECRETO1"u8) + 10;
            entrada.AdvanceTo(leido.Buffer.GetPosition(corte), leido.Buffer.End);
            bool isPrimeroACero = !pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSECRETO1"u8) >= 0);
            await entrada.CompleteAsync();

            // Assert
            _ = isPrimeroACero.Should().BeTrue("lo consumido se pone a cero al avanzar");
            _ = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSECRETO2"u8) >= 0).Should().BeFalse("lo que queda se pone a cero al completar");
        }

        [Fact]
        public async Task LoNoConsumido_SigueAhiParaLaLecturaSiguiente()
        {
            // Arrange
            Pipe pipe = new(new PipeOptions(pool: new PoolQueGuarda(), minimumSegmentSize: 64));
            _ = await pipe.Writer.WriteAsync("abcdef"u8.ToArray());
            EntradaConexionBorrable entrada = new(pipe.Reader);

            // Act
            ReadResult primera = await entrada.ReadAsync();
            entrada.AdvanceTo(primera.Buffer.GetPosition(2), primera.Buffer.End);
            _ = await pipe.Writer.WriteAsync("gh"u8.ToArray());
            ReadResult segunda = await entrada.ReadAsync();

            // Assert
            _ = Encoding.ASCII.GetString(segunda.Buffer.ToArray()).Should().Be("cdefgh");
        }

        // Si Kestrel no completa la entrada (una petición rechazada: lo que sobra de un Content-Length corto se toma por otra
        // petición y la conexión se aborta), al terminar la conexión lo que quede sin consumir también se pone a cero: después
        // la conexión completa la entrada original por debajo del envoltorio y sus bloques vuelven al pool.
        [Fact]
        public async Task AlTerminarLaConexionSinCompletar_LoQueQuedaQuedaACero()
        {
            // Arrange
            PoolQueGuarda pool = new();
            Pipe pipe = new(new PipeOptions(pool: pool, minimumSegmentSize: 64));
            _ = await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("POST /mcp HTTP/1.1\r\n\r\nxxxxQZSECRETO3"));
            EntradaConexionBorrable entrada = new(pipe.Reader);
            ReadResult leido = await entrada.ReadAsync();
            entrada.AdvanceTo(leido.Buffer.GetPosition(20), leido.Buffer.End);
            bool isAntes = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSECRETO3"u8) >= 0);

            // Act
            entrada.Terminar();

            // Assert
            _ = isAntes.Should().BeTrue("antes de terminar sigue en el bloque");
            _ = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSECRETO3"u8) >= 0).Should().BeFalse();
        }
    }
}
