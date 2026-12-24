using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Sesion;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Lo que espera, en el mismo turno, a una llamada que cambia el estado (ssh_set_readonly, ssh_disconnect o
    // ssh_reset_shell) que no se completa, antes de su herramienta (el validador: un argumento desconocido o mal escrito) o
    // dentro (destino vacío, un nombre que no se resuelve), no llama a su herramienta y lo dice, como lo que espera a un
    // ssh_set_cwd que no se fijó (SinFijar). Antes esperaba a que respondiera y seguía: una escritura llegaba al servidor sin
    // la marca, o un ssh_exec corría en la conexión o en el shell que no se cerró. Igual detrás de una llamada que pide una
    // herramienta que no existe (una errata en su nombre) o que el transporte rechaza sin leerla (un nombre repetido):
    // podía ser cualquiera de ellas. Los controles: lo que no la espera sigue, lo que llega cuando ya respondió sigue, una que
    // responde sin error (también ssh_disconnect sin conexión que cerrar) deja seguir, y lo que no envía nada al servidor ni
    // corre en una conexión (ssh_status, ssh_set_readonly) espera igual y llama a su herramienta. Un ssh_disconnect que ya sacó
    // sus sesiones del gestor cuenta como hecho aunque no termine bien (CAMBIOREGISTRADO).
    public sealed partial class LlegadasPeticionesTests
    {
        private const string FraseSoloLecturaFallido = "No se ha enviado nada: el ssh_set_readonly lanzado antes que esta llamada no marcó nada";
        private const string FraseDesconexionFallida = "No se ha enviado nada: el ssh_disconnect de ana@servidor lanzado antes que esta llamada no se completó";
        private const string FraseResetFallido = "No se ha enviado nada: el ssh_reset_shell de ana@servidor lanzado antes que esta llamada no se completó";
        private const string FraseInexistente = "No se ha enviado nada: una llamada lanzada antes que esta pide una herramienta que native_ssh no tiene";
        private const string FraseSinLeer = "No se ha enviado nada: una llamada lanzada antes que esta no se pudo leer y podía ser un ssh_set_cwd, un ssh_set_readonly, un ssh_disconnect o un ssh_reset_shell";

        private static string Frase(string primera) => primera switch
        {
            "ssh_set_readonly" => FraseSoloLecturaFallido,
            "ssh_disconnect" => FraseDesconexionFallida,
            _ => FraseResetFallido
        };

        // isExcepcion: la primera falla lanzando (su herramienta) o con un resultado de error (el validador). isTerminadoAntes:
        // la primera termina antes de que la de detrás llegue al filtro; lo que cuenta es que seguía en curso cuando la de
        // detrás empezó a llegar.
        [Theory]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"touch x\"}", false, false)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"touch x\"}", true, false)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"touch x\"}", false, true)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"touch x\"}", true, true)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_write_file", "{\"destino\":\"otro@servidor:2222\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}", false, false)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"*\"}", "ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}", false, true)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_replace_file_content", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/f.txt\",\"targetContent\":\"a\",\"replacementContent\":\"b\"}", false, false)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_upload_file", "{\"destino\":\"ana@servidor\",\"nombreLocal\":\"a\",\"ruta\":\"/srv/a.bin\"}", false, false)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_input", "{\"id\":\"abc\",\"texto\":\"s\"}", false, false)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_logs", "{\"destino\":\"ana@servidor\",\"fuente\":\"podman\",\"nombre\":\"web\"}", false, false)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_disconnect", "{\"destino\":\"ana@servidor\"}", false, false)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_info", "{\"destino\":\"ana@servidor\"}", false, false)]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_set_cwd", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv\"}", false, false)]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", false, false)]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", true, false)]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", false, true)]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_read_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/f.txt\"}", false, false)]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}", false, true)]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_set_cwd", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv\"}", false, false)]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", false, false)]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", true, true)]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "ssh_read_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/f.txt\"}", false, false)]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}", false, true)]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "ssh_disconnect", "{\"destino\":\"ana@servidor\"}", false, false)]
        public async Task CambioDeEstadoQueNoSeCompleta_LoQueLoEsperabaFallaSinLlamarASuHerramienta(string primera, string argumentosPrimera, string herramienta, string argumentos, bool isExcepcion, bool isTerminadoAntes)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, primera, argumentosPrimera)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> enCurso = llegadas.Filtro(Rechazado(soltar.Task, isExcepcion))(Contexto(new RequestId(1), primera, argumentosPrimera), default).AsTask();
            Task<CallToolResult>? detras = isTerminadoAntes ? null : llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask();
            bool isConLaPrimeraEnCurso = llamado.Task.IsCompleted;
            soltar.SetResult();
            Exception? deLaPrimera = await Record.ExceptionAsync(() => enCurso.WaitAsync(TimeSpan.FromSeconds(5)));
            detras ??= llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask();
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = (deLaPrimera is null).Should().Be(!isExcepcion);
            _ = isConLaPrimeraEnCurso.Should().BeFalse($"{herramienta} espera a {primera}");
            _ = llamado.Task.IsCompleted.Should().BeFalse($"{primera} no se completó: no se llama a la herramienta de {herramienta}");
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(Frase(primera)).And.Contain(" (su respuesta, si llegó, dice por qué), y ");
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // Lo que no envía nada al servidor ni corre en una conexión espera igual a la llamada que cambia el estado y, si esa no se
        // completa, llama a su herramienta: ssh_status da el estado de ese momento (la sesión sigue abierta) y ssh_set_readonly
        // marca. Fallar cerrado no protegería nada, y el texto («correría en la conexión o el shell que no se cerraron») no sería
        // cierto para ellas.
        [Theory]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_status", "{\"destino\":\"ana@servidor\"}", false)]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_status", "{\"destino\":\"ana@servidor\"}", true)]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "ssh_status", "{\"destino\":\"ana@servidor\"}", false)]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", false)]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", true)]
        public async Task CambioDeEstadoQueNoSeCompleta_LoQueNoEnviaNadaAlServidorLoEsperaYLlamaASuHerramienta(string primera, string argumentosPrimera, string herramienta, string argumentos, bool isExcepcion)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, primera, argumentosPrimera)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> enCurso = llegadas.Filtro(Rechazado(soltar.Task, isExcepcion))(Contexto(new RequestId(1), primera, argumentosPrimera), default).AsTask();
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask();
            bool isConLaPrimeraEnCurso = llamado.Task.IsCompleted;
            soltar.SetResult();
            Exception? deLaPrimera = await Record.ExceptionAsync(() => enCurso.WaitAsync(TimeSpan.FromSeconds(5)));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = (deLaPrimera is null).Should().Be(!isExcepcion);
            _ = isConLaPrimeraEnCurso.Should().BeFalse($"{herramienta} espera a {primera}");
            _ = llamado.Task.IsCompleted.Should().BeTrue($"{herramienta} no envía nada al servidor: se llama aunque {primera} no se completara");
            _ = resultado.IsError.Should().NotBe(true, Texto(resultado));
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // La primera la cancela el cliente mientras espera en el filtro (a un reset de su destino): no tiene respuesta, y el
        // texto de lo de detrás lo dice en lugar de remitir a ella.
        [Theory]
        [InlineData("ssh_set_readonly", "ssh_exec")]
        [InlineData("ssh_disconnect", "ssh_exec")]
        public async Task CambioDeEstadoCanceladoEnElFiltro_LoDeDetrasLoDiceSinRemitirASuRespuesta(string primera, string herramienta)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string reset = $"{{\"destino\":\"{Destino}\"}}";
            string argumentosPrimera = $"{{\"destino\":\"{Destino}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_reset_shell", reset)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, primera, argumentosPrimera)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, herramienta, ExecLs)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> reinicio, TaskCompletionSource soltarReset, TaskCompletionSource resetLlamado) = Retenido();
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource cancelacion = new();
            Task<CallToolResult> enReset = llegadas.Filtro(reinicio)(Contexto(new RequestId(1), "ssh_reset_shell", reset), default).AsTask();
            await resetLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Act
            Task<CallToolResult> enPrimera = llegadas.Filtro(Inmediato(new TaskCompletionSource()))(Contexto(new RequestId(2), primera, argumentosPrimera), cancelacion.Token).AsTask();
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(3), herramienta, ExecLs), default).AsTask();
            await cancelacion.CancelAsync();
            _ = await Record.ExceptionAsync(() => enPrimera.WaitAsync(TimeSpan.FromSeconds(5)));
            soltarReset.SetResult();
            _ = await enReset.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = llamado.Task.IsCompleted.Should().BeFalse();
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(Frase(primera)).And.Contain("el cliente lo canceló, sin respuesta").And.NotContain("su respuesta");
        }

        // El cliente cancela la primera justo cuando falla por otra causa (termina con su token ya cancelado, con un error suyo y no con
        // la cancelación): el filtro no ve que la cancelara el cliente, pero el SDK no responde a una llamada cancelada. Lo de detrás
        // no da por hecho que esa respuesta llegó.
        [Theory]
        [InlineData("ssh_set_readonly", false)]
        [InlineData("ssh_set_readonly", true)]
        [InlineData("ssh_disconnect", true)]
        [InlineData("ssh_reset_shell", true)]
        [InlineData("ssh_set_cwd", true)]
        public async Task CambioDeEstadoQueFallaConSuLlamadaYaCancelada_LoDeDetrasNoDaPorHechoQueTuvoRespuesta(string primera, bool isExcepcion)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string argumentosPrimera = primera == "ssh_set_cwd" ? SetCwd("/b") : $"{{\"destino\":\"{Destino}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, primera, argumentosPrimera)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource cancelacion = new();

            // Act
            Task<CallToolResult> enCurso = llegadas.Filtro(Rechazado(soltar.Task, isExcepcion))(Contexto(new RequestId(1), primera, argumentosPrimera), cancelacion.Token).AsTask();
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            await cancelacion.CancelAsync();
            soltar.SetResult();
            Exception? deLaPrimera = await Record.ExceptionAsync(() => enCurso.WaitAsync(TimeSpan.FromSeconds(5)));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = (deLaPrimera is null).Should().Be(!isExcepcion);
            _ = (deLaPrimera is OperationCanceledException).Should().BeFalse("falló por otra causa");
            _ = llamado.Task.IsCompleted.Should().BeFalse();
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(primera == "ssh_set_cwd" ? FraseSinFijar : Frase(primera)).And.Contain(" (su respuesta, si llegó, dice por qué");
        }

        // Lo que no la espera sigue aunque falle: las lecturas, ssh_status y otro ssh_set_readonly tras ssh_set_readonly; otro
        // destino, otro ssh_disconnect y ssh_set_readonly tras ssh_disconnect; ssh_reset_shell, ssh_cancel y ssh_output tras
        // cualquiera.
        [Theory]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_read_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/f.txt\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_download_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/a.bin\",\"nombreLocal\":\"a\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_status", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_logs", "{\"destino\":\"ana@servidor\",\"fuente\":\"systemd\",\"nombre\":\"nginx\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_set_readonly", "{\"destino\":\"otro@servidor\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_reset_shell", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", "ssh_output", "{\"id\":\"abc\"}")]
        [InlineData("ssh_disconnect", "{\"destino\":\"otro@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}")]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_disconnect", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_set_readonly", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_disconnect", "{\"destino\":\"ana@servidor\"}", "ssh_cancel", "{\"id\":\"abc\"}")]
        [InlineData("ssh_reset_shell", "{\"destino\":\"otro@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}")]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "ssh_reset_shell", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", "ssh_cancel", "{\"id\":\"abc\"}")]
        public async Task CambioDeEstadoQueNoSeCompleta_LoQueNoLoEsperaSigue(string primera, string argumentosPrimera, string herramienta, string argumentos)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, primera, argumentosPrimera)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            _ = await llegadas.Filtro(Rechazado(Task.CompletedTask, isExcepcion: false))(Contexto(new RequestId(1), primera, argumentosPrimera), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = llamado.Task.IsCompleted.Should().BeTrue($"{herramienta} no espera a {primera}");
            _ = resultado.IsError.Should().NotBe(true);
        }

        // El control de cuándo llega: lo que empieza a llegar cuando la primera ya respondió con su error no la espera y sigue
        // (su respuesta ya pudo verse); lo que empezó a llegar con ella en curso, aunque se anote después, falla.
        [Theory]
        [InlineData("ssh_set_readonly", "ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}", true)]
        [InlineData("ssh_set_readonly", "ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}", false)]
        [InlineData("ssh_disconnect", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", true)]
        [InlineData("ssh_disconnect", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", false)]
        [InlineData("ssh_reset_shell", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", true)]
        [InlineData("ssh_reset_shell", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", false)]
        public async Task CambioDeEstadoQueTerminaAntesDeAnotarseLaDeDetras_CuentaSiSeLeyoAntesDeSuFin(string primera, string herramienta, string argumentos, bool isLeidaAntesDelFin)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string argumentosPrimera = $"{{\"destino\":\"{Destino}\"}}";
            long lectura = InstantesLlamadas.Siguiente();
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, primera, argumentosPrimera)), lectura);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            _ = await llegadas.Filtro(Rechazado(Task.CompletedTask, isExcepcion: false))(Contexto(new RequestId(1), primera, argumentosPrimera), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)), isLeidaAntesDelFin ? lectura : InstantesLlamadas.Siguiente());
            CallToolResult resultado = await llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = llamado.Task.IsCompleted.Should().Be(!isLeidaAntesDelFin);
            _ = (resultado.IsError == true).Should().Be(isLeidaAntesDelFin);
            if (isLeidaAntesDelFin)
                _ = Texto(resultado).Should().StartWith(Frase(primera));
        }

        // Una que responde sin error deja seguir a lo de detrás, también ssh_disconnect cuando no había conexión que cerrar (su
        // resultado dice que no cerró nada, sin error: el estado de después es el que espera lo de detrás, una conexión nueva).
        [Theory]
        [InlineData("ssh_set_readonly", "ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}", "{\"destino\":\"ana@servidor\",\"isHecho\":true}")]
        [InlineData("ssh_disconnect", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", "{\"destino\":\"ana@servidor\",\"isHecho\":false,\"mensaje\":\"No había conexión con ese destino.\"}")]
        [InlineData("ssh_reset_shell", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", "{\"destino\":\"ana@servidor\",\"isHecho\":false,\"mensaje\":\"No había sesión con ese destino.\"}")]
        public async Task CambioDeEstadoQueRespondeSinError_LoDeDetrasSigue(string primera, string herramienta, string argumentos, string respuestaPrimera)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string argumentosPrimera = $"{{\"destino\":\"{Destino}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, primera, argumentosPrimera)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> enCurso = llegadas.Filtro(async (_, _) =>
            {
                await soltar.Task;
                return new CallToolResult { Content = [new TextContentBlock { Text = respuestaPrimera }] };
            })(Contexto(new RequestId(1), primera, argumentosPrimera), default).AsTask();
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask();
            bool isConLaPrimeraEnCurso = llamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await enCurso.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isConLaPrimeraEnCurso.Should().BeFalse();
            _ = llamado.Task.IsCompleted.Should().BeTrue();
            _ = resultado.IsError.Should().NotBe(true);
        }

        // En cadena: un ssh_set_readonly que no marca, un ssh_set_cwd detrás (espera a la marca) y un ssh_exec detrás de los dos.
        // Ninguno de los dos de detrás llama a su herramienta.
        [Fact]
        public async Task Cadena_SoloLecturaQueNoMarca_NiElSetCwdNiElExecDeDetrasSeLlaman()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string marca = $"{{\"destino\":\"{Destino}\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_readonly", marca)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_set_cwd", SetCwd("/srv"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", ExecLs)));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource setCwdLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> enMarca = llegadas.Filtro(Rechazado(soltar.Task, isExcepcion: false))(Contexto(new RequestId(1), "ssh_set_readonly", marca), default).AsTask();
            Task<CallToolResult> enSetCwd = llegadas.Filtro(Inmediato(setCwdLlamado))(Contexto(new RequestId(2), "ssh_set_cwd", SetCwd("/srv")), default).AsTask();
            Task<CallToolResult> enExec = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask();
            soltar.SetResult();
            _ = await enMarca.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult setCwd = await enSetCwd.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult exec = await enExec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = setCwdLlamado.Task.IsCompleted.Should().BeFalse("el ssh_set_cwd dependía de la marca");
            _ = execLlamado.Task.IsCompleted.Should().BeFalse("el ssh_exec dependía de la marca y del ssh_set_cwd");
            _ = (setCwd.IsError, exec.IsError).Should().Be((true, true));
            _ = Texto(setCwd).Should().StartWith(FraseSoloLecturaFallido);
            _ = Texto(exec).Should().StartWith("No se ha enviado nada:");
        }

        // Una llamada sin llegada propia (su línea no se anotó) espera a todo lo que sigue en curso y, si lo que cambia el estado no
        // se completó, tampoco sigue: lo decide con lo que acaba de esperar.
        [Fact]
        public async Task SinLlegadaPropia_TrasUnSoloLecturaQueNoMarca_FallaSinLlamarASuHerramienta()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string marca = $"{{\"destino\":\"{Destino}\"}}";
            const string Escritura = "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_readonly", marca)));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult> enMarca = llegadas.Filtro(Rechazado(soltar.Task, isExcepcion: false))(Contexto(new RequestId(1), "ssh_set_readonly", marca), default).AsTask();

            // Act: la escritura, con su línea sin anotar, pasa por el filtro con el ssh_set_readonly en curso.
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_write_file", Escritura), default).AsTask();
            bool isConLaMarcaEnCurso = llamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await enMarca.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isConLaMarcaEnCurso.Should().BeFalse("sin llegada propia, espera a todo lo que sigue en curso");
            _ = llamado.Task.IsCompleted.Should().BeFalse("el ssh_set_readonly que esperaba no marcó nada");
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(FraseSoloLecturaFallido);
        }

        // Una llamada que pide una herramienta que native_ssh no tiene (una errata en su nombre) podía ser cualquiera de las que
        // cambian el estado: lo que habría esperado a alguna, de cualquier destino, falla sin llamar a su herramienta; lo que no
        // espera a nada (ssh_output, ssh_cancel, ssh_reset_shell) sigue, y lo que no envía nada al servidor (ssh_status,
        // ssh_set_readonly), también. También la errata de ssh_set_cwd.
        [Theory]
        [InlineData("ssh_set_read_only", "{\"destino\":\"ana@servidor\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"touch x\"}", true)]
        [InlineData("ssh_set_read_only", "{\"destino\":\"ana@servidor\"}", "ssh_write_file", "{\"destino\":\"otro@servidor\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}", true)]
        [InlineData("ssh_set_read_only", "{\"destino\":\"ana@servidor\"}", "ssh_input", "{\"id\":\"abc\",\"texto\":\"s\"}", true)]
        [InlineData("ssh_disconect", "{\"destino\":\"ana@servidor\"}", "ssh_read_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/f.txt\"}", true)]
        [InlineData("ssh_set_cwdd", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv\"}", "ssh_exec", "{\"destino\":\"ana@servidor\",\"comando\":\"ls\"}", true)]
        [InlineData("ssh_set_read_only", "{\"destino\":\"ana@servidor\"}", "ssh_output", "{\"id\":\"abc\"}", false)]
        [InlineData("ssh_set_read_only", "{\"destino\":\"ana@servidor\"}", "ssh_cancel", "{\"id\":\"abc\"}", false)]
        [InlineData("ssh_set_read_only", "{\"destino\":\"ana@servidor\"}", "ssh_reset_shell", "{\"destino\":\"ana@servidor\"}", false)]
        [InlineData("ssh_set_read_only", "{\"destino\":\"ana@servidor\"}", "ssh_status", "{\"destino\":\"ana@servidor\"}", false)]
        [InlineData("ssh_disconect", "{\"destino\":\"ana@servidor\"}", "ssh_set_readonly", "{\"destino\":\"ana@servidor\"}", false)]
        public async Task HerramientaQueNoExiste_LoQueHabriaEsperadoAUnCambioDeEstadoFallaSinLlamarASuHerramienta(string primera, string argumentosPrimera, string herramienta, string argumentos, bool isFalla)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, primera, argumentosPrimera)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act: la de delante pasa por el filtro y el SDK la rechaza (no hay herramienta con ese nombre); después, la de detrás.
            Task<CallToolResult> inexistente = llegadas.Filtro((_, _) => throw new ModelContextProtocol.McpProtocolException($"Unknown tool: '{primera}'", ModelContextProtocol.McpErrorCode.InvalidParams))(Contexto(new RequestId(1), primera, argumentosPrimera), default).AsTask();
            _ = await Record.ExceptionAsync(() => inexistente.WaitAsync(TimeSpan.FromSeconds(5)));
            CallToolResult resultado = await llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = llamado.Task.IsCompleted.Should().Be(!isFalla);
            _ = (resultado.IsError == true).Should().Be(isFalla);
            if (isFalla)
                _ = Texto(resultado).Should().StartWith(FraseInexistente);
        }

        // La de la errata, aún en curso cuando la de detrás llega a su filtro (el SDK no la ha rechazado todavía): lo de detrás
        // no tiene que esperar a saberlo, porque una herramienta que no existe no se completa nunca.
        [Fact]
        public async Task HerramientaQueNoExisteAunEnCurso_LoDeDetrasFallaSinEsperarla()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string argumentosPrimera = $"{{\"destino\":\"{Destino}\"}}";
            const string Escritura = "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_read_only", argumentosPrimera)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_write_file", Escritura)));
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            CallToolResult resultado = await llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), "ssh_write_file", Escritura), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            llegadas.Responder(new RequestId(1));

            // Assert
            _ = llamado.Task.IsCompleted.Should().BeFalse();
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(FraseInexistente);
        }

        // Una línea que el transporte rechaza sin leerla (un nombre repetido, que no es JSON…) podía ser cualquiera de las que
        // cambian el estado: lo que empezó a llegar con ella en curso y habría esperado a alguna falla, también lo que no depende
        // del directorio (una escritura con ruta absoluta); lo que empieza a llegar cuando ya se rechazó, no.
        [Theory]
        [InlineData("ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/peligro\",\"contenido\":\"x\"}", true)]
        [InlineData("ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/peligro\",\"contenido\":\"x\"}", false)]
        [InlineData("ssh_read_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/f.txt\"}", true)]
        [InlineData("ssh_input", "{\"id\":\"abc\",\"texto\":\"s\"}", true)]
        public async Task LineaRechazadaSinLeer_LoQueHabriaEsperadoAUnCambioDeEstadoFalla(string herramienta, string argumentos, bool isLeidaAntesDelRechazo)
        {
            // Arrange: como TransporteStdio, la lectura que trae las dos líneas y, al procesarlas, el rechazo de la primera antes de
            // anotar la segunda.
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            long lectura = InstantesLlamadas.Siguiente();
            llegadas.AnotarRechazada();
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)), isLeidaAntesDelRechazo ? lectura : InstantesLlamadas.Siguiente());
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            CallToolResult resultado = await llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = llamado.Task.IsCompleted.Should().Be(!isLeidaAntesDelRechazo);
            _ = (resultado.IsError == true).Should().Be(isLeidaAntesDelRechazo);
            if (isLeidaAntesDelRechazo)
                _ = Texto(resultado).Should().StartWith(FraseSinLeer);
        }

        // Detrás de la línea rechazada sin leer, lo que no envía nada al servidor ni corre en una conexión llama a su herramienta.
        [Theory]
        [InlineData("ssh_status", "{\"destino\":\"ana@servidor\"}")]
        [InlineData("ssh_set_readonly", "{\"destino\":\"ana@servidor\"}")]
        public async Task LineaRechazadaSinLeer_LoQueNoEnviaNadaAlServidorSigue(string herramienta, string argumentos)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            long lectura = InstantesLlamadas.Siguiente();
            llegadas.AnotarRechazada();
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)), lectura);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            CallToolResult resultado = await llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = llamado.Task.IsCompleted.Should().BeTrue($"{herramienta} no envía nada al servidor");
            _ = resultado.IsError.Should().NotBe(true, Texto(resultado));
        }
    }
}
