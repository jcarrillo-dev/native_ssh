namespace NativeSsh.Buffers
{
    // Buffer temporal del pool de arrays fijados para usar con 'using' (Dispose por patrón, sin interfaz ni boxing). Vuelve
    // al pool puesto a cero: lleva el comando, lo tecleado o una página de la salida.
    public ref struct BufferAlquilado
    {
        private byte[]? _array;
        private readonly int _longitud;

        public BufferAlquilado(int longitud)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(longitud);
            _longitud = longitud;
            _array = longitud == 0 ? null : PoolFijado.Alquilar(longitud);
        }

        public readonly Span<byte> Span => _array is null ? [] : _array.AsSpan(0, _longitud);

        public void Dispose()
        {
            byte[]? array = _array;
            if (array is null)
                return;

            _array = null;
            PoolFijado.Devolver(array);
        }
    }
}
