using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using NativeSsh.Herramientas.Core;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Exec;
using NativeSsh.Transporte;

namespace NativeSsh.Herramientas
{
    // De qué comando sale cada salida guardada ('<id>.out' de guardarSalida) que da ssh_search, sin depender del
    // historial del cliente ni de las 20 últimas peticiones de ssh_status. Sin parámetro nuevo ni nada del cliente en el
    // nombre del archivo: la respuesta añade, delante de la línea del motor, el comando que native_ssh recuerda de cada id
    // (ComandosGuardados) y dice cuáles no recuerda, sin inventar ninguno.
    // - Qué es una salida guardada: una ruta cuyo último componente es '<32 hexadecimales en minúscula>.out' (el formato de
    //   Peticion.IdTexto). Las rutas salen del registro de cada línea mostrada, la ruta hasta su NUL, igual en los tres
    //   modos: un nombre como '<id>.out:1:x', 'a⏎<id>.out' o un directorio '<id>.out:bak/' no es '<id>.out' y no se anota.
    //   Nunca el texto de una línea: una salida que lista otras rutas '<id>.out' no las hace pasar por resultados. También
    //   los nombres del aviso de los que casan y no salen enteros (un .out con un NUL), aunque no haya ninguna línea, y la
    //   ruta pedida si es un archivo binario que casa ('ruta: binary file matches…').
    // - Qué se muestra: el comando tal como lo guardó ssh_exec (recortado como en ssh_status: a MaxCaracteresComando, 120,
    //   y con los saltos de línea pasados a espacios; la cabecera lo dice así, explícito) y como en ssh_status, una
    //   cadena JSON con las mismas opciones (UnsafeRelaxedJsonEscaping): los caracteres de control, las comillas y las
    //   barras van escapados, así que ningún comando imita una línea de resultados ni un aviso de native_ssh. De
    //   ssh_write_file, ssh_replace_file_content y ssh_set_cwd nada (no se registran), ni lo enviado con ssh_input.
    // - Destino: solo el comando de una salida guardada ejecutada en el destino de la búsqueda (DestinoSsh.Clave, la que
    //   muestra ssh_status); la de otro destino (un '<id>.out' copiado o plantado en otro servidor, o el mismo nombre en
    //   otro usuario) sale como no recordada.
    // - Orden: primero los recordados, por orden de ejecución, y después los demás, por id: el mismo con los cuatro motores
    //   aunque den los archivos en otro orden. Como mucho MaxSalidasAnotadas; las demás solo se cuentan.
    public sealed partial class HerramientasSsh
    {
        internal const int MaxSalidasAnotadas = 100;

        private const string CabeceraConRecordados = "[Salidas guardadas en estos resultados: cada <id>.out con comando es la salida de un ssh_exec con guardarSalida=true en este destino; su comando, recortado a 120 caracteres y con los saltos de línea pasados a espacios:\n";

        private const string CabeceraSinRecordados = "[Archivos con nombre de salida guardada (<id>.out) en estos resultados:\n";

        private const int LongitudId = 32;
        private const string ExtensionSalida = ".out";

        // El comando de cada salida recordada, como una cadena JSON con las opciones de las herramientas.
        private static JsonTypeInfo<string> TipoCadena => field ??= (JsonTypeInfo<string>)ContextoJsonNativeSsh.OpcionesHerramientas.GetTypeInfo(typeof(string));

        // El id de la salida guardada de una ruta, o null si su último componente no es '<id>.out'.
        internal static string? IdSalidaGuardada(ReadOnlySpan<char> ruta)
        {
            int longitud = LongitudId + ExtensionSalida.Length;
            if (ruta.Length < longitud || !ruta.EndsWith(ExtensionSalida, StringComparison.Ordinal) || (ruta.Length > longitud && ruta[^(longitud + 1)] != '/'))
                return null;

            ReadOnlySpan<char> id = ruta[(ruta.Length - longitud)..^ExtensionSalida.Length];
            foreach (char c in id)
                if (!char.IsAsciiHexDigitLower(c))
                    return null;

            return id.ToString();
        }

