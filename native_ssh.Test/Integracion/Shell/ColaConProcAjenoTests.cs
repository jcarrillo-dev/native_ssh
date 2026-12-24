using System.Buffers;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Integracion.Busqueda;
using NativeSsh.Test.Protocolo.Comando;

namespace NativeSsh.Test.Integracion.Shell
{
    // La cola de la sesión con un /proc que no le deja ver de quién cuelga: aquí, el de otro espacio de pid, donde su padre es otro proceso (un
    // contenedor con el /proc de su anfitrión). Se creía huérfana y salía callada, y la orden, ya hecha, se daba por no ejecutada. Lo mismo
    // con hidepid y un bash que el usuario no puede leer, o sin descriptores libres.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ColaConProcAjenoTests
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(15);
        private static readonly RutasShell Rutas = new("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", BashProtocoloPrueba.SttyGPrueba);

        [FactUnshare]
        public async Task LaColaDaElCodigoDeLaOrden()
        {
            // Arrange: en su espacio de pid, el bash es el 1 y no tiene padre.
            Guid id = Guid.NewGuid();
            Guid centinela = Guid.NewGuid();
            IdentidadShell identidad = new(1, 0, IdentidadShell.NuevoTestigo());
            ArrayBufferWriter<byte> linea = new();
            ConstructorComando.EscribirRecuperacion(id, centinela, linea, identidad, Rutas);
            ProcessStartInfo inicio = new("unshare", ["-rpf", "--kill-child", "bash", "--norc", "--noprofile", "-c", $"__NS_TESTIGO={identidad.Testigo:N}\n{Encoding.UTF8.GetString(linea.WrittenSpan)}"])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            // Act
            using Process lanzado = Process.Start(inicio)!;
            Task<string> salida = lanzado.StandardOutput.ReadToEndAsync();
            Task<string> errores = lanzado.StandardError.ReadToEndAsync();
            await lanzado.StandardInput.WriteAsync($"#{centinela:N}\n");
            lanzado.StandardInput.Close();
            string impreso = await salida.WaitAsync(Limite);

            // Assert
            _ = impreso.Should().Be($"__NSX_{id:N}_130__\n__NSN_{id:N}_0__\n", await errores.WaitAsync(Limite));
        }
    }
}
