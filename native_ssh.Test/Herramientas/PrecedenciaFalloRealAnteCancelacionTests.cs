using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Seguridad;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;
using Renci.SshNet.Common;

namespace NativeSsh.Test.Herramientas
{
    // M-E: un plazo o una cancelación no ocultan un fallo real ya ocurrido (Posible suplantación, plazo de conexión de 15 s,
    // rechazo de solo lectura) en ninguna herramienta ni camino:
    // - EscribirVolcadoAsync (multiparte sftp/exec, subida directa <= 8 MiB y detenida por solo lectura) con ssh_cancel o plazo.
    // - EjecutarHerramientaAsync (ssh_set_cwd en solo lectura -> TrasRechazoDeLaSesionAsync, IsRechazoSinComprobar, y Posible
    //   suplantación / plazo de conexión en ssh_set_cwd, ssh_replace_file_content y ssh_write_file).
    // - SesionShell.ConectarAsync: si vence TimeoutConexion antes de cancelarse el token externo, gana TimeoutConexion.
    // - Arquitectura sobre IL: todo catch (OperationCanceledException|TimeoutException) en HerramientasSsh y SesionShell está
    //   inventariado y auditado.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class PrecedenciaFalloRealAnteCancelacionTests : IAsyncLifetime
    {
        private const int Trozo = 64 * 1024;
        private const string Destino = "ana@127.0.0.1";
        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);
        private static readonly string Suplantacion = FabricaConexionSsh.DescribirRechazo(DestinoSsh.Resuelto("ana", "127.0.0.1", DestinoSsh.PuertoPorDefecto, identidades: null, alias: null), ResultadoHostEnum.ClaveDistinta, "ssh-ed25519", "AAAAhuellaPrecedencia", ["/prueba/known_hosts"]);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_precedencia_{Guid.NewGuid():N}")).FullName;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        // EscribirVolcadoAsync (multiparte sftp/exec y subida directa <= 1 trozo): si un fallo real (Posible suplantación,
        // plazo de conexión o rechazo de solo lectura) ya ocurrió y coincide con ssh_cancel o con el plazo de la escritura,
        // tanto la excepción lanzada como el resultado en ssh_status conservan el fallo real junto con el estado interrumpido.
        [Theory]
        [InlineData("multiparte_sftp", "clave", "cancel")]
        [InlineData("multiparte_sftp", "clave", "plazo")]
        [InlineData("multiparte_exec", "clave", "cancel")]
        [InlineData("multiparte_exec", "plazo_conexion", "plazo")]
        [InlineData("directo", "clave", "cancel")]
        [InlineData("directo", "clave", "plazo")]
        [InlineData("multiparte_sftp", "solo_lectura", "cancel")]
        public async Task EscribirVolcado_FalloRealCoincideConCancelacionOPlazo_ConservaFalloRealEnErrorYEstado(string modo, string causa, string interrupcion)
        {
            // Arrange
            bool isDirecto = modo == "directo";
            bool isSftp = modo != "multiparte_exec";
            string dir = Directory.CreateDirectory(Path.Combine(_directorio, $"{modo}_{causa}_{interrupcion}")).FullName;
            byte[] datos = new byte[isDirecto ? Trozo / 2 : 2 * Trozo];
            Array.Fill(datos, (byte)'A');
            bool isCarreraPlazoConexion = causa == "plazo_conexion" && interrupcion == "plazo";
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(dir, "bandeja"),
                PrefijoParciales = Path.Combine(dir, "parciales", "ns"),
                TamanoTrozoTransferencia = Trozo,
                CanalesTransferencia = isCarreraPlazoConexion ? 2 : 1,
                TimeoutConexion = isCarreraPlazoConexion ? TimeSpan.FromMilliseconds(20) : TimeSpan.FromSeconds(15)
            };
            _ = Directory.CreateDirectory(Path.GetDirectoryName(opciones.PrefijoParciales)!);

            string esperado = causa switch
            {
                "clave" => "Posible suplantación: no se ha conectado. Díselo al usuario",
                "plazo_conexion" => "Tiempo agotado conectando a ana@127.0.0.1:22",
                _ => "se detuvo a medias sin colocar nada"
            };

            HerramientasSsh? herramientas = null;
            GestorSesiones? gestor = null;
            RegistroPeticiones registro = new(opciones, TimeProvider.System);
            int soloLecturaActiva = 0;
            TaskCompletionSource plazoHerramientaVencido = new(TaskCreationOptions.RunContinuationsAsynchronously);
            // El plazo de la escritura va con un reloj manual: solo vence cuando la prueba lo avanza, después de que pase lo que
            // tiene que coincidir con él (la reconexión pedida), y no antes por lo que tarde la preparación con carga.
            RelojManual reloj = new();
            TaskCompletionSource flujoEsperando = new(TaskCreationOptions.RunContinuationsAsynchronously);

