using System.Security.Cryptography;

namespace NativeSsh.Buffers
{
    public readonly record struct LecturaSalida(long Desde, int Copiados, long Fin, bool HasDatosDescartados)
    {
        // Dónde iba lo escrito cuando native_ssh mandó un Ctrl+C a esta salida (BufferSalida.MarcarInterrupcion); null si no lo
        // mandó.
        public long? Interrupcion { get; init; }

        // Detrás del último byte escrito que no es un salto de línea ('\n' o '\r'): lo de detrás, hasta el final, son saltos.
        public long FinSinSaltos { get; init; }

        // La salida ya se selló (BufferSalida.Sellar): lo que tapa ya está en sus tramos, y no hace falta buscar nada.
        public bool IsSellada { get; init; }

        // Ya sellada, lo que medía entonces el secreto más largo de la sesión; 0 sin sellar.
        public int MaxSecretoSellado { get; init; }

        // Dónde empieza lo que la salida conserva: lo de delante lo soltó su tope (0 si no soltó nada).
        public long InicioRetenido { get; init; }

        // La salida entera ya se había descartado al leerla (BufferSalida.Liberar), tuviera algo o no. HasDatosDescartados no lo
        // distingue: con algo escrito dice lo mismo que de un principio que pasó del tope y, sin nada, que llegó entera.
        public bool IsLiberada { get; init; }
    }

    // Salida de una petición en segmentos del pool con offsets absolutos.
    // Un escritor (bomba de lectura) y varios lectores (herramientas MCP): todo pasa por el candado.
    //
    // Secretos (ssh_input con secreto=true, RegistrarSecreto): toda aparición literal de sus bytes en lo que se escribe
    // después (el eco del terminal, un programa que lo imprime) queda tapada dentro de Escribir, antes de que ningún lector la
    // vea: se apunta como tramo tapado y, si la salida no lleva los secretos de una sesión, se rellena con '*' byte a byte; con
    // la misma longitud, las posiciones (desdeByte, siguienteByte) no cambian. Lo que al final
    // de lo escrito podría ser el principio de un secreto (el eco llega carácter a carácter) se retiene: Longitud y Leer no
    // lo cuentan hasta que la escritura siguiente lo aclara. Al cerrar la salida (la petición terminó, Cerrar) lo retenido
    // ya no se completará y se enmascara (lado seguro: si el final de la salida coincide por casualidad con el principio de
    // un secreto, sale con '*'). La búsqueda y lo retenido se deciden sobre los bytes originales, no sobre los ya
    // enmascarados: desde el primer secreto se guardan aparte los últimos bytes tal como llegaron (_colaOriginal: al menos
    // MinBytesColaOriginal y al menos el secreto más largo - 1), para que una aparición solapada con otra ya tapada y
    // repartida entre dos escrituras se encuentre entera, también la de un secreto registrado después (su principio pudo
    // quedar tapado por otro más corto). La búsqueda solo mira los últimos (máximo - 1) de esos bytes. El resultado es el
    // mismo que enmascarar el flujo completo de una vez. Lo ya legible no se vuelve a retener (un secreto registrado a mitad
    // de la salida no hace retroceder Longitud). Limitación: un secreto de más de MinBytesColaOriginal + 1 bytes registrado
    // después de que otro se enmascarara puede no encontrarse si su principio llegó antes y quedó tapado (la cola se amplía
    // con lo que queda en el búfer, que puede estar ya enmascarado). Solo se reconocen los bytes UTF-8 tal cual: un eco
    // transformado (^X de ECHOCTL, secuencias intercaladas por un readline, un programa que lo imprime alterado) no.
    // Las copias de los secretos y la cola original (que puede llevar el eco en claro) van en arrays fijados (el recolector
    // no los mueve: no quedan copias viejas al compactar) y se ponen a cero al cerrar la salida, no al liberarla (la poda del
    // registro, hasta 30 min después): desde entonces no se guarda nada del secreto, y lo que aún llegue a esta salida (la
    // cola de un comando interrumpido, que sigue escribiendo hasta que se recupera el shell) se tapa entero con '*', porque
    // ya no se puede buscar el secreto en ello. Un secreto que se registra con la salida ya cerrada tampoco se guarda: tapa
    // igual todo lo que llegue después.
    // Secretos de la sesión (SecretosSesion, los de 4 bytes o más de cualquier ssh_input de la sesión, con sus formas de la
    // traza de set -x): la salida de un comando de ssh_exec los tapa igual, desde que se registran y aunque los enviara otra
    // petición (UsarSecretosSesion). Las salidas de las herramientas no: native_ssh las interpreta (un secreto de 4 bytes
    // aparece por casualidad en un base64 o en un sha256) y lo que de ellas llega al modelo se tapa al componerlo. Con ellos,
    // al cerrar la salida pasa lo mismo que con los propios: se olvida la cola y lo que llegue después se tapa entero.
    // Lo tapado queda apuntado por tramos (Leer con 'tapados'): el paginador pone en cada uno la marca de TapadoSecretos, para
    // que no se confunda con el contenido. Con los secretos de una sesión, mientras esta los guarde, los bytes se quedan como
    // llegaron (tapados solo por sus tramos): el paginador busca en ellos lo que la limpieza de la página recompone (un secreto
    // con una secuencia de terminal en medio), y con el corto de dos secretos relacionados ya cambiado por '*' el largo no se
    // reconocía y dejaba su resto. Se rellenan al sellar la salida (Sellar), justo antes de que la sesión libere sus secretos
    // (ssh_disconnect o el cierre del proceso): desde ahí la salida da lo mismo sin buscar nada y no guarda ningún secreto en
    // claro. Si la sesión los libera sin sellarla, lo que tiene y lo que llegue se tapa entero.
    public sealed class BufferSalida : IDestinoSalida
    {
        public const int TamanoSegmento = 16 * 1024;

