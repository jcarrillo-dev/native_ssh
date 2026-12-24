using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SetCwd
{
    // ssh_set_cwd cuya sesión cierra un ssh_disconnect después de atarse a ella y antes de enviarle nada. Si la sesión no llegó
    // a conectarse (la descartó), el error lo dice con su propio texto, como el de «cortada»: no da causas que no pasaron (que
    // no se pudo abrir la conexión, el inicio de sesión o la inicialización), no la llama «cerrada» y dice que se puede repetir.
    // Si estaba conectada, dice que no se envió nada y qué queda del directorio, por cualquiera de sus pasos (la apertura del
    // shell, la vuelta a $HOME o la validación de una ruta absoluta), con la sesión cerrada como causa (OtraSesionException);
    // antes, la vuelta a $HOME y la validación daban el texto genérico de lo no enviado («no se pudo abrir…»).
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class SetCwdSesionCerradaEnMedioTests : IAsyncLifetime
    {
        private const string Destino = "ana@uno";
        private const string Descartada = "No se ha hecho: un ssh_disconnect de ana@uno:22 descartó la sesión de esta llamada antes de que terminara de conectarse, así que no se ha enviado nada. Repite la llamada si aún la quieres: irá a una conexión nueva, en $HOME.";
        private readonly OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
        private readonly FabricaFalsa _fabrica = new(GuionDirectorio);
        private GestorSesiones _gestor = null!;

        public Task InitializeAsync()
        {
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        private async Task Desconectar() => _ = await _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino)).ConfigureAwait(false);

        // Las herramientas con el gancho que cierra la sesión en ssh_set_cwd: antes de abrir el shell para medir el directorio de
        // partida (con "" o una relativa sin él), o ya medido, antes de la orden de la ruta (la vuelta a $HOME o la validación).
        private HerramientasSsh ConCierre(bool isAntesDeAbrirElShell) => isAntesDeAbrirElShell
            ? new(_gestor, _opciones) { AntesDeAbrirShellParaElHomePrueba = Desconectar }
            : new(_gestor, _opciones) { AntesDeLaOrdenSetCwdPrueba = Desconectar };

        // Sin sesión: ssh_set_cwd crea la suya (sin conectar) al atarse y ssh_disconnect la descarta antes de enviarle nada.
        [Theory]
        [InlineData("", true)]
        [InlineData("sub", true)]
        [InlineData("/var/www/proyecto", false)]
        public async Task SinConectar_LaDescartaUnDisconnect_ElErrorTieneSuPropioTexto(string ruta, bool isAntesDeAbrirElShell)
        {
            // Arrange
            HerramientasSsh h = ConCierre(isAntesDeAbrirElShell);

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(Destino, ruta));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>();
            _ = error?.Message.Should().Be(Descartada);
            _ = error?.InnerException.Should().BeOfType<OtraSesionException>();
            _ = _fabrica.Conexiones.Should().Be(0, "la sesión no llegó a conectarse");
        }

        // Sin sesión, con la conexión a medias (retenida al conectar): ssh_disconnect la descarta igual y el error es el mismo.
        [Fact]
        public async Task SinConectar_ConLaConexionAMedias_ElErrorTieneSuPropioTexto()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0, 1);
            _fabrica.BloqueoConexion = bloqueo;
            HerramientasSsh h = new(_gestor, _opciones);
            Task<Exception?> cwd = Record.ExceptionAsync(() => h.FijarDirectorioAsync(Destino, "/var/www/proyecto"));
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.ConexionesRetenidas == 1, EsperasPrueba.LimiteShell);

            // Act
            _ = await _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino)).WaitAsync(EsperasPrueba.LimiteShell);
            Exception? error = await cwd.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(Descartada);
        }

        // Sin conectar, la orden se rechaza en la ventana entre que ssh_disconnect saca la sesión del gestor y su cierre la marca
        // cerrada: sigue siendo la sesión que descartó ese ssh_disconnect, con su texto. Antes, el texto se decidía por la sesión
        // cerrada y, en esa ventana, salía el de una sesión conectada que se cerró (medido por el binario: 3 de 180 turnos).
        [Fact]
        public async Task SinConectar_RechazadaAntesDeQueSuCierreEmpiece_ElErrorEsElDeLaDescartada()
        {
            // Arrange
            using ManualResetEventSlim enVentana = new(false);
            using ManualResetEventSlim soltarVentana = new(false);
            OpcionesNativeSsh opciones = _opciones with
            {
                TrasRetirarSesionesPrueba = () =>
                {
                    enVentana.Set();
                    _ = soltarVentana.Wait(EsperasPrueba.LimiteShell);
                }
            };
            await using GestorSesiones gestor = new(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            SesionShell? sesion = null;
            Task desconexion = Task.CompletedTask;
            HerramientasSsh h = new(gestor, opciones)
            {
                AntesDeLaOrdenSetCwdPrueba = () =>
                {
                    sesion = gestor.ListarSesiones().Single();
                    desconexion = Task.Run(() => gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino(Destino)));
                    _ = enVentana.Wait(EsperasPrueba.LimiteShell);
                    return Task.CompletedTask;
                }
            };

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(Destino, "/var/www/proyecto"));
            bool isCerradaAlFallar = sesion?.IsCerrada ?? true;
            soltarVentana.Set();
            await desconexion.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = isCerradaAlFallar.Should().BeFalse("precondición: la orden se rechazó con la sesión fuera del gestor y aún sin cerrar");
            _ = error.Should().BeOfType<NativeSshException>();
            _ = error?.Message.Should().Be(Descartada);
            _ = error?.InnerException.Should().BeOfType<OtraSesionException>();
        }

        // Sin conectar, con la conexión a medias, y la cierra el cierre de native_ssh (no un ssh_disconnect): el error no dice que la
        // descartó un ssh_disconnect.
        [Fact]
        public async Task SinConectar_LaCierraElCierreDeNativeSsh_NoDiceQueFueUnDisconnect()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0, 1);
            _fabrica.BloqueoConexion = bloqueo;
            HerramientasSsh h = new(_gestor, _opciones);
            Task<Exception?> cwd = Record.ExceptionAsync(() => h.FijarDirectorioAsync(Destino, "/var/www/proyecto"));
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.ConexionesRetenidas == 1, EsperasPrueba.LimiteShell);

            // Act
            Task cierre = Task.Run(() => _gestor.DisposeAsync().AsTask());
            Exception? error = await cwd.WaitAsync(EsperasPrueba.LimiteShell);
            await cierre.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = error.Should().NotBeNull();
            _ = error!.Message.Should().NotContain("descartó la sesión de esta llamada", "la cerró el cierre de native_ssh, no un ssh_disconnect");
        }

        // Con la sesión conectada antes: cada paso dice que no se envió nada y qué queda, con la sesión cerrada como causa.
        [Theory]
        [InlineData("", "No se ha restablecido el directorio de trabajo: no se ha enviado nada. ")]
        [InlineData("/var/www/proyecto", "No se ha fijado el directorio de trabajo: no se ha enviado nada. ")]
        public async Task Conectada_LaCierraUnDisconnect_ElErrorDiceQueNoSeEnvioNada(string ruta, string inicio)
        {
            // Arrange
            _ = await new HerramientasSsh(_gestor, _opciones).EjecutarAsync(Destino, "true", esperarSegundos: 10);
            HerramientasSsh h = ConCierre(isAntesDeAbrirElShell: false);

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(Destino, ruta));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>();
            _ = error?.Message.Should().StartWith(inicio).And.NotContain("no se pudo abrir");
            _ = error?.InnerException.Should().BeOfType<OtraSesionException>();
        }

        // Con la sesión conectada, cerrada entre la validación y la fijación: la fijación no se envía (la validación, que no
        // cambia nada, sí se hizo), y el error lo dice así, con la sesión cerrada como causa.
        [Fact]
        public async Task Conectada_LaCierraUnDisconnectTrasValidar_ElErrorDiceQueLaFijacionNoSeEnvio()
        {
            // Arrange
            _ = await new HerramientasSsh(_gestor, _opciones).EjecutarAsync(Destino, "true", esperarSegundos: 10);
            HerramientasSsh h = new(_gestor, _opciones)
            {
                AntesDeEncolarFijacionPrueba = async () => _ = await _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino)).ConfigureAwait(false)
            };

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(Destino, "/var/www/proyecto"));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>();
            _ = error?.Message.Should().StartWith("No se ha fijado el directorio de trabajo: la sesión dejó de ser la del destino después de validarlo y la fijación no se envió").And.NotContain("no se pudo abrir");
            _ = error?.InnerException.Should().BeOfType<OtraSesionException>();
        }

        // El shell falso: la validación de ssh_set_cwd da el directorio marcado; lo demás, su eco.
        private static RespuestaFalsa GuionDirectorio(string comando)
        {
            const string Formato = "__NS_CWD_%s__ %s\\n' ";
            if (!comando.Contains("pwd -P", StringComparison.Ordinal))
                return comando == ConexionFalsa.ComandoFijacion ? new(string.Empty, 0) : new($"eco:{comando}\n", 0);

            int posicion = comando.IndexOf(Formato, StringComparison.Ordinal) + Formato.Length;
            string id = comando[posicion..(posicion + 32)];
            return new($"__NS_CWD_{id}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes("/var/www/proyecto"))}\n", 0);
        }
    }
}
