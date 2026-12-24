using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // La guarda de los humos (pruebas/guarda_sudo.py) para y deja pasar lo mismo que la de las pruebas (GuardaSudoBinario): los
    // mismos mensajes, los casos de GuardaSudoBinarioTests leídos de sus atributos. La función pura, sin enviar nada.
    [Trait("Categoria", "SoloLinux")]
    public sealed class GuardaSudoHumosTests
    {
        [Fact]
        public void GuardaDeLosHumos_ParaYDejaPasarLoMismoQueLaDeLasPruebas()
        {
            // Arrange
            string[] pedidos = Casos(nameof(GuardaSudoBinarioTests.MensajeQuePideUnPrivilegiado_NoSeEnvia));
            string[] permitidos = Casos(nameof(GuardaSudoBinarioTests.MensajeSinPrivilegiados_Pasa));

            // Act
            string[] respuestas = Probar([.. pedidos, .. permitidos]);

            // Assert
            _ = pedidos.Should().HaveCountGreaterThan(20);
            _ = respuestas.Should().HaveCount(pedidos.Length + permitidos.Length);
            for (int i = 0; i < pedidos.Length; i++)
                _ = respuestas[i].Should().NotBe("-", $"la guarda de los humos tiene que parar {pedidos[i]}");
            for (int i = 0; i < permitidos.Length; i++)
                _ = respuestas[pedidos.Length + i].Should().Be("-", $"la guarda de los humos tiene que dejar pasar {permitidos[i]}");
        }

        private static string[] Casos(string prueba) =>
            [.. typeof(GuardaSudoBinarioTests).GetMethod(prueba)!.GetCustomAttributes<InlineDataAttribute>().Select(a => (string)a.GetData(null!).Single()[0])];

        // Un mensaje por línea a 'guarda_sudo.py --probar', que responde con el motivo o «-» por cada uno.
        private static string[] Probar(string[] mensajes)
        {
            string guarda = Path.Combine(SshdLocal.BuscarDirectorioPruebas(), "guarda_sudo.py");
            ProcessStartInfo inicio = new("python3", ["-I", guarda, "--probar"]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false) };
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            Task<string> salida = proceso.StandardOutput.ReadToEndAsync();
            foreach (string mensaje in mensajes)
                proceso.StandardInput.WriteLine(mensaje);
            proceso.StandardInput.Close();
            proceso.WaitForExit();
            return proceso.ExitCode == 0
                ? salida.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                : throw new InvalidOperationException($"guarda_sudo.py --probar falló ({proceso.ExitCode}): {errores.Result}");
        }
    }
}
