using System.Text.Json;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;

namespace NativeSsh.Transporte
{
    // El texto de un ssh_input con secreto=true sale del mensaje en el propio transporte (stdio y HTTP), sobre los bytes tal
    // como llegaron y ANTES de que el SDK de MCP los lea: el SDK no llega a tener ninguna copia del secreto. Antes, el filtro
    // de mensaje (FiltroSecretos) lo apartaba de la copia de 'params' que ya había hecho el SDK, y todo lo que el SDK rechaza o
    // desvía antes de ese filtro (un 'id' o un 'jsonrpc' no válidos tras 'params', una notificación, otro método, una cabecera
    // o una sesión HTTP no válidas, un '_meta' que no entiende) dejaba esa copia sin borrar. No hay un punto común en el SDK
    // donde ponerla a cero, así que se quita antes.
    // - Apartar: en un mensaje ya examinado (DetectorClavesRepetidas: sin nombres repetidos, ni siquiera por mayúsculas), mira
    //   'params' (como el SDK, el nombre del sobre distingue mayúsculas) y en él 'name' y 'arguments' (sin distinguirlas, como
    //   CallToolRequestParams); si 'secreto' está y no es false, el valor de 'texto' se sustituye en el propio búfer por ""
    //   seguido de espacios (el JSON sigue siendo válido y de la misma longitud), sea cual sea 'name'. Si 'name' es ssh_input
    //   (o no se puede leer: fallo cerrado), con secreto=true y 'texto' de texto, el texto ya sin escapes queda en un
    //   SecretoApartado (array fijado); con otro tipo, un apartado con el rechazo; con 'secreto' de otro tipo, nada (el
    //   validador lo rechaza). Con otro 'name' (o sin él) no se aparta nada: la llamada no es un ssh_input.
    // - El apartado va atado a SU mensaje, nunca a su id (un id lo puede repetir otro cliente, o el mismo): por HTTP, en
    //   ActualHttp (un AsyncLocal que pone FiltroEntradaHttp para su petición: el filtro de mensaje corre en el flujo asíncrono
    //   de esa petición, medido con el SDK 2.2.0 sin estado, MedidaFlujoHttpTests) y se pone a cero al terminar la petición;
    //   por stdio, en los Items del propio mensaje (JsonRpcMessage.Context, que el SDK comparte con MessageContext.Items).
    //   Por stdio (un solo cliente) se anota además por id, solo el de las peticiones tools/call (Anotar, tras deserializar:
    //   una respuesta del cliente con el mismo id no es otra petición y no se anota), desde que llega hasta que se responde a
    //   ese id (no hasta que la llamada lo toma), para dos cosas: un id repetido en vuelo convierte en rechazo el apartado de
    //   todas las que lo llevan (no se puede saber a cuál responde cada respuesta), haya tomado ya la primera su texto o no,
    //   mientras no lo haya empezado a usar (SecretoApartado.Reclamar: si ya lo usó, fue a su propio shell y sigue; la nueva
    //   se rechaza igual); y al responder a ese id lo que ninguna llamada tomó (el SDK rechazó el mensaje) pasa a cero y a
    //   rechazo. Antes la anotación se quitaba al tomarlo, y una segunda que llegaba después no se rechazaba. Ninguna de las
    //   dos cosas puede entregar el secreto de un mensaje a otro: como mucho, lo convierte en rechazo (fallo cerrado).
    public sealed class SecretosEntrantes
    {
        internal const string MensajeIdRepetido = "No se envió la entrada: llegó otra petición con el mismo id mientras esta seguía pendiente, y con secreto=true no se puede saber a cuál pertenece cada texto. Repite la llamada con un id único.";

        internal const string MensajeNoEsDeEstaLlamada = "No se envió la entrada: el texto secreto apartado no corresponde a esta llamada (ya lo usó otra, o su petición ya había terminado), así que no se envía. Repite la llamada.";

