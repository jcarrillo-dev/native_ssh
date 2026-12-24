using System.Buffers;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;

namespace NativeSsh.Transporte
{
    // Entrada del modo HTTP (todos los POST, sea cual sea la ruta, después de comprobar el token), lo mismo que TransporteStdio
    // hace con stdin:
    // - el cuerpo se lee entero a un array propio FIJADO (el recolector no lo mueve, así que no deja copias al compactar; uno
    //   del ArrayPool no está fijado) que se pone a cero al terminar la petición, y cada bloque de Kestrel se pone a cero en
    //   cuanto se ha copiado, antes de soltarlo (AdvanceTo): Kestrel reutiliza sus bloques sin borrarlos y en ellos quedaba
    //   el mensaje tal como llegó, con el secreto de un ssh_input (medido: 1 copia en reposo en 1 de 6 pasadas). El SDK lee
    //   después el mensaje de ese array (Request.Body);
    // - lo que el detector no deja pasar (DetectorClavesRepetidas: un nombre repetido en un objeto, uno que no se puede
    //   decodificar o algo que no es JSON) se rechaza antes de que el SDK cree ningún JsonDocument: 400 con un error JSON-RPC y
    //   su id, si se puede recuperar. Antes, con dos
    //   'arguments', 'name' o '_meta' en 'params', el SDK lanzaba al validar la versión del protocolo y respondía 500 vacío,
    //   sin pasar por FiltroSecretos, y el secreto quedaba en memoria.
    // - el 'contenido' grande de un ssh_write_file sale del cuerpo a la bandeja antes de que el SDK lo lea
    //   (ContenidosEntrantes), atado a ESTA petición, y se suelta al terminarla.
    // Lo demás (GET del flujo SSE, DELETE de la sesión) pasa sin tocar. El tamaño lo limita Kestrel (MaxRequestBodySize, que
    // Program.cs fija en TransporteStdio.MaxBytesLinea, 64 MiB, como una línea de stdio) mientras se lee.
    public static class FiltroEntradaHttp
    {
        // Lo que se reserva de entrada si la petición no dice su tamaño (o dice uno mayor: se crece al leer).
        private const int TamanoInicial = 16 * 1024;
        private const int MaxReservaInicial = 1024 * 1024;

