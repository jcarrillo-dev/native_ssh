using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.SetCwd
{
    // En un destino de solo lectura no se abre nunca el shell persistente (el login con su perfil y su terminal). Antes,
    // ssh_set_cwd iba por él. Se llama a todas las herramientas permitidas en solo lectura contra el sshd local con LogLevel
    // DEBUG y se mira su log: sshd escribe una línea «session_input_channel_req: session N req <tipo>» por cada petición de
    // canal (pty-req, shell, exec, subsystem). Se mira en el servidor y no con un contador de native_ssh, para no medir el
    // cliente con el propio cliente; la línea de los 'exec' es el control de que el log ve las peticiones.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class SoloLecturaSinShellTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_rosh_{Guid.NewGuid():N}")).FullName;
        private readonly SshdPropio _sshd = new("LogLevel DEBUG");
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private HerramientasSsh Herramientas(bool isPorConfiguracion)
        {
            DestinosSoloLectura configurada = DestinosSoloLectura.Ninguno;
            if (isPorConfiguracion)
                _ = DestinosSoloLectura.TryParsear("127.0.0.1", out configurada, out string? error).Should().BeTrue(error);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = Path.Combine(_directorio, "bandeja"), SoloLectura = configurada, SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion() };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task EnSoloLectura_NingunaHerramientaPermitidaAbreElShell(bool isPorConfiguracion)
        {
            // Arrange
            HerramientasSsh h = Herramientas(isPorConfiguracion);
            string destino = _sshd.Sshd.Destino.Clave;
            if (!isPorConfiguracion)
                _ = (await h.ActivarSoloLectura(destino)).IsHecho.Should().BeTrue();
            string trabajo = Directory.CreateDirectory(Path.Combine(_directorio, "trabajo")).FullName;
            await File.WriteAllTextAsync(Path.Combine(trabajo, "nota.txt"), "linea uno\nlinea dos\n");

            // Act
            ResultadoDirectorioTrabajo fijado = await h.FijarDirectorioAsync(destino, trabajo);
            string relativa = await h.LeerArchivoAsync(destino, "nota.txt");
            string busqueda = await h.BuscarAsync(destino, "dos", ".");
            string encontrados = await h.BuscarPorNombreAsync(destino, "*.txt", ".");
            string listado = await h.ListarDirectoriosAsync(destino, ".", incluirArchivos: true);
            ResultadoMetadatos metadatos = await h.ConsultarMetadatosAsync(destino, "nota.txt");
            ResultadoComando bajada = await h.BajarArchivoAsync(destino, "nota.txt", "nota.txt", esperarSegundos: 60).ComoComando();
            string info = await h.InformarHerramientaAsync(destino);
            ResultadoDirectorioTrabajo restablecido = await h.FijarDirectorioAsync(destino, "");
            ResultadoMetadatos casa = await h.ConsultarMetadatosAsync(destino, "~");
            ResultadoDirectorioTrabajo conTilde = await h.FijarDirectorioAsync(destino, "~");
            int shells = _sshd.Sshd.ContarLineasLog("req pty-req", "req shell");
            int execs = _sshd.Sshd.ContarLineasLog("req exec");
            salida.WriteLine($"pty-req/shell: {shells}; exec: {execs}\n{fijado.Mensaje}\n{info}");

            // Assert
            _ = fijado.Directorio.Should().Be(trabajo);
            _ = relativa.Should().Contain("linea uno");
            _ = busqueda.Should().Contain("nota.txt");
            _ = encontrados.Should().Contain("nota.txt");
            _ = listado.Should().Contain("nota.txt");
            _ = metadatos.Existe.Should().BeTrue();
            _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, bajada.Salida);
            _ = restablecido.Directorio.Should().BeNull();
            _ = casa.Existe.Should().BeTrue();
            _ = conTilde.Directorio.Should().Be(casa.Ruta);
            _ = execs.Should().BePositive("el log de sshd ve las peticiones de canal");
            _ = shells.Should().Be(0, "en solo lectura no se pide ningún terminal ni ningún shell");
            _ = _gestor!.ListarSesiones().Should().ContainSingle().Which.DirectorioTrabajo.Should().Be(casa.Ruta);
        }
        // Destino con un nombre que el modo solo lectura resuelve con un DNS falso que la prueba cambia (DestinosSoloLectura
        // con resolutor propio) y que la conexión, en cambio, lleva siempre al sshd local (127.0.0.1): así se cambia si el
        // destino es de solo lectura sin tocar el DNS ni /etc/hosts del anfitrión.
        private const string NombreCambiante = "ventana.prueba";
        private readonly ConcurrentDictionary<string, IPAddress> _dns = new(StringComparer.Ordinal);

        private Task<IPAddress[]> ResolverFalso(string nombre, CancellationToken _) =>
            _dns.TryGetValue(nombre, out IPAddress? ip) ? Task.FromResult(new[] { ip }) : Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound));

        private sealed class FabricaAlSshdLocal(IFabricaConexion real) : IFabricaConexion
        {
            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                DestinoSsh.TryParse($"{destino.Usuario}@127.0.0.1:{destino.Puerto}", destino.Usuario, out DestinoSsh local)
                    ? real.ConectarAsync(local, cancellationToken)
                    : throw new InvalidOperationException($"destino sin traducir: {destino.Clave}");
        }

        private (HerramientasSsh Herramientas, string Destino) HerramientasConNombreCambiante(string soloLectura)
        {
            _ = DestinosSoloLectura.TryParsear(soloLectura, out DestinosSoloLectura destinos, out string? error, ResolverFalso).Should().BeTrue(error);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = Path.Combine(_directorio, "bandeja"), SoloLectura = destinos };
            _gestor = new GestorSesiones(new FabricaAlSshdLocal(_sshd.Sshd.Fabrica(opciones)), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return (new HerramientasSsh(_gestor, opciones), $"{Environment.UserName}@{NombreCambiante}:{_sshd.Sshd.Puerto}");
        }

        // Contra el sshd real: shell abierto en a; el nombre del destino deja de resolver (no se puede
        // comprobar si es de solo lectura) y ssh_set_cwd b se rechaza sin cambiar nada; con el nombre resolviendo otra vez,
        // ssh_exec (pwd) y una escritura relativa siguen en a, igual que el directorio de native_ssh. Antes respondía «fijado a
        // b», C# pasaba a b y el shell seguía en a (pwd y la escritura en a).
        [Fact]
        public async Task SetCwd_SinComprobarConElShellAbierto_ShellYNativeSshSiguenEnElAnterior()
        {
            // Arrange
            (HerramientasSsh h, string destino) = HerramientasConNombreCambiante("10.0.0.5");
            string a = Directory.CreateDirectory(Path.Combine(_directorio, "a")).FullName;
            string b = Directory.CreateDirectory(Path.Combine(_directorio, "b")).FullName;
            _dns[NombreCambiante] = IPAddress.Parse("10.0.0.9");
            _ = (await h.EjecutarAsync(destino, "true", esperarSegundos: 30).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = (await h.FijarDirectorioAsync(destino, a)).Directorio.Should().Be(a);
            _ = _dns.TryRemove(NombreCambiante, out _);

            // Act
            Func<Task> fijar = () => h.FijarDirectorioAsync(destino, b);
            NativeSshException error = (await fijar.Should().ThrowAsync<NativeSshException>()).Which;
            _dns[NombreCambiante] = IPAddress.Parse("10.0.0.9");
            ResultadoComando pwd = await h.EjecutarAsync(destino, "pwd", esperarSegundos: 30).ComoComando();
            _ = await h.EscribirArchivoAsync(destino, "sonda.txt", "hola\n");

            // Assert
            salida.WriteLine(error.Message);
            _ = error.Message.Should().Contain("no se pudo comprobar si es de solo lectura");
            _ = pwd.Salida.Trim().Should().Be(a);
            _ = File.Exists(Path.Combine(a, "sonda.txt")).Should().BeTrue();
            _ = File.Exists(Path.Combine(b, "sonda.txt")).Should().BeFalse();
            _ = _gestor!.ObtenerSesion(destino).DirectorioTrabajo.Should().Be(a);
        }

        // Contra el sshd real: el destino pasa a ser de solo lectura (su nombre resuelve a la protegida) con el
        // shell abierto en a; ssh_set_cwd b va sin shell (no se pide terminal ni shell nuevos); cuando deja de serlo, ssh_exec
        // (pwd) y una escritura relativa van a b. Antes, pwd daba a y la escritura caía en a.
        [Fact]
        public async Task SetCwd_SinShellConElShellAbierto_AlDejarDeSerDeSoloLecturaElShellVaAlNuevo()
        {
            // Arrange
            (HerramientasSsh h, string destino) = HerramientasConNombreCambiante("10.0.0.5");
            string a = Directory.CreateDirectory(Path.Combine(_directorio, "a")).FullName;
            string b = Directory.CreateDirectory(Path.Combine(_directorio, "b")).FullName;
            _dns[NombreCambiante] = IPAddress.Parse("10.0.0.9");
            _ = (await h.FijarDirectorioAsync(destino, a)).Directorio.Should().Be(a);
            int shellsAntes = _sshd.Sshd.ContarLineasLog("req pty-req", "req shell");
            _dns[NombreCambiante] = IPAddress.Parse("10.0.0.5");

            // Act
            ResultadoDirectorioTrabajo enB = await h.FijarDirectorioAsync(destino, b);
            int shellsDespues = _sshd.Sshd.ContarLineasLog("req pty-req", "req shell");
            _dns[NombreCambiante] = IPAddress.Parse("10.0.0.9");
            ResultadoComando pwd = await h.EjecutarAsync(destino, "pwd", esperarSegundos: 30).ComoComando();
            _ = await h.EscribirArchivoAsync(destino, "sonda.txt", "hola\n");
            ResultadoComando pwdOtraVez = await h.EjecutarAsync(destino, "pwd", esperarSegundos: 30).ComoComando();

            // Assert
            _ = enB.Directorio.Should().Be(b);
            _ = shellsAntes.Should().BePositive("el primer ssh_set_cwd abrió el shell");
            _ = shellsDespues.Should().Be(shellsAntes, "en solo lectura ssh_set_cwd no pide terminal ni shell");
            _ = pwd.Salida.Trim().Should().Be(b);
            _ = pwdOtraVez.Salida.Trim().Should().Be(b);
            _ = File.Exists(Path.Combine(b, "sonda.txt")).Should().BeTrue();
            _ = File.Exists(Path.Combine(a, "sonda.txt")).Should().BeFalse();
        }

        // Contra el sshd real: el nombre resuelve a una dirección no protegida al comprobar, pero la conexión
        // va a 127.0.0.1, que está en la lista. ssh_set_cwd comprueba la dirección de la conexión antes de abrir el shell y va
        // sin shell; después, ssh_exec se rechaza (ya por la dirección de la sesión conectada). El log de sshd no ve ningún terminal ni shell. Antes, ssh_set_cwd abría el
        // login en la máquina protegida.
        [Fact]
        public async Task ConexionALaProtegidaTrasLaComprobacion_NiSetCwdNiExecAbrenElShell()
        {
            // Arrange
            (HerramientasSsh h, string destino) = HerramientasConNombreCambiante("127.0.0.1");
            _dns[NombreCambiante] = IPAddress.Parse("10.0.0.9");
            string trabajo = Directory.CreateDirectory(Path.Combine(_directorio, "trabajo")).FullName;
            await File.WriteAllTextAsync(Path.Combine(trabajo, "nota.txt"), "linea uno\n");

            // Act
            ResultadoDirectorioTrabajo fijado = await h.FijarDirectorioAsync(destino, trabajo);
            string relativa = await h.LeerArchivoAsync(destino, "nota.txt");
            Func<Task> exec = () => h.EjecutarAsync(destino, "touch marca", esperarSegundos: 30);
            NativeSshException rechazo = (await exec.Should().ThrowAsync<NativeSshException>()).Which;
            int shells = _sshd.Sshd.ContarLineasLog("req pty-req", "req shell");
            int execs = _sshd.Sshd.ContarLineasLog("req exec");

            // Assert
            _ = fijado.Directorio.Should().Be(trabajo);
            _ = relativa.Should().Contain("linea uno");
            _ = rechazo.Message.Should().Contain("modo solo lectura");
            _ = File.Exists(Path.Combine(trabajo, "marca")).Should().BeFalse();
            _ = execs.Should().BePositive("el log de sshd ve las peticiones de canal");
            _ = shells.Should().Be(0, "la conexión va a una dirección de solo lectura: no se pide terminal ni shell");
        }
    }
}
