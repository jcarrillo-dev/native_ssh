using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text;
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

namespace NativeSsh.Test.Integracion.Matriz
{
    // Lo que las herramientas hacen por el shell de la sesión con un estado que dejó un comando anterior y que la matriz no
    // cubre: la traza de 'set -xv' con un PS4 largo en una lectura grande, la red ejecutada por otro proceso, un
    // 'export HOME' con una petición encolada antes de un cambio de directorio, y que la petición no retiene el contenido.
    // Con el sshd local (bash real, terminal real).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class ProtocoloHerramientasTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private SshdPropio? _sshd;
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_proto_{Guid.NewGuid():N}")).FullName;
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

        private OpcionesNativeSsh Opciones()
        {
            _sshd ??= new SshdPropio(string.Empty);
            return _sshd.Sshd.Opciones();
        }

        private HerramientasSsh Herramientas()
        {
            OpcionesNativeSsh opciones = Opciones();
            _gestor ??= new GestorSesiones(_sshd!.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones) { TimeoutForzado = TimeSpan.FromSeconds(30) };
        }

        private string Destino => _sshd!.Sshd.Destino.Clave;

        private async Task<ResultadoComando> ExecAsync(HerramientasSsh h, string comando) => await h.EjecutarAsync(Destino, comando, 20, 20).ComoComando();

        // Con 'set -xv' y un PS4 largo, la traza de lo que el shell evalúa para la lectura de ssh_replace_file_content
        // no puede comerse el margen de la salida: un archivo dentro del máximo editable prometido se edita.
        [Theory]
        [InlineData("set -xv", 200)]
        [InlineData("set -xv", 0)]
        [InlineData("set -x", 200)]
        [InlineData("set -v", 0)]
        public async Task TrazaXvConPs4Largo_ElReemplazoDeUnArchivoGrandeSeHace(string traza, int ps4)
        {
            // Arrange: 773121 bytes (dentro de los 773184 de la descripción de ssh_replace_file_content).
            HerramientasSsh h = Herramientas();
            string archivo = Path.Combine(_directorio, "grande.txt");
            await File.WriteAllTextAsync(archivo, new string('z', 773114) + "\nVIEJO\n");
            _ = new FileInfo(archivo).Length.Should().Be(773121);
            ResultadoComando previo = await ExecAsync(h, $"PS4='+ {new string('p', ps4)} '; {traza}");
            salida.WriteLine($"previo: {previo.Estado} {previo.CodigoSalida}");

            // Act
            ResultadoEscritura r = await h.ReemplazarContenidoArchivoAsync(Destino, archivo, "VIEJO", "NUEVO");

            // Assert
            salida.WriteLine(r.Mensaje);
            _ = (await File.ReadAllTextAsync(archivo)).Should().EndWith("\nNUEVO\n");
            _ = (await ExecAsync(h, "set +xv; echo VIVO_$((6*7))")).Salida.Should().Contain("VIVO_42");
        }

        // El texto de la red que ejecuta otro proceso (un bash hijo al que el comando le pasa PROMPT_COMMAND) no da la
        // marca de la red: solo la da el shell de la sesión. Si la diera, native_ssh tomaría la línea del comando por abandonada.
        [Fact]
        public async Task RedEjecutadaPorOtroBash_NoDaLaMarcaYElComandoCompleta()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            _ = await ExecAsync(h, "echo ABRE");

            // Act
            ResultadoComando r = await ExecAsync(h, "HISTFILE=/dev/null bash --norc --noprofile -c \"${PROMPT_COMMAND[0]}\" </dev/null; echo SIGUE_$((6*7))");
            ResultadoComando despues = await ExecAsync(h, "echo OTRO_$((6*7))");