        // contenidos: donde se vuelca el 'contenido' grande de ssh_write_file (null en las pruebas que no lo miran).
        public static async Task ProcesarAsync(HttpContext contexto, Func<Task> siguiente, ContenidosEntrantes? contenidos = null)
        {
            if (!HttpMethods.IsPost(contexto.Request.Method))
            {
                await siguiente().ConfigureAwait(false);
                return;
            }

            CuerpoLeido cuerpo = new(GC.AllocateUninitializedArray<byte>((int)Math.Clamp(contexto.Request.ContentLength ?? TamanoInicial, 1, MaxReservaInicial), pinned: true), 0);
            try
            {
                cuerpo = await LeerAsync(contexto.Request.BodyReader, cuerpo, contexto.RequestAborted).ConfigureAwait(false);
                // Un BOM de UTF-8 delante: el SDK lo salta al leer (JsonSerializer.DeserializeAsync); se quita antes de examinar
                // y no le llega.
                int inicio = TransporteStdio.LongitudBom(cuerpo.Span);
                TransporteStdio.FijarPeticionDeLaLinea(cuerpo.Span[inicio..]);
                DepuracionInterna.Escribir($"POST de {cuerpo.Longitud} bytes");
                DetectorClavesRepetidas.ResultadoEnum examen = DetectorClavesRepetidas.Examinar(cuerpo.Span[inicio..]);
                if (examen != DetectorClavesRepetidas.ResultadoEnum.Valido)
                {
                    RequestId id = TransporteStdio.TryRecuperarId(cuerpo.Span[inicio..], out RequestId recuperado) ? recuperado : default;
                    await ResponderRechazoAsync(contexto, examen, id).ConfigureAwait(false);
                    return;
                }

                // Lo que el apartado del secreto no sabe mirar (SecretosEntrantes.MotivoRechazo: un lote, 'params' o 'arguments' que
                // no son objetos, un 'secreto' fuera de su sitio) se rechaza aquí, antes del volcado y del SDK; el cuerpo lo pone a
                // cero el finally de fuera. Lo que no se puede leer con las opciones del SDK cambia 'examen' (NoEsJson o FalloInterno)
                // y se responde como un rechazo del examen.
                if (SecretosEntrantes.MotivoRechazo(cuerpo.Span[inicio..], ref examen) is { } motivoForma)
                {
                    DepuracionInterna.Escribir("POST rechazado por su forma (un secreto fuera de su sitio, o 'params'/'arguments' que no son objetos)");
                    RequestId id = TransporteStdio.TryRecuperarId(cuerpo.Span[inicio..], out RequestId recuperado) ? recuperado : default;
                    await ResponderRechazoAsync(contexto, McpErrorCode.InvalidRequest, motivoForma, id).ConfigureAwait(false);
                    return;
                }

                if (examen != DetectorClavesRepetidas.ResultadoEnum.Valido)
                {
                    RequestId id = TransporteStdio.TryRecuperarId(cuerpo.Span[inicio..], out RequestId recuperado) ? recuperado : default;
                    await ResponderRechazoAsync(contexto, examen, id).ConfigureAwait(false);
                    return;
                }

                // El 'contenido' grande de un ssh_write_file, a la bandeja (el cuerpo se acorta). Un fallo inesperado del volcado
                // es un rechazo (fallo cerrado), como uno del examen.
                int longitud = cuerpo.Longitud - inicio;
                ContenidoVolcado? volcado;
                try
                {
                    volcado = contenidos?.Volcar(cuerpo.Bufer.AsSpan(inicio), ref longitud);
                    // Lo que el volcado corrió hacia delante sigue detrás, en claro (el final del contenido y lo que viniera
                    // después, también un 'texto' con secreto): a cero ya, no al terminar la petición.
                    CryptographicOperations.ZeroMemory(cuerpo.Bufer.AsSpan(inicio + longitud, cuerpo.Longitud - inicio - longitud));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    DepuracionInterna.Escribir($"fallo inesperado al volcar el contenido: {ex.GetType().Name}: {ex.Message}");
                    RequestId id = TransporteStdio.TryRecuperarId(cuerpo.Span[inicio..], out RequestId recuperado) ? recuperado : default;
                    await ResponderRechazoAsync(contexto, DetectorClavesRepetidas.ResultadoEnum.FalloInterno, id).ConfigureAwait(false);
                    return;
                }

                // El secreto de un ssh_input sale del cuerpo antes de que el SDK lo lea (SecretosEntrantes) y va atado a ESTA
                // petición (el filtro de mensaje corre en su flujo asíncrono), nunca a su id: en modo sin estado cada cliente
                // numera desde 1. Al terminar la petición, si ninguna llamada lo tomó (el SDK la rechazó antes), a cero.
                // Un fallo inesperado al apartarlo es un rechazo (fallo cerrado), como uno del volcado: no sigue al SDK con el
                // secreto ni sale de aquí como un 500 sin respuesta JSON-RPC. El cuerpo lo pone a cero el finally de fuera.
                SecretoRetenido? retenido;
                try
                {
                    retenido = SecretosEntrantes.Extraer(cuerpo.Bufer.AsSpan(inicio, longitud));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    DepuracionInterna.Escribir($"fallo inesperado al apartar el secreto: {ex.GetType().Name}: {ex.Message}");
                    if (volcado is not null)
                        contenidos!.Soltar(volcado);
                    RequestId id = TransporteStdio.TryRecuperarId(cuerpo.Bufer.AsSpan(inicio, longitud), out RequestId recuperado) ? recuperado : default;
                    await ResponderRechazoAsync(contexto, DetectorClavesRepetidas.ResultadoEnum.FalloInterno, id).ConfigureAwait(false);
                    return;
                }

                contexto.Request.Body = new MemoryStream(cuerpo.Bufer, inicio, longitud, writable: false, publiclyVisible: false);
                contexto.Request.ContentLength = longitud;
                SecretosEntrantes.ActualHttp.Value = retenido;
                ContenidosEntrantes.ActualHttp.Value = volcado;
                try
                {
                    await siguiente().ConfigureAwait(false);
                }
                finally
                {
                    SecretosEntrantes.ActualHttp.Value = null;
                    ContenidosEntrantes.ActualHttp.Value = null;
                    retenido?.Rechazar(SecretosEntrantes.MensajeNoEsDeEstaLlamada);
                    if (volcado is not null)
                        contenidos!.Soltar(volcado);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(cuerpo.Bufer);
            }
        }

        // El array (fijado) y cuánto de él es el cuerpo.
        private readonly record struct CuerpoLeido(byte[] Bufer, int Longitud)
        {
            public ReadOnlySpan<byte> Span => Bufer.AsSpan(0, Longitud);
        }

        // Todo el cuerpo, copiado bloque a bloque; cada bloque de Kestrel queda a cero antes de soltarlo. Si el array se queda
        // corto, el anterior se pone a cero al cambiarlo por uno mayor (también fijado). Si la lectura falla (cuerpo demasiado
        // grande, cliente que corta), quien llama pone a cero lo que ya se copió: lo que se lanza lleva el array en curso.
        private static async Task<CuerpoLeido> LeerAsync(PipeReader lector, CuerpoLeido cuerpo, CancellationToken token)
        {
            byte[] bufer = cuerpo.Bufer;
            int longitud = 0;
            try
            {
                while (true)
                {
                    ReadResult leido = await lector.ReadAsync(token).ConfigureAwait(false);
                    ReadOnlySequence<byte> datos = leido.Buffer;
                    if (datos.Length > bufer.Length - longitud)
                        bufer = Crecer(bufer, longitud, checked((int)(longitud + datos.Length)));

                    foreach (ReadOnlyMemory<byte> bloque in datos)
                    {
                        bloque.Span.CopyTo(bufer.AsSpan(longitud));
                        longitud += bloque.Length;
                        MemoryMarshal.AsMemory(bloque).Span.Clear();
                    }

                    lector.AdvanceTo(datos.End);
                    if (leido.IsCompleted)
                        return new CuerpoLeido(bufer, longitud);
                }
            }
            catch (Exception ex) when (!ReferenceEquals(bufer, cuerpo.Bufer))
            {
                // Relanza (Kestrel responde el fallo de la lectura). El array que conoce quien llama es el primero, que Crecer
                // ya puso a cero: este es el que tiene lo copiado.
                DepuracionInterna.Escribir($"lectura del cuerpo fallida con {longitud} bytes copiados: {ex.GetType().Name}: {ex.Message}");
                CryptographicOperations.ZeroMemory(bufer);
                throw;
            }
        }

        private static byte[] Crecer(byte[] bufer, int longitud, int necesario)
        {
            byte[] mayor = GC.AllocateUninitializedArray<byte>((int)Math.Min(Math.Max(2L * bufer.Length, necesario), Array.MaxLength), pinned: true);
            bufer.AsSpan(0, longitud).CopyTo(mayor);
            CryptographicOperations.ZeroMemory(bufer);
            return mayor;
        }

        // El texto con que el SDK rechaza un cuerpo que no es un mensaje JSON-RPC (StreamableHttpHandler, 2.2.0).
        internal const string MensajeNoEsJsonDelSdk = "Bad Request: The POST body did not contain a valid JSON-RPC message.";

        // 400 con el error JSON-RPC, como los rechazos del SDK (WriteJsonRpcErrorAsync): application/json. Lo que no es JSON,
        // con el mismo código y texto que daba el SDK, que ya no lo ve.
        private static async Task ResponderRechazoAsync(HttpContext contexto, DetectorClavesRepetidas.ResultadoEnum examen, RequestId id)
        {
            (McpErrorCode codigo, string texto) = examen == DetectorClavesRepetidas.ResultadoEnum.NoEsJson
                ? (McpErrorCode.InvalidRequest, MensajeNoEsJsonDelSdk)
                : TransporteStdio.ErrorDe(examen);
            await ResponderRechazoAsync(contexto, codigo, texto, id).ConfigureAwait(false);
        }

        private static async Task ResponderRechazoAsync(HttpContext contexto, McpErrorCode codigo, string texto, RequestId id)
        {
            contexto.Response.StatusCode = StatusCodes.Status400BadRequest;
            contexto.Response.ContentType = "application/json";
            JsonRpcError error = new() { Id = id, Error = new JsonRpcErrorDetail { Code = (int)codigo, Message = texto } };
            await JsonSerializer.SerializeAsync(contexto.Response.Body, error, McpJsonUtilities.DefaultOptions.GetTypeInfo<JsonRpcError>(), contexto.RequestAborted).ConfigureAwait(false);
        }
    }
}
