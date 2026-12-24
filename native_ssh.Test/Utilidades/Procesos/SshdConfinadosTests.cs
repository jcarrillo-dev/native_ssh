using System.Runtime.Versioning;
using FluentAssertions;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // El entorno del binario lanzado como subproceso (SshdConfinados.CerrarEntorno): sin directorio de ssh, uno nuevo y vacío,
    // que no lleva a ningún servidor; con uno, cada clave de su known_hosts tiene que ser de un sshd confinado de este proceso.
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class SshdConfinadosTests
    {
        private const string Variable = "NATIVE_SSH_DIRECTORIO_SSH";

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void CerrarEntorno_SinDirectorioDeSsh_DaUnoNuevoYVacio(string? valor)
        {
            // Arrange
            Dictionary<string, string?> entorno = new() { ["OTRA"] = "x" };
            if (valor is not null)
                entorno[Variable] = valor;

            // Act
            SshdConfinados.CerrarEntorno(entorno);

            // Assert
            _ = entorno.Should().ContainKey(Variable).WhoseValue.Should().NotBeNullOrEmpty();
            string directorio = entorno[Variable]!;
            _ = Directory.Exists(directorio).Should().BeTrue();
            _ = Directory.EnumerateFileSystemEntries(directorio).Should().BeEmpty("sin known_hosts: el binario no se conecta a ningún servidor");
            _ = File.GetUnixFileMode(directorio).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _ = entorno["OTRA"].Should().Be("x");
        }

        [Fact]
        public void CerrarEntorno_ConUnaClaveQueNoEsDeUnSshdConfinado_Lanza()
        {
            // Arrange
            string directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_confinados_{Guid.NewGuid():N}")).FullName;
            try
            {
                File.WriteAllText(Path.Combine(directorio, "known_hosts"), "[127.0.0.1]:22 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIOtraClaveQueNoEsDeNingunSshdDeLasPruebas00\n");
                Dictionary<string, string?> entorno = new() { [Variable] = directorio };

                // Act
                Action cerrar = () => SshdConfinados.CerrarEntorno(entorno);

                // Assert
                _ = cerrar.Should().Throw<InvalidOperationException>().WithMessage("*Arnés de pruebas cerrado*no es un sshd confinado*");
            }
            finally
            {
                Directory.Delete(directorio, recursive: true);
            }
        }
    }
}
