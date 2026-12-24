using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Configuracion;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Security;

namespace NativeSsh.Test.Ssh
{
    // Un rechazo que el servidor ya decidió (la clave del host, la autenticación, el texto con que cerró la conexión, unos
    // algoritmos sin ninguno en común) conserva su diagnóstico aunque el token de la conexión se cancele a la vez: SSH.NET
    // podía darlo como OperationCanceledException con el rechazo dentro (el fork lo hacía hasta que dejó de envolverlos), y el
    // adaptador miraba solo el tipo de fuera. El aviso de la clave del host salía como «descartada… Repite la llamada» o
    // «Cancelado», y la excepción de la biblioteca con la descripción del servidor escapada y cortada (sin tapar) llegaba al
    // log dentro de la cancelación. Aquí la fábrica real (FabricaConexionSsh) con el gancho que sustituye la conexión de
    // SSH.NET: cancela y lanza la cancelación con el rechazo dentro, como la daba la biblioteca. Lo que llega a quien conecta
    // (SesionShell, de donde lo toma la cola) es un NativeSshException con su causa dentro, que IsFalloRealDeLaConexion
    // reconoce como un fallo real; nunca la excepción de la biblioteca que cita el texto del servidor.
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class RechazoDecididoConCancelacionTests : IDisposable
    {
        // La clave guardada para 127.0.0.1:1 y otra distinta, que presenta el servidor en la prueba de la clave distinta.
        private const string ClaveGuardada = "AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        private const string ClaveDelServidor = "AAAAC3NzaC1lZDI1NTE5AAAAIOMqqnkVzrm0SdG6UOoqKLsabgH5C9okWi0dh2l9GKJl";
        private const string SecretoNoAscii = "Pw\u00f1Lm8Qz5Rx2Tn";
        private const string SecretoEnElCorte = "Vk9Ht4Wp7Zy3Qm";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_rechazo_{Guid.NewGuid():N}")).FullName;

        public void Dispose()
        {
            foreach (string archivo in Directory.GetFiles(_directorio))
                File.Delete(archivo);
            Directory.Delete(_directorio);
        }

        public static TheoryData<string> Causas => ["sin_tipo_guardado", "no_verificable", "autenticacion", "desconexion", "desconexion_conexion_perdida", "sin_algoritmo_comun"];

        [Theory]
        [MemberData(nameof(Causas))]
        public async Task CanceladaConUnRechazoDentro_DaElDiagnosticoDelRechazo(string causa)
        {
            // Arrange
            Exception rechazo = Rechazo(causa, "cerrada por mantenimiento");
            using CancellationTokenSource cancelacion = new();
            (SesionShell sesion, DestinoSsh destino) = Crear((_, token) => Cancelar(cancelacion, rechazo, token));
            await using SesionShell enUso = sesion;

            // Act
            Exception? fallo = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(cancelacion.Token));

            // Assert
            using AssertionScope condiciones = new();
            _ = cancelacion.IsCancellationRequested.Should().BeTrue();
            NativeSshException error = fallo.Should().BeOfType<NativeSshException>("un rechazo ya decidido no es una cancelación").Subject;
            _ = SesionShell.IsFalloRealDeLaConexion(error).Should().BeTrue("la cola lo reconoce como un fallo real de la conexión");
            _ = error.Message.Should().Contain(causa switch
            {
                "sin_tipo_guardado" => "no ofrece ninguna clave de host de los tipos guardados",
                "no_verificable" => "no se pudo comprobar",
                "autenticacion" => $"Autenticación rechazada en {destino.Clave}",
                "desconexion" or "desconexion_conexion_perdida" => $"No se pudo conectar a {destino.Clave}: The connection was closed by the server: cerrada por mantenimiento",
                _ => $"No se pudo conectar a {destino.Clave}: No matching client encryption algorithm"
            });
            _ = error.InnerException.Should().NotBeOfType<OperationCanceledException>();
            AfirmarSinTextoCrudoDeLaBiblioteca(error);
        }

        // La clave distinta se decide al recibirla (HostKeyReceived) y el texto se conserva siempre; lo que la biblioteca da
        // después (aquí, la desconexión del servidor dentro de la cancelación) va dentro, traducido, no crudo.
        [Fact]
        public async Task ClaveDistintaYCanceladaConLaDesconexionDentro_DaElAvisoYLaDesconexionTraducida()
        {
            // Arrange
            Exception desconexion = Rechazo("desconexion", "cerrada por mantenimiento");
            using CancellationTokenSource cancelacion = new();
            (SesionShell sesion, _) = Crear((cliente, token) =>
            {
                PresentarClave(cliente, ClaveDelServidor);
                return Cancelar(cancelacion, desconexion, token);
            });
            await using SesionShell enUso = sesion;

            // Act
            Exception? fallo = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(cancelacion.Token));