        // Bytes originales que se guardan como mínimo desde el primer secreto (ver la cabecera): más que una línea del
        // terminal en modo canónico (4095), lo más largo que se suele teclear.
        public const int MinBytesColaOriginal = 4096;
        private const byte Mascara = (byte)'*';

        private readonly Lock _candado = new();
        private readonly List<byte[]> _segmentos = [];
        private readonly TimeProvider _reloj;
        private long _inicioAbsoluto;
        private long _finAbsoluto;
        private bool _isLiberado;
        private List<byte[]>? _secretos;
        private volatile bool _hasSecretos;
        private int _maxBytesSecreto;
        private bool _isTapadoTotal;
        private int _retenidos;
        private bool _isCerrado;
        private long? _interrupcion;
        private byte[]? _colaOriginal;
        private int _longitudColaOriginal;
        private SecretosSesion? _sesion;
        private bool _isSellado;
        private int _maxSecretoSellado;
        private long _finSinSaltos;

        // Los tramos tapados, en offsets absolutos: pares (inicio, fin) ordenados y sin solapes. Con más de MaxTramosTapados se
        // juntan los dos más antiguos (lo de en medio también sale como tapado: nunca al revés).
        private readonly List<long> _tapados = [];
        private const int MaxTramosTapados = 4096;

        // Las apariciones de los secretos de la sesión en una escritura (pares inicio, longitud): se reutiliza.
        private readonly List<int> _apariciones = [];

        public BufferSalida(int capacidadMaxima, TimeProvider reloj)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(capacidadMaxima, 1);
            CapacidadMaxima = capacidadMaxima;
            _reloj = reloj;
            UltimaEscritura = reloj.GetTimestamp();
        }

        // Lo que se conserva como mucho: lo anterior se descarta (Longitud sigue contando desde el principio).
        public int CapacidadMaxima { get; }

        // Lo que se puede leer: sin lo retenido por si es el principio de un secreto.
        public long Longitud
        {
            get
            {
                lock (_candado)
                    return FinVisible;
            }
        }

        private long FinVisible => _finAbsoluto - _retenidos;

        // Para las pruebas: todo lo que ha llegado a la salida, también lo retenido por si es el principio de un secreto y lo
        // descartado por el tope (Longitud no da lo retenido): lo que espera una prueba antes de leer lo que ya se escribió.
        internal long Recibidos
        {
            get
            {
                lock (_candado)
                    return _finAbsoluto;
            }
        }

