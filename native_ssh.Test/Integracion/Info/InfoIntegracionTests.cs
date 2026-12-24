using System.Diagnostics.CodeAnalysis;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Info
{
    // ssh_info contra el sshd local: lo guardado y lo recién comprobado, una sección por herramienta, la verdad de la sección
    // de ssh_search (el mismo motor que la búsqueda usa de verdad), sin direcciones IP, y la prueba de cobertura con el
    // tools/list del binario.
    [Collection(ColeccionSshd.Nombre)]
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed class InfoIntegracionTests : IAsyncLifetime
    {
        private readonly SshdLocal _sshd;
        private readonly GestorSesiones _gestor;
        private readonly FabricaMedidora _fabrica;
        private readonly HerramientasSsh _herramientas;

        public InfoIntegracionTests(SshdLocal sshd)
        {
            _sshd = sshd;
            OpcionesNativeSsh opciones = sshd.Opciones();
            _fabrica = new FabricaMedidora(sshd.Fabrica(opciones));
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        private string Destino => _sshd.Destino.Clave;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        private int Sondeos => _fabrica.Exec.Count(e => ScriptExec.Decodificar(e.Comando).Contains("v fin si", StringComparison.Ordinal));

        [Fact]
        public async Task SinParametros_LaPrimeraVezComprueba_LaSegundaDaLoGuardado()
        {
            // Act
            string primera = await _herramientas.InformarHerramientaAsync(Destino);
            int sondeosTrasPrimera = Sondeos;
            string segunda = await _herramientas.InformarHerramientaAsync(Destino);

            // Assert
            _ = sondeosTrasPrimera.Should().Be(1);
            _ = Sondeos.Should().Be(1, "la segunda vez no se pregunta al servidor");
            foreach (string seccion in (string[])["sistema (", "ssh_search (", "ssh_find, ssh_list_dir (", "ssh_read_file, ssh_stat (", "ssh_upload_file, ssh_download_file (", "ssh_write_file, ssh_replace_file_content (", "ssh_exec, ssh_input, ssh_output, ssh_cancel, ssh_set_cwd (", "ssh_logs ("])
            {
                _ = primera.Should().Contain($"\n{seccion}recién comprobado, ");
                _ = segunda.Should().Contain($"\n{seccion}guardado, comprobado a las ");
            }

            _ = primera.Should().Contain("datos del servidor, fuera del ámbito de native_ssh").And.NotContain("Aviso: lo guardado");
            _ = primera[primera.IndexOf('\n', StringComparison.Ordinal)..].Should().NotContain("127.0.0.1", "la cabecera lleva el destino pedido, pero ninguna sección da direcciones").And.NotContain("  - ");
        }

        [Fact]
        public async Task Herramienta_RecalculaSoloSuSeccion()
        {
            // Arrange
            _ = await _herramientas.InformarHerramientaAsync(Destino);

            // Act
            string busqueda = await _herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search");

            // Assert
            _ = Sondeos.Should().Be(2);
            _ = busqueda.Should().Contain("\nssh_search (recién comprobado, ").And.NotContain("\nsistema (").And.NotContain("ssh_find");
        }

        [Fact]
        public async Task HerramientaSinSeccion_ErrorSinEnviarNada()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_status")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("no es una herramienta con sección").And.Contain("ssh_status (solo informa").And.Contain("No se ha enviado nada");
            _ = _fabrica.Exec.Should().BeEmpty();
        }

        // La sección de ssh_search dice el motor que la búsqueda usa de verdad en este servidor (la misma comprobación).
        [Fact]
        public async Task SeccionDeBusqueda_EsElMotorQueUsaLaBusqueda()
        {
            // Act
            string info = await _herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search");
            string busqueda = await _herramientas.BuscarAsync(Destino, "root", "/etc/passwd");

            // Assert
            string motor = busqueda[(busqueda.LastIndexOf("[motor: ", StringComparison.Ordinal) + 8)..].TrimEnd(']', '\n');
            string esperado = motor switch
            {
                "rg" => "): rg «",
                "grep -P" => "): grep -P (PCRE",
                "grep -E" => "): grep -E (ERE",
                _ => throw new InvalidOperationException($"motor inesperado: {motor}")
            };
            _ = info.Should().Contain(esperado);
        }

        [Fact]
        public async Task Detalle_DaLosSieteDatosYLosDeLaSesion()
        {
            // Act
            string info = await _herramientas.InformarHerramientaAsync(Destino, detalle: true);

            // Assert
            _ = info.Should().Contain("  - hora: ").And.Contain("  - espacio en «").And.Contain("  - /tmp: montaje «").And.Contain("  - servicios: PID 1 «")
                .And.Contain("  - idioma de los comandos sin terminal: LANG").And.Contain("  - arranque del shell: ").And.Contain("  - límites: el servidor no ha rechazado ningún canal en esta sesión (native_ssh abre como mucho 4 canales exec además del shell, y uno más mientras interrumpe una orden)")
                .And.Contain($"  - native_ssh {IdentidadServidor.Version}: ").And.Contain("  - solo lectura: no").And.Contain("clave de host ")
                .And.Contain("SHA256:").And.Contain("servidor SSH: «SSH-2.0-OpenSSH").And.Contain("  - sondeo: ").And.Contain("con candado");
            _ = info[info.IndexOf('\n', StringComparison.Ordinal)..].Should().NotContain("127.0.0.1", "la cabecera lleva el destino pedido, pero ninguna sección da direcciones").And.NotContain(Environment.MachineName + ".");
        }

        // El directorio de trabajo es estado local de native_ssh: tras ssh_set_cwd, lo guardado dice el vigente. (El shell se
        // abre antes: con él cambia el PATH de los canales exec, y lo comprobado con otro PATH se vuelve a comprobar.)
        [Fact]
        public async Task TrasSetCwd_LoGuardadoDiceElDirectorioVigente()
        {
            // Arrange
            _ = await _herramientas.EjecutarAsync(Destino, "true", esperarSegundos: 30);
            _ = await _herramientas.InformarHerramientaAsync(Destino);
            _ = await _herramientas.FijarDirectorioAsync(Destino, "/tmp");

            // Act
            string texto = await _herramientas.InformarHerramientaAsync(Destino, detalle: true);

            // Assert
            _ = Sondeos.Should().Be(1, "la segunda sale de lo guardado");
            _ = texto.Should().Contain("(guardado, comprobado a las ").And.Contain("directorio de trabajo '/tmp'")
                .And.Contain("directorio de trabajo '/tmp' (ssh_set_cwd)");
        }

        // La sección de las escrituras dice lo que harán aquí, comprobado con sus mismas funciones (sha256sum y cp de GNU
        // en este sshd local).
        [Fact]
        public async Task SeccionDeEscritura_LaComprobacionYLaSobrescrituraSonLasDeLasEscrituras()
        {
            // Act
            string texto = await _herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_write_file");

            // Assert
            _ = texto.Should().Contain("sobrescritura atómica: cp copia y comprueba los atributos (probado aquí sobre un temporal")
                .And.Contain("contenido comprobado con sha256;").And.NotContain("desconocida");
        }

        // La sección de lectura dice el stat que usa ssh_stat, con su misma comprobación ('stat -c' en este sshd local).
        [Fact]
        public async Task SeccionDeLectura_ElStatEsElDeSshStat()
        {
            // Act
            string texto = await _herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_stat");

            // Assert
            _ = texto.Should().Contain("ssh_stat con 'stat -c' (GNU o compatible)").And.NotContain("desconocido");
        }

        // Tras ssh_info, ssh_search usa el motor guardado (su script no lleva las detecciones) y da el mismo motor.
        [Fact]
        public async Task TrasInfo_LaBusquedaUsaElMotorGuardadoSinDetectar()
        {
            // Arrange
            string antes = await _herramientas.BuscarAsync(Destino, "root", "/etc/passwd");
            _ = await _herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search");

            // Act
            string despues = await _herramientas.BuscarAsync(Destino, "root", "/etc/passwd");

            // Assert
            string[] busquedas = [.. _fabrica.Exec.Select(e => ScriptExec.Decodificar(e.Comando)).Where(s => s.Contains("__NS_MOTOR_", StringComparison.Ordinal))];
            _ = busquedas.Should().HaveCount(2);
            _ = busquedas[0].Should().Contain(DeteccionesServidor.CondicionRg);
            _ = busquedas[1].Should().NotContain(DeteccionesServidor.CondicionRg).And.NotContain(DeteccionesServidor.CondicionGrepGnu);
            _ = despues[despues.LastIndexOf("[motor: ", StringComparison.Ordinal)..].Should().Be(antes[antes.LastIndexOf("[motor: ", StringComparison.Ordinal)..]);
        }

        // Prueba de cobertura: toda herramienta de tools/list tiene sección en ssh_info o está en la lista de las que no la
        // necesitan, con su motivo; y ninguna de las dos listas nombra una herramienta que ya no existe.
        [Fact]
        public async Task Cobertura_CadaHerramientaDeToolsListTieneSeccionOMotivo()
        {
            // Arrange
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>());

            // Act
            string[] herramientas = await cliente.ListarHerramientasAsync();

            // Assert
            _ = herramientas.Should().Contain("ssh_info").And.HaveCountGreaterThan(10);
            foreach (string herramienta in herramientas)
            {
                bool isConSeccion = HerramientasSsh.SeccionDeHerramienta.Any(s => s.Herramienta == herramienta);
                bool isSinSeccion = HerramientasSsh.HerramientasSinSeccion.Any(s => s.Herramienta == herramienta && s.Motivo.Length > 10);
                _ = (isConSeccion ^ isSinSeccion).Should().BeTrue($"{herramienta} debe tener sección en ssh_info o estar en HerramientasSinSeccion con su motivo (y no las dos)");
            }

            foreach ((string herramienta, _) in HerramientasSsh.SeccionDeHerramienta)
                _ = herramientas.Should().Contain(herramienta);
            foreach ((string herramienta, _) in HerramientasSsh.HerramientasSinSeccion)
                _ = herramientas.Should().Contain(herramienta);
        }
    }
}
