using NativeSsh.Comun;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Sesion
{
    // Una llamada de herramienta atada a la sesión que resolvió al entrar (GestorSesiones.Atar), la única resolución del
    // destino que puede crear una sesión. Todo lo que la llamada hace después va por Sesion (el $HOME de '~', el directorio,
    // las peticiones del shell, los canales exec, la transferencia); Texto, el destino tal como lo pidió el cliente, solo
    // sirve para comprobar sin crear nada que el destino sigue llevando a esa sesión (GestorSesiones.IsVigente). Sin esto,
    // cada paso volvía a resolver el texto y un ssh_disconnect o un cambio de la configuración de ssh en medio de la llamada
    // creaba o conectaba otra sesión, o mezclaba datos de dos (el $HOME de un usuario guardado en la sesión de otro).
    // HomeExigido: el directorio de partida con que la llamada resolvió '~' o una ruta relativa sin ssh_set_cwd; lo llevan
    // sus peticiones del shell (Peticion.HomeExigido), que no se envían a un shell que ya no lo tenga.
    public sealed record SesionDeLlamada(string Texto, DestinoSsh Destino, SesionShell Sesion)
    {
        public string? HomeExigido { get; set; }

        // El instante en que llegó la llamada (InstantesLlamadas). Lo llevan sus peticiones del shell (Peticion.InstanteDeLaLlamada):
        // tras un ssh_reset_shell con vaciarCola=true que llegó después, ya no entran en la cola (SesionShell.Encolar).
        public required long InstanteAlEntrar { get; init; }

        // La lectura de stdin que trajo el primer byte de su línea (InstantesLlamadas.DeEstaLlamadaConSuLectura).
        public required long InstanteLectura { get; init; }
    }

    // Lo que una herramienta anota al entrar, antes de cualquier espera y sin crear nada (GestorSesiones.Entrar): el destino
    // resuelto y la sesión que tenía entonces (null si no tenía ninguna). Las esperas previas al atado (la comprobación de solo
    // lectura, que puede resolver nombres por DNS; los ssh_set_cwd en curso) dejan pasar un ssh_disconnect o un cambio de la
    // configuración de ssh: GestorSesiones.Atar exige después la misma sesión (o, si no había, que el destino siga resolviendo
    // a la misma) y, si no, falla sin crear ni tocar otra. Sin esto, el atado tras la espera creaba una sesión nueva en $HOME
    // y ejecutaba allí lo que la llamada pedía para el directorio de la cerrada, o dejaba creada la del destino viejo.
    // CierresAlEntrar: cuántas sesiones de esa clave había cerrado ya ssh_disconnect (GestorSesiones). Sin sesión al entrar, el
    // atado falla también si ese número cambió: otra llamada abrió una y ssh_disconnect la cerró mientras esta esperaba, y
    // atarse entonces era abrir otra en $HOME después del ssh_disconnect.
    // InstanteAlEntrar: el instante en que llegó la llamada (InstantesLlamadas); pasa a la sesión de la llamada al atarse, y el
    // atado falla si un ssh_disconnect de esa clave cortó después de él (aunque no hubiera sesión que cerrar).
    public sealed record DestinoDeLlamada(string Texto, DestinoSsh Destino, SesionShell? Existente, long CierresAlEntrar)
    {
        public required long InstanteAlEntrar { get; init; }

        public required long InstanteLectura { get; init; }
    }
}
