using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Test.Transporte;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas
{
    // Por stdio, un ssh_set_cwd relativo detrás de otro que no se fijó porque el cliente lo canceló (notifications/cancelled:
    // el SDK no le responde) dice esa causa, como lo dice lo demás que lo esperaba (MensajeSetCwdNoFijado). Antes solo daba la
    // del reset con vaciarCola=true, y del cancelado no decía nada.
    public sealed partial class HerramientasSshTests
    {
        [Fact]
        public async Task SetCwdRelativo_DetrasDeUnoQueCanceloElCliente_DiceQueLoCanceloElCliente()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            const string Cancelado = "{\"destino\":\"servidor\",\"ruta\":\"/srv/cualquiera\"}";
            const string Relativo = "{\"destino\":\"servidor\",\"ruta\":\"sub\"}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", Cancelado)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(3, "ssh_set_cwd", Relativo)));

            Task<CallToolResult> Llamar(int id, string argumentos, Func<Task> cuerpo) =>
                llegadas.Filtro(async (_, _) =>
                {
                    await cuerpo().ConfigureAwait(false);
                    return new CallToolResult();
                })(LlegadasPeticionesTests.Contexto(new RequestId(id), "ssh_set_cwd", argumentos), CancellationToken.None).AsTask();

            // Act: el de delante registra su cambio y su llamada se cancela (el token del cliente, ya cancelado); el relativo
            // llega con el de delante en curso (su línea se leyó antes) y se atiende después.
            Exception? errorDelante = null;
            _ = await Llamar(1, Cancelado, async () => errorDelante = await Record.ExceptionAsync(() => _herramientas.FijarDirectorioAsync("servidor", "/srv/cualquiera", new CancellationToken(canceled: true))).ConfigureAwait(false)).WaitAsync(EsperasPrueba.LimiteShell);
            Exception? error = null;
            _ = await Llamar(3, Relativo, async () => error = await Record.ExceptionAsync(() => _herramientas.FijarDirectorioAsync("servidor", "sub")).ConfigureAwait(false)).WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = errorDelante.Should().BeAssignableTo<OperationCanceledException>("precondición: el cliente canceló el de delante");
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("del que dependía no se completó: el cliente lo canceló, sin respuesta, y la ruta relativa 'sub'");
        }
    }
}
