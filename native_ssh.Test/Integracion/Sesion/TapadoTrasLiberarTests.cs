using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Tras liberar los secretos de una sesión (ssh_disconnect, el cierre del proceso), el tapado falla cerrado en todos los
    // caminos: lo que se guarda de la sesión para citarlo después (descripciones, avisos, el resultado y la verificación de una
    // transferencia, la vista previa de guardarSalida) o se selló con sus secretos o sale como la marca, nunca en claro; y nada
    // que llegue después sobrescribe lo sellado. Cada caso reproduce un camino en que salía en claro: la
    // petición que se rechaza sin sesión, la que nace en una sesión ya liberada, la lectura de ssh_status y de
    // ssh_reset_shell a la vez que el sello (forzada con el gancho de la descripción), las comprobaciones con IsActivo y lo que se
    // escribe tras el sello. En el proceso de pruebas, con una conexión falsa y el filtro de las respuestas (FiltroPrueba).
    public sealed partial class TapadoTrasLiberarTests
    {
        [GeneratedRegex(@"INICIO\s+([0-9a-f]{32})")]
        private static partial Regex InicioLectura();

        private const string Secreto = "Secr3tLiberK9x7pQ";

        // ssh_replace_file_content con un alias cuyas claves cambian entre la lectura y la escritura: la escritura se rechaza sin
        // sesión (la de la llamada ya no es la del destino) y su descripción lleva el $HOME de la sesión de la llamada, que tiene
        // el secreto en su ruta. Antes se registraba sin los secretos de ninguna sesión: salía en claro con la sesión abierta
        // (ssh_cancel, ssh_output) y tras ssh_disconnect (también ssh_status), porque el sello no la alcanzaba.
        [Fact]
        public async Task EscrituraRechazadaSinSesion_NaceLigadaASuSesion_YNoSaleEnClaro()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(GuionBase) { HomeShell = $"/srv/{Secreto}", HomeLogin = $"/srv/{Secreto}" };
            ResolutorCambiante resolutor = new() { Actual = ("ana", "servidor", 22, ["/claves/id_a"]) };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            HerramientasSsh h = new(gestor, opciones)
            {
                AntesDeEncolarReemplazoPrueba = etapa =>
                {
                    if (etapa == "escritura")
                        resolutor.Actual = ("ana", "servidor", 22, ["/claves/id_b"]);
                    return Task.CompletedTask;
                }
            };
            _ = await ErrorOLlamada(async () => ComoJson(await h.ReemplazarContenidoArchivoAsync("mialias", "f.txt", "hola", "adios")));
            Peticion escritura = gestor.ListarPeticiones().First(p => p.Descripcion.Contains("(escritura)", StringComparison.Ordinal));
            resolutor.Actual = ("ana", "servidor", 22, ["/claves/id_a"]);
            await RegistrarSecretoAsync(h, gestor, "mialias");
            resolutor.Actual = ("ana", "servidor", 22, ["/claves/id_b"]);

            // Act
            string cancelAbierta = await ErrorOLlamada(() => h.CancelarAsync(escritura.IdTexto));
            string outputAbierta = await ErrorOLlamada(() => h.LeerSalidaAsync(escritura.IdTexto, esperarSegundos: 0));
            string estadoAbierta = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(null)))));
            resolutor.Actual = ("ana", "servidor", 22, ["/claves/id_a"]);
            _ = await FiltroPrueba.PorElFiltro(async () => ComoJson(await h.DesconectarAsync("mialias")));
            string estadoCerrada = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(null)))));
            string cancelCerrada = await ErrorOLlamada(() => h.CancelarAsync(escritura.IdTexto));
            string outputCerrada = await ErrorOLlamada(() => h.LeerSalidaAsync(escritura.IdTexto, esperarSegundos: 0));

            // Assert
            using (new AssertionScope())
            {
                _ = escritura.SecretosSesion.Should().NotBeNull("la petición queda ligada a los secretos de la sesión de su llamada desde que nace, también la que se rechaza");
                _ = estadoAbierta.Should().Contain("(escritura)", "precondición: ssh_status lista la escritura rechazada");
                foreach (string respuesta in (string[])[cancelAbierta, outputAbierta, estadoAbierta, estadoCerrada, cancelCerrada, outputCerrada])
                    _ = respuesta.Should().NotContain(Secreto);
            }
        }

        // ssh_write_file con ruta relativa: su descripción se compuso con el $HOME de la sesión antes de que esta conociera el
        // secreto, y la sesión cambia de claves justo antes de encolarla (se rechaza sin sesión). Tras ssh_disconnect de la
        // sesión original, ssh_status, ssh_output y ssh_cancel de la petición rechazada la citan: tapada, no en claro.
        [Fact]
        public async Task EscrituraRelativaRechazadaAlCambiarLasClaves_TrasDesconectar_NoSaleEnClaro()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            ResolutorMutable resolutor = new();
            FabricaFalsa fabrica = new(cmd => cmd == "pedir_clave" ? new RespuestaFalsa("Password: ", 0, ComportamientoFalsoEnum.PideEntrada) : new RespuestaFalsa("ok\n", 0)) { HomeShell = $"/home/{Secreto}" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            HerramientasSsh h = new(gestor, opciones);
            ResultadoComando interactivo = await h.EjecutarAsync("mi_alias", "pedir_clave", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(gestor, interactivo.Id);
            SesionShell original = gestor.ListarSesiones()[0];
            int resoluciones = 0;
            void Armar() => resolutor.EnSiguienteResolucion = () =>
            {
                if (Interlocked.Increment(ref resoluciones) < 3)
                {
                    Armar();
                    return;
                }

                // Justo antes de que la escritura se encole: la descripción ya lleva el $HOME; llega el secreto y el alias cambia.
                _ = original.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
                resolutor.Claves = ["/claves/id_nueva"];
            };
            Armar();
            string errorEscritura = await ErrorOLlamada(async () => new CallToolResult { Content = [new TextContentBlock { Text = (await h.EscribirArchivoAsync("mi_alias", "app.conf", "dato=1\n", overwrite: true)).Mensaje }] });

            // Act
            _ = await h.DesconectarAsync("ana@127.0.0.1:2222");
            string estado = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(null)))));
            Peticion rechazada = gestor.ListarPeticiones().First(p => p.Herramienta == "ssh_write_file");
            string output = await ErrorOLlamada(() => h.LeerSalidaAsync(rechazada.IdTexto));
            string cancel = await ErrorOLlamada(() => h.CancelarAsync(rechazada.IdTexto));

            // Assert
            using (new AssertionScope())
            {
                _ = rechazada.SecretosSesion.Should().NotBeNull();
                _ = output.Should().Contain("ssh_write_file", "precondición: ssh_output cita la petición interna");
                foreach (string respuesta in (string[])[errorEscritura, estado, output, cancel])
                    _ = respuesta.Should().NotContain(Secreto);
            }
        }

        // Una petición creada en una sesión ya liberada (EjecutarEnSesion tras ssh_disconnect, como el borrado del temporal de
        // una escritura volcada): nace sellada. Antes no la sellaba nadie y ssh_status, ssh_output y ssh_cancel daban su
        // descripción en claro durante los 30 min que se conserva.
        [Fact]
        public async Task PeticionEnUnaSesionYaLiberada_NaceSellada()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("ok\n", 0)) { HomeShell = $"/home/{Secreto}" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            SesionShell sesion = gestor.ObtenerSesion("ana@127.0.0.1:2222");
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            _ = await h.DesconectarAsync("ana@127.0.0.1:2222");

            // Act
            Peticion tardia = gestor.EjecutarEnSesion(sesion, "command true", TimeSpan.FromSeconds(30), herramienta: "ssh_write_file", herramientaEscritura: "ssh_write_file", descripcion: $"[ssh_write_file] /home/{Secreto}/volcado.bin (subida por el shell)", grupo: Guid.NewGuid());
            string estado = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(null)))));
            string output = await ErrorOLlamada(() => h.LeerSalidaAsync(tardia.IdTexto));
            string cancel = await ErrorOLlamada(() => h.CancelarAsync(tardia.IdTexto));

            // Assert
            using (new AssertionScope())
            {
                _ = sesion.Secretos.IsLiberado.Should().BeTrue("precondición");
                _ = estado.Should().Contain(tardia.IdTexto, "precondición: ssh_status la lista");
                _ = tardia.Descripcion.Should().NotContain(Secreto, "nace sellada: lo que guarda ya no lleva lo que dio el servidor sin tapar");
                foreach (string respuesta in (string[])[estado, output, cancel])
                    _ = respuesta.Should().NotContain(Secreto);
            }
        }

        // ssh_status a la vez que ssh_disconnect sella y libera: la sesión ya salió del gestor (ssh_status no la lista) y el
        // cierre la sella y la libera justo después de que ssh_status lea la descripción de su petición y antes de taparla (lo
        // fuerza el gancho de la descripción). Antes leía la descripción sin sellar y, como la sesión ya estaba liberada, no la
        // tapaba: la ruta del servidor salía en claro.
        [Fact]
        public async Task Estado_LaSesionSeLiberaEntreLeerYTapar_NoSaleEnClaro()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(1) };
            FabricaFalsa fabrica = new(Guion) { HomeShell = $"/srv/{Secreto}", HomeLogin = $"/srv/{Secreto}" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = await FiltroPrueba.PorElFiltro(async () => ComoJson(await h.EscribirArchivoAsync("ana@servidor", "previo_estado.txt", "hola", overwrite: true)));
            await RegistrarSecretoAsync(h, gestor, "ana@servidor");
            string abierta = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(null)))));
            SesionShell sesion = gestor.ListarSesiones().Single();
            using ManualResetEventSlim cierreEnSuEspera = new(false);
            using ManualResetEventSlim estadoLeyo = new(false);
            int primera = 0;
            sesion.Secretos.ConsultaPrueba = consulta =>
            {
                // ssh_disconnect ya sacó la sesión del gestor y la cerró; antes de sellar y liberar, deja que ssh_status lea.
                if (consulta != "esperar" || Interlocked.Exchange(ref primera, 1) != 0)
                    return;
                cierreEnSuEspera.Set();
                _ = estadoLeyo.Wait(Limite);
            };

            // Act
            Task<ResultadoAccion> desconexion = Task.Run(() => h.DesconectarAsync("ana@servidor"));
            _ = cierreEnSuEspera.Wait(Limite).Should().BeTrue("precondición: el cierre llega a su espera");
            int pausada = 0;
            bool anotadaAlLeer = false;
            HerramientasSsh.AntesDeTaparDescripcionPrueba = descripcion =>
            {
                if (!descripcion.Contains("previo_estado.txt", StringComparison.Ordinal) || Interlocked.Exchange(ref pausada, 1) != 0)
                    return;
                // ssh_status anotó la sesión antes de leer: cuenta como en curso en ella (su cierre la espera).
                anotadaAlLeer = !sesion.Secretos.SinLlamadas().IsCompleted;
                // Leída la descripción: el cierre sigue, sella y libera; se tapa después.
                estadoLeyo.Set();
                _ = desconexion.Wait(Limite);
            };
            string durante;
            try
            {
                durante = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(null)))));
            }
            finally
            {
                HerramientasSsh.AntesDeTaparDescripcionPrueba = null;
                estadoLeyo.Set();
            }

            _ = await desconexion;

            // Assert
            using (new AssertionScope())
            {
                _ = abierta.Should().Contain($"/srv/{FiltroPrueba.Marca}/previo_estado.txt", "precondición: con la sesión abierta la descripción sale tapada");
                _ = pausada.Should().Be(1, "precondición: ssh_status leyó la descripción a la vez que el cierre");
                _ = anotadaAlLeer.Should().BeTrue("ssh_status anota la sesión de la petición antes de leerla");
                _ = sesion.Secretos.IsLiberado.Should().BeTrue("precondición");
                _ = durante.Should().NotContain(Secreto);
            }
        }

        // ssh_reset_shell con un alias sin sesión propia cita el comando en curso de otra sesión del destino (con otras claves),
        // que ssh_disconnect sella y libera justo después de que se lea su descripción (lo fuerza el gancho). Antes salía en claro.
        [Fact]
        public async Task ResetConOtraSesionDelDestino_SeLiberaEntreLeerYTapar_NoSaleEnClaro()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(1) };
            ResolutorMutable resolutor = new() { Claves = ["/claves/id_vieja"] };
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado)) { HomeShell = $"/home/{Secreto}" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            HerramientasSsh h = new(gestor, opciones);
            SesionDeLlamada llamada = gestor.Atar("mi_alias");
            // Como un comando de ssh_exec (el guardián de la gramática del terminal no admite una orden de herramienta sin su ruta
            // medida), con la descripción que daría una herramienta: lo que el servidor resolvió, con el secreto.
            Peticion enCurso = gestor.Ejecutar(llamada, "colgado", TimeSpan.FromSeconds(60), descripcion: $"[ssh_write_file] /home/{Secreto}/en_curso_pista.txt");
            await EsperasPrueba.EsperarHastaAsync(() => llamada.Sesion.PeticionActual is not null, Limite);
            _ = llamada.Sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            resolutor.Claves = ["/claves/id_otra"];
            int pausada = 0;
            bool anotadaAlLeer = false;
            HerramientasSsh.AntesDeTaparDescripcionPrueba = descripcion =>
            {
                if (!descripcion.Contains("en_curso_pista.txt", StringComparison.Ordinal) || Interlocked.Exchange(ref pausada, 1) != 0)
                    return;
                // ssh_reset_shell anotó esa sesión antes de leer: cuenta como en curso en ella.
                anotadaAlLeer = !llamada.Sesion.Secretos.SinLlamadas().IsCompleted;
                // Leída la descripción del comando en curso: otra llamada cierra esa sesión (sella y libera); se tapa después.
                _ = gestor.DesconectarAsync("ana@127.0.0.1:2222").Wait(Limite);
            };

            // Act
            string reset;
            try
            {
                reset = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = h.ReiniciarShell("mi_alias").Mensaje }] })));
            }
            finally
            {
                HerramientasSsh.AntesDeTaparDescripcionPrueba = null;
            }

            // Assert
            using (new AssertionScope())
            {
                _ = pausada.Should().Be(1, "precondición: ssh_reset_shell citó el comando en curso de la otra sesión");
                _ = anotadaAlLeer.Should().BeTrue("ssh_reset_shell anota la sesión del comando en curso antes de leerlo");
                _ = enCurso.SecretosSesion!.IsLiberado.Should().BeTrue("precondición");
                _ = reset.Should().NotContain(Secreto);
            }
        }

        // La vista previa de guardarSalida compuesta con los secretos ya liberados (la lectura terminó después del cierre): sale
        // como la marca. Antes se componía sin buscar, en claro.
        [Fact]
        public void VistaPrevia_ConLosSecretosLiberados_SaleComoLaMarca()
        {
            // Arrange
            SecretosSesion liberados = Liberados();

            // Act
            string vista = SalidaGuardada.ComponerVistaPrevia(Encoding.UTF8.GetBytes($"linea={Secreto}\n"), lineasArchivo: 1, isSinSaltoFinal: false, isCortadaAlFinal: false, secretos: liberados);

            // Assert
            _ = vista.Should().NotContain(Secreto).And.Contain(FiltroPrueba.Marca);
        }

        // El final de una transferencia de una sesión ya liberada que no se selló (nació después o se registró tras el sello): ni
        // su resultado ni su aviso guardan el secreto. Antes, con IsActivo falso, se guardaban sin tapar.
        [Fact]
        public void FinalConTexto_SesionLiberadaSinSellar_NoGuardaElSecreto()
        {
            // Arrange
            SecretosSesion liberados = Liberados();
            EstadoTransferencia transferencia = new("ssh_upload_file", "local.bin", $"/srv/{Secreto}/remoto.bin", TimeProvider.System);
            Peticion peticion = new(Destino(), "subida", TimeSpan.FromSeconds(10), 65536, TimeProvider.System) { Transferencia = transferencia, Herramienta = "ssh_upload_file" };
            peticion.UsarSecretosSesion(liberados, isTaparEnLaSalida: true);

            // Act
            _ = peticion.TryFinalizarConTexto(EstadoPeticionEnum.Error, -1, $"Error del servidor en /srv/{Secreto}/remoto.bin", $"Aviso en /srv/{Secreto}/remoto.bin");

            // Assert
            using (new AssertionScope())
            {
                _ = transferencia.Resultado.Should().NotContain(Secreto);
                _ = (peticion.Aviso ?? string.Empty).Should().NotContain(Secreto);
                _ = LeerTodo(peticion).Should().NotContain(Secreto);
            }
        }

        // Un final que llega después de sellar y liberar (TryFinalizar de una petición que el cierre no terminó): su aviso no
        // sobrescribe lo sellado con el texto del servidor en claro.
        [Fact]
        public void FinalTrasSellarYLiberar_NoGuardaElAvisoEnClaro()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Peticion peticion = new(Destino(), "echo 1", TimeSpan.FromSeconds(30), 65536, TimeProvider.System);
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            peticion.Sellar();
            secretos.Liberar();

            // Act
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, $"El directorio /home/{Secreto}/app ya no existe.");

            // Assert
            _ = (peticion.Aviso ?? string.Empty).Should().NotContain(Secreto);
        }

        // Lo que se compone del servidor con los secretos de la sesión ya liberados y fuera de una llamada (el bucle de la cola,
        // un hilo propio): falla cerrado. Antes FiltroTapado.TaparCon no buscaba en una sesión liberada y salía en claro.
        [Fact]
        public void TextoDelServidorConLaSesionLiberada_FueraDeUnaLlamada_FallaCerrado()
        {
            // Arrange
            SecretosSesion liberados = Liberados();
            ContextoTapado? antes = ContextoTapado.Actual;
            ContextoTapado.Actual = null;
            MethodInfo mensajeFind = typeof(HerramientasSsh).GetMethod("MensajeFindFallido", BindingFlags.Static | BindingFlags.NonPublic)!;
            string sinBash;
            string excepcion;
            string find;
            try
            {
                // Act
                sinBash = RespuestaSinBash.Limpiar($"bash: /srv/{Secreto}/bin: No such file", liberados);
                excepcion = HerramientasSsh.EscaparMensajeExcepcion(new InvalidOperationException($"fallo en /srv/{Secreto}"), liberados);
                find = (string)mensajeFind.Invoke(null, [$"1 encabezado\nfind: '/srv/{Secreto}': Permission denied", liberados])!;
            }
            finally
            {
                ContextoTapado.Actual = antes;
            }

            // Assert
            using (new AssertionScope())
            {
                _ = sinBash.Should().NotContain(Secreto);
                _ = excepcion.Should().NotContain(Secreto);
                _ = find.Should().NotContain(Secreto);
            }
        }

        // La vista previa de guardarSalida que se fija después de sellar (su lectura terminó tras el cierre): no sobrescribe lo
        // sellado con el texto del servidor en claro, ni ella ni el motivo de no tenerla.
        [Fact]
        public void VistaPreviaFijadaTrasSellar_NoSaleEnClaro()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Peticion peticion = new(Destino(), "cat f", TimeSpan.FromSeconds(30), 65536, TimeProvider.System, marcaGuardado: Guid.NewGuid());
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            peticion.Sellar();
            secretos.Liberar();

            // Act
            peticion.FiltroGuardado!.FijarVistaPrevia($"linea {Secreto}", $"motivo {Secreto}");

            // Assert
            using (new AssertionScope())
            {
                _ = (peticion.InformeGuardado!.VistaPrevia ?? string.Empty).Should().NotContain(Secreto);
                _ = (peticion.InformeGuardado!.MotivoSinVistaPrevia ?? string.Empty).Should().NotContain(Secreto);
            }
        }

        // La verificación de una transferencia que se fija después de sellar (la línea H de su script, que cita el servidor): no
        // sale en claro en ssh_status junto al texto del rezagado. Antes se fijaba fuera del sello.
        [Fact]
        public void VerificacionFijadaTrasSellar_NoSaleEnClaro()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            EstadoTransferencia transferencia = new("ssh_download_file", "/srv/datos.bin", "/tmp/local.bin", TimeProvider.System);
            Peticion peticion = new(Destino(), "[ssh_download_file]", TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Herramienta = "ssh_download_file", Transferencia = transferencia };
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            peticion.Sellar();
            secretos.Liberar();

            // Act
            transferencia.Verificacion = $"sha256 del archivo completo, igual al del servidor (sha256sum-srv:{Secreto})";

            // Assert
            _ = (transferencia.Verificacion ?? string.Empty).Should().NotContain(Secreto);
        }

        // Una sesión sin ningún secreto no se sella: el final de una transferencia que llega después del cierre conserva lo que
        // dijo el servidor (no hay nada que tapar), en lugar del texto del rezagado con la marca.
        [Fact]
        public void SesionSinSecretos_NoSeSella_ElFinalTardioConservaSuMotivo()
        {
            // Arrange
            SecretosSesion sinSecretos = new();
            EstadoTransferencia transferencia = new("ssh_upload_file", "local.bin", "/srv/datos/remoto.bin", TimeProvider.System);
            Peticion peticion = new(Destino(), "subida", TimeSpan.FromSeconds(10), 65536, TimeProvider.System) { Transferencia = transferencia, Herramienta = "ssh_upload_file" };
            peticion.UsarSecretosSesion(sinSecretos, isTaparEnLaSalida: true);
            peticion.Sellar();
            sinSecretos.Liberar();
            const string Motivo = "La subida falló. Error del servidor sftp: Disk quota exceeded.";

            // Act
            _ = peticion.TryFinalizarConTexto(EstadoPeticionEnum.Error, -1, Motivo, null);

            // Assert
            using (new AssertionScope())
            {
                _ = transferencia.Resultado.Should().Be(Motivo);
                _ = LeerTodo(peticion).Should().Be(Motivo).And.NotContain(FiltroPrueba.Marca);
            }
        }

        // Tras el sello, la petición no conserva en memoria su descripción ni su comando sin tapar (en una transferencia, los dos
        // son «[herramienta] origen -> destino», con la ruta que resolvió el servidor): se sustituyen por lo sellado. Antes
        // quedaban como referencias vivas mientras el registro conservaba la petición (30 min).
        [Fact]
        public void TrasSellar_LaDescripcionYElComandoSinTaparNoQuedanEnLaPeticion()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            string descripcion = $"[ssh_download_file] /home/{Secreto}/datos.bin -> /tmp/datos.bin";
            Peticion peticion = new(Destino(), descripcion, TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Herramienta = "ssh_download_file", Descripcion = descripcion };
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);

            // Act
            peticion.Sellar();
            secretos.Liberar();

            // Assert
            FieldInfo campo = typeof(Peticion).GetField("_descripcion", BindingFlags.Instance | BindingFlags.NonPublic)!;
            using (new AssertionScope())
            {
                _ = ((string?)campo.GetValue(peticion) ?? string.Empty).Should().NotContain(Secreto);
                _ = peticion.Comando.Should().NotContain(Secreto);
                _ = peticion.Descripcion.Should().Contain(FiltroPrueba.Marca, "precondición: la descripción sellada está tapada");
            }
        }

        // El final de una transferencia que llega después de sellar su sesión (el rezagado) dice cómo terminó y qué hacer, en sus
        // cuatro finales: nada del servidor salvo su ruta, ya tapada al sellar (también la completada, que antes no la daba).
        // Antes solo se probaba «falló».
        [Theory]
        [InlineData(EstadoPeticionEnum.Completado, "La subida se completó después de que ssh_disconnect cerrara su sesión: lo que el servidor devolvió ya no se puede tapar y no se cita ([native_ssh: secreto oculto]). Su ruta en el servidor: '/srv/datos/remoto.bin'.")]
        [InlineData(EstadoPeticionEnum.Cancelado, "La subida se canceló (ssh_cancel) después de que ssh_disconnect cerrara su sesión: lo que el servidor devolvió ya no se puede tapar y no se cita ([native_ssh: secreto oculto]). Si la necesitas, repite la llamada con la ruta '/srv/datos/remoto.bin'.")]
        [InlineData(EstadoPeticionEnum.TiempoAgotado, "La subida agotó su plazo después de que ssh_disconnect cerrara su sesión: lo que el servidor devolvió ya no se puede tapar y no se cita ([native_ssh: secreto oculto]). Repite la llamada con la ruta '/srv/datos/remoto.bin' para reanudar.")]
        [InlineData(EstadoPeticionEnum.Error, "La subida falló después de que ssh_disconnect cerrara su sesión: lo que el servidor devolvió ya no se puede tapar y no se cita ([native_ssh: secreto oculto]). Repite la llamada con la ruta '/srv/datos/remoto.bin' para reanudar.")]
        public void Rezagado_SusCuatroFinales_DicenComoTerminoYQueHacer(EstadoPeticionEnum estado, string esperado)
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            EstadoTransferencia transferencia = new("ssh_upload_file", "local.bin", "/srv/datos/remoto.bin", TimeProvider.System);
            Peticion peticion = new(Destino(), "subida", TimeSpan.FromSeconds(10), 65536, TimeProvider.System) { Transferencia = transferencia, Herramienta = "ssh_upload_file" };
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            peticion.Sellar();
            secretos.Liberar();

            // Act
            _ = peticion.TryFinalizarConTexto(estado, estado == EstadoPeticionEnum.Completado ? 0 : -1, $"texto del servidor {Secreto}", null);

            // Assert
            using (new AssertionScope())
            {
                _ = transferencia.Resultado.Should().Be(esperado);
                _ = LeerTodo(peticion).Should().Be(esperado);
            }
        }

        // El error de una llamada que toca una sesión con secretos sale sin la excepción de dentro (la que lo causó, con el texto
        // entero del servidor): el SDK registra el error entero después de que la llamada deja de contar en su sesión, y si el
        // cierre la libera entre medias el proveedor de logs ya no conoce el secreto. Sin secretos en la llamada, se conserva.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ErrorConUnaExcepcionDentro_ConSecretosEnLaLlamada_SaleSinLaDeDentro(bool isConSecretos)
        {
            // Arrange
            SecretosSesion secretos = new();
            if (isConSecretos)
                _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            NativeSshException? lanzada = null;

            // Act
            try
            {
                _ = await FiltroPrueba.PorElFiltro(() =>
                {
                    ContextoTapado.Anotar(secretos);
                    throw new NativeSshException("No se pudo conectar a ana@servidor:22: [corte]", new InvalidOperationException($"The connection was closed by the server: {new string('x', 300)} {Secreto}"));
                });
            }
            catch (NativeSshException ex)
            {
                lanzada = ex;
            }

            secretos.Liberar();

            // Assert
            using (new AssertionScope())
            {
                _ = lanzada.Should().NotBeNull();
                _ = lanzada!.Message.Should().StartWith("No se pudo conectar a ana@servidor:22");
                _ = isConSecretos
                    ? lanzada.InnerException.Should().BeNull()
                    : lanzada.InnerException.Should().NotBeNull("sin secretos en la llamada no hay nada que proteger y se conserva la causa");
            }
        }

        // Una petición que se registra mientras el cierre sella (después de la primera pasada y antes de liberar): el cierre la
        // sella también, en su segunda pasada, sin los secretos ya liberados (su descripción queda como la marca). Sin esa pasada
        // no saldría en claro (su lectura falla cerrada), pero conservaría en memoria su descripción sin tapar.
        [Fact]
        public async Task PeticionRegistradaMientrasElCierreSella_SeSellaTambien()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromSeconds(1) };
            FabricaFalsa fabrica = new(Guion) { HomeShell = "/srv/ana", HomeLogin = "/srv/ana" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            await RegistrarSecretoAsync(h, gestor, "ana@servidor");
            SesionShell sesion = gestor.ListarSesiones().Single();
            Peticion? tardia = null;
            int primera = 0;
            // El sello de la salida de la primera petición mira lo más largo que busca la sesión: ahí, a mitad de la primera
            // pasada, se registra otra petición en esa sesión.
            sesion.Secretos.ConsultaPrueba = consulta =>
            {
                if (consulta != "maxbytes" || Interlocked.Exchange(ref primera, 1) != 0)
                    return;
                tardia = gestor.EjecutarEnSesion(sesion, "command true", TimeSpan.FromSeconds(30), herramienta: "ssh_write_file", herramientaEscritura: "ssh_write_file", descripcion: $"[ssh_write_file] /home/{Secreto}/volcado.bin (subida por el shell)", grupo: Guid.NewGuid());
            };

            // Act
            _ = await h.DesconectarAsync("ana@servidor");

            // Assert
            FieldInfo campo = typeof(Peticion).GetField("_descripcion", BindingFlags.Instance | BindingFlags.NonPublic)!;
            using (new AssertionScope())
            {
                _ = tardia.Should().NotBeNull("precondición: la petición se registró durante el sello");
                _ = ((string?)campo.GetValue(tardia!) ?? string.Empty).Should().NotContain(Secreto);
                _ = tardia!.Descripcion.Should().Contain(FiltroPrueba.Marca);
            }
        }

        // El final de una transferencia de una sesión que se liberó sin sellarla (la petición se ligó con la sesión abierta y no
        // estaba en el registro al sellar): se sella entonces, sin los secretos, y el final es el del rezagado (cómo terminó y qué
        // hacer), no el texto del servidor ni la marca pelada.
        [Fact]
        public void FinalConTexto_LigadaAbiertaYLiberadaSinSellar_EsElDelRezagado()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            EstadoTransferencia transferencia = new("ssh_upload_file", "local.bin", $"/srv/{Secreto}/remoto.bin", TimeProvider.System);
            Peticion peticion = new(Destino(), "subida", TimeSpan.FromSeconds(10), 65536, TimeProvider.System) { Transferencia = transferencia, Herramienta = "ssh_upload_file" };
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            secretos.Liberar();

            // Act
            _ = peticion.TryFinalizarConTexto(EstadoPeticionEnum.Error, -1, $"Error del servidor en /srv/{Secreto}/remoto.bin", null);

            // Assert
            using (new AssertionScope())
            {
                _ = transferencia.Resultado.Should().StartWith("La subida falló después de que ssh_disconnect cerrara su sesión").And.NotContain(Secreto);
                _ = LeerTodo(peticion).Should().StartWith("La subida falló después de que ssh_disconnect cerrara su sesión").And.NotContain(Secreto);
            }
        }

        // Una marca de guardarSalida que llega del terminal después del sello (el bucle de la sesión sigue tras el tope del cierre
        // del proceso): el archivo que cita no sobrescribe lo sellado en claro.
        [Fact]
        public void MarcaDeGuardarSalidaTrasSellar_NoSaleEnClaro()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Guid nonce = Guid.NewGuid();
            Peticion peticion = new(Destino(), "cat f", TimeSpan.FromSeconds(30), 65536, TimeProvider.System, marcaGuardado: nonce);
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            peticion.Sellar();
            secretos.Liberar();
            string ruta = Convert.ToBase64String(Encoding.UTF8.GetBytes($"/tmp/native_ssh-ana/{Secreto}/salida"));

            // Act
            peticion.FiltroGuardado!.Escribir(Encoding.UTF8.GetBytes($"__NSG_{nonce:N}_A_{ruta}__\n"));

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.InformeGuardado!.Archivo.Should().NotBeNull("precondición: la marca se aplicó");
                _ = peticion.InformeGuardado!.Archivo.Should().NotContain(Secreto);
            }
        }

        // La salida entera de una petición interna de una herramienta (su búfer no lleva la sesión) que una herramienta compone
        // con los secretos de su sesión ya liberados: sale como la marca. Antes, con IsActivo falso, se leía sin tapar. (En
        // producción, el cierre suelta esa salida antes de liberar; esto fija el fallo cerrado si algo la escribe después.)
        [Fact]
        public async Task SalidaDeUnaPeticionInternaConLosSecretosLiberados_SaleComoLaMarca()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Peticion peticion = new(Destino(), "script", TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Herramienta = "ssh_write_file" };
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: false);
            peticion.Salida.Escribir(Encoding.UTF8.GetBytes($"Error: /srv/{Secreto}/f\n"));
            secretos.Liberar();
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            MethodInfo reconstruir = typeof(HerramientasSsh).GetMethod("ReconstruirSalida", BindingFlags.Instance | BindingFlags.NonPublic)!;

            // Act
            string salida = (string)reconstruir.Invoke(h, [peticion, SalidaLeidaEnum.Entera])!;

            // Assert
            _ = salida.Should().NotContain(Secreto).And.Contain(FiltroPrueba.Marca);
        }

        // La salida entera de una petición en curso (ReconstruirSalida, que pagina mientras haya más) que acaba en un carácter a
        // medias: termina con lo que hay delante. Antes la página vacía de ese carácter decía que había más sin avanzar y el bucle
        // no acababa mientras el programa no lo completara. Aquí cada página consulta el tamaño de los secretos de la salida: la
        // prueba cuenta esas vueltas y corta el bucle con un fallo al pasar de mil (su tope).
        [Fact]
        public async Task SalidaEnteraDeUnaPeticionEnCursoQueAcabaEnUnCaracterAMedias_Termina()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Peticion peticion = new(Destino(), "script", TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Herramienta = "ssh_write_file" };
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            peticion.Salida.Escribir([.. Encoding.UTF8.GetBytes("abc "), 0xC3]);
            int vueltas = 0;
            secretos.ConsultaPrueba = consulta =>
            {
                if (consulta == "maxbytes" && Interlocked.Increment(ref vueltas) > 1000)
                    throw new InvalidOperationException("la salida entera no termina: más de mil páginas");
            };
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            MethodInfo reconstruir = typeof(HerramientasSsh).GetMethod("ReconstruirSalida", BindingFlags.Instance | BindingFlags.NonPublic)!;
            try
            {
                // Act
                string? salida = null;
                Exception? error = Record.Exception(() => salida = (string)reconstruir.Invoke(h, [peticion, SalidaLeidaEnum.Entera])!);

                // Assert
                using AssertionScope condiciones = new();
                _ = peticion.Estado.IsFinal().Should().BeFalse("precondición: la petición sigue en curso");
                _ = error.Should().BeNull("la salida entera termina con lo que hay delante del carácter a medias");
                _ = salida.Should().Be("abc ");
            }
            finally
            {
                secretos.ConsultaPrueba = null;
                secretos.Liberar();
            }
        }

        // ssh_set_cwd que falla cuando, mientras tanto, se cerró su sesión y se abrió otra: su error cita el directorio de trabajo
        // de la sesión nueva, que no es la de la llamada (la llamada no la anotó al atarse). Lo tapa solo la anotación de
        // GestorSesiones.SesionConClave, con que ssh_set_cwd la busca: es la única capa en este camino.
        [Fact]
        public async Task SetCwd_ConsecuenciaConOtraSesionNueva_SuDirectorioSaleTapado()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            await using GestorSesiones otro = new(new FabricaFalsa(Guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            SesionShell nueva = gestor.ObtenerSesion("ana@servidor");
            nueva.FijarDirectorio($"/srv/{Secreto}/trabajo");
            _ = nueva.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            SesionShell vieja = otro.ObtenerSesion("ana@servidor");

            // Act
            string texto = await ErrorOLlamada(() => Task.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = h.ConsecuenciaCwd(nueva.Destino.Clave, vieja, guardado: null, claveSesion: nueva.Destino.ClaveSesion) }] }));

            // Assert
            _ = texto.Should().Contain("ya se abrió otra", "precondición: cita el directorio de la sesión nueva").And.Contain($"/srv/{FiltroPrueba.Marca}/trabajo").And.NotContain(Secreto);
        }

        // Lo que dicen la skill y docs/seguridad.md al comprobar un secreto escrito: una sola marca cubre también varias
        // apariciones seguidas del secreto, y una forma escapada suya (la de la traza de bash, la de JSON) sale igual como la
        // marca. Por eso la marca en su sitio dice que está el secreto entero, no que esté una sola vez ni tal cual.
        [Fact]
        public void Marca_CubreAparicionesSeguidasYFormasEscapadas()
        {
            // Arrange
            const string ConComillas = "Ab'c\\d-QZ-1234";
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(ConComillas));

            // Act
            string seguidas = TapadoSecretos.ATexto(Encoding.UTF8.GetBytes($"clave={Secreto}{Secreto}\n"), secretos, out int marcas);
            string traza = TapadoSecretos.ATexto(Encoding.UTF8.GetBytes("clave=Ab'\\''c\\d-QZ-1234\n"), secretos, out _);
            string escapado = JsonSerializer.Serialize(ConComillas, ContextoJsonNativeSsh.OpcionesHerramientas)[1..^1];
            string json = TapadoSecretos.ATexto(Encoding.UTF8.GetBytes($"clave={escapado}\n"), secretos, out _);
            secretos.Liberar();

            // Assert
            using (new AssertionScope())
            {
                _ = seguidas.Should().Be($"clave={FiltroPrueba.Marca}\n");
                _ = marcas.Should().Be(1);
                _ = traza.Should().Be($"clave={FiltroPrueba.Marca}\n", "la forma entre comillas simples de la traza ('\\'') es una de las suyas");
                _ = escapado.Should().NotBe(ConComillas, "precondición: en JSON se escribe de otra forma");
                _ = json.Should().Be($"clave={FiltroPrueba.Marca}\n", "la forma escapada como en JSON es una de las suyas");
            }
        }

        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(20);

        private static SecretosSesion Liberados()
        {
            SecretosSesion liberados = new();
            _ = liberados.Registrar(Encoding.UTF8.GetBytes(Secreto));
            liberados.Liberar();
            return liberados;
        }

        private static DestinoSsh Destino()
        {
            _ = DestinoSsh.TryParse("ana@servidor", "ana", out DestinoSsh destino);
            return destino;
        }

        private static string LeerTodo(Peticion peticion) => PaginadorSalida.Leer(peticion.Salida, 0, 65536, isFinalizada: true).Texto;

        private static async Task RegistrarSecretoAsync(HerramientasSsh h, GestorSesiones gestor, string destino)
        {
            ResultadoComando pregunta = await h.EjecutarAsync(destino, "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(gestor, pregunta.Id, "¿Nombre?");
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, Secreto, esperarSegundos: 5, secreto: true));
        }

        private static async Task<string> ErrorOLlamada(Func<Task<CallToolResult>> llamada)
        {
            try
            {
                return TextoDe(await FiltroPrueba.PorElFiltro(llamada));
            }
            catch (NativeSshException ex)
            {
                return ex.Message;
            }
        }

        private static RespuestaFalsa Guion(string comando) =>
            comando.Contains("base64 -d", StringComparison.Ordinal) ? EscrituraBien(comando) :
            comando == "pregunta" ? new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada) :
            new($"eco:{comando}\n", 0);

        private static RespuestaFalsa GuionBase(string comando)
        {
            if (comando == "pregunta")
                return new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada);

            Match lectura = InicioLectura().Match(comando);
            if (lectura.Success)
            {
                byte[] contenido = Encoding.UTF8.GetBytes("hola mundo\n");
                return new($"__NS_B64_INICIO_{lectura.Groups[1].Value}__\n{Convert.ToBase64String(contenido)}\n__NS_B64_FIN_{lectura.Groups[1].Value}__ {contenido.Length}\n", 0);
            }

            return comando.Contains("base64 -d", StringComparison.Ordinal) ? EscrituraBien(comando) : new($"eco:{comando}\n", 0);
        }

        private static RespuestaFalsa EscrituraBien(string comando)
        {
            const string Asignacion = "\nmarca=";
            int posicion = comando.IndexOf(Asignacion, StringComparison.Ordinal) + Asignacion.Length;
            string marca = $"__NS_W_{comando[posicion..(posicion + 32)]}__ ";
            return new($"{marca}fase colocando\n{marca}fase colocado\n{marca}limpio colocado - - - - 23\n", 0);
        }

        private static CallToolResult ComoJson<T>(T valor) =>
            new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(valor, ContextoJsonNativeSsh.OpcionesHerramientas) }] };

        private static string TextoDe(CallToolResult resultado) =>
            string.Join("\n", resultado.Content.OfType<TextContentBlock>().Select(b => b.Text));

        // El alias 'mialias' a ana@servidor con las claves de Actual, que la prueba cambia.
        private sealed class ResolutorCambiante : IResolutorDestino
        {
            public (string Usuario, string Servidor, int Puerto, string[] Identidades) Actual { get; set; } = ("ana", "servidor", 22, ["/claves/id_a"]);

            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito)
            {
                (string usuario, string servidor, int puerto, string[] identidades) = Actual;
                string? alias = string.Equals(destino.Servidor, servidor, StringComparison.Ordinal) ? null : destino.Servidor;
                return DestinoSsh.Resuelto(isUsuarioExplicito ? destino.Usuario : usuario, servidor, isPuertoExplicito ? destino.Puerto : puerto, identidades, alias);
            }

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => null;
        }

        // 'mi_alias' a ana@127.0.0.1:2222 con las claves de Claves; EnSiguienteResolucion, una vez, antes de la siguiente.
        private sealed class ResolutorMutable : IResolutorDestino
        {
            public volatile string[] Claves = ["/claves/id_inicial"];
            public Action? EnSiguienteResolucion;

            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito)
            {
                Interlocked.Exchange(ref EnSiguienteResolucion, null)?.Invoke();
                return DestinoSsh.Resuelto(isUsuarioExplicito ? destino.Usuario : "ana", "127.0.0.1", isPuertoExplicito ? destino.Puerto : 2222, Claves, alias: destino.Servidor == "mi_alias" ? "mi_alias" : null);
            }

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => servidor == "mi_alias" ? "127.0.0.1" : null;
        }
    }
}
