using System.Buffers;
using System.Globalization;
using System.Text.Json;
using NativeSsh.Comun;

namespace NativeSsh.Transporte
{
    // Lo que LlegadasPeticiones necesita de una línea de stdin (id, herramienta y destino de un 'tools/call'), leído en
    // streaming con Utf8JsonReader a medida que llegan los bytes, sin guardar la línea (una línea de
    // más de 64 KiB, un ssh_write_file o un ssh_exec grandes, también tiene su llegada). Solo se guarda lo que queda de un
    // token sin terminar, como mucho MaxPendiente bytes: una cadena más larga (el 'contenido' de una escritura) se salta a
    // mano, buscando su comilla de cierre, y al lector le llega '""' en su lugar. El resto del mensaje lo lee el SDK como
    // siempre; aquí solo se mira el primer valor JSON de la línea, como hacía JsonDocument.ParseValue.
    // Lo que pasa por aquí puede llevar un secreto (el 'texto' de un ssh_input con secreto=true): el búfer de trabajo está
    // fijado y vuelve a cero al terminar cada línea, y solo se crea un string de los valores que se leen (id, method, name y
    // destino), nunca de los demás.
    internal sealed class LectorLlamada
    {
        // Lo que se guarda de un token sin terminar. Un id, una herramienta o un destino más largos dejan la línea sin
        // llegada (IsIndeterminada), como una línea que no se entiende.
        internal const int MaxPendiente = 4096;
        private const int Tramo = 16 * 1024;
        private static readonly JsonReaderOptions Opciones = new() { MaxDepth = 256 };
        private static readonly SearchValues<byte> Separadores = SearchValues.Create(" \t\r\n,:"u8);

        private readonly byte[] _trabajo = GC.AllocateArray<byte>(MaxPendiente + 2 + Tramo, pinned: true);
        private int _pendiente;
        private JsonReaderState _estado = new(Opciones);
        private bool _isSaltando;
        private bool _isEscape;
        private bool _isFallida;
        private bool _isCerrada;
        private bool _isIndeterminada;
        private bool _isRaizObjeto;
        private bool _isEnParams;
        private bool _isEnArguments;
        private bool _isTrasPropiedad;
        private int _profundidadPropiedad;
        private string? _propiedad;
        private string? _metodo;
        private string? _id;
        private string? _nombre;
        private string? _destino;

        // Lo leído de una línea: si es un 'tools/call' con 'params.name' de texto e 'id' de texto o número entero (Id, la clave
        // de LlegadasPeticiones.Clave: "s:" y el texto, o "n:" y el número; 1 y "1" son peticiones distintas), y su destino
        // ('params.arguments.destino', si es texto). IsDesconocida: un tools/call con id cuya herramienta o destino no se
        // pudieron leer (cuenta como barrera para todos los destinos).
        internal readonly record struct Llamada(bool IsLlamada, string? Id, string? Herramienta, string? Destino, bool IsDesconocida = false);

        // Un trozo de la línea (sin el '\n').
        internal void Anadir(ReadOnlySpan<byte> bytes)
        {
            while (!bytes.IsEmpty && !_isFallida && !_isCerrada)
            {
                if (_isSaltando)
                {
                    int fin = FinDeCadena(bytes);
                    if (fin < 0)
                        return;

                    TerminarSalto();
                    bytes = bytes[(fin + 1)..];
                    continue;
                }

                int cuantos = Math.Min(bytes.Length, Tramo);
                bytes[..cuantos].CopyTo(_trabajo.AsSpan(_pendiente));
                _pendiente += cuantos;
                bytes = bytes[cuantos..];
                Procesar(isFinal: false);
            }
        }

        // Fin de la línea: lo leído, y el lector queda listo para la siguiente.
        internal Llamada Terminar()
        {
            if (!_isFallida && !_isCerrada && !_isSaltando && _pendiente > 0)
                Procesar(isFinal: true);

            Llamada llamada = _isCerrada && !_isFallida && !_isIndeterminada && _isRaizObjeto && _metodo == "tools/call" && _id is not null && _nombre is not null
                ? new Llamada(true, _id, _nombre, _destino)
                : default;
            Reiniciar();
            return llamada;
        }

