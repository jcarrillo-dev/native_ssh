using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Rutas
{
    // Una función 'bash' del perfil (aquí exportada por BASH_ENV, que el sshd pone con SetEnv; en un servidor, ~/.bashrc)
    // tapa el 'bash' con que el shell de login lanza el programa de un canal exec (va por su nombre: /usr/bin/env o exec lo
    // saltarían, pero rompen un shell restringido y la defensa frente a una línea de órdenes cortada, WS2). Es un engaño del
    // propio entorno que no se protege (docs/limitaciones.md), pero falla cerrado: con una función que cambia la salida (aquí,
    // a mayúsculas, también las marcas del programa), la lectura da un error, nunca el contenido cambiado.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class BashExportadoTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _perfil = Path.Combine(Path.GetTempPath(), $"ns_bashenv_{Guid.NewGuid():N}");
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;

        public async Task InitializeAsync()
        {
            await File.WriteAllTextAsync(_perfil, "bash() { command bash \"$@\" | command tr 'a-z' 'A-Z'; }\nexport -f bash\n");
            _sshd = new SshdPropio($"SetEnv BASH_ENV={_perfil}");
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
                File.Delete(_perfil);
            }
        }

        [Fact]
        public async Task FuncionBashDelPerfil_LaLecturaFallaConUnError_NuncaDaElContenidoCambiado()
        {
            // Arrange
            OpcionesNativeSsh opciones = _sshd!.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            string ruta = $"{_sshd.Sshd.HomePruebas}/minusculas_{Guid.NewGuid():N}.txt";
            await File.WriteAllTextAsync(ruta, "contenido en minusculas\n");

            // Act
            string? leido = null;
            Exception? error = await Record.ExceptionAsync(async () => leido = await herramientas.LeerArchivoAsync(destino, ruta));
            salida.WriteLine($"leído: {leido}\nerror: {error?.Message}");

            // Assert
            _ = error.Should().BeOfType<NativeSshException>("la salida no trae las marcas del programa: error, no un resultado");
            _ = leido.Should().BeNull();
        }
    }
}
