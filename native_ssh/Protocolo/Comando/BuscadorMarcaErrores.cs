namespace NativeSsh.Protocolo.Comando
{
    // Busca la marca de stderr de una llamada (ConstructorComandoExec: prefijo y nonce) en un stdout que llega por bloques y no
    // se guarda (la bajada por canales exec, CanalExecSshNet.Recibir): un perfil que repite stderr en stdout la mete en lo
    // bajado. La marca puede llegar partida entre bloques: guarda los últimos bytes de lo anterior (como mucho
    // su longitud menos uno). Una vez vista, deja de buscar. Uno por flujo y por canal; no es seguro entre hilos.
    public sealed class BuscadorMarcaErrores
    {
        private readonly byte[] _marca;
        private readonly byte[] _cola;
        private int _colaLongitud;

        public BuscadorMarcaErrores(string nonce)
        {
            _marca = new byte[ConstructorComandoExec.PrefijoMarcaErrores.Length + ConstructorComandoExec.LongitudNonce];
            ConstructorComandoExec.PrefijoMarcaErrores.CopyTo(_marca);
            _ = System.Text.Encoding.ASCII.GetBytes(nonce, _marca.AsSpan(ConstructorComandoExec.PrefijoMarcaErrores.Length));
            _cola = new byte[_marca.Length - 1];
        }

        public bool IsVista { get; private set; }

        public void Buscar(ReadOnlySpan<byte> bloque)
        {
            if (IsVista || bloque.IsEmpty)
                return;

            if (_colaLongitud > 0)
            {
                Span<byte> union = stackalloc byte[2 * 64];
                int tomados = Math.Min(bloque.Length, _cola.Length);
                _cola.AsSpan(0, _colaLongitud).CopyTo(union);
                bloque[..tomados].CopyTo(union[_colaLongitud..]);
                if (union[..(_colaLongitud + tomados)].IndexOf(_marca) >= 0)
                {
                    IsVista = true;
                    return;
                }
            }

            if (bloque.IndexOf(_marca) >= 0)
            {
                IsVista = true;
                return;
            }

            if (bloque.Length >= _cola.Length)
            {
                bloque[^_cola.Length..].CopyTo(_cola);
                _colaLongitud = _cola.Length;
                return;
            }

            int conservados = Math.Min(_colaLongitud, _cola.Length - bloque.Length);
            _cola.AsSpan(_colaLongitud - conservados, conservados).CopyTo(_cola);
            bloque.CopyTo(_cola.AsSpan(conservados));
            _colaLongitud = conservados + bloque.Length;
        }
    }
}
