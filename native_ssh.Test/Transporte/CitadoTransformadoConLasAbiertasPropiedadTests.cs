using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Transporte
{
    // M-B: todo texto citado después de una transformación (escapar, serializar a JSON, expandir '~', cortar) se tapa con los
    // secretos de todas las sesiones abiertas en una sola pasada (excepción de diseño: la salida tal cual de un comando y
    // Peticion.Citar de la vista previa se tapan solo con los de su sesión).
    // Cubre:
    // - FiltroTapado.Filtro (:56, :66, :79, :108 TaparMensaje).
    // - Los 11 sitios de error y el campo JSON Ruta de ssh_stat con '~' expandida en el servidor.
    // - ssh_list_dir y ssh_find con '~' expandida en el servidor cuando no hay resultados.
    // - Peticion.CitarEnJson (los 9 sitios: ssh_status transferencias, guardarSalida, aviso en curso, antipatrón) y
    //   Peticion.TaparConLaSesion (aviso final y resultado de transferencia).
    // - Excepción de diseño: Peticion.Citar (VistaPrevia) y CallToolResult de salida tal cual siguen tapando solo con su sesión.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class CitadoTransformadoConLasAbiertasPropiedadTests
    {
        private const string SecretoPropio = "hunter2-Qx";
        private const string SecretoOtraAnidado = "hunter2-Qx-prod-2024";
        private const string SecretoOtraJson = "Qx7v\"Wz\u2028n-k9";
        private const string SecretoOtraComilla = "Qx7v\"Wz-k9";

        // FiltroTapado.Filtro: McpException (:108 TaparMensaje) con secreto de otra sesión abierta (anidado con la propia, con
        // controles o cuando la propia no tiene secretos) sale tapado y con el aviso de la marca.
        [Theory]
        [InlineData(true, SecretoOtraAnidado, SecretoOtraAnidado)]
        [InlineData(false, SecretoOtraAnidado, SecretoOtraAnidado)]
        [InlineData(false, "SecRetoDos99", "Sec\u001b[0mRetoDos99")]
        [InlineData(true, "SecRetoDos99", "Sec\tRetoDos99")]
        public async Task FiltroTapado_McpExceptionConSecretoDeOtraSesionAbierta_SaleTapadoYConAviso(bool isPropiaConSecreto, string secretoOtra, string textoEnError)
        {
            // Arrange
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            if (isPropiaConSecreto)
                _ = propia.Registrar(Encoding.UTF8.GetBytes(SecretoPropio));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(secretoOtra));
            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(() =>
                {
                    ContextoTapado.Anotar(propia);
                    throw new McpException($"Error con '{textoEnError}' en la operación.");
                }));

                // Assert
                using AssertionScope condiciones = new();
                _ = error.Should().BeOfType<NativeSshException>();
                _ = error!.Message.Should().Contain(TapadoSecretos.Marca).And.Contain(TapadoSecretos.Aviso);
                ComprobarSinTrozo("FiltroTapado.TaparMensaje", secretoOtra, error.Message, "Error con '~~~~~~~~~~~~' en la operación.");
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }

        // FiltroTapado.Filtro (:56 y :66/:79):
        // 1) NativeSshException con InnerException cuando la sesión propia tiene 0 secretos pero otra sesión abierta sí tiene:
        //    sale sin InnerException.
        // 2) Excepción imprevista no-MCP cuando otra sesión abierta tiene secretos (y la propia tiene secreto prefijo o 0):
        //    ex.ToString() sale tapado con todas las sesiones abiertas.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FiltroTapado_ExcepcionImprevistaEInnerConOtraSesionAbierta_TapadaYSinInner(bool isPropiaConSecreto)
        {
            // Arrange
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            if (isPropiaConSecreto)
                _ = propia.Registrar(Encoding.UTF8.GetBytes(SecretoPropio));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(SecretoOtraAnidado));
            try
            {
                // Act 1: NativeSshException con InnerException
                Exception? errorConInner = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(() =>
                {
                    ContextoTapado.Anotar(propia);
                    throw new NativeSshException("fallo acotado", new InvalidOperationException($"crudo {SecretoOtraAnidado}"));
                }));

                // Act 2: Excepción imprevista no-MCP
                Exception? imprevista = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(() =>
                {
                    ContextoTapado.Anotar(propia);
                    throw new InvalidOperationException($"imprevisto {SecretoOtraAnidado}", new InvalidOperationException($"causa {SecretoOtraAnidado}"));
                }));

                // Assert
                using AssertionScope condiciones = new();
                _ = errorConInner.Should().BeOfType<NativeSshException>();
                _ = errorConInner!.InnerException.Should().BeNull("con otra sesión abierta con secretos no debe escapar InnerException al SDK");
                _ = imprevista.Should().BeOfType<InvalidOperationException>();
                _ = imprevista!.InnerException.Should().BeNull();
                _ = imprevista.ToString().Should().Contain(TapadoSecretos.Marca);
                ComprobarSinTrozo("FiltroTapado.ExcepcionImprevista", SecretoOtraAnidado, imprevista.ToString(), "imprevisto ~~~~~~~~~~~~~~~~~~~~");
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }

        // Los 11 sitios de error y el campo JSON Ruta de ssh_stat cuando '~' se expande a un $HOME del servidor que contiene un
        // secreto de otra sesión abierta (con comilla o anidado con un secreto de la sesión propia): ni el error ni el JSON ni
        // el log dejan salir el secreto ni en claro ni partido.
        [Theory]
        [InlineData("canal_falla_156", SecretoOtraAnidado)]
        [InlineData("sin_resultado_170", SecretoOtraAnidado)]
        [InlineData("codigo_vacio_186", SecretoOtraAnidado)]
        [InlineData("formato_menos5_235", SecretoOtraAnidado)]
        [InlineData("tamano_ilegible_255", SecretoOtraAnidado)]
        [InlineData("dueno_ambiguo_263", SecretoOtraAnidado)]
        [InlineData("mas_de_una_linea_276", SecretoOtraAnidado)]
        [InlineData("sin_salto_final_277", SecretoOtraAnidado)]
        [InlineData("enlace_sin_marca_291", SecretoOtraAnidado)]
        [InlineData("enlace_sin_destino_293", SecretoOtraAnidado)]
        [InlineData("destino_sin_enlace_299", SecretoOtraAnidado)]
        [InlineData("formato_menos5_235", SecretoOtraComilla)]
        [InlineData("no_existe_json", SecretoOtraAnidado)]
        [InlineData("exito_json", SecretoOtraAnidado)]
        [InlineData("exito_json", SecretoOtraComilla)]
        public async Task Stat_TildeExpandidaConSecretoDeOtraSesion_TodosLosSitiosDeErrorYJsonTapados(string caso, string secretoOtra)
        {
            // Arrange
            string home = $"/home/{secretoOtra}";
            string homeControl = $"/home/{TrozosSecreto.Neutro(secretoOtra)}";

            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(secretoOtra));
            try
            {
                (string texto, string control) = await EjecutarStatConTildeAsync(caso, home, homeControl);

                // Assert
                using AssertionScope condiciones = new();
                _ = texto.Should().Contain(TapadoSecretos.Marca, $"el sitio {caso} debe tapar el secreto de la otra sesión en la ruta expandida");
                ComprobarSinTrozo($"ssh_stat.{caso}", secretoOtra, texto, control);
            }
            finally
            {
                otra.Liberar();
            }
        }

        // Los mismos sitios por lotes (rutas): el error de cada entrada va en su campo 'error' del JSON, sin pasar por el tapado
        // del mensaje de la excepción (FiltroTapado.TaparMensaje), así que lo tapa el sitio que lo compone.
        [Theory]
        [InlineData("sin_resultado_170")]
        [InlineData("codigo_vacio_186")]
        [InlineData("formato_menos5_235")]
        [InlineData("tamano_ilegible_255")]
        [InlineData("dueno_ambiguo_263")]
        [InlineData("mas_de_una_linea_276")]
        [InlineData("sin_salto_final_277")]
        [InlineData("enlace_sin_marca_291")]
        [InlineData("enlace_sin_destino_293")]
        [InlineData("destino_sin_enlace_299")]
        public async Task Stat_PorLotesTildeExpandidaConSecretoDeOtraSesion_ErrorDeCadaEntradaTapado(string caso)
        {
            // Arrange
            string home = $"/home/{SecretoOtraComilla}";
            string homeControl = $"/home/{TrozosSecreto.Neutro(SecretoOtraComilla)}";
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(SecretoOtraComilla));
            try
            {
                string texto = await EjecutarStatPorLotesAsync(caso, home);
                string control = await EjecutarStatPorLotesAsync(caso, homeControl);

                // Assert
                using AssertionScope condiciones = new();
                _ = texto.Should().Contain(TapadoSecretos.Marca, $"el sitio {caso} debe tapar el secreto de la otra sesión en la ruta expandida");
                ComprobarSinTrozo($"ssh_stat(lotes).{caso}", SecretoOtraComilla, texto, control);
            }
            finally
            {
                otra.Liberar();
            }
        }

        private static async Task<string> EjecutarStatPorLotesAsync(string caso, string home)
        {
            FabricaFalsa fabrica = new(cmd => ResponderStat(caso, cmd)) { HomeShell = home, HomeLogin = home };
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            SesionShell sesionPropia = gestor.Atar("servidor").Sesion;
            _ = sesionPropia.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoPropio));
            CallToolResult res = await FiltroPrueba.PorElFiltro(() => herramientas.ConsultarMetadatosHerramientaAsync("servidor", rutas: ["~/sub"]));
            return ((TextContentBlock)res.Content[0]).Text;
        }

        // El aviso de ssh_find y ssh_list_dir cuando find sale con 1 cita el final de su stderr: con un secreto de otra sesión
        // abierta partido por una secuencia, un ']' (que cerraría el aviso) y un control, sale tapado, con el ']' y el control
        // escapados; y si el stderr llegó cortado (la primera línea, a medias, se quita), lo dice con '…' delante.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AvisoFind_StderrConSecretoDeOtraSesionCorcheteYControl_TapadoYEscapado(bool isCortado)
        {
            // Arrange
            const string IdMarca = "0123456789abcdef0123456789abcdef";
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes(SecretoPropio));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(SecretoOtraAnidado));
            try
            {
                string primera = isCortado ? "ied ./a" : string.Empty;
                string Registro(string dentro) => $"objetivo.txt\0__NS_FIND_AVISO_{IdMarca}__{primera}\nfind: './{dentro}]\u0007x': Permission denied\0";
                string partido = SecretoOtraAnidado[..9] + "\u001b[0m" + SecretoOtraAnidado[9..];

                // Act
                string texto = ConContexto(propia, () => HerramientasSsh.InterpretarBusquedaNombre(Registro(partido), IdMarca, "objetivo.txt", "/srv", 3, 100, isCruzarMontajes: true, secretos: propia));
                string control = ConContexto(propia, () => HerramientasSsh.InterpretarBusquedaNombre(Registro(TrozosSecreto.Neutro(SecretoOtraAnidado)), IdMarca, "objetivo.txt", "/srv", 3, 100, isCruzarMontajes: true, secretos: propia));

                // Assert
                using AssertionScope condiciones = new();
                _ = texto.Should().StartWith($"objetivo.txt\n\n{HerramientasSsh.InicioAvisoFind}: {(isCortado ? "…" : string.Empty)}find: ").And.EndWith("]");
                _ = texto.Should().Contain(TapadoSecretos.Marca);
                _ = texto.Should().Contain("\\u005D", "el ']' del servidor se escapa: no cierra el aviso").And.NotContain("\u0007", "el control se escapa");
                _ = texto.Should().NotContain("ied ./a", "la primera línea, cortada, no se cita");
                ComprobarSinTrozo("ssh_find.aviso", SecretoOtraAnidado, texto, control);
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }

        // Fuera de una llamada (sin el contexto de la llamada) y con la sesión que recibió el texto ya liberada (un ssh_disconnect a
        // la vez), el aviso de find no puede buscar sus secretos: su error sale entero como la marca, no en claro (falla cerrado,
        // como MensajeFindFallido).
        [Fact]
        public void AvisoFind_FueraDeUnaLlamadaConLaSesionYaLiberada_ElErrorSaleComoLaMarca()
        {
            // Arrange
            const string IdMarca = "0123456789abcdef0123456789abcdef";
            SecretosSesion propia = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes(SecretoOtraAnidado));
            propia.Liberar();
            string registro = $"objetivo.txt\0__NS_FIND_AVISO_{IdMarca}__\nfind: './{SecretoOtraAnidado}': Permission denied\0";

            // Act
            string texto = HerramientasSsh.InterpretarBusquedaNombre(registro, IdMarca, "objetivo.txt", "/srv", 3, 100, isCruzarMontajes: true, secretos: propia);

            // Assert
            _ = texto.Should().Be($"objetivo.txt\n\n{HerramientasSsh.InicioAvisoFind}: {TapadoSecretos.Marca}]");
        }

        // ssh_list_dir (:87) y ssh_find (:339) con '~' expandida cuando no hay resultados: la ruta expandida proviene del servidor
        // y se cita escapada y tapada con todas las sesiones abiertas.
        [Theory]
        [InlineData("list_dir", SecretoOtraAnidado)]
        [InlineData("list_dir", SecretoOtraComilla)]
        [InlineData("find", SecretoOtraAnidado)]
        [InlineData("find", SecretoOtraComilla)]
        public async Task ListDirYFind_TildeExpandidaSinResultadosConSecretoDeOtraSesion_Tapados(string herramienta, string secretoOtra)
        {
            // Arrange
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(secretoOtra));
            try
            {
                string home = $"/home/{secretoOtra}";
                string homeControl = $"/home/{TrozosSecreto.Neutro(secretoOtra)}";

                string texto = await EjecutarListadoVacioConTildeAsync(herramienta, home);
                string control = await EjecutarListadoVacioConTildeAsync(herramienta, homeControl);

                // Assert
                using AssertionScope condiciones = new();
                _ = texto.Should().Contain(TapadoSecretos.Marca);
                ComprobarSinTrozo($"{herramienta}.vacio", secretoOtra, texto, control);
            }
            finally
            {
                otra.Liberar();
            }
        }

        // Peticion.CitarEnJson (los 9 sitios) y Peticion.TaparConLaSesion (los 2 sitios: aviso final y resultado de transferencia):
        // todo campo que viaja a JSON (ControlComando, ResultadoEstado, ResumenTransferencia, InformeGuardado salvo VistaPrevia)
        // se tapa con todas las sesiones abiertas, tanto si la sesión propia tiene un secreto prefijo como si tiene 0 secretos.
        // Excepción de diseño comprobada en el mismo escenario: Peticion.Citar (VistaPrevia) y CallToolResult de salida tal cual
        // solo tapan con los secretos de su propia sesión.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Peticion_CitarEnJsonYTaparConLaSesion_TapanConTodasLasAbiertasYRespetanExcepcionDeVistaPrevia(bool isPropiaConSecreto)
        {
            // Arrange
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            if (isPropiaConSecreto)
                _ = propia.Registrar(Encoding.UTF8.GetBytes(SecretoPropio));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(SecretoOtraAnidado));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(SecretoOtraJson));
            _ = otra.Registrar(Encoding.UTF8.GetBytes("SecRetoControl99"));

            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("ok\n", 0));
            RegistroPeticiones registro = new(opciones, TimeProvider.System);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), registro, opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            DestinoSsh destino = DestinoSsh.Resuelto("ana", "127.0.0.1", 22, null, null);
            try
            {
                // 1) Transferencia en curso (4 sitios de CitarEnJson en HerramientasSsh.ESTADO.cs:120,121,132,133) + finalizada
                //    (TryFinalizarConTexto -> TaparConLaSesion, Peticion.cs:529).
                EstadoTransferencia estadoTr = new("ssh_upload_file", $"/local/{SecretoOtraAnidado}", $"/remoto/{SecretoOtraJson}", TimeProvider.System)
                {
                    Verificacion = "sha256 ok Sec\tRetoControl99"
                };
                estadoTr.FijarResultado($"subiendo {SecretoOtraAnidado}");
                Peticion peticionTr = new(destino, "subida", TimeSpan.FromSeconds(10), 1024, TimeProvider.System) { Herramienta = "ssh_upload_file", Transferencia = estadoTr };
                peticionTr.UsarSecretosSesion(propia, isTaparEnLaSalida: false);
                registro.Registrar(peticionTr);
                ResultadoEstado estadoEnCurso = ConContexto(propia, () => herramientas.Estado("ana@127.0.0.1"));
                string jsonEnCurso = JsonSerializer.Serialize(estadoEnCurso, ContextoJsonNativeSsh.OpcionesHerramientas);

                _ = peticionTr.TryFinalizarConTexto(EstadoPeticionEnum.Error, 1, $"fallo final {SecretoOtraAnidado} y Sec\u001b[0mRetoControl99", aviso: null);
                ResultadoEstado estadoFinalTr = ConContexto(propia, () => herramientas.Estado("ana@127.0.0.1"));
                string jsonFinalTr = JsonSerializer.Serialize(estadoFinalTr, ContextoJsonNativeSsh.OpcionesHerramientas);

                // 2) Aviso en curso (Peticion.cs:290), aviso final (TaparAviso -> TaparConLaSesion), InformeParaCitar (Archivo,
                //    Error, MotivoSinVistaPrevia -> CitarEnJson; VistaPrevia -> Citar) y DetectarAvisoAntipatron (COMUN.cs:354).
                Peticion peticionCmd = new(destino, $"cat /srv/{SecretoOtraAnidado}/a.txt", TimeSpan.FromSeconds(10), 4096, TimeProvider.System, marcaGuardado: Guid.NewGuid());
                peticionCmd.UsarSecretosSesion(propia, isTaparEnLaSalida: false);
                peticionCmd.FijarAvisoEnCurso(() => $"en curso {SecretoOtraJson}");
                string? avisoEnCurso = ConContexto(propia, () => peticionCmd.Aviso);

                // Simulamos un informe con Archivo, VistaPrevia, Error y MotivoSinVistaPrevia conteniendo el secreto de la otra sesión.
                FieldInfo? campoInforme = typeof(FiltroMarcasGuardado).GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
                    .FirstOrDefault(static f => f.FieldType == typeof(InformeGuardado));
                _ = campoInforme.Should().NotBeNull();
                campoInforme!.SetValue(peticionCmd.FiltroGuardado!, new InformeGuardado(
                    Archivo: $"/tmp/{SecretoOtraAnidado}.out",
                    Lineas: 2,
                    Bytes: 128,
                    VistaPrevia: $"vista tal cual {SecretoOtraAnidado}",
                    Error: $"err {SecretoOtraJson}")
                {
                    MotivoSinVistaPrevia = $"motivo Sec\tRetoControl99"
                });

                InformeGuardado? informeCitado = ConContexto(propia, () => peticionCmd.InformeParaCitar());
                _ = peticionCmd.TryFinalizar(EstadoPeticionEnum.Error, 1, $"aviso final {SecretoOtraAnidado} Sec\tRetoControl99");
                string? avisoFinal = peticionCmd.Aviso;

                // DetectarAvisoAntipatron sobre Peticion.CitarEnJson (COMUN.cs:354): pasamos un comando con un patrón conocido que
                // cite la ruta o verificamos directamente Peticion.CitarEnJson.
                string citadoJsonDirecto = ConContexto(propia, () => Peticion.CitarEnJson($"cmd {SecretoOtraAnidado} {SecretoOtraJson} Sec\tRetoControl99", propia));
                string citadoTalCual = ConContexto(propia, () => Peticion.Citar($"salida tal cual {SecretoOtraAnidado}", propia));

                // 3) Excepción de diseño en FiltroTapado.Tapar (CallToolResult de salida tal cual de un comando):
                CallToolResult salidaCruda = await FiltroPrueba.PorElFiltro(() =>
                {
                    ContextoTapado.Anotar(propia);
                    return Task.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = $"stdout {SecretoOtraAnidado}" }] });
                });
                string textoSalidaCruda = ((TextContentBlock)salidaCruda.Content[0]).Text;

                // Assert
                using AssertionScope condiciones = new();
                ComprobarSinTrozo("ssh_status.transferencia(enCurso).anidado", SecretoOtraAnidado, jsonEnCurso, "{}");
                ComprobarSinTrozo("ssh_status.transferencia(enCurso).json", SecretoOtraJson, jsonEnCurso, "{}");
                ComprobarSinTrozo("ssh_status.transferencia(enCurso).control", "SecRetoControl99", jsonEnCurso, "{}");
                ComprobarSinTrozo("ssh_status.transferencia(final).anidado", SecretoOtraAnidado, jsonFinalTr, "{}");
                ComprobarSinTrozo("ssh_status.transferencia(final).control", "SecRetoControl99", jsonFinalTr, "{}");
                ComprobarSinTrozo("Peticion.AvisoEnCurso", SecretoOtraJson, avisoEnCurso ?? string.Empty, "en curso ~~~~~~~~~~~~");
                ComprobarSinTrozo("Peticion.TaparAviso", SecretoOtraAnidado, avisoFinal ?? string.Empty, "aviso final ~~~~~~~~~~~~~~~~~~~~");
                ComprobarSinTrozo("Peticion.TaparAviso.control", "SecRetoControl99", avisoFinal ?? string.Empty, "aviso final ~~~~~~~~~~~~~~~~");
                ComprobarSinTrozo("InformeParaCitar.Archivo", SecretoOtraAnidado, informeCitado!.Archivo ?? string.Empty, "/tmp/~~~~~~~~~~~~~~~~~~~~.out");
                ComprobarSinTrozo("InformeParaCitar.Error", SecretoOtraJson, informeCitado.Error ?? string.Empty, "err ~~~~~~~~~~~~");
                ComprobarSinTrozo("InformeParaCitar.MotivoSinVistaPrevia", "SecRetoControl99", informeCitado.MotivoSinVistaPrevia ?? string.Empty, "motivo ~~~~~~~~~~~~~~~~");
                ComprobarSinTrozo("Peticion.CitarEnJson", SecretoOtraAnidado, citadoJsonDirecto, "cmd ~~~~~~~~~~~~~~~~~~~~");

                // Excepción de diseño: salida tal cual / VistaPrevia solo se tapa con los secretos de la sesión propia.
                if (!isPropiaConSecreto)
                {
                    _ = informeCitado.VistaPrevia.Should().Be($"vista tal cual {SecretoOtraAnidado}", "excepción de diseño: VistaPrevia (Peticion.Citar) no tapa secretos exclusivos de otra sesión");
                    _ = citadoTalCual.Should().Be($"salida tal cual {SecretoOtraAnidado}", "excepción de diseño: Peticion.Citar solo tapa con la sesión propia");
                    _ = textoSalidaCruda.Should().Be($"stdout {SecretoOtraAnidado}", "excepción de diseño: CallToolResult tal cual de un comando solo tapa con su sesión");
                }

                peticionTr.Salida.Liberar();
                peticionCmd.Salida.Liberar();
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }

        private static async Task<(string Texto, string Control)> EjecutarStatConTildeAsync(string caso, string home, string homeControl)
        {
            string texto = await EjecutarStatUnaVezAsync(caso, home);
            string control = await EjecutarStatUnaVezAsync(caso, homeControl);
            return (texto, control);
        }

        private static async Task<string> EjecutarStatUnaVezAsync(string caso, string home)
        {
            FabricaFalsa fabrica = new(cmd => ResponderStat(caso, cmd)) { HomeShell = home, HomeLogin = home };
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            // Registrar el secreto prefijo en la sesión propia para probar también la interacción de secretos anidados.
            SesionShell sesionPropia = gestor.Atar("servidor").Sesion;
            _ = sesionPropia.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoPropio));

            if (caso is "no_existe_json" or "exito_json")
            {
                CallToolResult res = await FiltroPrueba.PorElFiltro(() => herramientas.ConsultarMetadatosHerramientaAsync("servidor", "~/sub"));
                return ((TextContentBlock)res.Content[0]).Text;
            }

            Exception? ex = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(() => herramientas.ConsultarMetadatosHerramientaAsync("servidor", "~/sub")));
            _ = ex.Should().BeOfType<NativeSshException>($"el caso {caso} debe producir un error en ssh_stat");
            return ex.Message;
        }

        private static RespuestaFalsa ResponderStat(string caso, string comando) =>
            FabricaFalsa.IdBloqueHome(comando) is not null || !MetadatosFalsos.IsScript(comando)
                ? new RespuestaFalsa(string.Empty, 0)
                : caso == "canal_falla_156"
                ? new RespuestaFalsa(string.Empty, 2)
                : caso == "sin_resultado_170"
                ? new RespuestaFalsa("salida sin marcas\n", 0, IsSinMarcaLectura: true)
                : MetadatosFalsos.Responder(comando, _ => caso switch
                {
                    "codigo_vacio_186" => ("", 1),
                    "formato_menos5_235" => ("solo|tres|partes\n", 0),
                    "tamano_ilegible_255" => ("archivo regular|no_num|644|2026-10-05 01:00:00|ana:devs:\n", 0),
                    "dueno_ambiguo_263" => ("archivo regular|12|644|2026-10-05 01:00:00|a:b:c:\n", 0),
                    "mas_de_una_linea_276" => ("archivo regular|12|644|2026-10-05 01:00:00|ana:devs:\nextra\n", 0),
                    "sin_salto_final_277" => ("archivo regular|12|644|2026-10-05 01:00:00|ana:devs:", 0),
                    "enlace_sin_marca_291" => ("enlace simbólico|12|777|2026-10-05 01:00:00|ana:devs:\n", 0),
                    "enlace_sin_destino_293" => ("enlace simbólico|12|777|2026-10-05 01:00:00|ana:devs:\n{SINDESTINO}err\n", 0),
                    "destino_sin_enlace_299" => ("archivo regular|12|644|2026-10-05 01:00:00|ana:devs:\n{DESTINO}/etc/x\n", 0),
                    "no_existe_json" => ("NO_EXISTE\n", 0),
                    _ => ("archivo regular|12|644|2026-10-05 01:00:00|ana:devs:\n", 0)
                });

        private static async Task<string> EjecutarListadoVacioConTildeAsync(string herramienta, string home)
        {
            FabricaFalsa fabrica = new(cmd => FabricaFalsa.IdBloqueHome(cmd) is not null ? new RespuestaFalsa(string.Empty, 0) : new RespuestaFalsa(string.Empty, 0))
            {
                HomeShell = home,
                HomeLogin = home
            };
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            SesionShell sesionPropia = gestor.Atar("servidor").Sesion;
            _ = sesionPropia.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoPropio));

            CallToolResult res = await FiltroPrueba.PorElFiltro(async () => new CallToolResult
            {
                Content = [new TextContentBlock { Text = herramienta == "list_dir" ? await herramientas.ListarDirectoriosAsync("servidor", "~/vacio") : await herramientas.BuscarPorNombreAsync("servidor", "nada", "~/dir") }]
            });
            return ((TextContentBlock)res.Content[0]).Text;
        }

        private static void ComprobarSinTrozo(string que, string secreto, string texto, string control)
        {
            string log = PorElLog(texto);
            string logControl = PorElLog(control);
            string json = JsonSerializer.Serialize(secreto, ContextoJsonNativeSsh.OpcionesHerramientas)[1..^1];
            foreach (string forma in new[] { secreto, EscapeControles.Escapar(secreto), json })
            {
                if (forma.Length < 4)
                    continue;
                TrozosSecreto.NingunoDeMasQueEnElControl(texto, control, forma, $"{que}: texto");
                TrozosSecreto.NingunoDeMasQueEnElControl(log, logControl, forma, $"{que}: log");
            }
        }

        private static string PorElLog(string texto)
        {
            Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            proveedor.CreateLogger("ModelContextProtocol.Server.McpServer").Log(LogLevel.Error, default, "\"ssh_x\" threw an unhandled exception.", new NativeSshException(texto), static (estado, _) => estado);
            return string.Join("\n", captura.Lineas);
        }

        private static T ConContexto<T>(SecretosSesion sesion, Func<T> accion)
        {
            ContextoTapado? antes = ContextoTapado.Actual;
            ContextoTapado.Actual = new ContextoTapado();
            try
            {
                ContextoTapado.Anotar(sesion);
                return accion();
            }
            finally
            {
                ContextoTapado.Actual = antes;
            }
        }

        private sealed class Captura : ILoggerProvider
        {
            public List<string> Lineas { get; } = [];
            public ILogger CreateLogger(string categoryName) => new Registrador(Lineas);
            public void Dispose() { }

            private sealed class Registrador(List<string> lineas) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lineas.Add(formatter(state, exception));
                    if (exception is not null)
                        lineas.Add(exception.ToString());
                }
            }
        }
    }
}
