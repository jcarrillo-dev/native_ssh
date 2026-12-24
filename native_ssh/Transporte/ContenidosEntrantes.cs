using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Seguridad.Bandeja;

namespace NativeSsh.Transporte
{
    // El 'contenido' grande de ssh_write_file sale del mensaje en el propio transporte (stdio y HTTP), como el secreto de
    // ssh_input (SecretosEntrantes), sobre los bytes tal como llegaron y ANTES de que el SDK de MCP los lea: se desescapa en
    // flujo (DesescapadorJson) a un archivo efímero de la bandeja local (BandejaLocal.CrearEfimero, en <bandeja>/write, 0700)
    // y en el mensaje queda una marca corta en su lugar (el resto del mensaje se corre hacia atrás: el SDK lee un mensaje
    // pequeño). La herramienta lo sube por la vía de ssh_upload_file (HerramientasSsh.ESCRITURA.VOLCADO). Así no llegan a
    // existir el string del contenido (UTF-16), sus bytes UTF-8, su base64 ni las copias del SDK (P, W, E y S de
    // FiltroSecretos), y desaparece el plazo de 60 s del camino por el shell, que no daba para unos pocos MB.
    // - Solo con un valor de más de Umbral bytes tal como llega (con sus escapes), en 'params' (el nombre del sobre distingue
    //   mayúsculas, como el SDK) de un mensaje cuyo 'name' es exactamente ssh_write_file, en 'arguments' ('name' y
    //   'arguments' sin distinguir mayúsculas, como CallToolRequestParams) y con el nombre exacto 'contenido' (el SDK enlaza
    //   los argumentos distinguiendo mayúsculas, ValidadorArgumentos): lo demás sigue por el camino de siempre, que es
    //   correcto (esto solo ahorra memoria, no protege un secreto). El mensaje ya está examinado (DetectorClavesRepetidas:
    //   sin nombres repetidos, ni siquiera por mayúsculas, y con todos sus textos decodificables).
    // - Atado a SU mensaje (ContenidoVolcado), nunca a su id: por stdio, en los Items del mensaje (solo si es un tools/call;
    //   si no, se suelta); por HTTP, en ActualHttp durante su petición. FiltroContenidos lo pasa a la llamada y lo suelta al
    //   terminar. Por si el SDK rechaza el mensaje antes de esa llamada: por stdio se suelta al responder a su id lo que nadie
    //   tomó, y por HTTP al terminar la petición; al cerrar el transporte, todo.
    // - Fallo cerrado de coherencia: la marca lleva un nonce aleatorio y la herramienta solo usa el volcado de su llamada si su
    //   'contenido' es exactamente su marca; un volcado sin marca o una marca sin volcado es un error que no escribe nada
    //   (nunca un archivo vacío ni otro contenido). Un volcado que falla a medias es un Rechazo: no escribe nada y lo dice.
    // - Si la bandeja no se puede usar (p. ej. un directorio que existe con otros permisos): hasta MaxSinBandeja (1 MiB) no se
    //   vuelca y el contenido sigue por el camino de siempre (como antes del volcado), dicho en el log; por encima, el mensaje
    //   lleva la marca y un Rechazo con la causa y qué hacer (no se escribe nada).
    public sealed class ContenidosEntrantes
    {
        // Por encima de este tamaño del valor tal como llega (bytes con escapes), se vuelca. Lo fija la latencia (regla del
        // usuario: como mucho un 20 % más que por el shell), no la seguridad: medido de extremo a extremo en el sshd local
        // (mediana de 9), el volcado cuesta ~75–80 ms casi fijos (un canal exec y la colocación) y el shell crece con el
        // tamaño: 256 KiB 65 ms (volcado ×1,22), 320 KiB 74 ms (×1,05), 512 KiB 108 ms (×0,75). Por debajo, el shell.
        public const int UmbralPorDefecto = 320 * 1024;

        // Sin bandeja usable, hasta este tamaño del valor (tal como llega) el contenido sigue por el shell, donde funcionaba
        // antes del volcado; por encima, rechazo con la causa (cazar, no esconder; no agotar el plazo a ciegas).
        public const int MaxSinBandeja = 1024 * 1024;

        // Clave de los Items del mensaje (stdio) y de la llamada donde va su volcado.
        internal const string ClaveItems = "native_ssh.contenido";

