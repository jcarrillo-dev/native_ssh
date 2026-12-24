using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // Por el binario: el error de ssh_find cuando find sale con 2 o más cita el final de su stderr, como mucho sus últimos 1000
    // bytes (el script los corta con tail -c en el servidor), y si el script cortó, quita lo de antes del primer salto para empezar
    // en una línea entera. Saber si cortó contando los bytes del texto ya decodificado fallaba con bytes que no son UTF-8: cada uno
    // se decodifica a U+FFFD, que son tres, y un stderr que llegó entero (de 700 bytes, aquí) contaba como cortado y perdía su
    // primera línea. Un find del PATH de la prueba, con la bandera, escribe ese stderr y sale con 2; sin ella, el de verdad.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class FindErrorNoUtf8BinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_findnoutf8_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_cliente is not null)
                    await _cliente.DisposeAsync();
                _sshd?.Dispose();
            }
            finally
            {
                Directory.Delete(_directorio, recursive: true);
            }
        }

        [Fact]
        public async Task StderrEnteroConBytesQueNoSonUtf8_NoPierdeSuPrimeraLinea()
        {
            // Arrange: la primera línea lleva 200 bytes 0xFF (600 al decodificarlos); el stderr entero, unos 700 bytes.
            using MemoryStream errores = new();
            errores.Write("find: './PRIMERA_LINEA_"u8);
            errores.Write(Enumerable.Repeat((byte)0xFF, 200).ToArray());
            errores.Write("': Permission denied\n"u8);
            for (int i = 0; i < 9; i++)
                errores.Write(Encoding.ASCII.GetBytes($"find: './relleno_{i}_xxxxxxxxxxxxxxxxxxxxxxxx': Permission denied\n"));
            errores.Write("find: './ULTIMA_LINEA': Permission denied\n"u8);
            _ = errores.Length.Should().BeLessThan(1000, "el stderr llega entero: el script no lo corta");

            // Act
            string mensaje = await BuscarConFindQueFallaAsync(errores.ToArray());

            // Assert
            using (new AssertionScope())
            {
                _ = mensaje.Should().Contain("find no terminó bien (código 2)");
                _ = mensaje.Should().Contain("PRIMERA_LINEA", "el stderr llegó entero: su primera línea se cita");
                _ = mensaje.Should().Contain("ULTIMA_LINEA");
            }
        }

        // El borde: un stderr de 999 bytes, que con el salto y el código detrás son justo los 1001 que guardaba el script. Llegó
        // entero, y contar los bytes no lo distinguía de uno cortado: se quitaba su primera línea.
        [Fact]
        public async Task StderrEnteroDeJustoElMaximo_NoPierdeSuPrimeraLinea()
        {
            // Arrange
            StringBuilder errores = new("find: './PRIMERA_LINEA': Permission denied\n");
            for (int i = 0; errores.Length + 60 < 999; i++)
                _ = errores.Append(CultureInfo.InvariantCulture, $"find: './relleno_{i:00}_xxxxxxxxxxxxxxxx': Permission denied\n");
            string ultima = "find: './ULTIMA_LINEA_" + new string('z', 999 - errores.Length - "find: './ULTIMA_LINEA_': Permission denied\n".Length) + "': Permission denied\n";
            _ = errores.Append(ultima);
            _ = errores.Length.Should().Be(999);

            // Act
            string mensaje = await BuscarConFindQueFallaAsync(Encoding.ASCII.GetBytes(errores.ToString()));

            // Assert
            using (new AssertionScope())
            {
                _ = mensaje.Should().Contain("find no terminó bien (código 2)");
                _ = mensaje.Should().Contain("PRIMERA_LINEA", "el stderr llegó entero: su primera línea se cita");
                _ = mensaje.Should().Contain("ULTIMA_LINEA");
            }
        }

        // ssh_find por el binario con un find del PATH de la prueba que, con la bandera, escribe 'errores' en stderr y sale con 2
        // (sin ella, el de verdad); devuelve el mensaje de error.
        private async Task<string> BuscarConFindQueFallaAsync(byte[] errores)
        {
            string archivoErrores = Path.Combine(_directorio, "find_errores.bin");
            await File.WriteAllBytesAsync(archivoErrores, errores);
            string busqueda = Directory.CreateDirectory(Path.Combine(_directorio, "busqueda")).FullName;
            string bin = Directory.CreateDirectory(Path.Combine(_directorio, "bin")).FullName;
            File.SetUnixFileMode(_directorio, (UnixFileMode)0b111_101_101);
            string find = Path.Combine(bin, "find");
            string bandera = Path.Combine(_directorio, "bandera");
            await File.WriteAllTextAsync(find, $"#!/bin/bash\n[ -e '{bandera}' ] || exec /usr/bin/find \"$@\"\ncat '{archivoErrores}' >&2\nexit 2\n");
            ArchivoEjecutable.Reinstalar(find, (UnixFileMode)0b111_101_101);
            _sshd = new SshdPropio($"SetEnv PATH={bin}:/usr/bin:/bin");
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Path.Combine(_directorio, "bandeja")
            });
            // La sesión ya abierta (el shell y lo que corre al abrirlo, con el find de verdad) antes de la bandera.
            (bool isErrorExec, string exec) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _sshd.Sshd.Destino.Clave, ["comando"] = "true" });
            _ = isErrorExec.Should().BeFalse(exec);
            await File.WriteAllTextAsync(bandera, string.Empty);
            (bool isError, string mensaje) = await _cliente.LlamarAsync("ssh_find", new JsonObject { ["destino"] = _sshd.Sshd.Destino.Clave, ["patron"] = "*.conf", ["ruta"] = busqueda });
            salida.WriteLine(mensaje);
            _ = isError.Should().BeTrue(mensaje);
            return mensaje;
        }
    }
}
