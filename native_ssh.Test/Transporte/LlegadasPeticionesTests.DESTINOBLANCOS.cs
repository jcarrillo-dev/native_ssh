using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Sesion;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // El filtro de las llegadas compara el texto de destino con la misma normalización que DestinoSsh.TryParse, que recorta los
    // blancos de alrededor: "ana@servidor " y "ana@servidor" son la misma sesión y el mismo texto para el orden. Un ssh_exec
    // detrás de un ssh_set_cwd que no se fijó, con el destino escrito con o sin blancos alrededor, espera al ssh_set_cwd y
    // falla cerrado, como con el mismo texto. Antes, un blanco de más contaba como otro texto: el ssh_exec no esperaba y corría
    // en el directorio anterior (medido con el binario: 20 de 20). Y un ssh_disconnect con blancos alrededor cuenta como el de
    // su texto para lo de detrás. Dos alias distintos de la misma sesión siguen sin orden (herramientas.md).
    public sealed partial class LlegadasPeticionesTests
    {
        [Theory]
        [InlineData("ana@servidor ", "ana@servidor")]
        [InlineData("ana@servidor", " ana@servidor")]
        [InlineData("\tana@servidor\t", "ana@servidor ")]
        public async Task SetCwdQueNoSeFija_ConElDestinoConBlancosAlrededor_LoDeDetrasLoEsperaYFallaCerrado(string destinoCwd, string destinoExec)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string setCwd = Argumentos(destinoCwd, "\"ruta\":\"/srv\"");
            string exec = Argumentos(destinoExec, "\"comando\":\"ls\"");
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", setCwd)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", exec)));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> cwd = llegadas.Filtro(Rechazado(soltar.Task, isExcepcion: false))(Contexto(new RequestId(1), "ssh_set_cwd", setCwd), default).AsTask();
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", exec), default).AsTask();
            bool isConElSetCwdEnCurso = execLlamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await cwd.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isConElSetCwdEnCurso.Should().BeFalse("el ssh_exec espera al ssh_set_cwd de su mismo destino");
            _ = execLlamado.Task.IsCompleted.Should().BeFalse("su ssh_set_cwd no se fijó: no se llama a su herramienta");
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith("No se ha enviado nada: el ssh_set_cwd de").And.Contain("del que dependía no se completó");
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // Un ssh_disconnect con blancos alrededor de su texto, entre un ssh_set_cwd que no se fijó y lo que dependía de él, cuenta
        // como el de su texto: lo de detrás sigue (su directorio es el $HOME de la conexión nueva), como sin los blancos.
        [Theory]
        [InlineData("ana@servidor ")]
        [InlineData(" ana@servidor")]
        public async Task SetCwdSinFijar_YUnDisconnectConBlancosEnMedio_LoDeDetrasSigue(string destinoCorte)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string setCwd = SetCwd("/srv/no_existe");
            string corte = $"{{\"destino\":\"{destinoCorte}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", setCwd)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_disconnect", corte)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", ExecLs)));
            TaskCompletionSource soltarCwd = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> cwd = llegadas.Filtro(Rechazado(soltarCwd.Task, isExcepcion: false))(Contexto(new RequestId(1), "ssh_set_cwd", setCwd), default).AsTask();
            _ = await llegadas.Filtro(Responde(isError: false))(Contexto(new RequestId(2), "ssh_disconnect", corte), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask();
            _ = soltarCwd.TrySetResult();
            _ = await cwd.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = llamado.Task.IsCompleted.Should().BeTrue(Texto(resultado));
            _ = (resultado.IsError == true).Should().BeFalse(Texto(resultado));
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // Lo mismo desde la herramienta (ILlegadaLlamada.IsCortadoDesde, con el texto del destino tal como lo pidió el ssh_set_cwd):
        // con blancos alrededor en el ssh_set_cwd o en el ssh_disconnect, el corte entre los dos cuenta para lo de detrás.
        [Theory]
        [InlineData("ana@servidor ", "ana@servidor")]
        [InlineData("ana@servidor", "\tana@servidor")]
        public async Task IsCortadoDesde_ConBlancosAlrededorEnElSetCwdOEnElDisconnect_CuentaElCorte(string destinoCwd, string destinoCorte)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string setCwd = Argumentos(destinoCwd, "\"ruta\":\"/srv\"");
            string corte = Argumentos(destinoCorte, "\"x\":0");
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", setCwd)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_disconnect", corte)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", ExecLs)));
            long desde = 0;
            bool? isCortado = null;

            // Act
            _ = await llegadas.Filtro((_, _) =>
            {
                desde = InstantesLlamadas.Llegada!.Secuencia;
                return ValueTask.FromResult(new CallToolResult());
            })(Contexto(new RequestId(1), "ssh_set_cwd", setCwd), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            _ = await llegadas.Filtro(Responde(isError: false))(Contexto(new RequestId(2), "ssh_disconnect", corte), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            _ = await llegadas.Filtro((_, _) =>
            {
                isCortado = InstantesLlamadas.Llegada!.IsCortadoDesde(desde, destinoCwd);
                return ValueTask.FromResult(new CallToolResult());
            })(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isCortado.Should().BeTrue("entre el ssh_set_cwd y el ssh_exec cortó un ssh_disconnect de su mismo destino");
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // Una llegada que no se pudo leer y que su filtro vio como un ssh_set_cwd con blancos alrededor del destino: lo de detrás
        // con el mismo destino sin ellos la cuenta como su ssh_set_cwd y, si no se fijó, falla cerrado.
        [Fact]
        public async Task LlegadaDesconocidaVistaComoSetCwdConBlancos_SiNoSeFijaLoDeDetrasFallaCerrado()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string setCwd = Argumentos("ana@servidor ", "\"ruta\":\"/srv\"");
            llegadas.Anotar(new LectorLlamada.Llamada(true, "s:x", null, null, IsDesconocida: true));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> cwd = llegadas.Filtro(Rechazado(soltar.Task, isExcepcion: false))(Contexto(new RequestId("x"), "ssh_set_cwd", setCwd), default).AsTask();
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            soltar.SetResult();
            _ = await cwd.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = execLlamado.Task.IsCompleted.Should().BeFalse($"la desconocida era su ssh_set_cwd y no se fijó: {Texto(resultado)}");
            _ = resultado.IsError.Should().BeTrue();
        }

        private static string Argumentos(string destino, string resto) => $"{{\"destino\":\"{destino.Replace("\t", "\\t", StringComparison.Ordinal)}\",{resto}}}";
    }
}
