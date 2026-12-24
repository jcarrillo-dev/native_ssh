using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Integracion.Infraestructura;
using Renci.SshNet;

namespace NativeSsh.Test.Ssh
{
    // La descripción de un SSH_MSG_DISCONNECT que llega mientras el adaptador espera la apertura de un canal (el del shell o uno
    // exec, con flujo o sin él) o una escritura en el canal del shell: la espera de la biblioteca relanza la excepción de la
    // sesión (Session.WaitOnHandle), y el adaptador la cambia por la suya, con la descripción tal como llegó y sin la de la
    // biblioteca dentro (TextoServidorSshNet). Un exec ya en marcha no la ve: la biblioteca le da su propia excepción, sin la
    // descripción (SshCommand.Session_Disconnected).
    // Se fuerza sin esperas: la sesión de una conexión real con el sshd confinado recibe, por reflexión, la excepción y la señal
    // que deja OnDisconnectReceived, sin cerrar el socket, que es lo que encuentra una apertura que ya esperaba cuando llegó la
    // despedida. La excepción es la de verdad: la de Connect contra un servidor que se despide.
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class DesconexionEnLasFronterasDelAdaptadorTests : IDisposable
    {
        private const string Descripcion = "Fallo del servidor: Hñ7qZ€3vB9xKw fin";

        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly OpcionesNativeSsh _opciones;
        private readonly FabricaConexionSsh _fabrica;

        public DesconexionEnLasFronterasDelAdaptadorTests()
        {
            _opciones = _sshd.Sshd.Opciones();
            _fabrica = _sshd.Sshd.Fabrica(_opciones);
        }

        public void Dispose()
        {
            _fabrica.Dispose();
            _sshd.Dispose();
        }

        [Fact]
        public async Task AbrirShell_ConLaDespedidaEsperandoLaApertura_SaleConLaDescripcionTalComoLlego()
        {
            // Arrange
            IConexionSsh conexion = await ConDespedidaAsync();

            // Act
            Exception? error = Record.Exception(() => conexion.AbrirShell(isSinPerfil: false).Dispose());

            // Assert
            ExigirDescripcionTalComoLlego(error);
            Liberar(conexion);
        }

        [Fact]
        public async Task CanalExec_ConLaDespedidaEsperandoLaApertura_SaleConLaDescripcionTalComoLlego()
        {
            // Arrange
            IConexionSsh conexion = await ConDespedidaAsync();

            // Act
            Exception? error = await Record.ExceptionAsync(() => conexion.EjecutarExecAsync("true", 1024, static () => { }, CancellationToken.None));

            // Assert
            ExigirDescripcionTalComoLlego(error);
            Liberar(conexion);
        }

        [Fact]
        public async Task CanalExecConFlujo_ConLaDespedidaEsperandoLaApertura_SaleConLaDescripcionTalComoLlego()
        {
            // Arrange
            IConexionSsh conexion = await ConDespedidaAsync();

            // Act
            Exception? error = await Record.ExceptionAsync(() => conexion.EjecutarExecConFlujoAsync("true", null, null, 1024, static _ => { }, static () => { }, CancellationToken.None));

            // Assert
            ExigirDescripcionTalComoLlego(error);
            Liberar(conexion);
        }

        // El canal sftp no llega a esperar (medido): la biblioteca mira antes si la conexión sigue (SftpClient.OpenOnSessionOf), y
        // con la despedida en la sesión ya no lo está: sale su «Client not connected.», sin texto del servidor. La guarda de esa
        // frontera (CanalSftpSshNet.Abrir) la fija el arranque de sftp por el binario (TextoServidorSftpBinarioTests.ArranqueDelSftp…).
        [Fact]
        public async Task AbrirSftp_ConLaDespedidaYaEnLaSesion_SaleLaCaidaSinTextoDelServidor()
        {
            // Arrange
            IConexionSsh conexion = await ConDespedidaAsync();

            // Act
            Exception? error = Record.Exception(() => conexion.AbrirSftp().Dispose());

            // Assert
            using (new AssertionScope())
            {
                _ = error.Should().BeOfType<Renci.SshNet.Common.SshConnectionException>();
                _ = error?.Message.Should().Be("Client not connected.");
                _ = error?.ToString().Should().NotContain("Fallo del servidor");
            }

            Liberar(conexion);
        }

        // La escritura en el canal del shell ya abierto que espera la ventana del servidor (agotada) cuando llega la despedida: la
        // espera de la biblioteca relanza la excepción de la sesión (Channel.SendData, Session.WaitOnHandle), y el canal del shell
        // la cambia por la suya como las demás fronteras. Antes salía la de la biblioteca, con la descripción escapada y cortada, y
        // la sesión la registraba entera en el log (SesionShell, EscrituraFallida).
        [Fact]
        public async Task CanalShell_EscrituraEsperandoLaVentanaConLaDespedida_SaleConLaDescripcionTalComoLlego()
        {
            // Arrange: el shell se abre con la sesión intacta; después, la ventana del servidor a cero y la despedida.
            IConexionSsh conexion = await _fabrica.ConectarAsync(_sshd.Sshd.Destino, CancellationToken.None);
            ICanalShell canal = conexion.AbrirShell(isSinPerfil: false);
            AgotarVentana(canal);
            await DespedirAsync(conexion);

            // Act
            Exception? error = Record.Exception(() => canal.Escribir("true\n"u8));

            // Assert
            ExigirDescripcionTalComoLlego(error);
            Liberar(canal);
            Liberar(conexion);
        }

        // Lo que sale del adaptador: la excepción propia, con la descripción tal como llegó, y nada escapado por la biblioteca ni
        // en ella ni dentro (el log la escribe entera).
        private static void ExigirDescripcionTalComoLlego(Exception? error)
        {
            using (new AssertionScope())
            {
                _ = error.Should().NotBeNull();
                _ = error.Should().BeAssignableTo<ITextoLibreServidor>();
                _ = (error as ITextoLibreServidor)?.TextoServidor.Should().Be(Descripcion);
                _ = error?.ToString().Should().NotContain("\\xf1").And.NotContain("\\u20ac");
            }
        }

        // Una conexión real con el sshd confinado cuya sesión ya tiene la despedida (su excepción y su señal), con el socket abierto.
        private async Task<IConexionSsh> ConDespedidaAsync()
        {
            IConexionSsh conexion = await _fabrica.ConectarAsync(_sshd.Sshd.Destino, CancellationToken.None);
            await DespedirAsync(conexion);
            return conexion;
        }

        // La sesión de 'conexion' recibe la despedida: la excepción y la señal que deja OnDisconnectReceived, sin cerrar el socket.
        private static async Task DespedirAsync(IConexionSsh conexion)
        {
            Exception despedida = await DesconexionTextoServidorTests.DeLaBibliotecaAsync(Encoding.UTF8.GetBytes(Descripcion));
            SshClient cliente = (SshClient)typeof(ConexionSshNet).GetField("_cliente", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(conexion)!;
            object sesion = typeof(BaseClient).GetProperty("Session", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cliente)!;
            Type tipo = sesion.GetType();
            tipo.GetField("_exception", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(sesion, despedida);
            _ = ((EventWaitHandle)tipo.GetField("_exceptionWaitHandle", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sesion)!).Set();
        }

        // La ventana que el servidor dio al canal del shell, a cero: la siguiente escritura espera a que la amplíe (Channel, el
        // RemoteWindowSize de su canal, que el adaptador guarda en su ShellStream).
        private static void AgotarVentana(ICanalShell canal)
        {
            object flujo = Array.Find(typeof(CanalShellSshNet).GetFields(BindingFlags.NonPublic | BindingFlags.Instance), static f => f.FieldType == typeof(ShellStream))!.GetValue(canal)!;
            object canalSsh = typeof(ShellStream).GetField("_channel", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(flujo)!;
            Type? tipo = canalSsh.GetType();
            PropertyInfo? ventana = null;
            for (; ventana is null && tipo is not null; tipo = tipo.BaseType)
                ventana = tipo.GetProperty("RemoteWindowSize", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            _ = ventana!.GetSetMethod(nonPublic: true)!.Invoke(canalSsh, [0u]);
        }

        // El canal ya no sirve (su sesión tiene la despedida): se libera, y lo que falle al cerrarlo no es de esta prueba.
        private static void Liberar(ICanalShell canal)
        {
            try
            {
                canal.Dispose();
            }
            catch (Exception ex)
            {
                // Flujo normal: la sesión ya tenía una excepción guardada.
                NativeSsh.Comun.DepuracionInterna.Escribir($"cierre del canal del shell con la despedida: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // La conexión ya no sirve (su sesión tiene la despedida): se libera, y lo que falle al cerrarla no es de esta prueba.
        private static void Liberar(IConexionSsh conexion)
        {
            try
            {
                conexion.Dispose();
            }
            catch (Exception ex)
            {
                // Flujo normal: la sesión ya tenía una excepción guardada.
                NativeSsh.Comun.DepuracionInterna.Escribir($"cierre de la conexión con la despedida: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
