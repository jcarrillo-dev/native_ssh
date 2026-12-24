using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace NativeSsh.Comun
{
    // El id de la petición MCP y el destino de la llamada en curso, para que cada línea de la traza interna diga de qué
    // petición es (las llamadas van en paralelo y sus líneas se mezclan). Van en AsyncLocal: los fija quien abre el flujo
    // asíncrono de la petición y los ve todo lo que corre dentro de él.
    // - El id: el transporte para lo que hace con la línea antes de entregarla (TransporteStdio, FiltroEntradaHttp), y el
    //   filtro de mensaje (FiltroMensaje, el primero) para todo lo que el SDK hace con ella: por stdio el SDK procesa el
    //   mensaje en otro flujo (lo lee de un canal), así que lo del transporte no le llega.
    // - El destino: el filtro de las llamadas a herramientas (FiltroLlamada, el primero), con el 'destino' tal como lo
    //   mandó el cliente, el punto por el que pasan todas las herramientas.
    // Todo es de la traza: los métodos que fijan son [Conditional("DEBUG_INTERNAL_LOG")] y los filtros solo se registran con
    // ella (Registrar*), así que sin traza no queda ni un AsyncLocal que fijar ni un filtro más por mensaje. Los filtros son
    // métodos async para que lo que fijan no se escape al flujo de quien los llama (un método async restaura su contexto
    // al volver).
    internal static class ContextoDepuracionInterna
    {
        private static readonly AsyncLocal<string?> Peticion = new();
        private static readonly AsyncLocal<string?> Destino = new();

        // El texto que va en cada línea ('[p=<id> d=<destino>]'), o null si la línea no es de ninguna petición.
        internal static string? Actual => Peticion.Value is null && Destino.Value is null ? null : $"p={Peticion.Value ?? "-"} d={Destino.Value ?? "-"}";

        // El id como en JSON: un número tal cual y un texto entre comillas (1 y "1" son peticiones distintas).
        [Conditional("DEBUG_INTERNAL_LOG")]
        public static void FijarPeticion(RequestId id) => Peticion.Value = id.Id is string texto ? $"\"{texto}\"" : id.ToString();

        [Conditional("DEBUG_INTERNAL_LOG")]
        public static void FijarDestino(string? destino) => Destino.Value = destino;

        // El contexto de una llamada guardado para fijarlo en otro flujo: el bucle de comandos de una sesión es una sola tarea
        // que ejecuta las peticiones de todas las llamadas a ese destino (SesionShell), así que no hereda el de cada una; cada
        // Peticion guarda el de la llamada que la creó (Capturar) y el bucle lo fija al ejecutarla (Restaurar).
        internal readonly record struct Instantanea(string? IdPeticion, string? DestinoLlamada);

        [Conditional("DEBUG_INTERNAL_LOG")]
        public static void Capturar(ref Instantanea destino) => destino = new Instantanea(Peticion.Value, Destino.Value);

        [Conditional("DEBUG_INTERNAL_LOG")]
        public static void Restaurar(Instantanea contexto)
        {
            Peticion.Value = contexto.IdPeticion;
            Destino.Value = contexto.DestinoLlamada;
        }

        [Conditional("DEBUG_INTERNAL_LOG")]
        public static void RegistrarFiltroMensaje(IMcpMessageFilterBuilder filtros) => _ = filtros.AddIncomingFilter(FiltroMensaje);

        [Conditional("DEBUG_INTERNAL_LOG")]
        public static void RegistrarFiltroLlamada(IMcpRequestFilterBuilder filtros) => _ = filtros.AddCallToolFilter(FiltroLlamada);

        internal static McpMessageHandler FiltroMensaje(McpMessageHandler siguiente) => (contexto, token) => ConPeticionAsync(siguiente, contexto, token);

        internal static McpRequestHandler<CallToolRequestParams, CallToolResult> FiltroLlamada(McpRequestHandler<CallToolRequestParams, CallToolResult> siguiente) =>
            (contexto, token) => ConDestinoAsync(siguiente, contexto, token);

        private static async Task ConPeticionAsync(McpMessageHandler siguiente, MessageContext contexto, CancellationToken token)
        {
            if (contexto.JsonRpcMessage is JsonRpcRequest peticion)
            {
                FijarPeticion(peticion.Id);
                DepuracionInterna.Escribir(peticion.Method);
            }

            await siguiente(contexto, token).ConfigureAwait(false);
        }

        private static async ValueTask<CallToolResult> ConDestinoAsync(McpRequestHandler<CallToolRequestParams, CallToolResult> siguiente, RequestContext<CallToolRequestParams> contexto, CancellationToken token)
        {
            FijarDestino(DestinoDe(contexto.Params?.Arguments));
            DepuracionInterna.Escribir(contexto.Params?.Name ?? "(sin nombre)");
            return await siguiente(contexto, token).ConfigureAwait(false);
        }

        // El 'destino' de los argumentos tal como llegó (sus bytes, sin desescapar, decodificados sin lanzar: un texto que no
        // se puede decodificar lo rechaza después el validador); null si no hay o no es texto.
        private static string? DestinoDe(IDictionary<string, JsonElement>? argumentos) =>
            argumentos is not null && argumentos.TryGetValue("destino", out JsonElement valor) && valor.ValueKind == JsonValueKind.String
                ? Encoding.UTF8.GetString(JsonMarshal.GetRawUtf8Value(valor)[1..^1])
                : null;
    }
}