        // true si alguna vez se registró un secreto (no vuelve a false al liberar): lo que no pasa por este búfer y puede
        // contenerlo (la vista previa de guardarSalida, leída del archivo) no se muestra.
        public bool HasSecretos => _hasSecretos;

        // Para las pruebas: cuántas copias de secretos guarda ahora.
        internal int SecretosRegistrados
        {
            get
            {
                lock (_candado)
                    return _secretos?.Count ?? 0;
            }
        }

        // Los secretos de la sesión: desde ahora también se tapan en esta salida (la de un comando de ssh_exec). Se fija una vez,
        // antes de que la petición entre en la cola.
        public void UsarSecretosSesion(SecretosSesion sesion)
        {
            lock (_candado)
                _sesion ??= sesion;
        }

        // Los de la sesión de la petición, para las herramientas que componen texto de su salida (null sin sesión).
        public SecretosSesion? SecretosDeSesion
        {
            get
            {
                lock (_candado)
                    return _sesion;
            }
        }


        // Desde ahora, toda aparición de 'secreto' en lo que se escriba se enmascara (ver la cabecera). Devuelve la copia
        // registrada (null si no se guardó ninguna), para quitarla con QuitarSecreto si la entrada al final no se envió.
        public RegistroSecreto? RegistrarSecreto(ReadOnlySpan<byte> secreto)
        {
            if (secreto.IsEmpty)
                return null;

            lock (_candado)
            {
                if (_isLiberado)
                    return null;

                _hasSecretos = true;
                if (_isCerrado)
                {
                    _isTapadoTotal = true;
                    return null;
                }

                byte[] copia = GC.AllocateArray<byte>(secreto.Length, pinned: true);
                secreto.CopyTo(copia);
                (_secretos ??= []).Add(copia);
                _hasSecretos = true;
                int capacidad = Math.Max(secreto.Length - 1, MinBytesColaOriginal);
                if (_colaOriginal is null || capacidad > _colaOriginal.Length)
                    AmpliarColaOriginal(capacidad, _finAbsoluto);
                _maxBytesSecreto = Math.Max(_maxBytesSecreto, secreto.Length);
                return new RegistroSecreto(copia);
            }
        }

        // La entrada de 'registro' no se envió (no puede tener eco): su copia sale de la lista y se pone a cero en el acto,
        // sin esperar a que se cierre la salida. Lo demás no cambia: ni los otros secretos ni HasSecretos, que no vuelve a
        // false aunque no quede ninguno (falla cerrado: lo que no pasa por este búfer, como la vista previa de guardarSalida,
        // se sigue ocultando, y un secreto que se registró una vez no se da por inexistente).
        public void QuitarSecreto(RegistroSecreto registro)
        {
            lock (_candado)
            {
                _ = _secretos?.Remove(registro.Copia);
                CryptographicOperations.ZeroMemory(registro.Copia);
            }
        }

        // La cola original pasa a guardar 'capacidad' bytes de los que terminan en 'hasta' (lo escrito antes de la escritura
        // en curso): los que ya tenía (originales) y, delante, los anteriores que queden en el búfer (antes del primer
        // secreto, originales; si no, pueden estar ya enmascarados).
        private void AmpliarColaOriginal(int capacidad, long hasta)
        {
            byte[] nueva = GC.AllocateArray<byte>(capacidad, pinned: true);
            int disponibles = (int)Math.Min(capacidad, hasta - _inicioAbsoluto);
            Copiar(hasta - disponibles, nueva.AsSpan(0, disponibles));
            if (_colaOriginal is not null)
            {
                int conocidos = Math.Min(_longitudColaOriginal, disponibles);
                _colaOriginal.AsSpan(_longitudColaOriginal - conocidos, conocidos).CopyTo(nueva.AsSpan(disponibles - conocidos));
                CryptographicOperations.ZeroMemory(_colaOriginal);
            }

            _colaOriginal = nueva;
            _longitudColaOriginal = disponibles;
        }

