using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NativeSsh.Comun;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Utilidades
{
    public static class EsperasPrueba
    {
        // Plazo de las esperas a un suceso del shell real (sshd local o contenedor): holgado para una máquina cargada; solo
        // se agota si el suceso no llega.
        public static readonly TimeSpan LimiteShell = TimeSpan.FromSeconds(30);

        // Entre dos intentos de una espera por MCP (cada intento es una llamada al binario, que la atiende y la registra): sin
        // pausa, la espera giraba con miles de llamadas por segundo y le quitaba la CPU a lo que esperaba.
        public static readonly TimeSpan PausaSondeo = TimeSpan.FromMilliseconds(20);

        public static async Task EsperarHastaAsync(Func<bool> condicion, TimeSpan? limite = null)
        {
            DateTime tope = DateTime.UtcNow + (limite ?? TimeSpan.FromSeconds(5));
            while (!condicion())
            {
                if (DateTime.UtcNow > tope)
                    throw new TimeoutException("La condición no se cumplió a tiempo.");
                await Task.Delay(10);
            }
        }

        // El shell de la sesión ya empezó el comando de la petición (Peticion.IsInicioVisto: llegó su marca de inicio), o la
        // petición ya terminó: desde entonces ssh_input le envía lo tecleado, que le llega a él aunque no lo lea (queda en el
        // terminal); antes se rechaza. Sustituye a las esperas fijas tras lanzar un comando.
        public static Task EsperarComandoEnviadoAsync(GestorSesiones gestor, string id)
        {
            Peticion peticion = gestor.BuscarPeticion(id);
            return EsperarHastaAsync(() => peticion.IsInicioVisto || peticion.IsFinalizada, LimiteShell);
        }

        // Por MCP (el binario por stdio o por HTTP; llamar: la llamada a una herramienta, que devuelve el texto de su respuesta):
        // la salida del comando, releída desde el principio con ssh_output, contiene 'texto'. Para un comando que lo escribe
        // antes de leer: desde entonces consta que la orden llegó al shell y ssh_input no se rechaza. Sustituye a las esperas
        // fijas (un esperarSegundos en el ssh_exec) antes de ssh_input: con carga, la orden aún no había llegado al acabar.
        // Falla (con la última respuesta) en cuanto el comando termina sin el texto, o al agotarse 'limite' (LimiteShell).
        public static Task EsperarSalidaPorMcpAsync(Func<string, JsonObject, Task<string>> llamar, string id, string texto, TimeSpan? limite = null) =>
            EsperarRespuestaPorMcpAsync(() => llamar("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 0 }), r => r.Contains(texto, StringComparison.Ordinal), $"la salida de {id} con «{texto}»", limite);

        // Repite 'pedir' (una llamada a ssh_output, ssh_exec, ssh_input o ssh_cancel: su respuesta, con el control en la primera
        // línea) hasta que la respuesta cumple 'condicion', con PausaSondeo entre intentos, y la devuelve. Lo que ya no puede
        // cambiar no se sigue esperando: una respuesta cuyo control dice un estado final, o que no es la de un comando (un
        // error), sin cumplir la condición, falla al momento con esa respuesta; si se agota 'limite', con la última.
        public static async Task<string> EsperarRespuestaPorMcpAsync(Func<Task<string>> pedir, Func<string, bool> condicion, string que, TimeSpan? limite = null)
        {
            TimeSpan plazo = limite ?? LimiteShell;
            using CancellationTokenSource tope = new(plazo);
            while (true)
            {
                string respuesta = await pedir();
                if (condicion(respuesta))
                    return respuesta;
                if (EstadoFinal(respuesta) is { } final)
                    throw new InvalidOperationException($"Se esperaba {que}, pero {final} sin eso. Última respuesta: {respuesta}");
                try
                {
                    await Task.Delay(PausaSondeo, tope.Token);
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException($"Se esperaba {que} y no llegó en {plazo.TotalSeconds:0} s. Última respuesta: {respuesta}");
                }
            }
        }

        // Qué dice el control (la primera línea) de una respuesta de ssh_exec, ssh_output, ssh_input o ssh_cancel si ya no va a
        // cambiar: «el comando terminó (<estado>)», «la respuesta no es la de un comando»; null mientras el comando no ha
        // terminado. Un control que no se entiende cuenta como final, con su motivo: nunca se sigue esperando a ciegas.
        public static string? EstadoFinal(string respuesta)
        {
            string primera = respuesta.Split('\n', 2)[0];
            JsonNode? control;
            try
            {
                control = JsonNode.Parse(primera);
            }
            catch (JsonException)
            {
                return "la respuesta no es la de un comando (su primera línea no es su control)";
            }

            return control is JsonObject objeto ? EstadoFinal(objeto) : "la respuesta no es la de un comando (su primera línea no es su control)";
        }

        // El estado que dice el control de una respuesta, o null si su primera línea no es un control con estado.
        public static string? EstadoDe(string respuesta)
        {
            try
            {
                return JsonNode.Parse(respuesta.Split('\n', 2)[0]) is JsonObject control && control["estado"] is JsonValue valor && valor.GetValueKind() == JsonValueKind.String ? valor.GetValue<string>() : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // Lo mismo con el control ya leído.
        public static string? EstadoFinal(JsonNode control)
        {
            if (control["estado"] is not JsonValue valor || valor.GetValueKind() != JsonValueKind.String)
                return "el control no trae su estado";
            string estado = valor.GetValue<string>();
            return !Enum.TryParse(estado, ignoreCase: false, out EstadoPeticionEnum leido) || !Enum.IsDefined(leido) ? $"el control trae un estado que no se conoce ('{estado}')"
                : leido.IsFinal() ? $"el comando terminó ({estado})"
                : null;
        }

        // La petición terminó (en cualquier estado final).
        public static Task EsperarFinAsync(GestorSesiones gestor, string id) =>
            gestor.BuscarPeticion(id).Finalizacion.WaitAsync(LimiteShell);

        // La salida de la petición contiene el texto (sin consumirla: se lee desde el principio de lo que conserva).
        public static Task EsperarSalidaAsync(GestorSesiones gestor, string id, string texto)
        {
            Peticion peticion = gestor.BuscarPeticion(id);
            return EsperarHastaAsync(() => TextoSalida(peticion).Contains(texto, StringComparison.Ordinal), LimiteShell);
        }

        // Toda la salida que conserva la petición, sin consumirla.
        public static string TextoSalida(Peticion peticion)
        {
            byte[] bytes = new byte[(int)Math.Min(Math.Max(peticion.Salida.Longitud, 0), 1024 * 1024)];
            int copiados = peticion.Salida.Leer(0, bytes).Copiados;
            return Encoding.UTF8.GetString(bytes, 0, copiados);
        }
    }
}
