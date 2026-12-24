using System.Diagnostics;
using NativeSsh.Buffers;
using NativeSsh.Transporte;

namespace NativeSsh.Herramientas.Exec
{
    // El comando de cada ssh_exec con guardarSalida=true, por el id de su petición (el nombre de su '<id>.out'), para que
    // ssh_search diga de qué comando sale cada salida guardada que encuentra. Aparte de RegistroPeticiones, que poda
    // las peticiones terminadas (MaxPeticionesRetenidas, RetencionPeticionesFinalizadas) mucho antes de que se borren sus
    // archivos (hasta 100 por shell): aquí solo queda el comando ya recortado y saneado como en ssh_status (sin saltos de
    // línea y a MaxCaracteresComando), nunca la salida, lo enviado con ssh_input ni el envoltorio de SalidaGuardada (se
    // construye al enviarlo al shell; Peticion.Descripcion es el comando que pidió el cliente). Las herramientas que van
    // por el shell (ssh_write_file, ssh_replace_file_content, ssh_set_cwd) no pasan por ssh_exec y nunca se registran.
    // Del proceso entero, como las peticiones (las instancias de HerramientasSsh son por llamada): un proceso nuevo empieza
    // vacío. Como mucho 'capacidad' comandos; al llegar al tope se olvida el más antiguo. Un id olvidado (por el tope, por
    // ser de otro proceso de native_ssh o de antes de un reinicio) no se sustituye por nada: ssh_search dice que no se sabe.
    // Los ids de petición son aleatorios de 128 bits y no se repiten, así que un comando cuyo archivo ya se borró
    // (ssh_reset_shell, ssh_disconnect) puede quedarse sin daño: ninguna búsqueda volverá a dar su id.
    // Al cerrar su sesión (ssh_disconnect, antes de poner a cero sus secretos) el comando se sella con ellos (SellarCon), como
    // la descripción de su petición (Peticion.Sellar): ssh_search, sobre un '<id>.out' que siga en el servidor (una copia, o un
    // borrado que falló), lo cita igual que ssh_status, tapado. Antes se quedaba como se guardó y, tras ssh_disconnect,
    // ssh_status daba la marca y ssh_search el texto en claro. Con la sesión abierta, ssh_search lo tapa al citarlo con su
    // sesión (TryBuscarParaCitar), como ssh_status la descripción de la petición.
    internal sealed class ComandosGuardados
    {
        private readonly Lock _candado = new();
        private readonly Dictionary<string, Recordado> _porId = new(StringComparer.Ordinal);
        private readonly Queue<string> _orden = new();

        // Los ids cuyo comando aún no se ha sellado, con la sesión con que se sellará; salen al sellarlo o al olvidarlo.
        private readonly Dictionary<string, SecretosSesion> _sinSellar = new(StringComparer.Ordinal);
        private long _siguiente;

        // Precondición: capacidad > 0 (la fija el código, no el cliente).
        public ComandosGuardados(int capacidad)
        {
            Debug.Assert(capacidad > 0, "La capacidad debe ser positiva.");
            Capacidad = capacidad;
        }

        // Orden: el de registro (el de ejecución de los ssh_exec), para listarlos igual sea cual sea el orden de los resultados.
        // Destino: la clave del destino en el que se ejecutó (DestinoSsh.Clave, la de ssh_status): ssh_search solo da el
        // comando en una búsqueda en ese mismo destino.
        internal readonly record struct Recordado(long Orden, string Destino, string Comando);

        public int Capacidad { get; }

        public int Cantidad
        {
            get
            {
                lock (_candado)
                    return _porId.Count;
            }
        }

