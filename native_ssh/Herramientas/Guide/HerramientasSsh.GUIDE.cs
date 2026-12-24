using System.ComponentModel;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Guide;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        // Solo da textos de native_ssh: la frontera no le pone el aviso de la marca (FiltroTapado).
        internal const string NombreGuia = "ssh_guide";

        // Claude Code corta las instructions y cada descripción hacia los 4096 caracteres. Lo crítico se queda en ellas y
        // el cómo detallado va en temas que el modelo pide con esta herramienta (los mismos archivos que la skill). No tiene
        // destino: no conecta a nada y responde igual con o sin solo lectura.
        [McpServerTool(Name = NombreGuia, ReadOnly = true, Idempotent = true)]
        [Description("Pide aquí el detalle de uso de native_ssh al que remiten las instructions y las descripciones con ssh_guide(tema): llámala cuando te remitan a un tema, y antes de una tarea de ese tipo si tu cliente no tiene la skill native-ssh. Sin tema, o con tema=null, devuelve la lista de temas con una línea cada uno; un tema desconocido da error con esa lista. No conecta a ningún servidor.")]
        public static string Guia(
            [Description("Nombre del tema, tal como sale en la lista (p. ej. 'escritura'). Opcional: sin él, o null, la lista de temas.")] string? tema = null)
        {
            DepuracionInterna.Escribir($"tema={tema}");
            return tema is null ? TemasGuia.Lista
                : TemasGuia.Buscar(tema)?.Texto ?? throw new NativeSshException($"No hay ningún tema con ese nombre. {TemasGuia.Lista}");
        }
    }
}
