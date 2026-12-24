using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Lo que depende del directorio y esperaba a un ssh_set_cwd que no se fijó antes de su herramienta no falla si entre los dos
    // llegó un ssh_disconnect de su mismo texto que cortó: tras el corte, su directorio es el $HOME de la conexión nueva, no el
    // anterior, y el texto de SinFijar («correría en el directorio anterior») no sería cierto. Antes fallaba igual. Sigue
    // fallando sin el ssh_disconnect, con el ssh_disconnect antes del ssh_set_cwd, con un ssh_disconnect de otro texto (otro
    // alias de la misma sesión: el filtro no lo ordena con lo de detrás) y si el ssh_disconnect no se completó.
    public sealed partial class LlegadasPeticionesTests
    {
        private const string OtroTextoDelMismoServidor = "servidor";

        private static McpRequestHandler<CallToolRequestParams, CallToolResult> Responde(bool isError) =>
            (_, _) => ValueTask.FromResult(isError ? new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "falló" }] } : new CallToolResult());

        [Theory]
        [InlineData("corte_detras", true)]
        [InlineData("sin_corte", false)]
        [InlineData("corte_delante", false)]
        [InlineData("corte_otro_texto", false)]
        [InlineData("corte_fallido", false)]
        public async Task SetCwdSinFijar_YUnDisconnectEnMedio_LoDeDetrasSoloSigueSiElCorteEsDeSuTextoYEstaEntreLosDos(string caso, bool isSigue)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string setCwd = SetCwd("/srv/no_existe");
            string corte = $"{{\"destino\":\"{(caso == "corte_otro_texto" ? OtroTextoDelMismoServidor : Destino)}\"}}";
            int idCwd = caso == "corte_delante" ? 2 : 1;
            int idCorte = caso == "corte_delante" ? 1 : 2;
            List<(int Id, string Herramienta, string Argumentos)> lineas = [(idCwd, "ssh_set_cwd", setCwd), (3, "ssh_exec", ExecLs)];
            if (caso != "sin_corte")
                lineas.Add((idCorte, "ssh_disconnect", corte));
            lineas.Sort((a, b) => a.Id.CompareTo(b.Id));
            foreach ((int id, string herramienta, string argumentos) in lineas)
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(id, herramienta, argumentos)));
            TaskCompletionSource soltarCwd = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act: el ssh_set_cwd falla antes de registrar su cambio; el ssh_disconnect (si lo hay) termina antes que él; lo de
            // detrás llega al filtro con los dos en curso o terminados.
            Task<CallToolResult> cwd = llegadas.Filtro(Rechazado(soltarCwd.Task, isExcepcion: false))(Contexto(new RequestId(idCwd), "ssh_set_cwd", setCwd), default).AsTask();
            if (caso != "sin_corte")
                _ = await llegadas.Filtro(Responde(isError: caso == "corte_fallido"))(Contexto(new RequestId(idCorte), "ssh_disconnect", corte), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask();
            _ = soltarCwd.TrySetResult();
            _ = await cwd.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = llamado.Task.IsCompleted.Should().Be(isSigue, $"{caso}: {Texto(resultado)}");
            _ = (resultado.IsError == true).Should().Be(!isSigue, Texto(resultado));
            // También con el ssh_disconnect fallido: SinFijar se mira antes que lo que no se completó.
            if (!isSigue)
                _ = Texto(resultado).Should().StartWith(FraseSinFijar);
            _ = llegadas.Pendientes.Should().Be(0);
        }
    }
}