        // El principio de la marca: un NUL y el nombre (un archivo real no empieza así; aun así, una marca sin su volcado es
        // un error, nunca un contenido).
        internal const string PrefijoMarca = "\0native_ssh-volcado:";

        // La marca en JSON (el NUL escapado), sin comillas, sin el nonce.
        private static ReadOnlySpan<byte> PrefijoMarcaJson => "\\u0000native_ssh-volcado:"u8;

        private const int TamanoTrozo = 64 * 1024;

        internal const string MensajeNoEsDeEstaLlamada = "No se ha escrito nada: el contenido que el transporte apartó para esta llamada no le corresponde (ya lo usó otra, o su petición ya había terminado). Repite la llamada.";

        internal const string MensajeSinVolcado = "No se ha escrito nada: 'contenido' empieza por la marca interna con la que native_ssh sustituye un contenido grande (un NUL seguido de 'native_ssh-volcado:'), pero esta llamada no trae el archivo de ese contenido. Si enviaste un contenido grande, se perdió por el camino: repite la llamada. Si tu texto empieza así de verdad, ssh_write_file no lo admite.";

        internal const string MensajeVolcadoSinMarca = "No se ha escrito nada: la llamada traía un contenido volcado por el transporte que no corresponde a su 'contenido'. Repite la llamada.";

        // HTTP: el volcado de la petición en curso (lo pone FiltroEntradaHttp para su flujo asíncrono).
        internal static readonly AsyncLocal<ContenidoVolcado?> ActualHttp = new();

        private readonly Func<BandejaLocal> _bandeja;
        private readonly ConcurrentDictionary<ContenidoVolcado, byte> _vivos = new();
        private volatile ILogger _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        // bandeja: la de la configuración (se crea en cada volcado: así sigue a la configuración y comprueba sus permisos).
        public ContenidosEntrantes(Func<BandejaLocal> bandeja, int umbral = UmbralPorDefecto)
        {
            Debug.Assert(umbral > 64, "la marca cabe en el hueco de cualquier contenido que se vuelca");
            _bandeja = bandeja;
            Umbral = umbral;
        }

        // El log (lo fija el transporte al crearse: el filtro de mensaje se registra antes de que haya logs).
        internal void FijarLogger(ILogger logger) => _logger = logger;

        public int Umbral { get; }

        // Para las pruebas: los volcados aún abiertos.
        internal int Vivos => _vivos.Count;

        // Vuelca el 'contenido' grande de 'mensaje' (si lo lleva) y devuelve su volcado; 'longitud' pasa a ser la del mensaje
        // con la marca en su lugar (lo que queda detrás, hasta la longitud anterior, lo pone a cero quien llama: es su búfer).
        // null si no hay nada que volcar.
        public ContenidoVolcado? Volcar(Span<byte> mensaje, ref int longitud)
        {
            if (longitud <= Umbral)
                return null;

            Span<byte> json = mensaje[..longitud];
            if (Buscar(json, Umbral) is not { } encontrado)
                return null;

            FijarDestinoDeLaTraza(json, encontrado);
            DepuracionInterna.Escribir($"contenido de {encontrado.Longitud} bytes tal como llega, en {encontrado.Inicio}");
            string nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            BandejaLocal bandeja;
            try
            {
                bandeja = _bandeja();
                bandeja.AsegurarEscritura();
            }
            catch (NativeSshException ex)
            {
                // Sin bandeja: hasta MaxSinBandeja, el camino de siempre (el de antes del volcado), dicho en el log; por encima, un rechazo
                // con la causa y qué hacer (el shell ya no da garantías con ese tamaño: con 50 MB agotaba su plazo).
                DepuracionInterna.Escribir($"bandeja no disponible ({encontrado.Longitud - 2} bytes): {ex.Message}");
                if (encontrado.Longitud - 2 <= MaxSinBandeja)
                {
                    _logger.ContenidoSinVolcar(ex.Message);
                    return null;
                }

                return Anotar(mensaje, ref longitud, encontrado, nonce, new ContenidoVolcado(encontrado.Id, PrefijoMarca + nonce, null, 0, MensajeSinBandeja(encontrado.Longitud - 2, ex.Message)));
            }

            return Anotar(mensaje, ref longitud, encontrado, nonce, Escribir(bandeja, json.Slice(encontrado.Inicio + 1, encontrado.Longitud - 2), encontrado.Id, PrefijoMarca + nonce));
        }