            // Assert
            salida.WriteLine($"{r.Estado} {r.CodigoSalida} [{r.Salida}] {r.Aviso}");
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = r.Salida.Should().Contain("SIGUE_42");
            _ = despues.Salida.Should().Contain("OTRO_42");
        }

        // Un 'export HOME=…' en ssh_exec no cambia lo que decide native_ssh (docs/herramientas.md). Una
        // lectura de ssh_replace_file_content encolada con el directorio de partida mientras otra llamada fija otro directorio
        // corre en el de partida medido, no en el $HOME del shell, y no acusa a 'cd' (falso 993).
        [Fact]
        public async Task ExportHomeYLecturaConElDirectorioAnterior_CorreEnElDePartida()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando home = await ExecAsync(h, "pwd -P");
            string partida = home.Salida.Trim();
            string relativo = $"rel_{Guid.NewGuid():N}.txt";
            string archivo = Path.Combine(partida, relativo);
            string sub = Directory.CreateDirectory(Path.Combine(_directorio, "sub")).FullName;
            string otro = Directory.CreateDirectory(Path.Combine(_directorio, "home_falso")).FullName;
            await File.WriteAllTextAsync(archivo, "antes=1\n");
            try
            {
                _ = await ExecAsync(h, $"export HOME='{otro}'");
                OpcionesNativeSsh opciones = Opciones();
                HerramientasSsh conGancho = new(_gestor!, opciones)
                {
                    TimeoutForzado = TimeSpan.FromSeconds(30),
                    AntesDeEncolarReemplazoPrueba = async fase =>
                    {
                        if (fase == "lectura")
                            _ = await h.FijarDirectorioAsync(Destino, sub);
                    }
                };

                // Act
                ResultadoEscritura r = await conGancho.ReemplazarContenidoArchivoAsync(Destino, relativo, "antes=1", "despues=2");

                // Assert
                salida.WriteLine(r.Mensaje);
                _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues=2\n");
            }
            finally
            {
                File.Delete(archivo);
            }
        }

        // La petición de una escritura no guarda el contenido ni su base64 en su texto, y la de la lectura de
        // ssh_replace_file_content no conserva el archivo leído en su salida una vez extraído.
        [Fact]
        public async Task EscrituraYReemplazo_LasPeticionesNoRetienenElContenido()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string secreto = $"SECRETO_{Guid.NewGuid():N}";
            string contenido = $"{secreto}=valor\n";
            string archivo = Path.Combine(_directorio, "secreto.env");

            // Act
            _ = await h.EscribirArchivoAsync(Destino, archivo, contenido);
            _ = await h.ReemplazarContenidoArchivoAsync(Destino, archivo, "valor", "otro");

            // Assert
            string base64Escrito = Convert.ToBase64String(Encoding.UTF8.GetBytes(contenido));
            string base64Leido = Convert.ToBase64String(Encoding.UTF8.GetBytes(contenido));
            Peticion[] peticiones = _gestor!.ListarPeticiones();
            _ = peticiones.Should().NotBeEmpty();
            foreach (Peticion p in peticiones)
            {
                _ = p.Comando.Should().NotContain(secreto).And.NotContain(base64Escrito[..24]);
                byte[] bytes = new byte[(int)Math.Min(Math.Max(p.Salida.Longitud, 0), 4 * 1024 * 1024)];
                string guardado = Encoding.UTF8.GetString(bytes, 0, p.Salida.Leer(0, bytes).Copiados);
                _ = guardado.Should().NotContain(secreto).And.NotContain(base64Leido[..24], "la salida de {0} no conserva el archivo leído", p.Descripcion);
            }
        }

        // T y G restauran el terminal antes de leer. Un comando que lo deja en otro modo ('stty iuclc' pasa las
        // mayúsculas a minúsculas al leer; 'stty sane' vuelve a poner el eco) no rompe el comando siguiente.
        [Theory]
        [InlineData("stty iuclc")]
        [InlineData("stty sane")]
        public async Task TerminalCambiadoPorUnComando_ElSiguienteCompletaConSuSalida(string cambio)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            _ = await ExecAsync(h, cambio);

            // Act
            ResultadoComando r = await ExecAsync(h, "echo Hola_$((6*7))");

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = r.Salida.Should().Be("Hola_42\n");
        }

        // V comprueba que es hijo directo del shell de la sesión. Con una función 'eval' que lo ejecuta en un
        // subshell, el comando no se ejecuta (un 'export' o un 'cd' suyo se perderían en silencio) y el error lo dice (992).
        [Fact]
        public async Task FuncionEvalEnSubshell_ElComandoNoSeEjecuta()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string testigo = Path.Combine(_directorio, "corrio");
            _ = await ExecAsync(h, "eval() { ( builtin eval \"$@\" ); }");

            // Act
            ResultadoComando r = await ExecAsync(h, $"touch '{testigo}'");

            // Assert
            salida.WriteLine($"{r.Estado} {r.CodigoSalida} [{r.Salida}] {r.Aviso}");
            _ = File.Exists(testigo).Should().BeFalse();
            _ = r.CodigoSalida.Should().NotBe(0);
            _ = (r.Aviso ?? r.Salida).Should().Contain("eval");
        }
    }
}