        // Clave de los Items del mensaje (stdio) donde va su retenido.
        internal const string ClaveItems = "native_ssh.retenido";

        // HTTP: el retenido de la petición en curso (lo pone FiltroEntradaHttp para su flujo asíncrono).
        internal static readonly AsyncLocal<SecretoRetenido?> ActualHttp = new();

        // Las peticiones en vuelo de cada id (casi siempre una; más, solo con un id repetido, y entonces todas son rechazos).
        private readonly Lock _candado = new();
        private readonly Dictionary<RequestId, List<SecretoRetenido>> _porId = [];

        // Para las pruebas.
        internal int Pendientes
        {
            get
            {
                lock (_candado)
                    return _porId.Count;
            }
        }

        // Extraer y Anotar seguidos, para un mensaje que se sabe que es una petición tools/call (las pruebas).
        public SecretoRetenido? Apartar(Span<byte> mensaje) => Anotar(Extraer(mensaje));

        // stdio: anota por id el retenido de un mensaje que YA se sabe que es una petición tools/call (TransporteStdio lo llama
        // tras deserializarlo), y lo devuelve para ponerlo en los Items de ESE mensaje (null si no hay, o si no tiene id:
        // entonces ya está a cero). Lo que no es una petición tools/call (una respuesta o un error del cliente, cuyos ids son
        // otro espacio, u otro método) no se anota: no lo tomará ninguna llamada, y anotarlo convertía en rechazo una llamada
        // en vuelo con el mismo id; quien llama lo suelta con Soltar.
        public SecretoRetenido? Anotar(SecretoRetenido? retenido)
        {
            if (retenido is null)
                return null;

            if (retenido.Id is not { } id)
            {
                // Nadie lo pedirá (sin id, el SDK no lo trata como una llamada).
                DepuracionInterna.Escribir("secreto de un mensaje sin id que se pueda leer: a cero");
                retenido.Rechazar(MensajeNoEsDeEstaLlamada);
                return null;
            }

            lock (_candado)
            {
                if (!_porId.TryGetValue(id, out List<SecretoRetenido>? enVuelo))
                    _porId[id] = enVuelo = [];
                if (enVuelo.Count > 0)
                {
                    // Otra petición con el mismo id aún en vuelo (la haya tomado ya su llamada o no): ninguna se envía, salvo la
                    // que ya empezó a usar su texto.
                    DepuracionInterna.Escribir($"id repetido en vuelo ({id}): se rechazan todas");
                    foreach (SecretoRetenido otro in enVuelo)
                        otro.Anular(MensajeIdRepetido);
                    retenido.Rechazar(MensajeIdRepetido);
                }

                enVuelo.Add(retenido);
            }

            return retenido;
        }

        // HTTP y pruebas: aparta el secreto de 'mensaje' sin anotarlo en ningún sitio; quien llama lo ata a su mensaje y lo
        // pone a cero al terminar (Rechazar o Borrar).
        public static SecretoRetenido? Extraer(Span<byte> mensaje)
        {
            Encontrado encontrado = Buscar(mensaje);
            if (encontrado.Texto is not { } texto || !encontrado.IsSecreto)
                return null;

            SecretoApartado? apartado = null;
            ReadOnlySpan<byte> crudo = mensaje.Slice(texto.Inicio, texto.Longitud);
            if (encontrado.Secreto == JsonTokenType.True && encontrado.IsSshInputPosible)
                apartado = texto.Tipo == JsonTokenType.String ? Copiar(crudo) : new SecretoApartado([], 0, FiltroSecretos.MensajeTextoNoEsCadena);

            // El valor, fuera del búfer: "" y espacios hasta su longitud. Un valor de un solo byte (un número de un dígito: un PIN
            // sin comillas) no deja sitio para "": pasa a ser otro dígito, 0 (o 1 si era 0: no queda copia del valor), y el JSON sigue
            // siendo válido y de la misma longitud, con 'texto' sin ser una cadena (con secreto=true, el rechazo de arriba). Antes, CopyTo lanzaba y por stdio el
            // transporte se desconectaba con todas las sesiones.
            Span<byte> valor = mensaje.Slice(texto.Inicio, texto.Longitud);
            if (valor.Length < 2)
                valor.Fill(valor[0] == (byte)'0' ? (byte)'1' : (byte)'0');
            else
            {
                valor.Fill((byte)' ');
                "\"\""u8.CopyTo(valor);
            }

            return apartado is null ? null : new SecretoRetenido(encontrado.Id, apartado);
        }

