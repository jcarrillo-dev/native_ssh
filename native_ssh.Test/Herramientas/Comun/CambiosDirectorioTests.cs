using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Herramientas.Comun
{
    // ssh_set_cwd y una herramienta que depende del directorio de trabajo lanzados a la vez (el mismo turno de un
    // cliente). La herramienta espera al ssh_set_cwd que empezó antes y usa el directorio nuevo; con una ruta absoluta no
    // espera. Medido antes del arreglo con el binario por MCP: 20 de 20 lecturas relativas, y ssh_exec y ssh_write_file, en
    // el directorio anterior (sug/logs/p7_antes.log, p7b_antes.log).
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed class CambiosDirectorioTests : IAsyncLifetime
    {
        private const string Nuevo = "/srv/lento";
        private readonly SemaphoreSlim _validacion = new(0);
        // 1 en cuanto la validación de /srv/lento llega al servidor falso y queda retenida.
        private int _isValidacionRetenida;
        private readonly FabricaFalsa _fabrica;
        private readonly OpcionesNativeSsh _opciones;
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;

        public CambiosDirectorioTests()
        {
            _fabrica = new(Guion);
            _opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, _opciones);
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            _ = _validacion.Release(100);
            await _gestor.DisposeAsync();
            _validacion.Dispose();
        }

        // La validación de /srv/lento no responde hasta que la prueba suelta el semáforo.
        private RespuestaFalsa Guion(string comando)
        {
            if (comando.Contains("pwd -P", StringComparison.Ordinal))
            {
                // La de /srv/lento exactamente: una relativa que parte de él llega resuelta y también lo contiene.
                bool isNuevo = comando.Contains($"ruta='{Nuevo}'\n", StringComparison.Ordinal);
                if (isNuevo)
                {
                    Volatile.Write(ref _isValidacionRetenida, 1);
                    _ = _validacion.Wait(TimeSpan.FromSeconds(30));
                }
                return MarcarDirectorio(comando, isNuevo ? Nuevo : "/srv/primero");
            }

            return comando.Contains("[Líneas", StringComparison.Ordinal) || comando.Contains("| tail -n +", StringComparison.Ordinal)
                ? new("[Líneas 1-1 de 1]\nx\n", 0)
                : EscrituraFalsa.Hecha(comando) ?? new(string.Empty, 0);
        }

        private static RespuestaFalsa MarcarDirectorio(string comando, string directorio)
        {
            const string Formato = "__NS_CWD_%s__ %s\\n' ";
            int posicion = comando.IndexOf(Formato, StringComparison.Ordinal) + Formato.Length;
            string id = comando[posicion..(posicion + 32)];
            return new($"__NS_CWD_{id}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes(directorio))}\n", 0);
        }

        // El directorio con que se lanzó la última lectura por canal exec (el export que antepone ConstructorComandoExec).
        private string? DirectorioDelUltimoExec()
        {
            string script = ScriptExec.Decodificar(_fabrica.Ultima!.ComandosExec.Last());
            const string Export = "export __NS_CWD='";
            int inicio = script.IndexOf(Export, StringComparison.Ordinal);
            return inicio < 0 ? null : script[(inicio + Export.Length)..script.IndexOf('\'', inicio + Export.Length)];
        }

        private async Task<Task> LanzarCambioBloqueadoAsync()
        {
            // Una conexión abierta antes: la primera llamada no debe esperar a conectar.
            _ = await _herramientas.FijarDirectorioAsync("servidor", "/srv/primero");
            Task cambio = _herramientas.FijarDirectorioAsync("servidor", Nuevo);
            await EsperasPrueba.EsperarHastaAsync(() => Volatile.Read(ref _isValidacionRetenida) == 1, TimeSpan.FromSeconds(30));
            _ = cambio.IsCompleted.Should().BeFalse("la validación está retenida");
            return cambio;
        }

        [Fact]
        public async Task LecturaRelativaLanzadaConSetCwd_UsaElDirectorioNuevo()
        {
            // Arrange
            Task cambio = await LanzarCambioBloqueadoAsync();

            // Act
            Task<string> lectura = _herramientas.LeerArchivoAsync("servidor", "f.txt");
            // Ya espera al ssh_set_cwd en curso (y no ha terminado: la validación sigue retenida).
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando > 0, TimeSpan.FromSeconds(30));
            bool isTerminadaAntes = lectura.IsCompleted;
            _ = _validacion.Release();
            await cambio;
            _ = await lectura;

            // Assert
            _ = isTerminadaAntes.Should().BeFalse("la lectura relativa espera al ssh_set_cwd en curso");
            _ = DirectorioDelUltimoExec().Should().Be(Nuevo);
        }

        [Fact]
        public async Task LecturaAbsolutaLanzadaConSetCwd_NoEspera()
        {
            // Arrange
            Task cambio = await LanzarCambioBloqueadoAsync();

            // Act
            string texto = await _herramientas.LeerArchivoAsync("servidor", "/etc/f.txt").WaitAsync(TimeSpan.FromSeconds(10));
            _ = _validacion.Release();
            await cambio;

            // Assert
            _ = texto.Should().Contain("[Líneas");
        }

        [Fact]
        public async Task ExecLanzadoConSetCwd_EntraEnLaColaTrasLaFijacionYCorreEnElNuevo()
        {
            // Arrange
            Task cambio = await LanzarCambioBloqueadoAsync();

            // Act
            Task<ModelContextProtocol.Protocol.CallToolResult> exec = _herramientas.EjecutarAsync("servidor", "cat f.txt");
            // Ya espera al ssh_set_cwd en curso (y no ha terminado: la validación sigue retenida).
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando > 0, TimeSpan.FromSeconds(30));
            _ = _validacion.Release();
            await cambio;
            _ = await exec;

            // Assert: la fijación de ssh_set_cwd y, detrás, el comando con el directorio nuevo como esperado.
            string[] comandos = [.. _fabrica.Ultima!.ComandosConDirectorio];
            int fijacion = Array.FindLastIndex(comandos, c => c == ConexionFalsa.EnvioFijacion(Nuevo));
            int cat = Array.FindLastIndex(comandos, c => c.Contains("cat f.txt", StringComparison.Ordinal));
            _ = fijacion.Should().BeGreaterThanOrEqualTo(0);
            _ = cat.Should().BeGreaterThan(fijacion, "el comando va detrás de la fijación de ssh_set_cwd");
            _ = comandos[cat].Should().Be($"[en {Nuevo}]\ncat f.txt");
        }

        [Fact]
        public async Task EscrituraRelativaLanzadaConSetCwd_EntraEnLaColaTrasLaFijacion()
        {
            // Arrange
            Task cambio = await LanzarCambioBloqueadoAsync();

            // Act
            Task<ResultadoEscritura> escritura = _herramientas.EscribirArchivoAsync("servidor", "w.txt", "x");
            // Ya espera al ssh_set_cwd en curso (y no ha terminado: la validación sigue retenida).
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.CambiosDirectorio.Esperando > 0, TimeSpan.FromSeconds(30));
            _ = _validacion.Release();
            await cambio;
            _ = await escritura;

            // Assert
            string[] comandos = [.. _fabrica.Ultima!.ComandosConDirectorio];
            int fijacion = Array.FindLastIndex(comandos, c => c == ConexionFalsa.EnvioFijacion(Nuevo));
            int escribe = Array.FindLastIndex(comandos, c => c.Contains("base64 -d", StringComparison.Ordinal) || c.Contains("w.txt", StringComparison.Ordinal));
            _ = fijacion.Should().BeGreaterThanOrEqualTo(0);
            _ = escribe.Should().BeGreaterThan(fijacion);
            _ = comandos[escribe].Should().Contain($"'{Nuevo}/w.txt'", "la ruta relativa se resolvió con el directorio nuevo");
        }

        [Fact]
        public async Task SetCwdQueNoTerminaEnElPlazo_LaLecturaRelativaFallaSinEnviarNada()
        {
            // Arrange
            HerramientasSsh conPlazoCorto = new(_gestor, _opciones) { TimeoutForzado = TimeSpan.FromMilliseconds(300) };
            Task cambio = await LanzarCambioBloqueadoAsync();
            int execAntes = _fabrica.Ultima!.ComandosExec.Count;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => conPlazoCorto.ConsultarMetadatosAsync("servidor", "f.txt")).Should().ThrowAsync<NativeSshException>()).Which;
            _ = _validacion.Release();
            await cambio;

            // Assert
            _ = error.Message.Should().Contain("ssh_set_cwd").And.Contain("'f.txt'").And.Contain("No se ha enviado nada");
            _ = _fabrica.Ultima!.ComandosExec.Count.Should().Be(execAntes);
        }

        [Fact]
        public async Task DosSetCwdSeguidos_ElSegundoEsperaAlPrimeroYNoQuedaNadaPendiente()
        {
            // Arrange
            Task cambio = await LanzarCambioBloqueadoAsync();

            // Act
            Task<ResultadoDirectorioTrabajo> segundo = _herramientas.FijarDirectorioAsync("servidor", "otro");
            await Task.Delay(200);
            bool isTerminadoAntes = segundo.IsCompleted;
            _ = _validacion.Release();
            await cambio;
            _ = await segundo;

            // Assert
            _ = isTerminadoAntes.Should().BeFalse();
            List<string> comandos = [.. _fabrica.Ultima!.ComandosConDirectorio];
            int validacionSegundo = comandos.FindLastIndex(c => c.Contains("pwd -P", StringComparison.Ordinal) && c.Contains("otro", StringComparison.Ordinal));
            int fijacionPrimero = comandos.FindLastIndex(c => c == ConexionFalsa.EnvioFijacion(Nuevo));
            _ = fijacionPrimero.Should().BeGreaterThanOrEqualTo(0);
            _ = validacionSegundo.Should().BeGreaterThan(fijacionPrimero);
            _ = _gestor.CambiosDirectorio.SesionesConCambios.Should().Be(0);
        }

        [Fact]
        public async Task Pendientes_SinCambiosEstaCompletadaYConUnoEsperaHastaQueTermina()
        {
            // Arrange
            CambiosDirectorioPendientes cambios = new();

            // Act
            Task sinCambios = cambios.Pendientes("s");
            CambioDirectorio primero = cambios.Iniciar("s");
            CambioDirectorio segundo = cambios.Iniciar("s");
            Task conDos = cambios.Pendientes("s");
            primero.Dispose();
            bool isTrasElPrimero = conDos.IsCompleted;
            segundo.Dispose();
            await conDos.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = sinCambios.IsCompleted.Should().BeTrue();
            _ = primero.Anteriores.IsCompleted.Should().BeTrue();
            _ = segundo.Anteriores.IsCompleted.Should().BeTrue("el primero ya terminó");
            _ = isTrasElPrimero.Should().BeFalse();
            _ = cambios.Pendientes("s").IsCompleted.Should().BeTrue();
            _ = cambios.SesionesConCambios.Should().Be(0);
            _ = cambios.Pendientes("otra").IsCompleted.Should().BeTrue();
        }
    }
}
