using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Info
{
    // Por el binario: ssh_info lee el espacio libre y el montaje de /tmp de la línea de 'df -P', con las cuatro columnas de
    // números (bloques, usados, libres y uso) y lo de detrás (el punto de montaje). El nombre del dispositivo va delante y puede
    // llevar espacios y números (un recurso de red o de FUSE, «//nas/vol 7 8 9 50% prod»): buscando esas columnas desde la
    // izquierda, casaban dentro del nombre, y salían un espacio libre falso y, como punto de montaje, el resto de la línea (con el
    // que /proc/mounts no casaba: se perdía si /tmp es noexec). El punto de montaje es un prefijo de la ruta pedida, así que lo
    // de la derecha es fiable. Un df del PATH de la prueba da esa línea para cualquier ruta, con ella como punto de montaje.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class CamposDfBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_camposdf_{Guid.NewGuid():N}")).FullName;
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
        public async Task DispositivoConEspaciosYNumeros_ElEspacioLibreYElMontajeSonLosDeSusColumnas()
        {
            // Arrange: el df de la prueba (512000 KiB libres, 50 % de uso; el punto de montaje, la ruta pedida).
            string bin = Directory.CreateDirectory(Path.Combine(_directorio, "bin")).FullName;
            File.SetUnixFileMode(_directorio, (UnixFileMode)0b111_101_101);
            string df = Path.Combine(bin, "df");
            await File.WriteAllTextAsync(df, "#!/bin/bash\nprintf 'Filesystem 1024-blocks Used Available Capacity Mounted on\\n//nas/vol 7 8 9 50%% prod 1024000 512000 512000 50%% %s\\n' \"${@: -1}\"\n");
            ArchivoEjecutable.Reinstalar(df, (UnixFileMode)0b111_101_101);
            _sshd = new SshdPropio($"SetEnv PATH={bin}:/usr/bin:/bin");
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Path.Combine(_directorio, "bandeja")
            });

            // Act
            // Con detalle: el espacio y el montaje de /tmp van en el detalle del sistema.
            (bool isError, string respuesta) = await _cliente.LlamarAsync("ssh_info", new JsonObject { ["destino"] = _sshd.Sshd.Destino.Clave, ["detalle"] = true });

            // Assert
            salida.WriteLine(respuesta);
            using (new AssertionScope())
            {
                _ = isError.Should().BeFalse();
                _ = respuesta.Should().Contain("espacio en «/tmp»: 500 MiB libres (uso «50%»)");
                _ = respuesta.Should().Contain("/tmp: montaje «/tmp»,");
                _ = respuesta.Should().NotContain("prod 1024000");
            }
        }
    }
}
