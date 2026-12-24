using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using NativeSsh.Buffers;
using NativeSsh.Comun;

namespace NativeSsh.Transporte
{
    // Primera capa contra las copias de un secreto en un mensaje malformado (la segunda está en FiltroSecretos): un mensaje
    // JSON con un nombre repetido en un mismo objeto se rechaza en el transporte (stdio y HTTP), sobre los bytes tal como
    // llegaron y ANTES de crear ningún JsonDocument. Con un nombre repetido el SDK de MCP se queda con el último valor y el
    // anterior queda huérfano: con 'params' dos veces en la raíz, el primer 'params' (con su 'texto') es un JsonDocument que
    // ya nadie ve y que nadie puede borrar; con dos 'arguments', 'name' o '_meta', JsonObject lanza al materializarse y por
    // HTTP el SDK respondía 500 sin pasar por el filtro (medido: 1 o 2 copias del secreto en reposo). RFC 8259 pide nombres
    // únicos y ningún cliente de MCP los repite.
    // - Recorre el mensaje con Utf8JsonReader con las opciones del serializador del SDK (LecturaDelSdk: las mismas comas,
    //   comentarios y profundidad máxima que él y que los demás lectores del transporte).
    // - Falla cerrado: lo que no puede examinar entero no pasa. Un mensaje que no es JSON válido para esas opciones es
    //   NoEsJson (el transporte responde el error de análisis sin entregarlo al SDK, como hacía el SDK); uno con un nombre que
    //   no se puede decodificar (UTF-8 no válido, o un escape \ud800 suelto, que el SDK SÍ admite dentro de 'params' y que
    //   antes dejaba pasar una repetición posterior) o cualquier otro fallo inesperado es NoVerificable, y se rechaza. Nunca se
    //   supone que el SDK rechazará lo que aquí no se ha podido mirar.
    // - Sin asignar en el caso normal: cada nombre se guarda como (hash, objeto, posición y longitud en el mensaje), en una
    //   tabla hash abierta sobre stackalloc; si un mensaje tiene muchos nombres, la tabla pasa a arrays alquilados del pool.
    //   El hash (de string.GetHashCode con OrdinalIgnoreCase, con semilla aleatoria por proceso) incluye el objeto; con hash
    //   igual se comparan los nombres, así que una colisión no da un falso positivo.
    // - Sin distinguir mayúsculas (OrdinalIgnoreCase, en UTF-16): el SDK no las distingue en los nombres de 'params' ni de los
    //   objetos de las herramientas (JsonSerializerDefaults.Web), así que "x" y "X" son un nombre repetido.
    // - Un nombre con escapes (\u0061) se compara ya sin escapes (copiado a un búfer de la pila o del pool que vuelve a cero):
    //   "a" y "\u0061" son el mismo nombre para el SDK y aquí también.
    public static class DetectorClavesRepetidas
    {
        // Nombres que caben en la pila; la tabla tiene el doble de huecos.
        private const int NombresEnPila = 64;

        // Lo que se ha visto del mensaje.
        public enum ResultadoEnum
        {
            // JSON válido, sin nombres repetidos en ningún objeto.
            Valido,

            // Algún objeto repite un nombre.
            NombreRepetido,

            // No es JSON válido para las opciones del SDK (sintaxis, profundidad).
            NoEsJson,

            // No se ha podido examinar entero (un nombre o un texto que no se puede decodificar).
            NoVerificable,

            // Un fallo inesperado del propio examen (una excepción que no es de JSON): tampoco pasa (fallo cerrado), con un
            // error que no culpa al mensaje.
            FalloInterno
        }

