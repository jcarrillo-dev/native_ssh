using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Falsos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.SetCwd
{
    // La validación de ssh_set_cwd en un shell sano: entra en el directorio y compara con él por el sistema de archivos
    // ('-ef'), así que la entrada tiene que resolverse igual que la comparación (física, sin CDPATH) y el directorio de partida
    // de una relativa no puede perder nada. Antes, con 'cd' lógico, CDPATH o un directorio actual terminado en salto de línea,
    // fallaba con una causa falsa (un 'cd' desactivado) y mandaba a ssh_reset_shell, que no arreglaba nada.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class SetCwdValidacionTests(ITestOutputHelper salida) : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_setcwd_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private string Dir(string relativa) => Directory.CreateDirectory(Path.Combine(_directorio, relativa)).FullName;

        // Desde un directorio cuyo nombre termina en salto de línea, una relativa: el directorio de partida conserva el salto.
        [Fact]
        public async Task Relativa_DesdeUnDirectorioTerminadoEnSalto_SeFija()
        {
            // Arrange
            string conSalto = Dir("con_salto\n");
            _ = Dir("con_salto\n/hijo");
            await using ServidorBashLocal servidor = new(_directorio, _directorio);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));
            _ = (await h.FijarDirectorioAsync(ServidorBashLocal.Destino, conSalto)).Directorio.Should().Be(conSalto);

            // Act
            Exception? error = await Record.ExceptionAsync(async () => salida.WriteLine((await h.FijarDirectorioAsync(ServidorBashLocal.Destino, "hijo")).Mensaje));

            // Assert
            _ = error.Should().BeNull(error?.Message);
            _ = servidor.Gestor.ListarSesiones()[0].DirectorioTrabajo.Should().Be(conSalto + "/hijo");
        }

        // 'enlace/..' se resuelve como el sistema de archivos (el padre del destino del enlace), igual que las comprobaciones.
        [Fact]
        public async Task EnlaceYPuntos_SeResuelveComoElSistemaDeArchivos()
        {
            // Arrange
            string real = Dir("real");
            _ = Dir("real/sub");
            string hermanoReal = Dir("real/hermano");
            _ = Dir("hermano");
            _ = Directory.CreateSymbolicLink(Path.Combine(_directorio, "enlace"), Path.Combine(real, "sub"));
            await using ServidorBashLocal servidor = new(_directorio, _directorio);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));

            // Act
            Exception? error = await Record.ExceptionAsync(async () => salida.WriteLine((await h.FijarDirectorioAsync(ServidorBashLocal.Destino, $"{_directorio}/enlace/../hermano")).Mensaje));

            // Assert
            _ = error.Should().BeNull(error?.Message);
            _ = servidor.Gestor.ListarSesiones()[0].DirectorioTrabajo.Should().Be(hermanoReal);
        }

        // '..' con un $HOME que es un enlace: el padre del directorio de verdad.
        [Fact]
        public async Task PuntosPuntos_ConHomeEnlace_SeFijaElPadreFisico()
        {
            // Arrange
            string homes = Dir("srv/homes");
            string anaReal = Dir("srv/homes/ana");
            string home = Path.Combine(Dir("home"), "ana");
            _ = Directory.CreateSymbolicLink(home, anaReal);
            await using ServidorBashLocal servidor = new(home, home);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));

            // Act
            Exception? error = await Record.ExceptionAsync(async () => salida.WriteLine((await h.FijarDirectorioAsync(ServidorBashLocal.Destino, "..")).Mensaje));

            // Assert
            _ = error.Should().BeNull(error?.Message);
            _ = servidor.Gestor.ListarSesiones()[0].DirectorioTrabajo.Should().Be(homes);
        }

        // Con CDPATH en el shell, una relativa es la del directorio de trabajo, no la de CDPATH.
        [Fact]
        public async Task ConCdpath_LaRelativaEsLaDelDirectorioDeTrabajo()
        {
            // Arrange
            string base_ = Dir("base");
            string comun = Dir("base/comun");
            string otro = Dir("otro_cdpath");
            _ = Dir("otro_cdpath/comun");
            await using ServidorBashLocal servidor = new(_directorio, _directorio);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));
            _ = await h.EjecutarAsync(ServidorBashLocal.Destino, $"export CDPATH='{otro}'", 20, 20);
            _ = (await h.FijarDirectorioAsync(ServidorBashLocal.Destino, base_)).Directorio.Should().Be(base_);

            // Act
            Exception? error = await Record.ExceptionAsync(async () => salida.WriteLine((await h.FijarDirectorioAsync(ServidorBashLocal.Destino, "comun")).Mensaje));

            // Assert
            _ = error.Should().BeNull(error?.Message);
            _ = servidor.Gestor.ListarSesiones()[0].DirectorioTrabajo.Should().Be(comun);
        }
    }

    // Lo mismo en un destino de solo lectura, donde la validación va por un canal aparte y no hay shell: con el sshd local.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class SetCwdValidacionSoloLecturaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_setcwd_ro_{Guid.NewGuid():N}")).FullName;
        private readonly SshdPropio _sshd = new(string.Empty);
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

        [Fact]
        public async Task EnlaceYPuntos_EnSoloLectura_SeResuelveComoElSistemaDeArchivos()
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear("127.0.0.1", out DestinosSoloLectura configurada, out string? errorConfiguracion).Should().BeTrue(errorConfiguracion);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { SoloLectura = configurada, SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion() };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            string real = Directory.CreateDirectory(Path.Combine(_directorio, "real")).FullName;
            _ = Directory.CreateDirectory(Path.Combine(real, "sub"));
            string hermanoReal = Directory.CreateDirectory(Path.Combine(real, "hermano")).FullName;
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "hermano"));
            _ = Directory.CreateSymbolicLink(Path.Combine(_directorio, "enlace"), Path.Combine(real, "sub"));

            // Act
            Exception? error = await Record.ExceptionAsync(async () => salida.WriteLine((await h.FijarDirectorioAsync(_sshd.Sshd.Destino.Clave, $"{_directorio}/enlace/../hermano")).Mensaje));

            // Assert
            _ = error.Should().BeNull(error?.Message);
            _ = _gestor.ListarSesiones()[0].DirectorioTrabajo.Should().Be(hermanoReal);
        }
    }

    // CDPATH en el entorno de los canales exec (SetEnv hace de perfil): un 'cd' relativo de ssh_list_dir o ssh_find a la ruta
    // pedida iba al directorio de CDPATH con el mismo nombre, no al del directorio de trabajo. Con el sshd local.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class CanalesExecCdpathTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cdpath_exec_{Guid.NewGuid():N}")).FullName;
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

        [Fact]
        public async Task ListDirYFind_ConCdpathEnElEntorno_RecorrenElDelDirectorioDeTrabajo()
        {
            // Arrange
            string base_ = Directory.CreateDirectory(Path.Combine(_directorio, "base", "comun")).Parent!.FullName;
            string otro = Directory.CreateDirectory(Path.Combine(_directorio, "otro", "comun")).Parent!.FullName;
            File.WriteAllText(Path.Combine(base_, "comun", "de_base.txt"), "b\n");
            File.WriteAllText(Path.Combine(otro, "comun", "de_otro.txt"), "o\n");
            _sshd = new SshdPropio($"SetEnv CDPATH={otro}");
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            _ = (await h.FijarDirectorioAsync(destino, base_)).Directorio.Should().Be(base_);

            // Act
            string listado = await h.ListarDirectoriosAsync(destino, "comun", incluirArchivos: true);
            string encontrados = await h.BuscarPorNombreAsync(destino, "*.txt", "comun");

            // Assert
            salida.WriteLine($"listado:\n{listado}\nencontrados:\n{encontrados}");
            _ = listado.Should().Contain("de_base.txt").And.NotContain("de_otro.txt");
            _ = encontrados.Should().Contain("de_base.txt").And.NotContain("de_otro.txt");
        }

        // 'enlace/..' en ssh_list_dir y ssh_find: el padre del destino del enlace, como lo miran sus comprobaciones y las demás
        // herramientas (el núcleo), no el directorio del enlace (el 'cd' lógico de bash).
        [Fact]
        public async Task ListDirYFind_ConEnlaceYPuntos_RecorrenElDirectorioFisico()
        {
            // Arrange
            string real = Directory.CreateDirectory(Path.Combine(_directorio, "real", "sub")).Parent!.FullName;
            _ = Directory.CreateDirectory(Path.Combine(real, "hermano"));
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "hermano"));
            File.WriteAllText(Path.Combine(real, "hermano", "fisico.txt"), "f\n");
            File.WriteAllText(Path.Combine(_directorio, "hermano", "logico.txt"), "l\n");
            _ = Directory.CreateSymbolicLink(Path.Combine(_directorio, "enlace"), Path.Combine(real, "sub"));
            _sshd = new SshdPropio(string.Empty);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            _ = await h.FijarDirectorioAsync(destino, _directorio);

            // Act
            string listado = await h.ListarDirectoriosAsync(destino, "enlace/../hermano", incluirArchivos: true);
            string encontrados = await h.BuscarPorNombreAsync(destino, "*.txt", "enlace/../hermano");

            // Assert
            salida.WriteLine($"listado:\n{listado}\nencontrados:\n{encontrados}");
            _ = listado.Should().Contain("fisico.txt").And.NotContain("logico.txt");
            _ = encontrados.Should().Contain("fisico.txt").And.NotContain("logico.txt");
        }
    }
}