        // Para las pruebas: el búfer de trabajo (a cero entre líneas).
        internal ReadOnlySpan<byte> TrabajoParaPruebas => _trabajo;

        private void Reiniciar()
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(_trabajo);
            _pendiente = 0;
            _estado = new JsonReaderState(Opciones);
            _isSaltando = _isEscape = _isFallida = _isCerrada = _isIndeterminada = false;
            _isRaizObjeto = _isEnParams = _isEnArguments = _isTrasPropiedad = false;
            _profundidadPropiedad = 0;
            _propiedad = _metodo = _id = _nombre = _destino = null;
        }

        // Lee los tokens completos de _trabajo[.._pendiente] y deja al principio lo que falte por terminar. Si eso pasa de
        // MaxPendiente, es una cadena larga (cualquier otro token tan largo hace la línea ilegible): se salta.
        private void Procesar(bool isFinal)
        {
            while (true)
            {
                Utf8JsonReader lector = new(_trabajo.AsSpan(0, _pendiente), isFinal, _estado);
                try
                {
                    while (!_isCerrada && lector.Read())
                        Token(ref lector);
                }
                catch (Exception ex)
                {
                    // Cualquier fallo (JSON que no se entiende, o un escape \ud800 suelto en un nombre o un valor que se lee,
                    // que GetString no puede convertir: InvalidOperationException) deja la línea sin llegada, como una que no
                    // se entiende. Nunca sale de aquí: el transporte sigue y el mensaje lo decide el SDK.
                    DepuracionInterna.Escribir($"línea sin llegada: {ex.GetType().Name}: {ex.Message}");
                    _isFallida = true;
                    return;
                }

                if (_isCerrada)
                    return;

                _estado = lector.CurrentState;
                int consumidos = (int)lector.BytesConsumed;
                Span<byte> resto = _trabajo.AsSpan(consumidos, _pendiente - consumidos);
                if (resto.Length <= MaxPendiente)
                {
                    resto.CopyTo(_trabajo);
                    _pendiente = resto.Length;
                    return;
                }

                int inicio = resto.IndexOfAnyExcept(Separadores);
                if (inicio < 0 || inicio > MaxPendiente || resto[inicio] != (byte)'"')
                {
                    _isFallida = true;
                    return;
                }

                if (_isTrasPropiedad && IsPropiedadQueSeLee(_profundidadPropiedad))
                    _isIndeterminada = true;

                Span<byte> cadena = resto[(inicio + 1)..];
                _isSaltando = true;
                _isEscape = false;
                int fin = FinDeCadena(cadena);
                int tras = fin < 0 ? cadena.Length : fin + 1;
                int cola = cadena.Length - tras;
                resto[..inicio].CopyTo(_trabajo);
                _pendiente = inicio;
                if (fin < 0)
                    return;

                // La cadena acaba en lo que ya había: '""' en su lugar y lo de detrás, y se sigue leyendo.
                TerminarSalto();
                cadena[tras..].CopyTo(_trabajo.AsSpan(_pendiente));
                _pendiente += cola;
            }
        }

        private void TerminarSalto()
        {
            _isSaltando = false;
            "\"\""u8.CopyTo(_trabajo.AsSpan(_pendiente));
            _pendiente += 2;
        }

        // La comilla que cierra la cadena que se está saltando (o -1 si no está en estos bytes), con las barras de escape.
        private int FinDeCadena(ReadOnlySpan<byte> bytes)
        {
            for (int i = 0; i < bytes.Length; i++)
                if (_isEscape)
                    _isEscape = false;
                else if (bytes[i] == (byte)'\\')
                    _isEscape = true;
                else if (bytes[i] == (byte)'"')
                    return i;

            return -1;
        }

        // method e id en la raíz (profundidad 1), name en params (2), destino en params.arguments (3).
        private bool IsPropiedadQueSeLee(int profundidad) => profundidad switch
        {
            1 => _propiedad is "method" or "id",
            2 => _isEnParams && IsNombreDeParams(_propiedad, "name"),
            3 => _isEnArguments && _propiedad == "destino",
            _ => false
        };

