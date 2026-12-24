using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Integracion.Shell
{
    // ssh_reset_shell con sinPerfil=true (o vaciarCola=true) cruzado con otra llamada al mismo destino, con bash real (sshd local) y el cruce
    // colocado con el gancho de las opciones (OpcionesNativeSsh.ReinicioPrueba: entre tomar la sesión y aplicar el reinicio),
    // no con plazos. Lo que la respuesta promete es lo que hace el próximo comando: si dice SIN PERFIL, el próximo comando
    // no tiene el perfil; si dice que no se descartó ningún shell, el shell que otra llamada abrió en medio sigue (con lo que
    // exportó). Con un ssh_disconnect que cierra en medio la sesión que el reset ya tomó, cuenta el orden de llegada (el
    // instante de cada llamada, InstantesLlamadas): si el ssh_disconnect llegó antes, el reset reintenta con la sesión del
    // destino; si llegó después, el reset no crea ni reinicia ninguna después del corte, y lo de después va a una conexión
    // nueva con el perfil. En los dos casos la respuesta dice que la sesión que tomó la cerró ese ssh_disconnect (nunca que
    // no había sesión) y lo que hizo en ella (los guardados que borra, lo que quitó de su cola).
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ReinicioConcurrenteTests : IAsyncLifetime
    {
        // El shell de login de las pruebas exporta NS_LOGIN (un perfil): el sin perfil no lo tiene.
        private const string LoginConPerfil = "/bin/bash -c 'export NS_LOGIN=si; exec /bin/bash -l'";
        private const string Sonda = "echo \"perfil=${NS_LOGIN:-no} x=${NS_X:-no}\"";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_reinicioconc_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;

        // Lo que hace el gancho la primera vez que se dispara (después, nada: el reintento del reinicio no lo repite).
        private Action? _cruce;

        // Lo mismo con el reinicio ya aplicado a la sesión que tomó (OpcionesNativeSsh.TrasAplicarReinicioPrueba): lo que corta
        // ahí llega después de lo que el reset hizo en ella (borrar sus guardados, vaciar su cola).
        private Action? _cruceTrasAplicar;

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
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private HerramientasSsh Herramientas()
        {
            _sshd = new SshdPropio(string.Empty, LoginConPerfil);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with
            {
                PrefijoGuardado = Path.Combine(_directorio, "native_ssh"),
                ReinicioPrueba = () => Interlocked.Exchange(ref _cruce, null)?.Invoke(),
                TrasAplicarReinicioPrueba = () => Interlocked.Exchange(ref _cruceTrasAplicar, null)?.Invoke()
            };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        private string Destino => _sshd!.Sshd.Destino.Clave;

        // El ssh_disconnect del cruce, en un flujo propio (el gancho corre en el del reset, y su llegada no debe pasar al reset ni
        // volver de él): con 'llegada', con su instante (anterior al del reset si se creó antes de llamarlo); sin ella, con uno
        // nuevo, posterior al del reset.
        private void Cortar(ILlegadaLlamada? llegada) => Task.Run(async () =>
        {
            if (llegada is not null)
                InstantesLlamadas.FijarLlegada(llegada);
            _ = await _gestor!.DesconectarAsync(Destino);
        }).WaitAsync(EsperasPrueba.LimiteShell).GetAwaiter().GetResult();

        // ssh_disconnect por su herramienta, en un flujo propio, con la llegada 'llegada' (anterior a lo que se llamó después de
        // crearla): su respuesta, para ver lo que dice.
        private static ResultadoAccion DesconectarConLlegada(HerramientasSsh h, string destino, ILlegadaLlamada llegada) => Task.Run(async () =>
        {
            InstantesLlamadas.FijarLlegada(llegada);
            return await h.DesconectarAsync(destino);
        }).WaitAsync(EsperasPrueba.LimiteShell).GetAwaiter().GetResult();

        // La sesión con el perfil y una salida guardada (lo que el reset borra de ella).
        private async Task<HerramientasSsh> ConSesionYGuardadaAsync()
        {
            HerramientasSsh h = Herramientas();
            ResultadoComando antes = await h.EjecutarAsync(Destino, Sonda, esperarSegundos: 30).ComoComando();
            _ = antes.Salida.Should().Be("perfil=si x=no\n");
            ResultadoComando guardada = await h.EjecutarAsync(Destino, "echo guardada", esperarSegundos: 30, guardarSalida: true).ComoComando();
            _ = guardada.Estado.Should().Be(EstadoPeticionEnum.Completado);
            return h;
        }

        // El ssh_disconnect llegó antes que el reset (su llegada se crea antes de llamarlo) y corta cuando el reset ya tomó la
        // sesión: el reset reintenta con la del destino (no hay ninguna: la crea SIN PERFIL) y el próximo comando no tiene el
        // perfil. La respuesta no dice que no había sesión: dice que la que tomó la cerró un ssh_disconnect lanzado antes. (Aquí
        // el corte llega antes de aplicarlo, así que el reset no borra nada en ella: lo borra ese ssh_disconnect.)
        [Fact]
        public async Task SinPerfil_ElDisconnectLlegoAntesYCierraEnMedio_ReintentaYElProximoNoTieneElPerfil()
        {
            // Arrange
            HerramientasSsh h = await ConSesionYGuardadaAsync();
            LlegadaQueAnota delDisconnect = new();
            _cruce = () => Cortar(delDisconnect);

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, sinPerfil: true);
            ResultadoComando despues = await h.EjecutarAsync(Destino, Sonda, esperarSegundos: 30).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = _cruce.Should().BeNull("el cruce se disparó");
            _ = reinicio.IsHecho.Should().BeTrue(reinicio.Mensaje);
            _ = reinicio.Mensaje.Should().Contain("SIN PERFIL");
            _ = reinicio.Mensaje.Should().NotContain("No había sesión", "el reset tomó la sesión, que cerró el ssh_disconnect");
            _ = reinicio.Mensaje.Should().Contain("un ssh_disconnect lanzado antes que él la cerró mientras se aplicaba");
            _ = reinicio.Mensaje.Should().Contain("Ya no queda sesión con ese destino", "la que había la cerró ese ssh_disconnect: no es que no la hubiera");
            _ = despues.Salida.Should().Be("perfil=no x=no\n", $"la respuesta prometió SIN PERFIL: {reinicio.Mensaje}");
        }

        // El reset llegó antes que el ssh_disconnect que corta cuando ya tomó la sesión: no crea ninguna después del corte (ni
        // SIN PERFIL), lo dice, y lo de después abre una conexión nueva con el perfil.
        [Fact]
        public async Task SinPerfil_ElResetLlegoAntesYElDisconnectCierraEnMedio_NoCruzaElCorte()
        {
            // Arrange
            HerramientasSsh h = await ConSesionYGuardadaAsync();
            _cruce = () => Cortar(null);

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, sinPerfil: true);
            ResultadoComando despues = await h.EjecutarAsync(Destino, Sonda, esperarSegundos: 30).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = _cruce.Should().BeNull("el cruce se disparó");
            _ = reinicio.IsHecho.Should().BeFalse(reinicio.Mensaje);
            _ = reinicio.Mensaje.Should().NotContain("No había sesión", "el reset tomó la sesión, que cerró el ssh_disconnect");
            _ = reinicio.Mensaje.Should().Contain("un ssh_disconnect de " + Destino + " lanzado después la cerró mientras se aplicaba");
            _ = reinicio.Mensaje.Should().Contain("Lo de después va a la conexión de después del corte, con el shell de siempre (con el perfil: si aún lo quieres SIN PERFIL, repite ssh_reset_shell con sinPerfil=true).");
            _ = despues.Salida.Should().Be("perfil=si x=no\n", $"lo lanzado antes de un ssh_disconnect no deja SIN PERFIL lo de después: {reinicio.Mensaje}");
        }

        // Como el anterior, y lo de después del corte ya abrió su sesión (y exportó en su shell) cuando el reset vuelve: el reset
        // no la reinicia.
        [Fact]
        public async Task SinPerfil_ElResetLlegoAntesYLoDeDespuesYaAbrioSuSesion_NoLaReinicia()
        {
            // Arrange
            HerramientasSsh h = await ConSesionYGuardadaAsync();
            _cruce = () =>
            {
                Cortar(null);
                _ = h.EjecutarAsync(Destino, "export NS_X=vivo", esperarSegundos: 30).ComoComando().GetAwaiter().GetResult();
            };

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, sinPerfil: true);
            ResultadoComando despues = await h.EjecutarAsync(Destino, Sonda, esperarSegundos: 30).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = _cruce.Should().BeNull("el cruce se disparó");
            _ = reinicio.IsHecho.Should().BeFalse(reinicio.Mensaje);
            _ = reinicio.Mensaje.Should().Contain("lanzado después la cerró mientras se aplicaba");
            _ = reinicio.Mensaje.Should().NotContain("abrirá una conexión nueva", "lo de después del corte ya abrió la suya");
            _ = despues.Salida.Should().Be("perfil=si x=vivo\n", $"el shell que abrió lo de después del corte sigue, con su perfil: {reinicio.Mensaje}");
        }

        // Sin sinPerfil, los dos órdenes: la respuesta no dice que no había sesión cuando el reset tomó la que cerró el
        // ssh_disconnect.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SinSinPerfil_ConUnDisconnectQueCierraEnMedio_NoDiceQueNoHabiaSesion(bool isDisconnectAntes)
        {
            // Arrange
            HerramientasSsh h = await ConSesionYGuardadaAsync();
            LlegadaQueAnota? delDisconnect = isDisconnectAntes ? new() : null;
            _cruce = () => Cortar(delDisconnect);

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino);
            ResultadoComando despues = await h.EjecutarAsync(Destino, Sonda, esperarSegundos: 30).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = _cruce.Should().BeNull("el cruce se disparó");
            _ = reinicio.IsHecho.Should().BeFalse(reinicio.Mensaje);
            _ = reinicio.Mensaje.Should().NotContain("No había sesión", "el reset tomó la sesión, que cerró el ssh_disconnect");
            _ = reinicio.Mensaje.Should().Contain(isDisconnectAntes ? "un ssh_disconnect lanzado antes que él la cerró mientras se aplicaba" : "lanzado después la cerró mientras se aplicaba");
            _ = despues.Salida.Should().Be("perfil=si x=no\n");
        }

        // El ssh_disconnect corta con el reinicio ya aplicado a la sesión que tomó (borró sus guardados): en los dos órdenes de
        // llegada, la respuesta dice ese borrado; si llegó después, no cruza el corte (lo de después tiene el perfil); si llegó
        // antes, el reset reintenta y deja SIN PERFIL.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SinPerfil_ElDisconnectCierraConElReinicioYaAplicado_DiceLoQueBorroDeLaQueTomo(bool isDisconnectAntes)
        {
            // Arrange
            HerramientasSsh h = await ConSesionYGuardadaAsync();
            LlegadaQueAnota? delDisconnect = isDisconnectAntes ? new() : null;
            _cruceTrasAplicar = () => Cortar(delDisconnect);

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, sinPerfil: true);
            ResultadoComando despues = await h.EjecutarAsync(Destino, Sonda, esperarSegundos: 30).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = _cruceTrasAplicar.Should().BeNull("el cruce se disparó");
            _ = reinicio.IsHecho.Should().Be(isDisconnectAntes, reinicio.Mensaje);
            _ = reinicio.Mensaje.Should().NotContain("No había sesión", "el reset tomó la sesión, que cerró el ssh_disconnect");
            _ = reinicio.Mensaje.Should().Contain(isDisconnectAntes ? "un ssh_disconnect lanzado antes que él la cerró mientras se aplicaba" : "lanzado después la cerró mientras se aplicaba");
            _ = reinicio.Mensaje.Should().Contain("se lanzó, por un canal aparte, el borrado de los archivos de salida guardados con guardarSalida que sigan ahí (hasta 1:", "borró la salida guardada de la sesión que tomó");
            _ = despues.Salida.Should().Be(isDisconnectAntes ? "perfil=no x=no\n" : "perfil=si x=no\n", reinicio.Mensaje);
        }

        // Por stdio, con el mismo texto, el modelo manda ssh_disconnect y detrás ssh_reset_shell(sinPerfil=true): el reset no espera
        // al ssh_disconnect, que resuelve su destino antes de cortar, y el corte puede llegar cuando el reset ya respondió. Lo que
        // el reset prometió se mantiene (el próximo comando, SIN PERFIL), y el ssh_disconnect cierra igual la conexión de antes del
        // corte: deja en su lugar una sesión sin conectar SIN PERFIL, y lo dice. Antes la retiraba sin más y el próximo comando
        // abría la conexión con el perfil (medido con el binario: 11 de 20 sin forzar, 6 de 6 forzado).
        [Fact]
        public async Task SinPerfil_ElDisconnectLlegoAntesYCortaTrasResponderElReset_CierraLaConexionDeAntesYElProximoNoTieneElPerfil()
        {
            // Arrange
            HerramientasSsh h = await ConSesionYGuardadaAsync();
            SesionShell vieja = _gestor!.ListarSesiones().Single();
            LlegadaQueAnota delDisconnect = new();

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, sinPerfil: true);
            ResultadoAccion desconexion = DesconectarConLlegada(h, Destino, delDisconnect);
            (bool IsLaDeAntes, bool IsSinPerfil, bool IsConectada)[] trasElCorte = [.. _gestor.ListarSesiones().Select(s => (ReferenceEquals(s, vieja), s.IsSinPerfil, s.IsConectada))];
            ResultadoComando despues = await h.EjecutarAsync(Destino, Sonda, esperarSegundos: 30).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = reinicio.IsHecho.Should().BeTrue(reinicio.Mensaje);
            _ = reinicio.Mensaje.Should().StartWith("El próximo comando usará un shell nuevo SIN PERFIL");
            _ = desconexion.IsHecho.Should().BeTrue(desconexion.Mensaje);
            _ = desconexion.Mensaje.Should().StartWith($"Conexión cerrada: {Destino}");
            _ = desconexion.Mensaje.Should().Contain(SustituidaSinPerfil, "deja en su lugar la sesión SIN PERFIL que prometió el reset");
            _ = vieja.IsConectada.Should().BeFalse("la conexión de antes del corte queda cerrada");
            _ = trasElCorte.Should().Equal(NuevaSinConectarSinPerfil, "tras el corte queda una sesión nueva, sin conectar y SIN PERFIL");
            _ = despues.Salida.Should().Be("perfil=no x=no\n", $"el reset prometió SIN PERFIL: {reinicio.Mensaje} / {desconexion.Mensaje}");
        }

        // Como el anterior, sin sesión: el reset la prepara sin conectar y responde que ssh_status la muestra; el ssh_disconnect
        // que llegó antes y corta después la descarta y deja otra igual, y lo dice. El próximo comando abre SIN PERFIL.
        [Fact]
        public async Task SinPerfilSinSesion_ElDisconnectLlegoAntesYCortaTrasResponderElReset_QuedaLaSesionSinPerfil()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            LlegadaQueAnota delDisconnect = new();

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, sinPerfil: true);
            SesionShell preparada = _gestor!.ListarSesiones().Single();
            ResultadoAccion desconexion = DesconectarConLlegada(h, Destino, delDisconnect);
            (bool IsLaDeAntes, bool IsSinPerfil, bool IsConectada)[] trasElCorte = [.. _gestor.ListarSesiones().Select(s => (ReferenceEquals(s, preparada), s.IsSinPerfil, s.IsConectada))];
            ResultadoComando despues = await h.EjecutarAsync(Destino, Sonda, esperarSegundos: 30).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = reinicio.IsHecho.Should().BeTrue(reinicio.Mensaje);
            _ = reinicio.Mensaje.Should().Contain("Se ha preparado una sin conectar (ssh_status la muestra con isConectada=false e isSinPerfil=true)");
            _ = desconexion.Mensaje.Should().StartWith($"Sesión sin conectar descartada: {Destino}");
            _ = desconexion.Mensaje.Should().Contain(SustituidaSinPerfil, "deja en su lugar la sesión SIN PERFIL que prometió el reset");
            _ = trasElCorte.Should().Equal(NuevaSinConectarSinPerfil, "tras el corte, ssh_status muestra una sesión sin conectar y SIN PERFIL, como prometió el reset");
            _ = despues.Salida.Should().Be("perfil=no x=no\n", $"el reset prometió SIN PERFIL: {reinicio.Mensaje} / {desconexion.Mensaje}");
        }

        // Un ssh_disconnect que llega después del reset sí acaba con lo SIN PERFIL (como dice sinPerfil: «hasta … ssh_disconnect»),
        // y uno que llega antes no la conserva si el reset no pidió sinPerfil: el próximo comando abre con el perfil.
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task ConUnDisconnectTrasResponderElReset_SoloQuedaSinPerfilSiElResetLlegoDespuesYLoPidio(bool isDisconnectAntes, bool isSinPerfil)
        {
            // Arrange
            HerramientasSsh h = await ConSesionYGuardadaAsync();
            LlegadaQueAnota? delDisconnect = isDisconnectAntes ? new() : null;

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, sinPerfil: isSinPerfil);
            ResultadoAccion desconexion = delDisconnect is null ? await h.DesconectarAsync(Destino).WaitAsync(EsperasPrueba.LimiteShell) : DesconectarConLlegada(h, Destino, delDisconnect);
            SesionShell[] trasElCorte = _gestor!.ListarSesiones();
            ResultadoComando despues = await h.EjecutarAsync(Destino, Sonda, esperarSegundos: 30).ComoComando();

            // Assert
            using AssertionScope condiciones = new();
            _ = reinicio.IsHecho.Should().BeTrue(reinicio.Mensaje);
            _ = desconexion.Mensaje.Should().NotContain(SustituidaSinPerfil);
            _ = trasElCorte.Should().BeEmpty();
            _ = despues.Salida.Should().Be("perfil=si x=no\n", $"{reinicio.Mensaje} / {desconexion.Mensaje}");
        }

        // La sesión que queda tras el corte: otra que la de antes, SIN PERFIL y sin conectar.
        private static readonly (bool IsLaDeAntes, bool IsSinPerfil, bool IsConectada)[] NuevaSinConectarSinPerfil = [(false, true, false)];

        // Lo que dice ssh_disconnect cuando deja en su lugar la sesión SIN PERFIL de un reset que llegó después que él.
        private const string SustituidaSinPerfil = "Un ssh_reset_shell con sinPerfil=true lanzado después de este ssh_disconnect ya se había aplicado: queda en su lugar una sesión sin conectar SIN PERFIL (ssh_status la muestra con isConectada=false e isSinPerfil=true), que se conectará con el próximo comando.";

        // vaciarCola=true con el reset antes del corte, que llega con el reinicio ya aplicado: lo que quitó de la cola de la sesión
        // que tomó (sin enviarlo) sale en la respuesta, aunque no quede aplicado a ninguna sesión vigente.
        [Fact]
        public async Task VaciarCola_ElResetLlegoAntesYElDisconnectCierraEnMedio_DiceLoQueQuitoDeLaCola()
        {
            // Arrange: un comando en marcha y otro esperando detrás en la cola.
            HerramientasSsh h = Herramientas();
            string liberar = Path.Combine(_directorio, "liberar");
            ResultadoComando colgado = await h.EjecutarAsync(Destino, $"echo empezando; until [ -f '{liberar}' ]; do sleep 0.1; done", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, colgado.Id, "empezando");
            ResultadoComando encolado = await h.EjecutarAsync(Destino, "echo encolado", esperarSegundos: 0).ComoComando();
            _cruceTrasAplicar = () => Cortar(null);

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, vaciarCola: true);
            await EsperasPrueba.EsperarFinAsync(_gestor!, encolado.Id);

            // Assert
            using AssertionScope condiciones = new();
            _ = _cruceTrasAplicar.Should().BeNull("el cruce se disparó");
            _ = reinicio.IsHecho.Should().BeFalse(reinicio.Mensaje);
            _ = reinicio.Mensaje.Should().Contain("lanzado después la cerró mientras se aplicaba");
            _ = reinicio.Mensaje.Should().Contain(encolado.Id, "la quitó de la cola sin enviarla");
            _ = _gestor!.BuscarPeticion(encolado.Id).IsParadaPorVaciarCola.Should().BeTrue("la paró el reset");
        }

        [Fact]
        public async Task SinPerfilSinSesionConOtraLlamadaQueLaAbreEnMedio_SiDiceQueNoDescartoNadaElShellSigue()
        {
            // Arrange: sin sesión; en medio, otra llamada la abre y exporta una variable en su shell.
            HerramientasSsh h = Herramientas();
            _cruce = () => _ = h.EjecutarAsync(Destino, "export NS_X=vivo", esperarSegundos: 30).ComoComando().GetAwaiter().GetResult();

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, sinPerfil: true);
            ResultadoComando despues = await h.EjecutarAsync(Destino, Sonda, esperarSegundos: 30).ComoComando();

            // Assert
            _ = _cruce.Should().BeNull("el cruce se disparó");
            _ = reinicio.IsHecho.Should().BeTrue(reinicio.Mensaje);
            string esperada = reinicio.Mensaje.Contains("no se ha descartado ningún shell", StringComparison.Ordinal) ? "perfil=no x=vivo\n" : "perfil=no x=no\n";
            _ = despues.Salida.Should().Be(esperada, $"lo que hace el próximo comando es lo que dijo la respuesta: {reinicio.Mensaje}");
        }

        // vaciarCola=true con una llamada que llega después que el reset y entra en la cola antes de que el reset decida (por
        // stdio, 'ssh_reset_shell' y un 'ssh_exec' detrás en el mismo turno, atendidos en tareas aparte): no es lo que el reset
        // vacía; su comando corre en el shell nuevo.
        [Fact]
        public async Task VaciarColaConUnaLlamadaQueLlegaDespuesEnMedio_SuComandoCorreEnElShellNuevo()
        {
            // Arrange: un comando en marcha (el reset lo corta); en medio del reset, otra llamada encola el suyo detrás.
            HerramientasSsh h = Herramientas();
            string liberar = Path.Combine(_directorio, "liberar");
            ResultadoComando colgado = await h.EjecutarAsync(Destino, $"echo empezando; until [ -f '{liberar}' ]; do sleep 0.1; done", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, colgado.Id, "empezando");
            ResultadoComando? detras = null;
            _cruce = () => detras = h.EjecutarAsync(Destino, "echo detras_del_reset", esperarSegundos: 0).ComoComando().GetAwaiter().GetResult();

            // Act
            ResultadoAccion reinicio = h.ReiniciarShell(Destino, vaciarCola: true);
            ResultadoComando enMedio = detras ?? throw new InvalidOperationException("El cruce no se disparó.");
            await EsperasPrueba.EsperarFinAsync(_gestor!, enMedio.Id);

            // Assert
            Peticion peticion = _gestor!.BuscarPeticion(enMedio.Id);
            string visto = $"{peticion.Estado} aviso='{peticion.Aviso}' salida='{EsperasPrueba.TextoSalida(peticion)}' reset='{reinicio.Mensaje}'";
            _ = reinicio.Mensaje.Should().NotContain(enMedio.Id, visto);
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Completado, visto);
            _ = EsperasPrueba.TextoSalida(peticion).Should().Contain("detras_del_reset", visto);
        }
    }
}
