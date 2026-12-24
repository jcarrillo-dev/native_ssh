using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // ssh_upload_file por sftp contra un sshd con MaxSessions 1, en una conexión nueva (sin el shell): sube por el canal sftp y,
    // cerrado este, comprueba el sha256 por un canal exec. OpenSSH libera la sesión del subsistema cuando termina su proceso,
    // después de cerrarse el canal, y la apertura del canal exec le llegaba antes: se rechazaba, y el reintento inmediato también
    // (medido por el binario AOT: 49 primeras subidas de 50 fallidas en cinco distribuciones). Aquí el subsistema no termina hasta
    // que aparece un testigo, que crea la espera antes del segundo reintento (el gancho de pruebas de AperturaCanal), y esa espera
    // dura hasta que el sshd escribe que liberó la sesión: sin ella, la subida falla siempre; con ella, termina.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class SubidaSftpMaxSessions1Tests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const int Trozo = 64 * 1024;

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_sftpms1_{Guid.NewGuid():N}")).FullName;
        private readonly byte[] _datos = Aleatorio((3 * Trozo) + 5);
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;
        private HerramientasSsh _h = null!;

        private string Testigo => Path.Combine(_directorio, "testigo");

        public Task InitializeAsync()
        {
            // El subsistema: el sftp-server de la máquina y, cuando termina, sigue vivo hasta el testigo (como mucho 20 s).
            string subsistema = Path.Combine(_directorio, "subsistema.sh");
            File.WriteAllText(subsistema, $"{SshdLocalSftp.RutaSftpServer()}\ni=0\nwhile [ ! -e '{Testigo}' ] && [ $i -lt 400 ]; do sleep 0.05; i=$((i+1)); done\n");
            _sshd = new SshdPropio($"MaxSessions 1\nLogLevel VERBOSE\nSubsystem sftp /bin/sh {subsistema}");
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with
            {
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns"),
                TamanoTrozoTransferencia = Trozo,
                CanalesTransferencia = 1,
                PrefijoGuardado = Path.Combine(_directorio, "guardado", "native_ssh")
            };
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "guardado"));
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "remoto"));
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            _h = new HerramientasSsh(_gestor, opciones);
            File.WriteAllBytes(Path.Combine(bandeja.Envio, "s.bin"), _datos);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            // El subsistema que siga esperando, que termine ya.
            await File.WriteAllTextAsync(Testigo, string.Empty);
            if (_gestor is not null)
                await _gestor.DisposeAsync();
            _sshd?.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        [Fact]
        public async Task PrimeraSubidaPorSftp_ElSubsistemaLiberaLaSesionTarde_LaComprobacionNoFallaPorElLimite()
        {
            // Arrange
            string remoto = Path.Combine(_directorio, "remoto", "s.bin");
            int esperas = 0;
            AperturaCanal.EsperaPrueba.Value = (_, _) =>
            {
                // La primera espera: el subsistema puede terminar ya, y se espera a que el sshd libere su sesión (antes cerró otras:
                // las de los canales exec de la preparación).
                if (Interlocked.Increment(ref esperas) != 1)
                    return;
                int cerradas = _sshd!.Sshd.ContarLineasLog("Close session");
                File.WriteAllText(Testigo, string.Empty);
                _ = SpinWait.SpinUntil(() => _sshd.Sshd.ContarLineasLog("Close session") > cerradas, EsperasPrueba.LimiteShell);
            };
            ResultadoComando? resultado = null;
            string? error = null;

            // Act
            try
            {
                resultado = await _h.SubirArchivoAsync(_sshd!.Sshd.Destino.Clave, "s.bin", remoto, overwrite: false, esperarSegundos: 120).ComoComando();
                salida.WriteLine($"respuesta {resultado.Estado}: {resultado.Salida}");
            }
            catch (NativeSshException ex)
            {
                error = ex.Message;
                salida.WriteLine($"error: {error}");
            }
            finally
            {
                AperturaCanal.EsperaPrueba.Value = null;
            }

            // Assert
            using (new AssertionScope())
            {
                _ = _sshd!.Sshd.ContarLineasLog("no more sessions").Should().BeGreaterThanOrEqualTo(2, "precondición: el sshd rechazó la apertura y el reintento inmediato");
                _ = error.Should().BeNull();
                _ = resultado?.Estado.Should().Be(EstadoPeticionEnum.Completado);
                _ = File.ReadAllBytes(remoto).Should().Equal(_datos);
            }
        }

        private static byte[] Aleatorio(int bytes)
        {
            byte[] datos = new byte[bytes];
            Random.Shared.NextBytes(datos);
            return datos;
        }
    }
}
