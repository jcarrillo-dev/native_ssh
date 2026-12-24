using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;

namespace NativeSsh.Transporte
{
    // Filtro de mensaje entrante (stdio y HTTP): el 'texto' de un ssh_input con secreto=true sale del mensaje antes de que el
    // SDK de MCP lo copie. Medido con el SDK 2.2.0 (escaneo de /proc/<pid>/mem): 'params' llega como una copia propia del
    // JSON tal como lo mandó el cliente (copia P, un byte[] del recolector); después el SDK lo vuelve a escribir en un búfer
    // del pool que devuelve sin borrar (copia W), lo vuelve a leer en un byte[] por argumento (copia E) y crea el string del
    // argumento (copia S). Aquí, antes que todo eso:
    // 1. se mira 'secreto' en los bytes de los argumentos (el JsonElement que guarda su JsonObject, leído con UnsafeAccessor:
    //    preguntar al JsonObject lo materializa, y con un nombre repetido lanza y pierde ese JsonElement): con false o sin
    //    él, el camino de siempre, como un argumento normal; con true, el texto se aparta; con cualquier otro valor (p. ej.
    //    "true" como texto), 'texto' pasa a "" para que no llegue a ninguna parte y el validador rechaza 'secreto' con el
    //    mensaje de siempre;
    // 2. el texto se copia ya sin escapes (Utf8JsonReader.CopyString, que desescapa sin búfer intermedio) a un array propio
    //    fijado (SecretoApartado);
    // 3. se pone "" en su lugar en el mensaje y SOLO DESPUÉS, en el finally, se ponen a cero todos los 'texto' de la copia P
    //    (en todas las salidas, también las de rechazo): al revés, si el nodo no se había materializado, el SDK volvería a
    //    escribir los bytes ya a cero;
    // 4. el apartado viaja en los Items del mensaje hasta la herramienta y se pone a cero en el finally de este filtro, que
    //    envuelve toda la llamada (el SDK espera aquí a que la herramienta termine): también si la herramienta falla.
    // Así no llegan a existir W, E ni S con el secreto. Lo que queda fuera de su alcance: el búfer de entrada del transporte
    // (stdio: TransporteStdio lo borra; HTTP: FiltroEntradaHttp) y la propia copia P mientras dura este filtro.
    // Si el texto no se puede apartar con seguridad, la llamada se rechaza sin enviar nada (el apartado lleva el Rechazo y la
    // herramienta lo lanza): un nombre repetido en los argumentos o en 'params' (el SDK se quedaría con el último y el
    // primero no se podría borrar; los transportes rechazan antes todo mensaje con un nombre repetido o que no pueden
    // examinar entero, DetectorClavesRepetidas, con fallo cerrado: esto es la segunda capa, para lo que llegue por otra vía) o
    // un 'texto' con escapes que no son UTF-16 válido (\uD800 suelto).
    public static class FiltroSecretos
    {
        public const string ClaveItems = "native_ssh.secreto";

        internal const string MensajeArgumentosRepetidos = "No se envió la entrada: los argumentos de ssh_input llegaron con propiedades repetidas (dos 'texto' o dos 'secreto', p. ej.) y, con secreto=true, no se puede saber cuál usar sin dejar copias del secreto. Repite la llamada con cada argumento una sola vez.";

        internal const string MensajeTextoNoEsCadena = "No se envió la entrada: con secreto=true, 'texto' debe ser texto (entre comillas), y llegó como otro tipo (un número o una lista, p. ej.); no se repite aquí. Repite la llamada con el texto entre comillas.";

        internal const string MensajeTextoNoValido = "No se envió la entrada: con secreto=true, 'texto' llegó con un escape \\u que no es UTF-16 válido (una mitad de un par sustituto suelta). Repite la llamada con el texto bien codificado.";