        // El retenido de la llamada 'id' (stdio: el de sus Items; HTTP: el de su petición), una sola vez; si su id no es el de
        // la llamada, un rechazo (fallo cerrado). null si el mensaje no traía ninguno.
        public SecretoApartado? Tomar(IDictionary<string, object?>? items, RequestId id)
        {
            SecretoRetenido? retenido = items is not null && items.TryGetValue(ClaveItems, out object? valor) ? valor as SecretoRetenido : null;
            if (retenido is null)
            {
                retenido = ActualHttp.Value;
                ActualHttp.Value = null;
            }

            if (retenido is null)
                return null;

            // Sigue anotado hasta que se responde a su id (Descartar): una petición con el mismo id que llegue mientras tanto se
            // rechaza, y esta también si aún no ha empezado a usar su texto.
            return retenido.Tomar(id);
        }

        // stdio: el mensaje de 'retenido' no es un tools/call (ninguna llamada lo tomará): a cero y a rechazo, y fuera SOLO
        // su propia anotación por id (TryRemove de la pareja: la de otra petición con el mismo id no se toca).
        internal void Soltar(SecretoRetenido retenido)
        {
            DepuracionInterna.Escribir("secreto de un mensaje que no es un tools/call: a cero");
            retenido.Rechazar(MensajeNoEsDeEstaLlamada);
            if (retenido.Id is { } id)
                lock (_candado)
                    if (_porId.TryGetValue(id, out List<SecretoRetenido>? enVuelo) && enVuelo.Remove(retenido) && enVuelo.Count == 0)
                        _ = _porId.Remove(id);
        }

        // stdio: se ha respondido a una petición 'id': deja de estar en vuelo una de las anotadas con él. Lo que ninguna llamada
        // tomó (el SDK rechazó el mensaje), a cero y a rechazo; con un id repetido en vuelo, todas eran ya rechazos, y sale la
        // primera que no se tomó (si no, la primera): cuántas siguen en vuelo es lo que cuenta para rechazar otra.
        public void Descartar(RequestId id)
        {
            SecretoRetenido? respondido = null;
            lock (_candado)
            {
                if (!_porId.TryGetValue(id, out List<SecretoRetenido>? enVuelo))
                    return;
                foreach (SecretoRetenido retenido in enVuelo)
                    if (!retenido.IsTomado)
                    {
                        respondido = retenido;
                        break;
                    }

                respondido ??= enVuelo[0];
                _ = enVuelo.Remove(respondido);
                if (enVuelo.Count == 0)
                    _ = _porId.Remove(id);
            }

            DepuracionInterna.Escribir($"respondida {id}: lo apartado que no tomó ninguna llamada, a cero");
            respondido.Rechazar(MensajeIdRepetido);
        }

        // Al cerrar: todo a cero.
        public void Vaciar()
        {
            lock (_candado)
            {
                foreach (List<SecretoRetenido> enVuelo in _porId.Values)
                    foreach (SecretoRetenido retenido in enVuelo)
                        retenido.Anular(MensajeIdRepetido);
                _porId.Clear();
            }
        }

