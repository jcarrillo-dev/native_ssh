using Renci.SshNet;
using NativeSsh.Comun;
using NativeSsh.Sesion;

namespace NativeSsh.Ssh
{
    // Cuando cae el TCP, SSH.NET (externo/SSH.NET, rama native-ssh-sec, "Close the ShellStream when the session is lost")
    // libera el ShellStream al avisar del error de la sesión: Read devuelve 0 y la sesión da el comando por terminado
    // (shell perdido) al momento. La conexión ya se ha dado por perdida antes (ConexionSshNet atiende el mismo aviso y se
    // suscribió antes que el ShellStream), así que quien ve el canal cerrado ve también la conexión perdida.
    //
    // Como las demás fronteras del adaptador, no deja salir una excepción de la biblioteca que cite texto libre del servidor
    // (TextoServidorSshNet): una escritura que espera la ventana del servidor, o el fin de una renegociación de claves, relanza la
    // excepción de la sesión (Session.WaitOnHandle), que con un SSH_MSG_DISCONNECT lleva su descripción escapada y cortada, y la
    // sesión la registra en el log (SesionShell, EscrituraFallida). La lectura y el cierre no esperan así (Read da 0 al cerrarse;
    // Dispose cierra el canal con TrySendMessage y TryWait, que no relanzan), pero pasan por lo mismo: la frontera no depende de
    // cómo espere la biblioteca por dentro.
    public sealed class CanalShellSshNet(ShellStream flujo) : ICanalShell
    {
        // ShellStream.Read bloquea hasta que hay datos y devuelve 0 cuando el canal se cierra.
        public int Leer(Span<byte> destino)
        {
            try
            {
                return flujo.Read(destino);
            }
            catch (Exception ex) when (TextoServidorSshNet.Traducida(ex) is { } traducida)
            {
                DepuracionInterna.Escribir($"lectura del shell fallida con texto del servidor: {ex.GetType().Name}: {ex.Message}");
                throw traducida;
            }
        }

        // ShellStream acumula las escrituras: sin Flush no sale nada.
        public void Escribir(ReadOnlySpan<byte> datos)
        {
            try
            {
                flujo.Write(datos);
                flujo.Flush();
            }
            catch (Exception ex) when (TextoServidorSshNet.Traducida(ex) is { } traducida)
            {
                DepuracionInterna.Escribir($"escritura en el shell fallida con texto del servidor: {ex.GetType().Name}: {ex.Message}");
                throw traducida;
            }
        }

        // ShellStream.Dispose deja legible lo recibido y sin leer; quien cierra este canal ya no va a leer más (el shell se
        // reinicia, la sesión se cierra o la lectura terminó), así que se cierra borrándolo: lo que el terminal mandó y nadie
        // leyó (la salida de un comando cortado a mitad) no se queda en el búfer de SSH.NET hasta que esa memoria se reutilice.
        public void Dispose()
        {
            try
            {
                flujo.DisposeAndClear();
            }
            catch (Exception ex) when (TextoServidorSshNet.Traducida(ex) is { } traducida)
            {
                DepuracionInterna.Escribir($"cierre del canal del shell fallido con texto del servidor: {ex.GetType().Name}: {ex.Message}");
                throw traducida;
            }
        }
    }
}
