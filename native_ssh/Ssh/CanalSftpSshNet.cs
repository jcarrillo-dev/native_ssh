using Renci.SshNet;
using Renci.SshNet.Common;
using NativeSsh.Comun;
using NativeSsh.Sesion;

namespace NativeSsh.Ssh
{
    // Canal sftp sobre la conexión de la sesión (externo/SSH.NET, "Open an SFTP channel on the session of a connected
    // client"): SftpClient.OpenOnSessionOf abre un canal más en la misma conexión TCP, sin autenticarse otra vez; liberarlo
    // cierra solo ese canal. SSH.NET pasa cada ruta por el realpath del servidor antes de usarla: una ruta relativa parte del
    // $HOME con que arranca sftp-server.
    // Las operaciones de SSH.NET son síncronas y su plazo es infinito (OperationTimeout por defecto): se cortan liberando el
    // canal, lo que hace fallar la que esté en curso con "Channel was closed" (SubsystemSession espera también ese aviso).
    // - Escribir: SftpClient.WriteFile (externo/SSH.NET), que envía las peticiones de escritura sin esperar cada respuesta,
    //   como UploadFile, pero en un desplazamiento y sin crear ni truncar (SftpFileStream espera la respuesta de cada
    //   escritura: una por ida y vuelta).
    // - Leer: SftpClient.ReadFile (externo/SSH.NET), su espejo para leer: pide desde el principio las lecturas del tramo,
    //   varias en vuelo, y ninguna más allá de su final, así que no lee por delante ni tira nada y el cierre no espera detrás
    //   de lecturas de más (SftpFileStream con Seek rehacía su lector sin saber dónde paraba quien lee y pedía hasta 100
    //   lecturas de 32 KiB más allá del tramo). Escribe en el destino desde los búferes de las respuestas, fijados y que
    //   vuelven a cero al pool: ya no hace falta un bloque propio por el que copiar.
    internal sealed class CanalSftpSshNet : ICanalSftp
    {
        private readonly SftpClient _cliente;

        private CanalSftpSshNet(SftpClient cliente) => _cliente = cliente;

        // cancelacion: la que atienden los reintentos de la apertura (AperturaCanal): cancelada, sale la cancelación.
        public static CanalSftpSshNet Abrir(SshClient conexion, Func<bool> isConectada, CancellationToken cancelacion = default)
        {
            DepuracionInterna.Escribir("apertura del canal sftp");
            try
            {
                // Una apertura rechazada se reintenta unas pocas veces (AperturaCanal).
                return new CanalSftpSshNet(AperturaCanal.Abrir(() => SftpClient.OpenOnSessionOf(conexion), cancelacion));
            }
            catch (SshSubsystemRequestRejectedException ex)
            {
                DepuracionInterna.Escribir($"el servidor rechazó el subsistema sftp: {ex.GetType().Name}: {ex.Message}");
                throw new SubsistemaRechazadoException("El servidor no arrancó el subsistema sftp.", ex);
            }
            catch (SshChannelOpenRejectedException ex) when (isConectada())
            {
                DepuracionInterna.Escribir($"el servidor rechazó abrir el canal sftp (con la conexión viva): {ex.GetType().Name}: {ex.Message}");
                throw new CanalRechazadoException("El servidor rechazó abrir el canal sftp.", ex);
            }
            catch (Exception ex) when (TextoServidorSshNet.Traducida(ex) is { } traducida)
            {
                // Un estado de error del servidor al arrancar sftp (la versión, el directorio de trabajo) o la desconexión que
                // mandó: con su texto tal como llegó (TextoServidorSshNet).
                DepuracionInterna.Escribir($"apertura del canal sftp fallida con texto del servidor: {ex.GetType().Name}: {ex.Message}");
                throw traducida;
            }
        }

        // Sin delegado de progreso: con uno, SftpClient.WriteFile manda cada aviso al grupo de hilos (ThreadPoolProgress), uno
        // por paquete escrito, y el único que llamaba (SubirTrozoSftp) pasaba uno vacío.
        public void Escribir(string ruta, long desplazamiento, Stream origen)
        {
            DepuracionInterna.Escribir($"ruta={ruta} desplazamiento={desplazamiento}");
            Traducir(() => _cliente.WriteFile(origen, ruta, desplazamiento));
        }

        public long Leer(string ruta, long desplazamiento, long longitud, Stream destino, Action<long> alAvanzar)
        {
            DepuracionInterna.Escribir($"ruta={ruta} desplazamiento={desplazamiento} longitud={longitud}");
            long leidos = 0;
            Traducir(() => leidos = _cliente.ReadFile(ruta, desplazamiento, longitud, destino, bytes => alAvanzar((long)bytes)));
            return leidos;
        }

        public void Dispose() => _cliente.Dispose();

        // El fallo de una operación, como ErrorSftpException con el texto del servidor tal como llegó (TextoServidorSshNet.ErrorSftp).
        private static void Traducir(Action operacion)
        {
            try
            {
                operacion();
            }
            catch (SftpPathNotFoundException ex)
            {
                DepuracionInterna.Escribir($"sftp: no existe: {ex.GetType().Name}: {ex.Message}");
                throw TextoServidorSshNet.ErrorSftp(ex, TipoErrorSftpEnum.NoExiste);
            }
            catch (SftpPermissionDeniedException ex)
            {
                DepuracionInterna.Escribir($"sftp: sin permiso: {ex.GetType().Name}: {ex.Message}");
                throw TextoServidorSshNet.ErrorSftp(ex, TipoErrorSftpEnum.SinPermiso);
            }
            catch (Exception ex) when (ex is SshException or ObjectDisposedException or InvalidOperationException)
            {
                DepuracionInterna.Escribir($"sftp: otro fallo (canal cerrado, conexión caída o error del servidor): {ex.GetType().Name}: {ex.Message}");
                throw TextoServidorSshNet.ErrorSftp(ex, TipoErrorSftpEnum.Otro);
            }
        }
    }
}
