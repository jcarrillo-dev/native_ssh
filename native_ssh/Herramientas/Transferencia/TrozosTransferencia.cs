using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Herramientas.Transferencia
{
    // Trozos de ssh_upload_file y ssh_download_file: el archivo se divide en trozos de tamaño fijo, múltiplo de 64 KiB
    // (el bloque de 'dd' de la vía de reserva), cada uno con su sha256. El trozo es la unidad de verificación y de
    // reanudación, no la de envío: los bytes viajan en flujo por el canal (paquetes de unos 32 KiB) y se escriben en su
    // posición en cuanto llegan; el sha256 de cada trozo se calcula sobre la marcha (IncrementalHash). La memoria por canal
    // es un bloque de 64 KiB, nunca un trozo ni el archivo.
    internal static class TrozosTransferencia
    {
        public const int Bloque = 64 * 1024;

        public static int Cantidad(long total, int tamanoTrozo) => (int)((total + tamanoTrozo - 1) / tamanoTrozo);

        public static long Desde(int indice, int tamanoTrozo) => (long)indice * tamanoTrozo;

        public static long Longitud(int indice, long total, int tamanoTrozo) => Math.Min(tamanoTrozo, total - Desde(indice, tamanoTrozo));

        // La huella de un archivo local abierto: tamaño, sha256 completo, cksum POSIX (verificar_contenido, sin sha256sum en
        // el servidor) y el sha256 de cada trozo, leyéndolo una vez por bloques. 'alAvanzar' recibe los bytes leídos.
        public static HuellaArchivo Calcular(SafeFileHandle archivo, long total, int tamanoTrozo, Action<long> alAvanzar, CancellationToken cancelacion)
        {
            byte[][] trozos = new byte[Cantidad(total, tamanoTrozo)][];
            using IncrementalHash completo = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using IncrementalHash delTrozo = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            CksumPosix.Acumulador cksum = new();
            byte[] bloque = PoolFijado.Alquilar(Bloque);
            try
            {
                long posicion = 0;
                for (int i = 0; i < trozos.Length; i++)
                {
                    long fin = posicion + Longitud(i, total, tamanoTrozo);
                    while (posicion < fin)
                    {
                        cancelacion.ThrowIfCancellationRequested();
                        int leidos = RandomAccess.Read(archivo, bloque.AsSpan(0, (int)Math.Min(Bloque, fin - posicion)), posicion);
                        if (leidos <= 0)
                            throw new IOException("El archivo local se acortó mientras se leía.");

                        ReadOnlySpan<byte> datos = bloque.AsSpan(0, leidos);
                        completo.AppendData(datos);
                        delTrozo.AppendData(datos);
                        cksum.Sumar(datos);
                        posicion += leidos;
                        alAvanzar(posicion);
                    }

                    trozos[i] = Resumen(delTrozo);
                }

                return new HuellaArchivo(total, Resumen(completo), cksum.Terminar(), trozos);
            }
            finally
            {
                // Tuvo el contenido del archivo: es un array fijado (el recolector no lo mueve con el contenido dentro) y vuelve a
                // cero a su pool.
                PoolFijado.Devolver(bloque);
            }
        }

        // El sha256 acumulado, en un array fijado: viven lo que la transferencia y HuellaArchivo.Borrar los pone a cero; sin fijar,
        // el recolector podía moverlos antes y dejar la copia vieja donde estuvieron (medido en una escritura volcada por el
        // shell: dos copias del sha256 del contenido tras la llamada).
        private static byte[] Resumen(IncrementalHash hash)
        {
            byte[] sha256 = GC.AllocateUninitializedArray<byte>(SHA256.HashSizeInBytes, pinned: true);
            _ = hash.GetHashAndReset(sha256);
            return sha256;
        }

        // El sha256 de un tramo de un archivo local (los trozos de un temporal de bajada al reanudar, y el archivo bajado entero).
        // Atiende la cancelación entre bloques, como Calcular: con todo el temporal ya en la bandeja, una bajada que reanuda solo
        // calcula esto antes de colocar, y antes no atendía ssh_cancel, su plazo ni ssh_disconnect (medido por el AOT con 480 MiB:
        // se completaba y colocaba el archivo).
        public static byte[] Sha256Tramo(SafeFileHandle archivo, long desde, long longitud, CancellationToken cancelacion)
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] bloque = PoolFijado.Alquilar(Bloque);
            try
            {
                long hechos = 0;
                while (hechos < longitud)
                {
                    cancelacion.ThrowIfCancellationRequested();
                    int leidos = RandomAccess.Read(archivo, bloque.AsSpan(0, (int)Math.Min(Bloque, longitud - hechos)), desde + hechos);
                    if (leidos <= 0)
                        break;

                    hash.AppendData(bloque.AsSpan(0, leidos));
                    hechos += leidos;
                }

                return hash.GetHashAndReset();
            }
            finally
            {
                // Tuvo el contenido del archivo: es un array fijado (el recolector no lo mueve con el contenido dentro) y vuelve a
                // cero a su pool.
                PoolFijado.Devolver(bloque);
            }
        }
    }

    // Tamaño, sha256 completo, cksum POSIX ("suma bytes", el de 'cksum < archivo') y sha256 de cada trozo.
    internal sealed record HuellaArchivo(long Tamano, byte[] Sha256, uint Cksum, byte[][] Trozos)
    {
        // Para la respuesta de ssh_upload_file, que da el sha256 de lo subido.
        public string Sha256Hex => Convert.ToHexStringLower(Sha256);

        // El sha256 del archivo y los de sus trozos, a cero: los de un contenido volcado (ssh_write_file) no salen en la
        // respuesta y no se quedan en memoria al acabar la llamada.
        public void Borrar()
        {
            CryptographicOperations.ZeroMemory(Sha256);
            foreach (byte[] trozo in Trozos)
                CryptographicOperations.ZeroMemory(trozo);
        }
    }

    // Lee el tramo [desde, desde + longitud) de un archivo local (el origen de la subida de un trozo) y calcula su sha256 sobre
    // lo que pasa: así se sabe lo que de verdad se envió aunque el archivo cambie mientras tanto. 'alLeer' recibe cada bloque
    // leído (el progreso). Sin búfer propio: lee directamente en el del llamante.
    internal sealed class FlujoTramoLocal(SafeFileHandle archivo, long desde, long longitud, Action<int> alLeer) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => longitud;

        public override long Position
        {
            get => Leidos;
            set => throw new NotSupportedException();
        }

        public long Leidos { get; private set; }

        public byte[] Sha256() => _hash.GetCurrentHash();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long quedan = longitud - Leidos;
            if (quedan <= 0 || buffer.IsEmpty)
                return 0;

            int leidos = RandomAccess.Read(archivo, buffer[..(int)Math.Min(buffer.Length, quedan)], desde + Leidos);
            if (leidos <= 0)
                throw new IOException("El archivo local se acortó mientras se enviaba.");

            _hash.AppendData(buffer[..leidos]);
            Leidos += leidos;
            alLeer(leidos);
            return leidos;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _hash.Dispose();
            base.Dispose(disposing);
        }
    }

    // Escribe lo que llega en un archivo local a partir de 'desde' (el trozo de una bajada), con RandomAccess en su posición,
    // en cuanto llega, y calcula su sha256 sobre la marcha. Lo que pase de 'longitud' no se escribe (el archivo remoto creció:
    // HasExcedido, y el trozo no cuadra). 'alEscribir' recibe cada bloque escrito (el progreso).
    internal sealed class FlujoEscrituraLocal(SafeFileHandle archivo, long desde, long longitud, Action<int> alEscribir) : Stream
    {
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Escritos;

        public override long Position
        {
            get => Escritos;
            set => throw new NotSupportedException();
        }

        public long Escritos { get; private set; }

        public bool HasExcedido { get; private set; }

        public byte[] Sha256() => _hash.GetCurrentHash();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            long caben = longitud - Escritos;
            if (buffer.Length > caben)
            {
                HasExcedido = true;
                buffer = buffer[..(int)Math.Max(0, caben)];
            }

            if (buffer.IsEmpty)
                return;

            RandomAccess.Write(archivo, buffer, desde + Escritos);
            _hash.AppendData(buffer);
            Escritos += buffer.Length;
            alEscribir(buffer.Length);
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
                _hash.Dispose();
            base.Dispose(disposing);
        }
    }
}