        // El volcado (o el rechazo) con su marca en el mensaje, ya anotado entre los vivos.
        private ContenidoVolcado Anotar(Span<byte> mensaje, ref int longitud, Encontrado encontrado, string nonce, ContenidoVolcado volcado)
        {
            longitud = Sustituir(mensaje, longitud, encontrado, nonce);
            _ = _vivos.TryAdd(volcado, 0);
            return volcado;
        }

        internal static string MensajeSinBandeja(int bytes, string causa) =>
            $"No se ha escrito nada: el contenido ({bytes.ToString(CultureInfo.InvariantCulture)} bytes en el mensaje) pasa de {MaxSinBandeja.ToString(CultureInfo.InvariantCulture)} bytes, y con ese tamaño native_ssh necesita su bandeja local para subirlo, pero no se puede usar: {causa} Cuando la bandeja se pueda usar (o con NATIVE_SSH_BANDEJA apuntando a un directorio propio), repite la llamada. Si no se puede, escribe el archivo por partes de menos de {MaxSinBandeja.ToString(CultureInfo.InvariantCulture)} bytes con ssh_write_file, la primera con overwrite=true y las demás con append=true: NO es atómico y un fallo a mitad deja el archivo a medias.";

        // El volcado del interior de la cadena en un archivo efímero; si falla a medias, un Rechazo sin archivo.
        private static ContenidoVolcado Escribir(BandejaLocal bandeja, ReadOnlySpan<byte> crudo, RequestId? id, string marca)
        {
            FileStream? archivo = null;
            byte[] trozo = PoolFijado.Alquilar(TamanoTrozo);
            try
            {
                archivo = BandejaLocal.CrearEfimero(bandeja.Escritura);
                long escritos = DesescapadorJson.Escribir(crudo, archivo, trozo.AsSpan(0, TamanoTrozo));
                FileStream listo = archivo;
                archivo = null;
                return new ContenidoVolcado(id, marca, listo, escritos, null);
            }
            catch (InvalidDataException ex)
            {
                DepuracionInterna.Escribir($"contenido que no se puede decodificar: {ex.Message}");
                return new ContenidoVolcado(id, marca, null, 0, ValidadorArgumentos.MensajeNoDecodificable("ssh_write_file", "contenido")) { IsRechazoDeValidacion = true };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NativeSshException)
            {
                DepuracionInterna.Escribir($"volcado fallido: {ex.GetType().Name}: {ex.Message}");
                return new ContenidoVolcado(id, marca, null, 0, $"No se ha escrito nada en el servidor: el contenido ({crudo.Length.ToString(CultureInfo.InvariantCulture)} bytes en el mensaje) no se pudo preparar en la bandeja local de native_ssh ({bandeja.Escritura}): {NativeSsh.Herramientas.HerramientasSsh.ConPunto(ex.Message)} Repite la llamada; si vuelve a fallar, mira el espacio libre de ese directorio.");
            }
            finally
            {
                archivo?.Dispose();
                PoolFijado.Devolver(trozo);
            }
        }

        // Pone la marca (con comillas) donde estaba el valor y corre el resto del mensaje; devuelve la longitud nueva.
        private static int Sustituir(Span<byte> mensaje, int longitud, Encontrado encontrado, string nonce)
        {
            int fin = encontrado.Inicio + encontrado.Longitud;
            Span<byte> destino = mensaje[encontrado.Inicio..];
            destino[0] = (byte)'"';
            PrefijoMarcaJson.CopyTo(destino[1..]);
            int escritos = 1 + PrefijoMarcaJson.Length;
            escritos += Encoding.ASCII.GetBytes(nonce, destino[escritos..]);
            destino[escritos++] = (byte)'"';
            Debug.Assert(escritos <= encontrado.Longitud, "la marca es más corta que el valor (más largo que el umbral)");
            mensaje[fin..longitud].CopyTo(mensaje[(encontrado.Inicio + escritos)..]);
            return longitud - encontrado.Longitud + escritos;
        }

