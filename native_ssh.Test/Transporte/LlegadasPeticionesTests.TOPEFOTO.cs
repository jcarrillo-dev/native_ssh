using System.Linq;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // El tope que vence decide y compone su mensaje con una sola foto de lo que sigue delante, en el turno y en el filtro: si al
    // vencer ya no queda nada, no cancela; si queda, el mensaje nombra lo que había en esa foto, nunca una lista vacía ni un
    // ssh_reset_shell que no existe. Antes se decidía con una lectura del estado y se componía con otra, y lo de delante podía
    // terminar entre las dos (los ganchos abren esa ventana, que en producción es de microsegundos).
    public sealed partial class LlegadasPeticionesTests
    {
        // Turno: el tope de F vence a X; al terminar la espera a Y se vuelve a mirar y X sigue sin dejar su paso; ya decidido,
        // X lo deja antes de componer el aviso. El aviso nombra a X (estaba en la foto), no «()».
        [Fact]
        public async Task Turno_TopeQueVenceYLaDeDelanteDejaSuPasoTrasDecidir_ElAvisoLaNombra()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            TaskCompletionSource agotado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ILlegadaLlamada? llegadaXEnElGancho = null;
            LlegadasPeticiones llegadas = new(reloj)
            {
                TopeAgotadoPrueba = () => agotado.TrySetResult(),
                TrasDecidirTopeTurnoPrueba = () => llegadaXEnElGancho!.PasoEnLaCola(isUltimoPaso: true, isAplazada: false)
            };
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_replace_file_content", ReemplazoA)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_write_file", ReemplazoB)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", ExecLs)));
            _ = DestinoSsh.TryParse("ana@servidor", "x", out DestinoSsh destino);
            HerramientaDeCola y = new();
            HerramientaDeCola x = new();
            HerramientaDeCola f = new();
            Task<CallToolResult> tareaY = llegadas.Filtro(y.Siguiente(isPideTurno: false))(Contexto(new RequestId(1), "ssh_replace_file_content", ReemplazoA), default).AsTask();
            ILlegadaLlamada llegadaY = await y.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Peticion lecturaY = new(destino, "lectura Y", TimeSpan.FromSeconds(30), 1024, TimeProvider.System);
            llegadaY.AnotarPeticion(lecturaY);
            Task<CallToolResult> tareaX = llegadas.Filtro(x.Siguiente(isPideTurno: false))(Contexto(new RequestId(2), "ssh_write_file", ReemplazoB), default).AsTask();
            llegadaXEnElGancho = await x.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            int temporizadoresAntes = reloj.Creados;
            Task<CallToolResult> tareaF = llegadas.Filtro(f.Siguiente(isPideTurno: true))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask();
            Task turnoF = (await f.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;
            await EsperarHastaAsync(() => reloj.Creados > temporizadoresAntes);

            // Act: vence el tope de F a X; Y termina y deja la cola; X sigue sin dejar su paso hasta el gancho.
            reloj.Disparar();
            await agotado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = lecturaY.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
            llegadaY.PasoEnLaCola(isUltimoPaso: true, isAplazada: false);
            Exception? alFinal = await Record.ExceptionAsync(() => turnoF.WaitAsync(TimeSpan.FromSeconds(5)));
            (await f.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            y.Soltar.SetResult();
            x.Soltar.SetResult();
            f.Soltar.SetResult();
            _ = await Task.WhenAll(tareaY, tareaX, tareaF).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = alFinal.Should().BeOfType<TimeoutException>().Which.Message.Should().StartWith("Cancelada antes de empezar: una llamada a ana@servidor lanzada antes que esta (ssh_write_file) lleva 120 s");
        }

        // Filtro: D (ssh_exec) espera a S (ssh_set_cwd); vence su tope de 120 s. Si S termina al vencer, antes de decidir, D ya no
        // tiene nada delante: no se cancela ni dice nada de un ssh_reset_shell, y sigue (S se fijó). Si S sigue, D se rechaza con
        // el error del ssh_set_cwd en curso.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Filtro_TopeQueVence_DecideConLoQueSigueDelante(bool isSTerminaAlVencer)
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            (McpRequestHandler<CallToolRequestParams, CallToolResult> siguienteS, TaskCompletionSource soltarS, TaskCompletionSource llamadoS) = Retenido();
            Task<CallToolResult>? tareaS = null;
            void TerminarS()
            {
                soltarS.SetResult();
                _ = tareaS!.Wait(TimeSpan.FromSeconds(5));
            }

            LlegadasPeticiones llegadas = new(reloj) { TopeAgotadoFiltroPrueba = isSTerminaAlVencer ? TerminarS : null };
            string setCwd = SetCwd("/srv/b");
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", setCwd)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            tareaS = llegadas.Filtro(siguienteS)(Contexto(new RequestId(1), "ssh_set_cwd", setCwd), default).AsTask();
            await llamadoS.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamadoD = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int antes = reloj.Creados;
            Task<CallToolResult> tareaD = llegadas.Filtro(Inmediato(llamadoD))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            await EsperarHastaAsync(() => reloj.Creados > antes);

            // Act
            reloj.Disparar();
            CallToolResult resultadoD = await tareaD.WaitAsync(TimeSpan.FromSeconds(5));
            if (!isSTerminaAlVencer)
                soltarS.SetResult();
            _ = await tareaS.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            string texto = resultadoD.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? string.Empty;
            _ = texto.Should().NotContain("ssh_reset_shell", "no hay ningún reset delante");
            if (isSTerminaAlVencer)
            {
                _ = resultadoD.IsError.Should().NotBe(true, texto);
                _ = llamadoD.Task.IsCompleted.Should().BeTrue("al vencer ya no quedaba nada delante: D sigue");
            }
            else
            {
                _ = resultadoD.IsError.Should().BeTrue();
                _ = texto.Should().StartWith("Hay un ssh_set_cwd de ana@servidor lanzado antes que esta llamada que sigue en curso 120 s");
                _ = llamadoD.Task.IsCompleted.Should().BeFalse();
            }
        }

        // Filtro: D (ssh_exec) espera a S (ssh_set_cwd); vence su tope con S en curso y, ya decidido, S termina antes de componer
        // el error. El error se compone con la foto de la decisión: nombra el ssh_set_cwd, no un ssh_reset_shell que no existe.
        [Fact]
        public async Task Filtro_TopeQueVenceYLoDeDelanteTerminaTrasDecidir_ElErrorLoNombra()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            (McpRequestHandler<CallToolRequestParams, CallToolResult> siguienteS, TaskCompletionSource soltarS, TaskCompletionSource llamadoS) = Retenido();
            Task<CallToolResult>? tareaS = null;
            void TerminarS()
            {
                soltarS.SetResult();
                _ = tareaS!.Wait(TimeSpan.FromSeconds(5));
            }

            LlegadasPeticiones llegadas = new(reloj) { TrasDecidirTopeFiltroPrueba = TerminarS };
            string setCwd = SetCwd("/srv/b");
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", setCwd)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            tareaS = llegadas.Filtro(siguienteS)(Contexto(new RequestId(1), "ssh_set_cwd", setCwd), default).AsTask();
            await llamadoS.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamadoD = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int antes = reloj.Creados;
            Task<CallToolResult> tareaD = llegadas.Filtro(Inmediato(llamadoD))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            await EsperarHastaAsync(() => reloj.Creados > antes);

            // Act
            reloj.Disparar();
            CallToolResult resultadoD = await tareaD.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await tareaS.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            string texto = resultadoD.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? string.Empty;
            _ = resultadoD.IsError.Should().BeTrue();
            _ = texto.Should().StartWith("Hay un ssh_set_cwd de ana@servidor lanzado antes que esta llamada que sigue en curso 120 s").And.NotContain("ssh_reset_shell");
            _ = llamadoD.Task.IsCompleted.Should().BeFalse();
        }

        // Filtro: D (ssh_exec) espera a S (ssh_set_cwd) y a R (ssh_reset_shell), los dos en curso cuando D empieza a esperar; S
        // termina antes del tope y R no; vence el tope. El error se compone con lo que seguía al decidir, R: nombra el reset, no
        // el ssh_set_cwd ya terminado.
        [Fact]
        public async Task Filtro_TopeQueVence_ElErrorNombraSoloLoQueSeguiaAlDecidir()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            string setCwd = SetCwd("/srv/b");
            string reset = $"{{\"destino\":\"{Destino}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", setCwd)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_reset_shell", reset)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", ExecLs)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> siguienteS, TaskCompletionSource soltarS, TaskCompletionSource llamadoS) = Retenido();
            Task<CallToolResult> tareaS = llegadas.Filtro(siguienteS)(Contexto(new RequestId(1), "ssh_set_cwd", setCwd), default).AsTask();
            await llamadoS.Task.WaitAsync(TimeSpan.FromSeconds(5));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> siguienteR, TaskCompletionSource soltarR, TaskCompletionSource llamadoR) = Retenido();
            Task<CallToolResult> tareaR = llegadas.Filtro(siguienteR)(Contexto(new RequestId(2), "ssh_reset_shell", reset), default).AsTask();
            await llamadoR.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource llamadoD = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int antes = reloj.Creados;
            Task<CallToolResult> tareaD = llegadas.Filtro(Inmediato(llamadoD))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask();
            await EsperarHastaAsync(() => reloj.Creados >= antes + 2);

            // Act: S termina antes del tope; después vence el tope (R sigue).
            soltarS.SetResult();
            _ = await tareaS.WaitAsync(TimeSpan.FromSeconds(5));
            reloj.Disparar();
            CallToolResult resultadoD = await tareaD.WaitAsync(TimeSpan.FromSeconds(5));
            soltarR.SetResult();
            _ = await tareaR.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            string texto = resultadoD.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? string.Empty;
            _ = resultadoD.IsError.Should().BeTrue();
            _ = texto.Should().StartWith("Hay un ssh_reset_shell de ana@servidor lanzado antes que esta llamada que sigue en curso 120 s");
            _ = llamadoD.Task.IsCompleted.Should().BeFalse();
        }
    }
}
