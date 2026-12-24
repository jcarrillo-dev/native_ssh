using System.Linq;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Exec;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        // Con la pregunta ya dada (ssh_output, como hace el modelo antes de enviar), la respuesta de ssh_input es lo que llegó
        // tras el envío: empieza en lo que aún no dio ninguna respuesta (ContinuidadSalidaTests, el caso en que no se dio).
        [Fact]
        public async Task Input_DevuelveLaSalidaPosteriorAlEnvio()
        {
            // Arrange
            ResultadoComando pregunta = await _herramientas.EjecutarAsync("servidor", "pregunta", esperarSegundos: 0).ComoComando();
            // La pregunta entera desde 0 (la respuesta de ssh_exec pudo dar ya parte de ella; el bash falso da trozos de 7 bytes).
            // Leída así también cuenta como dada, así que la respuesta de ssh_input sigue empezando detrás de ella.
            await EsperasPrueba.EsperarSalidaAsync(_gestor, pregunta.Id, "¿Nombre? ");
            _ = (await _herramientas.LeerSalidaAsync(pregunta.Id, desdeByte: 0).ComoComando()).Salida.Should().Be("¿Nombre? ");

            // Act
            ResultadoComando respuesta = await _herramientas.EnviarEntradaAsync(pregunta.Id, "ana", esperarSegundos: 5).ComoComando();

            // Assert
            _ = respuesta.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = respuesta.Salida.Should().Be("recibido:ana\n");
        }

        // La puerta de ssh_input es la marca de inicio del comando: con el comando ya escrito en el shell pero sin ella (no consta
        // que el shell lo empezara: lo tecleado podría llegar a una línea del protocolo o al prompt), la entrada se rechaza sin
        // escribir nada en el shell, y el error lo dice.
        [Fact]
        public async Task Input_ConElComandoEnviadoSinMarcaDeInicio_NoEnviaNada()
        {
            // Arrange
            ResultadoComando comando = await _herramientas.EjecutarAsync("servidor", "sin_inicio", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(comando.Id).IsComandoEnviado);
            int escriturasAntes = _fabrica.Ultima!.EscriturasRecibidas;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.EnviarEntradaAsync(comando.Id, "NO_DEBE_LLEGAR", esperarSegundos: 0).ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("pero el shell aún no ha confirmado que lo empezó");
            _ = _fabrica.Ultima.EscriturasRecibidas.Should().Be(escriturasAntes, "no se escribió nada en el shell");
            _ = _gestor.BuscarPeticion(comando.Id).IsInicioVisto.Should().BeFalse();
        }

        [Fact]
        public async Task Input_EnComandoTerminado_Lanza()
        {
            // Arrange
            ResultadoComando terminado = await _herramientas.EjecutarAsync("servidor", "hola").ComoComando();

            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.EnviarEntradaAsync(terminado.Id, "x").ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Be($"No se envió la entrada: el comando {terminado.Id} ya terminó (estado Completado).");
        }

        // Un comando encolado tras otro todavía no admite entrada: el error lo dice así, no que el comando no la admita.
        [Fact]
        public async Task Input_EnComandoEncolado_DiceQueSigueEncolado()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            ResultadoComando encolado = await _herramientas.EjecutarAsync("servidor", "pregunta", esperarSegundos: 0).ComoComando();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.EnviarEntradaAsync(encolado.Id, "x").ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = encolado.Estado.Should().Be(EstadoPeticionEnum.Encolado);
            _ = error.Message.Should().Be($"No se envió la entrada: el comando {encolado.Id} sigue encolado, esperando su turno en el shell de ana@servidor:22. Envíala cuando esté en ejecución (ssh_status).");
        }

        // Mientras el shell se abre (la conexión, o la apertura del canal del shell, retenidas) la petición ya está en
        // ejecución pero el comando aún no se ha enviado y la sesión rechaza la entrada: el error dice que el shell se está
        // abriendo y que se reintente cuando ssh_status lo muestre activo, no una lista de causas que no la incluye.
        // Con el shell ya abierto, la misma entrada llega.
        [Theory]
        [InlineData("conexion")]
        [InlineData("apertura_shell")]
        public async Task Input_MientrasElShellSeAbre_DiceQueSeEstaAbriendo(string fase)
        {
            // Arrange
            using SemaphoreSlim bloqueo = new(0);
            bool isConexion = fase == "conexion";
            if (isConexion)
                _fabrica.BloqueoConexion = bloqueo;
            else
                _fabrica.BloqueoAperturaShell = bloqueo;
            ResultadoComando comando = await _herramientas.EjecutarAsync("servidor", "pregunta", esperarSegundos: 0).ComoComando();
            Peticion peticion = _gestor.BuscarPeticion(comando.Id);
            await EsperasPrueba.EsperarHastaAsync(() => isConexion ? _fabrica.ConexionesRetenidas == 1 : _fabrica.Ultima?.AperturasShellRetenidas == 1);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.EnviarEntradaAsync(comando.Id, "x", esperarSegundos: 0).ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;
            ResultadoEstado estado = _herramientas.Estado("servidor");
            _ = bloqueo.Release();
            // La pregunta, ya en la salida del comando (el falso apunta el comando antes de escribirla), y dada con ssh_output,
            // como hace el modelo antes de enviar: la respuesta de ssh_input empieza en lo que aún no dio ninguna respuesta, y
            // sin darla antes ocuparía los 16 bytes de MaxBytesPorRespuesta.
            await EsperasPrueba.EsperarHastaAsync(() => _herramientas.Estado("servidor").Sesiones[0].IsShellActivo && _fabrica.Ultima!.Comandos.Any(c => c.Contains("pregunta", StringComparison.Ordinal)) && peticion.Salida.Longitud > 0);
            _ = await _herramientas.LeerSalidaAsync(comando.Id).ComoComando();
            ResultadoComando reintento = await _herramientas.EnviarEntradaAsync(comando.Id, "x", esperarSegundos: 5).ComoComando();

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = estado.Sesiones.Should().ContainSingle().Which.IsShellActivo.Should().BeFalse();
            _ = error.Message.Should().Be($"No se envió la entrada al comando {comando.Id}, que sigue en ejecución: el shell de ana@servidor:22 todavía se está abriendo (conexión, inicio de sesión o inicialización del shell) y el comando aún no se le ha enviado. Reintenta en unos segundos (ssh_status muestra isShellActivo=true en cuanto el canal está abierto, aunque la inicialización puede tardar algo más); si sigue fallando, comprueba su estado con ssh_output o ssh_status.");
            _ = reintento.Salida.Should().Contain("recibido:x");
        }

        // Con el canal del shell ya abierto pero el inicio de sesión todavía en curso (aquí tarda 1,5 s), la sesión sigue
        // rechazando la entrada: ssh_status muestra el shell activo, así que el error no dice que no lo esté, sino que aún se
        // está inicializando: con la señal de la sesión (el comando no se ha enviado) es la única causa (antes
        // daba dos posibles, la otra un fallo de la escritura, que no rechaza sino que lanza su
        // propio error).
        [Fact]
        public async Task Input_ConElCanalAbiertoYLaInicializacionEnCurso_DiceQueAunSePuedeEstarInicializando()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion, login: LoginFalsoEnum.LentoConReadline, retrasoLogin: TimeSpan.FromSeconds(1.5));
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            ResultadoComando comando = await herramientas.EjecutarAsync("servidor", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => herramientas.Estado("servidor").Sesiones is [{ IsShellActivo: true }]);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EnviarEntradaAsync(comando.Id, "x", esperarSegundos: 0).ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima!.Comandos.Any(c => c.Contains("pregunta", StringComparison.Ordinal)), TimeSpan.FromSeconds(10));
            ResultadoComando reintento = await herramientas.EnviarEntradaAsync(comando.Id, "x", esperarSegundos: 5).ComoComando();

            // Assert
            _ = error.Message.Should().Be($"No se envió la entrada al comando {comando.Id}, que sigue en ejecución: el shell de ana@servidor:22 tiene el canal abierto, pero aún se está inicializando (primer comando del destino, tras ssh_reset_shell o con un inicio de sesión lento) y el comando todavía no se le ha enviado. Reintenta en unos segundos (ssh_status muestra isShellActivo=true en cuanto el canal está abierto, aunque la inicialización puede tardar algo más); si sigue fallando, comprueba su estado con ssh_output o ssh_status.");
            _ = reintento.Salida.Should().Contain("recibido:x");
        }

        // Durante la interrupción de un comando en ejecución (aquí, uno que ignora el Ctrl+C, así que la interrupción dura
        // hasta EsperaTrasCtrlC y el cierre del canal) el shell rechaza la entrada: si se pidió cancelarlo, el error dice que
        // se está cancelando; si lo interrumpe su timeout, da las causas posibles. Nunca que el comando no admite entrada.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Input_DuranteLaInterrupcion_DiceQueSeEstaInterrumpiendo(bool isCancelado)
        {
            // Arrange
            ResultadoComando comando = await _herramientas.EjecutarAsync("servidor", "ignora_ctrlc", timeoutSegundos: isCancelado ? 300 : 1, esperarSegundos: 0).ComoComando();
            Peticion peticion = _gestor.BuscarPeticion(comando.Id);
            await EsperasPrueba.EsperarHastaAsync(() => peticion.Salida.Longitud > 0);
            if (isCancelado)
                _ = peticion.SolicitarCancelacion();

            // Act: reintenta hasta que la interrupción empiece (antes, la entrada se acepta).
            Exception? error = null;
            for (int intento = 0; intento < 100 && error is null; intento++)
            {
                error = await Record.ExceptionAsync(() => _herramientas.EnviarEntradaAsync(comando.Id, "x", enter: false, esperarSegundos: 0).ComoComando());
                if (error is null)
                    await Task.Delay(20);
            }

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            _ = error!.Message.Should().NotContain("no admite entrada:");
            _ = error.Message.Should().StartWith(isCancelado
                ? $"No se envió la entrada: el comando {comando.Id} se está cancelando"
                : $"No se envió la entrada al comando {comando.Id}, que sigue en ejecución: el shell no la admitió en este momento (se está interrumpiendo por su timeout");
        }

        // Con la señal de la sesión (Peticion.IsComandoEnviado, leída antes de intentar el envío) el rechazo da una sola
        // causa: sin el comando enviado, el shell se está abriendo o inicializando; con él enviado y el shell inactivo, su
        // canal se cerró después; con él enviado y el canal abierto, la interrupción o el cierre en curso. Nunca un fallo de
        // la escritura, que no rechaza la entrada sino que da su propio error (SesionShell.DescribirEntradaFallida).
        [Theory]
        [InlineData(false, "Inactivo", "todavía se está abriendo (conexión, inicio de sesión o inicialización del shell) y el comando aún no se le ha enviado.")]
        [InlineData(false, "ActivoConElComando", "tiene el canal abierto, pero aún se está inicializando")]
        [InlineData(false, "InicializadoConElComando", "el shell de ana@servidor:22 ya está abierto e inicializado, pero el comando acaba de empezar y todavía no se le ha enviado")]
        [InlineData(true, "InicializadoConElComando", "el shell no la admitió en este momento (se está interrumpiendo por su timeout, la sesión se está cerrando con ssh_disconnect o ya no es el comando que ocupa el shell)")]
        [InlineData(true, "Inactivo", "se acaba de cerrar o se perdió la conexión después de enviarle el comando: el comando terminará como shell perdido")]
        [InlineData(true, "ActivoConElComando", "el shell no la admitió en este momento (se está interrumpiendo por su timeout, la sesión se está cerrando con ssh_disconnect o ya no es el comando que ocupa el shell)")]
        [InlineData(false, "Indeterminado", "todavía no se le ha enviado al shell de ana@servidor:22 (acaba de empezar, o se está interrumpiendo por su timeout o cerrando la sesión antes de enviarlo)")]
        [InlineData(true, "Indeterminado", "el shell no la admitió en este momento (se está interrumpiendo por su timeout, la sesión se está cerrando con ssh_disconnect o ya no es el comando que ocupa el shell)")]
        public void MensajeEntradaNoEnviada_EnEjecucion_UnaSolaCausaSegunLaSenalDeLaSesion(bool isEnviado, string shell, string esperado)
        {
            // Arrange
            _ = DestinoSsh.TryParse("ana@servidor", "ana", out DestinoSsh destino);
            Peticion peticion = new(destino, "pregunta", TimeSpan.FromSeconds(30), 1024, TimeProvider.System);
            _ = peticion.TryMarcarEjecutando();
            if (isEnviado)
            {
                peticion.MarcarComandoEnviado();
                peticion.MarcarInicioVisto();
            }

            // Act
            string mensaje = HerramientasSsh.MensajeEntradaNoEnviada(peticion, Enum.Parse<ShellEntradaEnum>(shell), isEnviado, isInicioVisto: isEnviado);

            // Assert
            _ = mensaje.Should().Contain(esperado).And.NotContain("falló la escritura").And.NotContain("causas posibles");
        }

        // Enviado al shell pero sin su marca de inicio (la puerta de ssh_input): el rechazo dice que el shell aún no confirmó que
        // lo empezó, con cualquier estado del shell abierto.
        [Theory]
        [InlineData("InicializadoConElComando")]
        [InlineData("ActivoConElComando")]
        [InlineData("Indeterminado")]
        public void MensajeEntradaNoEnviada_EnviadoSinMarcaDeInicio_DiceQueAunNoConstaQueEmpezo(string shell)
        {
            // Arrange
            _ = DestinoSsh.TryParse("ana@servidor", "ana", out DestinoSsh destino);
            Peticion peticion = new(destino, "pregunta", TimeSpan.FromSeconds(30), 1024, TimeProvider.System);
            _ = peticion.TryMarcarEjecutando();
            peticion.MarcarComandoEnviado();

            // Act
            string mensaje = HerramientasSsh.MensajeEntradaNoEnviada(peticion, Enum.Parse<ShellEntradaEnum>(shell), isComandoEnviado: true, isInicioVisto: false);

            // Assert
            _ = mensaje.Should().Contain("ya se envió al shell de ana@servidor:22, pero el shell aún no ha confirmado que lo empezó").And.NotContain("falló la escritura");
        }

        // La causa es la que constaba al intentarlo: aunque la marca de inicio llegue justo después del rechazo (la petición ya
        // la tiene al componer el texto), se sigue diciendo que no constaba, no las causas generales.
        [Fact]
        public void MensajeEntradaNoEnviada_MarcaDeInicioLlegadaTrasElIntento_DiceLoQueConstabaAlIntentarlo()
        {
            // Arrange
            _ = DestinoSsh.TryParse("ana@servidor", "ana", out DestinoSsh destino);
            Peticion peticion = new(destino, "pregunta", TimeSpan.FromSeconds(30), 1024, TimeProvider.System);
            _ = peticion.TryMarcarEjecutando();
            peticion.MarcarComandoEnviado();
            peticion.MarcarInicioVisto();

            // Act
            string mensaje = HerramientasSsh.MensajeEntradaNoEnviada(peticion, ShellEntradaEnum.InicializadoConElComando, isComandoEnviado: true, isInicioVisto: false);

            // Assert
            _ = mensaje.Should().Contain("pero el shell aún no ha confirmado que lo empezó").And.NotContain("ya no es el comando que ocupa el shell");
        }

        // El shell respondió con la marca de inicio y un código: el comando no se va a ejecutar. El rechazo no manda reintentar.
        [Theory]
        [InlineData("InicializadoConElComando")]
        [InlineData("Indeterminado")]
        public void MensajeEntradaNoEnviada_InicioRechazadoPorElShell_NoMandaReintentar(string shell)
        {
            // Arrange
            _ = DestinoSsh.TryParse("ana@servidor", "ana", out DestinoSsh destino);
            Peticion peticion = new(destino, "pregunta", TimeSpan.FromSeconds(30), 1024, TimeProvider.System);
            _ = peticion.TryMarcarEjecutando();
            peticion.MarcarComandoEnviado();
            peticion.MarcarInicioRechazado();

            // Act
            string mensaje = HerramientasSsh.MensajeEntradaNoEnviada(peticion, Enum.Parse<ShellEntradaEnum>(shell), isComandoEnviado: true, isInicioVisto: false);

            // Assert
            _ = mensaje.Should().Be($"No se envió la entrada: el shell de ana@servidor:22 respondió que no va a ejecutar el comando {peticion.IdTexto} (no llegó a empezar: termina enseguida con la causa) y ya no admitirá entrada. No reintentes: mira cómo terminó con ssh_output.");
            _ = mensaje.Should().NotContain("Reintenta");
        }

        // Fallo cerrado de coherencia: secreto=true con 'texto' en blanco y sin apartado (el texto
        // se perdió por el camino) no envía "" como secreto, y un apartado sin secreto=true tampoco se envía.
        [Fact]
        public async Task Input_SecretoEnBlancoSinApartado_NoEnviaNada()
        {
            // Arrange
            ResultadoComando pregunta = await _herramientas.EjecutarAsync("servidor", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(pregunta.Id).Salida.Longitud > 0);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.EnviarEntradaAsync(pregunta.Id, "", esperarSegundos: 0, secreto: true).ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(FiltroSecretos.MensajeSinApartar);
            _ = _gestor.BuscarPeticion(pregunta.Id).Estado.Should().Be(EstadoPeticionEnum.Ejecutando);
        }

        [Fact]
        public async Task Input_ApartadoSinSecreto_NoEnviaNada()
        {
            // Arrange
            ResultadoComando pregunta = await _herramientas.EjecutarAsync("servidor", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(pregunta.Id).Salida.Longitud > 0);
            SecretoRetenido? retenido = SecretosEntrantes.Extraer(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"ssh_input\",\"arguments\":{\"id\":\"a\",\"texto\":\"QZSECRETO\",\"secreto\":true}}}"));
            SecretoApartado apartado = new SecretosEntrantes().Tomar(new Dictionary<string, object?> { [SecretosEntrantes.ClaveItems] = retenido }, new RequestId(3))!;
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(3), Method = "tools/call" }, new CallToolRequestParams { Name = "ssh_input" });
            contexto.Items[FiltroSecretos.ClaveItems] = apartado;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.EnviarEntradaAsync(pregunta.Id, "", esperarSegundos: 0, secreto: false, contexto: contexto).ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(HerramientasSsh.MensajeApartadoSinSecreto);
            _ = _gestor.BuscarPeticion(pregunta.Id).Estado.Should().Be(EstadoPeticionEnum.Ejecutando);
        }

        // ssh_input reclama el texto apartado antes de usarlo: una petición con el mismo id que llegue después (SecretosEntrantes)
        // ya no lo anula, porque ya pudo enviarse. Uno anulado antes (llegó otra con el mismo id) no se envía.
        [Fact]
        public async Task Input_ApartadoReclamado_YaNoSeAnula_YUnoAnuladoAntesNoSeEnvia()
        {
            // Arrange
            ResultadoComando pregunta = await _herramientas.EjecutarAsync("servidor", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(pregunta.Id).Salida.Longitud > 0);
            static (SecretoApartado Apartado, RequestContext<CallToolRequestParams> Contexto) Llamada(int id)
            {
                SecretoRetenido? retenido = SecretosEntrantes.Extraer(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"tools/call\",\"params\":{\"name\":\"ssh_input\",\"arguments\":{\"id\":\"a\",\"texto\":\"QZSECRETO\",\"secreto\":true}}}"));
                SecretoApartado apartado = new SecretosEntrantes().Tomar(new Dictionary<string, object?> { [SecretosEntrantes.ClaveItems] = retenido }, new RequestId(id))!;
                RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(id), Method = "tools/call" }, new CallToolRequestParams { Name = "ssh_input" });
                contexto.Items[FiltroSecretos.ClaveItems] = apartado;
                return (apartado, contexto);
            }

            (SecretoApartado anulado, RequestContext<CallToolRequestParams> contextoAnulado) = Llamada(4);
            anulado.Anular(SecretosEntrantes.MensajeIdRepetido);
            (SecretoApartado usado, RequestContext<CallToolRequestParams> contextoUsado) = Llamada(5);

            // Act
            NativeSshException rechazo = (await FluentActions.Awaiting(() => _herramientas.EnviarEntradaAsync(pregunta.Id, "", esperarSegundos: 0, secreto: true, contexto: contextoAnulado).ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;
            Exception? envio = await Record.ExceptionAsync(() => _herramientas.EnviarEntradaAsync(pregunta.Id, "", esperarSegundos: 0, secreto: true, contexto: contextoUsado).ComoComando());
            usado.Anular(SecretosEntrantes.MensajeIdRepetido);

            // Assert
            _ = rechazo.Message.Should().Be(SecretosEntrantes.MensajeIdRepetido);
            _ = envio.Should().BeNull();
            _ = usado.Rechazo.Should().BeNull("la herramienta ya lo había reclamado: su texto se envió");
        }

        // Un secreto cuya entrada no se acepta (aquí, el comando sigue encolado) no se envió, así que no tiene eco que tapar: su
        // copia para enmascarar no se queda en la salida de la petición (antes vivía hasta que el comando terminaba).
        [Fact]
        public async Task Input_SecretoNoAceptado_NoQuedaRegistrado()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            ResultadoComando encolado = await _herramientas.EjecutarAsync("servidor", "pregunta", esperarSegundos: 0).ComoComando();

            // Act
            _ = await FluentActions.Awaiting(() => _herramientas.EnviarEntradaAsync(encolado.Id, "QZSECRETO", esperarSegundos: 0, secreto: true).ComoComando()).Should().ThrowAsync<NativeSshException>();

            // Assert
            _ = _gestor.BuscarPeticion(encolado.Id).Salida.SecretosRegistrados.Should().Be(0);
            _ = _gestor.BuscarPeticion(encolado.Id).SecretosSesion!.Guardados.Should().Be(0, "tampoco en la sesión: no se envió");
        }

        // Si el envío falla a mitad (la escritura lanza), parte del secreto puede haber llegado al proceso y tener eco: el
        // registro se queda en la sesión para taparlo (uno de 4 bytes o más va solo a la sesión, no a la salida del comando,
        // que lo tapa con ella) y se pone a cero al cerrar la sesión.
        [Fact]
        public async Task Input_SecretoCuyoEnvioFallaAMitad_SigueRegistrado()
        {
            // Arrange
            ResultadoComando pregunta = await _herramientas.EjecutarAsync("servidor", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(pregunta.Id).Salida.Longitud > 0);
            _fabrica.Ultima!.CanalActual!.RechazarEscrituras();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.EnviarEntradaAsync(pregunta.Id, "QZSECRETO", esperarSegundos: 0, secreto: true).ComoComando()).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("parte de la entrada");
            _ = _gestor.BuscarPeticion(pregunta.Id).SecretosSesion!.Guardados.Should().Be(1);
            _ = _gestor.BuscarPeticion(pregunta.Id).Salida.SecretosRegistrados.Should().Be(0);
        }

        // El contexto exige un servidor; no se arranca.
        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);
    }
}