        // stdio: ata el volcado a su mensaje (solo un tools/call lo usa; cualquier otra cosa lo suelta ya).
        public void Atar(JsonRpcMessage? mensaje, ContenidoVolcado volcado)
        {
            if (mensaje is JsonRpcRequest { Method: RequestMethods.ToolsCall })
            {
                JsonRpcMessageContext contexto = mensaje.Context ??= new JsonRpcMessageContext();
                (contexto.Items ??= new Dictionary<string, object?>(StringComparer.Ordinal))[ClaveItems] = volcado;
                return;
            }

            DepuracionInterna.Escribir("contenido volcado de un mensaje que no es un tools/call: se suelta");
            Soltar(volcado);
        }

        // Suelta un volcado (cierra y borra su archivo).
        public void Soltar(ContenidoVolcado volcado)
        {
            volcado.Dispose();
            _ = _vivos.TryRemove(volcado, out _);
        }

        // stdio: respondida la petición 'id': lo volcado para ella que nadie tomó (el SDK rechazó el mensaje), fuera. Lo
        // tomado lo suelta FiltroContenidos al terminar su llamada.
        public void Descartar(RequestId id)
        {
            foreach (KeyValuePair<ContenidoVolcado, byte> par in _vivos)
                if (par.Key.Id is { } propio && propio.Equals(id))
                {
                    par.Key.SoltarSiNoTomado();
                    if (par.Key.Rechazo is not null)
                        _ = _vivos.TryRemove(par.Key, out _);
                }
        }

        // Al cerrar: todos fuera.
        public void Vaciar()
        {
            foreach (KeyValuePair<ContenidoVolcado, byte> par in _vivos)
                Soltar(par.Key);
        }

        // Filtro de mensaje entrante (los dos transportes): el volcado de un tools/call (stdio: el de sus Items; HTTP: el de su
        // petición) pasa a la llamada, tomado para su id, y se suelta al terminar (el SDK espera aquí a que la herramienta
        // termine), también si falla, se cancela o agota su plazo.
        public McpMessageHandler Filtro(McpMessageHandler siguiente) =>
            (contexto, token) => contexto.JsonRpcMessage is JsonRpcRequest { Method: RequestMethods.ToolsCall } peticion && Tomar(contexto.Items, peticion.Id) is { } volcado
                ? ConVolcadoAsync(siguiente, contexto, volcado, token)
                : siguiente(contexto, token);

        private static ContenidoVolcado? Tomar(IDictionary<string, object?> items, RequestId id)
        {
            ContenidoVolcado? volcado = Obtener(items);
            if (volcado is null)
            {
                volcado = ActualHttp.Value;
                ActualHttp.Value = null;
            }

            return volcado?.Tomar(id);
        }

        private async Task ConVolcadoAsync(McpMessageHandler siguiente, MessageContext contexto, ContenidoVolcado volcado, CancellationToken token)
        {
            contexto.Items[ClaveItems] = volcado;
            try
            {
                await siguiente(contexto, token).ConfigureAwait(false);
            }
            finally
            {
                Soltar(volcado);
            }
        }

