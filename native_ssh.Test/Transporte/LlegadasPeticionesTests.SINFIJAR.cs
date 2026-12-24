using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Sesion;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Un ssh_set_cwd que no se fija antes de llegar a su herramienta (lo rechaza el validador, o su herramienta falla antes de
    // registrar el cambio; lo cancela el cliente o agota su tope mientras espera en el filtro; o el SDK lo rechaza antes del
    // filtro y su llegada termina al responder) hace fallar sin llamar a su herramienta a lo que lo esperaba y dependía del
    // directorio. Antes, lo de detrás seguía y corría en el directorio anterior. Igual detrás de una llegada que no se pudo leer
    // y no llegó al filtro (podía ser un ssh_set_cwd). Lo que sí sigue: lo que no depende del directorio, un ssh_set_cwd
    // absoluto detrás del que falló, y lo que esperaba a uno que ya registró su cambio (lo decide la herramienta, con su
    // rastro y su texto, también el del reset).
    public sealed partial class LlegadasPeticionesTests
    {
        private const string FraseSinFijar = "No se ha enviado nada: el ssh_set_cwd de ana@servidor del que dependía no se completó";

        private static string SetCwd(string ruta) => $"{{\"destino\":\"{Destino}\",\"ruta\":\"{ruta}\"}}";

        private static readonly string ExecLs = $"{{\"destino\":\"{Destino}\",\"comando\":\"ls\"}}";

        // Un siguiente que responde con error (como el validador) o lanza (como la herramienta antes de registrar el cambio), al
        // soltarlo.
        private static McpRequestHandler<CallToolRequestParams, CallToolResult> Rechazado(Task soltar, bool isExcepcion) =>
            async (_, _) =>
            {
                await soltar;
                return isExcepcion
                    ? throw new InvalidOperationException("rechazado antes de registrar el cambio")
                    : new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "rechazado" }] };
            };

        private static string Texto(CallToolResult resultado) => resultado.Content.Count > 0 && resultado.Content[0] is TextContentBlock bloque ? bloque.Text : string.Empty;

        // isTerminadoAntes: el ssh_set_cwd termina antes de que la llamada de detrás llegue al filtro (lo que cuenta es que
        // seguía en curso cuando llegó); si no, la de detrás lo espera en el filtro.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task SetCwdRechazadoAntesDeSuHerramienta_LoQueLoEsperabaFallaSinLlamarASuHerramienta(bool isExcepcion, bool isTerminadoAntes)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", SetCwd("/srv"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> setCwd = llegadas.Filtro(Rechazado(soltar.Task, isExcepcion))(Contexto(new RequestId(1), "ssh_set_cwd", SetCwd("/srv")), default).AsTask();
            Task<CallToolResult>? exec = isTerminadoAntes ? null : llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            bool isConElSetCwdEnCurso = execLlamado.Task.IsCompleted;
            soltar.SetResult();
            try
            {
                _ = await setCwd.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (InvalidOperationException ex)
            {
                // Esperado con isExcepcion: el rechazo de la herramienta sale por el filtro.
                _ = ex.Message.Should().Be("rechazado antes de registrar el cambio");
            }

            exec ??= llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            CallToolResult resultado = await exec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isConElSetCwdEnCurso.Should().BeFalse("el ssh_exec espera al ssh_set_cwd");
            _ = execLlamado.Task.IsCompleted.Should().BeFalse("su ssh_set_cwd no se fijó: no se llama a su herramienta");
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(FraseSinFijar).And.Contain("el comando empezaría en el directorio de trabajo anterior");
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // El tope del ssh_set_cwd en el filtro: espera como barrera a un ssh_exec largo y agota el suyo sin llegar a su
        // herramienta; el ssh_exec de detrás, que lo esperaba, falla sin llamar a la suya.
        [Fact]
        public async Task SetCwdQueAgotaSuTopeEnElFiltro_LoQueLoEsperabaFallaSinLlamarASuHerramienta()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System) { TopeBarrera = TimeSpan.FromMilliseconds(300) };
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", ExecLs)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_set_cwd", SetCwd("/b"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", ExecLs)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> largo, TaskCompletionSource soltar, TaskCompletionSource largoLlamado) = Retenido();
            TaskCompletionSource setCwdLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult> x = llegadas.Filtro(largo)(Contexto(new RequestId(1), "ssh_exec", ExecLs), default).AsTask();
            await largoLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Act
            Task<CallToolResult> setCwd = llegadas.Filtro(Inmediato(setCwdLlamado))(Contexto(new RequestId(2), "ssh_set_cwd", SetCwd("/b")), default).AsTask();
            Task<CallToolResult> exec = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask();
            CallToolResult enElTope = await setCwd.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await exec.WaitAsync(TimeSpan.FromSeconds(5));
            soltar.SetResult();
            _ = await x;

            // Assert
            _ = enElTope.IsError.Should().BeTrue();
            _ = setCwdLlamado.Task.IsCompleted.Should().BeFalse();
            _ = execLlamado.Task.IsCompleted.Should().BeFalse("su ssh_set_cwd agotó su tope sin fijarse: no se llama a su herramienta");
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(FraseSinFijar);
        }

        // La cancelación del ssh_set_cwd mientras espera en el filtro (como barrera, a un ssh_exec largo): lo de detrás falla.
        [Fact]
        public async Task SetCwdCanceladoEnElFiltro_LoQueLoEsperabaFallaSinLlamarASuHerramienta()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", ExecLs)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_set_cwd", SetCwd("/b"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", ExecLs)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> largo, TaskCompletionSource soltar, TaskCompletionSource largoLlamado) = Retenido();
            TaskCompletionSource setCwdLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource cancelacion = new();
            Task<CallToolResult> x = llegadas.Filtro(largo)(Contexto(new RequestId(1), "ssh_exec", ExecLs), default).AsTask();
            await largoLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Act
            Task<CallToolResult> setCwd = llegadas.Filtro(Inmediato(setCwdLlamado))(Contexto(new RequestId(2), "ssh_set_cwd", SetCwd("/b")), cancelacion.Token).AsTask();
            Task<CallToolResult> exec = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask();
            bool isConElSetCwdEsperando = execLlamado.Task.IsCompleted;
            await cancelacion.CancelAsync();
            Func<Task> cancelado = () => setCwd.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await cancelado.Should().ThrowAsync<OperationCanceledException>();
            CallToolResult resultado = await exec.WaitAsync(TimeSpan.FromSeconds(5));
            soltar.SetResult();
            _ = await x;

            // Assert
            _ = isConElSetCwdEsperando.Should().BeFalse();
            _ = setCwdLlamado.Task.IsCompleted.Should().BeFalse();
            _ = execLlamado.Task.IsCompleted.Should().BeFalse("su ssh_set_cwd se canceló sin fijarse: no se llama a su herramienta");
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(FraseSinFijar);
        }

        // El ssh_set_cwd que el cliente cancela en el filtro no tiene respuesta (el SDK no responde a lo cancelado): el texto de lo
        // de detrás no remite a ella y dice que se canceló.
        [Fact]
        public async Task SetCwdCanceladoEnElFiltro_LoDeDetrasNoRemiteASuRespuesta()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", ExecLs)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_set_cwd", SetCwd("/b"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", ExecLs)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> largo, TaskCompletionSource soltar, TaskCompletionSource largoLlamado) = Retenido();
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource cancelacion = new();
            Task<CallToolResult> x = llegadas.Filtro(largo)(Contexto(new RequestId(1), "ssh_exec", ExecLs), default).AsTask();
            await largoLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Act
            Task<CallToolResult> setCwd = llegadas.Filtro(Inmediato(new TaskCompletionSource()))(Contexto(new RequestId(2), "ssh_set_cwd", SetCwd("/b")), cancelacion.Token).AsTask();
            Task<CallToolResult> exec = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask();
            await cancelacion.CancelAsync();
            _ = await Record.ExceptionAsync(() => setCwd.WaitAsync(TimeSpan.FromSeconds(5)));
            CallToolResult resultado = await exec.WaitAsync(TimeSpan.FromSeconds(5));
            soltar.SetResult();
            _ = await x;

            // Assert
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(FraseSinFijar).And.Contain("el cliente lo canceló, sin respuesta").And.NotContain("su respuesta");
            _ = execLlamado.Task.IsCompleted.Should().BeFalse();
        }

        // Una llegada desconocida que el SDK rechaza antes del filtro (termina al responder): podía ser un ssh_set_cwd de este
        // destino, así que lo de detrás que depende del directorio falla cerrado y lo dice.
        [Fact]
        public async Task LlegadaDesconocidaQueNoLlegaAlFiltro_LoQueDependeDelDirectorioFallaSinLlamarASuHerramienta()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.Anotar(new LectorLlamada.Llamada(true, "s:x", null, null, IsDesconocida: true));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            llegadas.Responder(new RequestId("x"));
            CallToolResult resultado = await llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = execLlamado.Task.IsCompleted.Should().BeFalse("no se sabe si la llamada que no se pudo leer era un ssh_set_cwd");
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith("No se ha enviado nada: una llamada lanzada antes que esta no se pudo leer y podía ser un ssh_set_cwd de ana@servidor").And.Contain("Repite la llamada");
        }

        // Una llegada desconocida que sí llega al filtro: cuenta lo que es. Un ssh_set_cwd de este destino que falla hace fallar
        // lo de detrás; otra herramienta, aunque falle, o un ssh_set_cwd de otro destino, no (ver también
        // LlegadaDesconocida_EsBarreraParaCualquierDestino).
        [Theory]
        [InlineData("ssh_set_cwd", "{\"destino\":\"ana@servidor\",\"ruta\":\"/a\"}", true)]
        [InlineData("ssh_set_cwd", "{\"destino\":\"otro@sitio\",\"ruta\":\"/a\"}", false)]
        [InlineData("ssh_stat", "{\"destino\":\"ana@servidor\",\"ruta\":\"/a\"}", false)]
        public async Task LlegadaDesconocidaQueLlegaAlFiltroYFalla_CuentaLoQueEs(string herramienta, string argumentos, bool isFallaLaDeDetras)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.Anotar(new LectorLlamada.Llamada(true, "s:x", null, null, IsDesconocida: true));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            _ = await llegadas.Filtro(Rechazado(Task.CompletedTask, isExcepcion: false))(Contexto(new RequestId("x"), herramienta, argumentos), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = execLlamado.Task.IsCompleted.Should().Be(!isFallaLaDeDetras);
            _ = (resultado.IsError == true).Should().Be(isFallaLaDeDetras);
            if (isFallaLaDeDetras)
                _ = Texto(resultado).Should().StartWith(FraseSinFijar);
        }

        // Detrás de un ssh_set_cwd que no se fijó: un ssh_set_cwd relativo falla sin llamar a su herramienta (parte del
        // directorio que ese no fijó), y lo que llega detrás de él también; uno absoluto, '' o '~' sí se llama y, si se fija,
        // lo de detrás sigue; lo que no depende del directorio (una ruta absoluta) sigue siempre.
        [Theory]
        [InlineData("relativo", false)]
        [InlineData("/absoluto", true)]
        [InlineData("", true)]
        [InlineData("~", true)]
        [InlineData("~/x", true)]
        public async Task SetCwdDetrasDeOtroQueNoSeFijo_SoloElRelativoFalla(string ruta, bool isSeLlama)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            const string Lectura = "{\"destino\":\"ana@servidor\",\"ruta\":\"/etc/hosts\"}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", SetCwd("/srv"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_set_cwd", SetCwd(ruta))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", ExecLs)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(4, "ssh_read_file", Lectura)));
            TaskCompletionSource segundoLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource lecturaLlamada = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            _ = await llegadas.Filtro(Rechazado(Task.CompletedTask, isExcepcion: false))(Contexto(new RequestId(1), "ssh_set_cwd", SetCwd("/srv")), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult segundo = await llegadas.Filtro(Inmediato(segundoLlamado))(Contexto(new RequestId(2), "ssh_set_cwd", SetCwd(ruta)), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult exec = await llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult lectura = await llegadas.Filtro(Inmediato(lecturaLlamada))(Contexto(new RequestId(4), "ssh_read_file", Lectura), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = segundoLlamado.Task.IsCompleted.Should().Be(isSeLlama);
            _ = execLlamado.Task.IsCompleted.Should().Be(isSeLlama, "lo de detrás sigue si el segundo ssh_set_cwd se fijó");
            _ = (segundo.IsError == true).Should().Be(!isSeLlama);
            _ = (exec.IsError == true).Should().Be(!isSeLlama);
            if (!isSeLlama)
                _ = Texto(segundo).Should().StartWith(FraseSinFijar).And.Contain("la ruta relativa 'relativo'");
            _ = lecturaLlamada.Task.IsCompleted.Should().BeTrue("una ruta absoluta no depende del directorio");
            _ = lectura.IsError.Should().NotBe(true);
        }

        // El ssh_set_cwd y lo de detrás llegan en el mismo trozo de stdin (la misma lectura), y el ssh_set_cwd, rechazado sin E/S,
        // termina antes de que se anote la línea de detrás: seguía en curso cuando esta llegó, así que cuenta y lo de detrás falla.
        // El control: lo que se lee cuando ya había terminado no lo cuenta (su respuesta ya pudo verse) y sigue.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SetCwdQueTerminaAntesDeAnotarseLaDeDetras_CuentaSiSeLeyoAntesDeSuFin(bool isLeidaAntesDelFin)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            long lectura = InstantesLlamadas.Siguiente();
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", SetCwd("/srv"))), lectura);
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            _ = await llegadas.Filtro(Rechazado(Task.CompletedTask, isExcepcion: false))(Contexto(new RequestId(1), "ssh_set_cwd", SetCwd("/srv")), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)), isLeidaAntesDelFin ? lectura : InstantesLlamadas.Siguiente());
            CallToolResult resultado = await llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = execLlamado.Task.IsCompleted.Should().Be(!isLeidaAntesDelFin);
            _ = (resultado.IsError == true).Should().Be(isLeidaAntesDelFin);
            if (isLeidaAntesDelFin)
                _ = Texto(resultado).Should().StartWith(FraseSinFijar);
        }

        // El control de lo que decide la herramienta: un ssh_set_cwd que ya registró su cambio (CambiosDirectorioPendientes) y
        // falla después deja seguir a lo de detrás hasta su herramienta, que lo rechaza con su rastro y su texto (también el de
        // un reset con vaciarCola=true).
        [Fact]
        public async Task SetCwdQueRegistroSuCambioYFalla_LoDeDetrasLlegaASuHerramienta()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            CambiosDirectorioPendientes cambios = new();
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", SetCwd("/srv"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act: el ssh_set_cwd registra su cambio y falla después.
            _ = await llegadas.Filtro((_, _) =>
            {
                using CambioDirectorio cambio = cambios.Iniciar("ana@servidor:22", InstantesLlamadas.DeEstaLlamada());
                return ValueTask.FromResult(new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "el directorio no existe" }] });
            })(Contexto(new RequestId(1), "ssh_set_cwd", SetCwd("/srv")), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = execLlamado.Task.IsCompleted.Should().BeTrue("lo decide la herramienta del ssh_exec, con el rastro del cambio");
            _ = resultado.IsError.Should().NotBe(true);
        }
    }
}
