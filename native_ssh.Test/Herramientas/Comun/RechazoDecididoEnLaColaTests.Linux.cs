using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace NativeSsh.Test.Herramientas.Comun
{
    // Las dos mitades juntas. Un rechazo que el servidor ya decidió (sin ninguna clave de host de los tipos guardados, una clave
    // que no se pudo comprobar, el texto con que cerró la conexión) y que SSH.NET daba dentro de una cancelación porque un
    // ssh_disconnect canceló a la vez la reconexión: el adaptador (FabricaConexionSsh) lo saca de la cancelación (CausaDecidida)
    // y quien intentó conectar lo marca como suyo (SesionShell.ObtenerConexionAsync, NativeSshException.IsFalloAlConectar), así
    // que la orden termina con el diagnóstico del rechazo y no con el texto del cierre ni con la descartada; y lo que cita del
    // servidor sale con los secretos de la sesión tapados, en la respuesta y en el log. La ventana es la de
    // DescartadaSigueALaCausaTests.ReconexionTrasCaerMientrasEsperabaAlReset…: la conexión está viva cuando la cola toma la
    // orden, que espera a un ssh_reset_shell en curso (su cierre del canal, retenido); la conexión cae mientras tanto y la orden
    // reconecta al seguir. La reconexión va por la fábrica real con el gancho que sustituye la conexión de SSH.NET: lanza el
    // ssh_disconnect, espera a que la sesión se cierre y lanza la cancelación con el rechazo dentro, como la daba la biblioteca.
    // Sin esperas por tiempo.
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class RechazoDecididoEnLaColaTests : IDisposable
    {
        private const string Destino = "prueba@127.0.0.1:1";
        private const string ClaveGuardada = "AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

        // Un secreto de ssh_input con un carácter que no es ASCII, una comilla y un separador de línea: la biblioteca los cita
        // escapados (\xf1, \", \u2028) y así ya no casan con el secreto.
        private const string Secreto = "Pw\u00f1\"Lm8\u2028Qz5Rx";
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_rechazo_cola_{Guid.NewGuid():N}")).FullName;

        public void Dispose()
        {
            foreach (string archivo in Directory.GetFiles(_directorio))
                File.Delete(archivo);
            Directory.Delete(_directorio);
        }

        [Theory]
        [InlineData("sin_tipo_guardado")]
        [InlineData("no_verificable")]
        public async Task ReconexionRechazadaConUnDisconnectEnLaVentana_DaElAvisoDeLaClave(string causa)
        {
            // Arrange
            Exception rechazo = causa == "sin_tipo_guardado"
                ? new SshNoMatchingHostKeyAlgorithmException("No matching host key algorithm (server offers rsa-sha2-512)", DisconnectReason.KeyExchangeFailed)
                : new SshHostKeyNotVerifiedException("Host key could not be verified.", DisconnectReason.KeyExchangeFailed);

            // Act
            Resultado r = await ReconectarConUnDisconnectEnLaVentanaAsync(rechazo, NullLoggerFactory.Instance);

            // Assert
            using AssertionScope condiciones = new();
            AfirmarPrecondiciones(r);
            _ = r.Texto.Should().Contain(causa == "sin_tipo_guardado" ? "no ofrece ninguna clave de host de los tipos guardados" : "no se pudo comprobar", "el rechazo ya decidido es el resultado de la reconexión")
                .And.NotContain("descartó la sesión de esta llamada")
                .And.NotContain("La sesión se cerró antes de enviar el comando");
        }

        // El servidor cierra con un SSH_MSG_DISCONNECT cuya descripción repite un secreto de la sesión: la orden termina con la
        // desconexión traducida, con el secreto tapado, y ninguna línea del log (las de la sesión y la de la fábrica, por el
        // proveedor que tapa) lo lleva entero ni en un trozo.
        [Fact]
        public async Task ReconexionCerradaPorElServidorConUnSecreto_NiLaRespuestaNiElLogLoLlevan()
        {
            // Arrange
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            using ILoggerFactory factoria = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(proveedor));

            // Act
            Resultado r = await ReconectarConUnDisconnectEnLaVentanaAsync(Desconexion($"Cierre: {Secreto} fin", DisconnectReason.ByApplication), factoria, registrar: true);

            // Assert
            using AssertionScope condiciones = new();
            AfirmarPrecondiciones(r);
            _ = r.Texto.Should().Contain($"The connection was closed by the server: Cierre: {TapadoSecretos.Marca} fin", "la orden termina con la desconexión traducida")
                .And.NotContain("descartó la sesión de esta llamada");
            string[] lineas;
            lock (captura.Lineas)
                lineas = [.. captura.Lineas];
            _ = lineas.Should().NotBeEmpty("precondición: el log recogió algo");
            foreach (string texto in lineas.Append(r.Texto).Append(r.Reinicio))
                _ = texto.Should().NotContain("Lm8").And.NotContain("Qz5Rx").And.NotContain("Pw\u00f1").And.NotContain("\\xf1").And.NotContain("Pw\\");
        }

        private sealed record Resultado(EstadoPeticionEnum Primero, int Llamadas, bool IsTokenCancelado, string Texto, string Reinicio);

        private static void AfirmarPrecondiciones(Resultado r)
        {
            _ = r.Primero.Should().Be(EstadoPeticionEnum.Completado, "precondición: la sesión se conectó");
            _ = r.Llamadas.Should().Be(2, "precondición: la segunda orden reconectó");
            _ = r.IsTokenCancelado.Should().BeTrue("precondición: el ssh_disconnect canceló la reconexión antes de su fallo");
        }

        private async Task<Resultado> ReconectarConUnDisconnectEnLaVentanaAsync(Exception rechazo, ILoggerFactory factoria, bool registrar = false)
        {
            FabricaFalsa falsa = new(comando => new RespuestaFalsa($"eco:{comando}\n", 0));
            TaskCompletionSource leida = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int tomadas = 0;
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "prueba",
                EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300),
                // La segunda orden: lo siguiente que lee el bucle es el estado de la conexión (aún viva); avisa entonces.
                TrasTomarPeticionPrueba = _ =>
                {
                    if (Interlocked.Increment(ref tomadas) == 2)
                        falsa.Ultima!.AlConsultarConexion = () => leida.TrySetResult();
                    return Task.CompletedTask;
                }
            };
            GestorSesiones? gestor = null;
            Task<SesionCerrada[]>? desconexion = null;
            bool isTokenCancelado = false;
            FabricaConexionSsh real = Real(factoria, async (_, token) =>
            {
                SesionShell sesion = gestor!.ListarSesiones().Single();
                desconexion = gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino(Destino), CancellationToken.None);
                // El cierre de la sesión cancela el token de la reconexión un poco después de marcarla cerrada: se espera a los dos.
                await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada && token.IsCancellationRequested, EsperasPrueba.LimiteShell).ConfigureAwait(false);
                isTokenCancelado = token.IsCancellationRequested;
                throw new OperationCanceledException("The connect operation was canceled.", rechazo, token);
            });
            FabricaQueReconectaConLaReal fabrica = new(falsa, real);
            gestor = new GestorSesiones(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, factoria);
            await using GestorSesiones enUso = gestor;
            HerramientasSsh h = new(gestor, opciones);
            ResultadoComando primero = await h.EjecutarAsync(Destino, "echo uno", esperarSegundos: 10).ComoComando();
            if (registrar)
                _ = gestor.ListarSesiones().Single().Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            using ManualResetEventSlim confirmacionCierre = new(false);
            ConexionFalsa conexion = falsa.Ultima!;
            CanalFalso canal = conexion.CanalActual!;
            canal.RetenerCierre(confirmacionCierre);
            Task<ResultadoAccion> reinicio = Task.Run(() => h.ReiniciarShell(Destino));
            await EsperasPrueba.EsperarHastaAsync(() => canal.IsDispuesto, EsperasPrueba.LimiteShell);
            Task<ResultadoComando> segundo = h.EjecutarAsync(Destino, "echo nunca", esperarSegundos: 10).ComoComando();
            await leida.Task.WaitAsync(EsperasPrueba.LimiteShell);
            conexion.Caer();
            confirmacionCierre.Set();
            ResultadoAccion hecho = await reinicio.WaitAsync(EsperasPrueba.LimiteShell);
            string texto = (await segundo.WaitAsync(EsperasPrueba.LimiteShell)).Aviso ?? string.Empty;
            _ = await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);
            return new Resultado(primero.Estado, fabrica.Llamadas, isTokenCancelado, texto, hecho.Mensaje);
        }

        // Como la da la biblioteca (Session.OnDisconnectReceived): la descripción escapada en el mensaje y, tal como llegó, en
        // DisconnectDescription (con init interno: se pone por reflexión).
        private static SshConnectionException Desconexion(string descripcion, DisconnectReason motivo)
        {
            string citada = descripcion.Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\u00f1", "\\xf1", StringComparison.Ordinal).Replace("\u2028", "\\u2028", StringComparison.Ordinal);
            SshConnectionException desconexion = new($"The connection was closed by the server: {citada} ({motivo}).", motivo);
            typeof(SshConnectionException).GetProperty(nameof(SshConnectionException.DisconnectDescription))!.SetValue(desconexion, descripcion);
            return desconexion;
        }

        // La fábrica real, con una contraseña (sin claves que abrir) y un known_hosts con una clave ed25519 para el destino; la
        // conexión de SSH.NET la sustituye 'conectar'.
        private FabricaConexionSsh Real(ILoggerFactory factoria, Func<SshClient, CancellationToken, Task> conectar)
        {
            string knownHosts = Path.Combine(_directorio, "known_hosts");
            File.WriteAllText(knownHosts, $"[127.0.0.1]:1 ssh-ed25519 {ClaveGuardada}\n");
            File.SetUnixFileMode(knownHosts, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            OpcionesNativeSsh opciones = new() { RutasIdentidad = [], Contrasena = "contrasena-de-prueba", TimeoutConexion = TimeSpan.FromSeconds(30) };
            return new FabricaConexionSsh(opciones, new VerificadorHostConocido([knownHosts]), factoria.CreateLogger<FabricaConexionSsh>())
            {
                ConectarParaPruebas = conectar
            };
        }

        // La primera conexión, falsa (la sesión se conecta y abre su shell); la siguiente, la reconexión, por la fábrica real.
        private sealed class FabricaQueReconectaConLaReal(IFabricaConexion primera, IFabricaConexion real) : IFabricaConexion
        {
            private int _llamadas;

            public int Llamadas => Volatile.Read(ref _llamadas);

            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) => ConectarAsync(destino, null, cancellationToken);

            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, SecretosSesion? secretos, CancellationToken cancellationToken) =>
                Interlocked.Increment(ref _llamadas) == 1 ? primera.ConectarAsync(destino, cancellationToken) : real.ConectarAsync(destino, secretos, cancellationToken);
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