        // El JsonElement con que el SDK crea un JsonObject sin materializar (null cuando ya se ha materializado): el campo
        // privado _jsonElement de System.Text.Json. Si cambiara de nombre, MissingFieldException: un ssh_input se rechaza
        // (fallo cerrado, Apartar). Lo cubren las pruebas (FiltroSecretosTests) y las sondas de memoria con el binario AOT.
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_jsonElement")]
        internal static extern ref JsonElement? ElementoDe(JsonObject objeto);

        public static McpMessageHandler Filtro(McpMessageHandler siguiente) => Filtro(siguiente, null);

        // secretos: lo apartado en el transporte (SecretosEntrantes); si la llamada tiene ahí su secreto, ese es el apartado
        // (el mensaje ya no lo lleva). Si no, se aparta de la copia de 'params', como segunda capa.
        // El apartado viaja atado al mensaje (SecretosEntrantes.Tomar), nunca por su id. Con el transporte apartando
        // (secretos no null), un ssh_input con secreto=true que llega sin apartado del transporte tiene ya 'texto' en blanco:
        // es un rechazo, nunca un envío de "" como secreto (fallo cerrado de coherencia).
        public static McpMessageHandler Filtro(McpMessageHandler siguiente, SecretosEntrantes? secretos) =>
            (contexto, token) => (contexto.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } peticion && secretos?.Tomar(contexto.Items, peticion.Id) is { } delTransporte
                    ? delTransporte
                    : Coherente(Apartar(contexto.JsonRpcMessage), secretos)) is { } apartado
                ? ConApartadoAsync(siguiente, contexto, apartado, token)
                : siguiente(contexto, token);

        internal const string MensajeSinApartar = "No se envió la entrada: con secreto=true, el texto no llegó apartado del mensaje, así que no se puede saber qué enviar sin arriesgar el secreto. Repite la llamada.";

        private static SecretoApartado? Coherente(SecretoApartado? segundaCapa, SecretosEntrantes? secretos)
        {
            if (secretos is null || segundaCapa is null || segundaCapa.Rechazo is not null)
                return segundaCapa;
            segundaCapa.Borrar();
            return new SecretoApartado([], 0, MensajeSinApartar);
        }

        // El apartado que dejó el filtro para esta llamada (null si no hay: secreto=false, o una llamada directa sin SDK).
        public static SecretoApartado? Obtener(IDictionary<string, object?>? items) =>
            items is not null && items.TryGetValue(ClaveItems, out object? valor) ? valor as SecretoApartado : null;

        private static async Task ConApartadoAsync(McpMessageHandler siguiente, MessageContext contexto, SecretoApartado apartado, CancellationToken token)
        {
            contexto.Items[ClaveItems] = apartado;
            try
            {
                await siguiente(contexto, token).ConfigureAwait(false);
            }
            finally
            {
                apartado.Borrar();
            }
        }

