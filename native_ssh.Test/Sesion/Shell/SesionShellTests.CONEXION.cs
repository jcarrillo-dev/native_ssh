using FluentAssertions;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    public partial class SesionShellTests
    {
        // Una apertura que encuentra la sesión ya cerrada (ssh_disconnect en medio): el error dice que la sesión nueva empezará
        // en $HOME y que el directorio fijado se olvidó, como los demás de una sesión cerrada.
        [Fact]
        public async Task ObtenerConexion_ConLaSesionCerrada_DiceQueLaNuevaEmpiezaEnHome()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            SesionShell sesion = Crear(fabrica);
            await sesion.DisposeAsync();

            // Act
            Exception? error = await Record.ExceptionAsync(() => sesion.ObtenerConexionAsync(CancellationToken.None));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("está cerrada").And.Contain(SesionShell.AvisoSesionNueva);
        }

        [Fact]
        public async Task ConexionCaida_Reconecta()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");

            // Act
            fabrica.Ultima!.Caer();
            await EsperasPrueba.EsperarHastaAsync(() => !sesion.IsShellActivo);
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = fabrica.Conexiones.Should().Be(2);
            _ = sesion.ConexionesAbiertas.Should().Be(2);
        }

        [Fact]
        public async Task CaidaDeLaConexionConComandoEnCurso_TerminaComoShellPerdidoYLoDice()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));

            // Act: el adaptador cierra el canal en cuanto SSH.NET avisa de la caída (Leer devuelve 0).
            fabrica.Ultima!.Caer();
            await colgado.Finalizacion.WaitAsync(Limite);
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.ShellPerdido);
            _ = colgado.Aviso.Should().Contain("Se perdió la conexión SSH").And.NotContain("durante el comando");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = siguiente.Aviso.Should().Contain("recreado");
            _ = fabrica.Conexiones.Should().Be(2);
        }

        // Nadie interrumpe la orden, y su terminal se cierra igual: se cierra el canal, cae la conexión, o lo cierra native_ssh por un fallo suyo (aquí, al mirar los
        // secretos de la sesión en lo que llega). El aviso dice lo que recibe un programa de la orden que estuviera preguntando; en una herramienta no hay ninguno.
        [Theory]
        [InlineData("canal", false)]
        [InlineData("canal", true)]
        [InlineData("conexion", false)]
        [InlineData("conexion", true)]
        [InlineData("fallo", false)]
        [InlineData("fallo", true)]
        public async Task ElTerminalSeCierraConLaOrdenEnMarcha_ElAvisoDiceQueElProgramaRecibeElFinDeLaEntrada_SalvoEnUnaHerramienta(string causa, bool isHerramienta)
        {
            // Arrange: la de la herramienta es la de fijar el directorio (ssh_set_cwd).
            FabricaFalsa fabrica = new(comando => Guion(comando == ConexionFalsa.ComandoFijacion ? "colgado" : comando));
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = new(Destino, isHerramienta ? ConexionFalsa.ComandoFijacion : "colgado", TimeSpan.FromSeconds(60), 1 << 20, TimeProvider.System) { Herramienta = isHerramienta ? "ssh_set_cwd" : null };
            if (causa == "fallo")
            {
                _ = sesion.Secretos.Registrar("Secreto-de-prueba"u8);
                sesion.Secretos.ConsultaPrueba = GanchoSecretos.UnaDeCualquiera("maxbytes", () => throw new InvalidOperationException("fallo interno de prueba"));
                colgado.UsarSecretosSesion(sesion.Secretos, isTaparEnLaSalida: true);
            }

            // Act
            sesion.Encolar(colgado);
            if (causa != "fallo")
                await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));
            if (causa == "canal")
                fabrica.Ultima!.CanalActual!.Cerrar();
            else if (causa == "conexion")
                fabrica.Ultima!.Caer();
            await colgado.Finalizacion.WaitAsync(Limite);

            // Assert
            string aviso = causa switch
            {
                "canal" => "El canal del shell se cerró antes de que terminara el comando (exit o cierre desde el servidor), así que puede que no llegara a ejecutarse o que se interrumpiera a medias. El siguiente comando abrirá un shell nuevo y las variables exportadas se perderán.",
                "conexion" => $"Se perdió la conexión SSH con {Destino.Clave} antes de que terminara el comando, así que puede que no llegara a ejecutarse o que se interrumpiera a medias: el shell remoto se cerró y las variables exportadas se perdieron. El siguiente comando reconectará y abrirá un shell nuevo.",
                _ => $"native_ssh dejó de leer la salida del shell de {Destino.Clave} por un fallo interno suyo (InvalidOperationException), no por el comando, el servidor ni la conexión: cerró el canal del shell, así que puede que el comando no llegara a terminar. El siguiente comando abrirá un shell nuevo y las variables exportadas se perderán."
            };
            _ = (colgado.Estado, colgado.Aviso).Should().Be((EstadoPeticionEnum.ShellPerdido, isHerramienta ? aviso : $"{aviso} Si un programa de la orden seguía preguntando algo, recibe el fin de la entrada: compruébalo antes de seguir."));
        }

        [Fact]
        public async Task ReabrirElShellSobreUnaConexionQueCae_NoDevuelveElErrorCrudoDeSshNet()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            sesion.SolicitarReset();
            fabrica.Ultima!.CaerAlAbrirShell();

            // Act
            Peticion fallido = await EjecutarAsync(sesion, "dos");
            Peticion siguiente = await EjecutarAsync(sesion, "tres");

            // Assert
            _ = fallido.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = fallido.Aviso.Should().Contain("Se perdió la conexión SSH").And.Contain("no llegó a enviarse").And.NotContain("waitHandle").And.NotContain("Value cannot be null").And.NotContain("disposed object");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(siguiente).Should().Be("eco:tres\n");
            _ = fabrica.Conexiones.Should().Be(2);
        }

        [Fact]
        public async Task CaidaQueNoCierraElCanal_NoMuestraUnShellActivoSinConexion()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");

            // Act: el canal sigue abierto un instante tras la caída (o nunca se cierra, como en SSH.NET sin adaptar).
            fabrica.Ultima!.CaerSinCerrarCanal();

            // Assert
            _ = sesion.IsConectada.Should().BeFalse();
            _ = sesion.IsShellActivo.Should().BeFalse();
        }

        [Fact]
        public async Task ConexionSustituidaPorUnaLectura_EnLaVentanaAntesDeDescartarLaCaida_ElComandoNoUsaElShellViejo()
        {
            // Arrange: shell vivo en la primera conexión, que cae sin cerrar su canal (SSH.NET antes de enterarse).
            using LoggerPrueba logger = new() { EventoBloqueante = 32 };
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, logger: logger);
            _ = await EjecutarAsync(sesion, "a");
            fabrica.Ultima!.CaerSinCerrarCanal();

            // Act: una lectura reconecta y se detiene justo antes de descartar la conexión caída, con _conexion ya
            // sustituida y el canal viejo aún en _canal; entonces llega un ssh_exec.
            Task<ResultadoCanalExec> lectura = Task.Run(() => sesion.EjecutarExecAsync("true", TimeSpan.FromSeconds(10), CancellationToken.None));
            await logger.Bloqueado.WaitAsync(Limite);
            Peticion comando = await EjecutarAsync(sesion, "b");
            logger.Liberar();
            ResultadoCanalExec resultado = await lectura.WaitAsync(Limite);

            // Assert: el canal viejo no es de la conexión vigente, así que se abre un shell nuevo sobre ella.
            _ = logger.IsEsperaAgotada.Should().BeFalse();
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(comando).Should().Be("eco:b\n");
            _ = comando.Aviso.Should().Contain("recreado");
            _ = resultado.CodigoSalida.Should().Be(0);
            _ = fabrica.Conexiones.Should().Be(2);
            _ = fabrica.Ultima!.ShellsAbiertos.Should().Be(1);
        }

        [Fact]
        public async Task AperturaDelShellSinRespuesta_ElComandoVenceASuTiempoYElSiguienteEsperaEsaMismaApertura()
        {
            // Arrange: la apertura del canal del shell no responde ni atiende ningún token (SSH.NET con el servidor
            // congelado: solo termina cuando responde o cae la conexión).
            using SemaphoreSlim apertura = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoAperturaShell = apertura };
            await using SesionShell sesion = Crear(fabrica);
            Stopwatch reloj = Stopwatch.StartNew();
            Peticion primero;
            TimeSpan duracion;
            Peticion segundo;

            try
            {
                // Act
                primero = await EjecutarAsync(sesion, "uno", timeoutSegundos: 1);
                duracion = reloj.Elapsed;
                segundo = Nueva("dos");
                sesion.Encolar(segundo);
                await EsperasPrueba.EsperarHastaAsync(() => segundo.Estado == EstadoPeticionEnum.Ejecutando);
                await Task.Delay(200);
            }
            finally
            {
                _ = apertura.Release(2);
            }

            await segundo.Finalizacion.WaitAsync(Limite);

            // Assert: el primero vence sin llegar al shell y lo dice; el segundo usa el canal de aquella apertura.
            _ = primero.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = primero.Aviso.Should().Contain("no llegó a enviarse").And.Contain("apertura del shell");
            _ = duracion.Should().BeLessThan(TimeSpan.FromSeconds(3));
            _ = segundo.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(segundo).Should().Be("eco:dos\n");
            _ = fabrica.Ultima!.AperturasShell.Should().Be(1);
            _ = fabrica.Ultima.Comandos.Should().Equal(["dos"]);
        }

        [Fact]
        public async Task AperturaDelShellAbandonadaQueTerminaDespues_SuCanalSeCierraAlCerrarLaSesion()
        {
            // Arrange: el comando vence mientras se abre el shell; la apertura termina después y nadie la usa.
            using SemaphoreSlim apertura = new(0);
            FabricaFalsa fabrica = new(Guion) { BloqueoAperturaShell = apertura };
            SesionShell sesion = Crear(fabrica);
            Peticion comando;
            try
            {
                comando = await EjecutarAsync(sesion, "uno", timeoutSegundos: 1);
            }
            finally
            {
                _ = apertura.Release();
            }

            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima!.CanalActual is not null);
            CanalFalso canal = fabrica.Ultima!.CanalActual!;

            // Act
            await sesion.DisposeAsync().AsTask().WaitAsync(Limite);

            // Assert
            _ = comando.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            await EsperasPrueba.EsperarHastaAsync(() => canal.IsDispuesto);
        }

        [Fact]
        public async Task Limitador_RechazaLaReconexion()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica, Opciones(maxConexiones: 1));
            _ = await EjecutarAsync(sesion, "hola");

            // Act
            fabrica.Ultima!.Caer();
            Peticion rechazada = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = rechazada.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = rechazada.Aviso.Should().Contain("Reintenta");
            _ = fabrica.Conexiones.Should().Be(1);
        }

        // Un nombre que no se resuelve con la configuración de ssh activa: el error dice que, si era un alias, no se pudo leer
        // la configuración (p. ej. sin ssh en el PATH, que antes solo decía el log) y se usó tal cual. Sin configuración de ssh
        // (los alias no existen) o con otro fallo de conexión, nada más.
        [Theory]
        [InlineData(true, true)]
        [InlineData(false, false)]
        public async Task NombreNoResuelto_ConConfiguracionSsh_DiceQueUnAliasNoSePudoLeer(bool isConConfiguracion, bool isConPista)
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { ErrorAlConectar = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound) };
            await using SesionShell sesion = Crear(fabrica, Opciones() with { ConfiguracionSsh = isConConfiguracion ? "" : null });

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = peticion.Aviso.Should().Contain("No se pudo conectar a prueba@servidor:22");
            _ = isConPista
                ? peticion.Aviso.Should().Contain(". No se encontró la dirección de 'servidor'. Si es un alias de la configuración de ssh, native_ssh no la pudo leer con 'ssh -G'")
                : peticion.Aviso.Should().NotContain("alias");
        }

        // Un nombre que la configuración de ssh sí leyó (con su HostName igual al nombre, sin alias) y que no se resuelve: la
        // pista diría algo falso («native_ssh no la pudo leer»), así que no sale.
        [Fact]
        public async Task NombreNoResuelto_LeidoConLaConfiguracion_SinPistaDeAlias()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { ErrorAlConectar = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound) };
            OpcionesNativeSsh opciones = Opciones() with { ConfiguracionSsh = "" };
            DestinoSsh leido = DestinoSsh.Resuelto(Destino.Usuario, Destino.Servidor, Destino.Puerto, null, null);
            await using SesionShell sesion = new(leido, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = peticion.Aviso.Should().Contain("No se pudo conectar a prueba@servidor:22").And.NotContain("alias");
        }

        [Fact]
        public async Task ErrorAlConectar_PenalizaElSiguienteIntento()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { ErrorAlConectar = new NativeSshException("Autenticación rechazada") };
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion primera = await EjecutarAsync(sesion, "hola");
            Peticion segunda = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = primera.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = primera.Aviso.Should().Contain("Autenticación rechazada");
            _ = segunda.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = segunda.Aviso.Should().Contain("Reintenta");
        }

        // Un rechazo local, antes de tocar la red (ninguna clave utilizable, p. ej. por sus permisos, y sin contraseña), no
        // cuenta en el limitador: ni gasta un intento de la ventana ni retiene el siguiente. Arreglado (chmod 600), el
        // siguiente comando conecta al momento.
        [Fact]
        public async Task RechazoLocalAntesDeLaRed_NoCuentaEnElLimitador()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { ErrorAlConectar = new NativeSshException("No hay credenciales para prueba@servidor:22") { IsAntesDeLaRed = true } };
            await using SesionShell sesion = Crear(fabrica, Opciones(maxConexiones: 1));
            Peticion rechazada = await EjecutarAsync(sesion, "hola");

            // Act
            fabrica.ErrorAlConectar = null;
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = rechazada.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = rechazada.Aviso.Should().Contain("No hay credenciales");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
        }
    }
}
