using System.Linq;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Los scripts de pruebas/ (sshd-local.sh y lo que lanza: sshd y sus sesiones; los humos, que lanzan el binario;
    // contenedor-sudo.sh, que lanza podman) y el humo del empaquetado ponen el límite de core a 0 para todo lo que lanzan: un
    // aborto deja su entrada en coredumpctl, pero no guarda la memoria del proceso. Se lee el texto: dentro de las tandas, el
    // límite ya viene a 0 de quien las lanza y la prueba por efecto no vería nada. Límite: ve que la orden está en cada script
    // de pruebas/ (no en sus subdirectorios, que corren dentro de los contenedores), no que vaya antes de lo que lanza.
    public sealed class ScriptsSinVolcadosTests
    {
        [Fact]
        public void ScriptsDePruebasYHumoDelEmpaquetado_ConElLimiteDeCoreACero()
        {
            // Arrange
            string pruebas = SshdLocal.BuscarDirectorioPruebas();
            string raiz = Path.GetDirectoryName(pruebas)!;

            // Act
            string[] scripts = [.. Directory.EnumerateFiles(pruebas, "*.sh").Select(r => Path.GetFileName(r)).Order(StringComparer.Ordinal)];
            string[] sinLimite = [.. Directory.EnumerateFiles(pruebas, "*.sh").Where(r => !File.ReadLines(r).Any(l => l.Trim() == "ulimit -c 0")).Select(r => Path.GetFileName(r)).Order(StringComparer.Ordinal)];
            string humo = File.ReadAllText(Path.Combine(raiz, "empaquetado", "humo.py"));

            // Assert
            _ = scripts.Should().Contain(["sshd-local.sh", "humo-stdio.sh", "humo-http.sh", "contenedor-sudo.sh"]);
            _ = sinLimite.Should().BeEmpty($"cada script de pruebas/ pone ulimit -c 0 ({string.Join(", ", sinLimite)})");
            _ = humo.Should().Contain("resource.setrlimit(resource.RLIMIT_CORE, (0, 0))");
        }
    }
}
