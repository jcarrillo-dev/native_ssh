using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Lo que ninguna prueba fijaba: el texto del plazo agotado esperando a un ssh_set_cwd según la herramienta, que ssh_info no
    // da lo comprobado de una sesión que dejó de ser la del destino durante el sondeo o la espera, los dos textos del atado y
    // que un volcado rechazado en la puerta del protocolo no busca un temporal que no se creó.
    public sealed partial class SoloLecturaConexionTests
    {
        private const string OtroWeb = "Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.8\nHost *\n  User ana\n";

        // El plazo agotado esperando a un ssh_set_cwd: ssh_exec no tiene ruta que lo libre y ssh_info ni comando ni ruta. El de
        // ssh_exec, con su plazo fijo de 120 s, sin esperarlo: su texto, y que su llamada espera sin ruta (ruta null).
        [Fact]
        public void PlazoAgotadoEsperandoUnSetCwd_SshExec_NoProponeUnaRutaAbsoluta() =>
            _ = HerramientasSsh.MensajeSetCwdEnCurso("ana@10.0.0.7:22", null, TimeSpan.FromSeconds(120), isInfo: false).Should()
                .Be("Hay un ssh_set_cwd de ana@10.0.0.7:22 que sigue en curso tras 120 s: el comando empezaría en el directorio de trabajo anterior. No se ha enviado nada: espera a que ssh_set_cwd responda (ssh_status lo muestra) y repite la llamada.");

        [Theory]
        [InlineData("ssh_info", "ssh_info daría el directorio de trabajo anterior y sondearía en él. No se ha enviado nada: espera a que ssh_set_cwd responda (ssh_status lo muestra) y repite la llamada.")]
        [InlineData("ssh_read_file", "la ruta relativa 'rel.txt' se resolvería contra el directorio de trabajo anterior. No se ha enviado nada: espera a que ssh_set_cwd responda (ssh_status lo muestra) y repite la llamada, o usa una ruta absoluta.")]
        public async Task PlazoAgotadoEsperandoUnSetCwd_ElTextoEsElDeLaHerramienta(string herramienta, string cola)
        {
            // Arrange
            _fabrica.HuellaHost = "ssh-ed25519 SHA256:misma-maquina";
            _ = Crear("");
            HerramientasSsh corto = new(_gestor!, _opciones!) { TimeoutForzado = TimeSpan.FromMilliseconds(300) };
            _ = (await corto.FijarDirectorioAsync("web", "/proyecto/viejo")).Directorio.Should().Be("/proyecto/viejo");
            using CambioDirectorio cambio = _gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion);

            // Act
            Func<Task> llamada = herramienta == "ssh_info" ? () => corto.InformarHerramientaAsync("web", detalle: true) : () => corto.LeerArchivoAsync("web", "rel.txt");
            NativeSshException error = (await FluentActions.Awaiting(llamada).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"Hay un ssh_set_cwd de ana@10.0.0.7:22 que sigue en curso tras 0 s: {cola}");
        }

        // La configuración de ssh lleva el destino a otro servidor mientras corre el sondeo: lo sondeado es de la sesión vieja y
        // no se da como del destino.
        [Fact]
        public async Task Info_DestinoCambiaDuranteElSondeo_NoDaLoComprobado()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("");
            _alRecibir = comando =>
            {
                if (comando.Contains("v fin si", StringComparison.Ordinal))
                    EscribirConfig(OtroWeb);
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.InformarHerramientaAsync("web")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = error.Message.Should().Contain("ana@10.0.0.7:22").And.NotContain("ssh_info de");
        }

        // Con todo guardado (sin sondeo): el destino pasa a otro servidor mientras ssh_info espera a un ssh_set_cwd. No da lo
        // guardado de la sesión vieja.
        [Fact]
        public async Task Info_ConLoGuardado_DestinoCambiaMientrasEsperaAUnSetCwd_NoDaLoGuardado()
        {
            // Arrange
            _fabrica.HuellaHost = "ssh-ed25519 SHA256:misma-maquina";
            HerramientasSsh herramientas = Crear("");
            _ = await herramientas.InformarHerramientaAsync("web");
            int sondeos = ComandosEnviados("v fin si");
            Task<string> tarea;

            // Act
            using (CambioDirectorio cambio = _gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                tarea = herramientas.InformarHerramientaAsync("web");
                EscribirConfig(OtroWeb);
                // El ssh_set_cwd simulado se fija: sin la marca, lo que lo esperaba no se enviaría.
                cambio.MarcarFijado();
            }

            NativeSshException error = (await FluentActions.Awaiting(() => tarea.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = ComandosEnviados("v fin si").Should().Be(sondeos, "con todo guardado no se sondea");
        }

        // Los dos textos del atado (GestorSesiones.Atar): sin sesión al entrar y el destino cambiado, el de la configuración; con
        // la sesión de la entrada cerrada por ssh_disconnect, el de la sesión.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task Atar_DestinoCambiadoSinSesionYSesionCerrada_CadaUnoConSuTexto()
        {
            // Arrange
            HerramientasSsh herramientas = await CrearConEsperaAntesDeAtarAsync();
            _antesDeAtar = () =>
            {
                EscribirConfig(OtroWeb);
                return Task.CompletedTask;
            };
            NativeSshException cambiado = (await FluentActions.Awaiting(() => LlamarHerramienta(herramientas, "ssh_exec")).Should().ThrowAsync<NativeSshException>()).Which;
            EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.7\nHost fantasma\n  HostName noexiste.ejemplo\nHost *\n  User ana\n");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _antesDeAtar = async () => _ = await _gestor!.DesconectarAsync("web");

            // Act
            NativeSshException cerrada = (await FluentActions.Awaiting(() => LlamarHerramienta(HerramientasConEsperaAntesDeAtar(), "ssh_exec")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = cambiado.Message.Should().Be("No se ha hecho: al empezar la llamada el destino llevaba a ana@10.0.0.7:22 y ahora lleva a otra conexión (la configuración de ssh cambió durante la llamada), y la llamada no sigue en otra, así que no se ha enviado nada. Repite la llamada.");
            _ = cerrada.Message.Should().Be("No se ha hecho: la sesión con ana@10.0.0.7:22 en la que empezó la llamada se cerró o cambió (ssh_disconnect, o el destino lleva ahora a otra conexión) y la llamada no sigue en otra sesión, así que desde entonces no se ha enviado nada. Repite la llamada, pero la sesión nueva empezará en $HOME (el directorio fijado con ssh_set_cwd se olvidó con la anterior): si dependía de él (una ruta relativa o un comando), fíjalo antes con ssh_set_cwd o usa rutas absolutas.");
        }

        // Una escritura volcada por el shell cuya preparación el shell rechaza en la puerta del protocolo (997): no se creó
        // ningún temporal, así que no se busca uno por su nombre para borrarlo.
        [Fact]
        public async Task VolcadoPorElShell_PreparacionRechazadaEnLaPuerta_NoBuscaUnTemporalPorSuNombre()
        {
            // Arrange
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _guionExtra = comando => comando.Contains(AgujaPrepararSubida, StringComparison.Ordinal) ? new RespuestaFalsa(string.Empty, MarcadorFin.CodigoEnvioIncompleto) : null;
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("web", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("El comando NO se ejecutó").And.NotContain("No se pudo comprobar si la preparación");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("-\"$u\"/subidas/", StringComparison.Ordinal), "no se busca por su nombre un temporal que no se creó");
        }
    }
}
