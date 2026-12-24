using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Seguridad;

namespace NativeSsh.Sesion
{
    // Canal de shell interactivo. Leer bloquea hasta que hay datos y devuelve 0 al cerrarse.
    public interface ICanalShell : IDisposable
    {
        int Leer(Span<byte> destino);

        void Escribir(ReadOnlySpan<byte> datos);
    }

    // Resultado de un canal exec: stdout y stderr separados, sin PTY. CodigoSalida es null si el proceso terminó por
    // una señal (SenalSalida) o el servidor no envió código. HasExcedidoTope: stdout+stderr superaron el tope, se cerró
    // el canal y la salida no está completa (no debe usarse). IsMarcaSalida: llegó la marca de inicio del programa en stdout
    // (ConstructorComandoExec.MarcaInicio), y Salida (o lo copiado al flujo de salida) es solo lo de detrás; sin ella, Salida
    // va vacía (lo de stdout era del shell de login y se descarta).
    // IsMarcaErrores: llegó la de stderr por stderr (SesionShell.ExigirProgramaArrancado); sin ella, con la de stdout, el
    // perfil redirigió los errores, y una bajada que no cuadre lo dice como causa.
    public sealed record ResultadoCanalExec(int? CodigoSalida, string? SenalSalida, ReadOnlyMemory<byte> Salida, ReadOnlyMemory<byte> Errores, bool HasExcedidoTope, bool IsMarcaSalida = false, bool IsMarcaErrores = false)
    {
        // La marca de stderr llegó por stdout delante de la de stdout (FiltroMarcaInicio.IsMarcaErroresDelante): un perfil con
        // '2>&1'. Si no llegó también por stderr, SesionShell.ExigirProgramaArrancado da el error de los errores mezclados.
        public bool IsMarcaErroresDelante { get; init; }

        // El adaptador vio la marca de stderr de la llamada en lo que copió de stdout al flujo de salida (la bajada), que no está en
        // Salida.
        public bool IsMarcaErroresEnFlujo { get; init; }

        // Lo que Borrar pone a cero. El adaptador de SSH.NET entrega tramos de los arrays de sus flujos (Flujos: fijados y del
        // pool, PoolFijado) y copias propias (Buferes: lo recortado, la línea de fin); la sesión puede recortar esos tramos,
        // vaciarlos o cambiarlos por otros (ExigirProgramaArrancado), así que Borrar no depende de lo que el resultado enseñe al
        // final. Un adaptador sin flujos (los de las pruebas) da arrays sueltos: la sesión los apunta en Buferes (ConBuferes).
        public IReadOnlyList<byte[]> Buferes { get; init; } = [];

        internal IReadOnlyList<FlujoBorrable> Flujos { get; init; } = [];

        // El mismo resultado con los arrays de sus cuatro tramos apuntados en Buferes, si no vienen de flujos (esos vuelven al
        // pool al borrarse y no se tocan después): la sesión lo llama al recibirlo, antes de cambiar nada.
        public ResultadoCanalExec ConBuferes()
        {
            if (Flujos.Count > 0)
                return this;

            List<byte[]> buferes = new(Buferes.Count + 4);
            foreach (byte[] bufer in Buferes)
                buferes.Add(bufer);
            Apuntar(buferes, Salida);
            Apuntar(buferes, Errores);
            Apuntar(buferes, Fin);
            Apuntar(buferes, Recortado);
            return this with { Buferes = buferes };
        }

        // Todo lo que devolvió el canal, a cero: lo llama quien ya ha sacado de ello su respuesta o su error, y la sesión cuando
        // no lo entrega. Después nadie puede usar Salida, Errores, Fin ni Recortado: los arrays de los flujos vuelven al pool y
        // otro puede recibirlos. Llamarlo otra vez no hace daño (los flujos ya están vacíos y los demás arrays son propios).
        public void Borrar()
        {
            foreach (byte[] bufer in Buferes)
                CryptographicOperations.ZeroMemory(bufer);

            if (Flujos.Count == 0)
            {
                BorrarTramo(Salida);
                BorrarTramo(Errores);
                BorrarTramo(Fin);
                BorrarTramo(Recortado);
            }

            foreach (FlujoBorrable flujo in Flujos)
                flujo.Borrar();
        }

