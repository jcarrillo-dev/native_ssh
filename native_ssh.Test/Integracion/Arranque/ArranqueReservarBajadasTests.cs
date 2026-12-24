using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Configuracion;
using NativeSsh.Test.Integracion.Busqueda;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Arranque
{
    // NATIVE_SSH_RESERVAR_BAJADAS: false por defecto (también vacía o sin definir) y true reserva el temporal nuevo de cada
    // bajada, como los valores de NATIVE_SSH_SOLO_LECTURA_ACTIVO; otro valor hace fallar las bajadas con su error. Por el
    // binario, con el entorno de cada caso.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ArranqueReservarBajadasTests
    {
        // Un valor que no se entiende no impide arrancar: las bajadas fallan con el error, antes de conectar ni de tocar la
        // bandeja, y lo demás funciona (como NATIVE_SSH_MAX_BYTES_TRANSFERENCIA).
        [Theory]
        [InlineData("si")]
        [InlineData("1")]
        [InlineData("verdadero")]
        public async Task ValorNoValido_LasBajadasFallanConElErrorYLoDemasFunciona(string valor)
        {
            // Arrange
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { [OpcionesNativeSsh.VariableReservarBajadas] = valor });

            // Act
            (bool isError, string texto) = await cliente.LlamarAsync("ssh_download_file", new JsonObject { ["destino"] = "ana@127.0.0.1:1", ["ruta"] = "/x", ["nombreLocal"] = "x" });
            (bool isErrorEstado, _) = await cliente.LlamarAsync("ssh_status", []);

            // Assert
            _ = isError.Should().BeTrue(texto);
            _ = texto.Should().Contain($"NATIVE_SSH_RESERVAR_BAJADAS='{valor}' no es válido (true o false; vacía o sin definir, false). No se baja nada hasta corregirla y reiniciar native_ssh.");
            _ = isErrorEstado.Should().BeFalse();
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData("false", false)]
        [InlineData("False", false)]
        [InlineData("true", true)]
        [InlineData(" TRUE ", true)]
        public void ReservarBajadasDesde_TrueOFalse(string? texto, bool isEsperado)
        {
            // Act
            (bool isReservar, string? error) = OpcionesNativeSsh.ReservarBajadasDesde(texto);

            // Assert
            _ = isReservar.Should().Be(isEsperado);
            _ = error.Should().BeNull();
        }

        // La variable llega a la bajada: con true, en una bandeja en ramfs (que no reserva) la bajada lo dice y no baja; sin la
        // variable, baja.
        [TheoryUnshare]
        [InlineData("true")]
        [InlineData(null)]
        public async Task LaVariableLlegaALaBajada(string? valor)
        {
            // Arrange
            // Un sshd propio con sftp, confinado: el binario como subproceso solo se conecta a sshd confinados (SshdConfinados).
            using SshdPropio sshd = new($"Subsystem sftp {SshdLocalSftp.RutaSftpServer()}");
            string directorio = Path.Combine(Path.GetTempPath(), $"ns_reservar_{Guid.NewGuid():N}");
            MontajeAislado ramfs = await MontajeAislado.MontarAsync("ramfs", "mode=0700", Path.Combine(directorio, "mnt"));
            string remoto = Path.Combine(directorio, "remoto.bin");
            byte[] datos = new byte[1024 * 1024];
            Random.Shared.NextBytes(datos);
            await File.WriteAllBytesAsync(remoto, datos);
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Path.Combine(ramfs.Ruta, "bandeja")
            };
            if (valor is not null)
                entorno[OpcionesNativeSsh.VariableReservarBajadas] = valor;

            try
            {
                await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);

                // Act
                (bool isError, string texto) = await cliente.LlamarAsync("ssh_download_file", new JsonObject { ["destino"] = sshd.Sshd.Destino.Clave, ["ruta"] = remoto, ["nombreLocal"] = "b.bin", ["esperarSegundos"] = 60 });

                // Assert
                if (valor is null)
                {
                    _ = isError.Should().BeFalse(texto);
                    _ = File.ReadAllBytes(Path.Combine(ramfs.Ruta, "bandeja", "recv", "b.bin")).Should().Equal(datos);
                }
                else
                {
                    _ = isError.Should().BeTrue(texto);
                    _ = texto.Should().Contain("no admite reservar, y NATIVE_SSH_RESERVAR_BAJADAS lo pide. No se ha bajado nada");
                }
            }
            finally
            {
                await ramfs.DisposeAsync();
                Directory.Delete(directorio, recursive: true);
            }
        }
    }
}
