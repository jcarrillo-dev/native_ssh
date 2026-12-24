using System.IO.Pipelines;
using System.Linq;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // El cierre del transporte (TransporteStdio.Cerrar): al cerrarse stdin o al pararse el servidor no se pide escribir nada más;
    // lo pedido antes sale en su turno hasta que se agota TopeCierre, y entonces se deja de esperar lo que no termina (un stdout
    // que nadie lee) y se para el host. Con una salida que se queda parada en Write hasta que la prueba la suelta, un reloj cuyo
    // temporizador solo vence cuando la prueba lo dice y una vida del host de prueba: sin esperas por tiempo.
    public sealed partial class TransporteStdioTests
    {
        private static JsonRpcResponse Respuesta(long id) => new() { Id = new RequestId(id), Result = new System.Text.Json.Nodes.JsonObject { ["n"] = id } };

        // Tras cerrarse stdin, lo que ya se escribía se espera hasta el tope (no antes) y entonces se deja; el host se para.
        [Fact]
        public async Task CierreDeLaEntrada_UnaEscrituraQueNoTermina_SeDejaAlAgotarseElTope_YSeParaElHost()
        {
            // Arrange
            RelojDelCierre reloj = new();
            using VidaDePrueba vida = new();
            SalidaParada salida = new();
            EntradaHastaCerrar entrada = new();
            TransporteStdio transporte = new(entrada, salida, null, null, vida: vida, reloj: reloj);
            try
            {
                Task envio = transporte.SendMessageAsync(Respuesta(1));
                await salida.Empezada.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Act
                entrada.Cerrar();
                await EsperasPrueba.EsperarHastaAsync(() => reloj.Programado is not null);
                bool isTerminadoAntesDelTope = envio.IsCompleted;
                int paradasAntesDelTope = vida.Paradas;
                reloj.Disparar();
                await envio.WaitAsync(TimeSpan.FromSeconds(5));

                // Assert
                // El valor y no la constante: con 1 s (la mitad de los 2 s que los clientes de TypeScript y Python esperan antes de
                // SIGTERM) el cierre de las sesiones, con su tope de 2,5 s, cabe antes de su SIGKILL a los 4 s.
                _ = reloj.Programado.Should().Be(TimeSpan.FromSeconds(1));
                _ = isTerminadoAntesDelTope.Should().BeFalse("lo que ya se escribía se espera hasta el tope");
                _ = paradasAntesDelTope.Should().Be(0);
                _ = vida.Paradas.Should().Be(1, "al agotarse el tope se para el host, que cancela las llamadas en curso");
            }
            finally
            {
                salida.Soltar();
                await transporte.DisposeAsync();
            }
        }

        // Que el cliente cancele su llamada no corta lo que ya se escribe: sale entero y el envío termina bien (como antes).
        [Fact]
        public async Task LaCancelacionDeLaLlamada_NoCortaLoQueYaSeEscribe()
        {
            // Arrange
            SalidaParada salida = new();
            TransporteStdio transporte = new(new EntradaHastaCerrar(), salida, null, null, reloj: new RelojDelCierre());
            try
            {
                using CancellationTokenSource llamada = new();
                Task envio = transporte.SendMessageAsync(Respuesta(7), llamada.Token);
                await salida.Empezada.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Act
                await llamada.CancelAsync();
                salida.Soltar();
                Exception? error = await Record.ExceptionAsync(() => envio.WaitAsync(TimeSpan.FromSeconds(5)));

                // Assert
                _ = error.Should().BeNull("lo empezado sale entero y el envío termina bien");
                _ = salida.Texto.Should().Contain("\"id\":7").And.EndWith("\n");
            }
            finally
            {
                salida.Soltar();
                await transporte.DisposeAsync();
            }
        }

        // Al pararse el servidor (SIGTERM, con stdin abierto) es lo mismo que al cerrarse stdin: lo que se pide después no sale
        // (tampoco el error que el SDK responde a una llamada que cancela la parada).
        [Fact]
        public async Task AlPararseElServidor_LoQueSePideDespuesNoSale()
        {
            // Arrange
            using VidaDePrueba vida = new();
            SalidaParada salida = new();
            salida.Soltar();
            TransporteStdio transporte = new(new EntradaHastaCerrar(), salida, null, null, vida: vida, reloj: new RelojDelCierre());
            try
            {
                // Act
                vida.StopApplication();
                await transporte.SendMessageAsync(Respuesta(3)).WaitAsync(TimeSpan.FromSeconds(5));

                // Assert
                _ = salida.Texto.Should().BeEmpty();
            }
            finally
            {
                await transporte.DisposeAsync();
            }
        }

        // Lo que se pidió escribir antes del cierre y esperaba su turno sale tras lo que se escribía, si termina antes del tope.
        [Fact]
        public async Task LoPedidoAntesDelCierre_SaleEnSuTurno()
        {
            // Arrange
            SalidaParada salida = new();
            EntradaHastaCerrar entrada = new();
            RelojDelCierre reloj = new();
            TransporteStdio transporte = new(entrada, salida, null, null, reloj: reloj);
            try
            {
                Task primero = transporte.SendMessageAsync(Respuesta(1));
                await salida.Empezada.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Task segundo = transporte.SendMessageAsync(Respuesta(2));

                // Act
                entrada.Cerrar();
                await EsperasPrueba.EsperarHastaAsync(() => reloj.Programado is not null);
                salida.Soltar();
                await Task.WhenAll(primero, segundo).WaitAsync(TimeSpan.FromSeconds(5));

                // Assert
                _ = salida.Texto.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().SatisfyRespectively(
                    l => l.Should().Contain("\"id\":1"),
                    l => l.Should().Contain("\"id\":2"));
            }
            finally
            {
                salida.Soltar();
                await transporte.DisposeAsync();
            }
        }

        // El lector no espera a escribir el error de una línea que rechaza: con stdout parado, ve igual el cierre de stdin (y su
        // error sale o se deja al agotarse el tope, antes de completar el canal).
        [Fact]
        public async Task ConStdoutParado_ElLectorVeElCierreTrasRechazarUnaLinea()
        {
            // Arrange
            SalidaParada salida = new();
            RelojDelCierre reloj = new();
            EntradaHastaCerrar entrada = new("{\"jsonrpc\":\"2.0\",\"id\":5,\n");
            TransporteStdio transporte = new(entrada, salida, null, null, reloj: reloj);
            try
            {
                await salida.Empezada.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Act
                entrada.Cerrar();
                await EsperasPrueba.EsperarHastaAsync(() => reloj.Programado is not null);
                bool isCanalCompletoAntesDelTope = transporte.MessageReader.Completion.IsCompleted;
                reloj.Disparar();
                await transporte.MessageReader.Completion.WaitAsync(TimeSpan.FromSeconds(5));

                // Assert
                _ = isCanalCompletoAntesDelTope.Should().BeFalse("su error se espera hasta el tope antes de completar el canal");
            }
            finally
            {
                salida.Soltar();
                await transporte.DisposeAsync();
            }
        }

        // Con stdout parado, una ráfaga de líneas rechazadas no hace crecer sin tope lo que espera a salir: pasado
        // TopeRespuestasLector, el lector deja de leer stdin hasta que sale lo de antes; al soltarse stdout, sigue con el resto.
        [Fact]
        public async Task ConStdoutParado_UnaRafagaDeLineasRechazadas_ParaLaLecturaAlPasarDelTope()
        {
            // Arrange: cada línea, rechazada (no es JSON) con un id de texto de 64 Ki caracteres (más de 128 KiB pendientes cada una).
            const int Lineas = 40;
            SalidaParada salida = new();
            string rafaga = string.Concat(Enumerable.Repeat($"{{\"jsonrpc\":\"2.0\",\"id\":\"{new string('i', 64 * 1024)}\",\n", Lineas));
            int total = Encoding.UTF8.GetByteCount(rafaga);
            EntradaHastaCerrar entrada = new(rafaga);
            TaskCompletionSource parada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TransporteStdio transporte = new(entrada, salida, null, null, reloj: new RelojDelCierre()) { AlPararLaLecturaPrueba = () => parada.TrySetResult() };
            try
            {
                // Act
                await parada.Task.WaitAsync(TimeSpan.FromSeconds(10));
                int entregadosAlPararse = entrada.Entregados;
                salida.Soltar();
                await EsperasPrueba.EsperarHastaAsync(() => salida.Texto.Count(c => c == '\n') == Lineas, TimeSpan.FromSeconds(30));

                // Assert
                _ = entregadosAlPararse.Should().BeLessThan(total, "con lo pendiente por encima del tope, el lector deja de leer stdin");
                _ = entrada.Entregados.Should().Be(total, "al soltarse stdout, sigue con el resto");
            }
            finally
            {
                salida.Soltar();
                entrada.Cerrar();
                await transporte.DisposeAsync();
            }
        }

        // Lo que cuenta para TopeRespuestasLector se suelta al salir cada error: líneas rechazadas que juntan mucho más que el tope,
        // pero cada una ya escrita cuando llega la siguiente, no paran nunca la lectura. Si no se soltara, pasado el tope el lector
        // esperaría en cada línea rechazada, y con el primer stdout parado dejaría de leer stdin (y de ver su cierre).
        [Fact]
        public async Task LineasRechazadasQueYaSalieron_NoCuentanParaElTope()
        {
            // Arrange: 40 líneas rechazadas (no son JSON) con un id de 64 Ki caracteres: más de 128 KiB cada una y más de 5 MiB en
            // total; la salida, suelta desde el principio.
            const int Lineas = 40;
            SalidaParada salida = new();
            salida.Soltar();
            Pipe entrada = new();
            int paradas = 0;
            byte[] linea = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":\"{new string('i', 64 * 1024)}\",\n");
            TransporteStdio transporte = new(entrada.Reader.AsStream(), salida, null, null) { AlPararLaLecturaPrueba = () => Interlocked.Increment(ref paradas) };
            try
            {
                // Act: cada línea, cuando ya salió el error de la anterior.
                for (int i = 1; i <= Lineas; i++)
                {
                    _ = await entrada.Writer.WriteAsync(linea);
                    int escritas = i;
                    await EsperasPrueba.EsperarHastaAsync(() => salida.Texto.Count(c => c == '\n') == escritas, TimeSpan.FromSeconds(10));
                    await transporte.RespuestaDelLectorParaPruebas.WaitAsync(TimeSpan.FromSeconds(10));
                }

                // Assert
                _ = Volatile.Read(ref paradas).Should().Be(0, "lo que ya salió no cuenta para el tope: el lector no se para nunca");
            }
            finally
            {
                await entrada.Writer.CompleteAsync();
                await transporte.DisposeAsync();
            }
        }

        // Una salida cuyo Write se queda parado hasta que la prueba la suelta (un stdout que nadie lee). Guarda lo escrito.
        private sealed class SalidaParada : Stream
        {
            private readonly ManualResetEventSlim _suelta = new(initialState: false);
            private readonly MemoryStream _escrito = new();

            public TaskCompletionSource Empezada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public string Texto
            {
                get
                {
                    lock (_escrito)
                        return Encoding.UTF8.GetString(_escrito.ToArray());
                }
            }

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
                // Con tope: una prueba que falla antes de soltarla dejaba el escritor esperando para siempre.
                if (!_suelta.Wait(EsperasPrueba.LimiteShell))
                    throw new TimeoutException("La prueba no soltó la salida parada.");
                lock (_escrito)
                    _escrito.Write(buffer);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    _suelta.Dispose();
                base.Dispose(disposing);
            }
        }

        // Una entrada que da 'inicial' y después espera, sin dar nada, hasta que la prueba la cierra (fin de stdin).
        private sealed class EntradaHastaCerrar(string inicial = "") : Stream
        {
            private readonly TaskCompletionSource _cerrada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private byte[] _pendiente = Encoding.UTF8.GetBytes(inicial);
            private int _entregados;

            // Los bytes de 'inicial' que el lector ya ha pedido.
            public int Entregados => Volatile.Read(ref _entregados);

            public void Cerrar() => _cerrada.TrySetResult();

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
                if (_pendiente.Length > 0)
                {
                    int n = Math.Min(buffer.Length, _pendiente.Length);
                    _pendiente.AsSpan(0, n).CopyTo(buffer.Span);
                    _pendiente = _pendiente[n..];
                    _ = Interlocked.Add(ref _entregados, n);
                    return n;
                }

                await _cerrada.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                return 0;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        // Un reloj con un solo temporizador (el del tope del cierre): guarda el plazo con que se programa y vence cuando la prueba
        // lo dice.
        private sealed class RelojDelCierre : TimeProvider
        {
            private readonly Lock _candado = new();
            private (TimerCallback Accion, object? Estado)? _temporizador;

            // En ticks; -1 mientras no se ha programado.
            private long _programado = -1;

            public TimeSpan? Programado => Volatile.Read(ref _programado) is >= 0 and long ticks ? TimeSpan.FromTicks(ticks) : null;

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                lock (_candado)
                    _temporizador = (callback, state);
                if (dueTime != Timeout.InfiniteTimeSpan)
                    Volatile.Write(ref _programado, dueTime.Ticks);

                return new Temporizador(this);
            }

            public void Disparar()
            {
                (TimerCallback Accion, object? Estado)? temporizador;
                lock (_candado)
                    temporizador = _temporizador;
                if (temporizador is { } t)
                    t.Accion(t.Estado);
            }

            private sealed class Temporizador(RelojDelCierre reloj) : ITimer
            {
                public bool Change(TimeSpan dueTime, TimeSpan period)
                {
                    if (dueTime != Timeout.InfiniteTimeSpan)
                        Volatile.Write(ref reloj._programado, dueTime.Ticks);
                    return true;
                }

                public void Dispose()
                {
                }

                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }

        // La vida del host de prueba: cuenta las paradas (StopApplication) y cancela ApplicationStopping en la primera.
        private sealed class VidaDePrueba : Microsoft.Extensions.Hosting.IHostApplicationLifetime, IDisposable
        {
            private readonly CancellationTokenSource _parandose = new();
            private int _paradas;

            public int Paradas => Volatile.Read(ref _paradas);

            public CancellationToken ApplicationStarted => CancellationToken.None;

            public CancellationToken ApplicationStopping => _parandose.Token;

            public CancellationToken ApplicationStopped => CancellationToken.None;

            public void StopApplication()
            {
                _ = Interlocked.Increment(ref _paradas);
                _parandose.Cancel();
            }

            public void Dispose() => _parandose.Dispose();
        }
    }
}
