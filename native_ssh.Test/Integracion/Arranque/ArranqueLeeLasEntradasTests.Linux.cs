using System.Runtime.Versioning;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Arranque
{
    // Las entradas de NATIVE_SSH_SOLO_LECTURA se leen al arrancar el proceso, no en la primera llamada: una entrada vale por los HostName que
    // native_ssh le ha visto, y entre las dos puede pasar un rato en el que el archivo se quede a medias. Lo hace el gestor al crearse, así que
    // hace falta que se cree al arrancar (Arranque.CerrarSesionesAlPararse). Por el binario y sin llamar a ninguna herramienta.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ArranqueLeeLasEntradasTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SinNingunaLlamada_YaHaLeidoLasEntradas(bool isHttp)
        {
            // Arrange: ssh ejecuta el Match exec al leer el archivo.
            DirectoryInfo directorio = Directory.CreateTempSubdirectory("ns_arranque_lee_");
            try
            {
                string configuracion = Path.Combine(directorio.FullName, "config");
                string leida = Path.Combine(directorio.FullName, "leida");
                await File.WriteAllTextAsync(configuracion, $"Match exec \"touch {leida}\"\n  HostName 127.0.0.1\n");
                Dictionary<string, string> entorno = new() { [DestinosSoloLectura.Variable] = "prod", ["NATIVE_SSH_CONFIG_SSH"] = configuracion };
                if (isHttp)
                    entorno[TokenHttp.VariableToken] = "token-del-arranque-0123456789";

                // Act
                await using IAsyncDisposable servidor = isHttp ? await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(entorno) : await ClienteMcpBinario.IniciarAsync(entorno);

                // Assert
                await EsperasPrueba.EsperarHastaAsync(() => File.Exists(leida), EsperasPrueba.LimiteShell);
            }
            finally
            {
                directorio.Delete(recursive: true);
            }
        }
    }
}