        private static void Apuntar(List<byte[]> buferes, ReadOnlyMemory<byte> tramo)
        {
            if (MemoryMarshal.TryGetArray(tramo, out ArraySegment<byte> segmento) && segmento.Array is { Length: > 0 } array && !buferes.Contains(array))
                buferes.Add(array);
        }

        private static void BorrarTramo(ReadOnlyMemory<byte> tramo)
        {
            if (MemoryMarshal.TryGetArray(tramo, out ArraySegment<byte> segmento) && segmento.Array is { } array)
                CryptographicOperations.ZeroMemory(array);
        }

        // Sin la línea de inicio, lo último que llegó por stdout (FiltroMarcaInicio.Recortado, como mucho 4 KiB): SesionShell busca
        // allí la marca de stderr con el nonce de la llamada (un perfil que cruza las salidas). Nunca se muestra.
        public ReadOnlyMemory<byte> Recortado { get; init; }

        // La huella de la clave de host de la conexión que llevó el canal (la pone SesionShell): ssh_info liga lo que comprobó a
        // esta, no a la de la conexión vigente cuando termina (que puede ser otra tras una reconexión).
        public string? HuellaHost { get; init; }

        // La conexión que llevó el canal (la pone SesionShell), con la dirección de su socket: ssh_info comprueba con ella el
        // solo lectura después del sondeo, aunque esa conexión ya haya caído.
        public ExtremoConectado? Extremo { get; init; }

        // El PATH con que se lanzó el programa del canal (SesionShell.PathLogin cuando se construyó el comando; null: el de sshd
        // sin login). ssh_info liga lo que comprobó a este: al abrirse el shell, los canales exec pasan al PATH del login.
        public string? PathLogin { get; init; }

        // El nonce de la línea de inicio de stdout (FiltroMarcaInicio.Nonce): SesionShell exige que sea el de la llamada.
        public string? NonceInicio { get; init; }

        // Lo que llegó por stdout desde la última línea de fin con ese nonce (ConstructorComandoExec.PrefijoMarcaFin), que ya no
        // está en Salida ni en el flujo de salida; vacío si no está. SesionShell exige que sea exactamente la línea de fin.
        public ReadOnlyMemory<byte> Fin { get; init; }

        // Los bytes de stdout entre la línea de inicio y la de fin cuando no están en Salida: los que la bajada copió al flujo de
        // salida (null: son los de Salida). SesionShell los compara con los que contó el programa (la línea de fin).
        public long? BytesFlujo { get; init; }

        // stderr llegó cortado por el perfil (terminaba en un trozo de una línea del programa, que SesionShell quitó de Errores): si
        // no queda ningún error, quien lea dice esa causa en lugar de un código sin explicación.
        public bool IsErroresCortados { get; init; }

        // stderr pudo llegar incompleto, y entonces acabar a mitad de un secreto de la sesión: no llegó la línea de fin de stderr
        // de native_ssh (SesionShell.ExigirProgramaArrancado), porque un perfil lo cortó o lo cerró, o porque el canal con flujo
        // tiró lo que pasaba de su tope (CanalExecSshNet.LeerAcotado), que se la lleva. Quien lo cita quita antes ese principio
        // de secreto (HerramientasSsh.DepurarErrores).
        public bool IsErroresIncompletos { get; init; }
    }

    public interface IConexionSsh : IDisposable
    {
        bool IsConectada { get; }

        // Dirección a la que está conectado el socket (su extremo remoto), null si el adaptador no la sabe. El modo solo
        // lectura (DestinosSoloLectura) la compara con sus entradas: así el DNS de ahora no decide por una sesión ya abierta.
        IPAddress? DireccionRemota { get; }

        // El servidor anunció al conectar que es OpenSSH for Windows (RespuestaWindows.IsVersionWindows): sus shells de login
        // pueden ser cmd o PowerShell (WS1).
        bool IsServidorWindows { get; }

        // El tipo y la huella SHA256 de la clave de host aceptada al conectar ('ssh-ed25519 SHA256:…', como ssh-keygen -l), para
        // ligar a ella lo que ssh_info guarda del servidor; null si el adaptador no la sabe.
        string? HuellaHost => null;

