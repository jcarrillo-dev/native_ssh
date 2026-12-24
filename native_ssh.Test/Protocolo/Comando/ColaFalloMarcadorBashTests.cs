using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Protocolo.Comando
{
    // Si un comando redefine 'kill' y 'exit' como funciones en el shell de la sesión y redirige stdout a /dev/full, el printf del
    // marcador final en T falla con ENOSPC: T mata al shell padre con el 'kill -s KILL "$2"' de su propio bash limpio antes de
    // salir con 96, de modo que ninguna línea tecleada detrás llega a ejecutarse.
    [SupportedOSPlatform("linux")]
    public sealed class ColaFalloMarcadorBashTests : IDisposable
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_colafull_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task Cola_ConPrintfDelMarcadorFallandoYKillRedefinido_MataAlShellConSigkillSinEjecutarLoSiguiente()
        {
            // Arrange
            string testigo = Path.Combine(_directorio, "no_debe_crearse");
            using BashProtocoloPrueba bash = await BashProtocoloPrueba.AbrirAsync(_directorio, Limite);
            Guid id1 = Guid.NewGuid();

            // Act
            await bash.EscribirAsync(w => ConstructorComando.EscribirComando(
                "kill() { :; }; exit() { :; }; exec >/dev/full",
                id1,
                bash.Centinela,
                w,
                bash.Identidad,
                bash.Rutas,
                esperado: null));
            (_, int codigoSalida) = await bash.TerminarAsync(Encoding.UTF8.GetBytes($"touch {ConstructorComando.Q(testigo)}\n"), isConCentinela: true, Limite);

            // Assert
            _ = codigoSalida.Should().Be(137, "T mata al shell de la sesión con SIGKILL cuando no puede imprimir el marcador final");
            _ = File.Exists(testigo).Should().BeFalse("ninguna línea posterior puede ejecutarse tras fallar el marcador final");
        }
    }
}
