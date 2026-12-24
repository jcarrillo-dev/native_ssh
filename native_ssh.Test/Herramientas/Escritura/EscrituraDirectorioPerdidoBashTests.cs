using System.Buffers;
using System.Diagnostics;
using System.Text;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // El script de las escrituras por el shell (ScriptEscritura), por el lanzador (ConstructorComando.LANZADOR), con un
    // bash real de la máquina, con HOME, __NS_CWD y el directorio del proceso propios de la prueba. Recibe siempre la ruta absoluta
    // (las relativas las resuelve native_ssh: con el directorio fijado o el $HOME capturado), así que ninguno de los tres decide
    // qué archivo se toca: si el directorio de la ruta ya no existe, no se escribe en ningún sitio. Antes, con una ruta
    // relativa, entraba en __NS_CWD o en '~' y, si el 'cd ~' fallaba, escribía donde estuviera el shell. El mismo envoltorio
    // llevan la escritura volcada y la lectura previa de ssh_replace_file_content.
    [Trait("Categoria", "SoloLinux")]
    public sealed class EscrituraDirectorioPerdidoBashTests : IDisposable
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(60);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_escdir_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private async Task<(int Codigo, string Errores)> EscribirAsync(string ruta, string? directorioTrabajo, string home, string cwdProceso)
        {
            // Como al enviarlo SesionShell: el lanzador por las rutas medidas y, por su entrada, las líneas con el script, sus
            // argumentos y los datos.
            ScriptHerramienta herramienta = HerramientasSsh.ScriptEscritura($"'{ruta}'", "hola\n"u8.ToArray(), isSudo: false, isSobrescribir: true, Guid.NewGuid().ToString("N"));
            RutasShell rutas = new("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", "500:5:bf:8a3b:3:1c:7f:15:4:0:1:0:11:13:1a:0:12:f:17:16:0:0:0");
            string nonce = Guid.NewGuid().ToString("N");
            string comando = ConstructorComando.InvocacionLanzador(rutas, nonce, herramienta, new EntornoHerramienta(EntornoHerramienta.PathPorDefecto, home));
            ArrayBufferWriter<byte> lineas = new();
            ConstructorComando.EscribirLineasHerramienta(nonce, herramienta, isSinSudo: false, lineas);
            ProcessStartInfo inicio = new("bash", ["--norc", "--noprofile", "-c", comando])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = cwdProceso,
            };
            inicio.Environment["HOME"] = home;
            if (directorioTrabajo is null)
                _ = inicio.Environment.Remove("__NS_CWD");
            else
                inicio.Environment["__NS_CWD"] = directorioTrabajo;

            using Process bash = Process.Start(inicio)!;
            await bash.StandardInput.WriteAsync(Encoding.UTF8.GetString(lineas.WrittenSpan));
            bash.StandardInput.Close();
            Task<string> salida = bash.StandardOutput.ReadToEndAsync();
            string errores = await bash.StandardError.ReadToEndAsync().WaitAsync(Limite);
            _ = await salida.WaitAsync(Limite);
            await bash.WaitForExitAsync().WaitAsync(Limite);
            return (bash.ExitCode, errores);
        }

        // La ruta absoluta en un directorio que ya no existe: no se escribe en ningún sitio, ni en $HOME ni en __NS_CWD ni donde
        // estuviera el shell; sale con un código distinto de 0.
        [Fact]
        public async Task DirectorioDeLaRutaBorrado_NoEscribeEnHomeNiEnOtroSitio()
        {
            // Arrange
            string home = Directory.CreateDirectory(Path.Combine(_directorio, "home")).FullName;
            string otro = Directory.CreateDirectory(Path.Combine(_directorio, "otro")).FullName;
            string trabajo = Directory.CreateDirectory(Path.Combine(_directorio, "trabajo")).FullName;
            string borrado = Path.Combine(_directorio, "borrado");

            // Act
            (int codigo, string errores) = await EscribirAsync(Path.Combine(borrado, "f.txt"), trabajo, home, otro);

            // Assert
            _ = codigo.Should().NotBe(0, errores);
            _ = File.Exists(Path.Combine(home, "f.txt")).Should().BeFalse();
            _ = File.Exists(Path.Combine(otro, "f.txt")).Should().BeFalse();
            _ = File.Exists(Path.Combine(trabajo, "f.txt")).Should().BeFalse();
        }

        // Con la ruta absoluta, la escritura va a ella, con __NS_CWD en otro directorio o sin ella, y nada a $HOME ni a donde
        // esté el proceso.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RutaAbsoluta_EscribeDondeDiceSeaCualSeaElDirectorioDelShell(bool isConNsCwd)
        {
            // Arrange
            string home = Directory.CreateDirectory(Path.Combine(_directorio, "home")).FullName;
            string otro = Directory.CreateDirectory(Path.Combine(_directorio, "otro")).FullName;
            string trabajo = Directory.CreateDirectory(Path.Combine(_directorio, "trabajo")).FullName;
            string destino = Directory.CreateDirectory(Path.Combine(_directorio, "destino")).FullName;

            // Act
            (int codigo, string errores) = await EscribirAsync(Path.Combine(destino, "f.txt"), isConNsCwd ? trabajo : null, home, otro);

            // Assert
            _ = codigo.Should().Be(0, errores);
            _ = File.ReadAllText(Path.Combine(destino, "f.txt")).Should().Be("hola\n");
            _ = new[] { home, otro, trabajo }.Should().AllSatisfy(d => File.Exists(Path.Combine(d, "f.txt")).Should().BeFalse());
        }
    }
}
