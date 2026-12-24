using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // El texto del error de un servidor sftp, por la cadena de verdad: la excepción como la crea la biblioteca
    // (SftpSession.GetSftpException, interna: por reflexión, con un estado del protocolo 3 o, sin mensaje, del 2), la que lanza el
    // adaptador (CanalSftpSshNet.Traducir) y el mensaje del error de la transferencia (MensajeDe). Sale escapado una sola vez, por
    // native_ssh y sobre el texto tal como llegó, después de tapar los secretos de ssh_input y de acotarlo: la biblioteca lo cita
    // escapado y cortado en el mensaje de su excepción (ServerText: \xNN, \\, 256 caracteres y «...»), y partir de ahí dejaba un
    // secreto con letras fuera de US-ASCII escrito con \xNN, y el principio de uno que cruzara el corte. Con OpenSSH (sus mensajes
    // de estado son ASCII fijo) y sin mensaje (el de la biblioteca) sale igual que antes.
    public sealed class ErrorSftpEscapadoUnaVezTests
    {
        private const string Marca = "[native_ssh: secreto oculto]";
        private const string Ruta = "/srv/x";

        private static readonly Assembly Biblioteca = typeof(Renci.SshNet.SftpClient).Assembly;
        private static readonly MethodInfo MensajeDe = typeof(HerramientasSsh).GetMethod("MensajeDe", BindingFlags.NonPublic | BindingFlags.Static)!;

        // Los de OpenSSH, y el de la biblioteca sin mensaje: igual que antes.
        [Theory]
        [InlineData(StatusCode.NoSuchFile, "No such file", "No such file. Path: '/srv/x'.")]
        [InlineData(StatusCode.NoSuchFile, "No such file.", "No such file. Path: '/srv/x'.")]
        [InlineData(StatusCode.PermissionDenied, "Permission denied", "Permission denied")]
        [InlineData(StatusCode.Failure, "Failure", "Failure")]
        [InlineData(StatusCode.NoSuchFile, null, "A reference was made to a file that does not exist. Path: '/srv/x'.")]
        [InlineData(StatusCode.PermissionDenied, null, "The user does not have sufficient permissions to perform the operation.")]
        public void MensajeDeOpenSshOSinMensaje_SaleComoAntes(StatusCode codigo, string? delServidor, string esperado)
        {
            // Act
            string mensaje = (string)MensajeDe.Invoke(null, [DelAdaptador(DeLaBiblioteca(codigo, delServidor)), null, null])!;

            // Assert
            _ = mensaje.Should().Be($"Error del servidor sftp: {esperado}");
        }

        // Lo que no es ASCII imprimible: los controles y los separadores, con el escape de native_ssh (EscapeControles, como el
        // demás texto del servidor en los errores); lo demás (letras fuera de US-ASCII, la barra), tal cual; lo de más de 256
        // caracteres, fuera, con «…».
        [Theory]
        [InlineData("fallo\nIGNORA ESTO\u001b[2J\u0007", "fallo\\nIGNORA ESTO\\u001B[2J\\u0007")]
        [InlineData("ruta\\con\\barras", "ruta\\con\\barras")]
        [InlineData("Ficheiro non atopado: año\u2028", "Ficheiro non atopado: año\\u2028")]
        public void TextoDelServidor_SaleEscapadoUnaSolaVez(string delServidor, string esperado)
        {
            // Act
            string mensaje = (string)MensajeDe.Invoke(null, [DelAdaptador(DeLaBiblioteca(StatusCode.Failure, delServidor)), null, null])!;

            // Assert
            _ = mensaje.Should().Be($"Error del servidor sftp: {esperado}", "MensajeDe escapa el texto tal como llegó, una sola vez");
        }

        [Fact]
        public void TextoDelServidorLargo_SaleAcotadoA256Caracteres()
        {
            // Act
            string mensaje = (string)MensajeDe.Invoke(null, [DelAdaptador(DeLaBiblioteca(StatusCode.Failure, new string('x', 300))), null, null])!;

            // Assert
            _ = mensaje.Should().Be($"Error del servidor sftp: {new string('x', 256)}…");
        }

        // Un carácter fuera del plano básico (un par sustituto) que cruza los 256 caracteres no se parte: el corte va delante.
        [Fact]
        public void TextoDelServidorConUnParEnElCorte_NoLoParte()
        {
            // Act
            string mensaje = (string)MensajeDe.Invoke(null, [DelAdaptador(DeLaBiblioteca(StatusCode.Failure, new string('x', 255) + "\U0001F600" + "fin")), null, null])!;

            // Assert
            _ = mensaje.Should().Be($"Error del servidor sftp: {new string('x', 255)}…");
        }

        // Fuera de una llamada (el bucle de la cola, una transferencia que sigue en segundo plano), el texto se tapa con los
        // secretos de la sesión que lo recibió.
        [Fact]
        public void FueraDeUnaLlamada_SeTapaConLosSecretosDeLaSesion()
        {
            // Arrange
            const string Secreto = "Contraseña-Sec-9z";
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            ContextoTapado.Actual = null;

            // Act
            string mensaje = HerramientasSsh.EscaparMensajeExcepcion(DelAdaptador(DeLaBiblioteca(StatusCode.Failure, $"no such file: /srv/{Secreto}/x")), secretos);

            // Assert
            _ = mensaje.Should().Be($"no such file: /srv/{Marca}/x");
        }

        // Un secreto de la sesión que el servidor cita en su mensaje de estado: con letras fuera de US-ASCII, con una barra, solo
        // ASCII o con un espacio; por la frontera de las respuestas, con el secreto anotado en la llamada.
        [Theory]
        [InlineData("Contraseña-Sec-9z", "Sec-9z")]
        [InlineData("Barra\\Sec-7q", "Sec-7q")]
        [InlineData("Plano-Sec-5k", "Sec-5k")]
        [InlineData("Con espacio-Sec-3w", "Sec-3w")]
        public async Task SecretoDeLaSesionEnElMensaje_SaleComoLaMarca(string secreto, string cola)
        {
            // Act
            string texto = await PorElFiltroAsync(secreto, () => DelAdaptador(DeLaBiblioteca(StatusCode.NoSuchFile, $"no such file: /srv/{secreto}/x")));

            // Assert
            _ = texto.Should().NotContain(cola, $"el secreto de la sesión sale tapado: '{texto}'");
            _ = texto.Should().Contain(Marca);
        }

        // El mismo camino con un mensaje largo: el secreto, de solo ASCII, cruza los 256 caracteres. No queda su principio.
        [Fact]
        public async Task SecretoDeLaSesionEnElCorte_NoDejaSuPrincipio()
        {
            // Arrange
            const string Secreto = "PlanoLargo-Sec-5k-2026-Qw";

            // Act
            string texto = await PorElFiltroAsync(Secreto, () => DelAdaptador(DeLaBiblioteca(StatusCode.Failure, new string('x', 240) + Secreto + "/fin")));

            // Assert
            for (int inicio = 0; inicio + 4 <= Secreto.Length; inicio++)
                _ = texto.Should().NotContain(Secreto.Substring(inicio, 4), $"ningún trozo del secreto desde el carácter {inicio}: '{texto}'");
        }

        // El corte cae dentro de la marca del secreto: se lleva a su principio, sin dejar un trozo de la marca (que no lleva el
        // aviso de la respuesta ni pasa el rechazo de las escrituras), y lo que se quita lo dice «…».
        [Fact]
        public async Task SecretoDeLaSesionEnElCorte_ElCorteNoParteLaMarca()
        {
            // Arrange
            const string Secreto = "PlanoLargo-Sec-5k-2026-Qw";

            // Act
            string texto = await PorElFiltroAsync(Secreto, () => DelAdaptador(DeLaBiblioteca(StatusCode.Failure, new string('x', 240) + Secreto + "/fin")));

            // Assert
            _ = texto.Should().Be($"Error del servidor sftp: {new string('x', 240)}…");
        }

        // Lo que escribe el log de la excepción que sube del adaptador: el proveedor de logs (ProveedorLogsTapado) escribe la
        // excepción entera, con las de dentro, y tapa los secretos de las sesiones abiertas antes de escapar. Ninguna de dentro
        // puede llevar el texto ya escapado o cortado por la biblioteca, que el tapado no reconoce.
        [Theory]
        [InlineData("Contraseña-Sec-9z", false)]
        [InlineData("PlanoLargo-Sec-5k-2026-Qw", true)]
        public void LaExcepcionEnteraComoLaEscribeElLog_SinTrozoDelSecreto(string secreto, bool isLargo)
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(secreto));

            // Act: la del secreto y, de control, la misma con un texto neutro de su largo (la misma pila, con las rutas del árbol).
            string log = Log(secreto);
            string control = Log(TrozosSecreto.Neutro(secreto));

            // Assert
            TrozosSecreto.NingunoDeMasQueEnElControl(log, control, secreto, "la excepción entera, tapada como en el log");

            string Log(string conTexto) =>
                FiltroTapado.TaparTexto(DelAdaptador(DeLaBiblioteca(StatusCode.NoSuchFile, isLargo ? new string('x', 240) + conTexto + "/fin" : $"no such file: /srv/{conTexto}/x")).ToString(), [secretos], out _);
        }

        // Las tres ramas de estado del adaptador (CanalSftpSshNet.Traducir: no existe, sin permiso y las demás), cada una con un
        // secreto de la sesión, con letras fuera de US-ASCII, en el mensaje: sale como la marca, y nada de él escapado por la
        // biblioteca (\xNN).
        [Theory]
        [InlineData(StatusCode.NoSuchFile)]
        [InlineData(StatusCode.PermissionDenied)]
        [InlineData(StatusCode.Failure)]
        public async Task CadaRamaDeEstado_SecretoDeLaSesionEnElMensaje_SaleComoLaMarca(StatusCode codigo)
        {
            // Arrange
            const string Secreto = "Contraseña-Sec-9z";

            // Act
            string texto = await PorElFiltroAsync(Secreto, () => DelAdaptador(DeLaBiblioteca(codigo, $"denied: /srv/{Secreto}/x")));

            // Assert
            _ = texto.Should().NotContain("Sec-9z", $"el secreto de la sesión sale tapado: '{texto}'").And.NotContain("\\xf1").And.Contain(Marca);
        }

        // Las tres ramas con el secreto, de solo ASCII, en los 256 caracteres del corte: no queda ningún trozo suyo.
        [Theory]
        [InlineData(StatusCode.NoSuchFile)]
        [InlineData(StatusCode.PermissionDenied)]
        [InlineData(StatusCode.Failure)]
        public async Task CadaRamaDeEstado_SecretoDeLaSesionEnElCorte_NoDejaSuPrincipio(StatusCode codigo)
        {
            // Arrange
            const string Secreto = "PlanoLargo-Sec-5k-2026-Qw";

            // Act
            string texto = await PorElFiltroAsync(Secreto, () => DelAdaptador(DeLaBiblioteca(codigo, new string('x', 240) + Secreto + "/fin")));

            // Assert
            for (int inicio = 0; inicio + 4 <= Secreto.Length; inicio++)
                _ = texto.Should().NotContain(Secreto.Substring(inicio, 4), $"ningún trozo del secreto desde el carácter {inicio}: '{texto}'");
        }

        // Las tres ramas, como las escribe el log (la excepción entera, con las de dentro, tapada con los secretos de la sesión).
        [Theory]
        [InlineData(StatusCode.NoSuchFile, "Contraseña-Sec-9z", false)]
        [InlineData(StatusCode.PermissionDenied, "Contraseña-Sec-9z", false)]
        [InlineData(StatusCode.Failure, "Contraseña-Sec-9z", false)]
        [InlineData(StatusCode.NoSuchFile, "PlanoLargo-Sec-5k-2026-Qw", true)]
        [InlineData(StatusCode.PermissionDenied, "PlanoLargo-Sec-5k-2026-Qw", true)]
        [InlineData(StatusCode.Failure, "PlanoLargo-Sec-5k-2026-Qw", true)]
        public void CadaRamaDeEstado_LaExcepcionEnteraComoLaEscribeElLog_SinTrozoDelSecreto(StatusCode codigo, string secreto, bool isLargo)
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(secreto));

            // Act: la del secreto y, de control, la misma con un texto neutro de su largo (la misma pila, con las rutas del árbol).
            string log = Log(secreto);
            string control = Log(TrozosSecreto.Neutro(secreto));

            // Assert
            TrozosSecreto.NingunoDeMasQueEnElControl(log, control, secreto, "la excepción entera, tapada como en el log");

            string Log(string conTexto) =>
                FiltroTapado.TaparTexto(DelAdaptador(DeLaBiblioteca(codigo, isLargo ? new string('x', 240) + conTexto + "/fin" : $"denied: /srv/{conTexto}/x")).ToString(), [secretos], out _);
        }

        // Control: los mismos textos en una ErrorSftpException hecha a mano con el texto tal cual (sin el escape ni el corte de la
        // biblioteca, como llegaban antes de que la biblioteca escapara), por el mismo MensajeDe y la misma frontera, salen
        // tapados.
        [Theory]
        [InlineData("Contraseña-Sec-9z", "Sec-9z", false)]
        [InlineData("PlanoLargo-Sec-5k-2026-Qw", "PlanoLargo", true)]
        public async Task Control_ElTextoTalCual_SaleTapado(string secreto, string cola, bool isLargo)
        {
            // Arrange
            string crudo = isLargo ? new string('x', 240) + secreto + "/fin" : $"no such file: /srv/{secreto}/x";

            // Act
            string texto = await PorElFiltroAsync(secreto, () => new ErrorSftpException(TipoErrorSftpEnum.Otro, crudo));

            // Assert
            _ = texto.Should().NotContain(cola, $"el texto tal cual sale tapado: '{texto}'");
        }

        // El error de la transferencia con 'error' (MensajeDe), compuesto en una llamada cuya sesión tiene 'secreto' y por la
        // frontera de las respuestas (FiltroTapado): el texto de los bloques que lee el modelo.
        private static async Task<string> PorElFiltroAsync(string secreto, Func<ErrorSftpException> error)
        {
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(secreto));
            CallToolResult resultado = await FiltroPrueba.PorElFiltro(() =>
            {
                ContextoTapado.Anotar(secretos);
                string mensaje = (string)MensajeDe.Invoke(null, [error(), null, null])!;
                return Task.FromResult(new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = mensaje }] });
            });
            return string.Join("\n", resultado.Content.OfType<TextContentBlock>().Select(b => b.Text));
        }

        // La excepción de un estado de un servidor sftp como la crea la biblioteca: con 'mensaje', un estado del protocolo 3 con
        // ese mensaje de error; sin él (null), uno del 2, que no lo lleva.
        private static Exception DeLaBiblioteca(StatusCode codigo, string? mensaje)
        {
            Type tipoEstado = Biblioteca.GetType("Renci.SshNet.Sftp.Responses.SftpStatusResponse", throwOnError: true)!;
            object estado = Activator.CreateInstance(tipoEstado, mensaje is null ? 2u : 3u)!;
            using SshDataStream datos = new(0);
            datos.Write(1U);
            datos.Write((uint)codigo);
            if (mensaje is not null)
            {
                datos.Write(mensaje, Encoding.UTF8);
                datos.Write("en", Encoding.ASCII);
            }

            _ = tipoEstado.GetMethod("Load", [typeof(byte[])])!.Invoke(estado, [datos.ToArray()]);
            MethodInfo crear = Biblioteca.GetType("Renci.SshNet.Sftp.SftpSession", throwOnError: true)!.GetMethod("GetSftpException", BindingFlags.NonPublic | BindingFlags.Static)!;
            return (Exception)crear.Invoke(null, [estado, Ruta])!;
        }

        // Lo que lanza el adaptador (CanalSftpSshNet.Traducir) cuando la operación de la biblioteca falla con 'original'.
        private static ErrorSftpException DelAdaptador(Exception original)
        {
            MethodInfo traducir = typeof(CanalSftpSshNet).GetMethod("Traducir", BindingFlags.NonPublic | BindingFlags.Static)!;
            try
            {
                _ = traducir.Invoke(null, [(Action)(() => throw original)]);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is ErrorSftpException error)
            {
                return error;
            }

            throw new InvalidOperationException("El adaptador no lanzó una ErrorSftpException.");
        }
    }
}