        private static SecretoApartado Copiar(ReadOnlySpan<byte> crudo)
        {
            byte[] destino = GC.AllocateArray<byte>(crudo.Length, pinned: true);
            try
            {
                Utf8JsonReader lector = new(crudo);
                _ = lector.Read();
                return new SecretoApartado(destino, lector.CopyString(destino), null);
            }
            catch (InvalidOperationException ex)
            {
                // Un escape que no es UTF-16 válido (\ud800 suelto): rechazo, como el SDK no lo admite.
                DepuracionInterna.Escribir($"texto secreto con un escape no válido: {ex.Message}");
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(destino);
                return new SecretoApartado([], 0, FiltroSecretos.MensajeTextoNoValido);
            }
        }

        // Dónde está el valor de 'texto' en el mensaje (con sus comillas, si es una cadena) y de qué tipo.
        private readonly record struct Valor(int Inicio, int Longitud, JsonTokenType Tipo);

        // Lo que importa del mensaje: el id, si es un ssh_input (o no se sabe), el tipo de 'secreto' y dónde está 'texto'.
        // IsSecreto no mira el nombre: con 'secreto' presente y distinto de false, el 'texto' sale
        // del mensaje sea cual sea 'name' (sin él, null, «SSH_INPUT» u otra herramienta). Antes solo salía si podía ser
        // ssh_input, y el SDK guardaba el resto con el secreto en claro hasta rechazar la llamada.
        // Solo un ssh_input (o lo que no se sabe si lo es) se queda con el texto apartado; lo demás no lo toma nadie.
        private readonly record struct Encontrado(RequestId? Id, bool IsSshInputPosible, JsonTokenType? Secreto, Valor? Texto)
        {
            public bool IsSecreto => Secreto is { } tipo && tipo != JsonTokenType.False;
        }

        // Precondición: 'mensaje' es JSON válido sin nombres repetidos (lo ha examinado DetectorClavesRepetidas).
        private static Encontrado Buscar(ReadOnlySpan<byte> mensaje)
        {
            RequestId? id = TransporteStdio.TryRecuperarId(mensaje, out RequestId leido) ? leido : null;
            Utf8JsonReader lector = new(mensaje, LecturaDelSdk.Opciones);
            if (!lector.Read() || lector.TokenType != JsonTokenType.StartObject)
                return new Encontrado(id, false, null, null);

            while (lector.Read() && lector.TokenType == JsonTokenType.PropertyName)
            {
                bool isParams = lector.ValueTextEquals("params"u8);
                _ = lector.Read();
                if (isParams && lector.TokenType == JsonTokenType.StartObject)
                    return BuscarEnParams(ref lector, id);
                lector.Skip();
            }

            return new Encontrado(id, false, null, null);
        }

        private static Encontrado BuscarEnParams(ref Utf8JsonReader lector, RequestId? id)
        {
            bool isSshInputPosible = true;
            bool isNombreVisto = false;
            JsonTokenType? secreto = null;
            Valor? texto = null;
            while (lector.Read() && lector.TokenType == JsonTokenType.PropertyName)
            {
                bool isName = IsNombre(ref lector, "name");
                bool isArguments = IsNombre(ref lector, "arguments");
                _ = lector.Read();
                if (isName)
                {
                    isNombreVisto = true;
                    isSshInputPosible = lector.TokenType != JsonTokenType.String || IsSshInput(ref lector);
                }
                else if (isArguments && lector.TokenType == JsonTokenType.StartObject)
                {
                    while (lector.Read() && lector.TokenType == JsonTokenType.PropertyName)
                    {
                        bool isSecreto = IsNombre(ref lector, "secreto");
                        bool isTexto = IsNombre(ref lector, "texto");
                        _ = lector.Read();
                        int inicio = (int)lector.TokenStartIndex;
                        JsonTokenType tipo = lector.TokenType;
                        lector.Skip();
                        if (isSecreto)
                            secreto = tipo;
                        else if (isTexto && tipo != JsonTokenType.Null)
                            texto = new Valor(inicio, (int)lector.BytesConsumed - inicio, tipo);
                    }

                    continue;
                }

                lector.Skip();
            }

            return new Encontrado(id, isSshInputPosible && isNombreVisto, secreto, texto);
        }

