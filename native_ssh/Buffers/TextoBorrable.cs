namespace NativeSsh.Buffers
{
    // Texto de un archivo (lo que lee ssh_replace_file_content y lo que resulta de editarlo) en un array fijado del pool que
    // vuelve a él puesto a cero (PoolFijado: el recolector no lo mueve mientras tiene datos y por encima de su tope se suelta
    // ya a cero). Un string no se puede borrar y quedaba en el montón, en claro, hasta que el recolector lo pisara.
    internal sealed class TextoBorrable : IDisposable
    {
        private char[]? _array;

        public TextoBorrable(int longitud)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(longitud);
            Longitud = longitud;
            _array = PoolFijado.AlquilarCaracteres(Math.Max(1, longitud));
        }

        public int Longitud { get; }

        public Span<char> Span => (_array ?? throw new ObjectDisposedException(nameof(TextoBorrable))).AsSpan(0, Longitud);

        // Los tres tramos seguidos.
        public static TextoBorrable Unir(ReadOnlySpan<char> a, ReadOnlySpan<char> b, ReadOnlySpan<char> c)
        {
            TextoBorrable texto = new(a.Length + b.Length + c.Length);
            Span<char> destino = texto.Span;
            a.CopyTo(destino);
            b.CopyTo(destino[a.Length..]);
            c.CopyTo(destino[(a.Length + b.Length)..]);
            return texto;
        }

        public void Dispose()
        {
            char[]? array = _array;
            if (array is null)
                return;

            _array = null;
            PoolFijado.DevolverCaracteres(array);
        }
    }
}
