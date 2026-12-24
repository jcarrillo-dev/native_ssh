using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // Lo que el servidor da antes del tapado, en las transferencias: el directorio de partida de la conexión (el de la cuenta,
    // físico, 'cd -P' y 'pwd -P') se llama 'casa_' + ESC + el secreto de ssh_input, y una subida y una bajada relativas fallan
    // citando la ruta. La limpieza de escapes se comería ESC y la primera letra del secreto si se limpiara antes de taparlo, y
    // el resto ya no se reconocería. El home de prueba del sshd no admite ese nombre (sshd-local.sh, ruta_segura): se
    // sustituye, antes de la primera conexión, por un enlace a ese directorio.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IDisposable si hay IAsyncLifetime).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class AntesDelTapadoTransferenciaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Secreto = "Hq4Zt8Nc2Vb7Jw5Ls9";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_antesdeltapado_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;
        private string? _homeApartado;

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
                // El home de prueba vuelve a su sitio antes de parar el sshd, que lo borra.
                if (_sshd is not null && _homeApartado is not null)
                {
                    File.Delete(_sshd.Sshd.HomePruebas);
                    Directory.Move(_homeApartado, _sshd.Sshd.HomePruebas);
                }

                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        // Un trozo del secreto de 4 bytes o más en 'texto'.
        private static string? Trozo(string texto)
        {
            for (int i = 0; i + 4 <= Secreto.Length; i++)
                if (texto.Contains(Secreto.Substring(i, 4), StringComparison.Ordinal))
                    return Secreto.Substring(i, 4);
            return null;
        }

        // El sshd con el home de prueba cambiado por un enlace a 'casa_' + ESC + el secreto, la bandeja, y el secreto ya enviado
        // con secreto=true (por el shell, que abre la conexión y mide su directorio de partida).
        private async Task<(HerramientasSsh Herramientas, string Destino)> PrepararAsync()
        {
            _sshd = new SshdPropio(string.Empty);
            string casa = Directory.CreateDirectory(Path.Combine(_directorio, "casa_\u001b" + Secreto)).FullName;
            _homeApartado = ApartarHomeYEnlazar(_sshd.Sshd.HomePruebas, casa);
            string bandeja = Path.Combine(_directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directorio in (string[])[bandeja, Path.Combine(bandeja, "send"), Path.Combine(bandeja, "recv")])
                File.SetUnixFileMode(Directory.CreateDirectory(directorio).FullName, SoloDueno);
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = bandeja, PrefijoParciales = Path.Combine(_directorio, "parciales", "ns") };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            ResultadoComando lectura = await h.EjecutarAsync(destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            return (h, destino);
        }

        // Aparta el home de prueba del sshd ('home') y deja en su sitio un enlace a 'casa'; devuelve dónde quedó el home. Solo un
        // home de prueba: un ns_home_* directamente en el temporal de las pruebas (como SshdLocal.BorrarHomePruebas). Cualquier
        // otro directorio, se niega antes de mover nada: si SshdPropio pasara a dar otro home (la cuenta de pruebas), la prueba
        // movería el de verdad.
        private static string ApartarHomeYEnlazar(string home, string casa)
        {
            string ruta = Path.GetFullPath(home).TrimEnd('/');
            string temporal = Path.GetFullPath(Path.GetTempPath()).TrimEnd('/');
            if (!Path.GetFileName(ruta).StartsWith("ns_home_", StringComparison.Ordinal) || !string.Equals(Path.GetDirectoryName(ruta), temporal, StringComparison.Ordinal))
                throw new InvalidOperationException($"No es un home de prueba del sshd: {ruta}");

            string apartado = home + "_apartado";
            Directory.Move(home, apartado);
            _ = File.CreateSymbolicLink(home, casa);
            return apartado;
        }

        private void Comprobar(string mensaje)
        {
            salida.WriteLine($"«{mensaje}»");
            _ = mensaje.Should().Contain("casa_", "el error cita la ruta, que pasa por ese directorio");
            _ = Trozo(mensaje).Should().BeNull("ningún trozo del secreto");
            _ = mensaje.Should().Contain(TapadoSecretos.Marca, "el secreto de la ruta, tapado entero");
        }

        // Solo se aparta un home de prueba del sshd (un ns_home_* directamente en el temporal de las pruebas). Con otro directorio
        // se niega antes de mover nada; aquí, directorios de esta prueba en su temporal (NUNCA uno real del usuario).
        [Theory]
        [InlineData("otro")]
        [InlineData("sub/ns_home_x")]
        public void ApartarHome_FueraDeUnHomeDePrueba_NoMueveNada(string relativo)
        {
            // Arrange
            string home = Directory.CreateDirectory(Path.Combine(_directorio, relativo)).FullName;
            string casa = Directory.CreateDirectory(Path.Combine(_directorio, "casa")).FullName;

            // Act
            Exception? error = Record.Exception(() => ApartarHomeYEnlazar(home, casa));

            // Assert
            _ = error.Should().BeOfType<InvalidOperationException>();
            _ = new DirectoryInfo(home).LinkTarget.Should().BeNull("el directorio sigue en su sitio, sin enlace");
            _ = Directory.Exists(home + "_apartado").Should().BeFalse();
        }

        [Fact]
        public async Task BajadaRelativa_DirectorioDePartidaConEscYElSecreto_ElErrorNoDejaVerNingunTrozo()
        {
            // Arrange
            (HerramientasSsh h, string destino) = await PrepararAsync();

            // Act
            Exception? error = await Record.ExceptionAsync(() => PorElFiltro(() => h.BajarArchivoAsync(destino, "no_existe.bin", "no_existe.bin", esperarSegundos: 60)));

            // Assert
            Comprobar(error.Should().BeOfType<NativeSshException>().Which.Message);
        }

        [Fact]
        public async Task SubidaRelativa_DirectorioDePartidaConEscYElSecreto_ElErrorNoDejaVerNingunTrozo()
        {
            // Arrange
            (HerramientasSsh h, string destino) = await PrepararAsync();
            await File.WriteAllTextAsync(Path.Combine(_directorio, "bandeja", "send", "subida.txt"), "contenido\n");

            // Act
            Exception? error = await Record.ExceptionAsync(() => PorElFiltro(() => h.SubirArchivoAsync(destino, "subida.txt", "no_existe/subida.txt", esperarSegundos: 60)));

            // Assert
            Comprobar(error.Should().BeOfType<NativeSshException>().Which.Message);
        }
    }
}
