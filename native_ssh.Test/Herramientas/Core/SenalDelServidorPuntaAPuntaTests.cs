using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using Renci.SshNet;

namespace NativeSsh.Test.Herramientas.Core
{
    // De punta a punta, de la petición del canal al texto que ve el modelo: el exit-signal del servidor entra en un SshCommand real
    // del fork (sobre una sesión y un canal falsos: DispatchProxy de sus interfaces internas ISession, IChannelSession e
    // IServiceFactory), lo lee el adaptador de native_ssh (CanalExecSshNet: la lectura de ssh_read_file y el canal con flujos de
    // ssh_logs con guardarLocal) y sale en el error de la herramienta, por el filtro de las respuestas. El nombre lleva el secreto
    // de ssh_input de la sesión, con caracteres que no son ASCII, junto a bytes que no son UTF-8: sale la marca. Con el nombre
    // decodificado como ASCII (como hacía el fork), el secreto salía con «?» en lugar de esos caracteres y el resto en claro; escapado
    // en el fork, no casaba. Las dos capas por separado: SenalDelServidorPorElForkTests y, en el fork, ExitSignalRequestInfoTest y
    // SshCommandTest_ExecuteAsync_ExitSignal.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed class SenalDelServidorPuntaAPuntaTests : IAsyncLifetime
    {
        private const string Marca = "[native_ssh: secreto oculto]";
        private const string SecretoNoAscii = "PwñLm8 €Qz5";
        private const string Destino = "ana@10.0.0.5";
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_senalfork_{Guid.NewGuid():N}")).FullName;
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
            foreach (string archivo in Directory.GetFiles(_directorio, "*", SearchOption.AllDirectories))
                File.Delete(archivo);
            foreach (string directorio in Directory.GetDirectories(_directorio, "*", SearchOption.AllDirectories).OrderByDescending(static d => d.Length))
                Directory.Delete(directorio);
            Directory.Delete(_directorio);
        }

        // El nombre de la señal que da el servidor, con el secreto de la sesión (caracteres que no son ASCII) y dos bytes que no
        // son UTF-8, y lo que ve el modelo: el secreto, la marca; el byte 0xFF, «ÿ»; el 0x85 (un control C1), escapado.
        private static readonly byte[] NombreConSecreto = [.. Encoding.UTF8.GetBytes($"pre {SecretoNoAscii} "), 0xFF, 0x85, .. " post"u8];
        private const string NombreCitado = "pre " + Marca + " ÿ\\u0085 post";

        // De punta a punta por la lectura de ssh_read_file (CanalExecSshNet.EjecutarAsync).
        [Fact]
        public async Task PuntaAPunta_LecturaQueTerminaPorLaSenal_ElModeloVeElSecretoTapado()
        {
            // Arrange
            HerramientasSsh h = Crear(isFlujo: false);
            await RegistrarSecretoAsync(h);

            // Act
            string error = await ErrorPorElFiltroAsync(async () => _ = await h.LeerArchivoAsync(Destino, "/srv/senal.txt"));

            // Assert
            _ = error.Should().Contain($"La operación terminó por la señal {NombreCitado} sin código de salida.").And.NotContain("Lm8");
        }

        // De punta a punta por el canal con flujos de ssh_logs con guardarLocal (CanalExecSshNet.EjecutarConFlujoAsync).
        [Fact]
        public async Task PuntaAPunta_LogQueTerminaPorLaSenal_ElModeloVeElSecretoTapado()
        {
            // Arrange
            HerramientasSsh h = Crear(isFlujo: true);
            await RegistrarSecretoAsync(h);

            // Act
            string error = await ErrorPorElFiltroAsync(async () => _ = await h.LeerLogsAsync(Destino, "systemd", "senal", guardarLocal: true));

            // Assert
            _ = error.Should().Contain($"La lectura del log terminó por la señal {NombreCitado} sin código de salida.").And.NotContain("Lm8");
        }

        private static Type TipoSshNet(string nombre) => typeof(SshClient).Assembly.GetType(nombre, throwOnError: true)!;

