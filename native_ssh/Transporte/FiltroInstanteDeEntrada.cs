using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Sesion;

namespace NativeSsh.Transporte
{
    // El instante de cada llamada, al entrar en su herramienta (InstantesLlamadas.FijarEntrada): el último filtro de las
    // llamadas, justo antes de la herramienta y antes de que esta resuelva su destino. Por HTTP, que no tiene orden de llegada,
    // es el instante con que ssh_disconnect corta lo que empezó antes que él (GestorSesiones) y con que ssh_reset_shell con
    // vaciarCola y ssh_set_cwd ordenan lo suyo; por stdio manda la llegada de la línea (LlegadasPeticiones), y esto solo cuenta
    // para una llamada sin llegada propia.
    public static class FiltroInstanteDeEntrada
    {
        public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filtro(McpRequestHandler<CallToolRequestParams, CallToolResult> siguiente) =>
            (contexto, token) => ConInstanteAsync(siguiente, contexto, token);

        // Async: el instante queda en el flujo de esta llamada y no vuelve a quien la llamó.
        private static async ValueTask<CallToolResult> ConInstanteAsync(McpRequestHandler<CallToolRequestParams, CallToolResult> siguiente, RequestContext<CallToolRequestParams> contexto, CancellationToken token)
        {
            InstantesLlamadas.FijarEntrada();
            return await siguiente(contexto, token).ConfigureAwait(false);
        }
    }
}