        // native_ssh manda un Ctrl+C al comando de esta salida (ssh_cancel, el plazo vencido, el de una herramienta): se anota dónde
        // va lo escrito, contando lo retenido. Lo que escribe detrás quien mata el programa (el salto de bash tras un trabajo muerto
        // por SIGINT, o lo que el programa dice al recibir la señal) suelta lo retenido, que ya no está al final, y Cerrar ya no
        // tiene nada que tapar: con este punto, la página tapa lo que en él podía ser el principio de un secreto
        // (PaginadorSalida). No se tapa aquí: si el programa ignora la señal y sigue con el resto del secreto, tiene que
        // reconocerse entero. Cuenta el primero.
        public void MarcarInterrupcion()
        {
            lock (_candado)
                _interrupcion ??= _finAbsoluto;
        }

        // La petición terminó: lo retenido ya no se completará y se tapa; lo que llegue después se tapa sin retener.
        public void Cerrar()
        {
            lock (_candado)
            {
                if (_isCerrado)
                    return;

                _isCerrado = true;
                if (_retenidos > 0 && !_isLiberado)
                    RellenarDesde(_finAbsoluto - _retenidos, _retenidos);
                _retenidos = 0;
                if (_secretos is not null || _colaOriginal is not null)
                    OlvidarSecretos();
            }
        }

        // Bajo _candado: los secretos y la cola original, a cero; desde aquí todo lo nuevo se tapa entero.
        private void OlvidarSecretos()
        {
            if (_secretos is not null)
                foreach (byte[] secreto in _secretos)
                    CryptographicOperations.ZeroMemory(secreto);
            _secretos = null;
            if (_colaOriginal is not null)
                CryptographicOperations.ZeroMemory(_colaOriginal);
            _colaOriginal = null;
            _longitudColaOriginal = 0;
            _isTapadoTotal = true;
        }

        public long UltimaEscritura
        {
            get
            {
                lock (_candado)
                    return field;
            }

            private set;
        }

        public void Escribir(ReadOnlySpan<byte> datos)
        {
            if (datos.IsEmpty)
                return;

            lock (_candado)
            {
                if (_isLiberado)
                    return;

                long inicioNuevos = _finAbsoluto;
                long finVisibleAnterior = FinVisible;
                ReadOnlySpan<byte> nuevos = datos;
                Anadir(datos);

                // La sesión liberó sus secretos sin sellar esta salida (se sella antes: solo si se liberaron por otro camino): lo
                // que tiene y lo que llegue ya no se puede buscar, y se tapa entero (ante la duda, tapado).
                if (!_isSellado && _sesion is { HasRegistrado: true, IsLiberado: true })
                    SellarEntera();

                // Con la salida ya cerrada y secretos en la sesión, lo que llegue (la cola de un comando interrumpido) no se puede
                // retener: se tapa entero. Ya sellada, también.
                if (!_isTapadoTotal && _isCerrado && _sesion?.IsActivo == true)
                    _isTapadoTotal = true;

                if (_isTapadoTotal)
                    RellenarDesde(inicioNuevos, nuevos.Length);
                else if (_secretos is not null || _sesion?.IsActivo == true)
                    EnmascararSecretos(nuevos, inicioNuevos, finVisibleAnterior);

                Descartar();
            }
        }

        // Un texto de native_ssh con lo que cita del servidor ya tapado (el resultado de una transferencia:
        // Peticion.TryFinalizarConTexto), tal cual también con la salida sellada, que tapa entero lo demás que llegue.
        internal void EscribirPropio(ReadOnlySpan<byte> datos)
        {
            if (datos.IsEmpty)
                return;

            lock (_candado)
            {
                if (_isLiberado)
                    return;

                Anadir(datos);
                Descartar();
            }
        }

        // Bajo _candado: 'datos' detrás de lo escrito (lo que dice dónde acaban los saltos de línea del final, también).
        private void Anadir(ReadOnlySpan<byte> datos)
        {
            long inicioNuevos = _finAbsoluto;
            int ultimoSinSalto = datos.LastIndexOfAnyExcept((byte)'\n', (byte)'\r');
            if (ultimoSinSalto >= 0)
                _finSinSaltos = inicioNuevos + ultimoSinSalto + 1;
            while (!datos.IsEmpty)
            {
                long usados = _finAbsoluto - _inicioAbsoluto;
                int indice = (int)(usados / TamanoSegmento);
                int desplazamiento = (int)(usados % TamanoSegmento);
                if (indice == _segmentos.Count)
                    // Fijados: un segmento vive lo que su petición y, sin fijar, el recolector lo movía mientras tenía la salida
                    // (PoolFijado).
                    _segmentos.Add(PoolFijado.Alquilar(TamanoSegmento));

                int aCopiar = Math.Min(datos.Length, TamanoSegmento - desplazamiento);
                datos[..aCopiar].CopyTo(_segmentos[indice].AsSpan(desplazamiento, aCopiar));
                datos = datos[aCopiar..];
                _finAbsoluto += aCopiar;
            }
        }

