using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Logs
{
    // ssh_logs con guardarLocal cruzado con un ssh_disconnect del mismo destino, con un sshd real y el cruce colocado con el
    // gancho de pruebas (HerramientasSsh.LogsLocalPrueba: tras reservar el archivo, tras terminar el canal y antes de la vista
    // previa), no con plazos. En los tres puntos ssh_logs falla con el error de la sesión cerrada (nunca un
    // FileNotFoundException del archivo que el cierre borró), no deja ningún archivo en la bandeja y ssh_disconnect no
    // cuenta como borrado un archivo que ssh_logs no llegó a entregar.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class LogsLocalDesconexionTests : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_logsdesc_{Guid.NewGuid():N}")).FullName;
        private GestorSesiones? _gestor;
        private SshdPropio? _sshd;
        private HerramientasSsh? _herramientas;
        private string? _etapa;
        private Task<ResultadoAccion>? _desconexion;

        private string Pm2Home => Path.Combine(_directorio, "pm2");
        private string Bandeja => Path.Combine(_directorio, "bandeja");

        public Task InitializeAsync()
        {
            string logs = Directory.CreateDirectory(Path.Combine(Pm2Home, "logs")).FullName;
            File.WriteAllText(Path.Combine(logs, "api-out.log"), string.Concat(Enumerable.Range(1, 30).Select(i => $"salida {i:D3}\n")));
            File.WriteAllText(Path.Combine(logs, "api-error.log"), "fallo uno\n");
            _ = Directory.CreateDirectory(Bandeja);
            File.SetUnixFileMode(Bandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _sshd = new SshdPropio($"SetEnv PM2_HOME={Pm2Home}");
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = Bandeja };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones) { LogsLocalPrueba = CruzarAsync };
            return Task.CompletedTask;
        }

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

        // En la etapa pedida (una sola vez), ssh_disconnect del destino entero, esperado antes de seguir.
        private async Task CruzarAsync(string etapa)
        {
            if (etapa != _etapa || _desconexion is not null)
                return;

            _desconexion = _herramientas!.DesconectarAsync(_sshd!.Sshd.Destino.Clave);
            _ = await _desconexion;
        }

        private string[] LogsEnLaBandeja() => Directory.Exists(Path.Combine(Bandeja, "logs")) ? Directory.GetFiles(Path.Combine(Bandeja, "logs")) : [];

        [Theory]
        [InlineData("reservado")]
        [InlineData("canal")]
        [InlineData("vista")]
        public async Task DisconnectEnMedioDelGuardado_ErrorDeSesionCerradaSinArchivosNiCuentaFalsa(string etapa)
        {
            // Arrange
            _ = await _herramientas!.EjecutarAsync(_sshd!.Sshd.Destino.Clave, "true", esperarSegundos: 30).ComoComando();
            _etapa = etapa;

            // Act
            Exception? error = await Record.ExceptionAsync(() => _herramientas.LeerLogsAsync(_sshd.Sshd.Destino.Clave, "pm2", "api", guardarLocal: true));

            // Assert
            _ = _desconexion.Should().NotBeNull("el cruce se disparó");
            ResultadoAccion desconexion = await _desconexion!;
            _ = error.Should().BeOfType<NativeSshException>($"no un error crudo del archivo borrado: {error}");
            // Antes de abrir el canal, la llamada ya no es de la sesión del destino (GestorSesiones.ExigirVigente); después, la
            // sesión se cerró durante la operación.
            _ = error!.Message.Should().Contain(etapa == "reservado" ? "No se ha hecho:" : "se cerró (ssh_disconnect) durante la operación");
            _ = LogsEnLaBandeja().Should().BeEmpty("ni el guardado ni el cierre dejan su archivo");
            _ = desconexion.Mensaje.Should().NotContain("ssh_logs con guardarLocal", "ssh_logs no entregó ningún archivo que borrar");
        }
    }
}