        public static ResultadoEnum Examinar(ReadOnlySpan<byte> json)
        {
            Span<Nombre> nombres = stackalloc Nombre[NombresEnPila];
            Span<int> huecos = stackalloc int[NombresEnPila * 2];
            Span<int> abiertos = stackalloc int[LecturaDelSdk.MaxProfundidad + 1];
            // Para los nombres con escapes, la copia sin ellos: en la pila si es corto; si no, en un búfer del pool.
            Span<byte> copiaEnPila = stackalloc byte[MaxNombreEnPila];
            byte[]? copiaAlquilada = null;
            Span<char> textoPila = stackalloc char[MaxNombreEnPila];
            Span<char> vistoPila = stackalloc char[MaxNombreEnPila];
            Registro registro = new(json, nombres, huecos, textoPila, vistoPila);
            try
            {
                Utf8JsonReader lector = new(json, LecturaDelSdk.Opciones);
                int siguienteObjeto = 0;
                while (lector.Read())
                {
                    if (lector.TokenType == JsonTokenType.StartObject)
                    {
                        abiertos[lector.CurrentDepth] = siguienteObjeto++;
                        continue;
                    }

                    // Los valores de texto también tienen que poder decodificarse: con un escape \ud800 suelto o UTF-8 no válido,
                    // el SDK los acepta y quien los lee después (el lector de llegadas, el validador, las herramientas) lanza.
                    if (lector.TokenType == JsonTokenType.String && !IsDecodificable(lector.ValueSpan, lector.ValueIsEscaped))
                        return NoVerificable("un texto que no se puede decodificar");

                    if (lector.TokenType != JsonTokenType.PropertyName)
                        continue;

                    int objeto = abiertos[lector.CurrentDepth - 1];
                    if (!lector.ValueIsEscaped)
                    {
                        // Utf8JsonReader no comprueba el UTF-8 de un nombre sin escapes; el SDK lo decodifica después.
                        if (!System.Text.Unicode.Utf8.IsValid(lector.ValueSpan))
                            return NoVerificable("un nombre sin escapes con UTF-8 no válido");
                        if (registro.IsRepetido(lector.ValueSpan, isDelMensaje: true, objeto))
                            return ResultadoEnum.NombreRepetido;
                        continue;
                    }

                    int maximo = lector.ValueSpan.Length;
                    if (maximo > MaxNombreEnPila && (copiaAlquilada is null || copiaAlquilada.Length < maximo))
                    {
                        DevolverCopia(copiaAlquilada);
                        copiaAlquilada = ArrayPool<byte>.Shared.Rent(maximo);
                    }

                    Span<byte> copia = maximo > MaxNombreEnPila ? copiaAlquilada : copiaEnPila;
                    // Lanza InvalidOperationException con un escape que no es UTF-16 válido (\ud800 suelto): NoVerificable.
                    int longitud = lector.CopyString(copia);
                    bool isRepetido = registro.IsRepetido(copia[..longitud], isDelMensaje: false, objeto);
                    copia[..longitud].Clear();
                    if (isRepetido)
                        return ResultadoEnum.NombreRepetido;
                }

                return ResultadoEnum.Valido;
            }
            catch (JsonException ex)
            {
                DepuracionInterna.Escribir($"no es JSON: {ex.Message}");
                return ResultadoEnum.NoEsJson;
            }
            catch (InvalidOperationException ex)
            {
                // Un nombre con un escape que no es UTF-16 válido (\ud800 suelto): GetString lanza al decodificarlo.
                return NoVerificable($"{ex.GetType().Name}: {ex.Message}");
            }
            catch (Exception ex)
            {
                // Fallo cerrado: lo que no se ha podido mirar no pasa. Con su propio resultado: no es un fallo del mensaje.
                DepuracionInterna.Escribir($"fallo interno del examen: {ex.GetType().Name}: {ex.Message}");
                return ResultadoEnum.FalloInterno;
            }
            finally
            {
                registro.Dispose();
                DevolverCopia(copiaAlquilada);
            }
        }

        private static ResultadoEnum NoVerificable(string motivo)
        {
            DepuracionInterna.Escribir($"no verificable: {motivo}");
            return ResultadoEnum.NoVerificable;
        }

        private const int MaxNombreEnPila = 256;

        // Si un texto (tal como va en el mensaje, sin las comillas) se puede decodificar: UTF-8 válido entre los escapes, y
        // cada \uXXXX que es la mitad de un par sustituto, con su pareja justo al lado. Sin copiarlo.
        internal static bool IsDecodificable(ReadOnlySpan<byte> crudo, bool isConEscapes)
        {
            if (!isConEscapes)
                return System.Text.Unicode.Utf8.IsValid(crudo);

            int i = 0;
            while (i < crudo.Length)
            {
                int barra = crudo[i..].IndexOf((byte)'\\');
                if (barra < 0)
                    return System.Text.Unicode.Utf8.IsValid(crudo[i..]);

                if (!System.Text.Unicode.Utf8.IsValid(crudo.Slice(i, barra)))
                    return false;

                i += barra;
                // El lector ya ha comprobado la forma de cada escape (\x o \uXXXX con cuatro dígitos hexadecimales).
                if (crudo[i + 1] != (byte)'u')
                {
                    i += 2;
                    continue;
                }

                int unidad = Hexadecimal(crudo.Slice(i + 2, 4));
                i += 6;
                if (unidad is >= 0xDC00 and <= 0xDFFF)
                    return false;

                if (unidad is >= 0xD800 and <= 0xDBFF)
                {
                    if (i + 6 > crudo.Length || crudo[i] != (byte)'\\' || crudo[i + 1] != (byte)'u' || Hexadecimal(crudo.Slice(i + 2, 4)) is < 0xDC00 or > 0xDFFF)
                        return false;
                    i += 6;
                }
            }

            return true;
        }