        // La versión que anunció el servidor y los algoritmos negociados (ssh_info); null si el adaptador no los sabe.
        string? DescripcionSsh => null;

        // CanalRechazadoException si el servidor rechaza la apertura con la conexión intacta. isSinPerfil (ssh_reset_shell con
        // sinPerfil=true, RC1): en lugar de pedir el shell del usuario (petición 'shell', que lee .profile y .bashrc), ejecuta
        // ComandoSinPerfil con una petición 'exec' sobre el mismo pseudoterminal.
        ICanalShell AbrirShell(bool isSinPerfil);

        // Como AbrirShell, con el token que atienden los reintentos de la apertura (AperturaCanal): el del cierre de la sesión, y
        // no el del comando que la pide, porque el comando siguiente puede recoger esta apertura. Sin él, los reintentos siguen
        // tras el cierre (unas décimas de segundo).
        ICanalShell AbrirShell(bool isSinPerfil, CancellationToken cancelacion) => AbrirShell(isSinPerfil);

        // Ejecuta 'comando' tal cual en un canal exec nuevo sobre la misma conexión TCP (lo interpreta el shell de login).
        // Cancelar el token cierra el canal y lanza OperationCanceledException. La tarea termina solo cuando el canal ya
        // está cerrado: si la apertura no atiende el token (la de SSH.NET es síncrona), cuando termine y se cierre.
        // 'alConfirmarseApertura' se invoca cuando el servidor ha confirmado la apertura del canal y aceptado el comando
        // (desde entonces el comando corre en el servidor y lo acota su plazo remoto); no se invoca si no llega a pasar.
        // CanalRechazadoException si el servidor rechaza la apertura con la conexión intacta.
        Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken);

