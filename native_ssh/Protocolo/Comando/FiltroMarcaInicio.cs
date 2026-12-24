namespace NativeSsh.Protocolo.Comando
{
    // Recorta el stdout de un canal exec hasta la primera línea de inicio del programa, incluida (ConstructorComandoExec):
    // el prefijo de la marca, el nonce de la llamada (32 hexadecimales en minúsculas) y un salto de línea. Lo de delante es del
    // shell de login (un 'echo' del perfil, el eco del 'tee' de un perfil con '2>&1'), no del script. El filtro no conoce el
    // nonce: lo aprende de la línea (Nonce) y SesionShell comprueba que es el de la llamada. Opera sobre los bytes según
    // llegan, sin copiar los de detrás de la marca; de lo recortado guarda los últimos MaxRecortado bytes (solo si hubo algo
    // delante de la marca: lo normal es que no, sin copia ni memoria), para la línea partida entre lecturas y para:
    // - IsMarcaErroresDelante: lo recortado trae la marca de stderr con el nonce aprendido: un perfil con '2>&1' la manda a
    //   stdout justo antes de la de stdout, y SesionShell da el error de los errores mezclados con la salida. Con el
    //   nonce, un perfil que imprime el literal en su bienvenida no la imita;
    // - Recortado: sin la marca, lo último que llegó (un perfil que cruza las salidas manda allí la de stderr; SesionShell la
    //   busca con el nonce y nunca lo muestra).
    // Los prefijos no se confunden: tras '__NS_EXEC_' la de stderr sigue con 'ERR_' y la de fin con 'FIN_', mayúsculas que no
    // son hexadecimales en minúsculas. Tras la marca deja pasar todo tal cual (el resto del flujo es del script).
    // Uno por flujo y por canal; no es seguro entre hilos.
    public struct FiltroMarcaInicio
    {
        // Lo que se guarda de lo recortado: la marca de stderr del programa va justo delante de la de stdout; más atrás solo hay
        // ruido del perfil.
        public const int MaxRecortado = 4096;

        private static int LongitudLinea => ConstructorComandoExec.LongitudLineaInicio;

        private byte[]? _previo;
        private int _previoLongitud;

        public bool IsMarcaVista { readonly get; private set; }

        public bool IsMarcaErroresDelante { readonly get; private set; }

        // El nonce de la línea de inicio vista (null si aún no ha llegado).
        public string? Nonce { readonly get; private set; }

        // Sin la marca, los últimos bytes recortados (vacío si nada o si la marca llegó).
        public readonly ReadOnlySpan<byte> Recortado => IsMarcaVista || _previo is null ? [] : _previo.AsSpan(0, _previoLongitud);

        // Lo guardado de lo recortado, a cero: lo llama quien usa el filtro al terminar de leer (tras copiar Recortado si lo
        // necesita). Es lo que escribió el shell de login delante de la marca, o todo stdout si la marca no llegó.
        public void Borrar()
        {
            if (_previo is not null)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(_previo);
            _previoLongitud = 0;
        }

        // Desde dónde es del script 'bloque' (bloque.Length si nada: aún no ha llegado la marca entera).
        public int Filtrar(ReadOnlySpan<byte> bloque)
        {
            if (IsMarcaVista)
                return 0;

            // La línea partida entre lo guardado y este bloque.
            if (_previoLongitud > 0)
            {
                Span<byte> union = stackalloc byte[2 * ConstructorComandoExec.LongitudLineaInicio];
                int deAntes = Math.Min(_previoLongitud, LongitudLinea - 1);
                int tomados = Math.Min(bloque.Length, LongitudLinea - 1);
                _previo.AsSpan(_previoLongitud - deAntes, deAntes).CopyTo(union);
                bloque[..tomados].CopyTo(union[deAntes..]);
                int enUnion = BuscarLinea(union[..(deAntes + tomados)]);
                if (enUnion >= 0)
                {
                    int finEnBloque = enUnion + LongitudLinea - deAntes;
                    Aprender(union.Slice(enUnion, LongitudLinea));
                    BuscarMarcaErrores(_previo.AsSpan(0, _previoLongitud - deAntes + enUnion), []);
                    return finEnBloque;
                }
            }

            int posicion = BuscarLinea(bloque);
            if (posicion >= 0)
            {
                Aprender(bloque.Slice(posicion, LongitudLinea));
                BuscarMarcaErrores(_previo is null ? [] : _previo.AsSpan(0, _previoLongitud), bloque[..posicion]);
                return posicion + LongitudLinea;
            }

            Guardar(bloque);
            return bloque.Length;
        }

        private void Aprender(ReadOnlySpan<byte> linea)
        {
            IsMarcaVista = true;
            Nonce = System.Text.Encoding.ASCII.GetString(linea.Slice(ConstructorComandoExec.PrefijoMarcaInicio.Length, ConstructorComandoExec.LongitudNonce));
        }

        // La marca de stderr con el nonce aprendido en lo recortado: 'antes' (lo guardado) seguido de 'despues' (lo de este
        // bloque delante de la marca), también partida entre los dos.
        private void BuscarMarcaErrores(ReadOnlySpan<byte> antes, ReadOnlySpan<byte> despues)
        {
            if (ConstructorComandoExec.IsMarcaErroresEnSalida(antes, Nonce!) || ConstructorComandoExec.IsMarcaErroresEnSalida(despues, Nonce!))
            {
                IsMarcaErroresDelante = true;
                return;
            }

            const int Marca = 14 + ConstructorComandoExec.LongitudNonce;
            Span<byte> union = stackalloc byte[2 * Marca];
            int deAntes = Math.Min(antes.Length, Marca - 1);
            int tomados = Math.Min(despues.Length, Marca - 1);
            antes[^deAntes..].CopyTo(union);
            despues[..tomados].CopyTo(union[deAntes..]);
            IsMarcaErroresDelante = ConstructorComandoExec.IsMarcaErroresEnSalida(union[..(deAntes + tomados)], Nonce!);
        }

        // Los últimos MaxRecortado bytes de lo recortado (lo guardado más este bloque).
        private void Guardar(ReadOnlySpan<byte> bloque)
        {
            _previo ??= new byte[MaxRecortado];
            if (bloque.Length >= MaxRecortado)
            {
                bloque[^MaxRecortado..].CopyTo(_previo);
                _previoLongitud = MaxRecortado;
                return;
            }

            int conservados = Math.Min(_previoLongitud, MaxRecortado - bloque.Length);
            _previo.AsSpan(_previoLongitud - conservados, conservados).CopyTo(_previo);
            bloque.CopyTo(_previo.AsSpan(conservados));
            _previoLongitud = conservados + bloque.Length;
        }

        // La primera línea entera de inicio (prefijo, 32 hexadecimales en minúsculas y '\n') en 'texto'; -1 si no hay.
        internal static int BuscarLinea(ReadOnlySpan<byte> texto)
        {
            ReadOnlySpan<byte> prefijo = ConstructorComandoExec.PrefijoMarcaInicio;
            int desde = 0;
            while (desde <= texto.Length - LongitudLinea)
            {
                int relativa = texto[desde..].IndexOf(prefijo);
                if (relativa < 0)
                    return -1;

                int posicion = desde + relativa;
                if (posicion > texto.Length - LongitudLinea)
                    return -1;
                if (ConstructorComandoExec.IsLineaNonce(texto.Slice(posicion + prefijo.Length, ConstructorComandoExec.LongitudNonce + 1)))
                    return posicion;

                desde = posicion + 1;
            }

            return -1;
        }
    }
}
