using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // ssh_search por el sshd local con el rg de la máquina: un directorio que se llama como una exclusión de archivos se
    // recorre. Sin rg en la máquina, no prueba nada. También el aviso de un subdirectorio ilegible con el motor que haya.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class HerramientasBusquedaRgTests : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_busqueda_rg_{Guid.NewGuid():N}")).FullName;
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

        [FactRequisito(RequisitoEnum.Rg)]
        public async Task Rg_DirectorioQueSeLlamaComoUnaExclusionDeArchivos_SeBuscaDentro()
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);
            string raiz = Directory.CreateDirectory(Path.Combine(_directorio, "arbol")).FullName;
            _ = Directory.CreateDirectory(Path.Combine(raiz, "deps.lock"));
            _ = Directory.CreateDirectory(Path.Combine(raiz, "src.map"));
            await File.WriteAllTextAsync(Path.Combine(raiz, "deps.lock", "a.txt"), "valor_n03\n");
            await File.WriteAllTextAsync(Path.Combine(raiz, "src.map", "b.txt"), "valor_n03\n");
            await File.WriteAllTextAsync(Path.Combine(raiz, "c.txt"), "valor_n03\n");
            await File.WriteAllTextAsync(Path.Combine(raiz, "x.lock"), "valor_n03\n");

            // Act
            string salida = await herramientas.BuscarAsync(_sshd.Sshd.Destino.Clave, "valor_n03", raiz);

            // Assert
            _ = salida.Should().Contain("[motor: rg]")
                .And.Contain("deps.lock/a.txt:1:valor_n03")
                .And.Contain("src.map/b.txt:1:valor_n03")
                .And.Contain("arbol/c.txt:1:valor_n03")
                .And.NotContain("x.lock");
        }

        // Un subdirectorio ilegible dentro del árbol: el motor de la máquina (rg o grep de GNU) lo calla y sale con 2; la
        // respuesta da lo que encontró y avisa de que pueden faltar coincidencias.
        [Fact]
        public async Task SubdirectorioIlegible_DaLosResultadosYAvisaDeQuePuedenFaltar()
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones);
            string raiz = Directory.CreateDirectory(Path.Combine(_directorio, "ilegible")).FullName;
            string cerrado = Directory.CreateDirectory(Path.Combine(raiz, "cerrado")).FullName;
            await File.WriteAllTextAsync(Path.Combine(raiz, "a.txt"), "valor_au3\n");
            await File.WriteAllTextAsync(Path.Combine(cerrado, "b.txt"), "valor_au3\n");
            File.SetUnixFileMode(cerrado, UnixFileMode.None);

            try
            {
                // Act
                string salida = await herramientas.BuscarAsync(_sshd.Sshd.Destino.Clave, "valor_au3", raiz);

                // Assert
                _ = salida.Should().StartWith($"{raiz}/a.txt:1:valor_au3\n\n[Aviso: el motor terminó con código 2 sin mostrar el error")
                    .And.Contain("pueden faltar coincidencias.]\n[motor: ").And.NotContain("b.txt");
            }
            finally
            {
                File.SetUnixFileMode(cerrado, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }
}
