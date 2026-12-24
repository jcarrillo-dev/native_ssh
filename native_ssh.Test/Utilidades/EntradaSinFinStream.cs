using System.Threading.Channels;

namespace NativeSsh.Test.Utilidades
{
    // Una entrada que no se cierra: cada bloque de Enviar sale en una sola lectura (partido solo si el búfer del lector es más
    // pequeño) y, sin bloques pendientes, la lectura espera. Como el stdin de un cliente que espera respuesta antes de enviar
    // nada más: lo que dependa del EOF se queda sin hacer y la prueba lo ve.
    public sealed class EntradaSinFinStream : Stream
    {
        private readonly Channel<byte[]> _bloques = Channel.CreateUnbounded<byte[]>();
        private byte[] _actual = [];
        private int _posicion;

        public void Enviar(params byte[] bloque) => _ = _bloques.Writer.TryWrite(bloque);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (_posicion == _actual.Length)
            {
                _actual = await _bloques.Reader.ReadAsync(cancellationToken);
                _posicion = 0;
            }

            int cuantos = Math.Min(buffer.Length, _actual.Length - _posicion);
            _actual.AsMemory(_posicion, cuantos).CopyTo(buffer);
            _posicion += cuantos;
            return cuantos;
        }

        protected override void Dispose(bool disposing)
        {
            _ = _bloques.Writer.TryComplete();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