        // Bajo _candado, tras escribir: lo que pasa del tope se descarta, y se apunta cuándo se escribió.
        private void Descartar()
        {
            while (_finAbsoluto - _inicioAbsoluto - TamanoSegmento >= CapacidadMaxima)
            {
                // Como al liberar: el segmento vuelve a cero (lleva la salida remota y, con secretos, pudo tener uno antes de
                // enmascararlo).
                PoolFijado.Devolver(_segmentos[0]);
                _segmentos.RemoveAt(0);
                _inicioAbsoluto += TamanoSegmento;
            }

            PodarTapados();

            UltimaEscritura = _reloj.GetTimestamp();
        }

        // Lo que tapa una lectura entera de la salida terminada (PaginadorSalida.TapadosAlSellar): sus tramos, como pares
        // (inicio, fin) en offsets absolutos, en 'tapados'; false si la sesión ya no deja buscar (liberó sus secretos).
        internal delegate bool CalculoTapados(ReadOnlySpan<byte> datos, LecturaSalida leida, SecretosSesion sesion, List<long> tapados);

        // Justo antes de que la sesión libere sus secretos (Peticion.Sellar, desde GestorSesiones al cerrarla): lo que una lectura
        // de la salida entera taparía con ellos (los recompuestos, lo dudoso del final y lo que una interrupción dejó a medias,
        // que el paginador busca al leer y que tras liberarlos ya no se podría buscar) se apunta en sus tramos, y todo lo
        // tapado se rellena con '*'. Desde aquí la salida da lo mismo que con la sesión abierta sin buscar nada, no guarda
        // ningún secreto en claro, y lo que llegue se tapa entero. Bajo el candado de la salida (como Escribir, que también
        // busca en la sesión): ninguna escritura se cuela entre el cálculo y el relleno.
        internal void Sellar(CalculoTapados calcular)
        {
            lock (_candado)
            {
                if (_isLiberado || _isSellado || _sesion is not { } sesion)
                    return;

                int longitud = (int)(_finAbsoluto - _inicioAbsoluto);
                byte[] copia = PoolFijado.Alquilar(Math.Max(1, longitud));
                try
                {
                    Copiar(_inicioAbsoluto, copia.AsSpan(0, longitud));
                    LecturaSalida entera = new(_inicioAbsoluto, longitud, _finAbsoluto, false) { Interrupcion = _interrupcion, FinSinSaltos = _finSinSaltos };
                    List<long> tapados = [];
                    if (!calcular(copia.AsSpan(0, longitud), entera, sesion, tapados))
                    {
                        SellarEntera();
                        return;
                    }

                    for (int i = 0; i < tapados.Count; i += 2)
                        AnotarDesde(tapados[i], tapados[i + 1]);
                }
                finally
                {
                    PoolFijado.Devolver(copia);
                }

                _isSellado = true;
                _maxSecretoSellado = sesion.MaxBytes;
                RellenarTapados();
                _retenidos = 0;
                _isTapadoTotal = true;
                OlvidarSecretos();
            }
        }

        // Bajo _candado: sellada sin poder buscar (la sesión ya liberó sus secretos): lo que queda en el búfer, tapado entero.
        private void SellarEntera()
        {
            _isSellado = true;
            AnotarDesde(_inicioAbsoluto, _finAbsoluto);
            RellenarTapados();
            _retenidos = 0;
            _isTapadoTotal = true;
            OlvidarSecretos();
        }

        // Bajo _candado: [inicio, fin) apuntado como tapado, sin lo que ya se descartó por el tope.
        private void AnotarDesde(long inicio, long fin)
        {
            inicio = Math.Max(inicio, _inicioAbsoluto);
            if (inicio < fin)
                AnotarTapado(inicio, fin);
        }