        // Cuatro dígitos hexadecimales, sin asignar. Precondición: el lector ya los ha validado (-1 no debería darse).
        private static int Hexadecimal(ReadOnlySpan<byte> cuatro)
        {
            bool isLeido = Utf8Parser.TryParse(cuatro, out ushort unidad, out int leidos, 'X') && leidos == 4;
            Debug.Assert(isLeido, "un escape \\u sin cuatro dígitos hexadecimales que el lector dio por válido");
            return isLeido ? unidad : -1;
        }

        private static void DevolverCopia(byte[]? copia)
        {
            if (copia is null)
                return;

            CryptographicOperations.ZeroMemory(copia);
            PoolAcotado.Devolver(copia);
        }

        // Un nombre: su hash, el objeto al que pertenece y dónde están sus bytes (en el mensaje o, con escapes, en las copias).
        private struct Nombre
        {
            public int Hash;
            public int Objeto;
            public int Inicio;
            public int Longitud;
            public bool IsCopia;
        }

        // La tabla hash abierta de los nombres vistos (huecos: índice del nombre + 1; 0, vacío).
        private ref struct Registro
        {
            private readonly ReadOnlySpan<byte> _json;
            private Span<Nombre> _nombres;
            private Span<int> _huecos;
            private Nombre[]? _nombresAlquilados;
            private int[]? _huecosAlquilados;
            private byte[]? _copias;
            private int _usadoCopias;
            private int _cuantos;

            // Para comparar sin distinguir mayúsculas: los nombres pasados a UTF-16 (en la pila; si son largos, del pool).
            private readonly Span<char> _textoPila;
            private readonly Span<char> _vistoPila;
            private char[]? _textoAlquilado;
            private char[]? _vistoAlquilado;

            public Registro(ReadOnlySpan<byte> json, Span<Nombre> nombres, Span<int> huecos, Span<char> textoPila, Span<char> vistoPila)
            {
                _json = json;
                _nombres = nombres;
                _huecos = huecos;
                _huecos.Clear();
                _textoPila = textoPila;
                _vistoPila = vistoPila;
            }

            // Anota un nombre (ya sin escapes) del objeto 'objeto'; true si ya estaba en él. isDelMensaje: 'bytes' son los del
            // propio mensaje (se guarda su posición); si no, se copian.
            public bool IsRepetido(scoped ReadOnlySpan<byte> bytes, bool isDelMensaje, int objeto)
            {
                Nombre nombre = new() { Objeto = objeto, Longitud = bytes.Length, IsCopia = !isDelMensaje };
                if (isDelMensaje)
                    nombre.Inicio = (int)Unsafe.ByteOffset(ref MemoryMarshal.GetReference(_json), ref MemoryMarshal.GetReference(bytes));
                else
                {
                    AsegurarCopias(bytes.Length);
                    nombre.Inicio = _usadoCopias;
                    bytes.CopyTo(_copias.AsSpan(_usadoCopias));
                    _usadoCopias += bytes.Length;
                }

                // Sin distinguir mayúsculas, como el SDK: sus JsonObject y sus tipos (Web: PropertyNameCaseInsensitive) usan
                // OrdinalIgnoreCase, y "x" y "X" son para él el mismo nombre. Se compara en UTF-16 y con la misma comparación
                // que él, así que coincide en todo, también en lo que NO iguala: con OrdinalIgnoreCase la 'ſ' (U+017F) no es
                // la 's', ni el signo Kelvin (U+212A) la 'k' (medido en .NET 10).
                ReadOnlySpan<char> texto = Texto(bytes, _textoPila, ref _textoAlquilado);
                nombre.Hash = HashCode.Combine(objeto, string.GetHashCode(texto, StringComparison.OrdinalIgnoreCase));

                if (_cuantos + 1 > _huecos.Length / 2)
                    Crecer();

                int mascara = _huecos.Length - 1;
                int i = nombre.Hash & mascara;
                while (_huecos[i] != 0)
                {
                    Nombre visto = _nombres[_huecos[i] - 1];
                    if (visto.Hash == nombre.Hash && visto.Objeto == objeto
                        && MemoryExtensions.Equals(Texto(Bytes(visto), _vistoPila, ref _vistoAlquilado), texto, StringComparison.OrdinalIgnoreCase))
                        return true;
                    i = (i + 1) & mascara;
                }

                _nombres[_cuantos] = nombre;
                _huecos[i] = ++_cuantos;
                return false;
            }

            // El nombre en UTF-16 (ya se ha comprobado que es UTF-8 válido), en 'pila' o en un array del pool que se reutiliza.
            private static ReadOnlySpan<char> Texto(ReadOnlySpan<byte> bytes, Span<char> pila, ref char[]? alquilado)
            {
                Span<char> destino = pila;
                if (bytes.Length > pila.Length)
                {
                    if (alquilado is null || alquilado.Length < bytes.Length)
                    {
                        if (alquilado is not null)
                            PoolAcotado.Devolver(alquilado, isACero: true);
                        alquilado = ArrayPool<char>.Shared.Rent(bytes.Length);
                    }

                    destino = alquilado;
                }

                return destino[..System.Text.Encoding.UTF8.GetChars(bytes, destino)];
            }

            private readonly ReadOnlySpan<byte> Bytes(Nombre nombre) =>
                nombre.IsCopia ? _copias.AsSpan(nombre.Inicio, nombre.Longitud) : _json.Slice(nombre.Inicio, nombre.Longitud);

            private void AsegurarCopias(int longitud)
            {
                if (_copias is not null && _copias.Length - _usadoCopias >= longitud)
                    return;

                byte[] mayor = ArrayPool<byte>.Shared.Rent(Math.Max(256, 2 * (_usadoCopias + longitud)));
                if (_copias is not null)
                {
                    _copias.AsSpan(0, _usadoCopias).CopyTo(mayor);
                    CryptographicOperations.ZeroMemory(_copias.AsSpan(0, _usadoCopias));
                    PoolAcotado.Devolver(_copias);
                }

                _copias = mayor;
            }

            // Doble de huecos (y de nombres), en arrays del pool (Rent puede dar más: se usa lo justo, potencia de dos); los
            // huecos se vuelven a calcular.
            private void Crecer()
            {
                int tamano = _huecos.Length * 2;
                Nombre[] nombres = ArrayPool<Nombre>.Shared.Rent(tamano / 2);
                int[] huecos = ArrayPool<int>.Shared.Rent(tamano);
                _nombres[.._cuantos].CopyTo(nombres);
                Span<int> nuevosHuecos = huecos.AsSpan(0, tamano);
                nuevosHuecos.Clear();
                int mascara = tamano - 1;
                for (int n = 0; n < _cuantos; n++)
                {
                    int i = nombres[n].Hash & mascara;
                    while (nuevosHuecos[i] != 0)
                        i = (i + 1) & mascara;
                    nuevosHuecos[i] = n + 1;
                }

                Devolver();
                _nombresAlquilados = nombres;
                _huecosAlquilados = huecos;
                _nombres = nombres.AsSpan(0, tamano / 2);
                _huecos = nuevosHuecos;
            }

            private void Devolver()
            {
                if (_nombresAlquilados is not null)
                    PoolAcotado.Devolver(_nombresAlquilados);
                if (_huecosAlquilados is not null)
                    PoolAcotado.Devolver(_huecosAlquilados);
                _nombresAlquilados = null;
                _huecosAlquilados = null;
            }

            public void Dispose()
            {
                Devolver();
                if (_textoAlquilado is not null)
                    PoolAcotado.Devolver(_textoAlquilado, isACero: true);
                if (_vistoAlquilado is not null)
                    PoolAcotado.Devolver(_vistoAlquilado, isACero: true);
                _textoAlquilado = null;
                _vistoAlquilado = null;
                if (_copias is null)
                    return;

                CryptographicOperations.ZeroMemory(_copias.AsSpan(0, _usadoCopias));
                PoolAcotado.Devolver(_copias);
                _copias = null;
            }
        }
    }
}
