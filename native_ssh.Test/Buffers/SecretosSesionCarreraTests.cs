using System.Linq;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Buffers
{
    // Las consultas con que se tapan los secretos de una sesión (SecretosSesion) a la vez que ssh_disconnect (Liberar) o que un
    // ssh_input que no se envió (Quitar): el orden se fuerza con el gancho de pruebas (ConsultaPrueba), que corre al entrar en
    // la consulta, antes de su candado. Decidir y buscar van en una sola toma: con la sesión cerrada a mitad, lo que se compone
    // sale tapado entero (no se puede buscar), nunca en claro; con el único secreto quitado a mitad, nada falla. Además: la
    // excepción que relanza el filtro de las llamadas no lleva dentro la original en claro, y una marca que un '\r' borra no
    // se cuenta.
    public sealed class SecretosSesionCarreraTests
    {
        private static byte[] Utf8(string texto) => Encoding.UTF8.GetBytes(texto);

        // La frontera (FiltroTapado) y los logs (ProveedorLogsTapado) tapan con TaparTexto: ssh_disconnect entre que se decide
        // que la sesión tiene secretos y la búsqueda. Antes la búsqueda ya no encontraba nada y el texto salía en claro.
        [Fact]
        public void TaparTexto_LiberarAntesDeBuscar_SaleTapadoEntero()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Utf8("CarreraFrontera-4d2a"));
            secretos.ConsultaPrueba = GanchoSecretos.Una("buscar", secretos.Liberar);

            // Act
            string texto = FiltroTapado.TaparTexto("linea con CarreraFrontera-4d2a dentro", [secretos], out int tapados);

            // Assert
            _ = texto.Should().NotContain("CarreraFrontera").And.Be(TapadoSecretos.Marca);
            _ = tapados.Should().Be(1);
        }

        // La salida de un comando de ssh_exec: ssh_disconnect entre que Escribir decide buscar y la búsqueda. Lo escrito sale
        // tapado, nunca en claro.
        [Fact]
        public void BufferDeExec_LiberarAntesDeBuscar_LoEscritoSaleTapado()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Utf8("CarreraBuffer-77c1"));
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(secretos);
            secretos.ConsultaPrueba = GanchoSecretos.Una("buscar", secretos.Liberar);

            // Act
            salida.Escribir(Utf8("antes CarreraBuffer-77c1 despues\n"));
            salida.Cerrar();
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, 4096, isFinalizada: true);

            // Assert
            _ = pagina.Texto.Should().NotContain("CarreraBuffer").And.Contain(TapadoSecretos.Marca);
        }

        // El único secreto de la sesión sale (un ssh_input que no se envió) entre que Escribir decide buscar y la medida de la
        // ventana: antes la ventana daba -1 bytes previos y Escribir lanzaba ArgumentOutOfRangeException dentro de la bomba del
        // shell. Ahora no lanza y lo escrito sale tal cual (el secreto no llegó a enviarse).
        [Fact]
        public void BufferDeExec_QuitarAntesDeMedir_NoLanzaYSaleTalCual()
        {
            // Arrange
            SecretosSesion secretos = new();
            object registro = secretos.Registrar(Utf8("NoEnviado-5e9b"))!;
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(secretos);
            secretos.ConsultaPrueba = GanchoSecretos.Una("maxbytes", () => secretos.Quitar(registro));

            // Act
            Action escribir = () => salida.Escribir(Utf8("linea normal\n"));

            // Assert
            _ = escribir.Should().NotThrow();
            salida.Cerrar();
            _ = PaginadorSalida.Leer(salida, 0, 4096, isFinalizada: true).Texto.Should().Be("linea normal\n");
        }

        // La vista previa de guardarSalida, compuesta a la vez que ssh_disconnect: sale tapada entera, nunca en claro.
        [Fact]
        public void VistaPreviaGuardada_LiberarAntesDeBuscar_SaleTapadaEntera()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Utf8("CarreraVista-3f8e"));
            secretos.ConsultaPrueba = GanchoSecretos.Una("buscar", secretos.Liberar);
            byte[] leido = Utf8("hola CarreraVista-3f8e fin\n");

            // Act
            string vista = SalidaGuardada.ComponerVistaPrevia(leido, 1, isSinSaltoFinal: false, isCortadaAlFinal: false, secretos);

            // Assert
            _ = vista.Should().NotContain("CarreraVista").And.Contain(TapadoSecretos.Marca);
        }

        // Una línea de la vista previa que el servidor cortó a 513 bytes ('cut -b') con un secreto a caballo del corte, y con
        // una secuencia ANSI delante: limpia, mide menos que el tope, pero llegó cortada y no deja a la vista el principio del
        // secreto (antes salían 31 de sus 32 bytes, sin marca ni ' […]').
        [Fact]
        public void VistaPreviaGuardada_LineaCortadaPorElServidorConAnsi_NoDejaUnTrozoDelSecreto()
        {
            // Arrange
            const string Secreto = "Secreto32Bytes_0123456789abcdef!";
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Utf8(Secreto));
            byte[] linea = Utf8("\u001b[0m" + new string('A', 478) + Secreto);
            byte[] leido = [.. linea.AsSpan(0, SalidaGuardada.MaxBytesLineaVistaPrevia + 1), (byte)'\n'];

            // Act
            string texto = SalidaGuardada.ComponerVistaPrevia(leido, 1, isSinSaltoFinal: false, isCortadaAlFinal: false, secretos);

            // Assert
            _ = texto.Should().NotContain("Secreto32").And.Contain(" […]");
        }

        // Un error de herramienta con un secreto en el mensaje: el filtro lo relanza tapado y la excepción que relanza no lleva
        // dentro la original con el secreto en claro (el SDK registra la excepción entera; si ssh_disconnect llega antes, el
        // proveedor de logs ya no conoce el secreto y la de dentro salía en claro en el log).
        [Fact]
        public async Task Filtro_ErrorConElSecreto_LaExcepcionRelanzadaNoLoLlevaDentro()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Utf8("FiltroInterior-9x3q"));
            ValueTask<CallToolResult> Siguiente(RequestContext<CallToolRequestParams> _, CancellationToken _1)
            {
                ContextoTapado.Anotar(secretos);
                throw new NativeSshException("no existe el destino resuelto '/srv/FiltroInterior-9x3q'");
            }

            // Act
            Exception? error = await Record.ExceptionAsync(async () => await FiltroTapado.Filtro(Siguiente)(null!, CancellationToken.None));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            _ = error!.Message.Should().Contain(TapadoSecretos.Marca).And.NotContain("FiltroInterior");
            _ = error.ToString().Should().NotContain("FiltroInterior", "ninguna excepción de dentro lo lleva en claro");
        }

        // Un '\r' detrás del secreto (un programa que borra la línea tras leer la contraseña) borra la marca en la vista como
        // terminal: la página no la lleva (y la respuesta, sin la marca, no lleva su aviso).
        [Fact]
        public void Paginador_UnRetornoBorraLaMarca_LaPaginaNoLaLleva()
        {
            // Arrange
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            _ = salida.RegistrarSecreto(Utf8("SecretoPty_123456"));
            salida.Escribir(Utf8("SecretoPty_123456\rOK\n"));
            salida.Cerrar();

            // Act
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, 4096, isFinalizada: true, isComoTerminal: true);

            // Assert
            _ = pagina.Texto.Should().Be("OK\n");
        }

        // Un ssh_input con secreto=true que no llega a enviarse porque espera turno detrás de otra escritura al shell y la
        // llamada se cancela: la cancelación llega a esa espera (antes no: esperaba sus 2 s) y el secreto no queda registrado
        // en la sesión (antes se quedaba hasta ssh_disconnect, aunque el error dijera que la entrada no se envió).
        [Fact]
        public async Task EntradaSecretaQueNoSeEnvia_LaCancelacionLlegaYNoQuedaRegistrada()
        {
            // Arrange
            TaskCompletionSource primeraConCandado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource cancelacion = new();
            Peticion? segunda = null;
            OpcionesNativeSsh opciones = new()
            {
                EntradaPrueba = (peticion, isBajoCandado) =>
                {
                    if (isBajoCandado)
                        _ = primeraConCandado.TrySetResult();
                    else if (ReferenceEquals(peticion, Volatile.Read(ref segunda)))
                        cancelacion.Cancel();
                }
            };
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("¿Clave? ", 0, ComportamientoFalsoEnum.PideEntrada));
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            ResultadoComando comando = await herramientas.EjecutarAsync("ana@viva", "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(gestor, comando.Id);
            SesionShell sesion = gestor.ListarSesiones().Single();
            using ManualResetEventSlim soltar = new(false);
            fabrica.Ultima!.CanalActual!.RetenerEscrituras(soltar);
            Task<CallToolResult> primera = Task.Run(() => herramientas.EnviarEntradaAsync(comando.Id, "primera", esperarSegundos: 0, secreto: false));
            await primeraConCandado.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Volatile.Write(ref segunda, gestor.BuscarPeticion(comando.Id));

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.EnviarEntradaAsync(comando.Id, "SecretoNoEscrito99", esperarSegundos: 1, secreto: true, cancellationToken: cancelacion.Token));
            int guardados = sesion.Secretos.Guardados;
            soltar.Set();
            _ = await primera;

            // Assert
            _ = error.Should().BeAssignableTo<OperationCanceledException>("la cancelación llega a la espera del turno");
            _ = guardados.Should().Be(0, "no se envió: el secreto no se queda registrado");
        }

        // Con secreto=true no se admite ningún carácter de control, tampoco los C1 (U+0080–U+009F, como NEL o el CSI de 8 bits):
        // sí los demás caracteres no ASCII (ñ, €, emojis, U+00A0).
        [Theory]
        [InlineData("cl\u0085ve", true)]
        [InlineData("cl\u0080ve", true)]
        [InlineData("cl\u009bve", true)]
        [InlineData("cl\u009fve", true)]
        [InlineData("clañve", false)]
        [InlineData("cla€ve", false)]
        [InlineData("cla😀ve", false)]
        [InlineData("cla ve", false)]
        [InlineData("claÂve", false)]
        public void IsSecretoNoAdmitido_LosControlesC1TambienSeRechazan(string texto, bool isNoAdmitido) =>
            _ = HerramientasSsh.IsSecretoNoAdmitido(Utf8(texto), isEnter: true).Should().Be(isNoAdmitido);
    }
}