            void InterrumpirTransferencia()
            {
                if (interrupcion == "cancel")
                {
                    Peticion transferencia = registro.ListarRecientes().Single(static p => p.Transferencia is not null);
                    _ = transferencia.SolicitarCancelacion();
                }
            }

            FabricaVolcado fabrica = new(
                datos,
                isConSftp: isSftp,
                isCaeTrasPreparar: !isDirecto && causa != "solo_lectura",
                conectar: async (n, tokenConexion) =>
                {
                    if (isCarreraPlazoConexion)
                    {
                        // Trabajador 2: vence TimeoutConexion (20 ms, ganador = 1 en SesionShell.ConectarAsync); con el
                        // trabajador 1 ya esperando en su canal exec, vence el plazo de EscribirVolcadoAsync (el reloj manual) y,
                        // cuando el canal del trabajador 1 lo ve, lanza.
                        TaskCompletionSource disparado = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        using CancellationTokenRegistration reg = tokenConexion.Register(static s => _ = ((TaskCompletionSource)s!).TrySetResult(), disparado);
                        await disparado.Task.WaitAsync(EsperasPrueba.LimiteShell, CancellationToken.None).ConfigureAwait(false);
                        await flujoEsperando.Task.WaitAsync(EsperasPrueba.LimiteShell, CancellationToken.None).ConfigureAwait(false);
                        reloj.Avanzar(TimeSpan.FromHours(1));
                        await plazoHerramientaVencido.Task.WaitAsync(EsperasPrueba.LimiteShell, CancellationToken.None).ConfigureAwait(false);
                        throw new OperationCanceledException(tokenConexion);
                    }

                    if (interrupcion == "plazo")
                    {
                        // La reconexión ya está pedida: ahora, y no antes, vence el plazo de la escritura.
                        TaskCompletionSource plazoVencido = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        using CancellationTokenRegistration reg = tokenConexion.Register(static s => _ = ((TaskCompletionSource)s!).TrySetResult(), plazoVencido);
                        reloj.Avanzar(TimeSpan.FromHours(1));
                        await plazoVencido.Task.WaitAsync(EsperasPrueba.LimiteShell, CancellationToken.None).ConfigureAwait(false);
                    }
                    else
                        InterrumpirTransferencia();

                    if (isDirecto && n == 1)
                        throw new NativeSshException(Suplantacion, new SshConnectionException("Key exchange negotiation failed."));

                    if (n == 2)
                    {
                        if (causa == "clave")
                            throw new NativeSshException(Suplantacion, new SshConnectionException("Key exchange negotiation failed."));
                        if (causa == "plazo_conexion")
                            throw new OperationCanceledException();
                        throw new InvalidOperationException("causa inesperada");
                    }

                    throw new InvalidOperationException($"conexión inesperada {n}");
                },
                alAbrirSftp: () =>
                {
                    if (causa == "solo_lectura")
                    {
                        _ = herramientas!.ActivarSoloLectura("127.0.0.1").GetAwaiter().GetResult();
                        Volatile.Write(ref soloLecturaActiva, 1);
                    }
                },
                alLeerDireccion: () =>
                {
                    if (causa == "solo_lectura" && Volatile.Read(ref soloLecturaActiva) != 0)
                        InterrumpirTransferencia();
                },
                alCancelarseFlujo: isCarreraPlazoConexion ? plazoHerramientaVencido : null,
                alEsperarFlujo: flujoEsperando);

            gestor = new GestorSesiones(fabrica, new LimitadorConexiones(opciones, new RelojQueAvanza()), registro, opciones, TimeProvider.System, NullLoggerFactory.Instance);
            herramientas = new HerramientasSsh(gestor, opciones)
            {
                // Con plazo, 1 h en el reloj manual: vence solo cuando la prueba lo avanza (en la reconexión), y ningún plazo de
                // reloj real que tome el mismo valor vence durante la prueba.
                TimeoutForzado = interrupcion == "plazo" ? TimeSpan.FromHours(1) : null,
                RelojPlazosPrueba = reloj
            };

