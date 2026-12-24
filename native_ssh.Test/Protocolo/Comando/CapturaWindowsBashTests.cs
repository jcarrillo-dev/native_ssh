using System.Buffers;
using System.Diagnostics;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Protocolo.Comando
{
    // La línea de captura del shell PTY (la primera que ejecuta el bash de la sesión tras la inicialización, antes de
    // ningún comando) delata el bash de Git Bash, MSYS2 o Cygwin (OSTYPE cygwin o msys) en la cabecera de su identidad, que
    // entonces no es válida (la inicialización falla cerrada y SesionShell da el error de Windows). Con un bash real: bash
    // conserva el OSTYPE que recibe en el entorno, así se simula.
    [Trait("Categoria", "SoloLinux")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public sealed class CapturaWindowsBashTests : IDisposable
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(30);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_captura_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        // También con OSTYPE=linux-gnu heredado del entorno, 'uname -s' (MINGW*, MSYS*, CYGWIN*; aquí un
        // uname falso en el PATH) lo delata.
        [Theory]
        [InlineData("cygwin", null, true)]
        [InlineData("msys", null, true)]
        [InlineData("linux-gnu", null, false)]
        [InlineData("linux-gnu", "MINGW64_NT-10.0-26100", true)]
        [InlineData("linux-gnu", "MSYS_NT-10.0-26100", true)]
        [InlineData("linux-gnu", "CYGWIN_NT-10.0-26100", true)]
        [InlineData("linux-gnu", "Linux", false)]
        public async Task CapturaConElBashDeWindows_LaIdentidadLoDelata(string ostype, string? uname, bool isWindows)
        {
            // Arrange
            Guid id = Guid.NewGuid();
            Guid testigo = IdentidadShell.NuevoTestigo();
            Guid centinela = IdentidadShell.NuevoTestigo();
            ArrayBufferWriter<byte> entrada = new();
            ConstructorComando.EscribirCapturaPath(id, testigo, centinela, entrada);
            // La cola de la captura espera un centinela tras su marcador.
            ConstructorComando.EscribirLineaCentinela(centinela, entrada);
            string fichero = Path.Combine(_directorio, "entrada");
            await File.WriteAllBytesAsync(fichero, entrada.WrittenSpan.ToArray());
            ProcessStartInfo inicio = new("bash", ["--norc", "--noprofile", "-c", "exec bash --norc --noprofile -s < \"$1\"", "ns", fichero]) { RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.Environment["OSTYPE"] = ostype;
            if (uname is not null)
            {
                string programa = Path.Combine(_directorio, "uname");
                await File.WriteAllTextAsync(programa, $"#!/bin/sh\necho '{uname}'\n");
                ArchivoEjecutable.Reinstalar(programa, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                inicio.Environment["PATH"] = _directorio + ":" + Environment.GetEnvironmentVariable("PATH");
            }

            // Act
            using Process bash = Process.Start(inicio)!;
            Task<string> errores = bash.StandardError.ReadToEndAsync();
            string salida = await bash.StandardOutput.ReadToEndAsync().WaitAsync(Limite);
            await bash.WaitForExitAsync().WaitAsync(Limite);

            // Assert
            _ = salida.Contains(ConstructorComando.MarcaIdentidadWindows, StringComparison.Ordinal).Should().Be(isWindows, await errores);
            _ = salida.Contains($"__NSI_{id:N}_", StringComparison.Ordinal).Should().Be(!isWindows);
        }
    }
}