        // Bajo _candado: cada tramo tapado (lo que sigue en el búfer), relleno con '*'.
        private void RellenarTapados()
        {
            for (int i = 0; i < _tapados.Count; i += 2)
            {
                long inicio = Math.Max(_tapados[i], _inicioAbsoluto);
                if (inicio < _tapados[i + 1])
                    LlenarConMascara(inicio, (int)(_tapados[i + 1] - inicio));
            }
        }

        public LecturaSalida Leer(long desde, Span<byte> destino) => Leer(desde, destino, null);

        // Como Leer y, en 'tapados' (si no es null), los tramos tapados que caen en lo leído, como pares (inicio, fin) en
        // offsets absolutos y recortados a lo leído.
        public LecturaSalida Leer(long desde, Span<byte> destino, List<long>? tapados)
        {
            lock (_candado)
            {
                // Lo retenido (principio de un secreto más largo que el tope) puede empezar antes de lo que se conserva.
                long fin = Math.Max(FinVisible, _inicioAbsoluto);
                bool hasDescartados = desde < _inicioAbsoluto;
                long inicio = Math.Clamp(desde, _inicioAbsoluto, fin);
                int total = (int)Math.Min(destino.Length, fin - inicio);
                int copiados = 0;
                while (copiados < total)
                {
                    long relativo = inicio + copiados - _inicioAbsoluto;
                    int indice = (int)(relativo / TamanoSegmento);
                    int desplazamiento = (int)(relativo % TamanoSegmento);
                    int trozo = Math.Min(total - copiados, TamanoSegmento - desplazamiento);
                    _segmentos[indice].AsSpan(desplazamiento, trozo).CopyTo(destino.Slice(copiados, trozo));
                    copiados += trozo;
                }

                if (tapados is not null)
                    for (int i = 0; i < _tapados.Count; i += 2)
                    {
                        long tramoInicio = Math.Max(_tapados[i], inicio);
                        long tramoFin = Math.Min(_tapados[i + 1], inicio + copiados);
                        if (tramoInicio < tramoFin)
                        {
                            tapados.Add(tramoInicio);
                            tapados.Add(tramoFin);
                        }
                    }

                return new LecturaSalida(inicio, copiados, fin, hasDescartados) { Interrupcion = _interrupcion, FinSinSaltos = _finSinSaltos, IsSellada = _isSellado, MaxSecretoSellado = _maxSecretoSellado, InicioRetenido = _inicioAbsoluto, IsLiberada = _isLiberado };
            }
        }

        public void Liberar()
        {
            lock (_candado)
            {
                if (_isLiberado)
                    return;

                _isLiberado = true;
                foreach (byte[] segmento in _segmentos)
                {
                    PoolFijado.Devolver(segmento);
                }
                _segmentos.Clear();
                _tapados.Clear();
                _inicioAbsoluto = _finAbsoluto;
                _retenidos = 0;
                if (_secretos is not null)
                    foreach (byte[] secreto in _secretos)
                        CryptographicOperations.ZeroMemory(secreto);
                _secretos = null;
                if (_colaOriginal is not null)
                    CryptographicOperations.ZeroMemory(_colaOriginal);
                _colaOriginal = null;
                _longitudColaOriginal = 0;
            }
        }

