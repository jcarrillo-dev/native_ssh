using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // El final de una transferencia cortada, desde fuera de ella:
    // - ssh_disconnect responde cuando las transferencias que corta ya publicaron su final (y soltaron lo suyo), o dice cuáles
    //   no lo hicieron en su tope; repetir en seguida la cortada no choca con ella.
    // - Si su catch falla antes de publicar el final, el final es un error interno que lo dice, con lo suyo ya suelto: la
    //   petición no se queda en curso para siempre.
    // - La reserva de una subida cortada sigue siendo suya mientras resuelve su temporal remoto (lo que protege).
    public abstract partial class TransferenciaIntegracionTests
    {
        // Un gestor propio, con las opciones de la prueba (las costuras de la desconexión van en ellas) y, si se da, su registro.
        private GestorSesiones GestorCon(OpcionesNativeSsh opciones, LoggerPrueba? registro = null) =>
            new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, registro is null ? NullLoggerFactory.Instance : new LogsEnUnoCorte(registro));

        // Todos los registros del gestor van al mismo LoggerPrueba.
        private sealed class LogsEnUnoCorte(LoggerPrueba registro) : ILoggerFactory
        {
            public ILogger CreateLogger(string categoryName) => registro;

            public void AddProvider(ILoggerProvider provider)
            {
            }

            public void Dispose()
            {
            }
        }

        // La transferencia de la prueba, lanzada sin esperar (con una pausa de 30 s antes de cada trozo, así que se corta antes de
        // mover ninguno), y su fase de transferencia ya empezada.
        private async Task<ResultadoComando> LanzarEnMarchaAsync(HerramientasSsh h, string tipo, string nombre)
        {
            ResultadoComando lanzada = tipo == "bajada"
                ? await h.BajarArchivoAsync(Destino, Remoto(nombre), nombre, overwrite: true, esperarSegundos: 0).ComoComando()
                : await h.SubirArchivoAsync(Destino, nombre, Remoto(nombre), overwrite: true, esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias?.SingleOrDefault(t => t.Id == lanzada.Id) is { Fase: "bajando" or "subiendo" }, EsperasPrueba.LimiteShell);
            return lanzada;
        }

        private byte[] Preparar(string tipo, string nombre)
        {
            if (tipo != "bajada")
                return EnEnvio(nombre, Aleatorio(4 * Trozo));

            byte[] datos = Aleatorio(4 * Trozo);
            File.WriteAllBytes(Remoto(nombre), datos);
            return datos;
        }

        private Task<ResultadoComando> RepetirAsync(HerramientasSsh h, string tipo, string nombre) => tipo == "bajada"
            ? h.BajarArchivoAsync(Destino, Remoto(nombre), nombre, overwrite: true, esperarSegundos: 120).ComoComando()
            : h.SubirArchivoAsync(Destino, nombre, Remoto(nombre), overwrite: true, esperarSegundos: 120).ComoComando();

        // ssh_disconnect con la transferencia retenida en su catch, antes de soltar y de publicar su final. Si la desconexión
        // responde sin esperarla, se repite en ese momento (choca: su reserva sigue tomada); si la espera, se suelta la cortada
        // en cuanto empieza a esperar (la costura de la desconexión) y se repite cuando responde.
        [Theory]
        [InlineData("bajada")]
        [InlineData("subida")]
        public async Task Desconectar_ConUnaTransferenciaEnMarcha_RespondeConSuFinalYaPublicado_YRepetirlaNoChoca(string tipo)
        {
            // Arrange
            byte[] datos = Preparar(tipo, "dc.bin");
            TaskCompletionSource esperando = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource enCorte = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            OpcionesNativeSsh opciones = Opciones with
            {
                AntesDeEsperarTransferenciasCortadasPrueba = () =>
                {
                    _ = esperando.TrySetResult();
                    return Task.CompletedTask;
                }
            };
            await using GestorSesiones gestor = GestorCon(opciones);
            HerramientasSsh h = new(gestor, opciones)
            {
                PausaEntreTrozos = TimeSpan.FromSeconds(30),
                AntesDeFinalizarCortePrueba = async peticion =>
                {
                    _ = enCorte.TrySetResult();
                    await soltar.Task.WaitAsync(LimiteRetenida).ConfigureAwait(false);
                }
            };
            try
            {
                ResultadoComando lanzada = await LanzarEnMarchaAsync(h, tipo, "dc.bin");

                // Act
                Task<ResultadoAccion> desconexion = h.DesconectarAsync(Destino);
                await enCorte.Task.WaitAsync(LimiteRetenida);
                Task primero = await Task.WhenAny(desconexion, esperando.Task);
                if (primero == esperando.Task)
                    _ = soltar.TrySetResult();
                ResultadoAccion respuesta = await desconexion;
                bool isFinalPublicado = gestor.BuscarPeticion(lanzada.Id).IsFinalizada;
                (ResultadoComando? repetida, string? error) = await IntentarAsync(RepetirAsync(new HerramientasSsh(gestor, opciones), tipo, "dc.bin"));

                // Assert
                using (new AssertionScope())
                {
                    _ = respuesta.IsHecho.Should().BeTrue(respuesta.Mensaje);
                    _ = isFinalPublicado.Should().BeTrue("ssh_disconnect responde cuando la transferencia que cortó ya publicó su final");
                    _ = error.Should().BeNull("repetir la cortada en cuanto responde ssh_disconnect no choca con ella");
                }

                _ = repetida!.Estado.Should().Be(EstadoPeticionEnum.Completado, repetida.Salida);
                _ = File.ReadAllBytes(tipo == "bajada" ? Path.Combine(Recepcion, "dc.bin") : Remoto("dc.bin")).Should().Equal(datos);
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        // Si la cortada no publica su final en el tope de la espera, ssh_disconnect responde igual y lo dice, con su id.
        [Fact]
        public async Task Desconectar_SiLaCortadaNoTerminaEnElTope_LaRespuestaLaNombra()
        {
            // Arrange: con una espera tras Ctrl+C mínima, el tope es casi solo su margen.
            _ = Preparar("bajada", "tope.bin");
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            OpcionesNativeSsh opciones = Opciones with { EsperaTrasCtrlC = TimeSpan.FromMilliseconds(100) };
            await using GestorSesiones gestor = GestorCon(opciones);
            HerramientasSsh h = new(gestor, opciones)
            {
                PausaEntreTrozos = TimeSpan.FromSeconds(30),
                AntesDeFinalizarCortePrueba = async _ => await soltar.Task.WaitAsync(LimiteRetenida).ConfigureAwait(false)
            };
            try
            {
                ResultadoComando lanzada = await LanzarEnMarchaAsync(h, "bajada", "tope.bin");

                // Act: la cortada sigue retenida hasta después de la respuesta.
                ResultadoAccion respuesta = await h.DesconectarAsync(Destino);
                bool isFinalAlResponder = gestor.BuscarPeticion(lanzada.Id).IsFinalizada;
                _ = soltar.TrySetResult();
                await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(lanzada.Id).IsFinalizada, EsperasPrueba.LimiteShell);

                // Assert
                _ = isFinalAlResponder.Should().BeFalse("la prueba la retiene más allá del tope");
                // El tope es la espera tras Ctrl+C (100 ms) más el margen de 2 s: la respuesta lo da redondeado, «2 s».
                _ = gestor.EsperaTransferenciasCortadas.Should().Be(TimeSpan.FromMilliseconds(100) + TimeSpan.FromSeconds(2));
                _ = respuesta.Mensaje.Should().Contain($"La transferencia {lanzada.Id} que cortó el cierre no publicó su final en 2 s:", respuesta.Mensaje)
                    .And.Contain("espera a su final con ssh_output");
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        // ssh_disconnect espera solo a las transferencias de las sesiones que cierra: con una bajada en marcha en otra sesión (retenida
        // justo antes de colocar), cerrar una sesión distinta (creada sin conectar) ni la espera ni la nombra, y la bajada sigue.
        [Fact]
        public async Task Desconectar_OtraSesion_NoEsperaNiNombraLaTransferenciaDeLaQueSigue()
        {
            // Arrange
            _ = Preparar("bajada", "os.bin");
            int esperas = 0;
            TaskCompletionSource colocando = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            OpcionesNativeSsh opciones = Opciones with
            {
                AntesDeEsperarTransferenciasCortadasPrueba = () =>
                {
                    _ = Interlocked.Increment(ref esperas);
                    return Task.CompletedTask;
                }
            };
            await using GestorSesiones gestor = GestorCon(opciones);
            HerramientasSsh h = new(gestor, opciones)
            {
                AntesDeColocarBajadaPrueba = async () =>
                {
                    _ = colocando.TrySetResult();
                    await soltar.Task.WaitAsync(LimiteRetenida).ConfigureAwait(false);
                }
            };
            string otra = $"{Environment.UserName}@127.0.0.1:1";
            try
            {
                ResultadoComando lanzada = await h.BajarArchivoAsync(Destino, Remoto("os.bin"), "os.bin", overwrite: true, esperarSegundos: 0).ComoComando();
                await colocando.Task.WaitAsync(LimiteRetenida);
                _ = gestor.Atar(otra);

                // Act
                ResultadoAccion respuesta = await h.DesconectarAsync(otra);

                // Assert
                using (new AssertionScope())
                {
                    _ = respuesta.IsHecho.Should().BeTrue(respuesta.Mensaje);
                    _ = Volatile.Read(ref esperas).Should().Be(0, "la sesión que cierra no tiene transferencias: no espera a la de otra");
                    _ = respuesta.Mensaje.Should().NotContain(lanzada.Id);
                    _ = gestor.BuscarPeticion(lanzada.Id).IsFinalizada.Should().BeFalse("la bajada de la otra sesión sigue");
                }
            }
            finally
            {
                _ = soltar.TrySetResult();
            }
        }

        // Una excepción dentro del catch, antes de soltar y de publicar el final: el final es un error interno que dice la
        // excepción y lo que se sabe de lo transferido, publicado con la reserva y el archivo local ya sueltos.
        [Theory]
        [InlineData("bajada")]
        [InlineData("subida")]
        public async Task SiElCatchLanzaAntesDePublicar_ElFinalEsUnErrorInternoConLoSuyoYaSuelto(string tipo)
        {
            // Arrange
            _ = Preparar(tipo, "ei.bin");
            using LoggerPrueba registro = new();
            await using GestorSesiones gestor = GestorCon(Opciones, registro);
            HerramientasSsh h = new(gestor, Opciones)
            {
                PausaEntreTrozos = TimeSpan.FromSeconds(30),
                AntesDeFinalizarCortePrueba = _ => throw new InvalidOperationException("Fallo simulado en el catch.")
            };
            ResultadoComando lanzada = await LanzarEnMarchaAsync(h, tipo, "ei.bin");

            // Act: cancelada pidiéndoselo a la petición (ssh_cancel esperaría a su final).
            _ = gestor.BuscarPeticion(lanzada.Id).SolicitarCancelacion();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(lanzada.Id).IsFinalizada, EsperasPrueba.LimiteShell);
            ResultadoComando final = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 0).ComoComando();
            string[] abiertos = DescriptoresAbiertos(d => d.StartsWith(Path.Combine(Envio, "ei.bin"), StringComparison.Ordinal) || d.StartsWith(ParcialesRecepcion, StringComparison.Ordinal));

            // Assert
            using (new AssertionScope())
            {
                _ = final.Estado.Should().Be(EstadoPeticionEnum.Error, final.Salida);
                _ = final.Salida.Should().Contain($"Error interno de native_ssh al terminar la {tipo}").And.Contain("InvalidOperationException: Fallo simulado en el catch.");
                _ = HerramientasSsh.HasReserva(lanzada.Id).Should().BeFalse("con el final publicado, la reserva está suelta");
                _ = abiertos.Should().BeEmpty("con el final publicado, nada de la transferencia sigue abierto");
                _ = registro.Entradas.Where(e => e.Evento == 122).Should().ContainSingle("el fallo interno va al log")
                    .Which.Should().Match<EntradaLog>(e => e.Nivel == LogLevel.Error && e.Mensaje.Contains(lanzada.Id, StringComparison.Ordinal));
            }
        }

        // Lo mismo en el volcado de una escritura grande (ssh_write_file con un contenido que llega por la bandeja), cuya petición
        // también es del registro: si su catch falla antes de publicar el final, su final es un error interno (ssh_status y
        // ssh_output no la dan en curso para siempre) y la llamada falla con esa excepción.
        [Fact]
        public async Task EscrituraVolcada_SiElCatchLanzaAntesDePublicar_ElFinalEsUnErrorInterno()
        {
            // Arrange: varios trozos con una pausa larga delante de cada uno.
            await File.WriteAllTextAsync(Remoto("vi.txt"), "original\n");
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, new string('v', (3 * Trozo) + 10));
            using LoggerPrueba registro = new();
            await using GestorSesiones gestor = GestorCon(Opciones, registro);
            HerramientasSsh h = new(gestor, Opciones)
            {
                PausaEntreTrozos = TimeSpan.FromSeconds(30),
                AntesDeFinalizarCortePrueba = _ => throw new InvalidOperationException("Fallo simulado en el catch del volcado.")
            };
            Task<ResultadoEscritura> escritura = h.EscribirArchivoAsync(Destino, Remoto("vi.txt"), marca, overwrite: true, contexto: contexto);
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias?.Any(t => t.Fase == "subiendo") == true, EsperasPrueba.LimiteShell);
            string id = h.Estado().Transferencias!.Single(t => t.Fase == "subiendo").Id;

            // Act: cancelada pidiéndoselo a la petición.
            _ = gestor.BuscarPeticion(id).SolicitarCancelacion();
            InvalidOperationException lanzada = (await FluentActions.Awaiting(() => escritura.WaitAsync(LimiteRetenida)).Should().ThrowAsync<InvalidOperationException>()).Which;
            contenidos.Soltar(volcado);
            Peticion peticion = gestor.BuscarPeticion(id);

            // Assert
            using (new AssertionScope())
            {
                _ = lanzada.Message.Should().Be("Fallo simulado en el catch del volcado.");
                _ = peticion.IsFinalizada.Should().BeTrue("la llamada no deja su petición en curso para siempre");
                _ = peticion.Transferencia!.Resultado.Should().Contain("Error interno de native_ssh al terminar la escritura").And.Contain("InvalidOperationException: Fallo simulado en el catch del volcado.");
                _ = File.ReadAllText(Remoto("vi.txt")).Should().Be("original\n");
                _ = registro.Entradas.Where(e => e.Evento == 122).Should().ContainSingle("el fallo interno va al log")
                    .Which.Should().Match<EntradaLog>(e => e.Nivel == LogLevel.Error && e.Mensaje.Contains(id, StringComparison.Ordinal));
            }
        }

        // Cancelada y sin publicar aún su final, el aviso dice que se pidió, como en una subida: también en una bajada y en la escritura de un contenido
        // grande.
        [Theory]
        [InlineData("bajada")]
        [InlineData("escritura")]
        public async Task Cancelada_HastaQuePublicaSuFinal_ElAvisoDiceQueSePidio(string tipo)
        {
            // Arrange
            _ = Preparar("bajada", "cp.bin");
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, new string('v', (3 * Trozo) + 10));
            TaskCompletionSource enCorte = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh h = new(_gestor, Opciones)
            {
                PausaEntreTrozos = TimeSpan.FromSeconds(30),
                AntesDeFinalizarCortePrueba = async peticion =>
                {
                    _ = enCorte.TrySetResult();
                    await soltar.Task.WaitAsync(LimiteRetenida).ConfigureAwait(false);
                }
            };
            Task<ResultadoEscritura>? escritura = null;
            string id;
            if (tipo == "bajada")
                id = (await LanzarEnMarchaAsync(h, tipo, "cp.bin")).Id;
            else
            {
                escritura = h.EscribirArchivoAsync(Destino, Remoto("cp.txt"), marca, contexto: contexto);
                await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias?.Any(t => t.Fase == "subiendo") == true, EsperasPrueba.LimiteShell);
                id = h.Estado().Transferencias!.Single(t => t.Fase == "subiendo").Id;
            }

            // Act
            ResultadoComando sinCancelar = await h.LeerSalidaAsync(id, esperarSegundos: 0).ComoComando();
            Task<ResultadoComando> cancelacion = h.CancelarAsync(id).ComoComando();
            await enCorte.Task.WaitAsync(LimiteRetenida);
            ResultadoComando cancelandose = await h.LeerSalidaAsync(id, esperarSegundos: 0).ComoComando();
            soltar.SetResult();
            ResultadoComando fin = await cancelacion;
            if (escritura is not null)
                _ = await FluentActions.Awaiting(() => escritura.WaitAsync(LimiteRetenida)).Should().ThrowAsync<NativeSshException>();
            contenidos.Soltar(volcado);

            // Assert
            _ = (sinCancelar.Estado, cancelandose.Estado, fin.Estado).Should().Be((EstadoPeticionEnum.Ejecutando, EstadoPeticionEnum.Ejecutando, EstadoPeticionEnum.Cancelado));
            _ = sinCancelar.Aviso.Should().NotContain("Cancelación");
            _ = cancelandose.Aviso.Should().EndWith(". Cancelación pedida: termina cuando el servidor responda o la conexión caiga. Su final, con ssh_output.");
            _ = fin.Aviso.Should().BeNull();
        }

        // La reserva de una subida cancelada sigue siendo suya mientras resuelve su temporal remoto (lo que protege: soltarla antes
        // dejaría que la repetida reanudara sobre un temporal que esta aún iba a borrar), y queda suelta con su final.
        [Fact]
        public async Task Subir_Cancelada_MientrasResuelveSuTemporalRemotoLaReservaSigueSiendoSuya()
        {
            // Arrange
            _ = EnEnvio("rr.bin", Aleatorio(4 * Trozo));
            TaskCompletionSource<string> idSubida = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> alResolver = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh.AlResolverParcialRemotoPrueba.Value = async parcial => _ = alResolver.TrySetResult(HerramientasSsh.HasReserva(await idSubida.Task.WaitAsync(LimiteRetenida).ConfigureAwait(false)));
            HerramientasSsh h = Herramientas(pausa: TimeSpan.FromSeconds(30));
            ResultadoComando lanzada;
            ResultadoComando cancelada;
            bool isReservadaAlResolver;
            try
            {
                // Act
                lanzada = await LanzarEnMarchaAsync(h, "subida", "rr.bin");
                _ = idSubida.TrySetResult(lanzada.Id);
                cancelada = await h.CancelarAsync(lanzada.Id).ComoComando();
                isReservadaAlResolver = await alResolver.Task.WaitAsync(LimiteRetenida);
            }
            finally
            {
                HerramientasSsh.AlResolverParcialRemotoPrueba.Value = null;
            }

            // Assert
            _ = cancelada.Estado.Should().Be(EstadoPeticionEnum.Cancelado, cancelada.Salida);
            _ = isReservadaAlResolver.Should().BeTrue("mientras resuelve su temporal remoto, la reserva sigue siendo de la subida cancelada");
            _ = HerramientasSsh.HasReserva(lanzada.Id).Should().BeFalse("con su final ya publicado, la reserva está suelta");
        }
    }
}
