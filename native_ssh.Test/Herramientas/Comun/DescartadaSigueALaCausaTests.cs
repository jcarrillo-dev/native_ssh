using System.Diagnostics.CodeAnalysis;
using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using Renci.SshNet.Common;

namespace NativeSsh.Test.Herramientas.Comun
{
    // El texto de la sesión descartada (SesionShell.MensajeDescartadaSinConectar: «un ssh_disconnect … descartó la sesión de esta
    // llamada antes de que terminara de conectarse… Repite la llamada») sigue a la causa: sale solo si lo que la llamada pedía
    // terminó sin enviarse PORQUE un ssh_disconnect descartó su sesión, decidido cuando termina. Una petición que terminó antes
    // por otra causa (la conexión falló de verdad, sobre todo la clave del host; ssh_cancel) conserva su diagnóstico aunque un
    // ssh_disconnect descarte su sesión después, y lo mismo si la conexión falla de verdad con el corte ya hecho: el aviso de la
    // clave del host («Posible suplantación… Díselo al usuario») llega siempre. Y al revés: lo que terminó por el descarte da ese
    // texto en todos los caminos (las escrituras rechazadas al encolar, la apertura del shell para el $HOME, el atado, las
    // comprobaciones antes de cada paso y los canales aparte), no «se cerró o cambió» ni «está cerrada» de una sesión que no
    // llegó a conectarse.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed partial class DescartadaSigueALaCausaTests : IAsyncLifetime
    {
        private const string Destino = "ana@uno";
        private const string Descartada = "No se ha hecho: un ssh_disconnect de ana@uno:22 descartó la sesión de esta llamada antes de que terminara de conectarse, así que no se ha enviado nada. Repite la llamada si aún la quieres: irá a una conexión nueva, en $HOME.";
        private const string FraseDescartada = "descartó la sesión de esta llamada";
        private readonly OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
        private readonly FabricaFalsa _fabrica = new(comando => new RespuestaFalsa($"eco:{comando}\n", 0));
        private GestorSesiones _gestor = null!;

        // El rechazo de la clave del host tal como lo da la fábrica de conexiones.
        private static readonly string Suplantacion = FabricaConexionSsh.DescribirRechazo(DestinoSsh.Resuelto("ana", "uno", DestinoSsh.PuertoPorDefecto, identidades: null, alias: null), ResultadoHostEnum.ClaveDistinta, "ssh-ed25519", "AAAAhuellaDePrueba", ["/prueba/known_hosts"]);

        public Task InitializeAsync()
        {
            _gestor = NuevoGestor(_fabrica);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        private GestorSesiones NuevoGestor(IFabricaConexion fabrica) =>
            new(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);

        private async Task Desconectar() => _ = await _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino)).ConfigureAwait(false);