        private void Token(ref Utf8JsonReader lector)
        {
            int profundidad = lector.CurrentDepth;
            JsonTokenType tipo = lector.TokenType;
            if (tipo == JsonTokenType.PropertyName)
            {
                _propiedad = lector.GetString();
                _profundidadPropiedad = profundidad;
                _isTrasPropiedad = true;
                return;
            }

            if (tipo == JsonTokenType.StartObject)
                AbrirObjeto(profundidad);
            else if (tipo is JsonTokenType.EndObject or JsonTokenType.EndArray)
                Cerrar(profundidad);
            else if (tipo != JsonTokenType.StartArray && profundidad == 0)
                _isCerrada = true;
            else if (tipo != JsonTokenType.StartArray && _isTrasPropiedad)
                Valor(ref lector, profundidad);

            _isTrasPropiedad = false;
        }

        private void AbrirObjeto(int profundidad)
        {
            if (profundidad == 0)
                _isRaizObjeto = true;
            else if (profundidad == 1 && _isTrasPropiedad && _propiedad == "params")
            {
                _isEnParams = true;
                _nombre = _destino = null;
            }
            else if (profundidad == 2 && _isEnParams && _isTrasPropiedad && IsNombreDeParams(_propiedad, "arguments"))
            {
                _isEnArguments = true;
                _destino = null;
            }
        }

        private void Cerrar(int profundidad)
        {
            if (profundidad == 0)
                _isCerrada = true;
            else if (profundidad == 1)
                _isEnParams = false;
            else if (profundidad == 2)
                _isEnArguments = false;
        }

        // La clave del id: "s:" y el texto, o "n:" y el número entero. Otro id (18.0, 1e3, true, un objeto) deja la línea sin
        // llegada, con su valor en la traza: el SDK no la acepta como petición (su RequestId solo admite texto o un entero de
        // 64 bits) y el transporte la responde con un error de id null (TransporteStdio.MensajeIdNoValido).
        private static string? Id(ref Utf8JsonReader lector)
        {
            if (Texto(ref lector) is { } texto)
                return "s:" + texto;
            if (lector.TokenType == JsonTokenType.Number && lector.TryGetInt64(out long numero))
                return "n:" + numero.ToString(CultureInfo.InvariantCulture);

            DepuracionInterna.Escribir($"id que no es texto ni un entero de 64 bits ({lector.TokenType}): {(lector.TokenType is JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False or JsonTokenType.Null ? System.Text.Encoding.UTF8.GetString(lector.ValueSpan) : "(compuesto)")}");
            return null;
        }

        // Solo los valores que se leen pasan a string (Texto): el de cualquier otro argumento, p. ej. un secreto, no.
        private void Valor(ref Utf8JsonReader lector, int profundidad)
        {
            switch (profundidad)
            {
                case 1 when _propiedad == "method":
                    _metodo = Texto(ref lector);
                    break;
                case 1 when _propiedad == "id":
                    _id = Id(ref lector);
                    break;
                case 2 when _isEnParams && IsNombreDeParams(_propiedad, "name"):
                    _nombre = Texto(ref lector);
                    break;
                case 3 when _isEnArguments && _propiedad == "destino":
                    _destino = Texto(ref lector);
                    break;
                default:
                    break;
            }
        }

        // Los nombres de 'params' (name, arguments) sin distinguir mayúsculas, como CallToolRequestParams, que el SDK enlaza con
        // JsonSerializerDefaults.Web. Los del sobre (method, id, params) los distingue el SDK, y 'destino' también (las
        // herramientas lo reciben en un diccionario que las distingue): esos, tal cual.
        private static bool IsNombreDeParams(string? propiedad, string nombre) => string.Equals(propiedad, nombre, StringComparison.OrdinalIgnoreCase);

        private static string? Texto(ref Utf8JsonReader lector) => lector.TokenType == JsonTokenType.String ? lector.GetString() : null;
    }
}
