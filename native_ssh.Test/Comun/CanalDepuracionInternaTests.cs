using System.Linq;
using System.Text;
using FluentAssertions;
using NativeSsh.Comun;

namespace NativeSsh.Test.Comun
{
    // El estado del destino de la traza interna: el destino se abre una sola vez aunque varios hilos escriban a la vez la
    // primera línea, y al pasar a stderr el flujo que falló se cierra y ninguna línea se pierde.
    public sealed class CanalDepuracionInternaTests
    {
        [Fact]
        public async Task PrimeraEscritura_VariosHilosALaVez_AbreElDestinoUnaSolaVez()
        {
            // Arrange: abrir tarda, para que todos los hilos lleguen mientras se abre.
            const int hilos = 8;
            int aperturas = 0;
            using MemoryStream destino = new();
            CanalDepuracionInterna canal = new(() =>
            {
                _ = Interlocked.Increment(ref aperturas);
                Thread.Sleep(100);
                return (destino, false);
            }, () => new MemoryStream());
            using Barrier barrera = new(hilos);

            // Act
            Task[] tareas = new Task[hilos];
            for (int h = 0; h < hilos; h++)
            {
                int hilo = h;
                tareas[h] = Task.Run(() =>
                {
                    barrera.SignalAndWait();
                    canal.Escribir($"hilo={hilo}");
                });
            }

            await Task.WhenAll(tareas);

            // Assert
            _ = aperturas.Should().Be(1);
            _ = Encoding.UTF8.GetString(destino.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(hilos);
        }

        [Fact]
        public void EscrituraQueFalla_CierraElFlujoYSigueEnStderrSinPerderLaLinea()
        {
            // Arrange
            FlujoQueFalla fallido = new();
            using MemoryStream stderr = new();
            CanalDepuracionInterna canal = new(() => (fallido, false), () => stderr);

            // Act
            canal.Escribir("uno");
            canal.Escribir("dos");

            // Assert
            _ = fallido.IsCerrado.Should().BeTrue();
            string[] lineas = Encoding.UTF8.GetString(stderr.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            _ = lineas.Should().HaveCount(3);
            _ = lineas[0].Should().StartWith(DepuracionInterna.Prefijo).And.Contain("no se pudo escribir la traza interna (falla); sigue en stderr");
            _ = lineas[1..].Should().Equal("uno", "dos");
        }

        [Fact]
        public async Task EscriturasQueFallanALaVez_PasanAStderrUnaVezYNingunaLineaSePierde()
        {
            // Arrange
            const int hilos = 8;
            FlujoQueFalla fallido = new();
            using MemoryStream stderr = new();
            int aperturasStderr = 0;
            CanalDepuracionInterna canal = new(() => (fallido, false), () =>
            {
                _ = Interlocked.Increment(ref aperturasStderr);
                return stderr;
            });
            using Barrier barrera = new(hilos);

            // Act
            Task[] tareas = new Task[hilos];
            for (int h = 0; h < hilos; h++)
            {
                int hilo = h;
                tareas[h] = Task.Run(() =>
                {
                    barrera.SignalAndWait();
                    canal.Escribir($"hilo={hilo}");
                });
            }

            await Task.WhenAll(tareas);

            // Assert: un solo aviso y las ocho líneas.
            string[] lineas = Encoding.UTF8.GetString(stderr.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            _ = aperturasStderr.Should().Be(1);
            _ = lineas.Where(l => l.StartsWith(DepuracionInterna.Prefijo, StringComparison.Ordinal)).Should().HaveCount(1);
            _ = lineas.Where(l => l.StartsWith("hilo=", StringComparison.Ordinal)).Should().HaveCount(hilos);
        }

        // Un flujo cuya escritura siempre falla con IOException (un disco lleno, p. ej.), que recuerda si se cerró.
        private sealed class FlujoQueFalla : Stream
        {
            public bool IsCerrado { get; private set; }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => !IsCerrado;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new IOException("falla");
            public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("falla");

            protected override void Dispose(bool disposing)
            {
                IsCerrado = true;
                base.Dispose(disposing);
            }
        }
    }
}