        private static void AnotarId(HashSet<string>? ids, string ruta)
        {
            if (ids is not null && IdSalidaGuardada(ruta) is { } id)
                _ = ids.Add(id);
        }

        // texto termina en pie (la línea del motor): la anotación va justo delante. Sin salidas guardadas, texto tal cual.
        // Un id recordado de otro destino (Recordado.Destino distinto de destinoClave) se trata como no recordado.
        private static string AnotarSalidasGuardadas(string texto, string pie, HashSet<string> ids, ComandosGuardados guardados, string destinoClave)
        {
            if (ids.Count == 0)
                return texto;

            using PooledListRef<(long Orden, string Id, string Comando, SecretosSesion? Sesion)> recordados = new();
            using PooledListRef<string> olvidados = new();
            foreach (string id in ids)
                if (guardados.TryBuscarParaCitar(id, out ComandosGuardados.Recordado recordado, out SecretosSesion? sesion) && string.Equals(recordado.Destino, destinoClave, StringComparison.Ordinal))
                    recordados.Add((recordado.Orden, id, recordado.Comando, sesion));
                else
                    olvidados.Add(id);

            recordados.Span.Sort(static (a, b) => a.Orden.CompareTo(b.Orden));
            olvidados.Span.Sort(StringComparer.Ordinal);
            int anotadosRecordados = Math.Min(recordados.Tamaño, MaxSalidasAnotadas);
            int anotadosOlvidados = Math.Min(olvidados.Tamaño, MaxSalidasAnotadas - anotadosRecordados);
            // La cabecera solo afirma que son salidas de ssh_exec si native_ssh recuerda alguna; si no, solo que se llaman así.
            StringBuilder anotacion = new(recordados.Tamaño > 0 ? CabeceraConRecordados : CabeceraSinRecordados);
            // El comando se tapa antes de la cadena JSON, como ssh_status (Recortar): el JSON escapa los controles («\u001B») y la
            // respuesta, que tapa sobre él, ya no reconocería un secreto partido por un control o por una secuencia de escape.
            for (int i = 0; i < anotadosRecordados; i++)
                _ = anotacion.Append(recordados[i].Id).Append(ExtensionSalida).Append(": ").Append(JsonSerializer.Serialize(FiltroTapado.TaparCon(recordados[i].Comando, recordados[i].Sesion), TipoCadena)).Append('\n');

            if (anotadosOlvidados > 0)
            {
                bool isUna = anotadosOlvidados == 1;
                _ = anotacion.Append("native_ssh no recuerda el comando de ");
                for (int i = 0; i < anotadosOlvidados; i++)
                    _ = anotacion.Append(i == 0 ? string.Empty : ", ").Append(olvidados[i]).Append(ExtensionSalida);
                _ = anotacion.Append(CultureInfo.InvariantCulture, $": no se sabe qué comando {(isUna ? "la generó: puede ser" : "las generó: pueden ser")} de otro proceso de native_ssh (otra conversación o cliente, o de antes de que se reiniciara), de un ssh_exec en otro destino, haber quedado fuera de los {guardados.Capacidad} comandos con guardarSalida más recientes que recuerda o no ser de un ssh_exec de native_ssh. Si anotaste id → comando al lanzarlos, usa tu nota.\n");
            }

            int sinAnotar = ids.Count - anotadosRecordados - anotadosOlvidados;
            if (sinAnotar > 0)
                _ = anotacion.Append(CultureInfo.InvariantCulture, $"(y {sinAnotar} {(sinAnotar == 1 ? "salida guardada más, sin anotar" : "salidas guardadas más, sin anotar")}: acota la ruta o el patrón para ver su comando)\n");
            anotacion[^1] = ']';
            return string.Concat(texto.AsSpan(0, texto.Length - pie.Length), anotacion.Append('\n').ToString(), pie);
        }
    }
}
