using System.Security.Cryptography;
using NativeSsh.Buffers;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Protocolo.Salida
{
    public enum ResultadoMarcadorEnum
    {
        Completa,
        Incompleta,
        Invalida
    }

    // Busca las marcas del protocolo en un flujo troceado (ConstructorComando) y las quita de la salida. Cada byte se examina
    // una vez más como mucho: solo se retienen los bytes finales que todavía pueden ser el principio de una marca. Todas son
    // "__NS" + una letra + "_" + 32 hexadecimales y terminan en "__" y un salto de línea, que también se quita:
    // - X, el marcador final del envío esperado ("__NSX_<id>_<código>__", con un recuento opcional "_<n>" antes del "__" en
    //   la línea de inicialización, MarcadorFin): termina la espera. El de un envío ignorado (el comando interrumpido, durante
    //   su recuperación, y el que este ignoraba si aún no había empezado) se quita sin terminarla.
    // - S, la marca de inicio del envío esperado ("__NSS_<id>__", o "__NSS_<id>_<código>__" si no se ejecutó, con la causa):
    //   desde ella la petición admite ssh_input (IsInicioVisto). Solo la primera. La del envío ignorado (el interrumpido antes
    //   de que llegara la suya) se quita una vez, sin contar como inicio del esperado.
    // - N, el recuento de lo tecleado que descartó la cola del envío anterior (idRecuento) o la red del prompt (id de ceros),
    //   "__NSN_<id>_<n>__": solo antes de la marca de inicio (lo que imprima el comando después es salida suya). La
    //   recuperación de un envío interrumpido antes de su marca de inicio sigue esperando el recuento que esperaba él
    //   (ReiniciarTrasInterrupcion): llega después del Ctrl+C.
    // - R, la marca de la red al volver al prompt ("__NSR_<idRed>__"): con la marca de inicio vista y sin el marcador final,
    //   bash abandonó la línea del comando (termina la espera con MarcadorFin.CodigoLineaAbandonada). Tras interrumpirlo, detrás de
    //   su marca de inicio, dice que la orden ya no lee el terminal (IsTerminalLibre). En otro momento es la vuelta al prompt de otro
    //   envío: se quita sin más.
    // Lo demás que empiece como una marca (otro id, otra letra, un formato roto) es salida y pasa tal cual.
    // No es seguro entre hilos: SesionShell lo usa siempre bajo su candado de proceso.
    public sealed class EscanerMarcador
    {
        private readonly byte[] _ventana;
        private readonly byte[] _idEsperado = new byte[MarcadorFin.LongitudId];
        private readonly byte[] _idIgnorado = new byte[MarcadorFin.LongitudId];
        private readonly byte[] _idIgnoradoHeredado = new byte[MarcadorFin.LongitudId];
        private readonly byte[] _idRecuento = new byte[MarcadorFin.LongitudId];
        private readonly byte[] _idRed = new byte[MarcadorFin.LongitudId];
        private readonly int _tamanoMaximoBloque;
        private int _pendientes;
        // De lo retenido, cuántos bytes de delante llegaron sin nadie que esperara: si resulta que no eran una marca, se tiran.
        private int _pendientesAjenos;
        private bool _hasIdIgnorado;
        private bool _hasIdIgnoradoHeredado;
        private bool _isInicioIgnoradoPendiente;
        private bool _isInterrupcion;
        // Las marcas de la red desde Reiniciar.
        private int _vueltasAlPrompt;
        private bool _hasIdRecuento;
        private bool _hasIdRed;
        private bool _isSaltarSaltoLinea;

        public EscanerMarcador(int tamanoMaximoBloque)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(tamanoMaximoBloque, 1);
            _tamanoMaximoBloque = tamanoMaximoBloque;
            // Fijada: por ella pasa cada bloque de la salida del terminal y vive lo que la sesión; sin fijar, el recolector la
            // movía en sus primeras recolecciones, con el bloque dentro, y la copia vieja se quedaba sin borrar (PoolFijado).
            _ventana = GC.AllocateArray<byte>(tamanoMaximoBloque + MarcadorFin.MaxLongitud, pinned: true);
        }

        public bool IsActivo { get; private set; }

        // Las de los recuentos que llegaron antes de la marca de inicio del envío esperado (y las del recuento opcional de los
        // marcadores finales, el esperado y los ignorados) desde Reiniciar.
        public int LineasDescartadas { get; private set; }

        // Se vio la marca de inicio del envío esperado (desde Reiniciar).
        public bool IsInicioVisto { get; private set; }

        // El código de la marca de inicio: 0 si el comando se ejecuta; si no, la causa (MarcadorFin). null sin marca de inicio.
        public int? CodigoInicio { get; private set; }

        // En una interrupción (desde ReiniciarTrasInterrupcion), llegó el marcador final del envío interrumpido: su orden acabó.
        public bool IsFinInterrumpidoVisto { get; private set; }

        // Ese marcador lleva MarcadorFin.CodigoShellAnidado: lo imprimió una cola que no cuelga del shell de la sesión. O la lanzó otro
        // shell, y lo que se escribiera detrás lo ejecutaría él, o es la de este, huérfana (el Ctrl+C cayó al lanzarla). Lo dice la
        // marca de la red, que solo imprime el shell de la sesión.
        public bool IsFinDeOtroShell { get; private set; }

        // Desde aquí, lo que se escriba no lo lee la orden interrumpida: acabó y quien lee es su cola, o bash abandonó su línea y quien lee
        // es la red. Lo segundo lo dice la marca de la red detrás de la de inicio de ese envío o, sin ella, la segunda desde que se
        // envió: la primera es la que imprime cada envío antes de que bash lea su línea, y puede llegar después del Ctrl+C con la orden
        // aún por empezar.
        public bool IsTerminalLibre { get; private set; }

        // idIgnorado: el envío cuyo marcador (y su marca de inicio, una vez) se descarta sin emitirlo: una recuperación
        // reenviada (la de un comando interrumpido la fija ReiniciarTrasInterrupcion). idRecuento: el del último envío con
        // cola de este shell, cuyo recuento llega delante de este. idRed: el de la red del prompt de este shell (null antes de
        // fijarla).
        public void Reiniciar(Guid id, Guid? idIgnorado = null, Guid? idRecuento = null, Guid? idRed = null)
        {
            LineasDescartadas = 0;
            IsInicioVisto = false;
            CodigoInicio = null;
            IsFinInterrumpidoVisto = false;
            IsFinDeOtroShell = false;
            IsTerminalLibre = false;
            _isInterrupcion = false;
            // La segunda línea de una recuperación reenviada da una vuelta de más.
            _vueltasAlPrompt = idIgnorado is null ? 0 : -1;
            _ = id.TryFormat(_idEsperado, out _, "N");
            _hasIdIgnorado = Fijar(idIgnorado, _idIgnorado);
            _isInicioIgnoradoPendiente = _hasIdIgnorado;
            _hasIdIgnoradoHeredado = false;
            _hasIdRecuento = Fijar(idRecuento, _idRecuento);
            _hasIdRed = Fijar(idRed, _idRed);
            IsActivo = true;
        }

        // La recuperación del envío 'idInterrumpido' (el esperado hasta ahora), que pasa a ignorarse: se espera el marcador de
        // 'idRecuperacion' con la misma red y conservando las líneas descartadas ya contadas (el recuento de la cola anterior
        // pudo llegar antes que el Ctrl+C). Si su marca de inicio no había llegado, lo que el shell imprimió de ese envío puede
        // llegar todavía, ya tras el Ctrl+C, y se sigue reconociendo como del protocolo: el recuento de la cola anterior que él
        // esperaba (se suma), el marcador del envío que él ignoraba (una recuperación reenviada) y su propia marca de inicio
        // (se quitan). Si ya había llegado, todo eso llegó antes que ella: solo se ignoran sus marcas.
        public void ReiniciarTrasInterrupcion(Guid idRecuperacion, Guid idInterrumpido)
        {
            Span<byte> interrumpido = stackalloc byte[MarcadorFin.LongitudId];
            _ = idInterrumpido.TryFormat(interrumpido, out _, "N");
            bool isPendiente = !IsInicioVisto && interrumpido.SequenceEqual(_idEsperado);
            _hasIdIgnoradoHeredado = isPendiente && _hasIdIgnorado;
            if (_hasIdIgnoradoHeredado)
                _idIgnorado.CopyTo(_idIgnoradoHeredado);
            interrumpido.CopyTo(_idIgnorado);
            _hasIdIgnorado = true;
            _isInicioIgnoradoPendiente = isPendiente;
            _hasIdRecuento &= isPendiente;
            IsInicioVisto = false;
            CodigoInicio = null;
            IsFinInterrumpidoVisto = false;
            IsFinDeOtroShell = false;
            IsTerminalLibre = false;
            _isInterrupcion = true;
            _ = idRecuperacion.TryFormat(_idEsperado, out _, "N");
            IsActivo = true;
        }

        private static bool Fijar(Guid? id, byte[] destino)
        {
            if (id is not { } valor)
                return false;

            _ = valor.TryFormat(destino, out _, "N");
            return true;
        }

        public void Desactivar()
        {
            IsActivo = false;
            CryptographicOperations.ZeroMemory(_ventana.AsSpan(0, _pendientes));
            _pendientes = 0;
            _pendientesAjenos = 0;
            _isSaltarSaltoLinea = false;
        }

        // La ventana vive lo que la sesión y por ella pasa toda la salida del terminal (el archivo en base64 de la lectura de
        // ssh_replace_file_content, lo que imprime un comando): tras cada bloque solo conserva los bytes retenidos (el
        // principio de una posible marca) y lo demás vuelve a cero. Antes, un bloque más corto que el anterior dejaba la cola
        // del anterior hasta que otro la pisara (medido: una copia del base64 de un archivo tras su reemplazo).
        public bool Procesar(ReadOnlySpan<byte> bloque, IDestinoSalida? salida, out int codigo)
        {
            int usados = _pendientes + bloque.Length;
            try
            {
                return ProcesarBloque(bloque, salida, out codigo);
            }
            finally
            {
                if (usados <= _ventana.Length && usados > _pendientes)
                    CryptographicOperations.ZeroMemory(_ventana.AsSpan(_pendientes, usados - _pendientes));
            }
        }

        private bool ProcesarBloque(ReadOnlySpan<byte> bloque, IDestinoSalida? salida, out int codigo)
        {
            codigo = 0;
            if (bloque.Length > _tamanoMaximoBloque)
                throw new ArgumentOutOfRangeException(nameof(bloque), "El bloque supera el tamaño máximo del escáner.");

            if (_isSaltarSaltoLinea && !bloque.IsEmpty)
            {
                _isSaltarSaltoLinea = false;
                if (bloque[0] == (byte)'\n')
                    bloque = bloque[1..];
            }

            if (bloque.IsEmpty)
                return false;

            // Sin nadie que espere (entre un envío y el siguiente), lo que llega se descarta, pero una marca cortada al final del bloque
            // se retiene igual: su resto puede llegar con el envío siguiente ya esperado, y saldría como texto en su salida.
            if (!IsActivo)
                salida = null;
            bool isCompleta = false;
            int ajenos = _pendientesAjenos;
            bloque.CopyTo(_ventana.AsSpan(_pendientes));
            Span<byte> ventana = _ventana.AsSpan(0, _pendientes + bloque.Length);
            _pendientes = 0;
            int emitido = 0;
            int busqueda = 0;
            while (true)
            {
                int relativo = ventana[busqueda..].IndexOf(MarcadorFin.Prefijo);
                if (relativo < 0)
                    break;

                int inicio = busqueda + relativo;
                ResultadoMarcadorEnum resultado = Analizar(ventana[inicio..], out byte tipo, out int codigoLeido, out int recuento, out int longitud);
                if (resultado == ResultadoMarcadorEnum.Incompleta)
                {
                    Emitir(salida, ventana[emitido..inicio], ajenos - emitido);
                    Retener(ventana[inicio..], ajenos - inicio);
                    return isCompleta;
                }

                if (resultado == ResultadoMarcadorEnum.Invalida)
                {
                    busqueda = inicio + 1;
                    continue;
                }

                Span<byte> id = ventana.Slice(inicio + MarcadorFin.LongitudCabecera, MarcadorFin.LongitudId);
                AccionEnum accion = IsActivo ? Decidir(tipo, id, codigoLeido, recuento) : AccionEnum.Quitar;
                if (accion == AccionEnum.Texto)
                {
                    busqueda = inicio + 1;
                    continue;
                }

                Emitir(salida, ventana[emitido..inicio], ajenos - emitido);
                if (accion is AccionEnum.Final or AccionEnum.Abandonada)
                {
                    IsActivo = false;
                    isCompleta = true;
                    salida = null;
                    codigo = accion == AccionEnum.Final ? codigoLeido : MarcadorFin.CodigoLineaAbandonada;
                }

                emitido = inicio + longitud;
                if (emitido == ventana.Length)
                    _isSaltarSaltoLinea = true;
                else if (ventana[emitido] == (byte)'\n')
                    emitido++;
                busqueda = emitido;
            }

            int retenidos = LongitudPrefijoFinal(ventana[emitido..]);
            Emitir(salida, ventana[emitido..^retenidos], ajenos - emitido);
            Retener(ventana[^retenidos..], ajenos - (ventana.Length - retenidos));
            return isCompleta;
        }

        private enum AccionEnum
        {
            Texto,
            Quitar,
            Final,
            Abandonada
        }

        // Qué hacer con una marca bien formada según su letra, su id y el estado.
        private AccionEnum Decidir(byte tipo, ReadOnlySpan<byte> id, int codigo, int recuento)
        {
            bool isEsperado = id.SequenceEqual(_idEsperado);
            bool isIgnorado = _hasIdIgnorado && id.SequenceEqual(_idIgnorado);
            bool isHeredado = _hasIdIgnoradoHeredado && id.SequenceEqual(_idIgnoradoHeredado);
            switch (tipo)
            {
                case (byte)'X' when isEsperado:
                    Sumar(recuento);
                    return AccionEnum.Final;
                case (byte)'X' when isIgnorado || isHeredado:
                    Sumar(recuento);
                    if (_isInterrupcion && isIgnorado)
                    {
                        IsFinInterrumpidoVisto = true;
                        IsFinDeOtroShell = codigo == MarcadorFin.CodigoShellAnidado;
                        IsTerminalLibre |= !IsFinDeOtroShell;
                    }

                    return AccionEnum.Quitar;
                case (byte)'S' when isEsperado && !IsInicioVisto:
                    IsInicioVisto = true;
                    CodigoInicio = codigo;
                    return AccionEnum.Quitar;
                case (byte)'S' when isIgnorado && _isInicioIgnoradoPendiente:
                    _isInicioIgnoradoPendiente = false;
                    return AccionEnum.Quitar;
                case (byte)'N' when !IsInicioVisto && ((_hasIdRecuento && id.SequenceEqual(_idRecuento)) || id.SequenceEqual(MarcadorFin.IdCeros) || isIgnorado || isHeredado):
                    Sumar(recuento);
                    return AccionEnum.Quitar;
                case (byte)'R' when _hasIdRed && id.SequenceEqual(_idRed):
                    _vueltasAlPrompt++;
                    IsTerminalLibre |= _isInterrupcion && (!_isInicioIgnoradoPendiente || _vueltasAlPrompt > 1);
                    return IsInicioVisto ? AccionEnum.Abandonada : AccionEnum.Quitar;
                default:
                    return AccionEnum.Texto;
            }
        }

        private void Sumar(int recuento) => LineasDescartadas = (int)Math.Min((long)LineasDescartadas + recuento, MarcadorFin.MaxLineasDescartadas);

        // Una marca desde el principio de 'datos' ("__NS" + letra + "_" + id...): su letra, su código (X, y S con causa), su
        // recuento (N, y el opcional de X) y su longitud sin el salto de línea.
        public static ResultadoMarcadorEnum Analizar(ReadOnlySpan<byte> datos, out byte tipo, out int codigo, out int recuento, out int longitud)
        {
            tipo = 0;
            codigo = 0;
            recuento = 0;
            longitud = 0;
            ReadOnlySpan<byte> prefijo = MarcadorFin.Prefijo;
            if (datos.Length <= prefijo.Length)
                return ResultadoMarcadorEnum.Incompleta;

            tipo = datos[prefijo.Length];
            if (tipo is not ((byte)'X' or (byte)'S' or (byte)'N' or (byte)'R'))
                return ResultadoMarcadorEnum.Invalida;

            int i = prefijo.Length + 1;
            if (i >= datos.Length)
                return ResultadoMarcadorEnum.Incompleta;
            if (datos[i++] != (byte)'_')
                return ResultadoMarcadorEnum.Invalida;

            int finId = i + MarcadorFin.LongitudId;
            for (; i < finId; i++)
            {
                if (i >= datos.Length)
                    return ResultadoMarcadorEnum.Incompleta;
                if (!char.IsAsciiHexDigitLower((char)datos[i]))
                    return ResultadoMarcadorEnum.Invalida;
            }

            if (i >= datos.Length)
                return ResultadoMarcadorEnum.Incompleta;
            if (datos[i++] != (byte)'_')
                return ResultadoMarcadorEnum.Invalida;
            if (i >= datos.Length)
                return ResultadoMarcadorEnum.Incompleta;

            // R, y S sin causa: "__" justo tras el id.
            if (datos[i] == (byte)'_')
            {
                if (tipo is not ((byte)'R' or (byte)'S'))
                    return ResultadoMarcadorEnum.Invalida;
                longitud = i + 1;
                return ResultadoMarcadorEnum.Completa;
            }

            if (tipo == (byte)'R')
                return ResultadoMarcadorEnum.Invalida;

            int maxDigitos = tipo == (byte)'N' ? MarcadorFin.MaxDigitosDescartadas : MarcadorFin.MaxDigitosCodigo;
            ResultadoMarcadorEnum resultado = LeerNumero(datos, ref i, maxDigitos, out int numero);
            if (resultado != ResultadoMarcadorEnum.Completa)
                return resultado;
            if (tipo == (byte)'N')
                recuento = numero;
            else
                codigo = numero;
            if (datos[i++] != (byte)'_')
                return ResultadoMarcadorEnum.Invalida;
            if (i >= datos.Length)
                return ResultadoMarcadorEnum.Incompleta;

            // Recuento opcional del marcador final: "_<n>" antes del "__" (la línea de inicialización).
            if (tipo == (byte)'X' && char.IsAsciiDigit((char)datos[i]))
            {
                resultado = LeerNumero(datos, ref i, MarcadorFin.MaxDigitosDescartadas, out recuento);
                if (resultado != ResultadoMarcadorEnum.Completa)
                    return resultado;
                if (datos[i++] != (byte)'_')
                    return ResultadoMarcadorEnum.Invalida;
                if (i >= datos.Length)
                    return ResultadoMarcadorEnum.Incompleta;
            }

            if (datos[i] != (byte)'_')
                return ResultadoMarcadorEnum.Invalida;

            longitud = i + 1;
            return ResultadoMarcadorEnum.Completa;
        }

        // Número decimal de 1 a 'maxDigitos' cifras desde 'i'; Completa deja 'i' en el primer byte que no es cifra (existe).
        private static ResultadoMarcadorEnum LeerNumero(ReadOnlySpan<byte> datos, ref int i, int maxDigitos, out int valor)
        {
            valor = 0;
            int digitos = 0;
            while (true)
            {
                if (i >= datos.Length)
                    return ResultadoMarcadorEnum.Incompleta;

                byte actual = datos[i];
                if (!char.IsAsciiDigit((char)actual))
                    return digitos == 0 ? ResultadoMarcadorEnum.Invalida : ResultadoMarcadorEnum.Completa;
                if (++digitos > maxDigitos)
                    return ResultadoMarcadorEnum.Invalida;

                valor = (valor * 10) + (actual - '0');
                i++;
            }
        }

        // Sufijo más largo (hasta la longitud del prefijo común, "__NS", más la letra y el "_") que puede ser el principio de
        // una marca.
        private static int LongitudPrefijoFinal(ReadOnlySpan<byte> datos)
        {
            ReadOnlySpan<byte> prefijo = MarcadorFin.Prefijo;
            for (int k = Math.Min(prefijo.Length + 1, datos.Length); k > 0; k--)
            {
                ReadOnlySpan<byte> sufijo = datos[^k..];
                if (k <= prefijo.Length ? sufijo.SequenceEqual(prefijo[..k]) : sufijo[..prefijo.Length].SequenceEqual(prefijo) && sufijo[prefijo.Length] is (byte)'X' or (byte)'S' or (byte)'N' or (byte)'R')
                    return k;
            }

            return 0;
        }

        // Los 'ajenos' primeros bytes de 'datos' (0 o menos: ninguno) llegaron sin nadie que esperara: no salen.
        private static void Emitir(IDestinoSalida? salida, ReadOnlySpan<byte> datos, int ajenos)
        {
            if (Math.Max(ajenos, 0) < datos.Length)
                salida?.Escribir(datos[Math.Max(ajenos, 0)..]);
        }

        private void Retener(ReadOnlySpan<byte> datos, int ajenos)
        {
            datos.CopyTo(_ventana);
            _pendientes = datos.Length;
            _pendientesAjenos = IsActivo ? Math.Clamp(ajenos, 0, datos.Length) : datos.Length;
        }
    }
}
