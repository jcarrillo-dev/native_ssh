using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Por el transporte de stdio: una línea cuyo id, name o destino pasa de lo que guarda el lector (LectorLlamada.MaxPendiente)
    // tiene su sitio igual: se lee del mensaje ya deserializado (LlegadasPeticiones.LlamadaDe). Con un destino y un id largos, lo
    // que depende del directorio de ese destino espera al ssh_set_cwd; con un name largo, que no es de ninguna herramienta, cuenta
    // como una herramienta que no existe y lo que habría esperado a un cambio de estado falla.
    public sealed partial class LlegadasPeticionesTests
    {
        private static readonly string Largo = new('x', LectorLlamada.MaxPendiente + 1000);

        [Fact]
        public async Task LineaConIdYDestinoLargos_TieneSuSitio()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string destino = $"ana@{Largo}";
            string idLargo = $"id{Largo}";
            string setCwd = $"{{\"destino\":\"{destino}\",\"ruta\":\"/srv\"}}";
            string exec = $"{{\"destino\":\"{destino}\",\"comando\":\"ls\"}}";
            string texto = Linea(idLargo, "ssh_set_cwd", setCwd) + "\n" + Linea(2, "ssh_exec", exec) + "\n";
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream _) = await TransporteStdioTests.LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 64 * 1024, llegadas);
            await using TransporteStdio dispuesto = transporte;
            (McpRequestHandler<CallToolRequestParams, CallToolResult> cambio, TaskCompletionSource soltar, TaskCompletionSource cambioLlamado) = Retenido();
            Task<CallToolResult> enSetCwd = llegadas.Filtro(cambio)(Contexto(new RequestId(idLargo), "ssh_set_cwd", setCwd), default).AsTask();
            await cambioLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> enExec = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", exec), default).AsTask();
            bool isExecConElSetCwdEnCurso = execLlamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await enSetCwd.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await enExec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = mensajes.Should().HaveCount(2);
            _ = isExecConElSetCwdEnCurso.Should().BeFalse("la línea larga tiene su llegada, con su destino: el ssh_exec de ese destino la espera");
            _ = execLlamado.Task.IsCompleted.Should().BeTrue("el ssh_set_cwd se fijó");
            _ = resultado.IsError.Should().NotBe(true);
            _ = llegadas.Pendientes.Should().Be(0);
        }

        [Fact]
        public async Task LineaConNombreLargo_CuentaComoUnaHerramientaQueNoExiste()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            const string Lectura = "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/f.txt\"}";
            string texto = Linea(1, $"ssh_{Largo}", $"{{\"destino\":\"{Destino}\"}}") + "\n" + Linea(2, "ssh_read_file", Lectura) + "\n";
            (TransporteStdio transporte, List<JsonRpcMessage> mensajes, MemoryStream _) = await TransporteStdioTests.LeerTodoAsync(Encoding.UTF8.GetBytes(texto), 64 * 1024, llegadas);
            await using TransporteStdio dispuesto = transporte;
            TaskCompletionSource lecturaLlamada = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            CallToolResult resultado = await llegadas.Filtro(Inmediato(lecturaLlamada))(Contexto(new RequestId(2), "ssh_read_file", Lectura), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = mensajes.Should().HaveCount(2, "las dos son mensajes válidos: el SDK rechaza después la herramienta que no existe");
            _ = lecturaLlamada.Task.IsCompleted.Should().BeFalse();
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(FraseInexistente);
        }
    }
}
