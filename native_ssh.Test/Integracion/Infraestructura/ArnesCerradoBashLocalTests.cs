using System.Runtime.Versioning;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Con el servidor hecho de un bash de esta máquina (ServidorBashLocal: sin sshd y con otro destino, pero el shell es
    // de esta máquina igual): la sesión mide sudo solo en los directorios de stubs. Solo abre el shell: no se lanza sudo.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ArnesCerradoBashLocalTests
    {
        [Fact]
        public async Task ServidorBashLocal_SudoSoloEnLosStubs()
        {
            // Arrange
            string home = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_arnes_{Guid.NewGuid():N}")).FullName;
            try
            {
                await using ServidorBashLocal servidor = new(home, home);

                // Act
                RutasShell rutas = await ArnesCerradoSshdTests.RutasAlAbrirAsync(servidor.Gestor, ServidorBashLocal.Destino);

                // Assert
                ArnesCerradoSshdTests.ExigirSudoDeStub(rutas);
            }
            finally
            {
                Directory.Delete(home, recursive: true);
            }
        }
    }
}