        // id: Peticion.IdTexto; destino: DestinoSsh.Clave de la petición; comando: el ya recortado y saneado
        // (HerramientasSsh.Recortar); sesion: la de la petición (Peticion.SecretosSesion), con cuyos secretos se sella al cerrarla.
        // Un id ya registrado no cambia. Con la sesión ya liberada se guarda sellado como la marca: lo que nace después del
        // cierre nace sellado, como la petición (Peticion.UsarSecretosSesion).
        public void Recordar(string id, string destino, string comando, SecretosSesion? sesion = null)
        {
            lock (_candado)
            {
                if (_porId.ContainsKey(id))
                    return;

                if (_orden.Count >= Capacidad)
                {
                    string olvidado = _orden.Dequeue();
                    _ = _porId.Remove(olvidado);
                    _ = _sinSellar.Remove(olvidado);
                }

                // Una sola lectura de la liberación decide las dos cosas: con dos, una liberación entre ellas dejaba el comando sin
                // sellar y fuera de los que sella la segunda pasada del cierre.
                bool isLiberada = sesion is { IsLiberado: true };
                bool isNaceSellado = isLiberada && sesion!.HasRegistrado;
                _porId[id] = new Recordado(_siguiente++, destino, isNaceSellado ? Tapar(comando, sesion!) : comando);
                _orden.Enqueue(id);
                if (sesion is not null && !isLiberada)
                    _sinSellar[id] = sesion;
            }
        }

        // Justo antes de que la sesión libere sus secretos (GestorSesiones.LiberarSecretos), y otra vez justo después: los comandos
        // de esa sesión, tapados con ellos (con la sesión ya liberada, enteros como la marca: el que se recordó entre las dos
        // pasadas, o el de una sesión que registró su primer secreto entre ellas). Como Peticion.Sellar: una sesión sin ningún
        // secreto no tiene nada que tapar y sus comandos se quedan como estaban (en la primera pasada, a la espera de la segunda).
        public void SellarCon(SecretosSesion sesion)
        {
            lock (_candado)
            {
                if (!sesion.HasRegistrado && !sesion.IsLiberado)
                    return;

                List<string>? deLaSesion = null;
                foreach ((string id, SecretosSesion deEste) in _sinSellar)
                    if (ReferenceEquals(deEste, sesion))
                        (deLaSesion ??= []).Add(id);
                if (deLaSesion is null)
                    return;

                foreach (string id in deLaSesion)
                {
                    _ = _sinSellar.Remove(id);
                    if (sesion.HasRegistrado && _porId.TryGetValue(id, out Recordado recordado))
                        _porId[id] = recordado with { Comando = Tapar(recordado.Comando, sesion) };
                }
            }
        }

        // Como Peticion.SellarTexto (FiltroTapado.TaparAlSellar): con los secretos de la sesión y los de las demás abiertas en ese
        // momento, viendo el secreto a través de un control o de una secuencia de escape. ssh_search lo cita en una cadena JSON,
        // que escapa el control («\u001B»), y ya nada reconocería allí un secreto partido; y la otra sesión puede cerrarse antes
        // de que se cite.
        private static string Tapar(string comando, SecretosSesion sesion) => FiltroTapado.TaparAlSellar(comando, sesion);

        // Solo para las pruebas: el comando guardado tal cual, sin la sesión con que taparlo. Para citarlo, TryBuscarParaCitar
        // (ComandosGuardadosTests comprueba que nada de native_ssh llama a este).
        internal bool TryBuscarGuardadoPrueba(string id, out Recordado recordado)
        {
            lock (_candado)
                return _porId.TryGetValue(id, out recordado);
        }

        // El comando de 'id' para citarlo y la sesión con que taparlo, leídos a la vez bajo el candado del sello, como
        // Peticion.DescripcionParaCitar: sellado, el texto sellado y ninguna (ya está tapado con sus secretos, que tras liberarlos
        // no se pueden buscar); sin sellar, el texto y su sesión, que el tapado busca en la misma toma en que mira si se liberó
        // (liberada entre medias, sale como la marca).
        public bool TryBuscarParaCitar(string id, out Recordado recordado, out SecretosSesion? sesion)
        {
            lock (_candado)
            {
                sesion = _sinSellar.GetValueOrDefault(id);
                return _porId.TryGetValue(id, out recordado);
            }
        }
    }
}
