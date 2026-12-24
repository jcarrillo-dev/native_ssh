using System.Linq;
using System.Net;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // ssh_info y ssh_logs cuando no se pudo comprobar si el destino es de solo lectura (fallo cerrado): no lo dan por
    // comprobado y nombran ssh_set_cwd entre lo que se rechaza.
    public sealed partial class SoloLecturaConexionTests
    {
        // Ya conectada y sin saber a qué dirección: ssh_info dice que no se pudo comprobar, con la causa, y que ssh_set_cwd
        // también se rechaza (en el estado y en la línea del shell).
        [Fact]
        public async Task Info_SesionConDireccionDesconocida_DiceQueNoSePudoComprobarYNombraSetCwd()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => null;
            HerramientasSsh herramientas = Crear("10.0.0.1", isConConfiguracion: false);
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "/etc/hostname");

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", detalle: true);

            // Assert
            _ = info.Should().Contain($"no se pudo comprobar (no se sabe a qué dirección está conectada su sesión; configuración local de native_ssh, {DestinosSoloLectura.Variable}): ssh_exec, ssh_input, las escrituras y ssh_set_cwd se rechazan por seguridad mientras tanto")
                .And.Contain("; ssh_exec, ssh_input y ssh_set_cwd se rechazan (no se pudo comprobar si es de solo lectura).")
                .And.NotContain("solo lectura: sí");
        }

        // Sin conectar, la comprobación por el nombre pasa; al abrir el canal del sondeo no se sabe a qué dirección va la
        // conexión: ssh_info no afirma que sea de solo lectura y da la causa, como sin escrituras en el sondeo.
        [Fact]
        public async Task Info_ConexionNuevaSinDireccion_DiceQueNoSePudoComprobarYNombraSetCwd()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => null;
            HerramientasSsh herramientas = Crear("10.0.0.1", isConConfiguracion: false);

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", detalle: true);

            // Assert
            _ = info.Should().Contain($"solo lectura: no se pudo comprobar (no se sabe a qué dirección está conectada su sesión; configuración local de native_ssh, {DestinosSoloLectura.Variable}): ssh_exec, ssh_input, las escrituras y ssh_set_cwd se rechazan por seguridad mientras tanto")
                .And.Contain("; ssh_exec, ssh_input y ssh_set_cwd se rechazan (no se pudo comprobar si es de solo lectura).")
                .And.NotContain("solo lectura: sí");
        }

        // El sondeo de ssh_info con docker (que es podman) y podman en el PATH, además de lo de siempre; el candado, solo si el
        // sondeo lo prueba (con escrituras), como el script real.
        private static RespuestaFalsa? SondeoConPodman(string comando) =>
            comando.Contains("v fin si", StringComparison.Ordinal)
                ? new RespuestaFalsa($"podman={B64("/usr/bin/podman")}\ndocker={B64("/usr/bin/docker")}\ndockertipo={B64("podman")}\ndockerreal={B64("/usr/bin/podman")}\n{(comando.Contains("v candado ", StringComparison.Ordinal) ? "candado=c2k=\n" : string.Empty)}fin=c2k=\n")
                : null;

        private static string B64(string texto) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(texto));

        // Sin poder comprobar si es de solo lectura, ninguna sección da el destino por de solo lectura comprobado: las
        // transferencias, las escrituras y los logs dicen que no se pudo comprobar, como la cabecera y la línea del shell.
        [Fact]
        public async Task Info_SinComprobar_NingunaSeccionDaElDestinoPorDeSoloLectura()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => null;
            _guionExtra = SondeoConPodman;
            HerramientasSsh herramientas = Crear("10.0.0.1", isConConfiguracion: false);
            _ = await herramientas.LeerArchivoAsync("ventana.ejemplo", "/etc/hostname");

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", detalle: true);
            string escritura = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: "ssh_write_file");
            string subida = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: "ssh_upload_file");

            // Assert
            _ = info.Should().Contain("; ssh_upload_file se rechaza (no se pudo comprobar si es de solo lectura).")
                .And.Contain("se rechazan: no se pudo comprobar si el destino es de solo lectura (el candado no se ha comprobado).")
                .And.Contain("docker: instalado, pero el docker del PATH es podman («/usr/bin/podman»): en este destino, del que no se pudo comprobar si es de solo lectura, ssh_logs no lo usa (podman escribe en su almacén al consultarlo)")
                .And.Contain("podman: instalado, pero en este destino, del que no se pudo comprobar si es de solo lectura, ssh_logs no lo usa (podman escribe en su almacén al consultarlo)")
                .And.NotContain("destino de solo lectura").And.NotContain("(solo lectura)");
            _ = escritura.Should().Contain("se rechazan: no se pudo comprobar si el destino es de solo lectura (el candado no se ha comprobado).").And.NotContain("destino de solo lectura");
            _ = subida.Should().Contain("ssh_upload_file se rechaza (no se pudo comprobar si es de solo lectura)").And.NotContain("(solo lectura)");
        }

        // Con el solo lectura comprobado (la conexión va a una dirección de la lista), las mismas secciones lo dan por hecho.
        [Fact]
        public async Task Info_SoloLecturaComprobado_LasSeccionesLoDanPorHecho()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _guionExtra = SondeoConPodman;
            HerramientasSsh herramientas = Crear("10.0.0.9", isConConfiguracion: false);

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", detalle: true);

            // Assert
            _ = info.Should().Contain("; ssh_upload_file se rechaza (solo lectura).")
                .And.Contain("se rechazan: destino de solo lectura (el candado no se ha comprobado).")
                .And.Contain("docker: instalado, pero el docker del PATH es podman («/usr/bin/podman»): en este destino de solo lectura ssh_logs no lo usa (podman escribe en su almacén al consultarlo)")
                .And.Contain("podman: instalado, pero en este destino de solo lectura ssh_logs no lo usa (podman escribe en su almacén al consultarlo)")
                .And.NotContain("no se pudo comprobar");
        }

        // Sin conectar, el nombre resuelve a una dirección permitida pero la conexión que abre el sondeo va a una protegida:
        // con una sección sin escrituras (que no comprueba la dirección antes de abrir su canal), ssh_info vuelve a comprobar
        // con la conexión ya abierta y no calla el solo lectura que las demás herramientas aplicarán.
        [Theory]
        [InlineData("ssh_set_cwd")]
        [InlineData("ssh_exec")]
        [InlineData("ssh_upload_file")]
        [InlineData("ssh_logs")]
        public async Task Info_SesionNuevaQueConectaAUnaProtegida_LoDiceConCualquierHerramienta(string herramienta)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.5");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: herramienta);

            // Assert
            _ = info.Should().StartWith($"ssh_info de ana@ventana.ejemplo:22: solo lectura: sí (configuración local de native_ssh, {DestinosSoloLectura.Variable}): se rechazan ssh_exec, ssh_input, ssh_write_file, ssh_replace_file_content y ssh_upload_file.");
            _ = _fabrica.Conexiones.Should().Be(1, "la conexión la abre el sondeo, como antes");
        }

        // Lo mismo si la conexión que abre el sondeo no sabe a qué dirección va: dice que no se pudo comprobar.
        [Fact]
        public async Task Info_SesionNuevaSinDireccionConUnaSeccionSinEscrituras_DiceQueNoSePudoComprobar()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => null;
            HerramientasSsh herramientas = Crear("10.0.0.1", isConConfiguracion: false);

            // Act
            string info = await herramientas.InformarHerramientaAsync("ventana.ejemplo", herramienta: "ssh_set_cwd");

            // Assert
            _ = info.Should().Contain($"solo lectura: no se pudo comprobar (no se sabe a qué dirección está conectada su sesión; configuración local de native_ssh, {DestinosSoloLectura.Variable}): ssh_exec, ssh_input, las escrituras y ssh_set_cwd se rechazan por seguridad mientras tanto")
                .And.Contain("; ssh_exec, ssh_input y ssh_set_cwd se rechazan (no se pudo comprobar si es de solo lectura).");
        }

        // Una entrada que no se resuelve: ssh_info lo dice con el nombre y nombra ssh_set_cwd.
        [Fact]
        public async Task Info_EntradaQueNoResuelve_DiceQueRechazaEscriturasYSetCwd()
        {
            // Arrange
            _dns["web"] = IPAddress.Parse("10.0.0.7");
            HerramientasSsh herramientas = Crear("fantasma");

            // Act
            string info = await herramientas.InformarHerramientaAsync("web", detalle: true);

            // Assert
            _ = info.Should().Contain("no se pudo comprobar (no se resolvió noexiste.ejemplo; ")
                .And.Contain("): ssh_exec, ssh_input, las escrituras y ssh_set_cwd se rechazan por seguridad mientras tanto");
        }

        // La cabecera de ssh_logs (la comprobación del contenedor) con podman y con un docker que es podman, como el script
        // real: tras su marca, los datos en base64 y el resultado de inspect.
        private static RespuestaFalsa? CabeceraLogsConPodman(string comando)
        {
            const string Aguja = "__NS_LOGS_";
            if (!comando.Contains(Aguja, StringComparison.Ordinal) || !comando.Contains("v fin si", StringComparison.Ordinal))
                return null;
            int posicion = comando.IndexOf(Aguja, StringComparison.Ordinal) + Aguja.Length;
            return new RespuestaFalsa($"{Aguja}{comando[posicion..(posicion + 32)]}__\npodman={B64("/usr/bin/podman")}\ndocker={B64("/usr/bin/docker")}\ndockertipo={B64("podman")}\ndockerreal={B64("/usr/bin/podman")}\ndockeracceso={B64("si")}\ninspcodigo={B64("0")}\ninsp={B64("running|0|2026-01-01T00:00:00Z")}\nfin=c2k=\n");
        }

        // El destino pasa a solo lectura (ssh_set_readonly de su dirección, o de un nombre que no se resuelve: ya no se puede
        // comprobar) mientras corre la cabecera, que ya ejecutó inspect: el cuerpo se
        // rechaza sin enviarlo y el error no dice que no se envió nada, sino lo que ya se ejecutó (también con guardarLocal).
        [Theory]
        [InlineData("podman", false, "10.0.0.9", "La fuente podman se rechaza en ana@ventana.ejemplo:22: el destino pasó a ser de solo lectura entre la comprobación del contenedor y la lectura de sus logs, y podman escribe en su almacén (bloqueos y base de datos en el $HOME del usuario) incluso al leer los logs. La comprobación del contenedor ya ejecutó podman container inspect; los logs no se han leído. Pídele al usuario que los lea él.")]
        [InlineData("podman", false, "fantasma.ejemplo", "La fuente podman se rechaza en ana@ventana.ejemplo:22: ya no se pudo comprobar si el destino es de solo lectura entre la comprobación del contenedor y la lectura de sus logs, y podman escribe en su almacén (bloqueos y base de datos en el $HOME del usuario) incluso al leer los logs. La comprobación del contenedor ya ejecutó podman container inspect; los logs no se han leído. Pídele al usuario que los lea él.")]
        [InlineData("podman", true, "10.0.0.9", "La fuente podman se rechaza en ana@ventana.ejemplo:22: el destino pasó a ser de solo lectura entre la comprobación del contenedor y la lectura de sus logs, y podman escribe en su almacén (bloqueos y base de datos en el $HOME del usuario) incluso al leer los logs. La comprobación del contenedor ya ejecutó podman container inspect; los logs no se han leído. Pídele al usuario que los lea él.")]
        [InlineData("docker", false, "10.0.0.9", "La fuente docker se rechaza en ana@ventana.ejemplo:22: el destino pasó a ser de solo lectura entre la comprobación del contenedor y la lectura de sus logs: el docker del PATH es podman («/usr/bin/podman»), y podman escribe en su almacén (bloqueos y base de datos en el $HOME del usuario) incluso al leer los logs. La comprobación del contenedor ya ejecutó docker container inspect; los logs no se han leído. Pídele al usuario que los lea él.")]
        public async Task Logs_SoloLecturaActivadoEntreCabeceraYCuerpo_DiceLoQueYaSeEjecuto(string fuente, bool isGuardarLocal, string entrada, string esperado)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false, isEnSesionConDnsFalso: true);
            _guionExtra = CabeceraLogsConPodman;
            _alRecibir = comando =>
            {
                if (comando.Contains($"{fuente} container inspect", StringComparison.Ordinal))
                    _ = _opciones!.SoloLecturaEnSesion.TryAnadir(entrada, out _, entrada);
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.LeerLogsAsync("ventana.ejemplo", fuente, "web", guardarLocal: isGuardarLocal)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(esperado).And.NotContain("No se ha enviado nada").And.NotContain("No se ha ejecutado");
            _ = ComandosEnviados($"{fuente} container inspect").Should().Be(1, "solo la cabecera, que corrió con el destino escribible");
            _ = ComandosEnviados($"{fuente} logs").Should().Be(0, "el cuerpo no se envió");
        }

        // Con un docker que no es podman (el binario del cliente, con su marca y el socket de docker), pasar a solo lectura
        // entre la cabecera y el cuerpo no da el error de podman: se repite la llamada, ya como de solo lectura, y se leen los
        // logs.
        [Fact]
        public async Task Logs_SoloLecturaActivadoEntreCabeceraYCuerpoConUnDockerQueNoEsPodman_RepiteYLeeLosLogs()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false, isEnSesionConDnsFalso: true);
            _guionExtra = comando =>
            {
                const string Aguja = "__NS_LOGS_";
                if (!comando.Contains(Aguja, StringComparison.Ordinal))
                    return null;
                int posicion = comando.IndexOf(Aguja, StringComparison.Ordinal) + Aguja.Length;
                string marca = $"{Aguja}{comando[posicion..(posicion + 32)]}__\n";
                return comando.Contains("v fin si", StringComparison.Ordinal)
                    ? new RespuestaFalsa($"{marca}docker={B64("/usr/bin/docker")}\ndockertipo={B64("binario")}\ndockerreal={B64("/usr/bin/docker")}\ndockerespodman={B64("no")}\ndockermarcapodman={B64("no")}\ndockercontexto={B64("defecto")}\ndockermarca={B64("si")}\ndockersocket={B64("/run/docker.sock")}\ndockersocketreal={B64("/run/docker.sock")}\ndockeracceso={B64("si")}\ninspcodigo={B64("0")}\ninsp={B64("running|0|2026-01-01T00:00:00Z")}\nfin=c2k=\n")
                    : new RespuestaFalsa($"{marca}linea del contenedor\n");
            };
            _alRecibir = comando =>
            {
                if (comando.Contains("docker container inspect", StringComparison.Ordinal))
                    _ = _opciones!.SoloLecturaEnSesion.TryAnadir("10.0.0.9", out _, "10.0.0.9");
            };

            // Act
            string logs = await herramientas.LeerLogsAsync("ventana.ejemplo", "docker", "web");

            // Assert
            _ = logs.Should().Contain("linea del contenedor").And.NotContain("se rechaza");
            _ = _fabrica.Ultima!.Comandos.Count(c => c.Contains("__NS_LOGS_", StringComparison.Ordinal) && c.Contains("v fin si", StringComparison.Ordinal)).Should().Be(2, "la cabecera de la llamada y la de la repetición");
        }

        // Lo comprobado en una lista manda sobre lo que otra no pudo comprobar: con una entrada de NATIVE_SSH_SOLO_LECTURA que
        // no se resuelve y el destino activado con ssh_set_readonly, ssh_info dice «sí (activado…)», no «no se pudo comprobar».
        [Fact]
        public async Task Info_EntradaQueNoResuelveYDestinoActivado_ManaLoActivado()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("fantasma");
            _ = await herramientas.ActivarSoloLectura("10.0.0.7");

            // Act
            string info = await herramientas.InformarHerramientaAsync("10.0.0.7", detalle: true);

            // Assert
            _ = info.Should().StartWith("ssh_info de ana@10.0.0.7:22: solo lectura: sí (activado en esta sesión con ssh_set_readonly): se rechazan ssh_exec, ssh_input, ssh_write_file, ssh_replace_file_content y ssh_upload_file.")
                .And.NotContain("no se pudo comprobar");
        }

        // Si ninguna lista lo confirma y las dos no pudieron comprobarlo, el rechazo es el de la primera (la configuración
        // local), no el de lo activado en la sesión.
        [Fact]
        public async Task Rechazo_LasDosListasSinComprobar_DaElDeLaPrimera()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("fantasma", isEnSesionConDnsFalso: true);
            _ = _opciones!.SoloLecturaEnSesion.TryAnadir("otro.fantasma", out string? errorAlta, "otro.fantasma").Should().BeTrue(errorAlta);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EjecutarAsync("web", "touch marca")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be(DestinosSoloLectura.MensajeNoComprobado("ana@10.0.0.7:22", "ssh_exec", "noexiste.ejemplo", entrada: "fantasma"))
                .And.NotContain("otro.fantasma");
        }

        // ssh_logs con podman: el nombre resuelve a una dirección permitida y la conexión va a una protegida; el rechazo lo dice
        // como hecho, no como «no se pudo comprobar».
        [Fact]
        public async Task Logs_PodmanConConexionAUnaProtegida_DiceQueLaConexionVaAUnaDeSoloLectura()
        {
            // Arrange
            _dns["otra.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => IPAddress.Parse("10.0.0.1");
            HerramientasSsh herramientas = Crear("10.0.0.1", isConConfiguracion: false);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.LeerLogsAsync("otra.ejemplo", "podman", "mi-contenedor")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be("La fuente podman se rechaza en ana@otra.ejemplo:22: la conexión va a una dirección de solo lectura (de la configuración local de native_ssh o activada con ssh_set_readonly), y podman escribe en su almacén (bloqueos y base de datos en el $HOME del usuario) incluso al leer los logs. No se ha enviado nada. Pídele al usuario que los lea él.");
            _ = ComandosEnviados("podman").Should().Be(0);
        }

        // ssh_logs con podman: al conectar no se sabe a qué dirección va la conexión; el rechazo dice que no se pudo comprobar.
        [Fact]
        public async Task Logs_PodmanConConexionSinDireccion_DiceQueNoSePudoComprobar()
        {
            // Arrange
            _dns["otra.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.DireccionRemota = _ => null;
            HerramientasSsh herramientas = Crear("10.0.0.1", isConConfiguracion: false);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.LeerLogsAsync("otra.ejemplo", "podman", "mi-contenedor")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("La fuente podman se rechaza en ana@otra.ejemplo:22: no se pudo comprobar si la conexión va a una dirección de solo lectura (de la configuración local de native_ssh o activada con ssh_set_readonly), y podman escribe");
        }
    }
}
