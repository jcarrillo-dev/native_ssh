using ModelContextProtocol;

namespace NativeSsh.Comun
{
    /// Error esperado cuyo mensaje se devuelve tal cual al cliente MCP. No debe contener secretos.
    public sealed class NativeSshException : McpException
    {
        public NativeSshException(string mensaje) : base(mensaje)
        {
        }

        public NativeSshException(string mensaje, Exception interna) : base(mensaje, interna)
        {
        }

        // Al conectar: el fallo es local y anterior a la red (ninguna credencial utilizable), así que no cuenta en el
        // limitador de conexiones (LimitadorConexiones protege el 'ufw limit' del servidor, que no ha visto nada).
        public bool IsAntesDeLaRed { get; init; }

        // En un canal exec: terminó sin resultado (venció su límite local o cayó la conexión) con su apertura ya pedida, así que la
        // orden pudo llegar al servidor y ejecutarse, o no. Quien tiene un efecto (el borrado de un temporal) no puede darlo por no
        // hecho (HerramientasSsh.TemporalBorradoSinTerminar). Una propiedad y no una InnerException: ssh_info y ssh_logs miran que
        // el error del canal que mide el $HOME no la tenga para seguir sin él.
        public bool IsOrdenPedidaSinResultado { get; init; }

        // Al conectar: falló el intento de conexión de quien la pidió (la clave del host, la autenticación, el plazo, sin
        // credenciales, la conexión retenida…). Lo marca quien intentó conectar, sobre lo que lanzó su intento
        // (SesionShell.ObtenerConexionAsync), y no se deduce del estado de la sesión: la cola, los canales exec y el sftp no tapan
        // con el texto del cierre de la sesión un fallo que pasó (SesionShell.IsFalloRealDeLaConexion).
        public bool IsFalloAlConectar { get; internal set; }

        // De una entrada de solo lectura: por qué no se sabe qué configuración leyó ssh (el archivo que se salta sin avisar, el que cambió
        // mientras lo leía), para el rechazo de una escritura (DestinosSoloLectura). null en los demás errores.
        public string? ConfiguracionIlegible { get; init; }
    }
}