        // Busca los secretos en lo recién escrito más los (máximo - 1) bytes anteriores tal como llegaron (de _colaOriginal:
        // un secreto partido entre dos escrituras, aunque se solape con otra aparición ya enmascarada), enmascara cada
        // aparición (también solapadas) y calcula lo que hay que retener al final, también sobre los originales; después
        // añade lo nuevo a la cola. Bajo _candado, antes de descartar segmentos por el tope.
        // Los de la sesión se consultan en tomas de su candado, y entre ellas pueden cambiar: un ssh_input que no se envió
        // quita uno (la ventana se midió más larga de lo que hace falta: no pasa nada) y ssh_disconnect los suelta todos (la
        // búsqueda da Liberados y lo nuevo, y lo retenido antes, se tapa entero: ante la duda, tapado).
        private void EnmascararSecretos(ReadOnlySpan<byte> nuevos, long inicioNuevos, long finVisibleAnterior)
        {
            // Los de la sesión pueden haber llegado después del primero propio, o ser los únicos: la cola tiene que dar para
            // el más largo.
            int maximo = Math.Max(_maxBytesSecreto, _sesion?.MaxBytes ?? 0);
            int capacidad = Math.Max(maximo - 1, MinBytesColaOriginal);
            if (_colaOriginal is null || capacidad > _colaOriginal.Length)
                AmpliarColaOriginal(capacidad, inicioNuevos);
            // Nunca negativo: sin ningún secreto ya (el único de la sesión salió con Quitar entre la decisión de buscar y esta
            // medida), el máximo es 0. Antes daba -1 y la copia de la ventana lanzaba dentro de la bomba del shell.
            int previos = Math.Max(0, Math.Min(_longitudColaOriginal, maximo - 1));
            int longitud = previos + nuevos.Length;
            long inicio = inicioNuevos - previos;
            byte[] ventana = PoolFijado.Alquilar(longitud);
            try
            {
                Span<byte> datos = ventana.AsSpan(0, longitud);
                _colaOriginal.AsSpan(_longitudColaOriginal - previos, previos).CopyTo(datos);
                nuevos.CopyTo(datos[previos..]);
                if (_secretos is not null)
                    foreach (byte[] secreto in _secretos)
                        for (int desde = 0; desde <= datos.Length - secreto.Length;)
                        {
                            int posicion = datos[desde..].IndexOf(secreto);
                            if (posicion < 0)
                                break;

                            desde += posicion;
                            RellenarDesde(inicio + desde, secreto.Length);
                            desde++;
                        }

                bool isSesionLiberada = false;
                if (_sesion is { } sesion)
                {
                    _apariciones.Clear();
                    isSesionLiberada = sesion.Buscar(datos, _apariciones) == EstadoSecretosEnum.Liberados;
                    for (int i = 0; i < _apariciones.Count; i += 2)
                        RellenarDesde(inicio + _apariciones[i], _apariciones[i + 1]);
                    _apariciones.Clear();
                }

                // Lo que queda al final y empieza como algún secreto: se retiene (o, cerrada la salida, se enmascara ya). Nunca
                // lo que ya se podía leer antes de esta escritura.
                int prefijo = _secretos is null ? 0 : LongitudPrefijoDeSecretoAlFinal(datos);
                if (_sesion is { } conSesion && !isSesionLiberada)
                    isSesionLiberada = conSesion.LongitudPrefijoAlFinal(datos, prefijo, out prefijo) == EstadoSecretosEnum.Liberados;
                if (isSesionLiberada)
                {
                    RellenarDesde(finVisibleAnterior, (int)(_finAbsoluto - finVisibleAnterior));
                    _retenidos = 0;
                    AnadirAColaOriginal(nuevos);
                    return;
                }

                int retenidos = (int)Math.Min(prefijo, _finAbsoluto - finVisibleAnterior);
                if (_isCerrado)
                {
                    if (retenidos > 0)
                        RellenarDesde(_finAbsoluto - retenidos, retenidos);
                    _retenidos = 0;
                }
                else
                    _retenidos = retenidos;

                AnadirAColaOriginal(nuevos);
            }
            finally
            {
                PoolFijado.Devolver(ventana);
            }
        }

        // La cola original se queda con sus últimos bytes y los nuevos, hasta su capacidad (CopyTo admite el solapamiento).
        private void AnadirAColaOriginal(ReadOnlySpan<byte> nuevos)
        {
            byte[] cola = _colaOriginal!;
            int conservados = Math.Min(cola.Length, _longitudColaOriginal + nuevos.Length);
            if (nuevos.Length >= conservados)
                nuevos[^conservados..].CopyTo(cola);
            else
            {
                int deLaCola = conservados - nuevos.Length;
                cola.AsSpan(_longitudColaOriginal - deLaCola, deLaCola).CopyTo(cola);
                nuevos.CopyTo(cola.AsSpan(deLaCola));
            }

            _longitudColaOriginal = conservados;
        }

