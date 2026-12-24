using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Seguridad.Permisos;
using NativeSsh.Test.Ssh;

namespace NativeSsh.Test.Seguridad.Permisos
{
    // Las variables secretas (NATIVE_SSH_PASSWORD, NATIVE_SSH_PASSPHRASE y NATIVE_SSH_TOKEN_HTTP, con cualquier combinación de
    // mayúsculas) no pasan al entorno de los programas que lanza native_ssh (docs/seguridad.md): tampoco a los de
    // PermisosArchivo.TryEjecutar (wslpath y powershell.exe, en WSL). Un 'env' lanzado por él vuelca el entorno que recibe; una
    // variable de control, que sí pasa, dice que el volcado es de ese entorno. Cambia el entorno del proceso: en su colección.
    [Collection(ColeccionEntornoProceso.Nombre)]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class PermisosArchivoEntornoTests : IDisposable
    {
        private const string Control = "NS_CONTROL_PERMISOS_ENTORNO";
        private static readonly string[] Variables = ["native_ssh_password", "Native_Ssh_Passphrase", "native_ssh_token_http", Control];
        private readonly Dictionary<string, string?> _anteriores = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);

        public void Dispose()
        {
            foreach ((string variable, string? valor) in _anteriores)
                Environment.SetEnvironmentVariable(variable, valor);
        }

        [Fact]
        public void TryEjecutar_NoPasaLasVariablesSecretasAlHijo()
        {
            // Arrange
            string canario = $"QZPE{Guid.NewGuid():N}"[..24];
            foreach (string variable in Variables)
                Environment.SetEnvironmentVariable(variable, canario + variable[^1]);

            // Act
            bool isHecho = PermisosArchivo.TryEjecutar("/usr/bin/env", [], TimeSpan.FromSeconds(20), CancellationToken.None, out string salida, out string? error);

            // Assert
            _ = isHecho.Should().BeTrue(error);
            _ = salida.Should().Contain($"{Control}={canario}{Control[^1]}", "el volcado es del entorno que recibió el hijo");
            foreach (string variable in Variables.Where(v => v != Control))
                _ = salida.Should().NotContain(canario + variable[^1], $"{variable} es secreta: no pasa al hijo");
        }
    }
}
