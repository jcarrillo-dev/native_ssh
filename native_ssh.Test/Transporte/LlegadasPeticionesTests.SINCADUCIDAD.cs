using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Sesion;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Una llegada no pierde su sitio por tiempo mientras su petición sigue en el SDK: se suelta cuando sale su respuesta
    // (Responder) o cuando el cliente la cancela (Cancelar), no a los 10 s. Antes caducaba (PlazoSinEmpezar) y, si el SDK tardaba
    // más en llevarla al filtro, lo de detrás dejaba de esperarla: una escritura pasaba antes que el ssh_set_readonly de delante,
    // la cola se invertía, una lectura fallaba por un ssh_set_cwd que después sí se fijaba, y la llamada entregada tarde corría
    // sin su llegada (con un instante nuevo, posterior a un reset con vaciarCola que llegó después que ella, y esperando a las
    // que llegaron detrás). El reloj falso dispara todo temporizador sin mirar su plazo: lo que pasara más de 10 s después.
    public sealed partial class LlegadasPeticionesTests
    {
        private const string Marca = "{\"destino\":\"ana@servidor\"}";
        private const string EscrituraAbsoluta = "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/a.txt\",\"contenido\":\"x\"}";

        // Un siguiente que anota en 'orden' que se llamó a su herramienta y responde sin error.
        private static McpRequestHandler<CallToolRequestParams, CallToolResult> Anotado(List<string> orden, string nombre) =>
            (_, _) =>
            {
                lock (orden)
                    orden.Add(nombre);
                return ValueTask.FromResult(new CallToolResult());
            };

        // Un ssh_set_readonly (X) y, detrás, una escritura (W). X tarda en llegar al filtro: W la sigue
        // esperando y corre después de ella.
        [Fact]
        public async Task SoloLecturaQueTardaEnLlegarAlFiltro_LaEscrituraDeDetrasLaEspera()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_readonly", Marca)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_write_file", EscrituraAbsoluta)));
            List<string> orden = [];

            // Act
            Task<CallToolResult> escritura = llegadas.Filtro(Anotado(orden, "escritura"))(Contexto(new RequestId(2), "ssh_write_file", EscrituraAbsoluta), default).AsTask();
            reloj.Disparar();
            int pendientesTrasDisparar = llegadas.Pendientes;
            bool isEscritaSinLaMarca = escritura.IsCompleted;
            _ = await llegadas.Filtro(Anotado(orden, "marca"))(Contexto(new RequestId(1), "ssh_set_readonly", Marca), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            _ = await escritura.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = pendientesTrasDisparar.Should().Be(2, "la llegada del ssh_set_readonly no caduca");
            _ = isEscritaSinLaMarca.Should().BeFalse("la escritura la sigue esperando");
            _ = orden.Should().Equal("marca", "escritura");
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // Dos ssh_exec (X, Y). X tarda en llegar al filtro: el turno de Y en la cola no se cumple
        // hasta que X deja su último paso, y X corre con su llegada.
        [Fact]
        public async Task ExecQueTardaEnLlegarAlFiltro_ElDeDetrasNoEntraAntesEnLaCola()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", ExecLs)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            HerramientaDeCola x = new();
            HerramientaDeCola y = new();
            Task<CallToolResult> tareaY = llegadas.Filtro(y.Siguiente(isPideTurno: true))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            Task turnoY = (await y.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;

            // Act
            reloj.Disparar();
            int pendientesTrasDisparar = llegadas.Pendientes;
            bool isTurnoSinX = turnoY.IsCompleted;
            Task<CallToolResult> tareaX = llegadas.Filtro(x.Siguiente(isPideTurno: true))(Contexto(new RequestId(1), "ssh_exec", ExecLs), default).AsTask();
            ILlegadaLlamada llegadaX = await x.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task? turnoX = await x.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool isTurnoAntesDelPasoDeX = turnoY.IsCompleted;
            llegadaX.PasoEnLaCola(isUltimoPaso: true, isAplazada: false);
            await turnoY.WaitAsync(TimeSpan.FromSeconds(5));
            (await y.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            x.Soltar.SetResult();
            y.Soltar.SetResult();
            _ = await Task.WhenAll(tareaX, tareaY).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = pendientesTrasDisparar.Should().Be(2, "la llegada de X no caduca");
            _ = isTurnoSinX.Should().BeFalse("Y no entra en la cola antes que X");
            _ = turnoX.Should().BeNull("X es la primera: no espera a nadie");
            _ = isTurnoAntesDelPasoDeX.Should().BeFalse("Y espera a que X deje su último paso");
            _ = turnoY.IsCompletedSuccessfully.Should().BeTrue();
        }

        // Un ssh_reset_shell (X) y, detrás, un ssh_exec (W). X tarda en llegar al filtro: el ssh_exec lo sigue esperando.
        [Fact]
        public async Task ResetQueTardaEnLlegarAlFiltro_ElExecDeDetrasLoEspera()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_reset_shell", Marca)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            List<string> orden = [];

            // Act
            Task<CallToolResult> exec = llegadas.Filtro(Anotado(orden, "exec"))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            reloj.Disparar();
            int pendientesTrasDisparar = llegadas.Pendientes;
            bool isExecSinElReset = exec.IsCompleted;
            _ = await llegadas.Filtro(Anotado(orden, "reset"))(Contexto(new RequestId(1), "ssh_reset_shell", Marca), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            _ = await exec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = pendientesTrasDisparar.Should().Be(2, "la llegada del reset no caduca");
            _ = isExecSinElReset.Should().BeFalse("el ssh_exec lo sigue esperando");
            _ = orden.Should().Equal("reset", "exec");
        }

        // Un ssh_set_cwd (X) y, detrás, una lectura relativa (Z). X tarda en llegar al filtro y después
        // fija el directorio: Z no falla por un ssh_set_cwd «que no se fijó», sino que corre después, en el directorio nuevo.
        [Fact]
        public async Task SetCwdQueTardaEnLlegarAlFiltro_LaLecturaDeDetrasLoEsperaYCorre()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            const string Lectura = "{\"destino\":\"ana@servidor\",\"ruta\":\"f.txt\"}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", SetCwd("/srv"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_read_file", Lectura)));
            List<string> orden = [];

            // Act
            Task<CallToolResult> lectura = llegadas.Filtro(Anotado(orden, "lectura"))(Contexto(new RequestId(2), "ssh_read_file", Lectura), default).AsTask();
            reloj.Disparar();
            int pendientesTrasDisparar = llegadas.Pendientes;
            bool isLecturaSinElSetCwd = lectura.IsCompleted;
            _ = await llegadas.Filtro(Anotado(orden, "setcwd"))(Contexto(new RequestId(1), "ssh_set_cwd", SetCwd("/srv")), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await lectura.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = pendientesTrasDisparar.Should().Be(2, "la llegada del ssh_set_cwd no caduca");
            _ = isLecturaSinElSetCwd.Should().BeFalse("la lectura lo sigue esperando");
            _ = resultado.IsError.Should().NotBe(true, "el ssh_set_cwd se fijó");
            _ = orden.Should().Equal("setcwd", "lectura");
        }

        // Un ssh_exec (X) que llegó antes que un ssh_reset_shell con vaciarCola (R) tarda en llegar al filtro:
        // su herramienta ve el instante de su llegada, anterior al del reset (y el vaciado lo para), no uno nuevo.
        [Fact]
        public async Task ExecAnteriorAlResetQueTardaEnLlegarAlFiltro_ConservaElInstanteDeSuLlegada()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            string reset = $"{{\"destino\":\"{Destino}\",\"vaciarCola\":true}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", ExecLs)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_reset_shell", reset)));
            long instanteReset = 0;
            long instanteExec = 0;

            // Act
            _ = await llegadas.Filtro((_, _) =>
            {
                instanteReset = InstantesLlamadas.DeEstaLlamada();
                return ValueTask.FromResult(new CallToolResult());
            })(Contexto(new RequestId(2), "ssh_reset_shell", reset), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            reloj.Disparar();
            int pendientesTrasDisparar = llegadas.Pendientes;
            _ = await llegadas.Filtro((_, _) =>
            {
                instanteExec = InstantesLlamadas.DeEstaLlamada();
                return ValueTask.FromResult(new CallToolResult());
            })(Contexto(new RequestId(1), "ssh_exec", ExecLs), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = pendientesTrasDisparar.Should().Be(1, "la llegada del ssh_exec no caduca");
            _ = instanteExec.Should().BeLessThan(instanteReset, "el ssh_exec llegó antes que el reset, aunque su filtro corra después");
        }

        // Una llamada (X) que tarda en llegar al filtro no espera a lo que llegó después que ella (un
        // ssh_set_readonly en curso).
        [Fact]
        public async Task LlamadaQueTardaEnLlegarAlFiltro_NoEsperaALoQueLlegoDespues()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", ExecLs)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_set_readonly", Marca)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> marcado, TaskCompletionSource soltar, TaskCompletionSource marcadoLlamado) = Retenido();
            Task<CallToolResult> enMarca = llegadas.Filtro(marcado)(Contexto(new RequestId(2), "ssh_set_readonly", Marca), default).AsTask();
            await marcadoLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            reloj.Disparar();
            int pendientesTrasDisparar = llegadas.Pendientes;
            Task<CallToolResult> exec = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(1), "ssh_exec", ExecLs), default).AsTask();
            bool isExecConLaMarcaEnCurso = execLlamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await enMarca.WaitAsync(TimeSpan.FromSeconds(5));
            _ = await exec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = pendientesTrasDisparar.Should().Be(2, "la llegada del ssh_exec no caduca");
            _ = isExecConLaMarcaEnCurso.Should().BeTrue("el ssh_set_readonly llegó después que el ssh_exec: no lo espera");
        }

        // El final nuevo: una llegada que nunca llega al filtro (el SDK la rechazó) no crea temporizador ni caduca; la suelta su
        // respuesta, y entonces lo de detrás (el turno de un ssh_exec en la cola) sigue.
        [Fact]
        public async Task LlegadaQueNoLlegaAlFiltro_NoCaducaYLaSueltaSuRespuesta()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", ExecLs)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            int temporizadoresAlAnotar = reloj.Creados;
            HerramientaDeCola y = new();
            Task<CallToolResult> tareaY = llegadas.Filtro(y.Siguiente(isPideTurno: true))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            Task turnoY = (await y.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;

            // Act
            reloj.Disparar();
            bool isTurnoTrasDisparar = turnoY.IsCompleted;
            int pendientesTrasDisparar = llegadas.Pendientes;
            llegadas.Responder(new RequestId(1));
            await turnoY.WaitAsync(TimeSpan.FromSeconds(5));
            (await y.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            y.Soltar.SetResult();
            _ = await tareaY.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = temporizadoresAlAnotar.Should().Be(0, "anotar una llegada no pone ningún plazo");
            _ = isTurnoTrasDisparar.Should().BeFalse("sin respuesta ni cancelación, la de delante sigue en su sitio");
            _ = pendientesTrasDisparar.Should().Be(2);
            _ = turnoY.IsCompletedSuccessfully.Should().BeTrue("la respuesta de la de delante la suelta");
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // El otro final: el cliente cancela una llamada que aún no llegó al filtro (notifications/cancelled). Su llegada se
        // suelta y lo que la esperaba sigue; si era un ssh_set_cwd, lo que dependía de él falla y dice que el cliente lo canceló.
        [Fact]
        public async Task SetCwdQueNoLlegaAlFiltro_LaSueltaSuCancelacionYLoDeDetrasLoDice()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            const string Lectura = "{\"destino\":\"ana@servidor\",\"ruta\":\"f.txt\"}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", SetCwd("/srv"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_read_file", Lectura)));
            TaskCompletionSource lecturaLlamada = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // Act
            Task<CallToolResult> lectura = llegadas.Filtro(Inmediato(lecturaLlamada))(Contexto(new RequestId(2), "ssh_read_file", Lectura), default).AsTask();
            reloj.Disparar();
            int pendientesTrasDisparar = llegadas.Pendientes;
            bool isLecturaTrasDisparar = lectura.IsCompleted;
            llegadas.Cancelar(new RequestId(1));
            CallToolResult resultado = await lectura.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = pendientesTrasDisparar.Should().Be(2, "sin respuesta ni cancelación, el ssh_set_cwd sigue en su sitio");
            _ = isLecturaTrasDisparar.Should().BeFalse();
            _ = lecturaLlamada.Task.IsCompleted.Should().BeFalse("el ssh_set_cwd no se fijó: no se llama a la herramienta de la lectura");
            _ = resultado.IsError.Should().BeTrue();
            _ = Texto(resultado).Should().StartWith(FraseSinFijar).And.Contain("el cliente lo canceló, sin respuesta");
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // La llamada cuya llegada soltó su cancelación y que el SDK entrega después al filtro no llama a su herramienta: correría
        // fuera de su sitio (sin su llegada, detrás de lo que llegó después). Con el token cancelado, como lo entrega el SDK, se
        // cancela; sin él, tampoco se ejecuta.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task LlamadaCanceladaAntesDelFiltro_SiLlegaDespuesNoLlamaASuHerramienta(bool isTokenCancelado)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", ExecLs)));
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource cancelacion = new();
            if (isTokenCancelado)
                await cancelacion.CancelAsync();

            // Act
            llegadas.Cancelar(new RequestId(1));
            Exception? error = await Record.ExceptionAsync(() => llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(1), "ssh_exec", ExecLs), cancelacion.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));

            // Assert
            _ = execLlamado.Task.IsCompleted.Should().BeFalse("su llegada ya se soltó con la cancelación: no corre fuera de su sitio");
            _ = error.Should().BeAssignableTo<OperationCanceledException>();
            _ = llegadas.Pendientes.Should().Be(0);
        }

        // La cancelación de una llamada que ya está en el filtro (o ya respondió) no toca su llegada: la suelta su filtro.
        [Fact]
        public async Task CancelacionDeUnaLlamadaYaEnElFiltro_NoSueltaSuLlegada()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_set_cwd", SetCwd("/srv"))));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            (McpRequestHandler<CallToolRequestParams, CallToolResult> cambio, TaskCompletionSource soltar, TaskCompletionSource cambioLlamado) = Retenido();
            Task<CallToolResult> setCwd = llegadas.Filtro(cambio)(Contexto(new RequestId(1), "ssh_set_cwd", SetCwd("/srv")), default).AsTask();
            await cambioLlamado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            TaskCompletionSource execLlamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult> exec = llegadas.Filtro(Inmediato(execLlamado))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();

            // Act
            llegadas.Cancelar(new RequestId(1));
            bool isExecTrasLaCancelacion = execLlamado.Task.IsCompleted;
            soltar.SetResult();
            _ = await setCwd.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await exec.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isExecTrasLaCancelacion.Should().BeFalse("el ssh_set_cwd sigue en su herramienta: su llegada la suelta su filtro");
            _ = resultado.IsError.Should().NotBe(true);
            _ = execLlamado.Task.IsCompleted.Should().BeTrue();
        }
    }
}
