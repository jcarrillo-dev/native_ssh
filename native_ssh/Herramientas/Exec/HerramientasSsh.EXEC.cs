using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Exec;
using NativeSsh.Sesion;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        [McpServerTool(Name = "ssh_exec", Destructive = true, OpenWorld = true)]
        [Description("Ejecuta comandos bash de sistema, compilación, despliegue o gestión de servicios y procesos (systemctl, pm2, git, docker, tests, curl). Va por el shell persistente del destino (UNO por destino), en cola FIFO con ssh_write_file, ssh_replace_file_content y ssh_set_cwd: mientras un comando no termina, todo lo siguiente de ese destino espera. Por HTTP, o con otro texto de destino, no se garantiza el orden; ahí, espera la respuesta antes de lanzar lo que dependa de ella. Las variables del shell siguen de una llamada a otra; cada comando empieza en el directorio de trabajo de ssh_set_cwd (o en $HOME): un 'cd' dentro del comando solo vale para ese comando. Si no termina en esperarSegundos, la respuesta llega con estado 'Ejecutando' (o 'Encolado' si aún espera su turno en la cola del shell) y el comando sigue ocupando el shell o su puesto en la cola: espera con ssh_output o córtalo con ssh_cancel. Un servicio o un proceso que deba seguir vivo se lanza con setsid, sin entrada y con su salida a un archivo ('setsid cmd > archivo.log 2>&1 < /dev/null &'; guarda $! para pararlo después: con 'set -m' no es su pid), NUNCA solo con '&' o 'nohup': el Ctrl+C de ssh_cancel o de un plazo agotado, aunque sean de otro comando, también le llega y puede pararlo (a node lo para) sin que la respuesta lo diga. Admite tuberías para filtrar salidas de procesos (ej. 'pm2 list | grep online'). NO USAR para buscar patrones o cadenas en archivos (usa ssh_search), para localizar archivos por nombre, patrón o tamaño (usa ssh_find; find por ssh_exec solo para lo que ssh_find no hace: sin distinguir mayúsculas (-iname), por ruta (-path), fecha (-mtime, -newer), dueño (-user), permisos (-perm) o actuando sobre lo encontrado (-exec, -delete)), para explorar estructura de directorios (usa ssh_list_dir), para leer archivos (usa ssh_read_file; salvo un archivo con secretos, como un .env, del que solo necesitas nombres o recuentos: sácalos con ssh_exec filtrando en el servidor, p. ej. 'cut -d= -f1 .env'), para ver permisos, dueño o tamaño (usa ssh_stat) ni para editar (usa ssh_replace_file_content / ssh_write_file; un archivo mayor que el límite fijo de ssh_replace_file_content se edita, en este orden: si el cambio es localizado, aquí con herramientas del servidor como sed -i; si no, reescribiéndolo con UNA ssh_write_file con overwrite=true si puedes emitirlo entero; y solo si no, por partes con ssh_write_file y append=true (NO es atómico); nunca con echo >, tee ni heredocs). Para fijar el directorio de trabajo continuo usa ssh_set_cwd. Si la salida puede ser grande o no sabes cuánto ocupará (consultas SQL, logs, volcados, listados largos) usa SIEMPRE guardarSalida=true y después ssh_read_file o ssh_search sobre el archivo. La respuesta trae dos bloques: primero el control (JSON en una línea: id, destino, estado —Encolado, Ejecutando, Completado, Cancelado, TiempoAgotado, ShellPerdido o Error—, codigoSalida, desdeByte, siguienteByte, hasMasSalida, hasSalidaDescartada, segundosEjecucion, segundosSinSalida y aviso; con guardarSalida, también archivo, lineas y bytes; los campos sin valor no aparecen) y después la salida del comando tal cual, sin secuencias de escape ANSI (con guardarSalida, solo sus 5 primeras líneas, detrás de una primera línea '[vista previa: …]' que dice cuántas son de cuántas). Cada respuesta lleva como mucho 64 KiB de salida: con hasMasSalida=true, sigue con ssh_output desde siguienteByte. De cada comando se conserva como mucho 1 MiB de salida: si da más, se descarta su principio (hasSalidaDescartada=true); con guardarSalida=true no se pierde nada.")]
        public async Task<CallToolResult> EjecutarAsync(
            [Description("usuario@servidor[:puerto]; el servidor puede ser un alias de ~/.ssh/config. Sin usuario se usa el User de ~/.ssh/config o, si no lo hay, el usuario local.")] string destino,
            [Description("Comando bash. Admite varias líneas, heredocs y comillas.")] string comando,
            [Description("Tiempo máximo de ejecución; al agotarse se envía Ctrl+C. Ctrl+C lo recibe el programa en primer plano (y lo lanzado en segundo plano sin setsid, que puede pararse): si termina normal (lo atrapa, como sudo, o le llega mientras el shell lo arranca o cuando ya había acabado), el shell sigue con el resto de la lista de órdenes; el codigoSalida 130 lo pone native_ssh, no es el de la lista. Entre 1 y 3600.")] int timeoutSegundos = 300,
            [Description("Cuánto esperar el resultado antes de responder, entre 0 y 120 segundos. Si el comando no ha terminado, responde con estado 'Ejecutando' (o 'Encolado' si aún espera su turno en la cola del shell) y el comando sigue: espera con ssh_output (con su id).")] int esperarSegundos = 20,
            [Description(DescripcionGuardarSalida)] bool guardarSalida = false,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} comando={comando} timeoutSegundos={timeoutSegundos} esperarSegundos={esperarSegundos} guardarSalida={guardarSalida}");
            if (string.IsNullOrWhiteSpace(comando))
                throw new NativeSshException("El comando está vacío.");

            // El comando viaja dentro del script en base64 y bash descarta el NUL al decodificarlo: se ejecutaría otro.
            ExigirValorLiteral(comando, "El comando", "de un comando: bash lo descartaría y ejecutaría otro distinto. No se ha enviado nada.");
            // La sesión que había al entrar, antes de la comprobación de solo lectura (que puede esperar al DNS): si
            // ssh_disconnect la cierra o el destino pasa a otra conexión mientras tanto, el comando no corre en otra.
            DestinoDeLlamada entrada = gestor.Entrar(destino);
            await ExigirEscrituraPermitidaAsync(entrada.Destino, "ssh_exec", cancellationToken).ConfigureAwait(false);
            // El comando empieza en el directorio de trabajo: espera a un ssh_set_cwd en curso. Lo esperado se descuenta
            // de esperarSegundos.
            // La sesión se fija antes de esperar: si ssh_disconnect la cierra durante la espera, el comando no corre en otra.
            SesionDeLlamada llamada = gestor.Atar(entrada);
            TimeSpan esperado = await EsperarCambiosDirectorioAsync(llamada, null, TimeSpan.FromSeconds(MaxSegundosEspera), cancellationToken).ConfigureAwait(false);
            Peticion peticion = gestor.Ejecutar(llamada, comando, TimeSpan.FromSeconds(timeoutSegundos), isGuardarSalida: guardarSalida, herramientaEscritura: "ssh_exec", isUltimoPaso: true);
            if (guardarSalida)
                SalidasGuardadas.Recordar(peticion.IdTexto, peticion.Destino.Clave, RecortarDescripcion(peticion), peticion.SecretosSesion);
            await EsperarAsync(peticion.Finalizacion, Math.Max(0, esperarSegundos - (int)esperado.TotalSeconds), cancellationToken).ConfigureAwait(false);
            return DosBloques(Resultado(peticion, 0));
        }

        // Comandos de los ssh_exec con guardarSalida, para ssh_search. Del proceso entero: las instancias de
        // HerramientasSsh son por llamada. 64 shells por sesión con salidas guardadas (MaxShellsConGuardado) por 100 archivos
        // cada uno (SalidaGuardada.MaxArchivosPorShell) son 6400: el tope cubre una sesión llena con margen. Cada uno guarda
        // el id (32 caracteres) y el comando recortado (como mucho MaxCaracteresComando).
        internal const int MaxComandosGuardados = 8192;

        internal static readonly ComandosGuardados SalidasGuardadas = new(MaxComandosGuardados);

        private const string DescripcionGuardarSalida = "Pon true SIEMPRE que la salida pueda ser grande o no sepas cuánto ocupará (consultas SQL, logs, volcados, listados largos): la salida completa (stdout y stderr, sin el límite de 1 MiB) se guarda en un archivo del servidor (/tmp/native_ssh-<usuario>/…, solo legible por ese usuario) y la respuesta trae solo el control (estado, codigoSalida, archivo, lineas, bytes) y, en el bloque de la salida, la línea '[vista previa: …]' seguida de las 5 primeras líneas. Después lee el archivo por tramos con ssh_read_file o busca en él con ssh_search (con ruta = su directorio, en todas las salidas guardadas de ese shell a la vez: la respuesta da el comando de cada <id>.out que native_ssh recuerde); NUNCA lo vuelques entero con cat. NO lo uses con comandos interactivos: lo que el comando pregunte por su salida va al archivo y no lo verás (la contraseña de sudo sí se ve: va por el terminal). Los archivos se borran con ssh_reset_shell, ssh_disconnect o al cerrarse la sesión (al cerrarse native_ssh, solo si el servidor responde a tiempo: si no, los barre otro shell que use guardarSalida pasadas 24 h; un shell nuevo que se abra solo, tras un plazo agotado, una cancelación o una caída, no los borra); como mucho 100 archivos o 256 MiB por shell (por encima, el comando no se ejecuta y la respuesta lo dice).";

        [McpServerTool(Name = "ssh_output", ReadOnly = true, Idempotent = true)]
        [Description("Lee la salida de un comando de ssh_exec a partir de 'desdeByte' o, sin él, desde donde acabó la respuesta de ese comando leída en orden que más lejos llegó (como mucho 64 KiB por respuesta). Si sigue en ejecución o aún espera su turno en la cola del shell (estado 'Ejecutando' o 'Encolado'), espera hasta 'esperarSegundos' a que termine: es la forma de esperar a un comando ya lanzado, en lugar de un 'sleep'. Responde con los mismos dos bloques que ssh_exec: el control (JSON) y la salida tal cual; con guardarSalida, al terminar da el archivo, sus líneas y sus bytes. No da la salida de las peticiones internas de otras herramientas: su resultado lo da la propia herramienta.")]
        public async Task<CallToolResult> LeerSalidaAsync(
            [Description("Id devuelto por ssh_exec.")] string id,
            [Description("Posición desde la que leer: el 'siguienteByte' de una respuesta, o 0 para releer desde el principio. Sin ella, desde donde acabó la respuesta de este comando leída en orden (sin desdeByte, o con uno que no pasaba de ahí) que más lejos llegó: lo que dio un salto hacia delante se vuelve a dar al llegar a él. Si una respuesta no te llegó, pide con desdeByte el último siguienteByte que recibiste.")] long? desdeByte = null,
            [Description("Cuánto esperar a que termine, entre 0 y 120 segundos (por defecto 0: responde al momento).")] int esperarSegundos = 0,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"id={id} desdeByte={desdeByte} esperarSegundos={esperarSegundos}");
            Peticion peticion = gestor.BuscarPeticion(id);
            if (peticion.Herramienta is { } herramienta && peticion.Transferencia is null)
                throw new NativeSshException(MensajePeticionInterna(peticion, herramienta, "ssh_output no da su salida", peticion.Estado));

            await EsperarAsync(peticion.Finalizacion, esperarSegundos, cancellationToken).ConfigureAwait(false);
            return DosBloques(Resultado(peticion, desdeByte ?? peticion.SiguienteSinDar));
        }

        [McpServerTool(Name = "ssh_cancel", Destructive = true, Idempotent = true)]
        [Description("Cancela un comando por su id (el de ssh_exec): si está encolado no llega a ejecutarse; si está en ejecución se envía Ctrl+C y, si no responde, se cierra el canal del shell (se pierden las variables del shell; el siguiente comando abre uno nuevo en el mismo directorio de trabajo, sin borrar los archivos de guardarSalida). Ctrl+C lo recibe el programa en primer plano (y lo lanzado en segundo plano sin setsid, que puede pararse): si termina normal (lo atrapa, como sudo, o le llega mientras el shell lo arranca o cuando ya había acabado), el shell sigue con el resto de la lista de órdenes; el codigoSalida 130 lo pone native_ssh, no es el de la lista. **Para pararlo todo (el comando, el resto de su línea y lo que espera en la cola), usa ssh_reset_shell con vaciarCola=true, no ssh_cancel**, que solo corta lo que está en ejecución. Por seguridad, lanza los comandos largos de uno en uno, en llamadas separadas: el shell es persistente y las variables siguen de una a otra. Espera unos segundos a que termine y responde con los dos bloques de ssh_exec (estado Cancelado cuando termina), con su salida desde el byte 0, como ssh_exec: lo que aún no viste, con ssh_output sin desdeByte. Es la ÚNICA forma de interrumpir un comando: NUNCA envíes Ctrl+C con ssh_input.")]
        public async Task<CallToolResult> CancelarAsync(
            [Description("Id del comando.")] string id,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"id={id}");
            Peticion peticion = gestor.BuscarPeticion(id);
            _ = peticion.SolicitarCancelacion();
            await EsperarAsync(peticion.Finalizacion, (int)Math.Ceiling(opciones.EsperaTrasCtrlC.TotalSeconds) + 3, cancellationToken).ConfigureAwait(false);
            if (peticion.Herramienta is not { } herramienta || peticion.Transferencia is not null)
                return DosBloques(Resultado(peticion, 0));

            EstadoPeticionEnum estado = peticion.Estado;
            opciones.EstadoLeidoPrueba?.Invoke(peticion);
            return new CallToolResult { Content = [new TextContentBlock { Text = MensajePeticionInterna(peticion, herramienta, $"se pidió cancelarla (estado: {estado}), pero su salida no se muestra", estado) }] };
        }

        // ssh_output, ssh_input y ssh_cancel sobre el id de una petición interna de una herramienta (Peticion.Herramienta): de
        // qué herramienta es y que su resultado lo da ella, nunca su salida. ssh_input y ssh_cancel actúan igual
        // que con un comando (entrada, p. ej. la contraseña de sudo de una escritura con sudo=true; cancelación); el aviso de la petición sí (p. ej. el
        // de una escritura atascada en un servidor que no lee: solo ssh_disconnect la corta), que no lleva nada del archivo.
        // estado: el ya leído que cita 'accion'; el aviso es el que va con él (Peticion.AvisoSegun), no uno leído después.
        internal static string MensajePeticionInterna(Peticion peticion, string herramienta, string accion, EstadoPeticionEnum estado) =>
            $"La petición {peticion.IdTexto} es interna de {herramienta} («{RecortarDescripcion(peticion)}»): {accion}. Su resultado lo da la respuesta de {herramienta} (lo que hizo o, si falló, su error), no esta herramienta.{(peticion.AvisoSegun(estado) is { Length: > 0 } aviso ? " " + aviso : string.Empty)}";
    }
}
