using System.Text;

namespace NativeSsh.Comun
{
    // stderr para la traza interna, por Console.Error: el mismo escritor (SalidaErrores, con el candado de
    // TextWriter.Synchronized) por el que escriben el log de consola (AddConsole, que escribe cada entrada con un solo
    // Console.Error.Write) y los avisos del arranque (Arranque.EscribirError). Con su propio flujo de stderr
    // (Console.OpenStandardError), una línea de la traza caía entre dos volcados de una entrada larga del log y la cortaba:
    // visto en una prueba con carga, un aviso cortado en el carácter 256 (37 de cabecera y 219 de mensaje). Cada escritura de la
    // traza es una línea entera en una sola llamada a Console.Error.Write: una entrada de la cola de SalidaErrores, que la
    // escribe entera y sin esperar a que se lea stderr. Los fallos de escritura los recoge CanalDepuracionInterna. Cerrarlo no
    // cierra Console.Error.
    internal sealed class FlujoConsoleError : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => Console.Error.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer) => Console.Error.Write(Encoding.UTF8.GetString(buffer));
    }
}
