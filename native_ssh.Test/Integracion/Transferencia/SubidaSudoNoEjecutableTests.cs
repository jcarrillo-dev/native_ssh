using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // ssh_upload_file con sudo=true cuando el shell se vuelve a abrir entre la comprobación de sudo y la colocación y, en el shell
    // nuevo, sudo existe pero el usuario no puede ejecutarlo: el lanzador no ejecuta nada y escribe siempre su texto fijo (que no
    // está en el servidor); la respuesta da el que compone la sesión con la medida de ese shell, que dice que está y que no se
    // puede ejecutar, como ssh_write_file (SudoNoEjecutableTests). El «sudo» es un archivo de la prueba bajo ArnesProgramas.Raiz,
    // que ejecuta lo que se le pide mientras puede ejecutarse: nunca se ejecuta ningún sudo del sistema.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class SubidaSudoNoEjecutableTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly string _programas = ArnesProgramas.NuevoDirectorio();
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_subida_sudo_{Guid.NewGuid():N}")).FullName;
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
                _sshd.Dispose();
                Directory.Delete(_directorio, recursive: true);
                Directory.Delete(_programas, recursive: true);
            }
        }

        [Fact]
        public async Task ShellReabiertoAntesDeColocarYSudoSinPermiso_ElErrorDiceQueEstaPeroNoSePuedeEjecutar()
        {
            // Arrange: un sudo de la prueba que ejecuta lo pedido (como uno sin contraseña) y el archivo en la bandeja de envío.
            string sudo = Path.Combine(_programas, "sudo");
            ArnesProgramas.Sustituir(_programas, "sudo", "#!/bin/sh\n[ \"$1\" = -- ] && shift\nexec \"$@\"\n");
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with
            {
                ProgramasPrueba = ArnesProgramas.Para(_programas),
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns")
            };
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            string destino = _sshd.Sshd.Destino.Clave;
            HerramientasSsh? herramientas = null;
            herramientas = new HerramientasSsh(_gestor, opciones)
            {
                // Entre la comprobación de sudo y la colocación: sudo pierde el permiso de ejecución y el shell se descarta, así
                // que la colocación lo abre otra vez y lo vuelve a medir.
                AntesDeColocarSubidaPrueba = () =>
                {
                    File.SetUnixFileMode(sudo, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    _ = herramientas!.ReiniciarShell(destino).IsHecho.Should().BeTrue();
                    return Task.CompletedTask;
                }
            };
            BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            await File.WriteAllBytesAsync(Path.Combine(opciones.RutaBandeja!, BandejaLocal.NombreEnvio, "a.bin"), [1, 2, 3, 4, 5]);
            string ruta = Path.Combine(_directorio, "colocado.bin");

            // Act: la subida termina con error dentro de esperarSegundos, así que la herramienta lo lanza.
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.SubirArchivoAsync(destino, "a.bin", ruta, sudo: true, timeoutSegundos: 120, esperarSegundos: 60)).Should().ThrowAsync<NativeSshException>()).Which;
            salida.WriteLine($"error: {error.Message}");

            // Assert
            _ = error.Message.Should().Contain(sudo).And.Contain("no puede ejecutarlo").And.NotContain("no está en el servidor");
            _ = File.Exists(ruta).Should().BeFalse("no se ejecutó nada");
        }
    }
}