        // null si el mensaje no es un tools/call de ssh_input con secreto=true y 'texto' de texto (con secreto de un tipo que no
        // es booleano también null, pero sin el texto). Falla cerrado: cualquier excepción (un nombre repetido o que no se puede
        // decodificar al materializar, un campo de System.Text.Json que ya no existe, o cualquier otra) es un rechazo, y los
        // 'texto' de la copia P se ponen a cero en todos los caminos.
        internal static SecretoApartado? Apartar(JsonRpcMessage mensaje)
        {
            if (mensaje is not JsonRpcRequest { Method: RequestMethods.ToolsCall, Params: JsonObject parametros })
                return null;

            // Los bytes de 'params' antes de materializarlo (sigue valiendo después: el JsonDocument no se libera), para poner a
            // cero sus 'texto' si falla algo antes de localizar los argumentos.
            JsonElement? elementoParametros = ElementoDeParametros(parametros);
            JsonObject? argumentos = null;
            JsonElement? elemento = null;
            Lectura lectura = default;
            bool isBorrar = true;
            try
            {
                if (!IsSshInput(parametros, out argumentos))
                {
                    // Otra herramienta o sin 'name': no se aparta nada, pero un 'texto' con 'secreto'
                    // presente y distinto de false no se queda en claro en la copia P.
                    isBorrar = false;
                    BorrarTextosConSecreto(elementoParametros);
                    return null;
                }

                // Sin materializar, los argumentos se miran en sus bytes; si ya están materializados (no tienen nombres
                // repetidos ni ilegibles: si no, habría lanzado), en sus nodos.
                elemento = ElementoDe(argumentos);
                lectura = elemento is { } bytes ? Leer(bytes) : Leer(argumentos);
                if (lectura.Secreto is JsonValueKind.Undefined or JsonValueKind.False && !lectura.HasRepetidos)
                {
                    isBorrar = false;
                    return null;
                }

                return Decidir(parametros, argumentos, lectura);
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"rechazo por {ex.GetType().Name}: {ex.Message}; argumentos {(argumentos is null ? "sin localizar" : "localizados")}");
                if (argumentos is null)
                    BorrarTextosDeParams(elementoParametros);
                else if (elemento is null && lectura.Texto is null)
                    BorrarTextoMaterializado(argumentos);
                return Rechazar(parametros, ex);
            }
            finally
            {
                // Después de cambiar los nodos: los 'texto' de la copia P, a cero.
                if (isBorrar && elemento is { } copiaP)
                    BorrarTextos(copiaP);
                else if (isBorrar && lectura.Texto is { } texto)
                    BorrarTexto(texto);
            }
        }

        // Si es un ssh_input, con sus argumentos (un objeto). Materializa 'params': con un nombre repetido o que no se puede
        // decodificar, lanza (y JsonObject conserva su JsonElement).
        private static bool IsSshInput(JsonObject parametros, [NotNullWhen(true)] out JsonObject? argumentos)
        {
            argumentos = null;
            if (!parametros.TryGetPropertyValue("name", out JsonNode? nombre) || nombre is not JsonValue valorNombre
                || valorNombre.GetValueKind() != JsonValueKind.String || valorNombre.GetValue<string>() != "ssh_input"
                || !parametros.TryGetPropertyValue("arguments", out JsonNode? nodoArgumentos) || nodoArgumentos is not JsonObject objeto)
                return false;

            argumentos = objeto;
            return true;
        }

        // Rechazo: los argumentos pasan a unos mínimos sin nada del mensaje y la herramienta rechaza la llamada con el mensaje.
        // Si ni eso se puede ('params' no se puede materializar), la excepción sale del filtro como error de la petición
        // (el SDK responde un error y no ejecuta ninguna herramienta): nunca se sigue como si nada.
        private static SecretoApartado Rechazar(JsonObject parametros, Exception causa)
        {
            try
            {
                parametros["arguments"] = Minimos();
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"no se pudieron sustituir los argumentos ({ex.GetType().Name}: {ex.Message}): la petición se rechaza entera");
                throw new McpProtocolException(MensajeNoExaminable, causa, McpErrorCode.InvalidRequest);
            }

            return new SecretoApartado([], 0, causa is ArgumentException ? MensajeArgumentosRepetidos : MensajeNoExaminable);
        }

        internal const string MensajeNoExaminable = "No se envió la entrada: los argumentos de ssh_input no se pudieron examinar (un nombre repetido o que no se puede decodificar, p. ej. con un escape \\u de UTF-16 suelto) y, con secreto=true, no se sabe qué llegaría sin dejar copias del secreto. Repite la llamada con los argumentos bien formados.";

        // Sin el JsonElement de los argumentos (p. ej. si _jsonElement ya no existe en otro System.Text.Json): el 'texto' por
        // su nodo materializado, si se puede. Si tampoco, la llamada se rechaza igual (Rechazar) y queda dicho en la traza.
        private static void BorrarTextoMaterializado(JsonObject argumentos)
        {
            try
            {
                if (argumentos.TryGetPropertyValue("texto", out JsonNode? nodo) && nodo is JsonValue valor && valor.TryGetValue(out JsonElement texto))
                    BorrarTexto(texto);
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"no se pudo poner a cero el texto por su nodo ({ex.GetType().Name}: {ex.Message}): la llamada se rechaza igual");
            }
        }

        // El JsonElement de 'params' sin materializar, o null (ya materializado, o si _jsonElement ya no existiera en otro
        // System.Text.Json: entonces un ssh_input se rechaza igual más abajo, al leer el de sus argumentos).
        private static JsonElement? ElementoDeParametros(JsonObject parametros)
        {
            try
            {
                return ElementoDe(parametros);
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"sin el JsonElement de 'params': {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        // Con 'params' que no se pudo materializar o sin localizar los argumentos: todos los 'texto' de todos sus 'arguments', a cero.
        private static void BorrarTextosDeParams(JsonElement? elemento)
        {
            if (elemento is not { ValueKind: JsonValueKind.Object } elementoParametros)
                return;

            foreach (JsonProperty propiedad in elementoParametros.EnumerateObject())
                if (IsNombre(propiedad, "arguments"u8) && propiedad.Value.ValueKind == JsonValueKind.Object)
                    BorrarTextos(propiedad.Value);
        }

        // Los 'texto' de los 'arguments' de 'params' que llevan 'secreto' presente y distinto de false, a cero en la copia P (sin
        // 'params' sin materializar no hay copia P que borrar: el transporte ya los apartó del mensaje).
        private static void BorrarTextosConSecreto(JsonElement? elemento)
        {
            if (elemento is not { ValueKind: JsonValueKind.Object } elementoParametros)
                return;

            foreach (JsonProperty propiedad in elementoParametros.EnumerateObject())
                if (IsNombre(propiedad, "arguments"u8) && propiedad.Value.ValueKind == JsonValueKind.Object && Leer(propiedad.Value).Secreto is not (JsonValueKind.Undefined or JsonValueKind.False))
                    BorrarTextos(propiedad.Value);
        }

        // Si el nombre de la propiedad es 'nombre' (ASCII), sin distinguir mayúsculas como el JsonObject del SDK
        // (OrdinalIgnoreCase): «Texto» es 'texto'. Se compara sin JsonProperty.NameEquals ni Name, que lanzan con un escape
        // \ud800 suelto: con los bytes del mensaje, sin escapes (desescapados aquí, en la pila) y pasados a UTF-16. Un nombre con
        // un escape no válido o con UTF-8 no válido no puede ser ninguno de los que se buscan: no lo es (y el transporte ya
        // rechaza esos mensajes).
        private static bool IsNombre(JsonProperty propiedad, ReadOnlySpan<byte> nombre)
        {
            Debug.Assert(nombre.Length <= MaxNombreBuscado, "los nombres que se buscan caben en la pila");
            ReadOnlySpan<byte> crudo = JsonMarshal.GetRawUtf8PropertyName(propiedad);
            // Cada carácter ocupa como mucho 6 bytes (\u0061); OrdinalIgnoreCase compara carácter a carácter.
            if (crudo.Length < nombre.Length || crudo.Length > 6 * nombre.Length)
                return false;

            Span<byte> sinEscapes = stackalloc byte[6 * MaxNombreBuscado];
            scoped ReadOnlySpan<byte> utf8 = crudo;
            if (crudo.IndexOf((byte)'\\') >= 0)
            {
                Span<byte> entrecomillado = stackalloc byte[(6 * MaxNombreBuscado) + 2];
                entrecomillado[0] = (byte)'"';
                crudo.CopyTo(entrecomillado[1..]);
                entrecomillado[crudo.Length + 1] = (byte)'"';
                try
                {
                    Utf8JsonReader lector = new(entrecomillado[..(crudo.Length + 2)]);
                    if (!lector.Read())
                        return false;
                    utf8 = sinEscapes[..lector.CopyString(sinEscapes)];
                }
                catch (Exception ex) when (ex is InvalidOperationException or JsonException)
                {
                    // Un escape que no es UTF-16 válido (\ud800 suelto): no puede ser un nombre ASCII. No es un fallo abierto: lo
                    // que se busca nunca tiene esa forma.
                    DepuracionInterna.Escribir($"nombre con un escape no válido, no es '{Encoding.ASCII.GetString(nombre)}': {ex.Message}");
                    return false;
                }
            }

            if (!System.Text.Unicode.Utf8.IsValid(utf8))
                return false;

            Span<char> texto = stackalloc char[6 * MaxNombreBuscado];
            Span<char> buscado = stackalloc char[MaxNombreBuscado];
            int longitud = Encoding.UTF8.GetChars(utf8, texto);
            _ = Encoding.ASCII.GetChars(nombre, buscado);
            return MemoryExtensions.Equals(texto[..longitud], buscado[..nombre.Length], StringComparison.OrdinalIgnoreCase);
        }

        // El más largo de los nombres que se buscan ('arguments').
        private const int MaxNombreBuscado = 9;

        // Lo que importa de los argumentos: el tipo de 'secreto' (Undefined si no está), el primer 'texto' (si es del
        // mensaje) y si 'secreto' o 'texto' se repiten.
        private readonly record struct Lectura(JsonValueKind Secreto, JsonElement? Texto, bool IsTextoDeTexto, bool HasRepetidos);

        private static Lectura Leer(JsonElement argumentos)
        {
            JsonValueKind secreto = JsonValueKind.Undefined;
            JsonElement? texto = null;
            int secretos = 0;
            int textos = 0;
            foreach (JsonProperty propiedad in argumentos.EnumerateObject())
                if (IsNombre(propiedad, "secreto"u8) && secretos++ == 0)
                    secreto = propiedad.Value.ValueKind;
                else if (IsNombre(propiedad, "texto"u8) && textos++ == 0)
                    texto = propiedad.Value;

            return new Lectura(secreto, texto, texto?.ValueKind == JsonValueKind.String, secretos > 1 || textos > 1);
        }

        private static Lectura Leer(JsonObject argumentos)
        {
            JsonValueKind secreto = argumentos.TryGetPropertyValue("secreto", out JsonNode? nodoSecreto) ? nodoSecreto?.GetValueKind() ?? JsonValueKind.Null : JsonValueKind.Undefined;
            JsonElement? texto = argumentos.TryGetPropertyValue("texto", out JsonNode? nodoTexto) && nodoTexto is JsonValue valor && valor.TryGetValue(out JsonElement elemento) ? elemento : null;
            return new Lectura(secreto, texto, nodoTexto?.GetValueKind() == JsonValueKind.String, false);
        }

        // Con secreto presente y distinto de false (o nombres repetidos): qué se hace con el texto. Cambia solo los nodos; los
        // bytes los borra quien llama.
        private static SecretoApartado? Decidir(JsonObject parametros, JsonObject argumentos, Lectura lectura)
        {
            if (lectura.HasRepetidos)
            {
                parametros["arguments"] = Minimos();
                return new SecretoApartado([], 0, MensajeArgumentosRepetidos);
            }

            // Sin 'texto' (o null, que no lleva nada): el validador lo pide.
            if (lectura.Texto is null or { ValueKind: JsonValueKind.Null } && !lectura.IsTextoDeTexto)
                return null;

            if (lectura.Secreto != JsonValueKind.True)
            {
                // 'secreto' de un tipo que no es booleano: el validador lo rechaza con su mensaje; el texto (de cualquier tipo) no
                // llega a nadie.
                argumentos["texto"] = string.Empty;
                return null;
            }

            if (!lectura.IsTextoDeTexto)
            {
                // Con secreto=true, un 'texto' que no es una cadena (un PIN sin comillas, una lista): se rechaza sin que llegue al
                // validador, que repetiría su valor en el mensaje de error.
                argumentos["texto"] = string.Empty;
                return new SecretoApartado([], 0, MensajeTextoNoEsCadena);
            }

            return lectura.Texto is { } texto ? ApartarTexto(argumentos, texto) : ApartarString(argumentos);
        }

        // Unos argumentos mínimos válidos, sin nada del mensaje (la herramienta rechaza la llamada con el Rechazo).
        private static JsonObject Minimos() => new() { ["id"] = string.Empty, ["texto"] = string.Empty };

        // No viene de los bytes del mensaje (no lo crea así el SDK): ya es un string, que no se puede borrar; se aparta igual
        // para que no se creen más copias.
        private static SecretoApartado ApartarString(JsonObject argumentos)
        {
            string valor = argumentos["texto"]!.GetValue<string>();
            byte[] copia = GC.AllocateArray<byte>(Encoding.UTF8.GetByteCount(valor), pinned: true);
            int escritos = Encoding.UTF8.GetBytes(valor, copia);
            try
            {
                argumentos["texto"] = string.Empty;
            }
            catch (Exception ex)
            {
                // Relanza (Apartar lo convierte en rechazo); la copia no llega a nadie: a cero.
                DepuracionInterna.Escribir($"no se pudo quitar el texto del nodo ({ex.GetType().Name}: {ex.Message}): copia a cero");
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(copia);
                throw;
            }

            return new SecretoApartado(copia, escritos, null);
        }

        private static SecretoApartado ApartarTexto(JsonObject argumentos, JsonElement elemento)
        {
            Debug.Assert(elemento.ValueKind == JsonValueKind.String, "IsTextoDeTexto");
            // Con comillas y escapes, tal como llegó (copia P). El valor sin escapes nunca es más largo.
            ReadOnlySpan<byte> crudo = JsonMarshal.GetRawUtf8Value(elemento);
            byte[] destino = GC.AllocateArray<byte>(crudo.Length, pinned: true);
            int longitud = 0;
            string? rechazo = null;
            try
            {
                Utf8JsonReader lector = new(crudo);
                _ = lector.Read();
                longitud = lector.CopyString(destino);
            }
            catch (InvalidOperationException ex)
            {
                DepuracionInterna.Escribir($"texto secreto con un escape no válido en la copia de 'params': {ex.Message}");
                rechazo = MensajeTextoNoValido;
            }

            // El nodo nuevo (""); la copia P la pone a cero el finally de Apartar. Si cambiar el nodo lanza (materializar unos
            // argumentos con un nombre repetido o que no se puede decodificar), el apartado no llega a nadie: a cero aquí.
            try
            {
                argumentos["texto"] = string.Empty;
            }
            catch (Exception ex)
            {
                // Relanza (Apartar lo convierte en rechazo); el apartado no llega a nadie: a cero.
                DepuracionInterna.Escribir($"no se pudo quitar el texto del nodo ({ex.GetType().Name}: {ex.Message}): apartado a cero");
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(destino);
                throw;
            }

            if (rechazo is null)
                return new SecretoApartado(destino, longitud, null);

            System.Security.Cryptography.CryptographicOperations.ZeroMemory(destino);
            return new SecretoApartado([], 0, rechazo);
        }

        // Todos los 'texto' de texto de unos argumentos, a cero en la copia P (sin las comillas).
        private static void BorrarTextos(JsonElement argumentos)
        {
            foreach (JsonProperty propiedad in argumentos.EnumerateObject())
                if (IsNombre(propiedad, "texto"u8))
                    BorrarTexto(propiedad.Value);
        }

        // Una cadena, a cero sin las comillas; otro valor (número, lista, objeto), con espacios. Solo después de haber cambiado
        // su nodo: esos bytes ya no los lee nadie.
        private static void BorrarTexto(JsonElement texto)
        {
            if (texto.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return;

            ReadOnlySpan<byte> crudo = JsonMarshal.GetRawUtf8Value(texto);
            Span<byte> bytes = MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(crudo), crudo.Length);
            if (texto.ValueKind == JsonValueKind.String)
                bytes[1..^1].Clear();
            else
                bytes.Fill((byte)' ');
        }
    }
}
