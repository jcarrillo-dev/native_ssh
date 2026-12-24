using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Test.Transporte;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas
{
    // Por stdio, un ssh_set_cwd relativo detrás de otro que no se fijó (la ruta no existe) parte del directorio que dejó ese:
    // falla sin fijar nada (se resolvería contra el anterior). Si entre los dos cortó un ssh_disconnect de su texto, parte del
    // $HOME de la conexión nueva y se fija. Antes fallaba igual.
    public sealed partial class HerramientasSshTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SetCwdRelativo_DetrasDeUnoQueNoSeFijo_SoloSeFijaSiEntreLosDosCortoUnDisconnect(bool isConCorte)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            const string Falla = "{\"destino\":\"servidor\",\"ruta\":\"/srv/ruta_inexistente\"}";
            const string Corte = "{\"destino\":\"servidor\"}";
            const string Relativo = "{\"destino\":\"servidor\",\"ruta\":\"sub\"}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", Falla)));
            if (isConCorte)
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, "ssh_disconnect", Corte)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(3, "ssh_set_cwd", Relativo)));

            Task<CallToolResult> Llamar(int id, string herramienta, string argumentos, Func<Task> cuerpo) =>
                llegadas.Filtro(async (_, _) =>
                {
                    await cuerpo().ConfigureAwait(false);
                    return new CallToolResult();
                })(LlegadasPeticionesTests.Contexto(new RequestId(id), herramienta, argumentos), CancellationToken.None).AsTask();

            // Act: el de delante falla por su cuenta; el ssh_disconnect (si lo hay) corta; el relativo llega con el de delante en
            // curso (su línea se leyó antes) y se atiende después.
            Exception? errorDelante = null;
            _ = await Llamar(1, "ssh_set_cwd", Falla, async () => errorDelante = await Record.ExceptionAsync(() => _herramientas.FijarDirectorioAsync("servidor", "/srv/ruta_inexistente")).ConfigureAwait(false)).WaitAsync(EsperasPrueba.LimiteShell);
            if (isConCorte)
                _ = await Llamar(2, "ssh_disconnect", Corte, () => _herramientas.DesconectarAsync("servidor")).WaitAsync(EsperasPrueba.LimiteShell);
            Exception? error = null;
            _ = await Llamar(3, "ssh_set_cwd", Relativo, async () => error = await Record.ExceptionAsync(() => _herramientas.FijarDirectorioAsync("servidor", "sub")).ConfigureAwait(false)).WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = errorDelante.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la ruta no existe");
            if (isConCorte)
                _ = error.Should().BeNull("tras el corte, la ruta relativa parte del $HOME de la conexión nueva");
            else
                _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("del que dependía no se completó");
        }
    }
}
