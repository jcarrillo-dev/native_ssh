using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Connections;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Cuando una petición HTTP se corta con Content-Length mayor que el cuerpo (FIN o RST) o llegan bytes al pipe del socket
    // después de la última lectura de Kestrel, al cerrar o completar la entrada se drenan y ponen a cero todos los segmentos
    // que sigan en el pipe interno antes de que vuelvan al pool.
    public sealed class EntradaConexionBorrableCuerpoCortadoTests
    {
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

        [Theory]
        [InlineData("terminar", true)]
        [InlineData("terminar", false)]
        [InlineData("complete", true)]
        [InlineData("completeAsync", true)]
        public async Task BytesEnElPipeInternoSinLeerPorElEnvoltorio_QuedanACeroAlCerrar(string cierre, bool isFin)
        {
            // Arrange
            PoolQueGuarda pool = new();
            Pipe pipe = new(new PipeOptions(pool: pool, minimumSegmentSize: 64));
            EntradaConexionBorrable entrada = new(pipe.Reader);
            byte[] cabeceras = "POST /mcp HTTP/1.1\r\nContent-Length: 750\r\n\r\n"u8.ToArray();
            _ = await pipe.Writer.WriteAsync(cabeceras);
            ReadResult primera = await entrada.ReadAsync();
            entrada.AdvanceTo(primera.Buffer.End);

            byte[] cuerpoCortado = "{\"jsonrpc\":\"2.0\",\"id\":1,\"params\":{\"name\":\"ssh_input\",\"arguments\":{\"texto\":\"QZSEC_CORTADO_9911\",\"secreto\":true}}}"u8.ToArray();
            _ = await pipe.Writer.WriteAsync(cuerpoCortado);
            if (isFin)
                await pipe.Writer.CompleteAsync();
            bool isAntes = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSEC_CORTADO_9911"u8) >= 0);

            // Act
            switch (cierre)
            {
                case "terminar":
                    entrada.Terminar();
                    break;
                case "complete":
                    entrada.Complete();
                    break;
                default:
                    await entrada.CompleteAsync();
                    break;
            }

            // Assert
            _ = isAntes.Should().BeTrue("antes de cerrar la conexión el secreto está en el segmento del pipe interno");
            _ = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSEC_CORTADO_9911"u8) >= 0).Should().BeFalse("al cerrar o completar se drena y pone a cero el pipe interno");
        }

        [Fact]
        public async Task ConLecturaPendienteYSegmentosNuevosEnElPipe_TerminarBorraAmbosSinLanzar()
        {
            // Arrange
            PoolQueGuarda pool = new();
            Pipe pipe = new(new PipeOptions(pool: pool, minimumSegmentSize: 64));
            EntradaConexionBorrable entrada = new(pipe.Reader);
            byte[] primero = Encoding.UTF8.GetBytes("POST /mcp HTTP/1.1\r\n\r\n" + new string('a', 80) + "QZSEC_PENDIENTE");
            _ = await pipe.Writer.WriteAsync(primero);
            ReadResult leido = await entrada.ReadAsync();
            entrada.AdvanceTo(leido.Buffer.GetPosition(22), leido.Buffer.End);

            byte[] segundo = Encoding.UTF8.GetBytes(new string('b', 120) + "QZSEC_NUEVO");
            _ = await pipe.Writer.WriteAsync(segundo);
            await pipe.Writer.CompleteAsync();

            // Act
            entrada.Terminar();

            // Assert
            _ = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSEC_PENDIENTE"u8) >= 0).Should().BeFalse();
            _ = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSEC_NUEVO"u8) >= 0).Should().BeFalse();
        }

        [Fact]
        public async Task ConsumirHastaElFinalYReciclarSegmentos_TerminarNoLanzaYBorraLoNuevo()
        {
            // Arrange
            PoolQueGuarda pool = new();
            Pipe pipe = new(new PipeOptions(pool: pool, minimumSegmentSize: 64));
            EntradaConexionBorrable entrada = new(pipe.Reader);
            for (int i = 0; i < 4; i++)
            {
                _ = await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes($"cabecera-{i}-" + new string('x', 80)));
                ReadResult paso = await entrada.ReadAsync();
                entrada.AdvanceTo(paso.Buffer.End);
            }

            _ = await pipe.Writer.WriteAsync("cuerpo-cortado-QZSEC_TRAS_AVANCE"u8.ToArray());
            await pipe.Writer.CompleteAsync();

            // Act
            Action terminar = entrada.Terminar;

            // Assert
            _ = terminar.Should().NotThrow();
            _ = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSEC_TRAS_AVANCE"u8) >= 0).Should().BeFalse();
        }

        [Fact]
        public async Task ConEscritorCompletadoConExcepcionDeSocket_TerminarNoPropagaExcepcion()
        {
            // Arrange
            Pipe pipe = new();
            EntradaConexionBorrable entrada = new(pipe.Reader);
            _ = await pipe.Writer.WriteAsync("cabeceras\r\n\r\n"u8.ToArray());
            ReadResult primera = await entrada.ReadAsync();
            entrada.AdvanceTo(primera.Buffer.End);
            _ = await pipe.Writer.WriteAsync("parcial"u8.ToArray());
            await pipe.Writer.CompleteAsync(new IOException("Connection reset by peer"));

            // Act
            Action terminar = entrada.Terminar;

            // Assert
            _ = terminar.Should().NotThrow();
        }

        [Theory]
        [InlineData("terminar")]
        [InlineData("complete")]
        [InlineData("completeAsync")]
        public async Task ConEscritorCompletadoConConnectionAborted_ElCierreNoLanza(string cierre)
        {
            // Arrange: Kestrel completa la entrada del transporte con ConnectionAbortedException (OperationCanceledException)
            // cuando el propio servidor aborta la conexión tras agotar el plazo de drenado del cuerpo.
            Pipe pipe = new();
            EntradaConexionBorrable entrada = new(pipe.Reader);
            _ = await pipe.Writer.WriteAsync("cabeceras\r\n\r\n"u8.ToArray());
            ReadResult primera = await entrada.ReadAsync();
            entrada.AdvanceTo(primera.Buffer.End);
            _ = await pipe.Writer.WriteAsync("parcial"u8.ToArray());
            await pipe.Writer.CompleteAsync(new ConnectionAbortedException("The connection was timed out by the server."));

            // Act
            async Task CerrarAsync()
            {
                switch (cierre)
                {
                    case "terminar":
                        entrada.Terminar();
                        break;
                    case "complete":
                        entrada.Complete();
                        break;
                    default:
                        await entrada.CompleteAsync();
                        break;
                }
            }

            // Assert
            _ = await FluentActions.Awaiting(CerrarAsync).Should().NotThrowAsync();
        }

        [Fact]
        public async Task ConLecturaActivaQueLanzaConnectionAbortedAlAvanzar_BorraPendienteYNoLanza()
        {
            // Arrange
            byte[] bloque = "POST /mcp\r\n\r\nQZSEC_ABORTO_AVANCE"u8.ToArray();
            LectorQueAbortaAlAvanzar interno = new(bloque);
            EntradaConexionBorrable entrada = new(interno);
            _ = await entrada.ReadAsync();

            // Act
            Action terminar = entrada.Terminar;

            // Assert
            _ = terminar.Should().NotThrow();
            _ = bloque.AsSpan().ContainsAnyExcept((byte)0).Should().BeFalse("el bloque pendiente se pone a cero antes de avanzar la lectura activa");
        }

        [Theory]
        [InlineData("terminar")]
        [InlineData("complete")]
        [InlineData("completeAsync")]
        public async Task ConLecturaActivaSinAvanzarYSegmentoPosterior_ElCierreAvanzaYDrenaAmbos(string cierre)
        {
            // Arrange: ReadAsync deja una lectura activa sin AdvanceTo; si después llegan más bytes al pipe del socket,
            // BorrarPendiente debe avanzar primero esa lectura activa para que TryRead pueda drenar y borrar el segundo segmento.
            PoolQueGuarda pool = new();
            Pipe pipe = new(new PipeOptions(pool: pool, minimumSegmentSize: 64));
            EntradaConexionBorrable entrada = new(pipe.Reader);
            byte[] primero = Encoding.UTF8.GetBytes(new string('a', 50) + "QZSEC_ACTIVA_1");
            _ = await pipe.Writer.WriteAsync(primero);
            _ = await entrada.ReadAsync();

            byte[] segundo = "QZSEC_DETRAS_ACTIVA_2"u8.ToArray();
            _ = await pipe.Writer.WriteAsync(segundo);
            await pipe.Writer.CompleteAsync();
            bool isPrimeroAntes = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSEC_ACTIVA_1"u8) >= 0);
            bool isSegundoAntes = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSEC_DETRAS_ACTIVA_2"u8) >= 0);

            // Act
            switch (cierre)
            {
                case "terminar":
                    entrada.Terminar();
                    break;
                case "complete":
                    entrada.Complete();
                    break;
                default:
                    await entrada.CompleteAsync();
                    break;
            }

            // Assert
            _ = isPrimeroAntes.Should().BeTrue();
            _ = isSegundoAntes.Should().BeTrue();
            _ = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSEC_ACTIVA_1"u8) >= 0).Should().BeFalse("el bloque de la lectura activa se pone a cero");
            _ = pool.Arrays.Exists(a => a.AsSpan().IndexOf("QZSEC_DETRAS_ACTIVA_2"u8) >= 0).Should().BeFalse("al avanzar la lectura activa también se drena y borra el segmento llegado después");
        }

        [Fact]
        public async Task ConFabricaPoolMemoriaBorrableYEscritorConIoException_AlCompletarElLectorElSecretoQuedaACero()
        {
            // Arrange: con cierre abrupto (RST), el escritor del pipe se completa con IOException y TryRead ya no entrega los
            // bytes pendientes; al completar el lector del pipe, FabricaPoolMemoriaBorrable pone a cero el segmento al liberarlo.
            PoolQueGuarda poolInterno = new();
            FabricaPoolMemoriaBorrable fabrica = new(new FabricaSobrePool(poolInterno));
            using MemoryPool<byte> poolBorrable = fabrica.Create();
            Pipe pipe = new(new PipeOptions(pool: poolBorrable, minimumSegmentSize: 64));
            EntradaConexionBorrable entrada = new(pipe.Reader);
            byte[] cabeceras = "POST /mcp HTTP/1.1\r\nContent-Length: 750\r\n\r\n"u8.ToArray();
            _ = await pipe.Writer.WriteAsync(cabeceras);
            ReadResult primera = await entrada.ReadAsync();
            entrada.AdvanceTo(primera.Buffer.End);

            byte[] cuerpoCortado = "{\"jsonrpc\":\"2.0\",\"id\":1,\"params\":{\"name\":\"ssh_input\",\"arguments\":{\"texto\":\"QZSEC_RST_POOL_7741\",\"secreto\":true}}}"u8.ToArray();
            _ = await pipe.Writer.WriteAsync(cuerpoCortado);
            await pipe.Writer.CompleteAsync(new IOException("Connection reset by peer"));
            bool isAntes = poolInterno.Arrays.Exists(a => a.AsSpan().IndexOf("QZSEC_RST_POOL_7741"u8) >= 0);

            // Act
            entrada.Terminar();
            await entrada.CompleteAsync();

            // Assert
            _ = isAntes.Should().BeTrue("antes de completar el lector el secreto sigue en el segmento del pipe");
            _ = poolInterno.Arrays.Exists(a => a.AsSpan().IndexOf("QZSEC_RST_POOL_7741"u8) >= 0).Should().BeFalse("al liberar el segmento tras IOException, FabricaPoolMemoriaBorrable debe ponerlo a cero");
        }

        private sealed class FabricaSobrePool(MemoryPool<byte> pool) : IMemoryPoolFactory<byte>
        {
            public MemoryPool<byte> Create(MemoryPoolOptions? options = null) => pool;
        }

        private sealed class LectorQueAbortaAlAvanzar(byte[] datos) : PipeReader
        {
            public override void AdvanceTo(SequencePosition consumed) =>
                throw new ConnectionAbortedException("The connection was aborted while advancing.");

            public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) =>
                throw new ConnectionAbortedException("The connection was aborted while advancing.");

            public override void CancelPendingRead()
            {
            }

            public override void Complete(Exception? exception = null)
            {
            }

            public override ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
                new(new ReadResult(new ReadOnlySequence<byte>(datos), isCanceled: false, isCompleted: false));

            public override bool TryRead(out ReadResult result)
            {
                result = default;
                return false;
            }
        }
    }
}
