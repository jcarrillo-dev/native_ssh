using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.CanalesExec
{
    // La apertura de un canal justo después de cerrar otro, contra un sshd con MaxSessions 2 y el shell abierto (una sesión).
    // OpenSSH libera la sesión de un canal cerrado al recoger los canales muertos, después de despachar todos los paquetes de
    // la misma lectura: si nuestro CLOSE y la apertura siguiente le llegan juntos, rechaza la apertura aunque el canal ya esté
    // cerrado (medido con un proxy que los junta: 3 de 3 rechazadas antes del arreglo). Con un límite real (otro canal abierto
    // de verdad), la apertura se rechaza y el error es el de siempre.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class AperturaCanalTrasCierreTests : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new("MaxSessions 2\nLogLevel DEBUG3");

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd.Dispose();
            return Task.CompletedTask;
        }

        // El CLOSE del primer canal exec y la apertura del segundo le llegan a sshd en una sola lectura: el segundo se abre.
        [Fact]
        public async Task CloseYAperturaSiguienteEnLaMismaLectura_ElSegundoCanalSeAbre()
        {
            // Arrange
            await using ProxyRetenedor proxy = new(_sshd.Sshd.Puerto);
            (GestorSesiones gestor, string destino) = await AbrirConShellAsync(proxy);
            await using GestorSesiones liberar = gestor;
            string arrancado = Path.Combine(_sshd.Directorio, $"arrancado_{Guid.NewGuid():N}");
            string testigo = Path.Combine(_sshd.Directorio, $"testigo_{Guid.NewGuid():N}");
            Task<ResultadoCanalExec> primero = gestor.EjecutarExecAsync(destino, $": > '{arrancado}'; while [ ! -e '{testigo}' ]; do sleep 0.05; done; echo uno", TimeSpan.FromSeconds(60), CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => File.Exists(arrancado), EsperasPrueba.LimiteShell);
            proxy.RetenerCliente();
            await File.WriteAllTextAsync(testigo, string.Empty);
            ResultadoCanalExec uno = await primero.WaitAsync(EsperasPrueba.LimiteShell);
            // El cliente envía su CLOSE antes de dar el canal por cerrado, pero el proxy lo lee después: se espera a tenerlo.
            await EsperasPrueba.EsperarHastaAsync(() => proxy.RetenidosCliente > 0, EsperasPrueba.LimiteShell);
            int trasElPrimero = proxy.RetenidosCliente;

            // Act
            Task<ResultadoCanalExec> segundo = gestor.EjecutarExecAsync(destino, "echo dos", TimeSpan.FromSeconds(30), CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => proxy.RetenidosCliente > trasElPrimero, EsperasPrueba.LimiteShell);
            proxy.SoltarCliente();
            ResultadoCanalExec dos = await segundo.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = Encoding.UTF8.GetString(uno.Salida.Span).Should().Be("uno\n");
            _ = trasElPrimero.Should().BePositive("el cliente envió su CLOSE del primer canal mientras se retenía");
            _ = Encoding.UTF8.GetString(dos.Salida.Span).Should().Be("dos\n");
        }

        // Con otro canal abierto de verdad, la apertura se rechaza: el error es el de MaxSessions de siempre y sshd ve cinco
        // aperturas rechazadas (la de la llamada, el reintento inmediato y tres más tras su espera). El canal abierto termina
        // después sin problema.
        [Fact]
        public async Task ConOtroCanalAbiertoDeVerdad_ElRechazoSaleComoSiempreTrasLosReintentos()
        {
            // Arrange
            await using ProxyRetenedor proxy = new(_sshd.Sshd.Puerto);
            (GestorSesiones gestor, string destino) = await AbrirConShellAsync(proxy);
            await using GestorSesiones liberar = gestor;
            string arrancado = Path.Combine(_sshd.Directorio, $"arrancado_{Guid.NewGuid():N}");
            string testigo = Path.Combine(_sshd.Directorio, $"testigo_{Guid.NewGuid():N}");
            Task<ResultadoCanalExec> abierto = gestor.EjecutarExecAsync(destino, $": > '{arrancado}'; while [ ! -e '{testigo}' ]; do sleep 0.05; done; echo uno", TimeSpan.FromSeconds(60), CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => File.Exists(arrancado), EsperasPrueba.LimiteShell);
            int rechazosAntes = Contar("no more sessions");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => gestor.EjecutarExecAsync(destino, "echo dos", TimeSpan.FromSeconds(30), CancellationToken.None).WaitAsync(EsperasPrueba.LimiteShell))
                .Should().ThrowAsync<NativeSshException>()).Which;
            int rechazos = Contar("no more sessions") - rechazosAntes;
            await File.WriteAllTextAsync(testigo, string.Empty);
            ResultadoCanalExec uno = await abierto.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = error.Message.Should().Contain("El servidor rechazó abrir otro canal en la conexión SSH con").And.Contain("MaxSessions");
            _ = rechazos.Should().Be(5, "la apertura de la llamada, el reintento inmediato y tres más tras su espera");
            _ = Encoding.UTF8.GetString(uno.Salida.Span).Should().Be("uno\n");
        }

        // Con un límite de verdad, la espera antes de un reintento atiende a la cancelación de quien abre el canal exec (el de
        // siempre o el de con flujo: los trozos por exec, la escritura volcada): cancelada en ella, la llamada sale con la
        // cancelación y no se reintenta más (la espera la sustituye el gancho de pruebas, que cancela y comprueba que le llega el
        // token de la llamada).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ConOtroCanalAbiertoDeVerdad_CanceladaEnLaEspera_SaleLaCancelacionSinMasReintentos(bool isConFlujo)
        {
            // Arrange
            await using ProxyRetenedor proxy = new(_sshd.Sshd.Puerto);
            (GestorSesiones gestor, string destino) = await AbrirConShellAsync(proxy);
            await using GestorSesiones liberar = gestor;
            string arrancado = Path.Combine(_sshd.Directorio, $"arrancado_{Guid.NewGuid():N}");
            string testigo = Path.Combine(_sshd.Directorio, $"testigo_{Guid.NewGuid():N}");
            Task<ResultadoCanalExec> abierto = gestor.EjecutarExecAsync(destino, $": > '{arrancado}'; while [ ! -e '{testigo}' ]; do sleep 0.05; done; echo uno", TimeSpan.FromSeconds(60), CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => File.Exists(arrancado), EsperasPrueba.LimiteShell);
            int rechazosAntes = Contar("no more sessions");
            using CancellationTokenSource cancelacion = new();
            bool isTokenDeLaLlamada = false;
            AperturaCanal.EsperaPrueba.Value = (_, token) =>
            {
                cancelacion.Cancel();
                isTokenDeLaLlamada = token.IsCancellationRequested;
                token.ThrowIfCancellationRequested();
            };

            // Act
            Exception? error;
            try
            {
                using MemoryStream recibido = new();
                error = await Record.ExceptionAsync(() => isConFlujo
                    ? gestor.ListarSesiones().Single().EjecutarExecConFlujoAsync("echo dos", null, recibido, static _ => { }, TimeSpan.FromSeconds(30), null, cancelacion.Token).WaitAsync(EsperasPrueba.LimiteShell)
                    : gestor.EjecutarExecAsync(destino, "echo dos", TimeSpan.FromSeconds(30), cancelacion.Token).WaitAsync(EsperasPrueba.LimiteShell));
            }
            finally
            {
                AperturaCanal.EsperaPrueba.Value = null;
            }

            int rechazos = Contar("no more sessions") - rechazosAntes;
            await File.WriteAllTextAsync(testigo, string.Empty);
            ResultadoCanalExec uno = await abierto.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = isTokenDeLaLlamada.Should().BeTrue("a la espera le llega el token de la llamada");
            _ = error.Should().BeAssignableTo<OperationCanceledException>();
            _ = rechazos.Should().Be(2, "la apertura de la llamada y el reintento inmediato; la espera siguiente se canceló");
            _ = Encoding.UTF8.GetString(uno.Salida.Span).Should().Be("uno\n");
        }

        // Un gestor de sesiones que se conecta al sshd a través del proxy (con la clave del host guardada para el puerto del
        // proxy) y el shell ya abierto: ocupa una de las dos sesiones.
        private async Task<(GestorSesiones Gestor, string Destino)> AbrirConShellAsync(ProxyRetenedor proxy)
        {
            string knownHosts = Path.Combine(_sshd.Directorio, $"known_hosts_proxy_{Guid.NewGuid():N}");
            string[] lineas = await File.ReadAllLinesAsync(_sshd.Sshd.RutaKnownHosts);
            await File.WriteAllLinesAsync(knownHosts, lineas.Select(l => l.Replace($"]:{_sshd.Sshd.Puerto} ", $"]:{proxy.Puerto} ", StringComparison.Ordinal)));
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones, knownHosts), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            string destino = $"{_sshd.Sshd.Usuario}@127.0.0.1:{proxy.Puerto}";
            try
            {
                _ = await new HerramientasSsh(gestor, opciones).EjecutarAsync(destino, "true", esperarSegundos: 30).ComoComando();
                return (gestor, destino);
            }
            catch
            {
                await gestor.DisposeAsync();
                throw;
            }
        }

        private int Contar(string texto) => File.ReadLines(_sshd.Sshd.RutaLog).Count(l => l.Contains(texto, StringComparison.Ordinal));
    }
}