        // Un SshClient real del fork, conectado a una sesión falsa cuyo canal, al pedir el exec, recibe del servidor el exit-signal
        // con 'nombre' y se cierra, sin código de salida.
        private static async Task<SshClient> ClienteConLaSenalAsync(byte[] nombre)
        {
            Type tipoFabrica = TipoSshNet("Renci.SshNet.IServiceFactory");
            Type tipoSesion = TipoSshNet("Renci.SshNet.ISession");
            Type tipoCanal = TipoSshNet("Renci.SshNet.Channels.IChannelSession");
            Dictionary<string, Delegate> eventos = new(StringComparer.Ordinal);
            object canal = null!;
            canal = Proxy(tipoCanal, (metodo, argumentos) => metodo.Name switch
            {
                _ when metodo.Name.StartsWith("add_", StringComparison.Ordinal) => Anotar(eventos, metodo.Name[4..], (Delegate)argumentos![0]!),
                "SendExecRequest" => Responder(canal, eventos, nombre),
                _ => null
            });
            object sesion = Proxy(tipoSesion, (metodo, _) => metodo.Name switch
            {
                "get_IsConnected" => true,
                "ConnectAsync" => Task.CompletedTask,
                "get_SessionLoggerFactory" => NullLoggerFactory.Instance,
                "CreateChannelSession" => canal,
                _ => null
            });
            object fabrica = Proxy(tipoFabrica, (metodo, _) => metodo.Name == "CreateSession" ? sesion : null);
            ConnectionInfo informacion = new("10.0.0.5", 22, "ana", new PasswordAuthenticationMethod("ana", "x"));
            SshClient cliente = (SshClient)typeof(SshClient).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, [typeof(ConnectionInfo), typeof(bool), tipoFabrica])!.Invoke([informacion, true, fabrica]);
            await cliente.ConnectAsync(CancellationToken.None);
            return cliente;
        }

        private static object? Anotar(Dictionary<string, Delegate> eventos, string nombre, Delegate manejador)
        {
            lock (eventos)
                eventos[nombre] = manejador;
            return null;
        }

        // El servidor acepta el exec, manda el exit-signal y cierra el canal (sin exit-status).
        private static bool Responder(object canal, Dictionary<string, Delegate> eventos, byte[] nombre)
        {
            Delegate peticion, cierre;
            lock (eventos)
            {
                peticion = eventos["RequestReceived"];
                cierre = eventos["Closed"];
            }

            _ = peticion.DynamicInvoke(canal, Activator.CreateInstance(TipoSshNet("Renci.SshNet.Common.ChannelRequestEventArgs"), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [SenalDelServidorPorElForkTests.CargarExitSignal(nombre)], null));
            _ = cierre.DynamicInvoke(canal, Activator.CreateInstance(TipoSshNet("Renci.SshNet.Common.ChannelEventArgs"), BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [0u], null));
            return true;
        }

        // Una interfaz interna de SSH.NET con lo que diga 'manejar' para cada método (null: el valor por defecto de su tipo).
        private static object Proxy(Type interfaz, Func<MethodInfo, object?[]?, object?> manejar)
        {
            object proxy = DispatchProxy.Create(interfaz, typeof(ProxyInterno));
            ((ProxyInterno)proxy).Manejar = (metodo, argumentos) => manejar(metodo, argumentos) ?? (metodo.ReturnType.IsValueType && metodo.ReturnType != typeof(void) ? Activator.CreateInstance(metodo.ReturnType) : null);
            return proxy;
        }

        private HerramientasSsh Crear(bool isFlujo)
        {
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(resolver: static (_, _) => Task.FromException<IPAddress[]>(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound)))
            };
            FabricaFalsa interna = new(Guion) { DireccionRemota = _ => IPAddress.Parse("10.0.0.5") };
            _gestor = new GestorSesiones(new FabricaConSenalReal(interna, isFlujo), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        // El shell falso: la pregunta del secreto y, para ssh_logs, la cabecera de su script (systemd y journalctl, en base64 tras
        // su marca, como el real).
        private static RespuestaFalsa Guion(string comando)
        {
            const string Aguja = "__NS_LOGS_";
            if (comando == "pregunta")
                return new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada);
            if (!comando.Contains(Aguja, StringComparison.Ordinal))
                return new($"eco:{comando}\n", 0);
            int posicion = comando.IndexOf(Aguja, StringComparison.Ordinal) + Aguja.Length;
            static string B64(string valor) => Convert.ToBase64String(Encoding.UTF8.GetBytes(valor));
            return new($"{Aguja}{comando[posicion..(posicion + 32)]}__\nsystemd={B64("si")}\njournalctl={B64("/usr/bin/journalctl")}\nsystemctl={B64("/usr/bin/systemctl")}\njournal={B64("systemd-journal")}\nfin={B64("si")}\n");
        }

        private async Task RegistrarSecretoAsync(HerramientasSsh h)
        {
            ResultadoComando pregunta = await h.EjecutarAsync(Destino, "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, pregunta.Id, "¿Nombre?");
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, SecretoNoAscii, esperarSegundos: 5, secreto: true));
        }

        private static async Task<string> ErrorPorElFiltroAsync(Func<Task> llamada)
        {
            CallToolResult respuesta = await FiltroPrueba.PorElFiltro(async () =>
            {
                try
                {
                    await llamada();
                    return new CallToolResult { Content = [new TextContentBlock { Text = "sin error" }] };
                }
                catch (NativeSshException ex)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = ex.Message }] };
                }
            });
            string texto = respuesta.Content.OfType<TextContentBlock>().First().Text;
            _ = respuesta.IsError.Should().BeTrue(texto);
            return texto;
        }

        // La conexión del shell falso, salvo los canales exec de la lectura (isFlujo falso) o los de flujos (isFlujo): esos van por
        // el adaptador real (CanalExecSshNet) sobre un SshClient del fork cuyo canal termina con el exit-signal NombreConSecreto.
        private sealed class FabricaConSenalReal(FabricaFalsa interna, bool isFlujo) : IFabricaConexion
        {
            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new Conexion(await interna.ConectarAsync(destino, cancellationToken), isFlujo);

            private sealed class Conexion(IConexionSsh conexion, bool isFlujo) : IConexionSsh
            {
                public bool IsConectada => conexion.IsConectada;
                public IPAddress? DireccionRemota => conexion.DireccionRemota;
                public bool IsServidorWindows => conexion.IsServidorWindows;
                public string? HuellaHost => conexion.HuellaHost;
                public string? DescripcionSsh => conexion.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil) => conexion.AbrirShell(isSinPerfil);

                public async Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    if (isFlujo)
                        return await conexion.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);
                    using SshClient cliente = await ClienteConLaSenalAsync(NombreConSecreto);
                    return await CanalExecSshNet.EjecutarAsync(cliente, comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);
                }

                public async Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    if (!isFlujo)
                        return await conexion.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);
                    using SshClient cliente = await ClienteConLaSenalAsync(NombreConSecreto);
                    return await CanalExecSshNet.EjecutarConFlujoAsync(cliente, comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);
                }

                public ICanalSftp AbrirSftp() => conexion.AbrirSftp();

                public void Dispose() => conexion.Dispose();
            }
        }
    }

    // Una interfaz interna de SSH.NET implementada por reflexión (DispatchProxy): cada llamada va a Manejar.
    public class ProxyInterno : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Manejar { get; set; } = static (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Manejar(targetMethod!, args);
    }
}
