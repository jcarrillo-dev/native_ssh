using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.CanalesExec
{
    // Como AperturaCanalTrasCierreTests, con la apertura de un canal sftp, la de un canal exec con flujo y la del shell: el
    // CLOSE de un canal exec y la apertura siguiente le llegan a sshd en una sola lectura (un proxy los junta), sshd rechaza la
    // apertura porque aún cuenta el canal cerrado, y native_ssh la repite una vez, que ya entra. El log de sshd dice que hubo
    // ese rechazo.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class AperturaSftpYShellTrasCierreTests
    {
        private static int Contar(SshdPropio sshd, string texto) => File.ReadLines(sshd.Sshd.RutaLog).Count(l => l.Contains(texto, StringComparison.Ordinal));

        // Un gestor que se conecta al sshd a través del proxy (con la clave del host guardada para el puerto del proxy) y deja la
        // conexión abierta: con isConShell, con el shell abierto (ocupa una sesión); si no, tras un canal exec ya cerrado.
        private static async Task<(GestorSesiones Gestor, HerramientasSsh Herramientas, string Destino)> ConectarAsync(SshdPropio sshd, ProxyRetenedor proxy, bool isConShell)
        {
            string knownHosts = Path.Combine(sshd.Directorio, $"known_hosts_proxy_{Guid.NewGuid():N}");
            string[] lineas = await File.ReadAllLinesAsync(sshd.Sshd.RutaKnownHosts);
            await File.WriteAllLinesAsync(knownHosts, lineas.Select(l => l.Replace($"]:{sshd.Sshd.Puerto} ", $"]:{proxy.Puerto} ", StringComparison.Ordinal)));
            OpcionesNativeSsh opciones = sshd.Sshd.Opciones();
            GestorSesiones gestor = new(sshd.Sshd.Fabrica(opciones, knownHosts), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            string destino = $"{sshd.Sshd.Usuario}@127.0.0.1:{proxy.Puerto}";
            HerramientasSsh herramientas = new(gestor, opciones);
            try
            {
                if (isConShell)
                    _ = await herramientas.EjecutarAsync(destino, "true", esperarSegundos: 30).ComoComando();
                else
                    _ = await gestor.EjecutarExecAsync(destino, "true", TimeSpan.FromSeconds(30), CancellationToken.None);
                return (gestor, herramientas, destino);
            }
            catch
            {
                await gestor.DisposeAsync();
                throw;
            }
        }

        // Un canal exec que espera al testigo; se retiene lo que envía el cliente desde que el canal termina, hasta que llega
        // también la apertura que lanza 'siguiente'; entonces se suelta todo de una vez. Devuelve lo que dio 'siguiente' y los
        // rechazos que sshd registró entre medias.
        private static async Task<(T Resultado, int RetenidosTrasElPrimero, int Rechazos)> CerrarYAbrirEnLaMismaLecturaAsync<T>(SshdPropio sshd, ProxyRetenedor proxy, GestorSesiones gestor, string destino, Func<Task<T>> siguiente)
        {
            string arrancado = Path.Combine(sshd.Directorio, $"arrancado_{Guid.NewGuid():N}");
            string testigo = Path.Combine(sshd.Directorio, $"testigo_{Guid.NewGuid():N}");
            Task<ResultadoCanalExec> primero = gestor.EjecutarExecAsync(destino, $": > '{arrancado}'; while [ ! -e '{testigo}' ]; do sleep 0.05; done; echo uno", TimeSpan.FromSeconds(60), CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => File.Exists(arrancado), EsperasPrueba.LimiteShell);
            int rechazosAntes = Contar(sshd, "no more sessions");
            proxy.RetenerCliente();
            await File.WriteAllTextAsync(testigo, string.Empty);
            ResultadoCanalExec uno = await primero.WaitAsync(EsperasPrueba.LimiteShell);
            _ = Encoding.UTF8.GetString(uno.Salida.Span).Should().Be("uno\n");
            await EsperasPrueba.EsperarHastaAsync(() => proxy.RetenidosCliente > 0, EsperasPrueba.LimiteShell);
            int trasElPrimero = proxy.RetenidosCliente;
            Task<T> tarea = siguiente();
            await EsperasPrueba.EsperarHastaAsync(() => proxy.RetenidosCliente > trasElPrimero, EsperasPrueba.LimiteShell);
            proxy.SoltarCliente();
            T resultado = await tarea.WaitAsync(EsperasPrueba.LimiteShell);
            return (resultado, trasElPrimero, Contar(sshd, "no more sessions") - rechazosAntes);
        }

        [Fact]
        public async Task CloseYAperturaSftpEnLaMismaLectura_ElCanalSftpSeAbre()
        {
            // Arrange
            using SshdPropio sshd = new($"MaxSessions 2\nLogLevel DEBUG3\nSubsystem sftp {SshdLocalSftp.RutaSftpServer()}");
            await using ProxyRetenedor proxy = new(sshd.Sshd.Puerto);
            (GestorSesiones gestor, _, string destino) = await ConectarAsync(sshd, proxy, isConShell: true);
            await using GestorSesiones liberar = gestor;
            SesionShell sesion = gestor.ListarSesiones().Single();

            // Act
            (int resultado, int trasElPrimero, int rechazos) = await CerrarYAbrirEnLaMismaLecturaAsync(sshd, proxy, gestor, destino, () => sesion.UsarSftpAsync(null, _ => 7, CancellationToken.None));

            // Assert
            _ = trasElPrimero.Should().BePositive("el cliente envió su CLOSE del canal exec mientras se retenía");
            _ = rechazos.Should().Be(1, "sshd rechazó la primera apertura, que le llegó con el CLOSE");
            _ = resultado.Should().Be(7, "la operación corrió con el canal sftp abierto");
        }

        // El canal exec con flujo (el de cada trozo de una transferencia por exec y el sha256 de una bajada) tiene su propia
        // apertura (CanalExecSshNet.EjecutarConFlujoAsync).
        [Fact]
        public async Task CloseYAperturaExecConFlujoEnLaMismaLectura_ElCanalSeAbre()
        {
            // Arrange
            using SshdPropio sshd = new("MaxSessions 2\nLogLevel DEBUG3");
            await using ProxyRetenedor proxy = new(sshd.Sshd.Puerto);
            (GestorSesiones gestor, _, string destino) = await ConectarAsync(sshd, proxy, isConShell: true);
            await using GestorSesiones liberar = gestor;
            SesionShell sesion = gestor.ListarSesiones().Single();
            using MemoryStream recibido = new();

            // Act
            (ResultadoCanalExec resultado, int trasElPrimero, int rechazos) = await CerrarYAbrirEnLaMismaLecturaAsync(sshd, proxy, gestor, destino, () => sesion.EjecutarExecConFlujoAsync("printf flujo", null, recibido, static _ => { }, TimeSpan.FromSeconds(30), null, CancellationToken.None));

            // Assert
            _ = trasElPrimero.Should().BePositive("el cliente envió su CLOSE del canal exec mientras se retenía");
            _ = rechazos.Should().Be(1, "sshd rechazó la primera apertura, que le llegó con el CLOSE");
            _ = resultado.CodigoSalida.Should().Be(0);
            _ = Encoding.UTF8.GetString(recibido.ToArray()).Should().Be("flujo");
        }

        [Fact]
        public async Task CloseYAperturaDelShellEnLaMismaLectura_ElShellSeAbre()
        {
            // Arrange
            using SshdPropio sshd = new("MaxSessions 1\nLogLevel DEBUG3");
            await using ProxyRetenedor proxy = new(sshd.Sshd.Puerto);
            (GestorSesiones gestor, HerramientasSsh herramientas, string destino) = await ConectarAsync(sshd, proxy, isConShell: false);
            await using GestorSesiones liberar = gestor;

            // Act
            (ResultadoComando resultado, int trasElPrimero, int rechazos) = await CerrarYAbrirEnLaMismaLecturaAsync(sshd, proxy, gestor, destino, () => herramientas.EjecutarAsync(destino, "echo hola-shell", esperarSegundos: 30).ComoComando());

            // Assert
            _ = trasElPrimero.Should().BePositive("el cliente envió su CLOSE del canal exec mientras se retenía");
            _ = rechazos.Should().Be(1, "sshd rechazó la primera apertura, que le llegó con el CLOSE");
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Completado, resultado.Aviso);
            _ = resultado.Salida.Should().Contain("hola-shell");
        }
    }
}
