using System.Linq;
using System.Net;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Toda respuesta que cita textos de una sesión (peticiones, transferencias, temporales de subida, comandos en curso) los
    // tapa con los secretos de ssh_input de esa sesión, sea cual sea el camino por el que se eligió: ssh_status con destino,
    // las pistas de un alias (ssh_status y ssh_disconnect) y las otras sesiones del destino de ssh_reset_shell. Los datos los da
    // el servidor (el $HOME de la cuenta), no el modelo. Y el recorte de la descripción de una petición (a 120 caracteres) no
    // parte un secreto que la sesión conoció después de componerla. En el proceso de pruebas, con una conexión falsa y el filtro
    // de las respuestas (FiltroPrueba).
    public sealed class TapadoSesionCitadaTests : IAsyncLifetime
    {
        private const string Secreto = "Secr3tHomeK9x7pQ";
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_sesioncitada_{Guid.NewGuid():N}")).FullName;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        // ssh_status(destino): los temporales de la subida, el destino de la transferencia y la descripción de una escritura
        // anterior al secreto llevan el $HOME de la cuenta con el secreto. Antes salían en claro (sin destino, tapados).
        [Fact]
        public async Task EstadoConDestino_DatosDelServidorDeLaSesion_SalenTapados()
        {
            // Arrange
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns"),
                TamanoTrozoTransferencia = 65536
            };
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            FabricaFalsa interna = new(Guion) { HomeShell = $"/srv/{Secreto}", HomeLogin = $"/srv/{Secreto}" };
            FabricaSubidaConParcial fabrica = new(interna, $"/var/tmp/native_ssh-{Secreto}/subidas");
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = await FiltroPrueba.PorElFiltro(async () => ComoJson(await h.EscribirArchivoAsync("ana@servidor", "previo.txt", "hola", overwrite: true)));
            await RegistrarSecretoAsync(h, gestor, "ana@servidor");
            BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            await File.WriteAllBytesAsync(Path.Combine(bandeja.Envio, "datos.bin"), [1, 2, 3, 4]);
            _ = await FiltroPrueba.PorElFiltro(async () =>
            {
                try
                {
                    return await h.SubirArchivoAsync("ana@servidor", "datos.bin", "datos.bin", esperarSegundos: 5);
                }
                catch (NativeSshException ex)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = ex.Message }] };
                }
            });

            // Act
            string conDestino = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado("ana@servidor")))));
            string sinDestino = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(null)))));

            // Assert
            _ = sinDestino.Should().NotContain(Secreto).And.Contain(FiltroPrueba.Marca);
            _ = conDestino.Should().NotContain(Secreto, "ssh_status con destino tapa lo que devolvió el servidor a esa sesión");
            _ = conDestino.Should().Contain("previo.txt").And.Contain(FiltroPrueba.Marca).And.Contain(FiltroPrueba.AvisoMarca);
        }

        // ssh_reset_shell de otras claves del mismo destino (cita las otras sesiones, con su comando en curso) y ssh_disconnect
        // de un alias cuyo usuario cambió (cita la sesión que sigue abierta con el usuario anterior): la escritura en curso lleva
        // la ruta resuelta con el $HOME de la cuenta.
        [Fact]
        public async Task ResetYDesconexion_ComandoEnCursoDeOtraSesion_SaleTapado()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HomeShell = $"/srv/{Secreto}", HomeLogin = $"/srv/{Secreto}" };
            ResolutorCambiante resolutor = new();
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            HerramientasSsh h = new(gestor, opciones);
            resolutor.Actual = ("ana", "servidor", 22, ["/claves/id_a"]);
            await RegistrarSecretoAsync(h, gestor, "mialias");
            Task<ResultadoEscritura> colgada = Task.Run(() => h.EscribirArchivoAsync("mialias", "colgado_w.txt", "x", overwrite: true));
            SesionShell viva = gestor.ListarSesiones().Single();
            await EsperasPrueba.EsperarHastaAsync(() => viva.PeticionActual?.Descripcion.Contains("colgado_w.txt", StringComparison.Ordinal) == true, Limite);

            // Act
            resolutor.Actual = ("ana", "servidor", 22, ["/claves/id_b"]);
            string reset = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.ReiniciarShell("mialias")))));
            resolutor.Actual = ("pepe", "servidor", 22, ["/claves/id_b"]);
            string desconexion = TextoDe(await FiltroPrueba.PorElFiltro(async () => ComoJson(await h.DesconectarAsync("mialias"))));
            string estadoAlias = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado("mialias")))));
            resolutor.Actual = ("ana", "servidor", 22, ["/claves/id_a"]);
            _ = await h.DesconectarAsync("mialias");
            _ = await Record.ExceptionAsync(() => colgada.WaitAsync(Limite));

            // Assert: cada camino por su cuenta (el informe de la prueba dice cuáles fallan).
            using AssertionScope caminos = new();
            foreach ((string que, string texto) in new[] { ("ssh_reset_shell", reset), ("ssh_disconnect", desconexion), ("ssh_status con alias", estadoAlias) })
            {
                _ = texto.Should().Contain("colgado_w.txt", que);
                _ = texto.Should().NotContain(Secreto, $"{que} tapa el comando en curso de la otra sesión").And.Contain(FiltroPrueba.Marca, que);
            }
        }

        // Una escritura con ruta relativa guarda su descripción («[ssh_write_file] <ruta resuelta>») antes de que llegue el
        // secreto; el carácter 119 cae a mitad del secreto. ssh_status (sin destino), ssh_cancel y ssh_output de la petición
        // interna la recortan: antes, sin taparla primero, y salía su principio en claro.
        [Fact]
        public async Task RecorteDeLaDescripcion_SecretoEnElCorte_NoDejaSuPrincipio()
        {
            // Arrange: «[ssh_write_file] » (17) + «/srv/» (5) + 90 'a' + «/» = 113 caracteres antes del secreto.
            string homeLargo = $"/srv/{new string('a', 90)}/{Secreto}";
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HomeShell = homeLargo, HomeLogin = homeLargo };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = await FiltroPrueba.PorElFiltro(async () => ComoJson(await h.EscribirArchivoAsync("ana@servidor", "f.txt", "contenido", overwrite: true)));
            string interna = gestor.ListarPeticiones().First(p => p.Herramienta == "ssh_write_file").IdTexto;
            await RegistrarSecretoAsync(h, gestor, "ana@servidor");

            // Act
            string estado = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(null)))));
            string cancelacion = TextoDe(await FiltroPrueba.PorElFiltro(() => h.CancelarAsync(interna)));
            string salida = TextoDe(await FiltroPrueba.PorElFiltro(async () =>
            {
                try
                {
                    return await h.LeerSalidaAsync(interna, esperarSegundos: 0);
                }
                catch (NativeSshException ex)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = ex.Message }] };
                }
            }));

            // Assert: cada camino por su cuenta (el informe de la prueba dice cuáles fallan).
            using AssertionScope caminos = new();
            foreach ((string que, string texto) in new[] { ("ssh_status", estado), ("ssh_cancel", cancelacion), ("ssh_output", salida) })
            {
                _ = texto.Should().Contain("[ssh_write_file] /srv/aaaa", que);
                _ = texto.Should().NotContain(Secreto[..4], $"{que} no deja el principio del secreto");
            }
        }

        // ssh_status de un alias que la sesión ya no recuerda (llegó al tope de 64 con otros) y cuya configuración cambió
        // después: la sesión no se elige (Seleccionar), pero las peticiones hechas con ese alias sí se listan (IsDelDestino), y
        // con ellas su transferencia, cuyo destino resolvió el servidor con el $HOME de la cuenta antes de que llegara el
        // secreto (se guardó en claro). Con 'ana' y con 'ana@corp.example' (una cuenta de dominio, que un destino escrito
        // admite) la tapa también la pista del tope, que elige la sesión por su usuario@servidor:puerto. Con un User que un
        // destino escrito no admite ('ana+x', como el resolutor de verdad) la pista no puede elegirla: solo la tapa la anotación
        // de ssh_status (ESTADO.cs), y sin ella la transferencia salía en claro.
        [Theory]
        [InlineData("ana")]
        [InlineData("ana@corp.example")]
        [InlineData("ana+x")]
        public async Task EstadoDeUnAliasOlvidadoEnElTope_TransferenciaDeSuSesion_SaleTapada(string usuario)
        {
            // Arrange
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns"),
                TamanoTrozoTransferencia = 65536
            };
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            FabricaFalsa interna = new(Guion) { HomeShell = $"/srv/{Secreto}", HomeLogin = $"/srv/{Secreto}" };
            FabricaSubidaConParcial fabrica = new(interna, $"/var/tmp/native_ssh-{Secreto}/subidas");
            ResolutorCambiante resolutor = new() { Actual = (usuario, "servidor", 22, ["/claves/id_a"]) };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            HerramientasSsh h = new(gestor, opciones);
            for (int i = 1; i <= GestorSesiones.MaxAliasPorSesion; i++)
            {
                Peticion peticion = gestor.Ejecutar($"a{i:000}", "a", TimeSpan.FromSeconds(10));
                await peticion.Finalizacion.WaitAsync(Limite);
            }

            string olvidado = $"a{GestorSesiones.MaxAliasPorSesion + 1:000}";
            BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            await File.WriteAllBytesAsync(Path.Combine(bandeja.Envio, "datos.bin"), [1, 2, 3, 4]);
            _ = await FiltroPrueba.PorElFiltro(async () =>
            {
                try
                {
                    return await h.SubirArchivoAsync(olvidado, "datos.bin", "datos.bin", esperarSegundos: 5);
                }
                catch (NativeSshException ex)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = ex.Message }] };
                }
            });
            await RegistrarSecretoAsync(h, gestor, "a001");
            resolutor.Actual = (usuario, "servidor", 22, ["/claves/id_b"]);

            // Act
            ResultadoEstado estado = h.Estado(olvidado);
            string texto = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(olvidado)))));

            // Assert: la sesión no se elige y la transferencia sí se lista (el camino que se prueba).
            _ = estado.Sesiones.Should().BeEmpty();
            _ = estado.Transferencias.Should().ContainSingle();
            _ = texto.Should().Contain("datos.bin");
            _ = texto.Should().NotContain(Secreto, "la transferencia de la sesión se tapa aunque la sesión no se elija").And.Contain(FiltroPrueba.Marca);
        }

        // ssh_status cita los temporales de subida de cada sesión que lista (su ruta lleva el $HOME de la cuenta) aunque su
        // transferencia ya no esté en el registro: entonces nada más de la respuesta los tapa. Con destino solo los tapa la
        // anotación de la sesión al elegirla (GestorSesiones.Seleccionar), y sin destino la de ListarSesiones: quitar
        // cualquiera de las dos los dejaba salir en claro. La subida se hizo antes de enviar el secreto: hasta ssh_disconnect
        // solo los tapa la respuesta.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Estado_TemporalesDeSubidaSinSuTransferenciaEnElRegistro_SalenTapados(bool isConDestino) =>
            await TemporalesDeSubidaEnElEstado(isConDestino, $"/var/tmp/native_ssh-{Secreto}/subidas", isPartido: false);

        // Lo mismo con el secreto partido en la ruta del temporal (el directorio que da el servidor) por una secuencia de escape o
        // por un ESC suelto: el JSON lo escapa («\u001B»), y la respuesta ya no lo reconocía; se tapa viéndolo a través antes.
        [Theory]
        [InlineData(true, "\u001b[31m")]
        [InlineData(false, "\u001b")]
        public async Task Estado_TemporalDeSubidaConElSecretoPartido_SaleTapado(bool isConDestino, string partidor) =>
            await TemporalesDeSubidaEnElEstado(isConDestino, $"/var/tmp/native_ssh-{Secreto[..8]}{partidor}{Secreto[8..]}/subidas", isPartido: true);

        private async Task TemporalesDeSubidaEnElEstado(bool isConDestino, string dirParciales, bool isPartido)
        {
            // Arrange: sin retención, la transferencia sale del registro en cuanto termina.
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns"),
                TamanoTrozoTransferencia = 65536,
                RetencionPeticionesFinalizadas = TimeSpan.Zero
            };
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            FabricaFalsa interna = new(Guion) { HomeShell = $"/srv/{Secreto}", HomeLogin = $"/srv/{Secreto}" };
            FabricaSubidaConParcial fabrica = new(interna, dirParciales);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            await File.WriteAllBytesAsync(Path.Combine(bandeja.Envio, "datos.bin"), [1, 2, 3, 4]);
            _ = await FiltroPrueba.PorElFiltro(async () =>
            {
                try
                {
                    return await h.SubirArchivoAsync("ana@servidor", "datos.bin", "datos.bin", esperarSegundos: 5);
                }
                catch (NativeSshException ex)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = ex.Message }] };
                }
            });
            await RegistrarSecretoAsync(h, gestor, "ana@servidor");
            string? destino = isConDestino ? "ana@servidor" : null;

            // Act
            ResultadoEstado estado = h.Estado(destino);
            string texto = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(destino)))));

            // Assert: la transferencia no se lista y la sesión sí cita su temporal (el camino que se prueba).
            _ = (estado.Transferencias ?? []).Should().BeEmpty();
            _ = estado.Sesiones.Should().ContainSingle().Which.TemporalesSubida.Should().NotBeNullOrEmpty();
            _ = texto.Should().Contain("subidas").And.NotContain(Secreto, "los temporales de subida de la sesión listada salen tapados aunque su transferencia ya no se liste").And.Contain(FiltroPrueba.Marca);
            if (isPartido)
                _ = texto.Should().Contain("native_ssh-" + FiltroPrueba.Marca + "/subidas").And.NotContain(Secreto[..8]).And.NotContain(Secreto[8..]);
        }

        // ssh_status de un alias que la sesión ya no recuerda (pasó el tope de 64) y cuya configuración cambió: la sesión no se
        // elige, pero la escritura hecha con ese alias sí se lista (IsDelDestino), con su descripción («[ssh_write_file] <ruta
        // resuelta con el $HOME de la cuenta>»), guardada antes de enviar el secreto. Con 'ana' la tapa también la pista del
        // tope, que elige la sesión por su usuario@servidor:puerto; con un User que un destino escrito no admite ('ana+x') la
        // pista no puede elegirla y solo la tapa el recorte de la descripción con los secretos de la sesión de su petición
        // (HerramientasSsh.Recortar): sin él salía en claro.
        [Theory]
        [InlineData("ana")]
        [InlineData("ana+x")]
        public async Task EstadoDeUnAliasOlvidadoEnElTope_EscrituraDeSuSesion_SaleTapada(string usuario)
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HomeShell = $"/srv/{Secreto}", HomeLogin = $"/srv/{Secreto}" };
            ResolutorCambiante resolutor = new() { Actual = (usuario, "servidor", 22, ["/claves/id_a"]) };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, resolutor);
            HerramientasSsh h = new(gestor, opciones);
            for (int i = 1; i <= GestorSesiones.MaxAliasPorSesion; i++)
            {
                Peticion peticion = gestor.Ejecutar($"a{i:000}", "a", TimeSpan.FromSeconds(10));
                await peticion.Finalizacion.WaitAsync(Limite);
            }

            string olvidado = $"a{GestorSesiones.MaxAliasPorSesion + 1:000}";
            _ = await FiltroPrueba.PorElFiltro(async () => ComoJson(await h.EscribirArchivoAsync(olvidado, "previo.txt", "hola", overwrite: true)));
            await RegistrarSecretoAsync(h, gestor, "a001");
            resolutor.Actual = (usuario, "servidor", 22, ["/claves/id_b"]);

            // Act
            ResultadoEstado estado = h.Estado(olvidado);
            string texto = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(olvidado)))));

            // Assert: la sesión no se elige y la escritura sí se lista por su alias (el camino que se prueba).
            _ = estado.Sesiones.Should().BeEmpty();
            _ = estado.Peticiones.Should().Contain(p => p.Comando.Contains("previo.txt", StringComparison.Ordinal));
            _ = texto.Should().Contain("previo.txt").And.NotContain(Secreto, "la escritura de la sesión se tapa aunque la sesión no se elija").And.Contain(FiltroPrueba.Marca);
        }

        // El aviso final de un comando que cita lo que dio el servidor (un directorio con el $HOME de la cuenta), guardado antes
        // de que llegara el secreto: está fuera de la página, y con la sesión abierta solo lo tapa la respuesta, con la sesión de
        // la petición, que ssh_output y ssh_cancel anotan al buscarla por su id (GestorSesiones.BuscarPeticion).
        [Fact]
        public async Task AvisoGuardadoAntesDelSecreto_OutputYCancel_SaleTapado()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HomeShell = $"/srv/{Secreto}", HomeLogin = $"/srv/{Secreto}" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            // El comando de detrás espera en la cola mientras el de delante pide el secreto, y termina antes de que llegue.
            ResultadoComando pregunta = await h.EjecutarAsync("ana@servidor", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(gestor, pregunta.Id, "¿Nombre?");
            ResultadoComando detras = await h.EjecutarAsync("ana@servidor", "detras", esperarSegundos: 0).ComoComando();
            _ = gestor.BuscarPeticion(detras.Id).TryFinalizar(EstadoPeticionEnum.Error, -1, $"El directorio de trabajo /srv/{Secreto}/app ya no existe.").Should().BeTrue();
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, Secreto, esperarSegundos: 5, secreto: true));

            // Act
            ResultadoComando leida = ResultadoDosBloques.Decodificar(await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(detras.Id, 0)));
            ResultadoComando cancelada = ResultadoDosBloques.Decodificar(await FiltroPrueba.PorElFiltro(() => h.CancelarAsync(detras.Id)));

            // Assert
            _ = leida.Aviso.Should().Contain($"/srv/{FiltroPrueba.Marca}/app ya no existe").And.NotContain(Secreto);
            _ = cancelada.Aviso.Should().Contain($"/srv/{FiltroPrueba.Marca}/app ya no existe").And.NotContain(Secreto);
        }

        // Como el anterior, tras ssh_disconnect: el aviso guardado antes del secreto sale igual que con la sesión abierta, tapado.
        [Fact]
        public async Task AvisoGuardadoAntesDelSecreto_TrasDesconectar_SaleIgualQueConLaSesionAbierta()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HomeShell = $"/srv/{Secreto}", HomeLogin = $"/srv/{Secreto}" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            ResultadoComando pregunta = await h.EjecutarAsync("ana@servidor", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(gestor, pregunta.Id, "¿Nombre?");
            ResultadoComando detras = await h.EjecutarAsync("ana@servidor", "detras", esperarSegundos: 0).ComoComando();
            _ = gestor.BuscarPeticion(detras.Id).TryFinalizar(EstadoPeticionEnum.Error, -1, $"El directorio de trabajo /srv/{Secreto}/app ya no existe.").Should().BeTrue();
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, Secreto, esperarSegundos: 5, secreto: true));
            ResultadoComando abierta = ResultadoDosBloques.Decodificar(await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(detras.Id, 0)));

            // Act
            _ = await FiltroPrueba.PorElFiltro(async () => ComoJson(await h.DesconectarAsync("ana@servidor")));
            ResultadoComando leida = ResultadoDosBloques.Decodificar(await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(detras.Id, 0)));
            ResultadoComando cancelada = ResultadoDosBloques.Decodificar(await FiltroPrueba.PorElFiltro(() => h.CancelarAsync(detras.Id)));

            // Assert
            _ = abierta.Aviso.Should().Contain($"/srv/{FiltroPrueba.Marca}/app ya no existe");
            _ = leida.Aviso.Should().Be(abierta.Aviso);
            _ = cancelada.Aviso.Should().Be(abierta.Aviso);
        }

        // Una escritura con ruta relativa hecha antes de enviar el secreto guarda su descripción («[ssh_write_file] <ruta resuelta
        // con el $HOME de la cuenta>») sin tapar. Tras ssh_disconnect, ssh_status y ssh_cancel la citan igual que con la sesión
        // abierta: tapada.
        [Fact]
        public async Task EscrituraAntesDelSecreto_TrasDesconectar_SuDescripcionSaleIgualQueConLaSesionAbierta()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HomeShell = $"/srv/{Secreto}", HomeLogin = $"/srv/{Secreto}" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = await FiltroPrueba.PorElFiltro(async () => ComoJson(await h.EscribirArchivoAsync("ana@servidor", "previo.txt", "hola", overwrite: true)));
            string interna = gestor.ListarPeticiones().First(p => p.Herramienta == "ssh_write_file").IdTexto;
            await RegistrarSecretoAsync(h, gestor, "ana@servidor");
            string abierta = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(null)))));

            // Act
            _ = await FiltroPrueba.PorElFiltro(async () => ComoJson(await h.DesconectarAsync("ana@servidor")));
            string cerrada = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(null)))));
            string cancelacion = TextoDe(await FiltroPrueba.PorElFiltro(() => h.CancelarAsync(interna)));

            // Assert: cada camino por su cuenta (el informe de la prueba dice cuáles fallan).
            using AssertionScope caminos = new();
            foreach ((string que, string texto) in new[] { ("ssh_status con la sesión abierta", abierta), ("ssh_status tras ssh_disconnect", cerrada), ("ssh_cancel tras ssh_disconnect", cancelacion) })
                _ = texto.Should().Contain("previo.txt", que).And.NotContain(Secreto, que).And.Contain(FiltroPrueba.Marca, que);
        }

        // Caminos vecinos: una sesión ya cerrada (ssh_disconnect) no se tapa (su tapado acabó con ella): ni la respuesta de
        // ssh_disconnect ni ssh_status después salen enteras como la marca, y la descripción de su petición sale como se guardó.
        [Fact]
        public async Task SesionCerradaConSecreto_DesconexionYEstadoDanSuTextoNormal()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HomeShell = "/srv/casa", HomeLogin = "/srv/casa" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = await FiltroPrueba.PorElFiltro(async () => ComoJson(await h.EscribirArchivoAsync("ana@servidor", "f.txt", "contenido", overwrite: true)));
            await RegistrarSecretoAsync(h, gestor, "ana@servidor");

            // Act
            string desconexion = TextoDe(await FiltroPrueba.PorElFiltro(async () => ComoJson(await h.DesconectarAsync("ana@servidor"))));
            string estado = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado(null)))));
            string conDestino = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(h.Estado("ana@servidor")))));

            // Assert
            _ = desconexion.Should().Contain("ana@servidor").And.NotContain(FiltroPrueba.Marca);
            _ = estado.Should().Contain("[ssh_write_file] /srv/casa/f.txt").And.NotContain(FiltroPrueba.Marca);
            _ = conDestino.Should().Contain("[ssh_write_file] /srv/casa/f.txt").And.NotContain(FiltroPrueba.Marca);
        }

        private static async Task RegistrarSecretoAsync(HerramientasSsh h, GestorSesiones gestor, string destino)
        {
            ResultadoComando pregunta = await h.EjecutarAsync(destino, "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(gestor, pregunta.Id, "¿Nombre?");
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, Secreto, esperarSegundos: 5, secreto: true));
        }

        private static RespuestaFalsa Guion(string comando) =>
            comando.Contains("colgado_w.txt", StringComparison.Ordinal) ? new(string.Empty, 0, ComportamientoFalsoEnum.Colgado) :
            comando.Contains("base64 -d", StringComparison.Ordinal) ? EscrituraBien(comando) :
            comando == "pregunta" ? new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada) :
            new($"eco:{comando}\n", 0);

        private static RespuestaFalsa EscrituraBien(string comando)
        {
            const string Asignacion = "\nmarca=";
            int posicion = comando.IndexOf(Asignacion, StringComparison.Ordinal) + Asignacion.Length;
            string marca = $"__NS_W_{comando[posicion..(posicion + 32)]}__ ";
            return new($"{marca}fase colocando\n{marca}fase colocado\n{marca}limpio colocado - - - - 23\n", 0);
        }

        private static Task<ResultadoCanalExec> ResponderExec(string comando, string salidaTexto, int codigo, Action alConfirmarseApertura)
        {
            alConfirmarseApertura();
            string nonce = ScriptExec.Nonce(comando);
            byte[] salida = Encoding.UTF8.GetBytes(salidaTexto);
            byte[] errores = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(nonce) + ConstructorComandoExec.LineaFinErrores(nonce));
            byte[] fin = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin(nonce, codigo, salida.Length));
            return Task.FromResult(new ResultadoCanalExec(codigo, null, salida, errores, false, true) { NonceInicio = nonce, Fin = fin });
        }

        private static CallToolResult ComoJson<T>(T valor) =>
            new() { Content = [new TextContentBlock { Text = System.Text.Json.JsonSerializer.Serialize(valor, ContextoJsonNativeSsh.OpcionesHerramientas) }] };

        private static string TextoDe(CallToolResult resultado) =>
            string.Join("\n", resultado.Content.OfType<TextContentBlock>().Select(b => b.Text));

        // La configuración de ssh de un alias que cambia entre llamadas (otro IdentityFile, otro User). Como el resolutor de
        // verdad (ResolutorConfiguracionSsh.IsTextoValido), rechaza un destino escrito cuyo servidor o usuario lleva algo más que
        // letras, dígitos, '.', '_' y '-' (y ':' el servidor, '@' el usuario: una cuenta de dominio, como en ssh), o que
        // empieza por '-'.
        private sealed class ResolutorCambiante : IResolutorDestino
        {
            public (string Usuario, string Servidor, int Puerto, string[] Identidades) Actual { get; set; } = ("ana", "servidor", 22, ["/claves/id_a"]);

            private static bool IsTextoValido(string texto, bool isServidor) =>
                texto.Length > 0 && texto[0] != '-' && texto.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' || (isServidor ? c == ':' : c == '@'));

            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito)
            {
                if (!IsTextoValido(destino.Servidor, isServidor: true) || (isUsuarioExplicito && !IsTextoValido(destino.Usuario, isServidor: false)))
                    throw new NativeSshException($"Destino '{destino.Clave}' no válido para leerlo con la configuración de ssh.");
                (string usuario, string servidor, int puerto, string[] identidades) = Actual;
                string? alias = string.Equals(destino.Servidor, servidor, StringComparison.Ordinal) ? null : destino.Servidor;
                return DestinoSsh.Resuelto(isUsuarioExplicito ? destino.Usuario : usuario, servidor, isPuertoExplicito ? destino.Puerto : puerto, identidades, alias);
            }

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => null;
        }

        // Una subida que deja su temporal en el servidor (el script de preparación lo lista en 'dirParciales') y falla después.
        private sealed class FabricaSubidaConParcial(FabricaFalsa interna, string dirParciales) : IFabricaConexion
        {
            public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                new ConexionSubida(await interna.ConectarAsync(destino, cancellationToken), dirParciales);

            private sealed class ConexionSubida(IConexionSsh interna, string dirParciales) : IConexionSsh
            {
                public bool IsConectada => interna.IsConectada;
                public IPAddress? DireccionRemota => interna.DireccionRemota;
                public bool IsServidorWindows => interna.IsServidorWindows;
                public string? HuellaHost => interna.HuellaHost;
                public string? DescripcionSsh => interna.DescripcionSsh;

                public ICanalShell AbrirShell(bool isSinPerfil) => interna.AbrirShell(isSinPerfil);

                public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                    ScriptExec.Decodificar(comando).Contains("test -d --", StringComparison.Ordinal)
                        ? ResponderExec(comando, string.Empty, 0, alConfirmarseApertura)
                        : interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);

                public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
                {
                    string script = ScriptExec.Decodificar(comando);
                    if (entrada is not null || !script.Contains("subidas", StringComparison.Ordinal) || !script.Contains("printf 'D %s %s\\n'", StringComparison.Ordinal))
                        throw new InvalidOperationException("Fallo simulado tras preparar el parcial.");

                    const string PatronMarca = "printf 'D %s %s\\n' '";
                    int inicioMarca = script.IndexOf(PatronMarca, StringComparison.Ordinal) + PatronMarca.Length;
                    string idMarca = script[inicioMarca..script.IndexOf('\'', inicioMarca)];
                    int finParcial = script.IndexOf(".parcial'", StringComparison.Ordinal);
                    string nombreParcial = script[(script.LastIndexOf('\'', finParcial) + 1)..(finParcial + ".parcial".Length)];
                    byte[] bytes = Encoding.UTF8.GetBytes($"D {idMarca} {dirParciales}\nP 4 {nombreParcial}\nH sha256sum\nS 0\n");
                    salida!.Write(bytes);
                    alAvanzar(bytes.Length);
                    alConfirmarseApertura();
                    string nonce = ScriptExec.Nonce(comando);
                    return Task.FromResult(new ResultadoCanalExec(0, null, ReadOnlyMemory<byte>.Empty, Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaErrores(nonce) + ConstructorComandoExec.LineaFinErrores(nonce)), false, true)
                    {
                        NonceInicio = nonce,
                        Fin = Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaFin(nonce, 0, bytes.Length)),
                        BytesFlujo = bytes.Length
                    });
                }

                public ICanalSftp AbrirSftp() => throw new SubsistemaRechazadoException("Sin sftp.", new InvalidOperationException("sin sftp"));

                public void Dispose() => interna.Dispose();
            }
        }
    }
}
