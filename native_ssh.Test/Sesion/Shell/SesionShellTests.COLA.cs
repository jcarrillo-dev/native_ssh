using FluentAssertions;
using System.Linq;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    public partial class SesionShellTests
    {
        [Fact]
        public async Task Comando_DevuelveSalidaYCodigo_SinMotd()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion hola = await EjecutarAsync(sesion, "hola");
            Peticion falla = await EjecutarAsync(sesion, "falla");

            // Assert
            _ = hola.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = hola.CodigoSalida.Should().Be(0);
            _ = Texto(hola).Should().Be("eco:hola\n");
            _ = hola.Aviso.Should().BeNull();
            _ = falla.CodigoSalida.Should().Be(3);
            _ = fabrica.Conexiones.Should().Be(1);
            _ = fabrica.Ultima!.ShellsAbiertos.Should().Be(1);
            _ = sesion.ComandosEjecutados.Should().Be(2);
        }

        [Fact]
        public async Task Cola_EjecutaEnOrden()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion[] peticiones = [Nueva("a"), Nueva("b"), Nueva("c")];

            // Act
            foreach (Peticion? peticion in peticiones)
                sesion.Encolar(peticion);
            await Task.WhenAll(peticiones.Select(p => p.Finalizacion)).WaitAsync(Limite);

            // Assert
            _ = fabrica.Ultima!.Comandos.Should().Equal(["a", "b", "c"]);
            _ = peticiones.Should().AllSatisfy(p => p.Estado.Should().Be(EstadoPeticionEnum.Completado));
        }

        // La marca de inicio con una causa de V (el shell no está en el directorio esperado, 993; no se puede atravesar, 994; no
        // existe, 995): el comando no se ejecutó y el error dice esa causa, también cuando bash cierra el shell tras ella sin
        // marcador final ('set -e': V sale con 1), en vez de «shell perdido». Es lo que deja sin cambiar el directorio de
        // ssh_set_cwd cuando su fijación no entra en él; antes, con el 996 del prefijo que fijaba __NS_CWD.
        [Theory]
        [InlineData("fuera")]
        [InlineData("fuera-set-e")]
        [InlineData("sin-paso")]
        [InlineData("sin-paso-set-e")]
        [InlineData("inexistente")]
        [InlineData("inexistente-set-e")]
        public async Task MarcaDeInicioConCausa_ElErrorDiceLaCausaAunqueElShellSeCierre(string comando)
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            string esperado = comando.StartsWith("fuera", StringComparison.Ordinal) ? SesionShell.MensajeFueraDelDirectorio(null, "/home/ana")
                : SesionShell.MensajeDirectorioPerdido(null, isInexistente: comando.StartsWith("inexistente", StringComparison.Ordinal), isComando: true, home: "/home/ana");

            // Act
            Peticion peticion = await EjecutarAsync(sesion, comando);

            // Assert
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error, peticion.Aviso);
            _ = peticion.IsNoEjecutada.Should().BeTrue();
            _ = peticion.Aviso.Should().Be(esperado);
        }

        [Fact]
        public async Task ComandoCuyaColaEjecutaOtroShell_TerminaComoShellPerdidoYCierraElCanal()
        {
            // Arrange: defensa en profundidad; la cola de un comando la ejecuta un shell distinto del de la sesión.
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            CanalFalso viejo = fabrica.Ultima!.CanalActual!;

            // Act
            Peticion ajeno = await EjecutarAsync(sesion, "termina-anidado");
            _ = ajeno.IsComandoEnviado.Should().BeTrue();
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = ajeno.Estado.Should().Be(EstadoPeticionEnum.ShellPerdido);
            _ = ajeno.CodigoSalida.Should().Be(-1);
            _ = ajeno.Aviso.Should().Contain("no la ejecutó el shell de la sesión").And.Contain("o uno que sustituyó al de la sesión con exec")
                .And.Contain("no son fiables").And.Contain("Se cerró el canal del shell").And.Contain("shell nuevo").And.NotContain("no confirmó");
            _ = viejo.IsDispuesto.Should().BeTrue();
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = siguiente.Aviso.Should().Contain("recreado");
        }

        // Cada canal guarda su propio testigo: el de un shell recreado (ssh_reset_shell) no es el del anterior.
        [Fact]
        public async Task ComandoQueLlegaAlShell_QuedaMarcadoComoEnviado_YUnoCanceladoEnLaColaNo()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion colgado = Nueva("colgado");
            Peticion encolada = Nueva("hola");
            sesion.Encolar(colgado);
            sesion.Encolar(encolada);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(colgado).Contains("empezando"));

            // Act
            _ = encolada.SolicitarCancelacion();
            _ = colgado.SolicitarCancelacion();
            await Task.WhenAll(colgado.Finalizacion, encolada.Finalizacion).WaitAsync(Limite);
            Peticion hola = await EjecutarAsync(sesion, "hola");

            // Assert
            _ = colgado.IsComandoEnviado.Should().BeTrue();
            _ = encolada.IsComandoEnviado.Should().BeFalse();
            _ = hola.IsComandoEnviado.Should().BeTrue();
        }

        [Fact]
        public async Task Exit_PierdeElShellYElSiguienteLoRecrea()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);

            // Act
            Peticion salir = await EjecutarAsync(sesion, "exit");
            Peticion siguiente = await EjecutarAsync(sesion, "hola");

            // Assert: no se sabe si el comando llegó a ejecutarse (el canal pudo cerrarse antes), así que no lo afirma.
            _ = salir.Estado.Should().Be(EstadoPeticionEnum.ShellPerdido);
            _ = salir.Aviso.Should().Contain("antes de que terminara el comando").And.NotContain("durante el comando");
            _ = siguiente.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = siguiente.Aviso.Should().Contain("recreado");
            _ = fabrica.Conexiones.Should().Be(1);
            _ = fabrica.Ultima!.ShellsAbiertos.Should().Be(2);
        }

        // Otro proceso que lee del terminal se come una línea del base64 del comando: el shell no lo ejecuta (lo que queda
        // sería otro comando) y el marcador lleva MarcadorFin.CodigoEnvioIncompleto; el comando termina con error y un
        // mensaje que lo dice, y el shell sigue.
        [Fact]
        public async Task ComandoQueNoLlegaEntero_NoSeEjecutaYTerminaConError()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "primero");
            fabrica.Ultima!.CanalActual!.ComerSiguienteLineaDelBase64();

            // Act
            Peticion incompleto = await EjecutarAsync(sesion, "incompleto");
            Peticion siguiente = await EjecutarAsync(sesion, "siguiente");

            // Assert
            _ = (incompleto.Estado, incompleto.CodigoSalida).Should().Be((EstadoPeticionEnum.Error, -1));
            _ = incompleto.Aviso.Should().Be(SesionShell.MensajeEnvioIncompleto);
            _ = Texto(incompleto).Should().BeEmpty();
            _ = fabrica.Ultima.Comandos.Should().NotContain("incompleto");
            _ = Texto(siguiente).Should().Be("eco:siguiente\n");
        }

        // El mensaje del 997 no afirma como hecho que el envío no llegó entero (con BASH_XTRACEFD sí llega): dice que lo recibido no coincidió con lo enviado y enumera las causas medidas, con ssh_reset_shell.
        [Fact]
        public void MensajeEnvioIncompleto_DiceQueNoCoincidioYEnumeraLasCausas()
        {
            // Act
            string mensaje = SesionShell.MensajeEnvioIncompleto;

            // Assert
            _ = mensaje.Should().StartWith("El comando NO se ejecutó").And.NotContain("no llegó entero");
            _ = mensaje.Should().Contain("no coincidió con el enviado");
            _ = mensaje.Should().Contain("segundo plano").And.Contain("función 'eval'").And.NotContain("BASH_XTRACEFD").And.NotContain("base64").And.Contain("ssh_reset_shell");
            _ = mensaje.Should().NotContainAny(["set +x", "unset -f", "unalias"], "deshacerlo con ssh_exec no se ejecuta: solo sirve ssh_reset_shell");
        }

        // Una función 'eval' exportada desde el perfil llega también al shell nuevo de ssh_reset_shell: el mensaje lo dice y no
        // promete que ssh_reset_shell baste; desde ~/.profile sí lo arregla el shell sin perfil, desde ~/.bashrc tampoco (bash
        // lo lee también con el shell sin perfil). ('set -x' con BASH_XTRACEFD en la salida ya no rompe el envío.)
        [Fact]
        public void MensajeEnvioIncompleto_DiceQueSiVieneDelPerfilNoBastaConUnShellNuevo()
        {
            // Act
            string mensaje = SesionShell.MensajeEnvioIncompleto;

            // Assert
            _ = mensaje.Should().Contain("perfil").And.Contain("sinPerfil=true").And.Contain("~/.bashrc");
        }

        // Lo que la cola anterior descartó al llegar el envío de un comando que no llegó entero (997) se fija en él: su
        // respuesta da el aviso (antes se perdía).
        [Fact]
        public async Task ComandoQueNoLlegaEntero_ConservaLasLineasDescartadasAntesDeEl()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            Peticion pregunta = Nueva("pregunta");
            sesion.Encolar(pregunta);
            await EsperasPrueba.EsperarHastaAsync(() => Texto(pregunta).Contains("¿Nombre?"));
            _ = sesion.EnviarEntrada(pregunta, "ana\nuno\ndos", isEnviarEnter: true).Should().BeTrue();
            await pregunta.Finalizacion.WaitAsync(Limite);
            fabrica.Ultima!.CanalActual!.ComerSiguienteLineaDelBase64();

            // Act
            Peticion incompleto = await EjecutarAsync(sesion, "incompleto");

            // Assert
            _ = incompleto.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = (incompleto.LineasTecleadoDescartadas, incompleto.IdComandoQueNoLeyo).Should().Be((2, pregunta.IdTexto));
        }

        [Fact]
        public async Task EscrituraBloqueada_ElComandoEnCursoLoAvisaHastaQueTermina()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "hola");
            fabrica.Ultima!.ColgarEscrituras();
            Peticion colgado = Nueva("dos");
            sesion.Encolar(colgado);
            await EsperasPrueba.EsperarHastaAsync(() => fabrica.Ultima.CanalActual!.EscriturasColgadas == 1);
            string? avisoInicial = colgado.Aviso;

            // Act: pasa el umbral del aviso.
            await EsperasPrueba.EsperarHastaAsync(() => sesion.SegundosEnEscritura >= SesionShell.UmbralAvisoEscrituraBloqueada.TotalSeconds, Limite);
            string? avisoBloqueado = colgado.Aviso;
            string? avisoSesion = sesion.AvisoEscrituraBloqueada;
            await sesion.DisposeAsync().AsTask().WaitAsync(Limite);

            // Assert: el aviso solo aparece al superar el umbral y desaparece al terminar (el estado final tiene el suyo).
            _ = avisoInicial.Should().BeNull();
            _ = avisoBloqueado.Should().Contain("ssh_disconnect").And.Contain("ssh_cancel");
            _ = avisoSesion.Should().Contain("ssh_disconnect").And.Contain("intentando enviar datos");
            _ = sesion.SegundosEnEscritura.Should().BeNull();
            _ = sesion.AvisoEscrituraBloqueada.Should().BeNull();
            _ = colgado.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            _ = colgado.Aviso.Should().NotContain("ssh_disconnect");
        }
    }
}