            try
            {
                ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(opciones.RutaBandeja, dir, "ana"), 1024);
                string textoGrande = new('A', datos.Length);
                byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":91,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"{Destino}\",\"ruta\":\"/srv/volcado.txt\",\"contenido\":{JsonSerializer.Serialize(textoGrande)}}}}}}}");
                int longitud = mensaje.Length;
                using ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud)!;
                RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(91), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
                contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(91));

                // Act
                Exception? error = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(Destino, "/srv/volcado.txt", volcado.Marca, overwrite: true, contexto: contexto));
                ResultadoEstado estado = herramientas.Estado(Destino);

                // Assert
                string estadoEsperado = interrupcion == "plazo" ? "TiempoAgotado" : "Cancelado";
                using AssertionScope condiciones = new();
                _ = error.Should().BeOfType<NativeSshException>();
                _ = error!.Message.Should().Contain(esperado, "el fallo real ya ocurrido no puede quedar oculto tras la cancelación o el plazo")
                    .And.Contain($"estado: {estadoEsperado}");
                _ = estado.Transferencias.Should().ContainSingle();
                _ = estado.Transferencias![0].Resultado.Should().Contain(esperado, "ssh_status también debe conservar el fallo real")
                    .And.Contain($"estado: {estadoEsperado}");
            }
            finally
            {
                await gestor.DisposeAsync();
            }
        }

        // EjecutarHerramientaAsync (ssh_set_cwd en solo lectura): cuando la petición de apertura termina con IsRechazadaSoloLectura
        // a la vez que vence el plazo de espera de EjecutarHerramientaAsync, debe devolver la petición rechazada para que
        // ssh_set_cwd entre en TrasRechazoDeLaSesionAsync y complete por canal exec en vez de fallar por plazo.
        [Fact]
        public async Task EjecutarHerramienta_SetCwdEnSoloLecturaConPlazoDeEsperaVencido_EntraEnTrasRechazoYCompletaSinShell()
        {
            // Arrange
            TaskCompletionSource conectarPausado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource conexionPedida = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int conexiones = 0;
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                EsperaTrasCtrlC = TimeSpan.FromMilliseconds(10),
                SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion()
            };

            FabricaFalsa interna = new(static cmd =>
            {
                const string Aguja = "__NS_CWD_%s__ %s\\n' ";
                int posMarca = cmd.IndexOf(Aguja, StringComparison.Ordinal);
                if (posMarca >= 0)
                {
                    int inicioId = posMarca + Aguja.Length;
                    int finId = cmd.IndexOf(' ', inicioId);
                    string idMarca = finId > inicioId ? cmd[inicioId..finId] : cmd[inicioId..];
                    string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("/srv/app"));
                    return new RespuestaFalsa($"__NS_CWD_{idMarca}__ {b64}\n", 0);
                }

                return new RespuestaFalsa(string.Empty, 0);
            })
            {
                HomeShell = "/home/ana",
                HomeLogin = "/home/ana"
            };

            HerramientasSsh? herramientas = null;
            FabricaSincronizada fabrica = new(async (destino, token) =>
            {
                if (Interlocked.Increment(ref conexiones) == 1)
                {
                    _ = conexionPedida.TrySetResult();
                    // Espera a que la petición reciba el plazo de EjecutarHerramientaAsync y luego activa solo lectura sobre
                    // 127.0.0.1 y entrega la conexión para que la sesión la rechace con IsRechazadaSoloLectura.
                    await conectarPausado.Task.ConfigureAwait(false);
                    _ = await herramientas!.ActivarSoloLectura("127.0.0.1", CancellationToken.None).ConfigureAwait(false);
                }

                return await interna.ConectarAsync(destino, token).ConfigureAwait(false);
            });

            RegistroPeticiones registro = new(opciones, TimeProvider.System);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, new RelojQueAvanza()), registro, opciones, TimeProvider.System, NullLoggerFactory.Instance);
            // La espera de EjecutarHerramientaAsync, con un reloj manual: vence cuando la prueba lo avanza, con la conexión ya
            // pedida, y no antes por lo que tarde en pedirse con carga.
            RelojManual reloj = new();
            herramientas = new HerramientasSsh(gestor, opciones)
            {
                // 1 h: el plazo de la petición en la sesión (reloj real) no vence durante la prueba; el de la espera, al avanzar.
                TimeoutForzado = TimeSpan.FromHours(1),
                RelojPlazosPrueba = reloj
            };

            // Act: lanzamos ssh_set_cwd (aún no es solo lectura al entrar; lo es al comprobar la conexión de la sesión).
            Task<ResultadoDirectorioTrabajo> tarea = herramientas.FijarDirectorioAsync("ana@127.0.0.1", "/srv/app");
            await conexionPedida.Task.WaitAsync(EsperasPrueba.LimiteShell);
            // Con la espera ya programada, vence: EjecutarHerramientaAsync llama a SolicitarCancelacion sobre la petición.
            await EsperasPrueba.EsperarHastaAsync(() => reloj.Plazos.Length > 0, EsperasPrueba.LimiteShell);
            reloj.Avanzar(TimeSpan.FromHours(2));
            await EsperasPrueba.EsperarHastaAsync(() => registro.ListarRecientes().Any(static p => p.IsCancelacionSolicitada), EsperasPrueba.LimiteShell);
            conectarPausado.SetResult();

            ResultadoDirectorioTrabajo resultado = await tarea.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = resultado.Directorio.Should().Be("/srv/app", "ssh_set_cwd debe entrar en TrasRechazoDeLaSesionAsync y completar por canal exec");
            _ = resultado.Mensaje.Should().Contain("Directorio de trabajo persistente fijado a: /srv/app");
        }

        // EjecutarHerramientaAsync en ssh_set_cwd, ssh_replace_file_content y ssh_write_file (ruta relativa que abre el shell para
        // $HOME): cuando la conexión falla con Posible suplantación o plazo de conexión a la vez que vence la espera o se cancela
        // la llamada, el fallo real precede y no queda oculto por «La operación no terminó» ni por OperationCanceledException.
        [Theory]
        [InlineData("set_cwd", "clave", "cancel")]
        [InlineData("set_cwd", "clave", "plazo")]
        [InlineData("set_cwd", "plazo_conexion", "cancel")]
        [InlineData("replace", "clave", "cancel")]
        [InlineData("replace", "clave", "plazo")]
        [InlineData("write_relativa", "clave", "cancel")]
        public async Task EjecutarHerramienta_FalloRealEnAperturaCoincideConCancelacionOPlazo_ConservaFalloReal(string herramienta, string causa, string interrupcion)
        {
            // Arrange
            TaskCompletionSource conexionPedida = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource plazoDisparado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltarFallo = new(TaskCreationOptions.RunContinuationsAsynchronously);
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                EsperaTrasCtrlC = TimeSpan.FromMilliseconds(10),
                TimeoutConexion = causa == "plazo_conexion" ? TimeSpan.FromMilliseconds(20) : TimeSpan.FromSeconds(15)
            };
            string esperado = causa == "clave"
                ? "Posible suplantación: no se ha conectado. Díselo al usuario"
                : "Tiempo agotado conectando a ana@127.0.0.1:22";

            FabricaSincronizada fabrica = new(async (destinoConexion, tokenConexion) =>
            {
                _ = destinoConexion;
                _ = conexionPedida.TrySetResult();
                if (causa == "plazo_conexion")
                {
                    TaskCompletionSource disparado = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    using CancellationTokenRegistration reg = tokenConexion.Register(static s => _ = ((TaskCompletionSource)s!).TrySetResult(), disparado);
                    await disparado.Task.WaitAsync(EsperasPrueba.LimiteShell, CancellationToken.None).ConfigureAwait(false);
                    _ = plazoDisparado.TrySetResult();
                    await soltarFallo.Task.ConfigureAwait(false);
                    throw new OperationCanceledException(tokenConexion);
                }

                await soltarFallo.Task.ConfigureAwait(false);
                throw new NativeSshException(Suplantacion, new SshConnectionException("Key exchange negotiation failed."));
            });

            RegistroPeticiones registro = new(opciones, TimeProvider.System);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, new RelojQueAvanza()), registro, opciones, TimeProvider.System, NullLoggerFactory.Instance);
            // La espera de EjecutarHerramientaAsync, con un reloj manual: con «plazo» vence solo cuando la prueba lo avanza, con la
            // conexión ya pedida (antes, una ventana de 2 s de reloj real que con carga podía vencer antes de pedirla).
            RelojManual reloj = new();
            HerramientasSsh herramientas = new(gestor, opciones)
            {
                TimeoutForzado = interrupcion == "plazo" ? TimeSpan.FromHours(1) : null,
                RelojPlazosPrueba = reloj
            };
            using CancellationTokenSource cts = new();

            // Act
            Task accion = herramienta switch
            {
                "set_cwd" => herramientas.FijarDirectorioAsync(Destino, "/srv/app", cts.Token),
                "replace" => herramientas.ReemplazarContenidoArchivoAsync(Destino, "/srv/a.txt", "viejo", "nuevo", cancellationToken: cts.Token),
                _ => herramientas.EscribirArchivoAsync(Destino, "relativo.txt", "hola", overwrite: true, cancellationToken: cts.Token)
            };

            await conexionPedida.Task.WaitAsync(EsperasPrueba.LimiteShell);
            if (causa == "plazo_conexion")
                await plazoDisparado.Task.WaitAsync(EsperasPrueba.LimiteShell);
            if (interrupcion == "cancel")
                cts.Cancel();
            else
            {
                await EsperasPrueba.EsperarHastaAsync(() => reloj.Plazos.Length > 0, EsperasPrueba.LimiteShell);
                reloj.Avanzar(TimeSpan.FromHours(2));
            }

            await EsperasPrueba.EsperarHastaAsync(() => registro.ListarRecientes().Any(static p => p.IsCancelacionSolicitada), EsperasPrueba.LimiteShell);
            soltarFallo.SetResult();

            Exception? error = await Record.ExceptionAsync(() => accion.WaitAsync(EsperasPrueba.LimiteShell));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>("el fallo real ya ocurrido precede a la cancelación o al plazo de la herramienta");
            _ = error!.Message.Should().Contain(esperado)
                .And.NotContain("La operación no terminó")
                .And.NotContain("Se canceló la operación");
        }

        // SesionShell.ConectarAsync: si vence TimeoutConexion antes de que el token externo se cancele, gana TimeoutConexion
        // (NativeSshException con IsFalloAlConectar=true) y no OperationCanceledException, también con el token externo cancelado
        // en el peor momento: dentro de la propia cancelación del plazo, en cuanto llega al token de la conexión y antes de que
        // terminen de correr las demás acciones registradas en el plazo.
        [SupportedOSPlatform("linux")]
        [Fact]
        public async Task ConectarAsync_TimeoutConexionVenceAntesQueTokenExterno_ConservaTiempoAgotadoDeConexion()
        {
            // Arrange
            string dir = Directory.CreateDirectory(Path.Combine(_directorio, "o3_conectar")).FullName;
            string knownHosts = Path.Combine(dir, "known_hosts");
            File.WriteAllText(knownHosts, "[127.0.0.1]:1 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n");
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(knownHosts, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            using CancellationTokenSource externo = new();
            // El plazo de conexión con un reloj manual: vence cuando la prueba lo avanza, dentro de la conexión y con la acción que
            // cancela el token de fuera ya registrada en el token de la conexión (si venciera antes, la prueba no forzaría nada).
            RelojManual reloj = new();
            OpcionesNativeSsh opciones = new()
            {
                RutasIdentidad = [],
                Contrasena = "contrasena-de-prueba",
                TimeoutConexion = TimeSpan.FromSeconds(15),
                RelojPlazoConexionPrueba = reloj
            };
            FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([knownHosts]), NullLogger<FabricaConexionSsh>.Instance)
            {
                ConectarParaPruebas = (cliente, tokenLimite) =>
                {
                    _ = cliente;
                    // El token externo se cancela de forma síncrona en cuanto vence TimeoutConexion y se cancela el token de la
                    // conexión, dentro del mismo disparo del plazo (Avanzar lo corre en este hilo).
                    using CancellationTokenRegistration cancelarExterno = tokenLimite.Register(static s => ((CancellationTokenSource)s!).Cancel(), externo);
                    reloj.Avanzar(TimeSpan.FromSeconds(15));
                    _ = tokenLimite.IsCancellationRequested.Should().BeTrue("el plazo de conexión venció al avanzar el reloj");
                    _ = externo.IsCancellationRequested.Should().BeTrue("el token externo se canceló dentro del disparo del plazo");
                    return Task.FromException(new OperationCanceledException(tokenLimite));
                }
            };
            _ = DestinoSsh.TryParse("prueba@127.0.0.1:1", "x", out DestinoSsh destino);
            await using SesionShell sesion = new(destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);

            // Act
            Exception? error = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(externo.Token));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>("TimeoutConexion venció primero y no puede quedar oculto por una cancelación posterior del token externo");
            _ = error!.Message.Should().StartWith("Tiempo agotado conectando a prueba@127.0.0.1:1 (");
            _ = ((NativeSshException)error).IsFalloAlConectar.Should().BeTrue();
        }

        // Al revés: si el token externo se cancela antes de que venza TimeoutConexion, es una cancelación, no un fallo de la conexión,
        // también si el plazo vence antes de que termine de atenderse (el limitador no la cuenta).
        [SupportedOSPlatform("linux")]
        [Fact]
        public async Task ConectarAsync_ElTokenExternoSeCancelaAntesDeQueVenzaTimeoutConexion_EsUnaCancelacion()
        {
            // Arrange
            string dir = Directory.CreateDirectory(Path.Combine(_directorio, "o3_cancelar")).FullName;
            string knownHosts = Path.Combine(dir, "known_hosts");
            File.WriteAllText(knownHosts, "[127.0.0.1]:1 ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n");
            if (OperatingSystem.IsLinux())
                File.SetUnixFileMode(knownHosts, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            using CancellationTokenSource externo = new();
            RelojManual reloj = new();
            OpcionesNativeSsh opciones = new()
            {
                RutasIdentidad = [],
                Contrasena = "contrasena-de-prueba",
                TimeoutConexion = TimeSpan.FromSeconds(15),
                RelojPlazoConexionPrueba = reloj
            };
            FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([knownHosts]), NullLogger<FabricaConexionSsh>.Instance)
            {
                ConectarParaPruebas = (cliente, tokenLimite) =>
                {
                    _ = cliente;
                    externo.Cancel();
                    reloj.Avanzar(TimeSpan.FromSeconds(15));
                    return Task.FromException(new OperationCanceledException(tokenLimite));
                }
            };
            _ = DestinoSsh.TryParse("prueba@127.0.0.1:1", "x", out DestinoSsh destino);
            await using SesionShell sesion = new(destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);

            // Act
            Exception? error = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(externo.Token));

            // Assert
            _ = error.Should().BeAssignableTo<OperationCanceledException>("quien la pidió canceló primero: el plazo venció después");
        }

        // Prueba de arquitectura sobre el IL de NativeSsh.dll: todo bloque catch (OperationCanceledException|TimeoutException) en
        // HerramientasSsh y SesionShell debe estar inventariado y auditado para que no aparezca otro sitio que oculte un fallo real.
        [Fact]
        public void Arquitectura_CatchDeCancelacionOTimeoutEnHerramientasYSesionShell_TodosInventariados()
        {
            // Arrange: inventario auditado de métodos con catch (OperationCanceledException|TimeoutException).
            string[] esperados =
            [
                "HerramientasSsh.BorrarAnteriorAsync",
                "HerramientasSsh.BorrarParcialPorElShellAsync",
                "HerramientasSsh.EjecutarEscrituraAsync",
                "HerramientasSsh.EjecutarEscrituraEnShellAsync",
                "HerramientasSsh.EjecutarHerramientaAsync",
                "HerramientasSsh.EsperarAsync",
                "HerramientasSsh.EsperarCambiosDirectorioAsync",
                "HerramientasSsh.EsperarFinalizacionAsync",
                "HerramientasSsh.EsperarGuardadoAlFinalizarAsync",
                "HerramientasSsh.EsperarSalidaAsync",
                "HerramientasSsh.EscribirVolcadoAsync",
                "HerramientasSsh.IntentarBorrarSalidaGuardadaAsync",
                "HerramientasSsh.LeerArchivoAsync",
                "HerramientasSsh.ObtenerInfoAsync",
                "HerramientasSsh.SubirPorElShellAsync",
                "HerramientasSsh.TrabajadorExecAsync",
                "HerramientasSsh.TrabajadorSftpAsync",
                "HerramientasSsh.VerificarYBorrarParcialAsync",
                "SesionShell.AbrirShellAsync",
                "SesionShell.AbrirShellConEsperaAsync",
                "SesionShell.BucleComandosAsync",
                "SesionShell.CerrarCanalAlFinalizarAsync",
                "SesionShell.CerrarSftpAsync",
                "SesionShell.ConectarAsync",
                "SesionShell.EjecutarCanalExecAsync",
                "SesionShell.EnviarCtrlCYEsperarFinAsync",
                "SesionShell.EsperarCierreTrasEscrituraFallidaAsync",
                "SesionShell.EsperarFinBucleAsync",
                "SesionShell.EsperarFinDeProcesoAsync",
                "SesionShell.EsperarRespuestaInicialAsync",
                "SesionShell.FinalizarEnCierreAsync",
                "SesionShell.LeerSalidaAsync",
                "SesionShell.MirarQuienLeeAsync",
                "SesionShell.ObtenerConexionAsync",
                "SesionShell.RetenerCupoMientrasSigaAbiertoAsync",
                "SesionShell.TryColgarAsync",
                "SesionShell.TryEsperarAsync",
                "SesionShell.UsarSftpAsync"
            ];

            // Act
            HashSet<string> reales = BuscarCatchCancelacionOTimeout(typeof(HerramientasSsh).Assembly.Location);

            // Assert: ningún método no auditado puede capturar OperationCanceledException o TimeoutException en silencio.
            string[] nuevos = [.. reales.Except(esperados, StringComparer.Ordinal).OrderBy(static n => n, StringComparer.Ordinal)];
            _ = nuevos.Should().BeEmpty("todo nuevo catch de OperationCanceledException o TimeoutException en HerramientasSsh/SesionShell debe auditarse para no ocultar fallos reales (M-E)");
        }

        private static HashSet<string> BuscarCatchCancelacionOTimeout(string rutaEnsamblado)
        {
            HashSet<string> encontrados = new(StringComparer.Ordinal);
            using FileStream flujo = File.OpenRead(rutaEnsamblado);
            using PEReader pe = new(flujo);
            MetadataReader lector = pe.GetMetadataReader();

            foreach (TypeDefinitionHandle tipoHandle in lector.TypeDefinitions)
            {
                TypeDefinition tipo = lector.GetTypeDefinition(tipoHandle);
                string nombreContenedor = NombreContenedorRaiz(lector, tipoHandle);
                if (nombreContenedor is not ("HerramientasSsh" or "SesionShell"))
                    continue;

                string nombreTipo = lector.GetString(tipo.Name);
                foreach (MethodDefinitionHandle metodoHandle in tipo.GetMethods())
                {
                    MethodDefinition metodo = lector.GetMethodDefinition(metodoHandle);
                    if (metodo.RelativeVirtualAddress == 0)
                        continue;

                    MethodBodyBlock cuerpo = pe.GetMethodBody(metodo.RelativeVirtualAddress);
                    foreach (ExceptionRegion region in cuerpo.ExceptionRegions)
                    {
                        if (region.Kind is not (ExceptionRegionKind.Catch or ExceptionRegionKind.Filter))
                            continue;

                        string tipoCatch = NombreTipoHandle(lector, region.CatchType);
                        if (tipoCatch is "OperationCanceledException" or "TimeoutException")
                        {
                            string nombreMetodo = NormalizarMetodo(lector.GetString(metodo.Name), nombreTipo);
                            _ = encontrados.Add($"{nombreContenedor}.{nombreMetodo}");
                        }
                    }
                }
            }

            return encontrados;
        }

        private static string NombreContenedorRaiz(MetadataReader lector, TypeDefinitionHandle handle)
        {
            TypeDefinition actual = lector.GetTypeDefinition(handle);
            while (actual.IsNested)
                actual = lector.GetTypeDefinition(actual.GetDeclaringType());
            return lector.GetString(actual.Name);
        }

        private static string NombreTipoHandle(MetadataReader lector, EntityHandle handle) =>
            handle.IsNil ? string.Empty
            : handle.Kind == HandleKind.TypeReference ? lector.GetString(lector.GetTypeReference((TypeReferenceHandle)handle).Name)
            : handle.Kind == HandleKind.TypeDefinition ? lector.GetString(lector.GetTypeDefinition((TypeDefinitionHandle)handle).Name)
            : string.Empty;

        private static string NormalizarMetodo(string nombreMetodo, string nombreTipo)
        {
            if (nombreMetodo == "MoveNext" && nombreTipo.StartsWith('<'))
            {
                int cierre = nombreTipo.IndexOf('>', StringComparison.Ordinal);
                if (cierre > 1)
                    return nombreTipo[1..cierre];
            }

            if (nombreMetodo.StartsWith('<'))
            {
                int cierre = nombreMetodo.IndexOf('>', StringComparison.Ordinal);
                if (cierre > 1)
                    return nombreMetodo[1..cierre];
            }

            return nombreMetodo;
        }

        private sealed class RelojQueAvanza : TimeProvider
        {
            private long _ticks = 1;
            public override long TimestampFrequency => TimeSpan.TicksPerSecond;
            public override long GetTimestamp() => Interlocked.Add(ref _ticks, TimeSpan.TicksPerHour);
        }

        private sealed class FabricaSincronizada(Func<DestinoSsh, CancellationToken, Task<IConexionSsh>> conectar) : IFabricaConexion
        {
            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) => conectar(destino, cancellationToken);
        }

        private sealed class FabricaVolcado(byte[] datos, bool isConSftp, bool isCaeTrasPreparar, Func<int, CancellationToken, Task<IConexionSsh>> conectar, Action alAbrirSftp, Action alLeerDireccion, TaskCompletionSource? alCancelarseFlujo = null, TaskCompletionSource? alEsperarFlujo = null) : IFabricaConexion
        {
            private int _conexiones;

            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken)
            {
                int n = Interlocked.Increment(ref _conexiones);
                return n == 1 && (isCaeTrasPreparar || datos.Length != Trozo / 2)
                    ? new ConexionPrimera(this)
                    : await conectar(n, cancellationToken).ConfigureAwait(false);
            }

            private sealed class ConexionPrimera(FabricaVolcado dueno) : IConexionSsh
            {
                private int _caida;
                private int _sftpRechazado;

                public bool IsConectada
                {
                    get
                    {
                        if (Volatile.Read(ref _caida) != 0)
                            return false;
                        if (dueno.AlCancelarseFlujo is not null && Interlocked.CompareExchange(ref _sftpRechazado, 2, 1) == 1)
                            _ = Interlocked.Exchange(ref _caida, 1);
                        return true;
                    }
                }
                public IPAddress? DireccionRemota
                {
                    get
                    {
                        dueno.AlLeerDireccion();
                        return IPAddress.Loopback;
                    }
                }

                public bool IsServidorWindows => false;
                public string? HuellaHost => "SHA256:prueba";
                public string? DescripcionSsh => "prueba";

                public ICanalShell AbrirShell(bool isSinPerfil) => throw new NotSupportedException();

                public ICanalSftp AbrirSftp()
                {
                    if (!dueno.IsConSftp)
                    {
                        if (dueno.AlCancelarseFlujo is not null)
                            _ = Interlocked.Exchange(ref _sftpRechazado, 1);
                        else if (dueno.IsCaeTrasPreparar)
                            _ = Interlocked.Exchange(ref _caida, 1);
                        throw new SubsistemaRechazadoException("Sin sftp.", new InvalidOperationException("sin sftp"));
                    }

                    dueno.AlAbrirSftp();
                    return new CanalSftpMinimo();
                }

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    alConfirmarseApertura();
                    byte[] salida = RespuestaPreparacion(comando);
                    if (dueno.IsCaeTrasPreparar && dueno.IsConSftp)
                        _ = Interlocked.Exchange(ref _caida, 1);
                    return Task.FromResult(ResultadoExec(comando, salida));
                }

                public async Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    alConfirmarseApertura();
                    if (dueno.AlCancelarseFlujo is { } alCancelarse && Volatile.Read(ref _sftpRechazado) != 0)
                    {
                        TaskCompletionSource cancelado = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        using CancellationTokenRegistration reg = cancellationToken.Register(static s => _ = ((TaskCompletionSource)s!).TrySetResult(), cancelado);
                        _ = dueno.AlEsperarFlujo?.TrySetResult();
                        await cancelado.Task.WaitAsync(EsperasPrueba.LimiteShell, CancellationToken.None).ConfigureAwait(false);
                        _ = alCancelarse.TrySetResult();
                        throw new OperationCanceledException(cancellationToken);
                    }

                    byte[] bytes = RespuestaPreparacion(comando);
                    salida?.Write(bytes);
                    alAvanzar(bytes.Length);
                    if (dueno.IsCaeTrasPreparar && dueno.IsConSftp)
                        _ = Interlocked.Exchange(ref _caida, 1);
                    return ResultadoFlujo(comando, bytes.Length);
                }

                public void Dispose() { }
            }

            private bool IsConSftp => isConSftp;
            private bool IsCaeTrasPreparar => isCaeTrasPreparar;
            private TaskCompletionSource? AlCancelarseFlujo => alCancelarseFlujo;
            private TaskCompletionSource? AlEsperarFlujo => alEsperarFlujo;
            private void AlAbrirSftp() => alAbrirSftp();
            private void AlLeerDireccion() => alLeerDireccion();

            private static byte[] RespuestaPreparacion(string comando)
            {
                string script = ScriptExec.Decodificar(comando);
                const string AgujaSubida = "printf 'D %s %s\\n' '";
                int pos = script.IndexOf(AgujaSubida, StringComparison.Ordinal);
                if (pos < 0)
                    return Encoding.UTF8.GetBytes("H sha256sum\n");
                int inicio = pos + AgujaSubida.Length;
                int fin = script.IndexOf('\'', inicio);
                return Encoding.UTF8.GetBytes($"D {script[inicio..fin]} /var/tmp/ns-ana/subidas\nH sha256sum\n");
            }

            private static ResultadoCanalExec ResultadoExec(string comando, byte[] salida)
            {
                string nonce = ScriptExec.Nonce(comando);
                return new ResultadoCanalExec(0, null, salida, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(nonce) + ConstructorComandoExec.LineaFinErrores(nonce)), false, true)
                {
                    NonceInicio = nonce,
                    Fin = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin(nonce, 0, salida.Length))
                };
            }

            private static ResultadoCanalExec ResultadoFlujo(string comando, int bytes)
            {
                string nonce = ScriptExec.Nonce(comando);
                return new ResultadoCanalExec(0, null, ReadOnlyMemory<byte>.Empty, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(nonce) + ConstructorComandoExec.LineaFinErrores(nonce)), false, true)
                {
                    NonceInicio = nonce,
                    Fin = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin(nonce, 0, bytes)),
                    BytesFlujo = bytes
                };
            }

            private sealed class CanalSftpMinimo : ICanalSftp
            {
                public void Escribir(string ruta, long desplazamiento, Stream origen) { }
                public long Leer(string ruta, long desplazamiento, long longitud, Stream destino, Action<long> alAvanzar) => 0;
                public void Dispose() { }
            }
        }
    }
}
