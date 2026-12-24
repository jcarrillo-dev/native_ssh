using System.Diagnostics;
using FluentAssertions;
using NativeSsh.Sistema;

namespace NativeSsh.Test.Sistema
{
    // native_ssh como pid 1 de su espacio de pids (un contenedor sin init: 'podman run -i imagen NativeSsh'): el hijo recibe
    // '--resolver-interno 1 ...' y su padre es el 1; tiene que resolver igual. Aquí un sh es el pid 1 de un espacio de pids
    // nuevo y lanza el modo interno con su pid, como haría native_ssh. Aparte de ResolutorEnProcesoTests porque necesita
    // unshare y espacios de nombres de usuario (Integracion), y las demás no.
    [Trait("Categoria", "Integracion")]
    public sealed class ResolutorEnProcesoPid1Tests
    {
        [Fact]
        public async Task ModoInterno_ConNativeSshComoPid1_Resuelve()
        {
            // Arrange
            ProcessStartInfo inicio = new("unshare") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string argumento in new[] { "-Urpf", "--mount-proc", "sh", "-c", "\"$0\" --resolver-interno $$ 4 localhost; echo \"rc=$?\"", ResolutorEnProceso.ProgramaPropio! })
                inicio.ArgumentList.Add(argumento);

            // Act
            using Process proceso = Process.Start(inicio)!;
            string salida = await proceso.StandardOutput.ReadToEndAsync();
            string errores = await proceso.StandardError.ReadToEndAsync();
            await proceso.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

            // Assert
            _ = salida.Should().Be("ok\n127.0.0.1\nrc=0\n", errores);
        }
    }
}
