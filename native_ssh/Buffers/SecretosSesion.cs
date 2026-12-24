using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Buffers
{
    // Los secretos que el modelo envió con ssh_input y secreto=true en una sesión (SesionShell), para taparlos en toda respuesta
    // posterior de esa sesión, no solo en la de su propia petición: la de otra orden que lo escribe con la traza de 'set -x',
    // ssh_output, la vista previa de guardarSalida y lo que las herramientas de canal leen de un archivo donde el shell lo dejó
    // escrito. Antes solo se tapaba en la salida de su petición, y la variable leída con 'read' salía en claro en la traza del
    // comando siguiente.
    // Cada uno se guarda con las formas en que bash lo escribe en la traza (medido en bash 4.2, 4.4, 5.0, 5.2 y 5.3, con y
    // sin locale UTF-8): tal cual; entre comillas simples, con ' como '\''; y, sin locale UTF-8, como $'…', con ' como \', \
    // como \\ y cada byte no ASCII en octal (\ooo). Y escrita cada una como en una cadena JSON, como las pone native_ssh en
    // sus respuestas estructuradas (el codificador de las respuestas, ContextoJsonNativeSsh.Codificador: '"' como \", '\'
    // como \\, lo que esté fuera del plano básico como \uXXXX). Lo que una herramienta escapa, sanea o recorta a su manera se
    // tapa antes de transformarlo (FiltroTapado.TaparAntesDeTransformar). Otra transformación (base64, hex, troceado) no se
    // reconoce. Las formas valen en todo: también la salida de un comando que escribe el secreto así se tapa (y se retiene
    // lo que pueda ser el principio de una).
    // Van en arrays fijados (el recolector no los mueve) y se ponen a cero solo al cerrar la sesión (Liberar: ssh_disconnect o
    // el cierre del proceso). ssh_reset_shell no los suelta: el secreto puede seguir en el servidor tras el reinicio (en un
    // archivo, en lo lanzado con nohup o setsid o en lo que espera en la cola) y volver en cualquier salida. No hay desalojo,
    // porque soltar uno antes volvería a dejarlo salir; el tamaño lo acota el de una línea de ssh_input.
    // Al cerrarse, antes de ponerlos a cero, el cierre espera (con su tope) a las llamadas que siguen en curso con la sesión
    // anotada (EntrarLlamada: las que el cierre corta y componen su respuesta ahora), y lo que guardan las peticiones de la
    // sesión queda tapado con ellos (Peticion.Sellar, desde GestorSesiones): tras ssh_disconnect, ssh_output, ssh_cancel y
    // ssh_status dan su control y su resultado igual que con la sesión abierta (lo que llegó antes de enviarlos, si está entero). Lo que
    // se componga después ya no se puede tapar y falla cerrado: una respuesta que no se compuso dentro del tope sale entera como
    // la marca, y lo que llegue a una salida sellada, también.
    // Uno de menos de MinBytes no se guarda aquí (aparecería por casualidad en cualquier salida): solo se tapa en la salida de
    // su propia petición (BufferSalida.RegistrarSecreto).
    // Aparte, sin buscarse en las salidas ni en las respuestas, su forma sin lo que quitan al citar texto del servidor
    // RespuestaSinBash.Limpiar y HerramientasSsh.Sanear (CaracteresQuitados): un secreto que el servidor escribe partido por algo
    // de eso (o por una secuencia de escape, que quitan entera), y que lleva él mismo algo de eso (un separador, una «),
    // recompuesto al quitarlo ya no es él sino esa forma. La busca el tapado de después de quitar, el de la limpieza que la da
    // (QuitadoEnum), y también el de antes de escapar, sanear o acotar un texto que lleva algo de eso (FiltroTapado.TaparYQuitar
    // y Trozo, y los cortes de TapadoSecretos), en ese texto sin ello: ahí puede tapar uno igual a esa forma que no es el
    // secreto, el lado seguro. Fuera de ahí, esa forma es otro texto y taparla en una salida cualquiera sería tapar de más. Se
    // guarda solo si es otra y no es más corta que MinBytes, fijada y puesta a cero como las demás.
    public sealed class SecretosSesion
    {
        public const int MinBytes = 4;

        private readonly Lock _candado = new();
        private readonly List<Guardado> _guardados = [];
        private int _maxBytes;
        private bool _isLiberado;
        private bool _hasRegistrado;
        private int _llamadas;
        private TaskCompletionSource? _sinLlamadas;

        // Solo para las pruebas: el ámbito de la prueba que creó este almacén (SecretosVivos.CapturaAmbitoPrueba). Null fuera de
        // las pruebas, y también si no se pudo saber: entonces lo ve todo el mundo, como siempre.
        internal object? AmbitoPrueba { get; } = SecretosVivos.CapturarAmbitoPrueba();

        // Un secreto y sus formas (la primera es él mismo), y cuántas entradas lo registraron: el mismo texto enviado otra vez
        // no se guarda dos veces, y una entrada que al final no se envió (Quitar) solo lo suelta si era la única.
        private sealed class Guardado(byte[][] formas, byte[]? quitadaAlLimpiar, byte[]? quitadaAlSanear)
        {
            public byte[][] Formas { get; } = formas;
            public byte[]? QuitadaAlLimpiar { get; } = quitadaAlLimpiar;
            public byte[]? QuitadaAlSanear { get; } = quitadaAlSanear;
            public int Registros { get; set; } = 1;

            // Todas sus copias, también las quitadas, para ponerlas a cero.
            public List<byte[]> Copias()
            {
                List<byte[]> copias = new(Formas.Length + 2);
                copias.AddRange(Formas);
                if (QuitadaAlLimpiar is not null)
                    copias.Add(QuitadaAlLimpiar);
                if (QuitadaAlSanear is not null)
                    copias.Add(QuitadaAlSanear);
                return copias;
            }
        }

        // true desde que se registró uno (no vuelve a false: falla cerrado, como BufferSalida.HasSecretos).
        public bool HasRegistrado
        {
            get
            {
                lock (_candado)
                    return _hasRegistrado;
            }
        }

        // true tras Liberar (ssh_disconnect o el cierre del proceso): lo que guardaba la sesión ya se tapó con ellos (Peticion.Sellar)
        // y no se busca más. Una llamada que la toca ya cerrada no la
        // anota (ContextoTapado.Anotar); quien busca sabe por lo que da la búsqueda (EstadoSecretosEnum.Liberados), en la
        // misma toma, si se cerró mientras componía.
        public bool IsLiberado
        {
            get
            {
                lock (_candado)
                    return _isLiberado;
            }
        }

        // Si hay secretos que buscar ahora.
        public bool IsActivo
        {
            get
            {
                lock (_candado)
                    return _guardados.Count > 0;
            }
        }

        // Lo más largo que se busca (la forma más larga de todos), o 0.
        public int MaxBytes
        {
            get
            {
                ConsultaPrueba?.Invoke("maxbytes");
                lock (_candado)
                    return _maxBytes;
            }
        }

        // Solo para pruebas: se llama al entrar en las consultas con que se tapa (MaxBytes, Buscar y LongitudPrefijoAlFinal), con
        // su nombre, antes de tomar el candado, para colocar ahí un Liberar o un Quitar que en producción solo llega por una
        // carrera (un ssh_disconnect o un ssh_input que no se envió a la vez que se compone una respuesta). También al entrar en
        // la espera del cierre a las llamadas en curso (SinLlamadas), con 'esperar'.
        internal Action<string>? ConsultaPrueba { get; set; }

        // Para las pruebas: cuántos secretos distintos guarda.
        internal int Guardados
        {
            get
            {
                lock (_candado)
                    return _guardados.Count;
            }
        }

        // Para las pruebas: si todas las copias están a cero (se miran las que guardaba antes de Liberar).
        internal byte[][] CopiasParaPruebas()
        {
            lock (_candado)
            {
                List<byte[]> copias = [];
                foreach (Guardado guardado in _guardados)
                    copias.AddRange(guardado.Copias());
                return [.. copias];
            }
        }

        // El registro de 'utf8' (o null si es más corto que MinBytes, o la sesión ya se cerró): desde ahora se tapa en todo lo
        // que pase por esta sesión. Quitar lo deshace si la entrada al final no se envió.
        public object? Registrar(ReadOnlySpan<byte> utf8)
        {
            if (utf8.Length < MinBytes)
                return null;

            lock (_candado)
            {
                if (_isLiberado)
                    return null;

                _hasRegistrado = true;
                foreach (Guardado existente in _guardados)
                    if (existente.Formas[0].AsSpan().SequenceEqual(utf8))
                    {
                        existente.Registros++;
                        return existente;
                    }

                Guardado guardado = new(Formas(utf8), FormaQuitada(utf8, CaracteresQuitados.IsQuitadoAlLimpiar), FormaQuitada(utf8, CaracteresQuitados.IsQuitadoAlSanear));
                _guardados.Add(guardado);
                foreach (byte[] forma in guardado.Formas)
                    _maxBytes = Math.Max(_maxBytes, forma.Length);
                // Desde ahora los logs también lo tapan (ProveedorLogsTapado). Bajo este candado: Liberar no puede colarse entre
                // el registro y la anotación, y se quita después de soltarlo (el orden de los candados es siempre este, luego
                // el de SecretosVivos).
                SecretosVivos.Anotar(this);
                return guardado;
            }
        }

        // La entrada de 'registro' no se envió (no puede tener eco): si era la única que lo registró, sus copias salen y se
        // ponen a cero en el acto. HasRegistrado no vuelve a false.
        public void Quitar(object registro)
        {
            lock (_candado)
            {
                if (registro is not Guardado guardado || --guardado.Registros > 0 || !_guardados.Remove(guardado))
                    return;

                foreach (byte[] forma in guardado.Copias())
                    CryptographicOperations.ZeroMemory(forma);
                _maxBytes = 0;
                foreach (Guardado otro in _guardados)
                    foreach (byte[] forma in otro.Formas)
                        _maxBytes = Math.Max(_maxBytes, forma.Length);
            }
        }

        // La sesión se cerró: todo a cero. Bajo el mismo candado que las búsquedas: no corre a la vez que ninguna, y la que
        // venga después lo sabe por lo que da (Liberados), no por una consulta anterior. Y sin ninguna búsqueda del log en curso
        // (SecretosVivos.Liberando): la línea de otra sesión que se tapa a la vez no sale entera como la marca.
        public void Liberar() => SecretosVivos.Liberando(this, static secretos => secretos.LiberarYa());

        private void LiberarYa()
        {
            lock (_candado)
            {
                if (_isLiberado)
                    return;

                _isLiberado = true;
                foreach (Guardado guardado in _guardados)
                    foreach (byte[] forma in guardado.Copias())
                        CryptographicOperations.ZeroMemory(forma);
                _guardados.Clear();
                _maxBytes = 0;
            }

            // Ya no se conocen: los logs dejan de buscarlos (ninguno lo hace a la vez: SecretosVivos.Liberando).
            SecretosVivos.Quitar(this);
        }

        // Una llamada a una herramienta que anota la sesión (ContextoTapado) cuenta como en curso hasta que responde
        // (SalirLlamada): el cierre la espera, con su tope, antes de liberar (GestorSesiones), y su respuesta se tapa con estos
        // secretos. Una que la anota ya liberada cuenta igual: nadie espera ya a esta sesión.
        internal void EntrarLlamada()
        {
            lock (_candado)
                _llamadas++;
        }

        // La llamada que contó EntrarLlamada respondió, con su respuesta ya tapada (FiltroTapado).
        internal void SalirLlamada()
        {
            TaskCompletionSource? sinLlamadas = null;
            lock (_candado)
                if (--_llamadas == 0)
                {
                    sinLlamadas = _sinLlamadas;
                    _sinLlamadas = null;
                }

            _ = sinLlamadas?.TrySetResult();
        }

        // Se completa cuando no queda ninguna llamada en curso que la contara (ya completada si no hay ninguna). Una que la anote
        // después vuelve a contar: quien espera lo mira otra vez al completarse.
        internal Task SinLlamadas()
        {
            ConsultaPrueba?.Invoke("esperar");
            lock (_candado)
                return _llamadas == 0 ? Task.CompletedTask : (_sinLlamadas ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        // Cada aparición de una forma de un secreto en 'datos', también solapadas, como pares (inicio, longitud) añadidos a
        // 'apariciones'. Lo que da se decide en la misma toma del candado que la búsqueda: antes se miraba en otra si la sesión
        // estaba cerrada o tenía secretos, y un ssh_disconnect entre las dos dejaba buscar en una lista ya vacía y el texto
        // salía en claro. Con Liberados no se añade nada: quien llama lo tapa entero (ante la duda, tapado). 'quitado': la
        // limpieza que acaba de quitar caracteres del texto; se busca también la forma quitada de cada secreto que da ella.
        internal EstadoSecretosEnum Buscar(ReadOnlySpan<byte> datos, List<int> apariciones, QuitadoEnum quitado = QuitadoEnum.Ninguno, bool isTodasLasFormas = false)
        {
            ConsultaPrueba?.Invoke("buscar");
            lock (_candado)
            {
                if (_isLiberado || _guardados.Count == 0)
                    return SinBuscar();

                foreach (Guardado guardado in _guardados)
                {
                    foreach (byte[] forma in guardado.Formas)
                        Anotar(datos, forma, apariciones);
                    if (isTodasLasFormas)
                    {
                        if (guardado.QuitadaAlLimpiar is not null)
                            Anotar(datos, guardado.QuitadaAlLimpiar, apariciones);
                        if (guardado.QuitadaAlSanear is not null)
                            Anotar(datos, guardado.QuitadaAlSanear, apariciones);
                    }
                    else
                    {
                        byte[]? quitada = quitado switch
                        {
                            QuitadoEnum.AlLimpiar => guardado.QuitadaAlLimpiar,
                            QuitadoEnum.AlSanear => guardado.QuitadaAlSanear,
                            QuitadoEnum.Ninguno or _ => null
                        };
                        if (quitada is not null)
                            Anotar(datos, quitada, apariciones);
                    }
                }

                return EstadoSecretosEnum.Buscados;
            }
        }

        // Cada aparición de 'forma' en 'datos', también solapadas.
        private static void Anotar(ReadOnlySpan<byte> datos, byte[] forma, List<int> apariciones)
        {
            for (int desde = 0; desde <= datos.Length - forma.Length;)
            {
                int posicion = datos[desde..].IndexOf(forma);
                if (posicion < 0)
                    break;

                apariciones.Add(desde + posicion);
                apariciones.Add(forma.Length);
                desde += posicion + 1;
            }
        }

        // En 'longitud', el mayor sufijo de 'datos' que es un principio propio (más corto que ella) de alguna forma, o 'minimo'
        // si es mayor. Como Buscar, lo que da es de la misma toma: con Liberados, 'longitud' es 'minimo' y quien llama no puede
        // saber qué sufijo es de un secreto. Con 'quitado', comprueba también la forma quitada correspondiente.
        internal EstadoSecretosEnum LongitudPrefijoAlFinal(ReadOnlySpan<byte> datos, int minimo, out int longitud, QuitadoEnum quitado = QuitadoEnum.Ninguno, bool isTodasLasFormas = false)
        {
            ConsultaPrueba?.Invoke("prefijo");
            longitud = minimo;
            lock (_candado)
            {
                if (_isLiberado || _guardados.Count == 0)
                    return SinBuscar();

                foreach (Guardado guardado in _guardados)
                {
                    foreach (byte[] forma in guardado.Formas)
                        AmpliarPrefijo(datos, forma, ref longitud);
                    if (isTodasLasFormas)
                    {
                        if (guardado.QuitadaAlLimpiar is not null)
                            AmpliarPrefijo(datos, guardado.QuitadaAlLimpiar, ref longitud);
                        if (guardado.QuitadaAlSanear is not null)
                            AmpliarPrefijo(datos, guardado.QuitadaAlSanear, ref longitud);
                    }
                    else
                    {
                        byte[]? quitada = quitado switch
                        {
                            QuitadoEnum.AlLimpiar => guardado.QuitadaAlLimpiar,
                            QuitadoEnum.AlSanear => guardado.QuitadaAlSanear,
                            QuitadoEnum.Ninguno or _ => null
                        };
                        if (quitada is not null)
                            AmpliarPrefijo(datos, quitada, ref longitud);
                    }
                }

                return EstadoSecretosEnum.Buscados;
            }
        }

        private static void AmpliarPrefijo(ReadOnlySpan<byte> datos, byte[] forma, ref int longitud)
        {
            for (int k = Math.Min(forma.Length - 1, datos.Length); k > longitud; k--)
                if (datos[^k..].SequenceEqual(forma.AsSpan(0, k)))
                {
                    longitud = k;
                    break;
                }
        }

        // Bajo _candado, sin nada que buscar: si es porque se cerró tras tener alguno o porque no hay ninguno.
        private EstadoSecretosEnum SinBuscar() => _isLiberado && _hasRegistrado ? EstadoSecretosEnum.Liberados : EstadoSecretosEnum.Ninguno;

        // El secreto y, si son otras, sus formas en la traza de bash y en las respuestas JSON, cada una en un array fijado.
        private static byte[][] Formas(ReadOnlySpan<byte> utf8)
        {
            List<byte[]> formas = [Fijar(utf8)];
            if (utf8.Contains((byte)'\''))
                formas.Add(FormaComillas(utf8));
            if (utf8.Contains((byte)'\'') || utf8.Contains((byte)'\\') || utf8.IndexOfAnyInRange((byte)0x80, (byte)0xff) >= 0)
                formas.Add(FormaAnsiC(utf8));
            // Las de la traza, también escritas en una cadena JSON (una respuesta estructurada que cite una línea de la traza).
            int deLaTraza = formas.Count;
            for (int i = 0; i < deLaTraza; i++)
                if (FormaJson(formas[i]) is { } json)
                    formas.Add(json);
            return [.. formas];
        }

        // El secreto sin lo que quita una limpieza ('isQuitado', de CaracteresQuitados), en un array fijado; null si no quita nada
        // o si queda más corto que MinBytes. Se recorre sobre sus bytes, sin pasar por un string; lo de en medio va a un array del
        // pool fijado, que vuelve a cero.
        private static byte[]? FormaQuitada(ReadOnlySpan<byte> utf8, Func<Rune, bool> isQuitado)
        {
            byte[] sin = PoolFijado.Alquilar(utf8.Length);
            try
            {
                int escritos = 0;
                bool isQuitada = false;
                ReadOnlySpan<byte> resto = utf8;
                while (!resto.IsEmpty)
                {
                    OperationStatus estado = Rune.DecodeFromUtf8(resto, out Rune runa, out int leidos);
                    if (estado == OperationStatus.Done && isQuitado(runa))
                        isQuitada = true;
                    else
                    {
                        resto[..leidos].CopyTo(sin.AsSpan(escritos));
                        escritos += leidos;
                    }

                    resto = resto[leidos..];
                }

                return !isQuitada || escritos < MinBytes ? null : Fijar(sin.AsSpan(0, escritos));
            }
            finally
            {
                PoolFijado.Devolver(sin);
            }
        }

        // Como la escribe el codificador de las respuestas JSON, o null si no escapa nada. Cada carácter se escapa por su cuenta:
        // dentro de una cadena más larga, la forma sale igual.
        private static byte[]? FormaJson(ReadOnlySpan<byte> forma)
        {
            if (ContextoJsonNativeSsh.Codificador.FindFirstCharacterToEncodeUtf8(forma) < 0)
                return null;

            // Lo más que crece: un byte de control como \uXXXX (6), un carácter de 4 bytes como dos \uXXXX (12).
            byte[] escrita = PoolFijado.Alquilar(forma.Length * 6);
            try
            {
                OperationStatus estado = ContextoJsonNativeSsh.Codificador.EncodeUtf8(forma, escrita, out int consumidos, out int escritos);
                return estado != OperationStatus.Done || consumidos != forma.Length
                    ? throw new InvalidOperationException($"El codificador de las respuestas no pudo escribir una forma de un secreto ({estado}, {consumidos} de {forma.Length} bytes).")
                    : Fijar(escrita.AsSpan(0, escritos));
            }
            finally
            {
                PoolFijado.Devolver(escrita);
            }
        }

        private static byte[] Fijar(ReadOnlySpan<byte> bytes)
        {
            byte[] copia = GC.AllocateArray<byte>(bytes.Length, pinned: true);
            bytes.CopyTo(copia);
            return copia;
        }

        // Entre comillas simples, como lo escribe la traza: cada ' como '\''.
        private static byte[] FormaComillas(ReadOnlySpan<byte> utf8)
        {
            int comillas = utf8.Count((byte)'\'');
            byte[] forma = GC.AllocateArray<byte>(utf8.Length + (3 * comillas), pinned: true);
            int i = 0;
            foreach (byte b in utf8)
            {
                if (b == (byte)'\'')
                {
                    "'\\''"u8.CopyTo(forma.AsSpan(i));
                    i += 4;
                    continue;
                }

                forma[i++] = b;
            }

            return forma;
        }

        // Como $'…' sin locale UTF-8: ' como \', \ como \\ y cada byte no ASCII como \ooo (los de control no llegan: ssh_input
        // los rechaza con secreto=true).
        private static byte[] FormaAnsiC(ReadOnlySpan<byte> utf8)
        {
            int longitud = 0;
            foreach (byte b in utf8)
                longitud += b is (byte)'\'' or (byte)'\\' ? 2 : b >= 0x80 ? 4 : 1;

            byte[] forma = GC.AllocateArray<byte>(longitud, pinned: true);
            int i = 0;
            foreach (byte b in utf8)
            {
                if (b is (byte)'\'' or (byte)'\\')
                {
                    forma[i++] = (byte)'\\';
                    forma[i++] = b;
                }
                else if (b >= 0x80)
                {
                    forma[i++] = (byte)'\\';
                    forma[i++] = (byte)('0' + (b >> 6));
                    forma[i++] = (byte)('0' + ((b >> 3) & 7));
                    forma[i++] = (byte)('0' + (b & 7));
                }
                else
                    forma[i++] = b;
            }

            return forma;
        }
    }
}
