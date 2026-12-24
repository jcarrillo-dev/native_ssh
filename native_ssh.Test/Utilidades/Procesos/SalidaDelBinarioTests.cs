using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Un binario que muere por una señal al cerrarse (o que sale con un código distinto de 0) pone en rojo la prueba que lo
    // lanzó, también después de su última respuesta: por stdio al cerrar stdin (ClienteMcpBinario) y por HTTP al pararlo con
    // SIGTERM (ServidorHttpBinario). El proceso que muere aquí es un envoltorio del binario que se manda a sí mismo una señal
    // que no vuelca (SIGTERM o SIGKILL): así no llega nada a systemd-coredump.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class SalidaDelBinarioTests
    {
        private const string Token = "token-http-de-la-prueba-de-salida";

        [Fact]
        public async Task Stdio_ElProcesoMuerePorUnaSenalAlCerrarStdin_TerminarLoDice()
        {
            // Arrange: el binario corre como hijo del envoltorio, que al terminar él se manda SIGTERM.
            ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>(), envoltorio: ["/usr/bin/bash", "-c", "\"$@\"; kill -TERM \"$$\"", "envoltorio"]);
            _ = (await cliente.ListarHerramientasAsync()).Should().Contain("ssh_exec");

            // Act
            Func<Task> terminar = cliente.TerminarAsync;

            // Assert
            _ = await terminar.Should().ThrowAsync<InvalidOperationException>().WithMessage("*al cerrar stdin con el código 143 (la señal 15)*");
            await cliente.DisposeAsync();
        }

        [Fact]
        public async Task Stdio_ElProcesoMuerePorUnaSenalSinQueLaPruebaLoTermine_DisposeLoDice()
        {
            // Arrange
            ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>(), envoltorio: ["/usr/bin/bash", "-c", "\"$@\"; kill -TERM \"$$\"", "envoltorio"]);

            // Act
            Func<Task> liberar = async () => await cliente.DisposeAsync();

            // Assert
            _ = await liberar.Should().ThrowAsync<InvalidOperationException>().WithMessage("*con el código 143 (la señal 15)*");
        }

        [Fact]
        public async Task Http_ElProcesoMuerePorUnaSenalAlPararlo_DetenerLoDice()
        {
            // Arrange: el envoltorio pasa el SIGTERM al binario, espera a que termine en orden y se manda SIGKILL.
            await using ServidorHttpBinario servidor = await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(new Dictionary<string, string> { [TokenHttp.VariableToken] = Token }, envoltorio: ["/usr/bin/bash", "-c", "\"$@\" & h=$!; trap 'kill -TERM \"$h\"; wait \"$h\"; kill -KILL \"$$\"' TERM; wait \"$h\"", "envoltorio"]);

            // Act
            Func<Task> detener = servidor.DetenerAsync;

            // Assert
            _ = await detener.Should().ThrowAsync<InvalidOperationException>().WithMessage("*al pararlo con SIGTERM con el código 137 (la señal 9)*");
        }

        // El binario de verdad, parado con SIGTERM: termina en orden y con 0 (si no, todas las pruebas por HTTP darían rojo).
        [Fact]
        public async Task Http_ElBinarioParadoConSigterm_TerminaConCero()
        {
            // Arrange
            await using ServidorHttpBinario servidor = await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(new Dictionary<string, string> { [TokenHttp.VariableToken] = Token });

            // Act
            Func<Task> detener = servidor.DetenerAsync;

            // Assert
            _ = await detener.Should().NotThrowAsync();
        }
    }
}
