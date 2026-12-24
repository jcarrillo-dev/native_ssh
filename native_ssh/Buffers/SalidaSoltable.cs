namespace NativeSsh.Buffers
{
    // La salida de un canal exec con flujo tal como la ve su lector (SesionShell.EjecutarExecConFlujoAsync): el lector corre en
    // su propio hilo y puede seguir después de que la operación vuelva a quien la pidió, que con la cancelación o el plazo se
    // va sin esperar al canal (contrato de IConexionSsh) y suelta su flujo (un archivo que cierra, un búfer que vuelve al
    // pool). Antes de volver se suelta este envoltorio (Soltar): espera a la escritura en curso y rechaza las siguientes con
    // ObjectDisposedException, que aborta el canal, sin tocar el flujo de debajo. Antes el lector escribía en él lo retenido al
    // cerrarse el canal (una cancelación mientras se abría) o el bloque que ya había dado por bueno (una cancelación entre esa
    // comprobación y la copia). No cierra ese flujo: es de quien lo dio.
    internal sealed class SalidaSoltable(Stream destino) : Stream
    {
        private readonly Lock _candado = new();
        private bool _isSoltada;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_candado)
            {
                ObjectDisposedException.ThrowIf(_isSoltada, this);
                destino.Write(buffer);
            }
        }

        public override void Flush()
        {
            lock (_candado)
                if (!_isSoltada)
                    destino.Flush();
        }

        // Desde aquí nada llega al flujo de debajo; si hay una escritura en curso, vuelve cuando acaba.
        public void Soltar()
        {
            lock (_candado)
                _isSoltada = true;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Soltar();

            base.Dispose(disposing);
        }
    }
}
