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
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Integracion.Shell
{
    // Un perfil que corta los canales exec antes del programa (aquí, el BASH_ENV que lee el 'bash -c' de esos canales: escribe
    // una línea en stderr y sale) hace que el error de la lectura cite lo último que escribió, acotado a 300 caracteres
    // (SesionShell.DescribirShellSinPrograma). Si esa línea lleva un secreto de ssh_input de la sesión, sale la marca, y el
    // corte no la parte: un trozo no lleva el aviso y pasaría el rechazo de las escrituras. El shell de ssh_exec (interactivo,
    // no lee BASH_ENV) funciona, y por él llega el secreto.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ShellSinProgramaMarcaTests : IAsyncLifetime
    {
        // Sin 'X' ni 'Z', las letras del relleno.
        private const string Secreto = "Pf7Kd2Lq9Wv4Mn6Br3";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_sinprograma_{Guid.NewGuid():N}")).FullName;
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

        [Theory]
        [InlineData(273)]
        [InlineData(286)]
        [InlineData(299)]
        public async Task LoUltimoQueEscribioElPerfil_AcotadoA300_NoDejaUnTrozoDeLaMarca(int delante)
        {
            // Arrange: con el secreto tapado, la marca va desde el carácter 'delante' y cruza el corte de los 300.
            string perfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(perfil, $"printf '%s\\n' '{new string('X', delante)}{Secreto}{new string('Z', 40)}' >&2\nexit 1\n");
            _sshd = new SshdPropio($"SetEnv BASH_ENV={perfil}");
            HerramientasSsh h = Herramientas(_sshd);
            string destino = _sshd.Sshd.Destino.Clave;
            ResultadoComando lectura = await h.EjecutarAsync(destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            Exception? error = await Record.ExceptionAsync(() => PorElFiltro(async () => new CallToolResult { Content = [new TextContentBlock { Text = await h.LeerArchivoAsync(destino, "/etc/hostname") }] }));

            // Assert
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            _ = mensaje.Should().Contain("lo último que escribió en stderr").And.NotContain(Secreto);
            string tras = mensaje[(mensaje.LastIndexOf('X') + 1)..];
            _ = IsSinTrozoTrasX(mensaje).Should().BeTrue($"el corte de los 300 no parte la marca: «{tras[..Math.Min(tras.Length, 40)]}»");
        }
    }
}