            // Assert
            using AssertionScope condiciones = new();
            NativeSshException error = fallo.Should().BeOfType<NativeSshException>().Subject;
            _ = error.Message.Should().Contain("NO coincide con la guardada");
            _ = error.InnerException.Should().BeOfType<ConexionCerradaPorElServidorException>();
            AfirmarSinTextoCrudoDeLaBiblioteca(error);
        }

        // El plazo propio de SSH.NET (ConnectionInfo.Timeout) envuelve su cancelación en SshOperationTimeoutException: con un
        // rechazo dentro de esa cancelación, también el rechazo.
        [Fact]
        public async Task PlazoDeLaBibliotecaConUnRechazoDentro_DaElDiagnosticoDelRechazo()
        {
            // Arrange
            Exception rechazo = Rechazo("sin_tipo_guardado", string.Empty);
            (SesionShell sesion, _) = Crear((_, token) => Task.FromException(new SshOperationTimeoutException("Connection has timed out.", new OperationCanceledException("The connect operation was canceled.", rechazo, token))));
            await using SesionShell enUso = sesion;

            // Act
            Exception? fallo = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(CancellationToken.None));

            // Assert
            _ = fallo.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("no ofrece ninguna clave de host de los tipos guardados");
        }

        // Lo que causa el propio cierre del socket al cancelar («Client not connected.») sigue siendo una cancelación.
        [Fact]
        public async Task CanceladaConLoQueCausaElCierre_SigueSiendoUnaCancelacion()
        {
            // Arrange
            SshConnectionException sinConexion = new("Client not connected.");
            using CancellationTokenSource cancelacion = new();
            (SesionShell sesion, _) = Crear((_, token) => Cancelar(cancelacion, sinConexion, token));
            await using SesionShell enUso = sesion;

            // Act
            Exception? fallo = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(cancelacion.Token));

            // Assert
            _ = fallo.Should().BeAssignableTo<OperationCanceledException>().Which.InnerException.Should().BeSameAs(sinConexion);
        }

        // Lo mismo con la conexión perdida sin descripción («An established connection was aborted by the server.»,
        // DisconnectReason.ConnectionLost), lo que el fork da cuando su bucle de recepción ve el socket cerrado por el otro lado:
        // con la conexión cancelada a la vez es el caso ambiguo (el servidor cerró a la vez que se cancelaba) y sigue siendo una
        // cancelación, como en el fork (Session.IsDecidedFailure). Si contara como rechazo decidido, saldría «No se pudo
        // conectar…» con la marca de fallo al conectar y el limitador retendría la llamada siguiente.
        [Fact]
        public async Task CanceladaConUnaConexionPerdidaSinDescripcion_SigueSiendoUnaCancelacion()
        {
            // Arrange
            SshConnectionException perdida = new("An established connection was aborted by the server.", DisconnectReason.ConnectionLost);
            using CancellationTokenSource cancelacion = new();
            (SesionShell sesion, _) = Crear((_, token) => Cancelar(cancelacion, perdida, token));
            await using SesionShell enUso = sesion;

            // Act
            Exception? fallo = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(cancelacion.Token));

            // Assert
            _ = perdida.DisconnectDescription.Should().BeNull("la excepción de la prueba es la de una conexión perdida, sin descripción del servidor");
            _ = fallo.Should().BeAssignableTo<OperationCanceledException>().Which.InnerException.Should().BeSameAs(perdida);
        }


        // En el log (el del SDK con el error de la herramienta y el de la cola con lo que interrumpió una orden), con la
        // excepción entera: un secreto de la sesión (que se reconecta) con un carácter que no es ASCII, o partido por el corte de
        // 256 caracteres de la biblioteca, que el servidor repite en la descripción con que cierra, sale tapado. La excepción de
        // la biblioteca lo cita escapado (\xf1) o cortado, y así no casaba con el secreto y salía en claro.
        [Theory]
        [InlineData("no_ascii")]
        [InlineData("en_el_corte")]
        public async Task CanceladaConLaDesconexionDentro_ElLogNoLlevaElTextoCrudoDeLaBiblioteca(string caso)
        {
            // Arrange
            string descripcion = caso == "no_ascii" ? $"Cierre: {SecretoNoAscii} fin" : new string('a', 248) + SecretoEnElCorte + " fin";
            string fragmento = caso == "no_ascii" ? "Lm8Qz5Rx2Tn" : "Vk9Ht4W";
            Exception rechazo = Rechazo("desconexion", descripcion);
            using CancellationTokenSource cancelacion = new();
            (SesionShell sesion, DestinoSsh destino) = Crear((_, token) => Cancelar(cancelacion, rechazo, token));
            await using SesionShell enUso = sesion;
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoNoAscii));
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoEnElCorte));
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);

            // Act
            Exception? fallo = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(cancelacion.Token));
            proveedor.CreateLogger("ModelContextProtocol.Server.McpServer").Log(LogLevel.Error, new EventId(1), "\"ssh_stat\" threw an unhandled exception.", fallo, static (texto, _) => texto);
            proveedor.CreateLogger("NativeSsh.Sesion").ComandoInterrumpidoPorCierre(fallo!, destino.Clave);

            // Assert
            using AssertionScope condiciones = new();
            _ = fallo.Should().NotBeNull();
            _ = captura.Lineas.Should().HaveCount(2);
            foreach (string linea in captura.Lineas)
                _ = linea.Should().NotContain(fragmento, "ni el secreto con un carácter que no es ASCII ni el principio del partido").And.NotContain("\\xf1");
        }

        // El corte a 256 caracteres del texto con que cierra el servidor, en «No se pudo conectar…», no cae dentro de un secreto
        // de otra sesión abierta que el servidor repite: el log tapa con los secretos de todas las sesiones abiertas, y el
        // principio que dejaba el corte (medido solo con los de esta sesión) no casaba con ninguno y salía en el error y en el
        // log. El texto acaba antes de ese secreto.
        [Fact]
        public async Task CanceladaConLaDesconexionDentro_ElCorteNoDejaElPrincipioDeUnSecretoDeOtraSesion()
        {
            // Arrange
            string descripcion = new string('a', 248) + SecretoEnElCorte + " fin";
            Exception rechazo = Rechazo("desconexion", descripcion);
            using CancellationTokenSource cancelacion = new();
            (SesionShell sesion, _) = Crear((_, token) => Cancelar(cancelacion, rechazo, token));
            await using SesionShell enUso = sesion;
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(SecretoEnElCorte));
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            try
            {
                // Act
                Exception? fallo = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(cancelacion.Token));
                proveedor.CreateLogger("ModelContextProtocol.Server.McpServer").Log(LogLevel.Error, new EventId(1), "\"ssh_stat\" threw an unhandled exception.", fallo, static (texto, _) => texto);

                // Assert
                using AssertionScope condiciones = new();
                _ = fallo.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se pudo conectar a ").And.Contain(new string('a', 248)).And.NotContain("Vk9Ht4W");
                _ = captura.Lineas.Should().ContainSingle().Which.Should().NotContain("Vk9Ht4W", "ni el principio del secreto de la otra sesión");
            }
            finally
            {
                otra.Liberar();
            }
        }

        // Lo que el servidor anunció antes de comprobar su clave y cita el rechazo (aquí, en los algoritmos que ofrece) sale con
        // los secretos de la sesión que se reconecta tapados antes de escaparlo, también sin el contexto de una llamada
        // (ContextoTapado), como la reconexión que no corre dentro de la llamada que registró el secreto. Antes, sin ese
        // contexto, salía en claro en el error. (Los nombres que anuncia el servidor llegan ya escapados por el fork: un secreto
        // con un control o un espacio no casa en ellos, el límite escrito de docs/seguridad.md.)
        [Fact]
        public async Task RechazoDeLaClaveQueCitaUnSecretoDeLaSesion_SaleTapadoSinContexto()
        {
            // Arrange
            const string Secreto = "Sec-reto-9xQw";
            SshNoMatchingHostKeyAlgorithmException rechazo = new($"No matching host key algorithm (server offers {Secreto})", DisconnectReason.KeyExchangeFailed);
            (SesionShell sesion, _) = Crear((_, _) => Task.FromException(rechazo));
            await using SesionShell enUso = sesion;
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));

            // Act
            Exception? fallo = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(CancellationToken.None));

            // Assert
            _ = ContextoTapado.Actual.Should().BeNull("sin el contexto de una llamada");
            _ = fallo.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain($"server offers {TapadoSecretos.Marca})").And.NotContain("reto-9xQw");
        }

        // Ninguna excepción de la cadena es una de SSH.NET que cite el texto del servidor tal como lo deja la biblioteca
        // (escapado y cortado): la desconexión va traducida (ConexionCerradaPorElServidorException).
        private static void AfirmarSinTextoCrudoDeLaBiblioteca(Exception error)
        {
            for (Exception? actual = error; actual is not null; actual = actual.InnerException)
                if (actual is not ConexionCerradaPorElServidorException)
                    _ = (actual as SshConnectionException)?.DisconnectDescription.Should().BeNull("la desconexión del servidor sale del adaptador traducida");
        }

        private static Task Cancelar(CancellationTokenSource cancelacion, Exception rechazo, CancellationToken token)
        {
            cancelacion.Cancel();
            return Task.FromException(new OperationCanceledException("The connect operation was canceled.", rechazo, token));
        }

        private static Exception Rechazo(string causa, string descripcion) => causa switch
        {
            "sin_tipo_guardado" => new SshNoMatchingHostKeyAlgorithmException("No matching host key algorithm (server offers rsa-sha2-512)", DisconnectReason.KeyExchangeFailed),
            "no_verificable" => new SshHostKeyNotVerifiedException("Host key could not be verified.", DisconnectReason.KeyExchangeFailed),
            "autenticacion" => new SshAuthenticationException("Permission denied (password)."),
            "desconexion" => Desconexion(descripcion, DisconnectReason.ByApplication),
            // Con el motivo de una conexión perdida, el que da también el cierre del socket: lo decidido es la descripción.
            "desconexion_conexion_perdida" => Desconexion(descripcion, DisconnectReason.ConnectionLost),
            _ => new SshConnectionException("No matching client encryption algorithm (server offers 3des-cbc)", DisconnectReason.KeyExchangeFailed)
        };

        // Como la da la biblioteca (Session.OnDisconnectReceived): la descripción escapada y cortada en el mensaje y, tal como
        // llegó, en DisconnectDescription (con init interno: se pone por reflexión).
        private static SshConnectionException Desconexion(string descripcion, DisconnectReason motivo)
        {
            string citada = descripcion.Length > 256 ? descripcion[..256] + "..." : descripcion;
            SshConnectionException desconexion = new($"The connection was closed by the server: {citada.Replace("\u00f1", "\\xf1", StringComparison.Ordinal)} ({motivo}).", motivo);
            typeof(SshConnectionException).GetProperty(nameof(SshConnectionException.DisconnectDescription))!.SetValue(desconexion, descripcion);
            return desconexion;
        }

        // El servidor presenta su clave: el HostKeyReceived del cliente, como lo lanza SSH.NET al recibirla.
        private static void PresentarClave(SshClient cliente, string claveBase64)
        {
            KeyHostAlgorithm clave = new("ssh-ed25519", new ED25519Key(new SshKeyData(Convert.FromBase64String(claveBase64))));
            FieldInfo evento = typeof(BaseClient).GetField(nameof(BaseClient.HostKeyReceived), BindingFlags.Instance | BindingFlags.NonPublic)!;
            ((EventHandler<HostKeyEventArgs>)evento.GetValue(cliente)!).Invoke(cliente, new HostKeyEventArgs(clave));
        }

        // Una sesión con la fábrica real, una contraseña (sin claves que abrir) y un known_hosts con una clave ed25519 para el
        // destino; la conexión de SSH.NET la sustituye 'conectar'.
        private (SesionShell Sesion, DestinoSsh Destino) Crear(Func<SshClient, CancellationToken, Task> conectar)
        {
            string knownHosts = Path.Combine(_directorio, "known_hosts");
            File.WriteAllText(knownHosts, $"[127.0.0.1]:1 ssh-ed25519 {ClaveGuardada}\n");
            File.SetUnixFileMode(knownHosts, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            OpcionesNativeSsh opciones = new() { RutasIdentidad = [], Contrasena = "contrasena-de-prueba", TimeoutConexion = TimeSpan.FromSeconds(30) };
            FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([knownHosts]), NullLogger<FabricaConexionSsh>.Instance)
            {
                ConectarParaPruebas = conectar
            };
            _ = DestinoSsh.TryParse("prueba@127.0.0.1:1", "x", out DestinoSsh destino);
            return (new SesionShell(destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance), destino);
        }

        // Lo que recibe el proveedor de dentro, ya compuesto, con la excepción entera.
        private sealed class Captura : ILoggerProvider
        {
            public List<string> Lineas { get; } = [];

            public ILogger CreateLogger(string categoryName) => new Registro(Lineas);

            public void Dispose()
            {
            }

            private sealed class Registro(List<string> lineas) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lock (lineas)
                        lineas.Add(formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception));
                }
            }
        }
    }
}
