using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Shell
{
    // Una orden que deja texto en PS1 o en PS0 (activar un entorno virtual de Python, volver a cargar ~/.bashrc). Bash escribe PS1
    // en el terminal antes de leer cada línea y PS0 después, así que se colaban en la respuesta de la petición siguiente: la
    // salida de cada ssh_exec llevaba el prompt delante, y ssh_set_cwd y ssh_replace_file_content, que leen la suya entre
    // marcadores, fallaban siempre desde ahí. La red del prompt los vacía antes de que bash los escriba. Con sshd propio (bash y
    // terminal reales).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class PromptDelUsuarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string LosDos = "PS1='(venv) ' PS0='[cero] '";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_prompt_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private HerramientasSsh Herramientas()
        {
            _sshd = new SshdPropio(string.Empty);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { PrefijoGuardado = Path.Combine(_directorio, "native_ssh") };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones) { TimeoutForzado = TimeSpan.FromSeconds(20) };
        }

        private string Destino => _sshd!.Sshd.Destino.Clave;

        private async Task<ResultadoComando> ExecAsync(HerramientasSsh h, string comando, bool guardarSalida = false)
        {
            ResultadoComando r = await h.EjecutarAsync(Destino, comando, 20, 20, guardarSalida: guardarSalida).ComoComando();
            salida.WriteLine($"{comando}: {r.Estado} rc={r.CodigoSalida} [{r.Salida}] {r.Aviso}");
            return r;
        }

        // Cada herramienta, justo después de la orden que deja el prompt: la salida es la del comando, sin el prompt, y las que leen
        // entre marcadores van. La penúltima es lo que hace el 'activate' de 'python -m venv' con el prompt.
        [Theory]
        [InlineData("PS1='(venv) '")]
        [InlineData("export PS1='(venv) '")]
        [InlineData("PS0='[cero] '")]
        [InlineData(LosDos)]
        [InlineData("PS1='$(echo CARO) '")]
        [InlineData("PS1='\\n[\\u@\\h]\\n\\$ '")]
        [InlineData("set -e; " + LosDos)]
        [InlineData("set -u; unset PS0; PS1='(venv) '")]
        [InlineData("set -u; unset PS1; PS0='[cero] '")]
        [InlineData("set -o posix; " + LosDos)]
        [InlineData("_OLD_VIRTUAL_PS1=\"${PS1:-}\"; PS1=\"(venv) ${PS1:-}\"; export PS1; hash -r 2>/dev/null")]
        [InlineData("trap 'true' DEBUG; " + LosDos)]
        public async Task OrdenQueDejaUnPrompt_LaSalidaNoLoLlevaYLasHerramientasVan(string orden)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string sub = Directory.CreateDirectory(Path.Combine(_directorio, "sub")).FullName;
            string reemplazado = Path.Combine(_directorio, "reemplazado.txt");
            string nuevo = Path.Combine(_directorio, "nuevo.txt");
            await File.WriteAllTextAsync(reemplazado, "valor=VIEJO\n");
            string? directorio = null;

            // Act
            ResultadoComando deja = await ExecAsync(h, orden);
            ResultadoComando primera = await ExecAsync(h, "echo limpio");
            ResultadoComando segunda = await ExecAsync(h, "echo limpio");
            _ = await ExecAsync(h, orden);
            Exception? cwd = await Record.ExceptionAsync(async () => directorio = (await h.FijarDirectorioAsync(Destino, sub)).Directorio);
            _ = await ExecAsync(h, orden);
            Exception? reemplazo = await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(Destino, reemplazado, "VIEJO", "NUEVO"));
            _ = await ExecAsync(h, orden);
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, nuevo, "contenido\n"));
            _ = await ExecAsync(h, orden);
            ResultadoComando guardada = await ExecAsync(h, "echo guardada", guardarSalida: true);

            // Assert
            _ = (deja.Estado, deja.Salida).Should().Be((EstadoPeticionEnum.Completado, string.Empty));
            _ = primera.Salida.Should().Be("limpio\n");
            _ = segunda.Salida.Should().Be("limpio\n");
            _ = cwd.Should().BeNull();
            _ = directorio.Should().Be(sub);
            _ = reemplazo.Should().BeNull();
            _ = (await File.ReadAllTextAsync(reemplazado)).Should().Be("valor=NUEVO\n");
            _ = escritura.Should().BeNull();
            _ = (await File.ReadAllTextAsync(nuevo)).Should().Be("contenido\n");
            _ = guardada.Salida.Should().Be("guardada\n");
        }

        // Con el prompt ya vacío, que es lo normal, lo que la red mira en cada prompt no deja nada en la salida de la orden siguiente,
        // que es adonde va lo que bash escribe entre dos órdenes: ni un disparo más de una trampa DEBUG, tampoco si los subshells la
        // heredan ('set -T'), ni una línea más de una traza.
        [Theory]
        [InlineData("trap 'echo DISPARO' DEBUG", "DISPARO\nlimpio\n")]
        [InlineData("set -T; trap 'echo DISPARO' DEBUG", "DISPARO\nDISPARO\nDISPARO\nlimpio\n")]
        public async Task ConElPromptVacio_LaRedNoAnadeDisparosDeUnaTrampaDebug(string orden, string esperada)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            _ = await ExecAsync(h, orden);

            // Act
            ResultadoComando r = await ExecAsync(h, "echo limpio");

            // Assert
            _ = r.Salida.Should().Be(esperada);
        }

        // La traza va al terminal o, con BASH_XTRACEFD, a la salida estándar. Entre el final de la orden que la enciende ('(( $? == 97 ))')
        // y el principio de la siguiente ('trap - DEBUG'), la red solo deja la línea de su proceso.
        [Theory]
        [InlineData("set -x")]
        [InlineData("BASH_XTRACEFD=1; set -x")]
        public async Task ConElPromptVacio_LaRedNoAnadeLineasAUnaTraza(string orden)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            _ = await ExecAsync(h, orden);

            // Act
            ResultadoComando r = await ExecAsync(h, "echo limpio");

            // Assert
            string[] lineas = r.Salida.Split('\n');
            _ = lineas.Should().Contain("trap - DEBUG").And.Contain("limpio");
            _ = lineas.TakeWhile(l => l != "trap - DEBUG").Should().SatisfyRespectively(
                cola => cola.Should().StartWith("((").And.Contain("97 == 97"),
                red => red.Should().Contain("/env -i "));
        }

        // También si la orden no llega a acabar: cancelada con ssh_cancel, con el plazo agotado, o con su línea abandonada por bash.
        // El shell es el mismo, con lo que dejó la orden.
        [Theory]
        [InlineData("cancelada")]
        [InlineData("plazo")]
        [InlineData("abandonada")]
        public async Task PromptDeUnaOrdenQueNoAcaba_LaSalidaSiguienteNoLoLlevaYSshSetCwdVa(string final)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string shell = (await ExecAsync(h, "echo $$")).Salida;
            string? directorio = null;

            // Act
            string id = (await h.EjecutarAsync(Destino, $"{LosDos}; echo PUESTO; {(final == "abandonada" ? "declare -i __n_ns; __n_ns=08" : "sleep 30")}", final == "plazo" ? 2 : 60, 0).ComoComando()).Id;
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, id, "PUESTO");
            if (final == "cancelada")
                _ = await h.CancelarAsync(id).ComoComando();
            ResultadoComando sinAcabar = await h.LeerSalidaAsync(id, desdeByte: 0, esperarSegundos: 30).ComoComando();
            ResultadoComando primera = await ExecAsync(h, "echo limpio");
            Exception? cwd = await Record.ExceptionAsync(async () => directorio = (await h.FijarDirectorioAsync(Destino, _directorio)).Directorio);
            ResultadoComando otroShell = await ExecAsync(h, "echo $$");

            // Assert
            salida.WriteLine($"{final}: {sinAcabar.Estado} [{sinAcabar.Salida}] {sinAcabar.Aviso}");
            _ = sinAcabar.Estado.Should().NotBe(EstadoPeticionEnum.Completado);
            _ = primera.Salida.Should().Be("limpio\n");
            _ = cwd.Should().BeNull();
            _ = directorio.Should().Be(_directorio);
            _ = otroShell.Salida.Should().Be(shell);
        }

        // Un PS1 de solo lectura no se puede vaciar y su texto sigue saliendo; lo demás de la red del prompt no cambia: el shell no
        // se cierra ('set -e' incluido) y una línea que bash abandona termina enseguida con su error.
        [Theory]
        [InlineData("readonly PS1='(ro) '")]
        [InlineData("readonly PS1='(ro) '; set -e")]
        [InlineData("readonly PS0='[ro] '; PS1='(v) '; set -e")]
        public async Task PromptDeSoloLectura_ElShellSigueYLaRedTambien(string orden)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string shell = (await ExecAsync(h, "echo $$")).Salida;

            // Act
            ResultadoComando deja = await ExecAsync(h, orden);
            ResultadoComando abandonada = await h.EjecutarAsync(Destino, "declare -i __n_ns; __n_ns=08", 60, 30).ComoComando();
            ResultadoComando otroShell = await ExecAsync(h, "echo $$");

            // Assert
            _ = deja.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = abandonada.Estado.Should().Be(EstadoPeticionEnum.Error, "terminó por la red, no por el plazo de 60 s");
            _ = abandonada.Aviso.Should().StartWith("El comando empezó, pero bash abandonó su línea antes de terminarla");
            _ = otroShell.Salida.Should().EndWith(shell);
        }
    }
}
