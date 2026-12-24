using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Sesion
{
    public partial class SesionShellIntegracionTests
    {
        [Fact]
        public async Task Comando_SalidaLimpiaYCodigo()
        {
            // Arrange
            await using SesionShell sesion = sshd.Sesion();

            // Act
            Peticion eco = await EjecutarAsync(sesion, "echo 'hola ñandú ✓'");
            Peticion falla = await EjecutarAsync(sesion, "echo error >&2; exit_code() { return 7; }; exit_code");

            // Assert
            _ = eco.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(eco).Should().Be("hola ñandú ✓\n");
            _ = falla.CodigoSalida.Should().Be(7);
            _ = Texto(falla).Should().Be("error\n");
        }

        // Una función o un alias 'printf' del usuario no alcanza al protocolo: el marcador de fin, la decodificación del
        // comando y la cola usan 'command printf'. Antes, el comando que la definía se quedaba en Ejecutando hasta su plazo
        // (sin marcador) y todo lo siguiente esperaba en la cola.
        [Theory]
        [InlineData("printf() { :; }")]
        [InlineData("printf() { echo x; }; export -f printf")]
        [InlineData("alias printf=:")]
        public async Task PrintfDelUsuario_NoDejaAlShellSinMarcador(string definicion)
        {
            // Arrange
            await using SesionShell sesion = sshd.Sesion();

            // Act
            Peticion define = await EjecutarAsync(sesion, definicion, timeoutSegundos: 8);
            Peticion siguiente = await EjecutarAsync(sesion, "echo sigue", timeoutSegundos: 8);

            // Assert
            _ = define.Estado.Should().Be(EstadoPeticionEnum.Completado, define.Aviso);
            _ = define.CodigoSalida.Should().Be(0);
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguiente.Aviso);
            _ = Texto(siguiente).Should().Be("sigue\n");
        }

        [Fact]
        public async Task Variables_Persisten_YLaCarpetaVuelveAHome()
        {
            // Arrange
            await using SesionShell sesion = sshd.Sesion();

            // Act
            _ = await EjecutarAsync(sesion, "export NS_PRUEBA=valor; cd /tmp");
            Peticion lectura = await EjecutarAsync(sesion, "echo \"$NS_PRUEBA|$PWD\"");

            // Assert
            _ = Texto(lectura).Should().Be($"valor|{sshd.HomePruebas}\n");
        }

        // El directorio en que empiezan los comandos lo decide native_ssh (sin ssh_set_cwd, el $HOME que capturó el shell al
        // abrirse), no __NS_CWD puesta a mano en el shell. Antes, un 'export __NS_CWD=/tmp' llevaba los comandos siguientes a /tmp
        // y uno a un directorio que no existía los dejaba sin ejecutarse.
        [Fact]
        public async Task NsCwd_PuestaAMano_NoCambiaDondeEmpiezanLosComandos()
        {
            // Arrange
            await using SesionShell sesion = sshd.Sesion();
            string home = sshd.HomePruebas;

            // Act & Assert 1: sin ssh_set_cwd, el comando parte de $HOME.
            Peticion inicio = await EjecutarAsync(sesion, "pwd");
            _ = inicio.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(inicio).Should().Be($"{home}\n");

            // Act & Assert 2: 'export __NS_CWD=/tmp' no cambia dónde empieza el siguiente.
            Peticion cambioTmp = await EjecutarAsync(sesion, "export __NS_CWD=/tmp; pwd");
            _ = Texto(cambioTmp).Should().Be($"{home}\n");
            Peticion siguienteTmp = await EjecutarAsync(sesion, "pwd");
            _ = siguienteTmp.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(siguienteTmp).Should().Be($"{home}\n");

            // Act & Assert 3: tampoco uno que no existe.
            _ = await EjecutarAsync(sesion, "__NS_CWD=/ruta/inexistente_123; pwd");
            Peticion siguienteInexistente = await EjecutarAsync(sesion, "pwd");
            _ = siguienteInexistente.Estado.Should().Be(EstadoPeticionEnum.Completado, siguienteInexistente.Aviso);
            _ = Texto(siguienteInexistente).Should().Be($"{home}\n");
        }

        [Fact]
        public async Task ComandoComplejo_HeredocComillasYLargo()
        {
            // Arrange
            await using SesionShell sesion = sshd.Sesion();
            string largo = new('x', 20_000);

            // Act
            Peticion heredoc = await EjecutarAsync(sesion, "cat <<'EOF'\n\"a\" 'b' $HOME # no\nEOF");
            Peticion grande = await EjecutarAsync(sesion, $"printf '%s' '{largo}' | wc -c");

            // Assert
            _ = Texto(heredoc).Should().Be("\"a\" 'b' $HOME # no\n");
            _ = Texto(grande).Trim().Should().Be("20000");
        }

        [Fact]
        public async Task SalidaGrande_LlegaEntera()
        {
            // Arrange
            await using SesionShell sesion = sshd.Sesion();

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "seq 1 100000");

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Completado);
            string texto = Texto(peticion);
            _ = texto.Should().StartWith("1\n2\n");
            _ = texto.Should().EndWith("\n100000\n");
        }

        [Fact]
        public async Task TiempoAgotado_CtrlCRecuperaElMismoShell()
        {
            // Arrange
            await using SesionShell sesion = sshd.Sesion();
            _ = await EjecutarAsync(sesion, "export NS_ANTES=1");

            // Act
            Peticion lento = await EjecutarAsync(sesion, "echo empiezo; sleep 30", timeoutSegundos: 1);
            Peticion despues = await EjecutarAsync(sesion, "echo \"sigo:$NS_ANTES\"");

            // Assert
            _ = lento.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = Texto(lento).Should().Contain("empiezo");
            _ = Texto(despues).Should().Be("sigo:1\n");
            _ = despues.Aviso.Should().BeNull();
        }

        [Fact]
        public async Task EntradaInteractiva()
        {
            // Arrange
            await using SesionShell sesion = sshd.Sesion();
            Peticion peticion = new(sshd.Destino, "read -r -p 'Nombre? ' n; echo \"hola $n\"", TimeSpan.FromSeconds(15), 1 << 20, TimeProvider.System);
            sesion.Encolar(peticion);

            // Act
            await Utilidades.EsperasPrueba.EsperarHastaAsync(() => Texto(peticion).Contains("Nombre?"), Limite);
            _ = sesion.EnviarEntrada(peticion, "ana", isEnviarEnter: true).Should().BeTrue();
            await peticion.Finalizacion.WaitAsync(Limite);

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = Texto(peticion).Should().EndWith("hola ana\n");
        }

        [Fact]
        public async Task IgnoraSigint_SeCierraElCanalYSeRecrea()
        {
            // Arrange
            await using SesionShell sesion = sshd.Sesion();

            // Act
            Peticion terco = await EjecutarAsync(sesion, "trap '' INT; sleep 30", timeoutSegundos: 1);
            Peticion despues = await EjecutarAsync(sesion, "echo ok");

            // Assert
            _ = terco.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = terco.Aviso.Should().Contain("se cerró el canal");
            _ = Texto(despues).Should().Be("ok\n");
            _ = despues.Aviso.Should().Contain("recreado");
            _ = sesion.ConexionesAbiertas.Should().Be(1);
        }

        [Fact]
        public async Task Exit_ShellPerdidoYSeRecreaSinReconectar()
        {
            // Arrange
            await using SesionShell sesion = sshd.Sesion();

            // Act
            Peticion salir = await EjecutarAsync(sesion, "exit 3");
            Peticion despues = await EjecutarAsync(sesion, "echo ok");

            // Assert
            _ = salir.Estado.Should().Be(EstadoPeticionEnum.ShellPerdido);
            _ = Texto(despues).Should().Be("ok\n");
            _ = sesion.ConexionesAbiertas.Should().Be(1);
        }

        [Fact]
        public async Task FijarDirectorio_CicloCompleto_ValidacionPersistenciaYReset()
        {
            // Arrange
            OpcionesNativeSsh opciones = sshd.Opciones();
            FabricaConexionSsh fabrica = sshd.Fabrica(opciones);
            await using GestorSesiones gestor = new(
                fabrica,
                new LimitadorConexiones(opciones, TimeProvider.System),
                new RegistroPeticiones(opciones, TimeProvider.System),
                opciones,
                TimeProvider.System,
                NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            string dirTemporal = Path.Combine(Path.GetTempPath(), $"ns_test_setcwd_dir_{Guid.NewGuid():N}");
            string home = sshd.HomePruebas;

            try
            {
                _ = Directory.CreateDirectory(dirTemporal);

                // Act 1: Fijar directorio a dirTemporal
                ResultadoDirectorioTrabajo resFijar = await herramientas.FijarDirectorioAsync(sshd.Destino.Clave, dirTemporal);

                // Assert 1: Confirmación y pwd contiene dirTemporal
                _ = resFijar.Directorio.Should().Be(dirTemporal);
                ResultadoComando pwd1 = await herramientas.EjecutarAsync(sshd.Destino.Clave, "pwd").ComoComando();
                _ = pwd1.Salida.Trim().Should().Be(dirTemporal);

                // Act 2: Restablecer a HOME con null
                ResultadoDirectorioTrabajo resReset = await herramientas.FijarDirectorioAsync(sshd.Destino.Clave, "");

                // Assert 2: Mensaje de confirmación y pwd devuelve HOME
                _ = resReset.Directorio.Should().BeNull();
                _ = resReset.Mensaje.Should().Be("Directorio de trabajo persistente restablecido a $HOME (~).");
                ResultadoComando pwd2 = await herramientas.EjecutarAsync(sshd.Destino.Clave, "pwd").ComoComando();
                _ = pwd2.Salida.Trim().Should().Be(home);
                _ = pwd2.Salida.Should().NotContain(dirTemporal);

                // Act 3: Intentar fijar una ruta inexistente
                string rutaInexistente = $"/ruta/inexistente/test_{Guid.NewGuid():N}";
                NativeSshException error = (await FluentActions.Awaiting(() =>
                    herramientas.FijarDirectorioAsync(sshd.Destino.Clave, rutaInexistente))
                    .Should().ThrowAsync<NativeSshException>()).Which;

                // Assert 3: Error indica que la ruta no existe
                _ = error.Message.Should().Contain("la ruta no existe");
            }
            finally
            {
                if (Directory.Exists(dirTemporal))
                    Directory.Delete(dirTemporal, recursive: true);
            }
        }
    }
}
