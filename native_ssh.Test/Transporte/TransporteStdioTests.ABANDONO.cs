using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Lo que el transporte deja de esperar en el cierre y falla después tiene quien observe su fallo (TareasAbandonadas): la
    // escritura en stdout que se deja al agotarse el tope y la lectura de stdin que se deja al terminar. Antes quedaban como
    // excepciones de tarea sin observar, sin rastro en el log. Sin esperas por tiempo: el reloj del cierre vence cuando la
    // prueba lo dice, y la entrada y la salida fallan cuando la prueba las suelta.
    public sealed partial class TransporteStdioTests
    {
        [Fact]
        public async Task CierreConUnaEscrituraQueNoTermina_SiFallaDespues_SuFalloSeObserva()
        {
            // Arrange
            RelojDelCierre reloj = new();
            using VidaDePrueba vida = new();
            IOException fallo = new("stdout roto después del tope");
            using SalidaQueFallaAlSoltarla salida = new(fallo);
            EntradaHastaCerrar entrada = new();
            TaskCompletionSource<string> observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void AlObservar(string que, Exception ex)
            {
                if (Contiene(ex, fallo))
                    _ = observado.TrySetResult(que);
            }

            TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
            TransporteStdio transporte = new(entrada, salida, null, null, vida: vida, reloj: reloj);
            try
            {
                Task envio = transporte.SendMessageAsync(Respuesta(1));
                await salida.Empezada.Task.WaitAsync(TimeSpan.FromSeconds(5));
                entrada.Cerrar();
                await EsperasPrueba.EsperarHastaAsync(() => reloj.Programado is not null);
                reloj.Disparar();
                await envio.WaitAsync(TimeSpan.FromSeconds(5));

                // Act
                salida.Soltar();
                string que = await observado.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Assert
                _ = que.Should().NotBeNullOrEmpty();
            }
            finally
            {
                TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
                salida.Soltar();
                await transporte.DisposeAsync();
            }
        }

        [Fact]
        public async Task LecturaDeStdinQueSeDejaAlCerrar_SiFallaDespues_SuFalloSeObserva()
        {
            // Arrange
            IOException fallo = new("stdin roto después del cierre");
            using EntradaQueFallaAlSoltarla entrada = new(fallo);
            using SalidaQueFallaAlSoltarla salida = new(null);
            TaskCompletionSource<string> observado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void AlObservar(string que, Exception ex)
            {
                if (Contiene(ex, fallo))
                    _ = observado.TrySetResult(que);
            }

            TareasAbandonadas.OnFalloObservadoPruebaEvent += AlObservar;
            try
            {
                TransporteStdio transporte = new(entrada, salida, null, null);
                await entrada.Leyendo.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await transporte.DisposeAsync();

                // Act
                entrada.Soltar();
                string que = await observado.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Assert
                _ = que.Should().NotBeNullOrEmpty();
            }
            finally
            {
                TareasAbandonadas.OnFalloObservadoPruebaEvent -= AlObservar;
                entrada.Soltar();
            }
        }

        private static bool Contiene(Exception ex, Exception buscada) =>
            ReferenceEquals(ex, buscada) || (ex is AggregateException agregada && agregada.Flatten().InnerExceptions.Any(i => ReferenceEquals(i, buscada)));

        // Una salida cuyo Write se queda parado hasta que la prueba la suelta y entonces falla con 'fallo' (sin él, escribe).
        private sealed class SalidaQueFallaAlSoltarla(IOException? fallo) : Stream
        {
            private readonly ManualResetEventSlim _suelta = new(initialState: false);

            public TaskCompletionSource Empezada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Soltar() => _suelta.Set();

            public override bool CanRead => false;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                _ = Empezada.TrySetResult();
                _suelta.Wait();
                if (fallo is not null)
                    throw fallo;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _suelta.Set();
                base.Dispose(disposing);
            }
        }

        // Una entrada cuya lectura no atiende el token (como la de la consola) y, cuando la prueba la suelta, falla con 'fallo'.
        private sealed class EntradaQueFallaAlSoltarla(IOException fallo) : Stream
        {
            private readonly TaskCompletionSource _suelta = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource Leyendo { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Soltar() => _suelta.TrySetResult();

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                _ = Leyendo.TrySetResult();
                await _suelta.Task.ConfigureAwait(false);
                throw fallo;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _ = _suelta.TrySetResult();
                base.Dispose(disposing);
            }
        }
    }
}
