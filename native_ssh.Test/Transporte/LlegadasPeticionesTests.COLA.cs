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
    // El turno en la cola del shell (ILlegadaLlamada.TurnoEnLaCola): la orden de una llamada ordenada entra en la cola cuando
    // las ordenadas que llegaron antes con su mismo texto de destino han dejado allí su último paso o han terminado sin dejarlo.
    // Las herramientas de prueba hacen lo que haría la de verdad: pedir el turno, avisar de su paso, terminar.
    public sealed partial class LlegadasPeticionesTests
    {
        // Una herramienta de prueba que, al llamarla, anota su llegada y su turno, y espera a que la prueba la suelte.
        private const string ReemplazoA = "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/a\"}";
        private const string ReemplazoB = "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/b\"}";

        // P (delante) tiene una petición en curso y no ha dejado su último paso; R (en medio, con isConR) pidió su turno detrás de
        // P, su petición se canceló por su plazo y su llamada terminó con el paso aún esperando turno; F (detrás) pide su turno. R
        // espera a la cola (su paso aplazado) como P espera a su petición: el tope de F no corre por ninguna de las dos, y en
        // cuanto P deja la cola y R su paso, F entra. Antes se agotaba el tope de F a R y, al terminar P, F se cancelaba con un
        // aviso sin nadie en la lista: «antes que esta () lleva 120 s».
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Turno_TrasUnaLlamadaTerminadaConSuPasoAplazado_ElTopeNoCancelaLoQueYaPuedeEntrar(bool isConR)
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_replace_file_content", ReemplazoA)));
            if (isConR)
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_replace_file_content", ReemplazoB)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(3, "ssh_exec", ExecLs)));
            _ = DestinoSsh.TryParse("ana@servidor", "x", out DestinoSsh destino);
            HerramientaDeCola p = new();
            Task<CallToolResult> tareaP = llegadas.Filtro(p.Siguiente(isPideTurno: false))(Contexto(new RequestId(1), "ssh_replace_file_content", ReemplazoA), default).AsTask();
            ILlegadaLlamada llegadaP = await p.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Peticion lecturaP = new(destino, "lectura P", TimeSpan.FromSeconds(30), 1024, TimeProvider.System);
            llegadaP.AnotarPeticion(lecturaP);
            Task? turnoR = null;
            ILlegadaLlamada? llegadaR = null;
            if (isConR)
            {
                TaskCompletionSource<Task?> turno = new(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource<ILlegadaLlamada> deR = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Peticion lecturaR = new(destino, "lectura R", TimeSpan.FromSeconds(30), 1024, TimeProvider.System);
                CallToolResult resultadoR = await llegadas.Filtro(async (_, _) =>
                {
                    ILlegadaLlamada propia = InstantesLlamadas.Llegada!;
                    _ = deR.TrySetResult(propia);
                    propia.AnotarPeticion(lecturaR);
                    _ = turno.TrySetResult(propia.TurnoEnLaCola());
                    // Su herramienta agota su plazo mientras la orden espera su turno: la cancela y responde con su error.
                    _ = lecturaR.SolicitarCancelacion(TimeSpan.FromSeconds(60));
                    await Task.Yield();
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "La operación no terminó en 60 s (estado: TiempoAgotado)." }] };
                })(Contexto(new RequestId(2), "ssh_replace_file_content", ReemplazoB), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                turnoR = await turno.Task.WaitAsync(TimeSpan.FromSeconds(5));
                llegadaR = await deR.Task.WaitAsync(TimeSpan.FromSeconds(5));
                _ = resultadoR.IsError.Should().BeTrue();
            }

            HerramientaDeCola f = new();
            int temporizadoresAntes = reloj.Creados;
            Task<CallToolResult> tareaF = llegadas.Filtro(f.Siguiente(isPideTurno: true))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask();
            Task turnoF = (await f.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;
            int temporizadoresAlPedir = reloj.Creados;

            // Act: vence lo que haya de tope; después P termina y (con R) el paso aplazado de R recibe su turno y se descarta, como
            // en GestorSesiones.EncolarCuandoLeToqueAsync con su petición ya terminada: ya no queda nada delante de F.
            reloj.Disparar();
            bool isCompletadoTrasDisparar = turnoF.IsCompleted;
            _ = lecturaP.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
            p.Soltar.SetResult();
            _ = await tareaP.WaitAsync(TimeSpan.FromSeconds(5));
            if (isConR)
            {
                await turnoR!.WaitAsync(TimeSpan.FromSeconds(5));
                llegadaR!.PasoEnLaCola(isUltimoPaso: false, isAplazada: true);
            }

            Exception? alFinal = await Record.ExceptionAsync(() => turnoF.WaitAsync(TimeSpan.FromSeconds(5)));
            (await f.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            f.Soltar.SetResult();
            _ = await tareaF.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = temporizadoresAlPedir.Should().Be(temporizadoresAntes, "P espera a su petición y R a la cola (su paso aplazado): el tope de F no corre por ninguna");
            _ = isCompletadoTrasDisparar.Should().BeFalse("P sigue con su petición en curso");
            _ = alFinal.Should().BeNull("en cuanto P deja la cola y R su paso, ya no queda nada delante de F");
        }

        // Un tope que vence a una de delante (X: en marcha, sin peticiones y sin dejar su último paso) mientras otra (Y) sigue
        // con una petición en curso se vuelve a mirar cuando termina la espera a Y: si X ya dejó su paso, F entra; antes se
        // cancelaba igual, con el aviso sin nadie en la lista. Y si X sigue sin dejarlo, el aviso la nombra. El gancho de la
        // prueba asegura que el tope de X se agotó (su espera ya terminó con el error) antes de que X deje su paso.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Turno_UnTopeVencido_SeVuelveAMirarAlTerminarLasDemasEsperas(bool isXDejaSuPaso)
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            TaskCompletionSource agotado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            LlegadasPeticiones llegadas = new(reloj) { TopeAgotadoPrueba = () => agotado.TrySetResult() };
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
            ILlegadaLlamada llegadaX = await x.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            int temporizadoresAntes = reloj.Creados;
            Task<CallToolResult> tareaF = llegadas.Filtro(f.Siguiente(isPideTurno: true))(Contexto(new RequestId(3), "ssh_exec", ExecLs), default).AsTask();
            Task turnoF = (await f.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;
            await EsperarHastaAsync(() => reloj.Creados > temporizadoresAntes);

            // Act: vence el tope de F a X; X deja (o no) su último paso; después Y termina y deja la cola.
            reloj.Disparar();
            await agotado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            bool isCompletadoTrasDisparar = turnoF.IsCompleted;
            if (isXDejaSuPaso)
                llegadaX.PasoEnLaCola(isUltimoPaso: true, isAplazada: false);
            _ = lecturaY.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
            llegadaY.PasoEnLaCola(isUltimoPaso: true, isAplazada: false);
            Exception? alFinal = await Record.ExceptionAsync(() => turnoF.WaitAsync(TimeSpan.FromSeconds(5)));
            (await f.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            y.Soltar.SetResult();
            x.Soltar.SetResult();
            f.Soltar.SetResult();
            _ = await Task.WhenAll(tareaY, tareaX, tareaF).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isCompletadoTrasDisparar.Should().BeFalse("Y sigue con su petición en curso");
            if (isXDejaSuPaso)
                _ = alFinal.Should().BeNull("al terminar la espera a Y, ya no queda nada delante de F");
            else
                _ = alFinal.Should().BeOfType<TimeoutException>().Which.Message.Should().StartWith("Cancelada antes de empezar: una llamada a ana@servidor lanzada antes que esta (ssh_write_file) lleva 120 s en marcha");
        }

        private sealed class HerramientaDeCola
        {
            public TaskCompletionSource<ILlegadaLlamada> Llegada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<Task?> Turno { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Soltar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public McpRequestHandler<CallToolRequestParams, CallToolResult> Siguiente(bool isPideTurno) =>
                async (_, _) =>
                {
                    ILlegadaLlamada llegada = InstantesLlamadas.Llegada!;
                    _ = Llegada.TrySetResult(llegada);
                    _ = Turno.TrySetResult(isPideTurno ? llegada.TurnoEnLaCola() : null);
                    await Soltar.Task;
                    return new CallToolResult();
                };
        }

        [Fact]
        public async Task Turno_LaOrdenDeDetrasEntraCuandoLaDeDelanteDejaSuUltimoPaso()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", ExecLs)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            HerramientaDeCola delante = new();
            HerramientaDeCola detras = new();
            Task<CallToolResult> a = llegadas.Filtro(delante.Siguiente(isPideTurno: true))(Contexto(new RequestId(1), "ssh_exec", ExecLs), default).AsTask();
            ILlegadaLlamada llegadaDelante = await delante.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = (await delante.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeNull("no hay nada delante");

            // Act
            Task<CallToolResult> b = llegadas.Filtro(detras.Siguiente(isPideTurno: true))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            Task turno = (await detras.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;
            bool isAntesDelPaso = turno.IsCompleted;
            llegadaDelante.PasoEnLaCola(isUltimoPaso: true, isAplazada: false);
            await turno.WaitAsync(TimeSpan.FromSeconds(5));
            (await detras.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            delante.Soltar.SetResult();
            detras.Soltar.SetResult();
            _ = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = turno.Should().NotBeNull();
            _ = isAntesDelPaso.Should().BeFalse("la de delante aún no había dejado su último paso");
            _ = turno.IsCompletedSuccessfully.Should().BeTrue("la de delante ya lo dejó, aunque su llamada siga en curso");
        }

        // La de delante termina sin dejar ningún paso (falló antes de encolar): la de detrás entra.
        [Fact]
        public async Task Turno_LaDeDelanteTerminaSinUltimoPaso_LaDeDetrasEntra()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/a\",\"contenido\":\"x\"}")));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            HerramientaDeCola delante = new();
            HerramientaDeCola detras = new();
            Task<CallToolResult> a = llegadas.Filtro(delante.Siguiente(isPideTurno: false))(Contexto(new RequestId(1), "ssh_write_file", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/a\",\"contenido\":\"x\"}"), default).AsTask();
            _ = await delante.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<CallToolResult> b = llegadas.Filtro(detras.Siguiente(isPideTurno: true))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            Task turno = (await detras.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;
            bool isAntesDeTerminar = turno.IsCompleted;

            // Act
            delante.Soltar.SetResult();
            _ = await a.WaitAsync(TimeSpan.FromSeconds(5));
            await turno.WaitAsync(TimeSpan.FromSeconds(5));
            (await detras.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            detras.Soltar.SetResult();
            _ = await b.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isAntesDeTerminar.Should().BeFalse();
            _ = turno.IsCompletedSuccessfully.Should().BeTrue();
        }

        // La de delante responde con su orden aún esperando su turno (un ssh_exec que responde 'Encolado'): su llamada termina,
        // pero la de detrás sigue esperando hasta que esa orden entre; si no, entraría antes que ella.
        [Fact]
        public async Task Turno_LaDeDelanteRespondeConSuOrdenAplazada_LaDeDetrasSigueEsperando()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(0, "ssh_exec", ExecLs)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_exec", ExecLs)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            HerramientaDeCola primera = new();
            HerramientaDeCola segunda = new();
            HerramientaDeCola tercera = new();
            Task<CallToolResult> z = llegadas.Filtro(primera.Siguiente(isPideTurno: true))(Contexto(new RequestId(0), "ssh_exec", ExecLs), default).AsTask();
            ILlegadaLlamada llegadaPrimera = await primera.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task<CallToolResult> a = llegadas.Filtro(segunda.Siguiente(isPideTurno: true))(Contexto(new RequestId(1), "ssh_exec", ExecLs), default).AsTask();
            ILlegadaLlamada llegadaSegunda = await segunda.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task turnoSegunda = (await segunda.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;
            segunda.Soltar.SetResult();
            _ = await a.WaitAsync(TimeSpan.FromSeconds(5));

            // Act: la segunda ya respondió, con su orden esperando a la primera.
            Task<CallToolResult> b = llegadas.Filtro(tercera.Siguiente(isPideTurno: true))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            Task turnoTercera = (await tercera.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;
            llegadaPrimera.PasoEnLaCola(isUltimoPaso: true, isAplazada: false);
            await turnoSegunda.WaitAsync(TimeSpan.FromSeconds(5));
            bool isTerceraAntesDeEntrarLaSegunda = turnoTercera.IsCompleted;
            llegadaSegunda.PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            await turnoTercera.WaitAsync(TimeSpan.FromSeconds(5));
            (await tercera.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            primera.Soltar.SetResult();
            tercera.Soltar.SetResult();
            _ = await Task.WhenAll(z, b).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isTerceraAntesDeEntrarLaSegunda.Should().BeFalse("la orden de la segunda aún no había entrado en la cola");
            _ = turnoTercera.IsCompletedSuccessfully.Should().BeTrue();
        }

        // El tope corre solo mientras la de delante no espera a nada (ninguna petición suya sin terminar): con una en curso, no
        // se agota; sin ninguna, se agota y el aviso lo dice.
        [Fact]
        public async Task Turno_ElTopeNoCorreMientrasLaDeDelanteEsperaYSeAgotaSiNo()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_replace_file_content", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/a\"}")));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            HerramientaDeCola delante = new();
            HerramientaDeCola detras = new();
            Task<CallToolResult> a = llegadas.Filtro(delante.Siguiente(isPideTurno: false))(Contexto(new RequestId(1), "ssh_replace_file_content", "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/a\"}"), default).AsTask();
            ILlegadaLlamada llegadaDelante = await delante.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            _ = DestinoSsh.TryParse("ana@servidor", "x", out DestinoSsh destinoLectura);
            Peticion lectura = new(destinoLectura, "lectura", TimeSpan.FromSeconds(30), 1024, TimeProvider.System);
            llegadaDelante.AnotarPeticion(lectura);
            int temporizadoresAntes = reloj.Creados;
            Task<CallToolResult> b = llegadas.Filtro(detras.Siguiente(isPideTurno: true))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            Task turno = (await detras.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;

            // Act: con la lectura en curso, el tope no tiene temporizador (la primera vuelta de la espera corre al pedir el turno);
            // al terminarla, sí, y al dispararlo se agota.
            int temporizadoresConLaLectura = reloj.Creados;
            reloj.Disparar();
            bool isAgotadoConLaLectura = turno.IsCompleted;
            _ = lectura.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
            await EsperarHastaAsync(() => reloj.Creados > temporizadoresConLaLectura);
            reloj.Disparar();
            Exception? agotado = await Record.ExceptionAsync(() => turno.WaitAsync(TimeSpan.FromSeconds(5)));
            (await detras.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            delante.Soltar.SetResult();
            detras.Soltar.SetResult();
            _ = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = temporizadoresConLaLectura.Should().Be(temporizadoresAntes, "con la de delante esperando a la cola, el tope no tiene temporizador");
            _ = isAgotadoConLaLectura.Should().BeFalse("la de delante esperaba a la cola: el tope no corría");
            _ = agotado.Should().BeOfType<TimeoutException>();
            _ = agotado!.Message.Should().StartWith("Cancelada antes de empezar: una llamada a ana@servidor lanzada antes que esta (ssh_replace_file_content) lleva 120 s en marcha sin dejar su orden en la cola del shell")
                .And.Contain("No se ha enviado nada al servidor");
        }

        // No esperan: otro destino, una llamada sin turno (una lectura) o lo que va detrás de una subida (nadie la espera). La
        // colocación de una subida sí espera su turno.
        [Theory]
        [InlineData("ssh_exec", "otro@servidor", "ssh_exec", false)]
        [InlineData("ssh_exec", "ana@servidor", "ssh_read_file", false)]
        [InlineData("ssh_upload_file", "ana@servidor", "ssh_exec", false)]
        [InlineData("ssh_exec", "ana@servidor", "ssh_upload_file", true)]
        [InlineData("ssh_set_cwd", "ana@servidor", "ssh_write_file", true)]
        public async Task Turno_QuienEsperaYQuienNo(string delante, string destinoDetras, string detras, bool isEspera)
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            string argumentosDelante = $"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv/a\"}}";
            string argumentosDetras = $"{{\"destino\":\"{destinoDetras}\",\"ruta\":\"/srv/b\"}}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, delante, argumentosDelante)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, detras, argumentosDetras)));
            HerramientaDeCola primera = new();
            HerramientaDeCola segunda = new();
            Task<CallToolResult> a = llegadas.Filtro(primera.Siguiente(isPideTurno: false))(Contexto(new RequestId(1), delante, argumentosDelante), default).AsTask();
            _ = await primera.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Act
            Task<CallToolResult> b = llegadas.Filtro(segunda.Siguiente(isPideTurno: true))(Contexto(new RequestId(2), detras, argumentosDetras), default).AsTask();
            Task? turno = await segunda.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (turno is not null)
                (await segunda.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            primera.Soltar.SetResult();
            segunda.Soltar.SetResult();
            _ = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = (turno is not null).Should().Be(isEspera);
        }

        // Detrás de una llegada desconocida (podía ser una de las ordenadas, de cualquier destino), espera a que termine. Detrás
        // va una escritura con ruta absoluta: no depende del directorio, así que no espera en el filtro y pide su turno.
        [Fact]
        public async Task Turno_DetrasDeUnaDesconocida_EsperaAQueTermine()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            const string Escritura = "{\"destino\":\"otro@servidor\",\"ruta\":\"/srv/b\",\"contenido\":\"x\"}";
            llegadas.Anotar(new LectorLlamada.Llamada(true, "s:x", null, null, IsDesconocida: true));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_write_file", Escritura)));
            HerramientaDeCola detras = new();
            Task<CallToolResult> b = llegadas.Filtro(detras.Siguiente(isPideTurno: true))(Contexto(new RequestId(2), "ssh_write_file", Escritura), default).AsTask();
            Task turno = (await detras.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;
            bool isConLaDesconocida = turno.IsCompleted;

            // Act
            llegadas.Responder(new RequestId("x"));
            await turno.WaitAsync(TimeSpan.FromSeconds(5));
            (await detras.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            detras.Soltar.SetResult();
            _ = await b.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = isConLaDesconocida.Should().BeFalse();
            _ = turno.IsCompletedSuccessfully.Should().BeTrue();
        }

        // Varias de delante dejan su último paso a la vez que la de detrás toma la foto de las que siguen sin dejarlo (cuenta y
        // rellena): ninguna termina entre las dos pasadas, así que la foto no tiene huecos y la espera no falla. Antes, una
        // NullReferenceException a veces (visto con el binario: «Error interno» en la orden de detrás).
        [Fact]
        public async Task Turno_ConLasDeDelanteTerminandoALaVez_LaFotoNoTieneHuecos()
        {
            const int Delante = 8;
            List<string> errores = [];
            for (int ronda = 0; ronda < 300; ronda++)
            {
                // Arrange
                LlegadasPeticiones llegadas = new(TimeProvider.System);
                for (int i = 0; i <= Delante; i++)
                    llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(i, "ssh_exec", ExecLs)));
                HerramientaDeCola[] delante = [.. Enumerable.Range(0, Delante).Select(_ => new HerramientaDeCola())];
                Task<CallToolResult>[] llamadas = [.. delante.Select((h, i) => llegadas.Filtro(h.Siguiente(isPideTurno: false))(Contexto(new RequestId(i), "ssh_exec", ExecLs), default).AsTask())];
                ILlegadaLlamada[] llegadasDelante = await Task.WhenAll(delante.Select(h => h.Llegada.Task)).WaitAsync(TimeSpan.FromSeconds(5));
                HerramientaDeCola detras = new();

                // Act: las de delante dejan su paso en el pool mientras la de detrás pide su turno.
                Task dejar = Task.Run(() => Parallel.ForEach(llegadasDelante, l => l.PasoEnLaCola(isUltimoPaso: true, isAplazada: false)));
                Task<CallToolResult> b = llegadas.Filtro(detras.Siguiente(isPideTurno: true))(Contexto(new RequestId(Delante), "ssh_exec", ExecLs), default).AsTask();
                Task? turno = await detras.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await dejar.WaitAsync(TimeSpan.FromSeconds(5));
                Exception? error = turno is null ? null : await Record.ExceptionAsync(() => turno.WaitAsync(TimeSpan.FromSeconds(5)));
                if (error is not null)
                    errores.Add($"ronda {ronda}: {error.GetType().Name}: {error.Message}");
                (await detras.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: turno is not null);
                foreach (HerramientaDeCola h in delante)
                    h.Soltar.SetResult();
                detras.Soltar.SetResult();
                _ = await Task.WhenAll([.. llamadas, b]).WaitAsync(TimeSpan.FromSeconds(5));
            }

            // Assert
            _ = errores.Should().BeEmpty();
        }

        // Hasta que se cumple 'condicion', sin pausas fijas, como mucho 5 s.
        private static async Task EsperarHastaAsync(Func<bool> condicion)
        {
            long limite = Environment.TickCount64 + 5000;
            while (!condicion() && Environment.TickCount64 < limite)
                await Task.Yield();
        }
    }
}
