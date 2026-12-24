namespace NativeSsh.Test.Utilidades
{
    // Flujo de solo lectura que entrega sus bytes en trozos de como mucho 'trozo' bytes por lectura (como una tubería que
    // parte las líneas en cualquier sitio) y después el fin; con isSinFin, después espera para siempre (hasta que se cancela
    // la lectura), como un stdin que sigue abierto.
    public sealed class EntradaEnTrozosStream(byte[] datos, int trozo, bool isSinFin = false) : Stream
    {
        private int _posicion;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int cuantos = Math.Min(Math.Min(buffer.Length, trozo), datos.Length - _posicion);
            datos.AsSpan(_posicion, cuantos).CopyTo(buffer);
            _posicion += cuantos;
            return cuantos;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            isSinFin && _posicion == datos.Length ? new ValueTask<int>(EsperarSiempreAsync(cancellationToken)) : ValueTask.FromResult(Read(buffer.Span));

        private static async Task<int> EsperarSiempreAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
