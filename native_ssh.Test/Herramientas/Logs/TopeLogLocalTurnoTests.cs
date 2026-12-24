using System.Linq;
using System.Text;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Buffers;

namespace NativeSsh.Test.Herramientas.Logs
{
    // El flujo de ssh_logs con guardarLocal guarda en arrays fijados lo que retiene de las líneas en curso, y su dueño puede
    // soltarlo (Borrar) desde otro hilo con el lector del canal aún escribiendo (una cancelación): esos arrays no vuelven al
    // pool hasta que acaba la escritura en curso, que los devuelve a cero; después, escribir lanza ObjectDisposedException.
    public sealed class TopeLogLocalTurnoTests
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(30);

        [Fact]
        public async Task Borrar_ConUnaEscrituraEnCurso_SusArraysVuelvenAlAcabarEsaEscritura()
        {
            // Arrange: cabeceras de pm2 con marca (el flujo retiene la línea en curso) y un destino que se para en su segunda
            // escritura.
            using DestinoQueSePara destino = new(parar: 2);
            HerramientasSsh.TopeLogLocal flujo = new(destino, long.MaxValue, ["api-out.log"], " nsmarca0123");
            (byte[] Array, bool IsAlquiler)[] durante;
            (byte[] Array, bool IsAlquiler)[] despues;
            using (SucesosPoolFijado sucesos = new())
            {
                Task escritor = Task.Run(() => flujo.Write(Encoding.UTF8.GetBytes("==> «api-out.log» <== nsmarca0123\nprimera línea del log\nsegunda\n")));
                _ = (await destino.Parado.WaitAsync(Limite)).Should().BeTrue("la escritura llega al destino");

                // Act: el dueño lo suelta con la escritura dentro.
                flujo.Borrar();
                durante = sucesos.Vistos;
                destino.Seguir();
                await escritor.WaitAsync(Limite);
                despues = sucesos.Vistos;
            }

            // Assert
            _ = durante.Where(s => !s.IsAlquiler).Should().BeEmpty("con la escritura en curso, nada vuelve al pool");
            _ = SucesosPoolFijado.SinDevolver(despues).Should().BeEmpty("al acabar esa escritura, todo lo que el flujo alquiló vuelve al pool");
            _ = SucesosPoolFijado.DevueltosDosVeces(despues).Should().BeEmpty();
            Action escribir = () => flujo.Write("más\n"u8);
            _ = escribir.Should().Throw<ObjectDisposedException>();
        }

        // Destino que se para en su escritura número 'parar' hasta Seguir.
        private sealed class DestinoQueSePara(int parar) : Stream
        {
            private readonly ManualResetEventSlim _seguir = new();
            private int _escrituras;

            public SemaphoreSlim Parado { get; } = new(0);
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;

            public override long Position
            {
                get => 0;
                set => throw new NotSupportedException();
            }

            public void Seguir() => _seguir.Set();

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (Interlocked.Increment(ref _escrituras) != parar)
                    return;
                _ = Parado.Release();
                _ = _seguir.Wait(Limite);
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
                    Parado.Dispose();
                    _seguir.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }
}
