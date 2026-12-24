using System.Buffers;
using System.Security.Cryptography;

namespace NativeSsh.Buffers
{
    // Escritor del canal del shell (lo que se envía: el protocolo, los comandos y lo tecleado con ssh_input), como
    // ArrayBufferWriter<byte> pero sin dejar copias: el array está fijado (el recolector no lo mueve, así que compactar no
    // deja copias viejas) y, cuando crece, el anterior se pone a cero antes de soltarlo (ArrayBufferWriter lo suelta tal
    // cual, con lo último que se escribió: con un secreto, si crecía justo entonces, quedaba en memoria). Clear pone a cero
    // todo lo escrito desde el Clear anterior, también lo de los envíos que se pisaron con ResetWrittenCount. Es un búfer en
    // claro que va a cifrarse: política de búferes de SEC (material de claves y secretos a cero obligatoriamente; datos en
    // claro, a cero al soltarlos; datos cifrados, sin borrar). Si un envío lo hizo crecer por encima de MaxBytesRetenidos, Clear
    // lo devuelve a su tamaño inicial: un comando de 20 MiB no deja 32 MiB fijados mientras viva el canal.
    public sealed class EscritorBorrable(int capacidadInicial) : IBufferWriter<byte>
    {
        public const int MaxBytesRetenidos = 1024 * 1024;

        private byte[] _bufer = GC.AllocateArray<byte>(Math.Max(capacidadInicial, 1), pinned: true);
        private int _maximo;

        public ReadOnlySpan<byte> WrittenSpan => _bufer.AsSpan(0, WrittenCount);

        public ReadOnlyMemory<byte> WrittenMemory => _bufer.AsMemory(0, WrittenCount);

        public int WrittenCount { get; private set; }

        public int Capacity => _bufer.Length;

        // Para las pruebas: el array entero (a cero tras Clear).
        internal ReadOnlySpan<byte> BuferParaPruebas => _bufer;

        // Vuelve a escribir desde el principio, sin borrar (lo pisa el envío siguiente; Clear lo borra).
        public void ResetWrittenCount() => WrittenCount = 0;

        // Todo lo escrito desde el último Clear, a cero.
        public void Clear()
        {
            CryptographicOperations.ZeroMemory(_bufer.AsSpan(0, _maximo));
            WrittenCount = 0;
            _maximo = 0;
            if (_bufer.Length <= Math.Max(capacidadInicial, MaxBytesRetenidos))
                return;

            // Lo que un GetSpan dejara escrito sin Advance tampoco se suelta sin borrar.
            CryptographicOperations.ZeroMemory(_bufer);
            _bufer = GC.AllocateArray<byte>(Math.Max(capacidadInicial, 1), pinned: true);
        }

        public void Advance(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(count, _bufer.Length - WrittenCount);
            WrittenCount += count;
            _maximo = Math.Max(_maximo, WrittenCount);
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Asegurar(sizeHint);
            return _bufer.AsMemory(WrittenCount);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Asegurar(sizeHint);
            return _bufer.AsSpan(WrittenCount);
        }

        private void Asegurar(int pedido)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(pedido);
            int necesario = Math.Max(pedido, 1);
            if (_bufer.Length - WrittenCount >= necesario)
                return;

            byte[] mayor = GC.AllocateArray<byte>((int)Math.Max(Math.Min(2L * _bufer.Length, Array.MaxLength), (long)WrittenCount + necesario), pinned: true);
            _bufer.AsSpan(0, WrittenCount).CopyTo(mayor);
            CryptographicOperations.ZeroMemory(_bufer);
            _bufer = mayor;
        }
    }
}