        // El nombre de la herramienta: se compara como lo busca el SDK (exacto); si no se puede leer, puede ser ssh_input.
        private static bool IsSshInput(ref Utf8JsonReader lector)
        {
            try
            {
                return lector.ValueTextEquals("ssh_input"u8);
            }
            catch (InvalidOperationException ex)
            {
                DepuracionInterna.Escribir($"nombre de herramienta que no se puede leer, se trata como ssh_input: {ex.Message}");
                return true;
            }
        }

        // Lo que el transporte no deja pasar al SDK aunque sea JSON válido: el apartado de 'texto' (Extraer) solo sabe
        // mirar 'params.arguments' con 'params' y 'arguments' objetos, y todo lo demás llegaba entero al SDK, que lo leía en strings
        // y en sus búferes (medido con el escáner de memoria: un lote, 'params' o 'arguments' en una lista, un 'secreto' en un
        // objeto anidado o 'text' en lugar de 'texto' dejaban el secreto en claro). Se rechaza el mensaje entero y quien llama
        // pone el búfer a cero; el error dice qué estaba mal, nunca un valor ni un nombre del mensaje.
        // - La raíz tiene que ser un objeto (un lote es una lista: MensajeLote, el mismo texto que ya daba stdio).
        // - 'params' (en la raíz; el sobre distingue mayúsculas, como el SDK) y 'arguments' (en 'params', sin distinguirlas, como
        //   CallToolRequestParams) tienen que ser objetos; null vale como si no estuvieran (no llevan nada).
        // - 'secreto' (sin distinguir mayúsculas y ya sin escapes, como lo lee el SDK) solo puede estar directamente en
        //   'params.arguments'; en cualquier otro objeto, a cualquier profundidad, se rechaza.
        // - Con 'secreto' en 'params.arguments', este solo admite los argumentos de ssh_input (ArgumentosSshInput), y solo
        //   'texto' puede ser un objeto o una lista (lo aparta Extraer entero); un secreto en otro argumento llegaría al SDK.
        // Precondición: 'mensaje' es JSON válido sin nombres repetidos (DetectorClavesRepetidas). Se lee con las opciones del SDK
        // (LecturaDelSdk, las mismas que el examen) y entero, también lo que hay detrás de un motivo de forma: lo que no se
        // puede leer así no sale como excepción (por stdio tiraba el transporte; por HTTP, un 500), sino que pone 'examen' en
        // NoEsJson (el mismo error que da el examen: gana lo que él habría visto) o, con otro fallo, en FalloInterno, y quien
        // llama rechaza el mensaje y pone el búfer a cero. Ni la respuesta ni la traza llevan nada del mensaje.
        internal static string? MotivoRechazo(ReadOnlySpan<byte> mensaje, ref DetectorClavesRepetidas.ResultadoEnum examen) =>
            MotivoRechazo(mensaje, ref examen, out _);

        // 'posicion': con un motivo, el byte del mensaje donde estaba el lector al decidir (el valor que no es un objeto, el valor
        // del 'secreto' fuera de sitio o el final del valor que se miró entero), para el log, que no lleva nada del mensaje; si
        // no, 0.
        internal static string? MotivoRechazo(ReadOnlySpan<byte> mensaje, ref DetectorClavesRepetidas.ResultadoEnum examen, out long posicion)
        {
            posicion = 0;
            Utf8JsonReader lector = new(mensaje, LecturaDelSdk.Opciones);
            try
            {
                string? motivo = MotivoDeForma(ref lector);
                if (motivo is not null)
                    posicion = lector.TokenStartIndex;
                while (lector.Read())
                {
                }

                return motivo;
            }
            catch (JsonException ex)
            {
                DepuracionInterna.Escribir($"forma: el mensaje no se puede leer con las opciones del SDK (byte {ex.BytePositionInLine})");
                examen = DetectorClavesRepetidas.ResultadoEnum.NoEsJson;
                return null;
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"forma: fallo inesperado al leer el mensaje: {ex.GetType().Name}");
                examen = DetectorClavesRepetidas.ResultadoEnum.FalloInterno;
                return null;
            }
        }

