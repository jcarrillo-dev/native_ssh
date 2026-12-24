using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Integracion.Shell
{
    // Un perfil que corta stderr de los canales exec ('exec 2> >(head -c N >&2)' en el BASH_ENV que lee su 'bash -c') y escribe
    // en él una línea con un secreto de ssh_input de la sesión, cortada a mitad del secreto. Lo que cita ese stderr (el error
    // de ssh_read_file) no puede dejar ver el principio del secreto que quedó al final: no es el secreto entero, así que ni
    // el tapado ni la frontera lo reconocen. El shell de ssh_exec (interactivo, no lee BASH_ENV) funciona.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ErroresCortadosSecretoTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Secreto = "Pf7Kd2Lq9Wv4Mn6Br3";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_errcortados_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;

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

        private HerramientasSsh Herramientas(SshdPropio sshd)
        {
            OpcionesNativeSsh opciones = sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        // Un trozo del secreto de 4 bytes o más en 'texto'.
        private static string? Trozo(string texto)
        {
            for (int i = 0; i + 4 <= Secreto.Length; i++)
                if (texto.Contains(Secreto.Substring(i, 4), StringComparison.Ordinal))
                    return Secreto.Substring(i, 4);
            return null;
        }

        [Theory]
        [InlineData(6)]
        [InlineData(12)]
        [InlineData(17)]
        public async Task StderrCortadoPorElPerfilAMitadDeUnSecreto_ElErrorNoDejaVerSuPrincipio(int bytesDelSecreto)
        {
            // Arrange: el perfil escribe 'Error del perfil: ' + el secreto y corta stderr justo tras 'bytesDelSecreto' bytes de él.
            const string Delante = "Error del perfil: ";
            string perfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(perfil, $"exec 2> >(head -c {Delante.Length + bytesDelSecreto} >&2)\nprintf '%s%s\\n' '{Delante}' '{Secreto}' >&2\n");
            _sshd = new SshdPropio($"SetEnv BASH_ENV={perfil}");
            HerramientasSsh h = Herramientas(_sshd);
            string destino = _sshd.Sshd.Destino.Clave;
            ResultadoComando lectura = await h.EjecutarAsync(destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            Exception? error = await Record.ExceptionAsync(() => PorElFiltro(async () => new CallToolResult { Content = [new TextContentBlock { Text = await h.LeerArchivoAsync(destino, Path.Combine(_directorio, "no_existe.txt")) }] }));

            // Assert
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            salida.WriteLine(mensaje);
            _ = Trozo(mensaje).Should().BeNull("ningún trozo del secreto");
        }
    }
}
