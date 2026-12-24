using System.Diagnostics;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // docs/herramientas.md: el temporal de una subida va en un directorio 0700 y del usuario, y uno que no es un archivo regular propio con un
    // solo enlace se descarta, nunca se escribe en él. Con bash real; lo de otro usuario, con el root simulado: quien se conecta como root sí
    // puede entrar en un directorio 0700 ajeno, y es a quien protege esa comprobación.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class TemporalRemotoAjenoTests : IDisposable
    {
        private const string Nombre = "x.parcial";
        private const string Entrada = "NUEVO";
        private const string Intacto = "no tocar\n";

        private readonly string _directorio = Directory.CreateTempSubdirectory("ns_remoto_").FullName;

        private string Prefijo => Path.Combine(_directorio, "var", "ns");

        private string Victima => Path.Combine(_directorio, "victima.txt");

        private string Guion => Path.Combine(_directorio, "guion.sh");

        public TemporalRemotoAjenoTests()
        {
            _ = Directory.CreateDirectory(Path.GetDirectoryName(Prefijo)!);
            File.WriteAllText(Victima, Intacto);
            File.WriteAllText(Guion, HerramientasSsh.ConstruirScriptPrepararSubida("/srv/a", Prefijo, Nombre, Entrada.Length, 65536, isSobrescribir: true, isBarrer: false, minutos: 1440, isEscribirEntrada: true));
        }

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        // El directorio de temporales del usuario 'u', como lo deja una subida anterior.
        private string Subidas(string u)
        {
            string dir = Path.Combine($"{Prefijo}-{u}", "subidas");
            _ = Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode($"{Prefijo}-{u}", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return dir;
        }

        // El guion con la entrada nueva; si no termina (una FIFO sin lector), código 124. isConEntrada: false con un guion que no la lee, porque
        // puede acabar antes de que se le escriba (EPIPE).
        private async Task<(int Codigo, string Salida, string Errores)> PrepararAsync(bool isConEntrada = true)
        {
            using Process proceso = Process.Start(new ProcessStartInfo("timeout", ["20", "bash", Guion]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            Task<string> salida = proceso.StandardOutput.ReadToEndAsync();
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            if (isConEntrada)
                await proceso.StandardInput.WriteAsync(Entrada);

            proceso.StandardInput.Close();
            await proceso.WaitForExitAsync();
            return (proceso.ExitCode, await salida, await errores);
        }

        [Theory]
        [InlineData("ln -s -- \"$1\" \"$2\"")]
        [InlineData("ln -- \"$1\" \"$2\"")]
        [InlineData("mkfifo -- \"$2\"")]
        public async Task ElTemporalNoEsUnArchivoRegularConUnSoloEnlace_SeDescartaSinEscribirEnEl(string poner)
        {
            // Arrange
            string temporal = Path.Combine(Subidas(Environment.UserName), Nombre);
            using (Process proceso = Process.Start("bash", ["-c", poner, "ns", Victima, temporal]))
                await proceso.WaitForExitAsync();

            // Act
            (int codigo, _, string errores) = await PrepararAsync();

            // Assert
            _ = codigo.Should().Be(0, errores);
            _ = (await File.ReadAllTextAsync(Victima)).Should().Be(Intacto);
            FileInfo nuevo = new(temporal);
            _ = nuevo.LinkTarget.Should().BeNull();
            _ = (await File.ReadAllTextAsync(temporal)).Should().Be(Entrada);
        }

        // Un origen que ahora es más corto: sin recortar lo que ya había, el temporal no cuadraría nunca con él.
        [Fact]
        public async Task ElTemporalEsMasLargoQueElOrigen_SeRecorta()
        {
            // Arrange
            string temporal = Path.Combine(Subidas(Environment.UserName), Nombre);
            await File.WriteAllTextAsync(temporal, "0123456789");
            await File.WriteAllTextAsync(Guion, HerramientasSsh.ConstruirScriptPrepararSubida("/srv/a", Prefijo, Nombre, 4, 65536, isSobrescribir: true, isBarrer: false, minutos: 1440));

            // Act
            (int codigo, string salida, string errores) = await PrepararAsync(isConEntrada: false);

            // Assert
            _ = codigo.Should().Be(0, errores);
            _ = (await File.ReadAllTextAsync(temporal)).Should().Be("0123");
            _ = salida.Should().Contain("\nS 4\n");
        }

        // preparar: deja como de otro usuario (uid 1) el directorio que recibe en $1 (el de temporales), $2 (el que lo contiene) o el temporal.
        [Theory]
        [InlineData("chown 1:1 -- \"$1\"", 5, "no es un directorio de tu usuario")]
        [InlineData("chown 1:1 -- \"$1/subidas\"", 5, "no es un directorio de tu usuario")]
        [InlineData("chmod 777 -- \"$2\"; chown 1:1 -- \"$2\"", 5, "no tiene el bit sticky ni es tuyo")]
        [InlineData("printf ajeno > \"$1/subidas/x.parcial\"; chown 1:1 -- \"$1/subidas/x.parcial\"", 0, "")]
        public void ConectadoComoRoot_LoDeOtroUsuarioNoSeUsa(string preparar, int codigo, string error)
        {
            SudoSimulado.ExigirOtrosUsuarios();

            // Arrange
            string raiz = Path.GetDirectoryName(Subidas("root"))!;
            string temporal = Path.Combine(raiz, "subidas", Nombre);

            // Act: el código, los dueños del temporal y su contenido; al final todo vuelve a ser del usuario, para poder borrarlo.
            string salida = SudoSimulado.ComoRoot(
                "exec 2>&1; " + preparar + "; printf NUEVO | timeout 20 bash \"$3\" > \"$3.salida\" 2> \"$3.errores\"; printf 'codigo=%s dueno=%s contenido=%s\\n' \"${PIPESTATUS[1]}\" \"$(stat -c %u -- \"$4\" 2>/dev/null)\" \"$(cat -- \"$4\" 2>/dev/null)\"; chown -R 0:0 -- \"$2\"",
                raiz, Path.GetDirectoryName(Prefijo)!, Guion, temporal);

            // Assert
            _ = salida.Should().Be(codigo == 0 ? "codigo=0 dueno=0 contenido=NUEVO\n" : $"codigo={codigo} dueno= contenido=\n", File.ReadAllText(Guion + ".errores"));
            string errores = File.ReadAllText(Guion + ".errores");
            _ = errores.Contains(error, StringComparison.Ordinal).Should().BeTrue(errores);
        }
    }
}
