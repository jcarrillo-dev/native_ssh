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
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Herramientas.Exec
{
    // ssh_exec cuya sesión no llegó a conectarse y la descarta un ssh_disconnect antes de enviarle el comando: dice lo mismo que
    // ssh_set_cwd en ese caso (SesionShell.MensajeDescartadaSinConectar), que no se envió nada y que se puede repetir, por
    // cualquiera de los sitios en que la petición termina sin enviarse: rechazada al encolarla porque su sesión ya no es la del
    // destino, rechazada por la cola de la sesión que se cierra, tomada por la cola mientras se conectaba, o encolada detrás de
    // otra. Antes cada sitio daba su propio aviso («se cerró o cambió…», «está cerrada; vuelve a lanzar…», «La sesión se cerró
    // antes de enviar el comando…», «…antes de ejecutar el comando.»), que llamaba «cerrada» a una sesión que no llegó a
    // conectarse. Los controles: con la sesión conectada, el cierre de native_ssh o el destino cambiado, el aviso es el de antes.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Los gestores se liberan en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class ExecSesionDescartadaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Destino = "ana@uno";
        private const string Descartada = "No se ha hecho: un ssh_disconnect de ana@uno:22 descartó la sesión de esta llamada antes de que terminara de conectarse, así que no se ha enviado nada. Repite la llamada si aún la quieres: irá a una conexión nueva, en $HOME.";
        private readonly FabricaFalsa _fabrica = new(comando => new RespuestaFalsa($"eco:{comando}\n", 0));
        private readonly List<GestorSesiones> _gestores = [];

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            foreach (GestorSesiones gestor in _gestores)
                await gestor.DisposeAsync();
        }

        private static OpcionesNativeSsh Opciones() => new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };

        private GestorSesiones NuevoGestor(OpcionesNativeSsh opciones, IResolutorDestino? resolutor = null)
        {
            GestorSesiones gestor = resolutor is null
                ? new(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance)
                : new(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            _gestores.Add(gestor);
            return gestor;
        }

        // ssh_disconnect del destino, lanzado sin esperarlo, y hasta que la sesión está cerrada (lo primero de su cierre): desde un
        // gancho síncrono de producción, que no puede esperar el cierre entero (que espera a lo que corta).
        private static Task CerrarYEsperar(GestorSesiones gestor, string destino = Destino)
        {
            SesionShell sesion = gestor.ListarSesiones().Single();
            Task desconexion = gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino(destino));
            // Hasta que el cierre canceló su token, no solo hasta la marca: SesionShell.CerrarAsync pone IsCerrada y después
            // cancela, y lo que el bucle decide entre las dos (enviar la orden que ya tomó) aún no ve el cierre: la orden se
            // enviaba y la sesión se cerraba con ella en marcha («se cerró durante la ejecución», no el aviso de lo no enviado).
            EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada && sesion.TokenCierre.IsCancellationRequested, EsperasPrueba.LimiteShell).GetAwaiter().GetResult();
            return desconexion;
        }

        // Rechazada al encolarla: entre atarse a su sesión (aún sin conectar) y encolar el comando, un ssh_disconnect la descarta.
        [Fact]
        public async Task Rechazada_LaDescartaUnDisconnectAntesDeEncolar_DiceQueNoSeEnvioYQueSePuedeRepetir()
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones();
            GestorSesiones gestor = NuevoGestor(opciones);
            Task? desconexion = null;
            HerramientasSsh h = new(gestor, opciones) { TrasEsperarCambiosDirectorioPrueba = () => desconexion = CerrarYEsperar(gestor) };

            // Act
            ResultadoComando r = await h.EjecutarAsync(Destino, "echo nunca", esperarSegundos: 10).ComoComando();
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = r.Aviso.Should().Be(Descartada);
            _ = _fabrica.Conexiones.Should().Be(0, "la sesión no llegó a conectarse");
        }

        // Rechazada por la cola de la sesión: ya encolándose, la sesión se cierra (descartada) y la cola no la admite.
        [Fact]
        public async Task CerradaAlEncolar_LaColaNoLaAdmite_DiceQueNoSeEnvioYQueSePuedeRepetir()
        {
            // Arrange
            GestorSesiones? gestor = null;
            Task? desconexion = null;
            OpcionesNativeSsh opciones = Opciones() with
            {
                AntesDeRegistrarPeticionPrueba = peticion =>
                {
                    if (peticion.Comando == "echo nunca")
                        desconexion = CerrarYEsperar(gestor!);
                }
            };
            gestor = NuevoGestor(opciones);
            HerramientasSsh h = new(gestor, opciones);

            // Act
            ResultadoComando r = await h.EjecutarAsync(Destino, "echo nunca", esperarSegundos: 10).ComoComando();
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = r.Aviso.Should().Be(Descartada);
            _ = _fabrica.Conexiones.Should().Be(0, "la sesión no llegó a conectarse");
        }

        // Tomada por la cola mientras se conectaba (la conexión retenida) y otra encolada detrás: un ssh_disconnect descarta la
        // sesión; las dos terminan sin enviarse, con el mismo aviso.
        [Fact]
        public async Task Conectando_LaDescartaUnDisconnect_LaTomadaYLaDeDetrasDicenQueNoSeEnvio()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0, 1);
            _fabrica.BloqueoConexion = bloqueo;
            OpcionesNativeSsh opciones = Opciones();
            GestorSesiones gestor = NuevoGestor(opciones);
            HerramientasSsh h = new(gestor, opciones);
            ResultadoComando tomada = await h.EjecutarAsync(Destino, "echo primera", esperarSegundos: 0).ComoComando();
            ResultadoComando detras = await h.EjecutarAsync(Destino, "echo segunda", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.ConexionesRetenidas == 1, EsperasPrueba.LimiteShell);

            // Act
            _ = await gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino(Destino)).WaitAsync(EsperasPrueba.LimiteShell);
            ResultadoComando finTomada = await h.LeerSalidaAsync(tomada.Id, esperarSegundos: 10).ComoComando();
            ResultadoComando finDetras = await h.LeerSalidaAsync(detras.Id, esperarSegundos: 10).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = finTomada.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = finTomada.Aviso.Should().Be(Descartada);
            _ = finDetras.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = finDetras.Aviso.Should().Be(Descartada);
        }

        // Control: con la conexión a medias, si la cierra el cierre de native_ssh (no un ssh_disconnect), no dice que la descartó un
        // ssh_disconnect: el aviso de antes.
        [Fact]
        public async Task Conectando_LaCierraElCierreDeNativeSsh_NoDiceQueFueUnDisconnect()
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0, 1);
            _fabrica.BloqueoConexion = bloqueo;
            OpcionesNativeSsh opciones = Opciones();
            GestorSesiones gestor = NuevoGestor(opciones);
            HerramientasSsh h = new(gestor, opciones);
            ResultadoComando tomada = await h.EjecutarAsync(Destino, "echo primera", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.ConexionesRetenidas == 1, EsperasPrueba.LimiteShell);
            Peticion peticion = gestor.BuscarPeticion(tomada.Id);

            // Act
            await Task.Run(() => gestor.DisposeAsync().AsTask()).WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = peticion.Aviso.Should().Be(SesionShell.AvisoNoEnviadaPorCierre);
        }

        // Control: la sesión ya conectada, y la cola tiene el comando tomado y aún sin enviar cuando un ssh_disconnect la cierra:
        // no es una sesión descartada, y el aviso es el de antes (el comando no llegó al servidor y se puede repetir).
        [Fact]
        public async Task Conectada_TomadaSinEnviar_ElAvisoEsElDeAntes()
        {
            // Arrange
            GestorSesiones? gestor = null;
            Task? desconexion = null;
            OpcionesNativeSsh opciones = Opciones() with
            {
                TrasTomarPeticionPrueba = peticion =>
                {
                    if (peticion.Comando == "echo nunca")
                        desconexion = CerrarYEsperar(gestor!);
                    return Task.CompletedTask;
                }
            };
            gestor = NuevoGestor(opciones);
            HerramientasSsh h = new(gestor, opciones);
            _ = await h.EjecutarAsync(Destino, "true", esperarSegundos: 10).ComoComando();

            // Act
            ResultadoComando r = await h.EjecutarAsync(Destino, "echo nunca", esperarSegundos: 10).ComoComando();
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = r.Aviso.Should().Be(SesionShell.AvisoNoEnviadaPorCierre);
        }

        // Control: la sesión ya conectada, rechazada al encolar porque un ssh_disconnect la cerró: el aviso de antes.
        [Fact]
        public async Task Conectada_RechazadaAlEncolar_ElAvisoEsElDeAntes()
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones();
            GestorSesiones gestor = NuevoGestor(opciones);
            _ = await new HerramientasSsh(gestor, opciones).EjecutarAsync(Destino, "true", esperarSegundos: 10).ComoComando();
            Task? desconexion = null;
            HerramientasSsh h = new(gestor, opciones) { TrasEsperarCambiosDirectorioPrueba = () => desconexion = CerrarYEsperar(gestor) };

            // Act
            ResultadoComando r = await h.EjecutarAsync(Destino, "echo nunca", esperarSegundos: 10).ComoComando();
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = r.Aviso.Should().Be(SesionShell.AvisoLlamadaSinSesion("ana@uno:22"));
        }

        // m1 lleva a ana@uno:22 con una clave; con 'isCambiada', a otra (la configuración de ssh cambió).
        private sealed class ResolutorQueCambia : IResolutorDestino
        {
            public bool IsCambiada { get; set; }

            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) =>
                destino.Servidor == "m1" ? DestinoSsh.Resuelto("ana", "uno", 22, [IsCambiada ? "/claves/m-nueva" : "/claves/m"], "m1") : destino;

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => servidor == "m1" ? "uno" : null;
        }

        // Control: sin conectar, entre atarse y encolar el destino pasa a llevar a otra conexión (la sesión no se cierra): no es
        // una sesión descartada por un ssh_disconnect, y el aviso es el de antes.
        [Fact]
        public async Task SinConectar_ElDestinoCambia_ElAvisoEsElDeAntes()
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones();
            ResolutorQueCambia resolutor = new();
            GestorSesiones gestor = NuevoGestor(opciones, resolutor);
            HerramientasSsh h = new(gestor, opciones) { TrasEsperarCambiosDirectorioPrueba = () => resolutor.IsCambiada = true };

            // Act
            ResultadoComando r = await h.EjecutarAsync("m1", "echo nunca", esperarSegundos: 10).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = r.Aviso.Should().StartWith("No se ha enviado: la sesión con ana@uno:22 en la que empezó la llamada se cerró o cambió");
            _ = gestor.ListarSesiones().Should().OnlyContain(s => !s.IsCerrada, "precondición: la sesión de la llamada no se cerró");
        }

        // Las herramientas que escriben, con la sesión descartada al encolar (la escritura, y la lectura previa del reemplazo): el
        // error es el texto de la sesión descartada solo, como en ssh_set_cwd y ssh_exec. Antes iba detrás del genérico de lo no
        // enviado, que daba causas que no pasaron («no se pudo abrir —conexión, inicio de sesión o inicialización—»).
        [Theory]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_replace_file_content")]
        public async Task Escrituras_CerradaAlEncolar_ElErrorCitaLaSesionDescartada(string herramienta)
        {
            // Arrange
            GestorSesiones? gestor = null;
            Task? desconexion = null;
            OpcionesNativeSsh opciones = Opciones() with
            {
                AntesDeRegistrarPeticionPrueba = _ => desconexion ??= CerrarYEsperar(gestor!)
            };
            gestor = NuevoGestor(opciones);
            HerramientasSsh h = new(gestor, opciones);

            // Act
            Exception? error = herramienta == "ssh_write_file"
                ? await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, "/srv/escrito.txt", "hola\n", overwrite: true))
                : await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(Destino, "/srv/escrito.txt", "hola", "adios"));
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);
            salida.WriteLine($"{herramienta}: {error?.Message}");

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>();
            _ = error?.Message.Should().Be(Descartada);
            _ = error?.InnerException.Should().BeOfType<OtraSesionException>();
            _ = _fabrica.Conexiones.Should().Be(0, "la sesión no llegó a conectarse");
        }

        // Una orden que entra en la cola justo cuando el bucle la ha vaciado y antes de que espere la siguiente, y la sesión (sin
        // conectar: la primera orden falló al conectar) la descarta un ssh_disconnect en esa ventana: la termina el vaciado del
        // bucle al cerrarse, con el aviso de la sesión descartada. El gancho de las pruebas (TrasVaciarColaPrueba) abre la ventana.
        [Fact]
        public async Task EnLaCola_EntraJustoAntesDelCierre_ElVaciadoDiceQueNoSeEnvio()
        {
            // Arrange
            _fabrica.ErrorAlConectar = new InvalidOperationException("sin red");
            GestorSesiones? gestor = null;
            HerramientasSsh? h = null;
            Task? desconexion = null;
            string? idDetras = null;
            int veces = 0;
            OpcionesNativeSsh opciones = Opciones() with
            {
                TrasVaciarColaPrueba = async () =>
                {
                    if (Interlocked.Increment(ref veces) != 1)
                        return;
                    idDetras = (await h!.EjecutarAsync(Destino, "echo detras", esperarSegundos: 0).ComoComando()).Id;
                    desconexion = CerrarYEsperar(gestor!);
                }
            };
            gestor = NuevoGestor(opciones);
            h = new HerramientasSsh(gestor, opciones);

            // Act: la primera orden falla al conectar (la sesión sigue abierta y sin conectar); tras ella, el gancho.
            ResultadoComando primera = await h.EjecutarAsync(Destino, "echo primera", esperarSegundos: 10).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => desconexion is not null, EsperasPrueba.LimiteShell);
            await desconexion!.WaitAsync(EsperasPrueba.LimiteShell);
            ResultadoComando detras = await h.LeerSalidaAsync(idDetras!, esperarSegundos: 10).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = primera.Estado.Should().Be(EstadoPeticionEnum.Error, "precondición: la primera falló al conectar");
            _ = detras.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = detras.Aviso.Should().Be(Descartada);
            _ = _fabrica.Conexiones.Should().Be(0);
        }
    }
}
