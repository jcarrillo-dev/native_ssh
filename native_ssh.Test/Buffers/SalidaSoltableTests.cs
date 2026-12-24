using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Buffers
{
    // El envoltorio con que el lector de un canal con flujo escribe en la salida de quien lo pidió: Soltar no vuelve mientras
    // haya una escritura en curso (quien lo suelta va a cerrar o devolver ese flujo), lo que llega después no toca el flujo de
    // debajo, y no lo cierra: es de quien lo dio.
    public sealed class SalidaSoltableTests
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(30);

        [Fact]
        public async Task Soltar_ConUnaEscrituraEnCurso_VuelveCuandoAcaba()
        {
            // Arrange: una escritura que se para dentro del flujo de debajo hasta que la prueba la deja seguir.
            using DestinoParado destino = new();
            using SalidaSoltable salida = new(destino);
            Thread escritor = new(() => salida.Write([1, 2, 3])) { IsBackground = true };
            escritor.Start();
            _ = destino.Dentro.Wait(Limite).Should().BeTrue("la escritura llega al flujo de debajo");
            long orden = 0;
            long soltada = 0;
            void SoltarYAnotar()
            {
                salida.Soltar();
                soltada = Interlocked.Increment(ref orden);
            }

            Thread soltador = new(SoltarYAnotar) { IsBackground = true };

            // Act: Soltar empieza con la escritura dentro; la prueba la deja acabar cuando Soltar ya espera (o ya volvió).
            soltador.Start();
            await EsperasPrueba.EsperarHastaAsync(() => soltador.ThreadState.HasFlag(ThreadState.WaitSleepJoin) || !soltador.IsAlive, Limite);
            long acabada = Interlocked.Increment(ref orden);
            destino.Seguir.Set();
            _ = soltador.Join(Limite).Should().BeTrue();
            _ = escritor.Join(Limite).Should().BeTrue();

            // Assert
            _ = soltada.Should().BeGreaterThan(acabada, "Soltar no vuelve hasta que acaba la escritura en curso");
            _ = destino.Escritos.Should().Be(3);
        }

        [Fact]
        public void TrasSoltar_LoQueLlegaNoTocaElFlujoYNoLoCierra()
        {
            // Arrange
            using MemoryStream destino = new();
            using SalidaSoltable salida = new(destino);
            salida.Write([1, 2]);

            // Act
            salida.Soltar();
            Action escribir = () => salida.Write([3, 4, 5]);
            salida.Dispose();

            // Assert
            _ = escribir.Should().Throw<ObjectDisposedException>();
            _ = destino.ToArray().Should().Equal(1, 2);
            _ = destino.CanWrite.Should().BeTrue("el flujo de debajo es de quien lo dio: no se cierra");
        }

        // Un flujo cuya escritura se para dentro hasta que la prueba la deja seguir.
        private sealed class DestinoParado : Stream
        {
            private long _escritos;

            public ManualResetEventSlim Dentro { get; } = new();
            public ManualResetEventSlim Seguir { get; } = new();
            public long Escritos => Interlocked.Read(ref _escritos);

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => Escritos;

            public override long Position
            {
                get => Escritos;
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                Dentro.Set();
                _ = Seguir.Wait(Limite);
                _ = Interlocked.Add(ref _escritos, buffer.Length);
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Dentro.Dispose();
                    Seguir.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }
}
