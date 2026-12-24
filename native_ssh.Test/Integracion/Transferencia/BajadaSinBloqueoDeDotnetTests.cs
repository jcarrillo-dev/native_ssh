using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // Con DOTNET_SYSTEM_IO_DISABLEFILELOCKING=1, .NET abre los archivos sin flock (lo lee al arrancar: por el binario). El
    // temporal de la bajada lo tiene abierto la prueba con su bloqueo, como lo tendría la bajada de otro proceso de native_ssh
    // con la misma bandeja: la bajada no puede usarlo.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class BajadaSinBloqueoDeDotnetTests
    {
        [Fact]
        public async Task ConElBloqueoDeDotnetDesactivado_ElTemporalQueTieneOtraBajadaNoSeUsa()
        {
            // Arrange
            // Un sshd propio con sftp, confinado: el binario como subproceso solo se conecta a sshd confinados (SshdConfinados).
            using SshdPropio sshd = new($"Subsystem sftp {SshdLocalSftp.RutaSftpServer()}");
            string directorio = Path.Combine(Path.GetTempPath(), $"ns_sinflock_{Guid.NewGuid():N}");
            string bandeja = Path.Combine(directorio, "bandeja");
            BandejaLocal.Crear(bandeja, Path.GetTempPath(), Environment.UserName).Asegurar();
            string parciales = Path.Combine(bandeja, BandejaLocal.NombreParcialesRecepcion);
            _ = Directory.CreateDirectory(parciales);
            string remoto = Path.Combine(directorio, "remoto.bin");
            byte[] datos = new byte[1024 * 1024];
            Random.Shared.NextBytes(datos);
            await File.WriteAllBytesAsync(remoto, datos);
            byte[] deLaOtra = new byte[1000];
            Random.Shared.NextBytes(deLaOtra);
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = bandeja,
                ["DOTNET_SYSTEM_IO_DISABLEFILELOCKING"] = "1"
            };

            try
            {
                using SafeFileHandle deOtra = File.OpenHandle(Path.Combine(parciales, ".b.bin.ns_parcial"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                RandomAccess.Write(deOtra, deLaOtra, 0);
                bool isError;
                string texto;

                // Act
                await using (ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno))
                    (isError, texto) = await cliente.LlamarAsync("ssh_download_file", new JsonObject { ["destino"] = sshd.Sshd.Destino.Clave, ["ruta"] = remoto, ["nombreLocal"] = "b.bin", ["esperarSegundos"] = 60 });

                // Assert
                _ = isError.Should().BeTrue(texto);
                _ = texto.Should().Contain("lo tiene abierto otra bajada");
                _ = File.Exists(Path.Combine(bandeja, BandejaLocal.NombreRecepcion, "b.bin")).Should().BeFalse("no se colocó nada");
                byte[] leido = new byte[deLaOtra.Length];
                _ = RandomAccess.GetLength(deOtra).Should().Be(deLaOtra.Length, "nadie escribió en el temporal de la otra");
                _ = RandomAccess.Read(deOtra, leido, 0).Should().Be(deLaOtra.Length);
                _ = leido.Should().Equal(deLaOtra);
            }
            finally
            {
                Directory.Delete(directorio, recursive: true);
            }
        }
    }
}
