using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Escritura
{
    // Un sudo que existe en su ruta pero que el usuario no puede ejecutar (p. ej. 4750 root:root sin ser del grupo): sudo=true
    // falla sin ejecutar nada, como antes, pero el error y ssh_info dicen que está y que no se puede ejecutar, no que no está.
    // El «sudo» es un archivo de la prueba sin permiso de ejecución (ProgramasPrueba): nunca se ejecuta ningún sudo.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class SudoNoEjecutableTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
        // Un directorio de stubs (bajo ArnesProgramas.Raiz, como admite la plantilla de la apertura) con un «sudo» sin permiso de ejecución.
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(ArnesProgramas.Raiz, Guid.NewGuid().ToString("N"))).FullName;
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
            }
        }

        private HerramientasSsh Herramientas(string sudo)
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { ProgramasPrueba = new ProgramasPrueba([sudo]) };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        [Fact]
        public async Task SudoQueNoSePuedeEjecutar_ElErrorYSshInfoDicenQueEstaPeroNoSePuedeEjecutar()
        {
            // Arrange
            string sudo = Path.Combine(_directorio, "sudo");
            await File.WriteAllTextAsync(sudo, "#!/bin/sh\nexit 99\n");
            File.SetUnixFileMode(sudo, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            HerramientasSsh herramientas = Herramientas(sudo);
            string destino = _sshd.Sshd.Destino.Clave;
            string ruta = Path.Combine(Path.GetTempPath(), $"ns_sudo_noexec_{Guid.NewGuid():N}.txt");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(destino, ruta, "x\n", sudo: true)).Should().ThrowAsync<NativeSshException>()).Which;
            string info = await herramientas.InformarHerramientaAsync(destino, detalle: true);
            salida.WriteLine($"error: {error.Message}\ninfo: {info}");

            // Assert
            _ = error.Message.Should().Contain(sudo).And.Contain("no puede ejecutarlo").And.NotContain("no está en el servidor");
            _ = info.Should().Contain(sudo).And.Contain("no puede ejecutarlo");
            _ = File.Exists(ruta).Should().BeFalse("no se ejecutó nada");
        }
    }
}
