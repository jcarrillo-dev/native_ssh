using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Escritura
{
    // El contenido que una escritura pasa al script por su tubería ('printf %s <base64> | bash -c ...') puede no llegar
    // entero: una función del shell PTY (aquí, un 'printf' que se traga justo ese contenido) lo desvía. Las escrituras no
    // responden éxito si el archivo no tiene lo pedido: el script comprueba lo decodificado (tamaño y sha256) antes de
    // colocarlo o anexarlo y, si no coincide, sale sin tocar el destino y la herramienta lo dice. Por el binario, con el sshd
    // local.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class EscrituraIntegridadTests : IAsyncLifetime
    {
        private const string Original = "PIN=4711\nobjetivo\n";
        private const string Nuevo = "PIN=4711\nnuevo\n";

        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_integridad_{Guid.NewGuid():N}")).FullName;
        private ClienteMcpBinario? _cliente;

        public async Task InitializeAsync() => _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
        {
            ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
            ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave
        });

        public async Task DisposeAsync()
        {
            // El binario que murió mal hace que su DisposeAsync lance (ExigirSalidaLimpia): el sshd y lo demás se liberan igual.
            try
            {
                if (_cliente is not null)
                    await _cliente.DisposeAsync();
            }
            finally
            {
                _sshd.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private string Destino => _sshd.Sshd.Destino.Clave;

        private async Task ExecAsync(string comando)
        {
            (bool isError, string texto) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = Destino, ["comando"] = comando });
            _ = isError.Should().BeFalse(texto);
        }

        // desvio: la función del shell PTY que se traga el contenido (el base64 de "PIN=4711\n" al principio): un 'printf'
        // o, porque las escrituras llaman a printf con 'command', un 'command' que no deja pasar ese printf.
        [Theory]
        [InlineData("sobrescribir", "printf")]
        [InlineData("crear", "printf")]
        [InlineData("anexar", "printf")]
        [InlineData("reemplazar", "printf")]
        [InlineData("sobrescribir", "command")]
        [InlineData("crear", "command")]
        [InlineData("anexar", "command")]
        [InlineData("reemplazar", "command")]
        public async Task EscrituraConLaTuberiaDesviada_NoDiceExito(string modo, string desvio)
        {
            // Arrange
            string archivo = Path.Combine(_directorio, $"{modo}_{desvio}.txt");
            if (modo != "crear")
                await File.WriteAllTextAsync(archivo, Original);
            (string herramienta, JsonObject argumentos, string? esperado) = modo switch
            {
                "sobrescribir" => ("ssh_write_file", new JsonObject { ["destino"] = Destino, ["ruta"] = archivo, ["contenido"] = Nuevo, ["overwrite"] = true }, Nuevo),
                "crear" => ("ssh_write_file", new JsonObject { ["destino"] = Destino, ["ruta"] = archivo, ["contenido"] = Nuevo }, Nuevo),
                "anexar" => ("ssh_write_file", new JsonObject { ["destino"] = Destino, ["ruta"] = archivo, ["contenido"] = Nuevo, ["append"] = true }, Original + Nuevo),
                _ => ("ssh_replace_file_content", new JsonObject { ["destino"] = Destino, ["ruta"] = archivo, ["targetContent"] = "objetivo", ["replacementContent"] = "x" }, "PIN=4711\nx\n")
            };
            const string Prefijo = "UElOPTQ3MTEK";
            string funcion = desvio == "printf"
                ? $"printf() {{ if [ \"$1\" = \"%s\" ] && [ $# -eq 2 ] && [ \"${{2#{Prefijo}}}\" != \"$2\" ]; then return 0; fi; builtin printf \"$@\"; }}"
                : $"command() {{ if [ \"$1\" = printf ] && [ \"$2\" = \"%s\" ] && [ $# -eq 3 ] && [ \"${{3#{Prefijo}}}\" != \"$3\" ]; then return 0; fi; builtin command \"$@\"; }}";
            await ExecAsync($"{funcion}; true");

            // Act
            (bool isError, string respuesta) = await _cliente!.LlamarAsync(herramienta, argumentos);
            await ExecAsync($"unset -f {desvio}; true");

            // Assert: éxito solo con lo pedido en el archivo; si no, el error lo dice y el archivo está como estaba.
            string? despues = File.Exists(archivo) ? await File.ReadAllTextAsync(archivo) : null;
            if (isError)
            {
                _ = respuesta.Should().Contain("no llegó íntegro").And.Contain($"'{archivo}'");
                _ = despues.Should().Be(modo == "crear" ? null : Original, respuesta);
            }
            else
                _ = despues.Should().Be(esperado, respuesta);
        }

        // Una función exportada con el nombre de una orden interna especial ('set') ya no impide escribir: el script corre en un
        // proceso limpio ('env -i', sin las funciones del shell) y no en un 'bash --posix', que no arrancaba con ella
        // (código 2). La escritura, el anexado y el reemplazo se hacen y nada del contenido sale en la respuesta.
        [Theory]
        [InlineData("sobrescribir")]
        [InlineData("anexar")]
        [InlineData("reemplazar")]
        public async Task FuncionHeredadaConNombreDeOrdenEspecial_NoImpideEscribir(string modo)
        {
            // Arrange
            string archivo = Path.Combine(_directorio, $"especial_{modo}.txt");
            await File.WriteAllTextAsync(archivo, Original);
            await ExecAsync("set() { builtin set \"$@\"; }; export -f set; true");
            bool isReemplazo = modo == "reemplazar";
            JsonObject argumentos = isReemplazo
                ? new JsonObject { ["destino"] = Destino, ["ruta"] = archivo, ["targetContent"] = "objetivo", ["replacementContent"] = "x" }
                : new JsonObject { ["destino"] = Destino, ["ruta"] = archivo, ["contenido"] = Nuevo, ["overwrite"] = modo == "sobrescribir", ["append"] = modo == "anexar" };

            // Act
            (bool isError, string respuesta) = await _cliente!.LlamarAsync(isReemplazo ? "ssh_replace_file_content" : "ssh_write_file", argumentos);
            await ExecAsync("unset -f set; export -n set; true");

            // Assert
            _ = isError.Should().BeFalse(respuesta);
            _ = respuesta.Should().NotContain("4711");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be(modo switch { "sobrescribir" => Nuevo, "anexar" => Original + Nuevo, _ => Original.Replace("objetivo", "x", StringComparison.Ordinal) });
        }

        // Sin 'wc' en el servidor no se puede comprobar el tamaño de lo que llegó: la escritura falla sin tocar nada y el error
        // lo dice, sin culpar al shell de alterar el contenido. El servidor sin 'wc' es el PATH de los procesos limpios de las
        // herramientas, que no heredan el del shell: en proceso, con su gancho (ProgramasPrueba.PathProcesos), que el binario
        // no tiene.
        [Fact]
        public async Task SinWc_NoCulpaAlShell()
        {
            // Arrange
            string sinWc = Directory.CreateDirectory(Path.Combine(_directorio, "sinwc")).FullName;
            foreach (string programa in Directory.GetFiles("/usr/bin"))
                if (Path.GetFileName(programa) != "wc")
                    _ = File.CreateSymbolicLink(Path.Combine(sinWc, Path.GetFileName(programa)), programa);
            string archivo = Path.Combine(_directorio, "sinwc.txt");
            await File.WriteAllTextAsync(archivo, Original);
            ProgramasPrueba programas = SesionShell.ProgramasPruebaPorDefecto!;
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { ProgramasPrueba = new ProgramasPrueba(programas.CandidatasSudo) { PathProcesos = sinWc } };
            await using GestorSesiones gestor = new(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones) { TimeoutForzado = TimeSpan.FromSeconds(30) };

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, archivo, Nuevo, overwrite: true));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("no tiene 'wc'").And.Contain($"No se ha modificado '{archivo}'").And.NotContain("alteró");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be(Original);
        }

        // Lo que se expande en el shell de la sesión antes de entrar en bash --posix (los permisos de un archivo nuevo por la
        // umask) usa 'command printf', 'command umask' y 'command set': una función, un alias o una función exportada con esos
        // nombres no cambian nada. Antes, con un printf del usuario, crear un archivo fallaba con «chmod: modo inválido: «»»,
        // y con 'umask() { echo 0; }' el archivo nuevo quedaba 0666.
        [Theory]
        [InlineData("printf() { :; }", "unset -f printf")]
        [InlineData("shopt -s expand_aliases; alias printf=:", "unalias printf")]
        [InlineData("printf() { :; }; export -f printf", "unset -f printf; export -n printf")]
        [InlineData("umask() { echo 0; }", "unset -f umask")]
        [InlineData("set() { :; }", "unset -f set")]
        public async Task CrearArchivo_ConFuncionesDelUsuario_NoCambianNada(string preparar, string deshacer)
        {
            // Arrange
            string archivo = Path.Combine(_directorio, $"nuevo_{Guid.NewGuid():N}.txt");
            await ExecAsync($"umask 022; {preparar}; true");

            // Act
            (bool isError, string respuesta) = await _cliente!.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = Destino, ["ruta"] = archivo, ["contenido"] = Nuevo });
            await ExecAsync($"{deshacer}; true");

            // Assert
            _ = isError.Should().BeFalse(respuesta);
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be(Nuevo);
            _ = File.GetUnixFileMode(archivo).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        // Opciones del shell de la sesión exportadas en SHELLOPTS y BASHOPTS (noclobber, xtrace con un PS4 que ejecuta algo,
        // failglob) no pasan al script: la escritura sale bien y el PS4 no se ejecuta en el script ($0 = ns; en el shell de la
        // sesión sí, que es del usuario).
        [Theory]
        [InlineData("set -o noclobber; export SHELLOPTS", "set +o noclobber; export -n SHELLOPTS")]
        [InlineData("shopt -s failglob nullglob; export BASHOPTS", "shopt -u failglob nullglob; export -n BASHOPTS")]
        [InlineData("export PS4='$([ \"$0\" = ns ] && touch {0})+ '; set -o xtrace; export SHELLOPTS", "set +o xtrace; export -n SHELLOPTS PS4")]
        public async Task OpcionesExportadasDelShell_NoPasanAlScript(string preparar, string deshacer)
        {
            // Arrange
            string archivo = Path.Combine(_directorio, $"op_{Guid.NewGuid():N}.txt");
            string testigo = Path.Combine(_directorio, $"testigo_{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(archivo, Original);
            await ExecAsync(preparar.Replace("{0}", testigo, StringComparison.Ordinal) + "; true");

            // Act
            (bool isError, string respuesta) = await _cliente!.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = Destino, ["ruta"] = archivo, ["contenido"] = Nuevo, ["overwrite"] = true });
            (bool isErrorReplace, string reemplazo) = await _cliente.LlamarAsync("ssh_replace_file_content", new JsonObject { ["destino"] = Destino, ["ruta"] = archivo, ["targetContent"] = "nuevo", ["replacementContent"] = "otro" });
            await ExecAsync(deshacer + "; true");

            // Assert
            _ = isError.Should().BeFalse(respuesta);
            _ = isErrorReplace.Should().BeFalse(reemplazo);
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("PIN=4711\notro\n");
            _ = File.Exists(testigo).Should().BeFalse("el PS4 heredado no debe ejecutarse en el script");
        }

        // La comprobación de lo decodificado con lo que haya en el servidor: sha256sum o, sin él, cksum; sin ninguno, solo el
        // tamaño, y lo dice (verificacion=tamano). Aquí, en un bash local con un PATH que solo tiene lo que se le da.
        [Theory]
        [InlineData("wc sha256sum cksum", "hola\n", "sha256", 0)]
        [InlineData("wc cksum", "hola\n", "cksum", 0)]
        [InlineData("wc", "hola\n", "tamano", 0)]
        [InlineData("wc sha256sum cksum", "holA\n", "", 1)]
        [InlineData("wc cksum", "holA\n", "", 1)]
        [InlineData("wc", "hola", "", 1)]
        public async Task VerificarContenido_ConLoQueHayEnElServidor(string herramientas, string escrito, string verificacion, int codigo)
        {
            // Arrange
            string bin = Directory.CreateDirectory(Path.Combine(_directorio, $"bin_{Guid.NewGuid():N}")).FullName;
            foreach (string herramienta in herramientas.Split(' '))
                _ = File.CreateSymbolicLink(Path.Combine(bin, herramienta), $"/usr/bin/{herramienta}");
            string archivo = Path.Combine(_directorio, $"v_{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(archivo, escrito);
            byte[] esperado = Encoding.UTF8.GetBytes("hola\n");
            string guion = $"{NativeSsh.Herramientas.HerramientasSsh.DefinicionVerificarContenido}\ntam_esperado={esperado.Length}; sha_esperado={Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(esperado))}; cksum_esperado='{NativeSsh.Herramientas.Core.CksumPosix.Calcular(esperado)} {esperado.Length}'\nverificar_contenido \"$1\"; r=$?; printf '%s %s' \"$r\" \"$verificacion\"";
            System.Diagnostics.ProcessStartInfo inicio = new("/usr/bin/bash") { UseShellExecute = false, RedirectStandardOutput = true };
            foreach (string argumento in new[] { "--norc", "--noprofile", "-c", guion, "ns", archivo })
                inicio.ArgumentList.Add(argumento);
            inicio.Environment["PATH"] = bin;

            // Act
            using System.Diagnostics.Process proceso = System.Diagnostics.Process.Start(inicio)!;
            string salida = await proceso.StandardOutput.ReadToEndAsync();
            await proceso.WaitForExitAsync();

            // Assert
            _ = salida.Should().Be(codigo == 0 ? $"0 {verificacion}" : $"{codigo} ");
        }
    }
}