        // La herramienta por su nombre, con argumentos fijos (rutas absolutas), y el texto de su error (o de su aviso, ssh_exec).
        private static async Task<string> LlamarAsync(HerramientasSsh h, string herramienta)
        {
            switch (herramienta)
            {
                case "ssh_exec":
                    ResultadoComando r = await h.EjecutarAsync(Destino, "echo nunca", esperarSegundos: 10).ComoComando();
                    return r.Aviso ?? string.Empty;
                case "ssh_set_cwd":
                    return (await Record.ExceptionAsync(() => h.FijarDirectorioAsync(Destino, "/var/www/proyecto")))?.Message ?? "SIN ERROR";
                case "ssh_write_file":
                    return (await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, "/tmp/nunca.txt", "hola")))?.Message ?? "SIN ERROR";
                case "ssh_replace_file_content":
                    return (await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(Destino, "/tmp/nunca.txt", "a", "b")))?.Message ?? "SIN ERROR";
                default:
                    throw new ArgumentOutOfRangeException(nameof(herramienta), herramienta, null);
            }
        }

        // La petición terminó por el fallo de la conexión (la clave del host distinta) y un ssh_disconnect descarta la sesión
        // después, antes de que la herramienta mire cómo terminó: el error es el de la conexión, con su aviso, no el de la
        // descartada («Repite la llamada»).
        [Theory]
        [InlineData("ssh_set_cwd")]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_replace_file_content")]
        public async Task TerminadaPorElFalloDeLaConexion_UnDisconnectLaDescartaDespues_ElErrorEsElDeLaConexion(string herramienta)
        {
            // Arrange
            _fabrica.ErrorAlConectar = new NativeSshException(Suplantacion);
            HerramientasSsh h = new(_gestor, _opciones) { TrasFinalizarHerramientaPrueba = _ => Desconectar() };

            // Act
            string texto = await LlamarAsync(h, herramienta);

            // Assert
            using AssertionScope condiciones = new();
            _ = texto.Should().Contain("Posible suplantación: no se ha conectado. Díselo al usuario", "la petición terminó por la clave del host, antes del descarte");
            _ = texto.Should().NotContain(FraseDescartada);
            _ = _gestor.ListarSesiones().Should().BeEmpty("precondición: el ssh_disconnect descartó la sesión");
        }

        // La otra ventana: el ssh_disconnect descarta la sesión mientras se conecta y la conexión falla después por la clave del
        // host: el corte ya estaba hecho, pero la petición termina por ese fallo, y su aviso llega. El error, como el de la fábrica
        // de conexiones, lleva dentro el de SSH.NET.
        [Theory]
        [InlineData("ssh_exec")]
        [InlineData("ssh_set_cwd")]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_replace_file_content")]
        public async Task ConectandoLaDescartaUnDisconnectYLaConexionFallaDespues_ElErrorEsElDeLaConexion(string herramienta)
        {
            // Arrange
            Task? desconexion = null;
            FabricaQueFallaTrasDescartar fabrica = new(async () =>
            {
                SesionShell sesion = _gestor.ListarSesiones().Single();
                desconexion = _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino));
                await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada, EsperasPrueba.LimiteShell).ConfigureAwait(false);
            }, new NativeSshException(Suplantacion, new SshConnectionException("Key exchange negotiation failed.")));
            await _gestor.DisposeAsync();
            _gestor = NuevoGestor(fabrica);
            HerramientasSsh h = new(_gestor, _opciones);

            // Act
            string texto = await LlamarAsync(h, herramienta);
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = texto.Should().Contain("Posible suplantación: no se ha conectado. Díselo al usuario", "la conexión falló por la clave del host");
            _ = texto.Should().NotContain(FraseDescartada);
        }

        // En los canales aparte (una lectura por canal exec, una transferencia por sftp): el ssh_disconnect descarta la sesión
        // mientras su conexión se hace y la conexión falla después por la clave del host. El error es el de la conexión, con su
        // aviso, no el de la sesión descartada ni el de la sesión cerrada durante la operación (los dos dicen que se repita).
        [Theory]
        [InlineData("exec")]
        [InlineData("sftp")]
        public async Task CanalAparte_ConectandoLaDescartaUnDisconnectYLaConexionFallaDespues_ElErrorEsElDeLaConexion(string via)
        {
            // Arrange
            Task? desconexion = null;
            FabricaQueFallaTrasDescartar fabrica = new(async () =>
            {
                SesionShell sesion = _gestor.ListarSesiones().Single();
                desconexion = _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino));
                await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada, EsperasPrueba.LimiteShell).ConfigureAwait(false);
            }, new NativeSshException(Suplantacion, new SshConnectionException("Key exchange negotiation failed.")));
            await _gestor.DisposeAsync();
            _gestor = NuevoGestor(fabrica);
            SesionDeLlamada llamada = _gestor.Atar(_gestor.Entrar(Destino));

            // Act
            Exception? error = via == "exec"
                ? await Record.ExceptionAsync(() => llamada.Sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None))
                : await Record.ExceptionAsync(() => llamada.Sesion.UsarSftpAsync(null, _ => 0, CancellationToken.None));
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("Posible suplantación: no se ha conectado. Díselo al usuario", "la conexión falló por la clave del host")
                .And.NotContain(FraseDescartada)
                .And.NotContain("se cerró (ssh_disconnect)");
        }

        // Con un fallo real que no toca la red (sin credenciales, IsAntesDeLaRed, sin causa dentro): la sesión se descarta mientras
        // se conecta y la conexión falla después por eso. El error es el suyo, no el de la descartada.
        [Theory]
        [InlineData("ssh_exec")]
        [InlineData("ssh_set_cwd")]
        [InlineData("canal")]
        public async Task ConectandoLaDescartaUnDisconnectYFallaSinCredenciales_ElErrorEsElSuyo(string herramienta)
        {
            // Arrange
            Task? desconexion = null;
            FabricaQueFallaTrasDescartar fabrica = new(async () =>
            {
                SesionShell sesion = _gestor.ListarSesiones().Single();
                desconexion = _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino));
                await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada, EsperasPrueba.LimiteShell).ConfigureAwait(false);
            }, new NativeSshException("No hay credenciales para ana@uno:22: ninguna clave se pudo cargar y NATIVE_SSH_PASSWORD no está definida.") { IsAntesDeLaRed = true });
            await _gestor.DisposeAsync();
            _gestor = NuevoGestor(fabrica);

            // Act
            string texto;
            if (herramienta == "canal")
            {
                SesionDeLlamada llamada = _gestor.Atar(_gestor.Entrar(Destino));
                texto = (await Record.ExceptionAsync(() => llamada.Sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None)))?.Message ?? "SIN ERROR";
            }
            else
                texto = await LlamarAsync(new HerramientasSsh(_gestor, _opciones), herramienta);
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = texto.Should().Contain("No hay credenciales para ana@uno:22").And.NotContain(FraseDescartada).And.NotContain("se cerró (ssh_disconnect)");
        }

        // La conexión retenida por el limitador no toca la red (IsAntesDeLaRed) y es el fallo del propio intento de conexión: lleva
        // la marca que lo distingue de lo que corta el propio cierre (IsFalloAlConectar, SesionShell.IsFalloRealDeLaConexion).
        [Fact]
        public async Task Retenida_LlevaLaMarcaDeFalloSinRed()
        {
            // Arrange: una conexión por ventana, ya usada; cae, y la siguiente se retiene.
            OpcionesNativeSsh opciones = _opciones with { MaxConexionesPorVentana = 1 };
            await _gestor.DisposeAsync();
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            SesionDeLlamada llamada = _gestor.Atar(_gestor.Entrar(Destino));
            _ = await Record.ExceptionAsync(() => llamada.Sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None));
            _fabrica.Ultima!.Caer();

            // Act
            Exception? error = await Record.ExceptionAsync(() => llamada.Sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None));

            // Assert
            using AssertionScope condiciones = new();
            _ = _fabrica.Conexiones.Should().Be(1, "precondición: la segunda no llegó a la fábrica");
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("retenida localmente");
            _ = ((NativeSshException)error!).IsAntesDeLaRed.Should().BeTrue();
            _ = ((NativeSshException)error!).IsFalloAlConectar.Should().BeTrue();
            _ = SesionShell.IsFalloRealDeLaConexion(error!).Should().BeTrue();
        }

        // En una reconexión (la sesión ya se conectó, su conexión cayó): la orden siguiente reconecta, el ssh_disconnect cierra la
        // sesión mientras tanto y la conexión falla después por la clave del host. El error es el de la conexión, no el del cierre.
        [Fact]
        public async Task ReconectandoLaCierraUnDisconnectYLaConexionFallaDespues_ElErrorEsElDeLaConexion()
        {
            // Arrange: la primera conexión, de verdad (falsa); la segunda falla tras el corte.
            Task? desconexion = null;
            FabricaQueFallaTrasDescartar fabrica = new(async () =>
            {
                SesionShell sesion = _gestor.ListarSesiones().Single();
                desconexion = _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino));
                await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada, EsperasPrueba.LimiteShell).ConfigureAwait(false);
            }, new NativeSshException(Suplantacion, new SshConnectionException("Key exchange negotiation failed.")), primeras: _fabrica, cuantasPrimeras: 1);
            await _gestor.DisposeAsync();
            _gestor = NuevoGestor(fabrica);
            HerramientasSsh h = new(_gestor, _opciones);
            ResultadoComando primero = await h.EjecutarAsync(Destino, "true", esperarSegundos: 10).ComoComando();
            _fabrica.Ultima!.Caer();

            // Act
            string texto = await LlamarAsync(h, "ssh_exec");
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.Completado, "precondición: la sesión se conectó");
            _ = texto.Should().Contain("Posible suplantación: no se ha conectado. Díselo al usuario").And.NotContain("La sesión se cerró antes de enviar el comando");
        }

        // Lo que falla al abrir el shell, ya hecha la conexión, cuando un ssh_disconnect cierra la sesión: es del cierre (el
        // comando no se envió y se puede repetir), no un fallo real de la conexión con su diagnóstico, aunque salga envuelto con su
        // causa («Se perdió la conexión SSH… mientras se abría el shell»). Con la conexión hecha por esta orden y con la que ya
        // estaba viva. El cierre llega justo tras fallar la apertura (OpcionesNativeSsh.TrasFallarAperturaShellPrueba): si llegara
        // antes, ganaría la cancelación y no se vería a qué se atribuye el fallo.
        [Theory]
        [InlineData("conecta_esta_orden")]
        [InlineData("conexion_ya_viva")]
        public async Task ConexionHechaYElCierreLlegaTrasFallarLaAperturaDelShell_ElAvisoEsElDelCierre(string caso)
        {
            // Arrange
            Task? desconexion = null;
            OpcionesNativeSsh opciones = _opciones with
            {
                TrasFallarAperturaShellPrueba = async () =>
                {
                    SesionShell sesion = _gestor.ListarSesiones().Single();
                    desconexion = _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino));
                    await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada && sesion.TokenCierre.IsCancellationRequested, EsperasPrueba.LimiteShell).ConfigureAwait(false);
                }
            };
            await _gestor.DisposeAsync();
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            if (caso == "conexion_ya_viva")
            {
                // La conexión, por un canal aparte (sin abrir el shell); la apertura del shell que sigue cae a mitad.
                SesionDeLlamada llamada = _gestor.Atar(_gestor.Entrar(Destino));
                _ = await llamada.Sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None);
                _fabrica.Ultima!.CaerAlAbrirShell();
            }
            else
            {
                _fabrica.AlContarConexion = () => _fabrica.Ultima!.CaerAlAbrirShell();
            }

            // Act
            ResultadoComando r = await h.EjecutarAsync(Destino, "echo nunca", esperarSegundos: 10).ComoComando();
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = _fabrica.Conexiones.Should().Be(1, "precondición: una sola conexión, hecha antes de abrir el shell");
            _ = _fabrica.Ultima!.AperturasShell.Should().Be(1, "precondición: la apertura del shell se pidió y falló");
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = r.Aviso.Should().Be(SesionShell.AvisoNoEnviadaPorCierre, "el fallo lo provocó el cierre, con la conexión ya hecha");
        }

        // Con ssh_cancel: la petición se canceló mientras se conectaba y un ssh_disconnect descarta la sesión después: el error
        // dice que se canceló, no que la descartó el ssh_disconnect.
        [Fact]
        public async Task CanceladaMientrasSeConectaba_UnDisconnectLaDescartaDespues_ElErrorDiceQueSeCancelo()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0, 1);
            _fabrica.BloqueoConexion = bloqueo;
            HerramientasSsh h = new(_gestor, _opciones) { TrasFinalizarHerramientaPrueba = _ => Desconectar() };
            Task<string> cwd = LlamarAsync(h, "ssh_set_cwd");
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.ConexionesRetenidas == 1, EsperasPrueba.LimiteShell);
            Peticion peticion = _gestor.ListarPeticiones().Single();

            // Act
            _ = await h.CancelarAsync(peticion.IdTexto);
            string texto = await cwd.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = texto.Should().Contain("Cancelado", "la petición la canceló ssh_cancel");
            _ = texto.Should().NotContain(FraseDescartada);
            _ = _gestor.ListarSesiones().Should().BeEmpty("precondición: el ssh_disconnect descartó la sesión");
        }

        // Con vaciarCola: un ssh_reset_shell con vaciarCola=true para la petición mientras se conectaba y un ssh_disconnect
        // descarta la sesión después: el error dice que no se completó (la paró el reset), no que la descartó el ssh_disconnect.
        [Fact]
        public async Task ParadaPorVaciarColaMientrasSeConectaba_UnDisconnectLaDescartaDespues_NoDiceQueLaDescarto()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0, 1);
            _fabrica.BloqueoConexion = bloqueo;
            HerramientasSsh h = new(_gestor, _opciones) { TrasFinalizarHerramientaPrueba = _ => Desconectar() };
            Task<string> cwd = LlamarAsync(h, "ssh_set_cwd");
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.ConexionesRetenidas == 1, EsperasPrueba.LimiteShell);
            Peticion peticion = _gestor.ListarPeticiones().Single();

            // Act
            _ = h.ReiniciarShell(Destino, vaciarCola: true);
            string texto = await cwd.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = peticion.IsParadaPorVaciarCola.Should().BeTrue("precondición: la paró el reset");
            _ = texto.Should().Contain("Cancelado").And.NotContain(FraseDescartada);
            _ = _gestor.ListarSesiones().Should().BeEmpty("precondición: el ssh_disconnect descartó la sesión");
        }

        // La clase, al revés: lo que terminó sin enviarse porque un ssh_disconnect descartó su sesión da el texto de la descartada
        // en todos los caminos. Las escrituras con la sesión ya descartada al pedir su orden: con ruta relativa o con '~', la
        // apertura del shell para el $HOME; ssh_replace_file_content, su lectura previa. Antes daban «se cerró o cambió… Repite
        // la llamada con la ruta '<la relativa, sin resolver>'».
        [Theory]
        [InlineData("relativa.txt")]
        [InlineData("~/con_tilde.txt")]
        public async Task Escritura_LaDescartaUnDisconnectAntesDeAbrirElShellParaElHome_DiceQueLaDescarto(string ruta)
        {
            // Arrange
            HerramientasSsh h = new(_gestor, _opciones) { AntesDeAbrirShellParaElHomePrueba = Desconectar };

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, ruta, "hola"));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(Descartada);
            _ = error?.InnerException.Should().BeOfType<OtraSesionException>();
            _ = _fabrica.Conexiones.Should().Be(0, "la sesión no llegó a conectarse");
        }

        [Fact]
        public async Task Reemplazo_LaDescartaUnDisconnectAntesDeLaLectura_DiceQueLaDescarto()
        {
            // Arrange
            HerramientasSsh h = new(_gestor, _opciones) { AntesDeEncolarReemplazoPrueba = fase => fase == "lectura" ? Desconectar() : Task.CompletedTask };

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(Destino, "/tmp/nunca.txt", "a", "b"));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(Descartada);
            _ = error?.InnerException.Should().BeOfType<OtraSesionException>();
            _ = _fabrica.Conexiones.Should().Be(0, "la sesión no llegó a conectarse");
        }

        // El atado: la sesión que había al entrar no llegó a conectarse y la descarta un ssh_disconnect antes de atarse.
        [Fact]
        public async Task Atar_LaQueHabiaAlEntrarLaDescartaUnDisconnect_DiceQueLaDescarto()
        {
            // Arrange: una sesión sin conectar (la prepara ssh_reset_shell con sinPerfil).
            HerramientasSsh h = new(_gestor, _opciones);
            _ = h.ReiniciarShell(Destino, sinPerfil: true).IsHecho.Should().BeTrue();
            DestinoDeLlamada entrada = _gestor.Entrar(Destino);
            await Desconectar();

            // Act
            Exception? error = Record.Exception(() => _gestor.Atar(entrada));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(Descartada);
            _ = error?.InnerException.Should().BeOfType<OtraSesionException>();
        }

        // Antes de cada paso (ExigirVigente) y en un canal aparte de la sesión descartada (una lectura, un borrado, una transferencia
        // por sftp): el mismo texto.
        [Fact]
        public async Task PasoYCanalAparte_ConLaSesionDescartada_DicenQueLaDescarto()
        {
            // Arrange: la llamada atada a una sesión que no llegó a conectarse; un ssh_disconnect la descarta.
            SesionDeLlamada llamada = _gestor.Atar(_gestor.Entrar(Destino));
            await Desconectar();

            // Act
            Exception? paso = Record.Exception(() => _gestor.ExigirVigente(llamada));
            Exception? canal = await Record.ExceptionAsync(() => llamada.Sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None));
            Exception? sftp = await Record.ExceptionAsync(() => llamada.Sesion.UsarSftpAsync(null, _ => 0, CancellationToken.None));
            string durante = llamada.Sesion.MensajeCerradaDuranteLaOperacion;

            // Assert
            using AssertionScope condiciones = new();
            _ = paso.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(Descartada);
            _ = canal.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(Descartada);
            _ = sftp.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(Descartada);
            _ = durante.Should().Be(Descartada);
            _ = _fabrica.Conexiones.Should().Be(0, "la sesión no llegó a conectarse");
        }

        // Una transferencia por sftp en una sesión que no llegó a conectarse, cortada mientras se conecta por el ssh_disconnect que
        // la descarta: el texto de la descartada (antes, «…se cerró (ssh_disconnect) durante la transferencia.»).
        [Fact]
        public async Task Sftp_LaDescartaUnDisconnectMientrasSeConecta_DiceQueLaDescarto()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0, 1);
            _fabrica.BloqueoConexion = bloqueo;
            SesionDeLlamada llamada = _gestor.Atar(_gestor.Entrar(Destino));
            Task<int> sftp = llamada.Sesion.UsarSftpAsync(null, _ => 0, CancellationToken.None);
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.ConexionesRetenidas == 1, EsperasPrueba.LimiteShell);

            // Act
            await Desconectar();
            Exception? error = await Record.ExceptionAsync(() => sftp.WaitAsync(EsperasPrueba.LimiteShell));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(Descartada);
            _ = _fabrica.Conexiones.Should().Be(0, "la sesión no llegó a conectarse");
        }

        // Un canal aparte con la instantánea de la sesión de la llamada, que no llegó a conectarse y descartó un ssh_disconnect,
        // pedido en la sesión que hay ahora: el texto de la descartada, la causa (antes, «se cerró o cambió…»).
        [Fact]
        public async Task CanalConLaInstantaneaDeLaDescartada_DiceQueLaDescarto()
        {
            // Arrange
            SesionDeLlamada llamada = _gestor.Atar(_gestor.Entrar(Destino));
            InstantaneaDirectorio instantanea = llamada.Sesion.TomarInstantaneaDirectorio();
            await Desconectar();
            SesionShell ahora = _gestor.Atar(_gestor.Entrar(Destino)).Sesion;

            // Act
            Exception? error = await Record.ExceptionAsync(() => ahora.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None, instantanea: instantanea));

            // Assert
            using AssertionScope condiciones = new();
            _ = ahora.Should().NotBeSameAs(llamada.Sesion, "precondición: la de ahora es otra");
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(Descartada);
            _ = error?.InnerException.Should().BeOfType<OtraSesionException>();
        }

        // Control: con la sesión conectada antes, el paso dice lo de siempre (se cerró o cambió), sin «nada más» si la llamada no
        // había enviado nada: desde entonces no se ha enviado nada.
        [Fact]
        public async Task Paso_ConLaSesionConectadaYCerrada_DiceQueSeCerroYQueDesdeEntoncesNoSeEnvioNada()
        {
            // Arrange
            _ = await new HerramientasSsh(_gestor, _opciones).EjecutarAsync(Destino, "true", esperarSegundos: 10);
            SesionDeLlamada llamada = _gestor.Atar(_gestor.Entrar(Destino));
            await Desconectar();

            // Act
            Exception? paso = Record.Exception(() => _gestor.ExigirVigente(llamada));

            // Assert
            using AssertionScope condiciones = new();
            _ = paso.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha hecho: la sesión con ana@uno:22 en la que empezó la llamada se cerró o cambió").And.Contain("así que desde entonces no se ha enviado nada").And.NotContain("nada más").And.NotContain(FraseDescartada);
        }

        // Con la sesión conectada (por un canal aparte, sin abrir el shell ni medir su $HOME) que un ssh_disconnect cierra antes de
        // abrir el shell para resolver una ruta relativa: no es la descartada, y el error no cita la relativa como la ruta con que
        // repetir la llamada (no hay absoluta que dar).
        [Theory]
        [InlineData("relativa.txt")]
        [InlineData("~/con_tilde.txt")]
        public async Task Escritura_ConectadaSinHomeLaCierraUnDisconnectAntesDeAbrirElShell_NoCitaLaRutaSinResolver(string ruta)
        {
            // Arrange
            SesionDeLlamada previa = _gestor.Atar(_gestor.Entrar(Destino));
            _ = await Record.ExceptionAsync(() => previa.Sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None));
            _ = previa.Sesion.HasConectado.Should().BeTrue("precondición: la sesión se conectó");
            _ = previa.Sesion.HomeDeLaConexion.Should().BeNull("precondición: sin el $HOME medido");
            HerramientasSsh h = new(_gestor, _opciones) { AntesDeAbrirShellParaElHomePrueba = Desconectar };

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, ruta, "hola"));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith($"La escritura en '{ruta}' no se hizo y '{ruta}' no se ha modificado: la sesión con ana@uno:22 se cerró o cambió al empezar la llamada")
                .And.Contain("antes de medir el $HOME con que resolver la ruta")
                .And.NotContain("Repite la llamada con la ruta")
                .And.NotContain(FraseDescartada);
            _ = error?.InnerException.Should().BeOfType<OtraSesionException>();
        }

        // Una fábrica que, al conectar, hace lo que le dan (el ssh_disconnect que descarta la sesión) y después falla con 'error',
        // como la clave del host que se compara cuando el corte ya está hecho.
        // Con 'primeras', las 'cuantasPrimeras' primeras conexiones van a ella (de verdad, falsas) y las siguientes fallan así.
        private sealed class FabricaQueFallaTrasDescartar(Func<Task> antesDeFallar, Exception error, IFabricaConexion? primeras = null, int cuantasPrimeras = 0) : IFabricaConexion
        {
            private int _llamadas;

            // Las conexiones pedidas (las que fueron a 'primeras' y las que fallaron).
            public int Llamadas => Volatile.Read(ref _llamadas);

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken)
            {
                if (Interlocked.Increment(ref _llamadas) <= cuantasPrimeras && primeras is not null)
                    return await primeras.ConectarAsync(destino, cancellationToken).ConfigureAwait(false);
                await antesDeFallar().ConfigureAwait(false);
                throw error;
            }
        }
    }
}