        // Como EjecutarExecAsync, con los bytes conectados a flujos (vía de reserva de ssh_upload_file y ssh_download_file):
        // 'entrada', si no es null, se escribe entera en la entrada estándar del comando, que después se cierra (EOF); la
        // salida estándar va entera a 'salida' (null: se descarta), sin tope; de stderr se conservan como mucho
        // 'maxBytesErrores' (el resto se descarta). 'alAvanzar' recibe los bytes de 'entrada' enviados o los de stdout
        // recibidos hasta el momento. ResultadoCanalExec.Salida va vacía.
        Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken);

        // Abre un canal con el subsistema sftp sobre la misma conexión TCP (ssh_upload_file, ssh_download_file). Síncrono: espera
        // la confirmación del canal y la del subsistema. CanalRechazadoException si el servidor rechaza el canal con la
        // conexión intacta; SubsistemaRechazadoException si abre el canal pero no arranca sftp (servidor sin sftp-server).
        ICanalSftp AbrirSftp();

        // Como AbrirSftp, con el token que atienden los reintentos de la apertura (AperturaCanal): el de quien la pide, que ya no
        // recoge una apertura que se canceló. Sin él, los reintentos siguen tras la cancelación (unas décimas de segundo).
        ICanalSftp AbrirSftp(CancellationToken cancelacion) => AbrirSftp();
    }

    // Canal sftp abierto (IConexionSsh.AbrirSftp). Las rutas son las del servidor: una relativa parte del directorio con que
    // arranca el subsistema (el $HOME del usuario en OpenSSH). Los fallos del servidor se lanzan como ErrorSftpException.
    // Las operaciones son síncronas y no atienden ningún token: se cortan liberando el canal (Dispose), que hace fallar las
    // que están en curso. Dispose cierra el canal y espera a que el servidor confirme el cierre.
    public interface ICanalSftp : IDisposable
    {
        // Escribe todo 'origen' (desde su posición actual) en el archivo ya existente, a partir de 'desplazamiento', sin
        // crearlo, truncarlo ni anexar. Sin aviso de progreso: quien escribe lo mide en lo que lee de 'origen'.
        void Escribir(string ruta, long desplazamiento, Stream origen);

        // Lee 'longitud' bytes del archivo desde 'desplazamiento' y los escribe en 'destino'; devuelve los leídos (menos si el
        // archivo se acaba antes). 'alAvanzar' recibe los bytes leídos hasta el momento.
        long Leer(string ruta, long desplazamiento, long longitud, Stream destino, Action<long> alAvanzar);
    }

    public enum TipoErrorSftpEnum
    {
        NoExiste,
        SinPermiso,
        Otro
    }

    // Un fallo cuyo mensaje cita texto libre del servidor (el mensaje de estado de un error de sftp, la descripción con que el
    // servidor cierra la conexión): lo lleva aparte, tal como llegó, con lo que va delante y detrás de él en el mensaje (de
    // native_ssh o de la biblioteca). Un error no cita Message, sino el texto con HerramientasSsh.EscaparMensajeExcepcion, que lo
    // tapa, lo acota y lo escapa. Message (lo que escribe el log, ProveedorLogsTapado, con la excepción entera) lleva los tres
    // juntos con el texto ya tapado y acotado (MensajeTextoLibre), sin escapar: el log escapa la línea entera.
    public interface ITextoLibreServidor
    {
        // El texto del servidor tal como llegó; null si el fallo no cita ninguno (se cita su Message, como el de cualquier otra
        // excepción).
        string? TextoServidor { get; }

        string Delante { get; }

        string Detras { get; }
    }

    // El Message de un fallo con texto libre del servidor (ITextoLibreServidor): lo de delante, el texto y lo de detrás. El log
    // escribe las excepciones enteras, con las de dentro (ProveedorLogsTapado: exception.ToString()), y antes llevaba el texto
    // entero: un servidor podía meter miles de caracteres en cada línea del log. Se acota como en los errores (256 caracteres y
    // «…», HerramientasSsh.AcotarTextoLibre) después de tapar, para que el corte no deje el principio de un secreto: con los
    // secretos de las sesiones abiertas, que son los que tapa el log (SecretosVivos), y los del contexto del momento (la
    // llamada, o la cola del shell con la sesión de su petición). Lo de delante y lo de detrás también se tapan (sin acotar):
    // pueden llevar lo que dio el servidor, como la ruta de sftp que no existe que la biblioteca pone detrás del mensaje de
    // estado (antes iba sin tapar). Con una de esas sesiones ya cerrada (sus secretos liberados), cada parte sale entera como la
    // marca (FiltroTapado.TaparTexto): lo que se registra con el contexto de la cola después de ssh_disconnect no lleva el texto
    // en claro. Frente a quién no protege: lo que se compone fuera de todo contexto después de liberar los secretos de su sesión;
    // el log de la sesión no deja que eso pase (LoggerSesionTapado compone la línea con ella aún abierta).
    internal static class MensajeTextoLibre
    {
        internal static string Componer(string delante, string texto, string detras) =>
            SecretosVivos.ConLasAbiertas((delante, texto, detras), static (vivos, partes) => Componer(partes.delante, partes.texto, partes.detras, vivos));

        // Con los secretos de 'vivos' (las abiertas, sin que ninguna se libere a mitad: SecretosVivos.ConLasAbiertas) y los del
        // contexto.
        private static string Componer(string delante, string texto, string detras, SecretosSesion[] vivos)
        {
            SecretosSesion[] delContexto = ContextoTapado.Actual?.Sesiones() ?? [];
            SecretosSesion[] con = delContexto.Length == 0 ? vivos : [.. delContexto, .. vivos];
            return string.Concat(
                NativeSsh.Transporte.FiltroTapado.TaparTexto(delante, con, out _, isAntesDeTransformar: true),
                NativeSsh.Herramientas.HerramientasSsh.AcotarTextoLibre(NativeSsh.Transporte.FiltroTapado.TaparTexto(texto, con, out _, isAntesDeTransformar: true)),
                NativeSsh.Transporte.FiltroTapado.TaparTexto(detras, con, out _, isAntesDeTransformar: true));
        }
    }

    // Un fallo que devolvió el servidor sftp (o la caída del canal) en una operación de ICanalSftp. El texto libre del servidor que
    // cite (su mensaje de estado, la descripción con que cerró la conexión) va aparte, tal como llegó (ITextoLibreServidor).
    public sealed class ErrorSftpException : Exception, ITextoLibreServidor
    {
        // Sin texto libre del servidor: 'mensaje' se cita como el de cualquier otra excepción.
        public ErrorSftpException(TipoErrorSftpEnum tipo, string mensaje, Exception? interna = null) : base(mensaje, interna) => Tipo = tipo;

        // Con el texto libre del servidor tal como llegó y lo que va delante y detrás de él en el mensaje.
        public ErrorSftpException(TipoErrorSftpEnum tipo, string delante, string textoServidor, string detras) : base(delante + textoServidor + detras)
        {
            Tipo = tipo;
            Delante = delante;
            TextoServidor = textoServidor;
            Detras = detras;
        }

        public TipoErrorSftpEnum Tipo { get; }

        // Con texto del servidor, compuesto acotado (MensajeTextoLibre); sin él, el de la biblioteca o el de native_ssh.
        public override string Message => TextoServidor is { } texto ? MensajeTextoLibre.Componer(Delante, texto, Detras) : base.Message;

        public string? TextoServidor { get; }

        public string Delante { get; } = string.Empty;

        public string Detras { get; } = string.Empty;
    }

    // El servidor abrió el canal pero rechazó arrancar el subsistema sftp (sshd sin 'Subsystem sftp' o sin sftp-server).
    public sealed class SubsistemaRechazadoException(string mensaje, Exception interna) : Exception(mensaje, interna);

    // El servidor rechazó abrir un canal de sesión (el del shell o uno exec) con la conexión intacta: casi siempre porque
    // se alcanzó su MaxSessions. El adaptador no sabe qué ocupa esas sesiones; SesionShell la traduce a NativeSshException
    // diciendo lo que sí sabe (canales aparte en curso, shells abandonados, shells cuyo cierre sigue pendiente).
    public sealed class CanalRechazadoException : Exception
    {
        public CanalRechazadoException(string mensaje) : base(mensaje)
        {
        }

        public CanalRechazadoException(string mensaje, Exception interna) : base(mensaje, interna)
        {
        }
    }

    // El servidor rechazó la petición exec de un canal ya abierto (SSH_MSG_CHANNEL_FAILURE): no ejecutó el comando. Medido con
    // OpenSSH for Windows cuando el comando no cabe en la línea de órdenes de Windows; el canal puede seguir abierto, y antes
    // la operación esperaba su plazo entero (externo/SSH.NET: "Fail at once when the server rejects the exec request").
    public sealed class PeticionExecRechazadaException(string mensaje, Exception interna) : Exception(mensaje, interna);

    // Causa (InnerException) de la NativeSshException de un canal exec sin ninguna de las marcas de inicio de su programa
    // (SesionShell.ExigirProgramaArrancado): el shell de login terminó antes o cerró o redirigió las dos salidas. En el segundo
    // caso el programa pudo ejecutarse, así que quien tenga un efecto (un borrado, un temporal) no sabe si se hizo.
    public sealed class ProgramaSinMarcaInicioException() : Exception("El canal exec terminó sin ninguna marca de inicio de su programa.");

    // Causa (InnerException) de la NativeSshException de una escritura rechazada justo antes de abrir su canal porque la conexión
    // va a una dirección de solo lectura (SesionShell.ExigirConexionEscribibleAsync): no se envió nada. ssh_info la distingue
    // para repetir su sondeo sin el candado (su única escritura).
    // IsSinComprobar: no consta que lo sea; solo que no se pudo comprobar (RechazoSoloLectura).
    public sealed class ConexionSoloLecturaException(bool isSinComprobar) : Exception("La conexión va a un destino de solo lectura.")
    {
        public bool IsSinComprobar { get; } = isSinComprobar;
    }

    // Causa (InnerException) de la NativeSshException de una petición de una herramienta que se rechazó sin enviarla porque
    // está atada a la sesión en que empezó la llamada y el destino ya lleva a otra (Peticion.IsRechazadaOtraSesion): el
    // mensaje ya dice qué no se hizo y por qué; quien lo recibe solo añade lo que pasó con lo que la llamada dejó en su sesión.
    public sealed class OtraSesionException() : Exception("La sesión en que empezó la llamada se cerró o cambió.");

    // Causa (InnerException) de la NativeSshException de un canal exec que no se ejecutó porque el directorio de trabajo, del
    // que dependía, ya no existe o no se puede atravesar (SesionShell.EjecutarExecAsync con isDirectorioExigido): el mensaje
    // dice cuál y cómo salir; ssh_stat con varias rutas lo pone solo en las relativas.
    public sealed class DirectorioPerdidoException() : Exception("El directorio de trabajo ya no existe o no se puede atravesar.");

    // Causa (InnerException) de la NativeSshException de un canal exec cuya marca de inicio de stderr llegó por stdout
    // (SesionShell.ExigirProgramaArrancado): el perfil mezcla los errores con la salida. El programa se ejecutó, pero su
    // resultado no es separable, así que quien tenga un efecto no sabe si se hizo.
    public sealed class ErroresEnLaSalidaException() : Exception("La marca de inicio de stderr del programa del canal exec llegó por stdout.");

    // Causa (InnerException) de la NativeSshException de un canal exec cuyo stdout no termina exactamente en la línea de fin
    // del programa (SesionShell.ExigirFin): el perfil escribió después de la orden o la salida no llegó entera.
    public sealed class SalidaSinFinException() : Exception("La salida del programa del canal exec no termina en su línea de fin.");

    // Causa (InnerException) de la NativeSshException de un canal exec con la marca de inicio de stderr y sin la de stdout
    // (SesionShell.ExigirProgramaArrancado): el programa se ejecutó, pero el perfil cerró o redirigió su stdout, o cortó las dos
    // salidas (solo llegó el principio de sus marcas).
    public sealed class SalidaPerdidaException() : Exception("La salida estándar del programa del canal exec no llegó.");

    // El cierre de la sesión cortó un canal exec con su apertura ya pedida: la orden pudo llegar al servidor y ejecutarse, o no.
    // Quien tiene un efecto (el borrado de un temporal) no puede darlo por no hecho (HerramientasSsh.TemporalCortadoPorElCierre).
    public sealed class CanalCortadoPorElCierreException(Exception interna) : Exception("El cierre de la sesión cortó el canal exec con su apertura ya pedida.", interna);

    // Causa (InnerException) de la NativeSshException de un canal exec cuyos bytes entre las líneas de inicio y de fin no son los
    // que contó el programa (SesionShell.ExigirFin): otro proceso escribió en la salida mientras corría la orden, o el programa no
    // pudo contarlos.
    public sealed class SalidaAjenaException() : Exception("La salida del programa del canal exec no tiene los bytes que escribió el script.");

    // Un canal exec con entrada (IConexionSsh.EjecutarExecConFlujoAsync) terminó con código 0 sin leer toda su entrada. Lleva
    // lo que devolvió el canal: si su stderr no trae la marca del programa (ConstructorComandoExec), quien no la leyó fue el
    // shell de login, que salió antes de arrancarlo (SesionShell lo dice así).
    public sealed class EntradaSinLeerException(string mensaje, ResultadoCanalExec resultado, Exception interna) : IOException(mensaje, interna)
    {
        public ResultadoCanalExec Resultado { get; } = resultado;
    }

    public interface IFabricaConexion
    {
        Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken);

        // Como ConectarAsync, con los secretos de la sesión que conecta (una reconexión puede tenerlos) para taparlos en lo que
        // cite del servidor antes de escaparlo. Sin implementarla, la de arriba (que tapa los de la llamada).
        Task<IConexionSsh> ConectarAsync(DestinoSsh destino, NativeSsh.Buffers.SecretosSesion? secretos, CancellationToken cancellationToken) => ConectarAsync(destino, cancellationToken);
    }

    // Resolución de un destino con la configuración de ssh (alias, HostName, User, Port, IdentityFile). Lo explícito del
    // destino (usuario@, :puerto) manda sobre la configuración. Lanza NativeSshException si no se puede resolver.
    public interface IResolutorDestino
    {
        DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito);

        // El HostName al que lleva una entrada de NATIVE_SSH_SOLO_LECTURA (DestinosSoloLectura.UsarConfiguracionSsh), con su
        // usuario y su puerto si los lleva; null si la configuración no la cambia o no se usa configuración. Lanza
        // NativeSshException si no se pudo leer.
        string? HostNameDeEntrada(string? usuario, string servidor, int? puerto);
    }
}
