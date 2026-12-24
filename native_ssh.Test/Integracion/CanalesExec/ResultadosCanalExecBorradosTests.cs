using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Integracion.CanalesExec
{
    // Cada resultado de canal exec se borra (ResultadoCanalExec.Borrar) cuando quien lo recibió ha sacado de él lo que
    // necesitaba, también cuando falla: con el canal de verdad (sshd local sin sftp, así que las transferencias van por canales
    // exec) y una fábrica que anota cada resultado y mira al final si quedó a cero (FabricaQueAnotaResultados). Cada prueba,
    // un consumidor que no lo borraba.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class ResultadosCanalExecBorradosTests : IAsyncLifetime
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(30);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_resborr_{Guid.NewGuid():N}")).FullName;
        private readonly SshdPropio _sshd;
        private readonly FabricaQueAnotaResultados _fabrica;
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;
        private readonly OpcionesNativeSsh _opciones;

        public ResultadosCanalExecBorradosTests()
        {
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "pm2", "logs"));
            _sshd = new SshdPropio($"SetEnv PM2_HOME={Path.Combine(_directorio, "pm2")}");
            string bandeja = Path.Combine(_directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directorio in (string[])[bandeja, Path.Combine(bandeja, "send"), Path.Combine(bandeja, "recv")])
                File.SetUnixFileMode(Directory.CreateDirectory(directorio).FullName, SoloDueno);
            _opciones = _sshd.Sshd.Opciones() with { RutaBandeja = bandeja, PrefijoParciales = Path.Combine(_directorio, "parciales", "ns"), TamanoTrozoTransferencia = 64 * 1024, CanalesTransferencia = 1 };
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            _fabrica = new FabricaQueAnotaResultados(_sshd.Sshd.Fabrica(_opciones));
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, _opciones);
        }

        private string Destino => _sshd.Sshd.Destino.Clave;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        // Espera a que todos los resultados cuyo script lleva 'aguja' (y al menos uno) estén borrados.
        private async Task ExigirBorradosAsync(string aguja, string motivo)
        {
            await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Contar(aguja) > 0, Limite);
            try
            {
                await EsperasPrueba.EsperarHastaAsync(() => _fabrica.SinBorrar(aguja).Count == 0, Limite);
            }
            catch (TimeoutException)
            {
                // Se dice con lo que quedó sin borrar.
            }

            _ = _fabrica.SinBorrar(aguja).Should().BeEmpty(motivo);
        }

        // La vista previa de guardarSalida (SesionShell.GUARDADOS): lee el principio de la salida guardada por un canal exec.
        [Fact]
        public async Task GuardarSalida_ElCanalDeLaVistaPreviaSeBorra()
        {
            // Act
            _ = await _herramientas.EjecutarAsync(Destino, "printf 'vista-%s\\n' 1 2 3", 30, 30, guardarSalida: true).ComoComando();

            // Assert
            await ExigirBorradosAsync("head -c 1048576 --", "la vista previa se saca del canal y el canal se borra");
        }

        // ssh_reset_shell borra las salidas guardadas del shell que cierra por un canal de control.
        [Fact]
        public async Task ResetShell_ElCanalDeLaLimpiezaSeBorra()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync(Destino, "printf 'guardado\\n'", 30, 30, guardarSalida: true).ComoComando();

            // Act
            _ = _herramientas.ReiniciarShell(Destino);

            // Assert
            await ExigirBorradosAsync("__ns_archivos", "el recuento de la limpieza se lee y el canal se borra");
        }

        // ssh_disconnect borra las salidas guardadas al cerrar la sesión, por la conexión que queda.
        [Fact]
        public async Task Disconnect_ElCanalDeLaLimpiezaAlCerrarSeBorra()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync(Destino, "printf 'guardado\\n'", 30, 30, guardarSalida: true).ComoComando();

            // Act
            _ = await _herramientas.DesconectarAsync(Destino);

            // Assert
            await ExigirBorradosAsync("__ns_archivos", "el recuento de la limpieza al cerrar se lee y el canal se borra");
        }

        // Una lectura con ruta relativa sin directorio fijado ni shell abierto mide antes el directorio de la cuenta por un canal.
        [Fact]
        public async Task LecturaRelativa_ElCanalQueMideElHomeSeBorra()
        {
            // Arrange
            await File.WriteAllTextAsync(Path.Combine(_sshd.Sshd.HomePruebas, "relativo.txt"), "relativo\n");

            // Act
            _ = await _herramientas.LeerArchivoAsync(Destino, "relativo.txt");

            // Assert
            await ExigirBorradosAsync("'__NSH'", "el directorio de la cuenta se saca del canal y el canal se borra");
        }

        // Una lectura relativa con el directorio de trabajo ya borrado: el canal dice que no está y se responde el error.
        [Fact]
        public async Task LecturaConElDirectorioBorrado_SuCanalSeBorra()
        {
            // Arrange
            string trabajo = Directory.CreateDirectory(Path.Combine(_directorio, "trabajo")).FullName;
            _ = await _herramientas.FijarDirectorioAsync(Destino, trabajo);
            Directory.Delete(trabajo);

            // Act
            Exception? error = await Record.ExceptionAsync(() => _herramientas.LeerArchivoAsync(Destino, "nada.txt"));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            await ExigirBorradosAsync(string.Empty, "el canal que dijo que falta el directorio se borra");
        }

        // ssh_logs con guardarLocal: el cuerpo va por un canal con flujo al archivo local.
        [Fact]
        public async Task LogsConGuardarLocal_SuCanalSeBorra()
        {
            // Arrange
            await File.WriteAllTextAsync(Path.Combine(_directorio, "pm2", "logs", "api-out.log"), "linea uno\nlinea dos\n");

            // Act
            _ = await _herramientas.LeerLogsAsync(Destino, "pm2", "api", guardarLocal: true);

            // Assert
            await ExigirBorradosAsync(string.Empty, "los canales de ssh_logs se borran");
        }

        // Una bajada por canales exec: el script de comprobación y el de cada trozo.
        [Fact]
        public async Task BajadaPorCanalesExec_SusCanalesSeBorran()
        {
            // Arrange
            string remoto = Path.Combine(_directorio, "remoto.bin");
            await File.WriteAllBytesAsync(remoto, RandomNumberGenerator.GetBytes(3 * 64 * 1024));

            // Act
            ResultadoComando fin = await _herramientas.BajarArchivoAsync(Destino, remoto, "bajado.bin", esperarSegundos: 60).ComoComando();

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            await ExigirBorradosAsync(string.Empty, "los canales de la bajada se borran");
        }

        // Una subida por canales exec: la preparación, cada trozo y la comprobación.
        [Fact]
        public async Task SubidaPorCanalesExec_SusCanalesSeBorran()
        {
            // Arrange
            await File.WriteAllBytesAsync(Path.Combine(_opciones.RutaBandeja!, "send", "subida.bin"), RandomNumberGenerator.GetBytes(3 * 64 * 1024));

            // Act
            ResultadoComando fin = await _herramientas.SubirArchivoAsync(Destino, "subida.bin", Path.Combine(_directorio, "subido.bin"), esperarSegundos: 60).ComoComando();

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            await ExigirBorradosAsync(string.Empty, "los canales de la subida se borran");
        }
    }
}
