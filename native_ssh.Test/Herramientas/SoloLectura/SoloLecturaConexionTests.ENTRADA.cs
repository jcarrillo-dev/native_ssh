using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Ssh;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // La llamada queda atada a la sesión que había al entrar también a través de las esperas previas al atado (la
    // comprobación de solo lectura, que puede resolver nombres por DNS, y la espera a los ssh_set_cwd en curso): si la sesión
    // que existía se cierra (ssh_disconnect) o el destino pasa a otra conexión durante esas esperas, la llamada falla sin
    // crear ni conectar otra sesión. Si no había ninguna y el destino cambia en medio, tampoco crea la del destino viejo.
    public sealed partial class SoloLecturaConexionTests
    {
        // Lo que pasa entre la entrada de la llamada y su atado: lo ejecuta una sola vez la comprobación de solo lectura por el
        // nombre (la entrada 'retraso.ejemplo', que se resuelve en cada comprobación) cuando la prueba lo arma.
        private Func<Task>? _antesDeAtar;

        private const string HerramientaSubidaPrueba = "ssh_upload_file";

        // Herramientas con NATIVE_SSH_SOLO_LECTURA='retraso.ejemplo' (10.0.0.5, que no es ningún destino de estas pruebas), la
        // configuración de ssh de la clase, canales que admiten flujo (la subida) y en la bandeja de envío 'subida.bin'.
        private async Task<HerramientasSsh> CrearConEsperaAntesDeAtarAsync()
        {
            DestinosSoloLectura destinos = DestinosConEsperaAntesDeAtar();
            string rutaBandeja = Path.Combine(_directorio, "bandeja_atar");
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = destinos, SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(), ConfiguracionSsh = Path.Combine(_directorio, "config"), RutaBandeja = rutaBandeja };
            _opciones = opciones;
            _gestor = new GestorSesiones(new FabricaConFlujoDeCanal(_fabrica), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorConfiguracionSsh(opciones, NullLogger<ResolutorConfiguracionSsh>.Instance));
            string envio = Path.Combine(rutaBandeja, NativeSsh.Seguridad.Bandeja.BandejaLocal.NombreEnvio);
            _ = Directory.CreateDirectory(envio);
            File.SetUnixFileMode(rutaBandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(envio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllBytesAsync(Path.Combine(envio, "subida.bin"), []);
            return new HerramientasSsh(_gestor, opciones);
        }

        // Una lista recién leída: la resolución de una entrada se recuerda un rato (DestinosSoloLectura), y la de la llamada que
        // se prueba tiene que llegar al resolver.
        private DestinosSoloLectura DestinosConEsperaAntesDeAtar()
        {
            // El gancho se espera (no se bloquea el hilo en él): lo que hace es asíncrono, y bloquear un hilo del grupo mientras
            // corre la resolución, con su plazo, era sensible a la carga.
            async Task<IPAddress[]> Resolver(string nombre, CancellationToken token)
            {
                if (nombre == "retraso.ejemplo" && Interlocked.Exchange(ref _antesDeAtar, null) is { } antes)
                    await antes();
                return [IPAddress.Parse("10.0.0.5")];
            }

            _ = DestinosSoloLectura.TryParsear("retraso.ejemplo", out DestinosSoloLectura destinos, out string? error, Resolver).Should().BeTrue(error);
            return destinos;
        }

        // Las herramientas de la llamada que se prueba, sobre el mismo gestor, con la lista recién leída.
        private HerramientasSsh HerramientasConEsperaAntesDeAtar() => new(_gestor!, _opciones! with { SoloLectura = DestinosConEsperaAntesDeAtar() });

        private static Task LlamarHerramienta(HerramientasSsh herramientas, string herramienta) => herramienta switch
        {
            "ssh_exec" => herramientas.EjecutarAsync("web", "touch rel.txt", esperarSegundos: 10),
            "ssh_write_file" => herramientas.EscribirArchivoAsync("web", "rel.txt", "x", overwrite: true),
            "ssh_replace_file_content" => herramientas.ReemplazarContenidoArchivoAsync("web", "rel.txt", targetContent: "hola", replacementContent: "adios"),
            HerramientaSubidaPrueba => herramientas.SubirArchivoAsync("web", "subida.bin", "rel.bin", esperarSegundos: 10),
            "ssh_set_cwd" => herramientas.FijarDirectorioAsync("web", "/proyecto/b"),
            "ssh_logs" => herramientas.LeerLogsAsync("web", "systemd", "web"),
            "ssh_info" => herramientas.InformarHerramientaAsync("web"),
            _ => throw new ArgumentOutOfRangeException(nameof(herramienta), herramienta, null)
        };

        // ssh_disconnect cierra la sesión (con su directorio de trabajo) mientras la llamada comprueba el solo lectura, antes de
        // atarse: la llamada no abre otra en $HOME ni ejecuta nada en ella.
        [Theory]
        [InlineData("ssh_exec")]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_replace_file_content")]
        [InlineData(HerramientaSubidaPrueba)]
        [InlineData("ssh_set_cwd")]
        [InlineData("ssh_logs")]
        [InlineData("ssh_info")]
        [Trait("Categoria", "SoloLinux")]
        public async Task DisconnectAntesDeAtar_NoAbreOtraSesion(string herramienta)
        {
            // Arrange
            HerramientasSsh herramientas = await CrearConEsperaAntesDeAtarAsync();
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            int comandos = _fabrica.Ultima!.Comandos.Count;
            _antesDeAtar = async () => _ = await _gestor!.DesconectarAsync("web");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => LlamarHerramienta(HerramientasConEsperaAntesDeAtar(), herramienta)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = Volatile.Read(ref _antesDeAtar).Should().BeNull($"ssh_disconnect se lanzó entre la entrada y el atado ({error.Message})");
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = error.Message.Should().Contain("ana@10.0.0.7:22");
            _ = _fabrica.Conexiones.Should().Be(1, "no se abre otra conexión tras ssh_disconnect");
            _ = _gestor!.ListarSesiones().Should().BeEmpty("la llamada no crea otra sesión");
            _ = _fabrica.Ultima.Comandos.Count.Should().Be(comandos, "no se envía nada a ninguna sesión");
        }

        // Lo mismo sin sesión previa del destino (la entrada no tiene sesión existente): un ssh_disconnect del destino entre la
        // entrada y el atado. La llamada no crea la sesión después del corte ni conecta. Para ssh_info, que entra, espera a los
        // cambios de directorio y comprueba el solo lectura antes de atar (HerramientasSsh.INFO.cs).
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task DisconnectAntesDeAtar_SinSesionPrevia_SshInfoNoCreaLaSesion()
        {
            // Arrange
            _ = await CrearConEsperaAntesDeAtarAsync();
            _antesDeAtar = async () => _ = await _gestor!.DesconectarAsync("web");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => LlamarHerramienta(HerramientasConEsperaAntesDeAtar(), "ssh_info")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = Volatile.Read(ref _antesDeAtar).Should().BeNull($"ssh_disconnect se lanzó entre la entrada y el atado ({error.Message})");
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = error.Message.Should().Contain("ana@10.0.0.7:22");
            _ = _fabrica.Conexiones.Should().Be(0, "no se conecta tras ssh_disconnect");
            _ = _gestor!.ListarSesiones().Should().BeEmpty("la llamada no crea la sesión después del corte");
        }


        // Sin sesión para el destino, la configuración de ssh lo lleva a otro servidor mientras la llamada comprueba el solo
        // lectura: la llamada no crea (ni deja creada) la sesión del destino viejo, ni conecta con él.
        [Theory]
        [InlineData("ssh_exec")]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_replace_file_content")]
        [InlineData(HerramientaSubidaPrueba)]
        [InlineData("ssh_set_cwd")]
        [InlineData("ssh_logs")]
        [InlineData("ssh_info")]
        [Trait("Categoria", "SoloLinux")]
        public async Task DestinoCambiaAntesDeAtar_SinSesionPrevia_NoCreaLaDelDestinoViejo(string herramienta)
        {
            // Arrange
            HerramientasSsh herramientas = await CrearConEsperaAntesDeAtarAsync();
            _antesDeAtar = () =>
            {
                EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.8\nHost *\n  User ana\n");
                return Task.CompletedTask;
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => LlamarHerramienta(herramientas, herramienta)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = Volatile.Read(ref _antesDeAtar).Should().BeNull("el destino cambió entre la entrada y el atado");
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = error.Message.Should().Contain("ana@10.0.0.7:22").And.NotContain("10.0.0.8");
            _ = _fabrica.Conexiones.Should().Be(0);
            _ = _gestor!.ListarSesiones().Should().BeEmpty("no queda creada la sesión del destino viejo");
        }

        // ssh_info con lo guardado de la sesión: si el destino pasa a otra conexión durante la comprobación de solo lectura, no
        // devuelve lo guardado de la vieja como si fuera del destino.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task Info_ConLoGuardado_DestinoCambiaDuranteLaComprobacion_NoDevuelveLoDeLaSesionVieja()
        {
            // Arrange
            _fabrica.HuellaHost = "ssh-ed25519 SHA256:misma-maquina";
            HerramientasSsh herramientas = await CrearConEsperaAntesDeAtarAsync();
            _ = await herramientas.InformarHerramientaAsync("web");
            _antesDeAtar = () =>
            {
                EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.8\nHost *\n  User ana\n");
                return Task.CompletedTask;
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => HerramientasConEsperaAntesDeAtar().InformarHerramientaAsync("web")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = Volatile.Read(ref _antesDeAtar).Should().BeNull("el destino cambió durante la comprobación");
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = _fabrica.Conexiones.Should().Be(1);
        }

        // ssh_info ya atado espera a un ssh_set_cwd en curso y, mientras, la configuración de ssh lleva el destino a otra conexión:
        // no sondea la sesión vieja (el sondeo de cada sección va por un canal exec en ella).
        [Fact]
        public async Task Info_DestinoCambiaMientrasEsperaAUnSetCwd_NoSondeaLaSesionVieja()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            int sondeos = ComandosEnviados("v fin si");

            // Act
            Task<string> tarea;
            using (CambioDirectorio cambio = _gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                tarea = herramientas.InformarHerramientaAsync("web", herramienta: "ssh_search");
                EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.8\nHost *\n  User ana\n");
                // El ssh_set_cwd simulado se fija: sin la marca, lo que lo esperaba no se enviaría.
                cambio.MarcarFijado();
            }

            NativeSshException error = (await FluentActions.Awaiting(() => tarea.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = ComandosEnviados("v fin si").Should().Be(sondeos, "no se sondea la sesión que ya no es la del destino");
            _ = _fabrica.Conexiones.Should().Be(1);
        }

        // ssh_logs con docker: el destino pasa a solo lectura entre la cabecera y el cuerpo y, a la vez, la configuración de ssh
        // lo lleva a otro servidor. La repetición en solo lectura va en la sesión de la llamada: como ya no es la del destino,
        // falla sin abrir otra ni leer los logs del otro servidor.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Logs_RepeticionEnSoloLectura_DestinoCambiado_NoLeeDeOtroServidor(bool isGuardarLocal)
        {
            // Arrange
            int enCuerpo = 0;
            Task<IPAddress[]> ResolverEnSesion(string nombre, CancellationToken token)
            {
                if (nombre == "protegido.ejemplo" && Interlocked.Exchange(ref enCuerpo, 0) == 1)
                    EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.8\nHost *\n  User ana\n");
                return Task.FromResult(new[] { IPAddress.Parse("10.0.0.7") });
            }

            _ = DestinosSoloLectura.TryParsear("10.0.0.5", out DestinosSoloLectura destinos, out string? error, ResolverFalso).Should().BeTrue(error);
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", SoloLectura = destinos, SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(ResolverEnSesion), ConfiguracionSsh = Path.Combine(_directorio, "config"), RutaBandeja = Path.Combine(_directorio, "bandeja") };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, new ResolutorConfiguracionSsh(opciones, NullLogger<ResolutorConfiguracionSsh>.Instance));
            HerramientasSsh herramientas = new(_gestor, opciones);
            _guionExtra = comando =>
            {
                const string Aguja = "__NS_LOGS_";
                if (!comando.Contains(Aguja, StringComparison.Ordinal))
                    return null;
                int posicion = comando.IndexOf(Aguja, StringComparison.Ordinal) + Aguja.Length;
                string marca = $"{Aguja}{comando[posicion..(posicion + 32)]}__\n";
                return comando.Contains("v fin si", StringComparison.Ordinal)
                    ? new RespuestaFalsa($"{marca}docker={B64("/usr/bin/docker")}\ndockertipo={B64("binario")}\ndockerreal={B64("/usr/bin/docker")}\ndockerespodman={B64("no")}\ndockermarcapodman={B64("no")}\ndockercontexto={B64("defecto")}\ndockermarca={B64("si")}\ndockersocket={B64("/run/docker.sock")}\ndockersocketreal={B64("/run/docker.sock")}\ndockeracceso={B64("si")}\ninspcodigo={B64("0")}\ninsp={B64("running|0|2026-01-01T00:00:00Z")}\nfin=c2k=\n")
                    : new RespuestaFalsa($"{marca}2026-11-08T00:00:00Z linea_de_otro_servidor\n");
            };
            int cabeceras = 0;
            _alRecibir = comando =>
            {
                if (comando.Contains("docker container inspect", StringComparison.Ordinal) && Interlocked.Increment(ref cabeceras) == 1)
                {
                    Volatile.Write(ref enCuerpo, 1);
                    _ = opciones.SoloLecturaEnSesion.TryAnadir("protegido.ejemplo", out _, "protegido.ejemplo");
                }
            };

            // Act
            NativeSshException excepcion = (await FluentActions.Awaiting(() => herramientas.LeerLogsAsync("web", "docker", "miapp", guardarLocal: isGuardarLocal)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = Volatile.Read(ref cabeceras).Should().Be(1, "la cabecera solo corrió en la sesión de la llamada");
            _ = excepcion.InnerException.Should().BeOfType<OtraSesionException>(excepcion.Message);
            _ = excepcion.Message.Should().Contain("ana@10.0.0.7:22").And.NotContain("10.0.0.8");
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor.ListarSesiones().Should().ContainSingle();
        }

        // ssh_set_cwd("") en un destino de solo lectura: mientras espera a un ssh_set_cwd anterior, el alias pasa a otro
        // servidor. No toca la sesión vieja ni dice que restableció nada.
        [Fact]
        public async Task SetCwdVueltaAHome_SoloLectura_DestinoCambiaDuranteLaEspera_NoTocaLaSesionVieja()
        {
            // Arrange
            EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost replica\n  HostName 10.0.0.6\nHost *\n  User ana\n");
            HerramientasSsh herramientas = Crear("10.0.0.5, 10.0.0.6");
            _ = (await herramientas.FijarDirectorioAsync("prod", "/srv/a")).Directorio.Should().Be("/srv/a");
            _ = (await herramientas.FijarDirectorioAsync("replica", "/srv/b")).Directorio.Should().Be("/srv/b");
            SesionShell vieja = _gestor!.ObtenerSesion("prod");
            SesionShell nueva = _gestor.ObtenerSesion("replica");

            // Act
            Task<ResultadoDirectorioTrabajo> tarea;
            using (_gestor.CambiosDirectorio.Iniciar(vieja.Destino.ClaveSesion))
            {
                tarea = herramientas.FijarDirectorioAsync("prod", "");
                _ = tarea.IsCompleted.Should().BeFalse();
                EscribirConfig("Host prod\n  HostName 10.0.0.6\nHost replica\n  HostName 10.0.0.6\nHost *\n  User ana\n");
            }

            NativeSshException error = (await FluentActions.Awaiting(() => tarea.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = vieja.DirectorioTrabajo.Should().Be("/srv/a");
            _ = nueva.DirectorioTrabajo.Should().Be("/srv/b");
        }

        // ssh_set_cwd en un destino de solo lectura (sin shell): el alias pasa a otro servidor mientras se valida la ruta. El
        // directorio no se fija en la sesión vieja, que nadie validó para el destino.
        [Fact]
        public async Task SetCwdSinShell_DestinoCambiaDuranteLaValidacion_NoFijaNadaEnLaSesionVieja()
        {
            // Arrange
            EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost replica\n  HostName 10.0.0.6\nHost *\n  User ana\n");
            HerramientasSsh herramientas = Crear("10.0.0.5, 10.0.0.6");
            _ = (await herramientas.FijarDirectorioAsync("prod", "/srv/a")).Directorio.Should().Be("/srv/a");
            SesionShell vieja = _gestor!.ObtenerSesion("prod");
            _alRecibir = comando =>
            {
                if (comando.Contains("ruta='/srv/c'", StringComparison.Ordinal))
                    EscribirConfig("Host prod\n  HostName 10.0.0.6\nHost replica\n  HostName 10.0.0.6\nHost *\n  User ana\n");
            };

            // Act
            _ = await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("prod", "/srv/c")).Should().ThrowAsync<NativeSshException>();

            // Assert
            _ = vieja.DirectorioTrabajo.Should().Be("/srv/a", "la sesión vieja no es ya la del destino: no se le fija nada");
        }

        // ssh_disconnect cierra la sesión mientras ssh_set_cwd espera a otro ssh_set_cwd en curso: no abre otra sesión.
        [Fact]
        public async Task SetCwd_DisconnectMientrasEsperaAOtroCambio_NoAbreOtraSesion()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("10.0.0.5");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            // Act
            Task<ResultadoDirectorioTrabajo> tarea;
            using (_gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                tarea = herramientas.FijarDirectorioAsync("web", "/proyecto/b");
                _ = await herramientas.DesconectarAsync("web");
            }

            NativeSshException error = (await FluentActions.Awaiting(() => tarea.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.InnerException.Should().BeOfType<OtraSesionException>(error.Message);
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor.ListarSesiones().Should().BeEmpty();
        }
    }
}
