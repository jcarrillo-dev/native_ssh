namespace NativeSsh.Buffers
{
    // Flujo de escritura en memoria, como MemoryStream pero sin dejar copias de lo escrito: sus arrays están fijados y salen de
    // PoolFijado (el recolector no los mueve con lo escrito dentro), el que abandona al crecer vuelve al pool a cero
    // (MemoryStream lo suelta tal cual, y con cada duplicación quedaba en memoria otra copia de lo que llevaba), y Borrar (o
    // Dispose) devuelve el último, también a cero. Lleva lo que devuelve un canal exec: la salida de una lectura, la de un
    // script de la transferencia (con el sha256 de lo subido) o la de errores de un comando.
    // Un solo escritor, pero su dueño puede soltarlo (Borrar) desde otro hilo mientras escribe (TurnoEscritura): entonces el
    // array pasa a ser del que escribe, que lo pone a cero y lo devuelve al acabar esa escritura, y las siguientes lanzan
    // ObjectDisposedException sin tocar nada. Antes el array volvía al pool con la copia a medio hacer: la copia caía en el array
    // de otro dueño, un Crecer a la vez lo devolvía dos veces (dos alquileres lo recibían) y una escritura posterior alquilaba
    // otro que nadie devolvía.
    internal class FlujoBorrable : Stream
    {
        private readonly TurnoEscritura _turno = new();
        private int _longitud;

        // Los dos puntos de una escritura en que las pruebas colocan lo que en producción solo coincide por una carrera (un
        // Borrar desde otro hilo): AlCrecer, con el array nuevo ya alquilado y lo escrito copiado en él, antes de soltar el
        // anterior; AntesDeCopiar, con el sitio de lo nuevo ya elegido.
        internal enum EtapaEscrituraEnum
        {
            AlCrecer,
            AntesDeCopiar
        }

        // Solo para pruebas: se llama en el flujo asíncrono del que escribe, en cada etapa de una escritura (EtapaEscrituraEnum).
        internal static readonly AsyncLocal<Action<FlujoBorrable, EtapaEscrituraEnum>?> EnEscrituraPrueba = new();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _longitud;

        public override long Position
        {
            get => _longitud;
            set => throw new NotSupportedException();
        }

        // Lo escrito, sobre el array del flujo: deja de valer con la escritura siguiente y con Borrar, que lo devuelve al pool
        // (otro puede recibirlo): nadie lo usa después.
        public ReadOnlyMemory<byte> Escrito => Bufer.AsMemory(0, _longitud);

        // El array del flujo (lo escrito ocupa su principio); vacío hasta la primera escritura y tras Borrar.
        public byte[] Bufer { get; private set; } = [];

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            _turno.Entrar(this);
            try
            {
                if (buffer.Length > Bufer.Length - _longitud)
                    Crecer(buffer.Length);

                Span<byte> destino = Bufer.AsSpan(_longitud);
                EnEscrituraPrueba.Value?.Invoke(this, EtapaEscrituraEnum.AntesDeCopiar);
                buffer.CopyTo(destino);
                _longitud += buffer.Length;
            }
            finally
            {
                if (_turno.Salir())
                    Devolver();
            }
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void WriteByte(byte value) => Write([value]);

        // Lo escrito, a cero, y su array de vuelta al pool; el flujo queda vacío y ya no admite escrituras. Con una escritura en
        // curso en otro hilo, la devolución la hace esa escritura al acabar. Llamarlo otra vez no hace nada.
        public void Borrar()
        {
            if (_turno.Soltar())
                Devolver();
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
                Borrar();

            base.Dispose(disposing);
        }

        // Solo una vez: lo llama Borrar, o la escritura en curso en la que el dueño lo soltó.
        private void Devolver()
        {
            byte[] bufer = Bufer;
            Bufer = [];
            _longitud = 0;
            if (bufer.Length > 0)
                PoolFijado.Devolver(bufer);
        }

        private void Crecer(int nuevos)
        {
            long necesario = (long)_longitud + nuevos;
            if (necesario > Array.MaxLength)
                throw new IOException("El flujo en memoria no admite más bytes.");

            byte[] mayor = PoolFijado.Alquilar((int)Math.Max(necesario, Math.Min(2L * Bufer.Length, Array.MaxLength)));
            byte[] anterior = Bufer;
            anterior.AsSpan(0, _longitud).CopyTo(mayor);
            EnEscrituraPrueba.Value?.Invoke(this, EtapaEscrituraEnum.AlCrecer);
            Bufer = mayor;
            if (anterior.Length > 0)
                PoolFijado.Devolver(anterior);
        }
    }
}
