using System.Globalization;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using NativeSsh.Sesion;

namespace NativeSsh.Ssh
{
    // El texto libre que manda el servidor y que SSH.NET cita en el mensaje de sus excepciones: el mensaje de estado de un error
    // de sftp y la descripción con que cierra la conexión (SSH_MSG_DISCONNECT). La biblioteca lo cita escapado (\xNN, \uNNNN, \\)
    // y cortado a 256 caracteres con «...» (externo/SSH.NET, ServerText), y eso ocurre antes de que native_ssh pueda tapar los
    // secretos de ssh_input: escapado, un secreto ya no es ninguna de sus formas, y cortado deja su principio. La excepción lo
    // lleva también tal como llegó (SftpException.ServerErrorMessage, SshConnectionException.DisconnectDescription): el
    // adaptador no deja salir la de la biblioteca, ni dentro de otra (el log escribe las excepciones enteras, con las de dentro),
    // sino una con el mensaje compuesto desde ese texto y el texto aparte (ITextoLibreServidor). Quien lo cita lo tapa, lo acota y
    // lo escapa (HerramientasSsh.EscaparMensajeExcepcion). Frente a quién no protege: un servidor que transforma él mismo el
    // secreto antes de citarlo (el límite escrito de los secretos de ssh_input).
    internal static class TextoServidorSshNet
    {
        // Lo que va delante y detrás de la descripción en el mensaje de la biblioteca (Session.OnDisconnectReceived).
        internal const string DelanteDesconexion = "The connection was closed by the server: ";

        internal static string DetrasDesconexion(DisconnectReason motivo) => string.Create(CultureInfo.InvariantCulture, $" ({motivo}).");

        // La que sale del adaptador en lugar de 'ex' si cita texto libre del servidor; null si no (sale la misma, con su pila).
        internal static Exception? Traducida(Exception ex) => ex switch
        {
            SshConnectionException { DisconnectDescription: { } descripcion } conexion => new ConexionCerradaPorElServidorException(descripcion, conexion.DisconnectReason),
            SftpPathNotFoundException { ServerErrorMessage.Length: > 0 } => ErrorSftp(ex, TipoErrorSftpEnum.NoExiste),
            SftpPermissionDeniedException { ServerErrorMessage.Length: > 0 } => ErrorSftp(ex, TipoErrorSftpEnum.SinPermiso),
            SftpException { ServerErrorMessage.Length: > 0 } => ErrorSftp(ex, TipoErrorSftpEnum.Otro),
            SftpPathNotFoundException { Path: not null } => ErrorSftp(ex, TipoErrorSftpEnum.NoExiste),
            _ => null
        };

        // El fallo de una operación sftp (o de su canal) como ErrorSftpException. Con el texto del servidor aparte si lo cita: el
        // mensaje de estado, con la ruta detrás como la pone la biblioteca (SftpSession.GetSftpException), o la descripción con
        // que cerró la conexión. La ruta que no existe sin mensaje de estado (un servidor de la versión 2 del protocolo, o uno que
        // no lo manda): la biblioteca la pone en su propio mensaje, que va entero detrás, para taparlo como lo de detrás de los
        // demás, y sin ella dentro (antes iba como el de cualquier otra, sin tapar, y con ella dentro, en claro también en el log).
        // Si no cita nada del servidor, con el mensaje de la biblioteca, que no lleva nada suyo, y ella dentro.
        internal static ErrorSftpException ErrorSftp(Exception ex, TipoErrorSftpEnum tipo) => ex switch
        {
            SftpException { ServerErrorMessage: { Length: > 0 } texto } sftp => new ErrorSftpException(tipo, string.Empty, texto, sftp is SftpPathNotFoundException { Path: { } ruta } ? $"{(texto[^1] == '.' ? " " : ". ")}Path: '{ruta}'." : string.Empty),
            SshConnectionException { DisconnectDescription: { } descripcion } conexion => new ErrorSftpException(tipo, DelanteDesconexion, descripcion, DetrasDesconexion(conexion.DisconnectReason)),
            SftpPathNotFoundException { Path: not null } => new ErrorSftpException(tipo, string.Empty, string.Empty, ex.Message),
            _ => new ErrorSftpException(tipo, ex.Message, ex)
        };
    }

    // La conexión que el servidor cerró con un SSH_MSG_DISCONNECT, como la SshConnectionException de la biblioteca (lo sigue
    // siendo: ConexionSshNet.IsCaidaDeConexion), con la descripción tal como llegó y aparte (ITextoLibreServidor) en lugar de
    // escapada y cortada en el mensaje. Su Message, con la descripción tapada y acotada (MensajeTextoLibre): es lo que escribe el
    // log.
    internal sealed class ConexionCerradaPorElServidorException(string descripcion, DisconnectReason motivo)
        : SshConnectionException(TextoServidorSshNet.DelanteDesconexion + descripcion + TextoServidorSshNet.DetrasDesconexion(motivo), motivo), ITextoLibreServidor
    {
        public override string Message => MensajeTextoLibre.Componer(Delante, descripcion, Detras);

        public string? TextoServidor => descripcion;

        public string Delante => TextoServidorSshNet.DelanteDesconexion;

        public string Detras => TextoServidorSshNet.DetrasDesconexion(DisconnectReason);
    }
}