        // Filtro de llamada (después de ValidadorArgumentos): un contenido que no se pudo desescapar se rechaza como lo haría el
        // validador (isError con su texto), sin ejecutar la herramienta. Los demás rechazos los da la herramienta, después de
        // sus comprobaciones de siempre (destino de solo lectura incluido).
        public static McpRequestHandler<CallToolRequestParams, CallToolResult> FiltroRechazo(McpRequestHandler<CallToolRequestParams, CallToolResult> siguiente) =>
            (contexto, token) => Obtener(contexto.Items) is { IsRechazoDeValidacion: true, Rechazo: { } rechazo }
                ? ValueTask.FromResult(new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = rechazo }] })
                : siguiente(contexto, token);

        // El volcado de la llamada (lo deja FiltroContenidos en sus Items), o null.
        public static ContenidoVolcado? Obtener(IDictionary<string, object?>? items) =>
            items is not null && items.TryGetValue(ClaveItems, out object? valor) ? valor as ContenidoVolcado : null;

        // Dónde está el valor de 'contenido' en el mensaje (con sus comillas), el id del mensaje y dónde está el 'destino' de
        // los argumentos (con sus comillas; longitud 0 si no hay o no es texto), para la traza.
        private readonly record struct Encontrado(RequestId? Id, int Inicio, int Longitud, int InicioDestino, int LongitudDestino);

        // Con la traza interna: el 'destino' de la llamada en las líneas del volcado, que van antes del filtro de las llamadas
        // que lo fija para lo demás (ContextoDepuracionInterna); sus bytes tal como llegaron, sin desescapar, como en ese
        // filtro. Quien llama es async (TransporteStdio.EntregarAsync, FiltroEntradaHttp.ProcesarAsync): no pasa a la línea
        // siguiente. Por HTTP lo ven también las líneas del SDK de esa petición, con el mismo valor que pondrá el filtro.
        [Conditional("DEBUG_INTERNAL_LOG")]
        private static void FijarDestinoDeLaTraza(ReadOnlySpan<byte> mensaje, Encontrado encontrado)
        {
            if (encontrado.LongitudDestino >= 2)
                ContextoDepuracionInterna.FijarDestino(Encoding.UTF8.GetString(mensaje.Slice(encontrado.InicioDestino + 1, encontrado.LongitudDestino - 2)));
        }

        // Precondición: 'mensaje' es JSON válido sin nombres repetidos (DetectorClavesRepetidas). Con las opciones del SDK, como
        // el examen (LecturaDelSdk).
        private static Encontrado? Buscar(ReadOnlySpan<byte> mensaje, int umbral)
        {
            Utf8JsonReader lector = new(mensaje, LecturaDelSdk.Opciones);
            if (!lector.Read() || lector.TokenType != JsonTokenType.StartObject)
                return null;

            while (lector.Read() && lector.TokenType == JsonTokenType.PropertyName)
            {
                bool isParams = lector.ValueTextEquals("params"u8);
                _ = lector.Read();
                if (isParams && lector.TokenType == JsonTokenType.StartObject)
                    return BuscarEnParams(ref lector, umbral, out (int Inicio, int Longitud) destino) is { } valor
                        ? new Encontrado(TransporteStdio.TryRecuperarId(mensaje, out RequestId id) ? id : null, valor.Inicio, valor.Longitud, destino.Inicio, destino.Longitud)
                        : null;
                lector.Skip();
            }

            return null;
        }

        // destino: dónde está el 'destino' de los argumentos (con sus comillas), o (0, 0) si no hay o no es texto.
        private static (int Inicio, int Longitud)? BuscarEnParams(ref Utf8JsonReader lector, int umbral, out (int Inicio, int Longitud) destino)
        {
            bool isEscritura = false;
            (int Inicio, int Longitud)? contenido = null;
            destino = default;
            while (lector.Read() && lector.TokenType == JsonTokenType.PropertyName)
            {
                bool isName = IsNombre(ref lector, "name");
                bool isArguments = !isName && IsNombre(ref lector, "arguments");
                _ = lector.Read();
                if (isName)
                    isEscritura = lector.TokenType == JsonTokenType.String && lector.ValueTextEquals("ssh_write_file"u8);
                else if (isArguments && lector.TokenType == JsonTokenType.StartObject)
                {
                    while (lector.Read() && lector.TokenType == JsonTokenType.PropertyName)
                    {
                        bool isContenido = lector.ValueTextEquals("contenido"u8);
                        bool isDestino = !isContenido && lector.ValueTextEquals("destino"u8);
                        _ = lector.Read();
                        int inicio = (int)lector.TokenStartIndex;
                        JsonTokenType tipo = lector.TokenType;
                        lector.Skip();
                        int longitud = (int)lector.BytesConsumed - inicio;
                        if (isContenido && tipo == JsonTokenType.String && longitud - 2 > umbral)
                            contenido = (inicio, longitud);
                        else if (isDestino && tipo == JsonTokenType.String)
                            destino = (inicio, longitud);
                    }

                    continue;
                }

                lector.Skip();
            }

            return isEscritura ? contenido : null;
        }

        // El nombre de una propiedad de 'params', sin distinguir mayúsculas (OrdinalIgnoreCase, como CallToolRequestParams).
        // Un nombre ASCII sin escapes se compara sin crear un string; uno con escapes o no ASCII ('ſ' es 'S' para
        // OrdinalIgnoreCase), con el string ya sin escapes.
        private static bool IsNombre(ref Utf8JsonReader lector, string nombre) =>
            !lector.ValueIsEscaped && Ascii.IsValid(lector.ValueSpan)
                ? Ascii.EqualsIgnoreCase(lector.ValueSpan, nombre)
                : string.Equals(lector.GetString(), nombre, StringComparison.OrdinalIgnoreCase);
    }
}