        // El motivo de rechazo por la forma (el lector, antes del primer token); al salir, donde lo haya decidido.
        private static string? MotivoDeForma(ref Utf8JsonReader lector)
        {
            if (!lector.Read())
                return MensajeNoEsObjeto;
            if (lector.TokenType == JsonTokenType.StartArray)
                return TransporteStdio.MensajeLote;
            if (lector.TokenType != JsonTokenType.StartObject)
                return MensajeNoEsObjeto;

            while (lector.Read() && lector.TokenType == JsonTokenType.PropertyName)
            {
                bool isParams = lector.ValueTextEquals("params"u8);
                bool isSecreto = !isParams && IsNombre(ref lector, "secreto");
                _ = lector.Read();
                if (isSecreto)
                    return MensajeSecretoFuera;
                if (isParams && lector.TokenType == JsonTokenType.StartObject)
                {
                    if (MotivoEnParams(ref lector) is { } motivo)
                        return motivo;
                    continue;
                }

                if (isParams && lector.TokenType != JsonTokenType.Null)
                    return MensajeParamsNoObjeto;
                if (HaySecretoDentro(ref lector))
                    return MensajeSecretoFuera;
            }

            return null;
        }

        // Dentro de 'params' (el lector, en su StartObject); al salir, en su EndObject. Se mira entero antes de decidir: 'name'
        // puede venir detrás de 'arguments'.
        private static string? MotivoEnParams(ref Utf8JsonReader lector)
        {
            bool isNombreVisto = false;
            bool isSshInputPosible = false;
            bool isAjena = false;
            while (lector.Read() && lector.TokenType == JsonTokenType.PropertyName)
            {
                bool isName = IsNombre(ref lector, "name");
                bool isArguments = !isName && IsNombre(ref lector, "arguments");
                bool isSecreto = !isName && !isArguments && IsNombre(ref lector, "secreto");
                _ = lector.Read();
                if (isSecreto)
                    return MensajeSecretoFuera;
                if (isName)
                {
                    isNombreVisto = true;
                    isSshInputPosible = lector.TokenType != JsonTokenType.String || IsSshInput(ref lector);
                }

                if (isArguments && lector.TokenType == JsonTokenType.StartObject)
                {
                    if (MotivoEnArguments(ref lector, out isAjena) is { } motivo)
                        return motivo;
                    continue;
                }

                if (isArguments && lector.TokenType != JsonTokenType.Null)
                    return MensajeArgumentosNoObjeto;
                if (HaySecretoDentro(ref lector))
                    return MensajeSecretoFuera;
            }

            // Sin 'secreto' (con él ya lo decidió MotivoEnArguments, sea cual sea 'name'), solo los argumentos de ssh_input si la
            // llamada es (o puede ser) un ssh_input: con una errata en 'secreto' (secret, isSecret, ſecreto…) el texto no se aparta,
            // y el SDK lo guardaba en claro hasta rechazar el argumento desconocido. Las demás herramientas no llevan nada que el
            // transporte aparte: su argumento desconocido lo rechaza la validación de la herramienta sin ejecutar nada
            // (ValidadorArgumentos).
            return isAjena && isNombreVisto && isSshInputPosible ? MensajeArgumentosAjenosSshInput : null;
        }

