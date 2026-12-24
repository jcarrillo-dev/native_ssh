using System.Text.Json;
using ModelContextProtocol;

namespace NativeSsh.Transporte
{
    // Las opciones con que el SDK de MCP lee los mensajes (las de su serializador: comas finales, comentarios y profundidad
    // máxima), en un solo sitio para todo lo que lee un mensaje entero en el transporte antes que él: el examen
    // (DetectorClavesRepetidas), la forma y el apartado del secreto (SecretosEntrantes) y el volcado del contenido
    // (ContenidosEntrantes). Cada uno leía con las suyas y solo el examen copiaba las del SDK: que los demás coincidieran era
    // porque los valores por defecto de Utf8JsonReader son hoy los mismos, no una garantía. Con el examen leyendo distinto de
    // los demás (medido relajándolo), un mensaje de 70 niveles pasaba el examen y hacía lanzar a quien lo leía después: por
    // stdio se caía el transporte con todas las sesiones y por HTTP salía un 500. LecturaDelSdkTests comprueba que todos dan
    // el mismo veredicto que el SDK y que ninguno lee un mensaje con otras opciones.
    internal static class LecturaDelSdk
    {
        internal static readonly JsonReaderOptions Opciones = new()
        {
            AllowTrailingCommas = McpJsonUtilities.DefaultOptions.AllowTrailingCommas,
            CommentHandling = McpJsonUtilities.DefaultOptions.ReadCommentHandling,
            MaxDepth = McpJsonUtilities.DefaultOptions.MaxDepth
        };

        // La profundidad máxima efectiva (0 en las opciones es 64, como en Utf8JsonReader).
        internal static readonly int MaxProfundidad = Opciones.MaxDepth > 0 ? Opciones.MaxDepth : 64;
    }
}