        // Mayor sufijo de 'datos' que es un principio propio (más corto que él) de algún secreto.
        private int LongitudPrefijoDeSecretoAlFinal(ReadOnlySpan<byte> datos)
        {
            int maximo = 0;
            foreach (byte[] secreto in _secretos!)
                for (int k = Math.Min(secreto.Length - 1, datos.Length); k > maximo; k--)
                    if (datos[^k..].SequenceEqual(secreto.AsSpan(0, k)))
                    {
                        maximo = k;
                        break;
                    }

            return maximo;
        }

        // Bajo _candado: [inicio, fin) pasa a estar tapado. Casi siempre va al final; se inserta en su sitio y se junta con los
        // que toca o solapa.
        private void AnotarTapado(long inicio, long fin)
        {
            int i = _tapados.Count;
            while (i >= 2 && _tapados[i - 2] > inicio)
                i -= 2;
            _tapados.Insert(i, fin);
            _tapados.Insert(i, inicio);
            // Con el anterior, si lo toca.
            if (i >= 2 && _tapados[i - 1] >= inicio)
            {
                _tapados[i - 1] = Math.Max(_tapados[i - 1], fin);
                _tapados.RemoveRange(i, 2);
                i -= 2;
            }

            // Con los siguientes que toque.
            while (i + 2 < _tapados.Count && _tapados[i + 2] <= _tapados[i + 1])
            {
                _tapados[i + 1] = Math.Max(_tapados[i + 1], _tapados[i + 3]);
                _tapados.RemoveRange(i + 2, 2);
            }

            if (_tapados.Count > 2 * MaxTramosTapados)
            {
                _tapados[1] = _tapados[3];
                _tapados.RemoveRange(2, 2);
            }
        }

        // Bajo _candado: fuera los tramos que ya no están en el búfer (se descartó su segmento por el tope).
        private void PodarTapados()
        {
            int quitar = 0;
            while (quitar < _tapados.Count && _tapados[quitar + 1] <= _inicioAbsoluto)
                quitar += 2;
            if (quitar > 0)
                _tapados.RemoveRange(0, quitar);
        }

        private void Copiar(long inicio, Span<byte> destino)
        {
            int copiados = 0;
            while (copiados < destino.Length)
            {
                long relativo = inicio + copiados - _inicioAbsoluto;
                int indice = (int)(relativo / TamanoSegmento);
                int desplazamiento = (int)(relativo % TamanoSegmento);
                int trozo = Math.Min(destino.Length - copiados, TamanoSegmento - desplazamiento);
                _segmentos[indice].AsSpan(desplazamiento, trozo).CopyTo(destino.Slice(copiados, trozo));
                copiados += trozo;
            }
        }

        // Enmascara [inicio, inicio + longitud) en lo que sigue en el búfer: lo anterior a _inicioAbsoluto ya se descartó por el
        // tope (una aparición que empezaba allí).
        private void RellenarDesde(long inicio, int longitud)
        {
            long recorte = Math.Max(0, _inicioAbsoluto - inicio);
            if (recorte < longitud)
                Rellenar(inicio + recorte, (int)(longitud - recorte));
        }

        // Apunta [inicio, inicio + longitud) como tapado y lo rellena con '*' si la salida no lleva los secretos de una sesión
        // que aún los guarda (sin sesión, o ya sellada); si los lleva, se queda como llegó hasta sellarla (ver la cabecera).
        private void Rellenar(long inicio, int longitud)
        {
            AnotarTapado(inicio, inicio + longitud);
            if (_sesion is null || _isSellado)
                LlenarConMascara(inicio, longitud);
        }

        // Rellena con '*' [inicio, inicio + longitud), que sigue en el búfer.
        private void LlenarConMascara(long inicio, int longitud)
        {
            int rellenos = 0;
            while (rellenos < longitud)
            {
                long relativo = inicio + rellenos - _inicioAbsoluto;
                int indice = (int)(relativo / TamanoSegmento);
                int desplazamiento = (int)(relativo % TamanoSegmento);
                int trozo = Math.Min(longitud - rellenos, TamanoSegmento - desplazamiento);
                _segmentos[indice].AsSpan(desplazamiento, trozo).Fill(Mascara);
                rellenos += trozo;
            }
        }
    }
}
