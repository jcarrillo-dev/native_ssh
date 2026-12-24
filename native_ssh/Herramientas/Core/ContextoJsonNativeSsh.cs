using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using NativeSsh.Comun;

namespace NativeSsh.Herramientas.Core
{
    // Metadatos JSON generados en compilación: Native AOT no puede usar reflexión para los resultados.
    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UseStringEnumConverter = true)]
    [JsonSerializable(typeof(ControlComando))]
    [JsonSerializable(typeof(ResultadoEstado))]
    [JsonSerializable(typeof(ResumenTransferencia))]
    [JsonSerializable(typeof(ResultadoAccion))]
    [JsonSerializable(typeof(ResultadoMetadatos))]
    [JsonSerializable(typeof(ResultadoMetadatosVarios))]
    [JsonSerializable(typeof(ResultadoEscritura))]
    [JsonSerializable(typeof(ResultadoDirectorioTrabajo))]
    [JsonSerializable(typeof(EdicionTexto[]))]
    public sealed partial class ContextoJsonNativeSsh : JsonSerializerContext
    {
        // Opciones del SDK de MCP (tipos del protocolo y primitivos) más los contratos propios.
        // Perezosa: un inicializador estático se ejecutaría antes que 'Default' (generado) y lo vería nulo.
        public static JsonSerializerOptions OpcionesHerramientas => field ??= CrearOpciones();

        // El codificador de las cadenas de esas respuestas: el tapado de los secretos de ssh_input reconoce también un secreto
        // escrito por él (SecretosSesion.Formas), así que es uno solo.
        public static JavaScriptEncoder Codificador => JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

        private static JsonSerializerOptions CrearOpciones()
        {
            JsonSerializerOptions opciones = new(McpJsonUtilities.DefaultOptions)
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                Encoder = Codificador
            };
            bool hasConverter = false;
            foreach (JsonConverter c in opciones.Converters)
                if (c is JsonStringEnumConverter<EstadoPeticionEnum>)
                {
                    hasConverter = true;
                    break;
                }
            if (!hasConverter)
                opciones.Converters.Add(new JsonStringEnumConverter<EstadoPeticionEnum>());
            opciones.TypeInfoResolverChain.Insert(0, Default);
            opciones.MakeReadOnly();
            return opciones;
        }
    }
}
