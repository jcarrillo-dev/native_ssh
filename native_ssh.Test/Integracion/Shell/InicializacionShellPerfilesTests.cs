using System.Diagnostics.CodeAnalysis;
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
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // La inicialización del shell con dos shells de login que la estropeaban (medido en Debian 13 y aquí):
    // - zsh sin archivos de arranque abre su asistente para usuarios nuevos (zsh-newuser-install), que espera una tecla y se
    //   come el primer carácter de lo que llega: 'exec bash …' quedaba en 'xec bash …' y la inicialización agotaba su plazo.
    //   Un salto de línea delante se lo come el asistente (y para cualquier otro shell es una línea vacía);
    // - SHELLOPTS con xtrace en el entorno (p. ej. 'set -x; export SHELLOPTS' en el perfil): el bash del 'exec' lo hereda y
    //   la traza de las órdenes del protocolo salía dentro de la salida de los comandos. La inicialización hace 'set +x +v'.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan al final de cada prueba.")]
    public sealed class InicializacionShellPerfilesTests(ITestOutputHelper salida)
    {
        // directorio: el que se fija antes con ssh_set_cwd (con un HOME de la prueba, que no es el de la cuenta, no hay
        // directorio en que empezar sin él).
        private static async Task<ResultadoComando> EjecutarConLoginAsync(string forceCommand, string comando, string? directorio = null)
        {
            using SshdPropio sshd = new(string.Empty, forceCommand);
            OpcionesNativeSsh opciones = sshd.Sshd.Opciones();
            await using GestorSesiones gestor = new(sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            if (directorio is not null)
                _ = await herramientas.FijarDirectorioAsync(sshd.Sshd.Destino.Clave, directorio);
            return await herramientas.EjecutarAsync(sshd.Sshd.Destino.Clave, comando, esperarSegundos: 30).ComoComando();
        }

        [Fact]
        public async Task ZshSinArchivosDeArranque_ElShellSeInicializa()
        {
            // Arrange: un ZDOTDIR vacío (sin .zshrc, .zprofile, .zshenv ni .zlogin): zsh abre su asistente.
            string zdotdir = Directory.CreateTempSubdirectory("ns_zdotdir_").FullName;
            try
            {
                // Act
                ResultadoComando resultado = await EjecutarConLoginAsync($"/usr/bin/env ZDOTDIR={zdotdir} /usr/bin/zsh -l", "echo hola");

                // Assert
                salida.WriteLine($"{resultado.Estado} '{resultado.Salida}' {resultado.Aviso}");
                _ = (resultado.Estado, resultado.Salida).Should().Be((EstadoPeticionEnum.Completado, "hola\n"));
            }
            finally
            {
                Directory.Delete(zdotdir, recursive: true);
            }
        }

        // Abrir el shell no deja rastro en el directorio del usuario: el bash y el zsh de login guardaban en su historial la
        // línea 'exec bash …' al ejecutarla (bash la anexaba a ~/.bash_history, lo creaba si faltaba y cambiaba la fecha de $HOME),
        // también en un destino de solo lectura. Con un HOME de la prueba, sin tocar el del usuario.
        [Fact]
        public async Task BashDeLogin_AbrirElShellNoEscribeSuHistorial()
        {
            // Arrange
            string home = Directory.CreateTempSubdirectory("ns_home_").FullName;
            try
            {
                Directory.SetLastWriteTimeUtc(home, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));

                // Act
                ResultadoComando resultado = await EjecutarConLoginAsync($"/usr/bin/env HOME={home} /usr/bin/bash -l", "echo hola", directorio: "/");

                // Assert
                _ = (resultado.Estado, resultado.Salida).Should().Be((EstadoPeticionEnum.Completado, "hola\n"));
                _ = Directory.GetFileSystemEntries(home).Should().BeEmpty();
                _ = Directory.GetLastWriteTimeUtc(home).Year.Should().Be(2001);
            }
            finally
            {
                Directory.Delete(home, recursive: true);
            }
        }

        [Fact]
        public async Task ZshConHistorialConfigurado_AbrirElShellNoEscribeSuHistorial()
        {
            // Arrange
            string zdotdir = Directory.CreateTempSubdirectory("ns_zdotdir_").FullName;
            string historial = Path.Combine(zdotdir, "historial");
            await File.WriteAllTextAsync(Path.Combine(zdotdir, ".zshrc"), $"HISTFILE={historial}\nSAVEHIST=100\nHISTSIZE=100\n");
            try
            {
                // Act
                ResultadoComando resultado = await EjecutarConLoginAsync($"/usr/bin/env ZDOTDIR={zdotdir} /usr/bin/zsh -l", "echo hola");

                // Assert
                _ = (resultado.Estado, resultado.Salida).Should().Be((EstadoPeticionEnum.Completado, "hola\n"));
                _ = File.Exists(historial).Should().BeFalse();
            }
            finally
            {
                Directory.Delete(zdotdir, recursive: true);
            }
        }

        [Fact]
        public async Task ShelloptsConXtraceExportado_LaSalidaNoLlevaLaTrazaDelProtocolo()
        {
            // Act
            ResultadoComando resultado = await EjecutarConLoginAsync("/usr/bin/env SHELLOPTS=xtrace /bin/bash -l", "echo hola");

            // Assert
            salida.WriteLine($"{resultado.Estado} '{resultado.Salida}' {resultado.Aviso}");
            _ = (resultado.Estado, resultado.Salida).Should().Be((EstadoPeticionEnum.Completado, "hola\n"));
        }
    }
}
