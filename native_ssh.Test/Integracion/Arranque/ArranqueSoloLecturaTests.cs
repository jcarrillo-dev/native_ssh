using System.Diagnostics;
using System.Text;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Arranque
{
    // Con una entrada de NATIVE_SSH_SOLO_LECTURA que no se entiende, el binario no arranca (ni por stdio ni por HTTP): sale
    // con código 2 y solo el mensaje que la nombra, sin el volcado de pila de una excepción sin capturar. El mensaje llega en
    // UTF-8 (también en Windows, sea cual sea la página de códigos de la consola).
    [Trait("Categoria", "Integracion")]
    public sealed class ArranqueSoloLecturaTests
    {
        [Theory]
        [InlineData("root@prod@")]
        [InlineData("prod, mal entrada")]
        [InlineData("root@.")]
        [InlineData("--http", "prod:22:2222")]
        public async Task EntradaNoValida_SaleConElMensajeSinVolcadoDePila(params string[] argumentos)
        {
            // Arrange
            string configuracion = argumentos[^1];
            ProcessStartInfo inicio = new(ClienteMcpBinario.RutaBinario, argumentos[..^1])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            };
            inicio.Environment[DestinosSoloLectura.Variable] = configuracion;
            _ = DestinosSoloLectura.TryParsear(configuracion, out _, out string? esperado).Should().BeFalse();

            // Act
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            Task<string> salida = proceso.StandardOutput.ReadToEndAsync();
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            await proceso.WaitForExitAsync(plazo.Token);

            // Assert
            _ = proceso.ExitCode.Should().Be(2);
            _ = (await errores).Should().Be(esperado + Environment.NewLine);
            _ = (await salida).Should().BeEmpty();
        }

        // Una entrada cuyo usuario tiene un trozo vacío entre '@' (empieza o acaba por '@', o lleva '@@') nombra a un usuario que
        // no existe: no se entiende y el binario no arranca, con la configuración de ssh y sin ella. Partiendo el usuario en la
        // última '@' arrancaba, y el servidor que se quería proteger quedaba escribible con cualquier usuario real. 'usuario@'
        // (sin servidor) ya no arrancaba. Si arrancara, al cerrarle la entrada terminaría por su cuenta (stdio).
        [Theory]
        [InlineData("usuario@@127.0.0.1", false)]
        [InlineData("usuario@@127.0.0.1", true)]
        [InlineData("@root@127.0.0.1", false)]
        [InlineData("@root@127.0.0.1", true)]
        [InlineData("prod, ana@@corp.example@127.0.0.1", false)]
        [InlineData("usuario@", true)]
        public async Task EntradaConUnTrozoVacioEntreArrobas_NoArranca(string entrada, bool isConConfiguracion)
        {
            // Arrange
            string configuracion = Path.Combine(Path.GetTempPath(), $"ns_config_arranque_{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(configuracion, "Host prod\n  HostName 127.0.0.1\n");
            ProcessStartInfo inicio = new(ClienteMcpBinario.RutaBinario)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            };
            _ = inicio.Environment.Remove("NATIVE_SSH_PASSWORD");
            _ = inicio.Environment.Remove("NATIVE_SSH_PASSPHRASE");
            _ = inicio.Environment.Remove("NATIVE_SSH_PASSPHRASE_FICHERO");
            _ = inicio.Environment.Remove("NATIVE_SSH_DIRECTORIO_SSH");
            inicio.Environment["NATIVE_SSH_CONFIG_SSH"] = isConConfiguracion ? configuracion : "none";
            string? bandeja = ClienteMcpBinario.PonerBandeja(inicio.Environment, new Dictionary<string, string>());
            SshdConfinados.CerrarEntorno(inicio.Environment);
            inicio.Environment[DestinosSoloLectura.Variable] = entrada;
            using Process proceso = Process.Start(inicio)!;
            try
            {
                Task<string> errores = proceso.StandardError.ReadToEndAsync();
                Task<string> salida = proceso.StandardOutput.ReadToEndAsync();

                // Act
                proceso.StandardInput.Close();
                using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
                await proceso.WaitForExitAsync(plazo.Token);

                // Assert
                _ = proceso.ExitCode.Should().Be(2, "una entrada que no se entiende impide arrancar");
                _ = (await errores).Should().StartWith($"{DestinosSoloLectura.Variable}: la entrada '").And.Contain("no es válida");
                _ = (await salida).Should().BeEmpty();
            }
            finally
            {
                if (!proceso.HasExited)
                    proceso.Kill(entireProcessTree: true);
                ClienteMcpBinario.BorrarBandeja(bandeja);
                File.Delete(configuracion);
            }
        }
    }
}