        // Dentro de 'params.arguments' (el lector, en su StartObject); al salir, en su EndObject. Se mira entero antes de decidir:
        // 'secreto' puede venir detrás de las demás. isAjena: lleva algo que no es de ssh_input (un argumento que no es suyo, o
        // uno que no es 'texto' en un objeto o una lista); sin 'secreto', el rechazo lo decide quien llama, con 'name'.
        private static string? MotivoEnArguments(ref Utf8JsonReader lector, out bool isAjena)
        {
            bool isConSecreto = false;
            isAjena = false;
            while (lector.Read() && lector.TokenType == JsonTokenType.PropertyName)
            {
                bool isSecreto = IsNombre(ref lector, "secreto");
                bool isTexto = !isSecreto && IsNombre(ref lector, "texto");
                bool isDeSshInput = isSecreto || isTexto || IsArgumentoSshInput(ref lector);
                _ = lector.Read();
                isConSecreto |= isSecreto;
                bool isEstructurado = lector.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray;
                isAjena |= !isDeSshInput || (isEstructurado && !isTexto);
                if (HaySecretoDentro(ref lector))
                    return MensajeSecretoFuera;
            }

            return isConSecreto && isAjena ? MensajeArgumentosConSecreto : null;
        }

        // El valor en que está el lector (un escalar, un objeto o una lista) lleva una propiedad 'secreto' a cualquier
        // profundidad; al salir, el lector está en su último token.
        private static bool HaySecretoDentro(ref Utf8JsonReader lector)
        {
            if (lector.TokenType is not (JsonTokenType.StartObject or JsonTokenType.StartArray))
                return false;

            int profundidad = lector.CurrentDepth;
            bool isVisto = false;
            while (lector.Read() && lector.CurrentDepth > profundidad)
                if (lector.TokenType == JsonTokenType.PropertyName && IsNombre(ref lector, "secreto"))
                    isVisto = true;
            return isVisto;
        }

        // Los argumentos de ssh_input (SecretosEntrantesTests.FORMA fija que son los de la firma de EnviarEntradaAsync).
        internal static readonly string[] ArgumentosSshInput = ["id", "texto", "enter", "esperarSegundos", "secreto"];

        private static bool IsArgumentoSshInput(ref Utf8JsonReader lector)
        {
            foreach (string nombre in ArgumentosSshInput)
                if (IsNombre(ref lector, nombre))
                    return true;
            return false;
        }

        internal const string MensajeNoEsObjeto = "Invalid Request: the message must be a single JSON object, so it was discarded without processing it.";

        internal const string MensajeParamsNoObjeto = "Invalid Request: 'params' must be a JSON object, so the message was discarded without processing it.";

        internal const string MensajeArgumentosNoObjeto = "Invalid Request: 'params.arguments' must be a JSON object, so the message was discarded without processing it.";

        internal const string MensajeSecretoFuera = "Invalid Request: 'secreto' is only accepted directly in 'params.arguments' (an argument of ssh_input), so the message was discarded without processing it.";

        internal const string MensajeArgumentosAjenosSshInput = "Invalid Request: 'params.arguments' of ssh_input only accepts its arguments (id, texto, enter, esperarSegundos and secreto), and only 'texto' may be an object or a list, so the message was discarded without processing it.";

        internal const string MensajeArgumentosConSecreto = "Invalid Request: with 'secreto', 'params.arguments' only accepts the arguments of ssh_input (id, texto, enter, esperarSegundos and secreto), and only 'texto' may be an object or a list, so the message was discarded without processing it.";

        // El nombre de la propiedad, sin distinguir mayúsculas (OrdinalIgnoreCase, como el SDK). Uno que no se puede
        // decodificar no llega aquí (el detector lo rechaza): por si acaso, se trata como si lo fuera (fallo cerrado).
        private static bool IsNombre(ref Utf8JsonReader lector, string nombre)
        {
            try
            {
                return string.Equals(lector.GetString(), nombre, StringComparison.OrdinalIgnoreCase);
            }
            catch (InvalidOperationException ex)
            {
                DepuracionInterna.Escribir($"nombre de propiedad que no se puede leer, se trata como '{nombre}': {ex.Message}");
                return true;
            }
        }
    }
}
