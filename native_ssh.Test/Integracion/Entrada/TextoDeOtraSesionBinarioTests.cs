using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Test.Buffers;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Por el binario (también el publicado con AOT, con NATIVE_SSH_BINARIO), con dos sesiones abiertas en el mismo proceso contra
    // el sshd confinado de la prueba (dos alias del mismo usuario@servidor:puerto con distinta IdentityFile): la sesión B registra
    // un secreto con ssh_input y secreto=true; el servidor de la sesión A lo repite en un texto que native_ssh transforma antes
    // de citarlo (lo escapa, o lo corta). Ni la respuesta de A ni el log del binario llevan el secreto de B, ni entero ni en un
    // trozo: todo texto del servidor que native_ssh transforma se tapa antes con los secretos de todas las sesiones abiertas
    // (FiltroTapado.TaparConLasAbiertas, TapadoSecretos.ConLasAbiertas). Antes se tapaba solo con los de la sesión que lo recibió,
    // y el log, que tapa con todas, ya no lo reconocía transformado.
    //  - Escapado: el error de ssh_write_file sin overwrite sobre un archivo que ya existe cita la ruta que resolvió el servidor
    //    (un enlace a un directorio cuyo nombre es el secreto, con una comilla y U+2028, que el escape cambia).
    //  - Cortado: el perfil de los canales exec de A (BASH_ENV, detrás de una bandera que la prueba crea con el secreto ya
    //    registrado en B) escribe en stderr una línea con el secreto de B pasado el corte de lo que se cita, y sale.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class TextoDeOtraSesionBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string AliasA = "sa";
        private const string AliasB = "sb";
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(60);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_otrasesion_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;

        private string Bandera => Path.Combine(_directorio, "bandera");
        private string ArchivoSecreto => Path.Combine(_directorio, "secreto.txt");

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_cliente is not null)
                    await _cliente.DisposeAsync();
                _sshd?.Dispose();
            }
            finally
            {
                Directory.Delete(_directorio, recursive: true);
            }
        }

        // El sshd con 'perfil' detrás de la bandera como BASH_ENV, los dos alias y el binario.
        private async Task PrepararAsync(string perfil)
        {
            string rutaPerfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(rutaPerfil, $"if [ -e '{Bandera}' ]; then\n{perfil}\nfi\n");
            _sshd = new SshdPropio($"SetEnv BASH_ENV={rutaPerfil}");
            string claveB = Path.Combine(_directorio, "clave_b");
            File.Copy(_sshd.Sshd.RutaClave, claveB);
            File.SetUnixFileMode(claveB, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            StringBuilder config = new();
            foreach ((string alias, string clave) in new[] { (AliasA, _sshd.Sshd.RutaClave), (AliasB, claveB) })
                _ = config.Append(CultureInfo.InvariantCulture, $"Host {alias}\n  HostName 127.0.0.1\n  Port {_sshd.Sshd.Puerto}\n  User {Environment.UserName}\n  IdentityFile {clave}\n  IdentitiesOnly yes\n  UserKnownHostsFile {_sshd.Sshd.RutaKnownHosts}\n");
            string rutaConfig = Path.Combine(_directorio, "config");
            await File.WriteAllTextAsync(rutaConfig, config.ToString());
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_CONFIG_SSH"] = rutaConfig,
                // El log entero (Trace): más sitios donde podría salir el secreto.
                ["NATIVE_SSH_NIVEL_LOG"] = "Trace"
            });
        }

        // B lee una línea con 'read' (sin eco) y ssh_input se la manda con secreto=true.
        private async Task RegistrarEnBAsync(string secreto)
        {
            (bool _, string lectura) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = AliasB, ["comando"] = "echo pidiendo; read -rs PW; echo leida", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "pidiendo", Limite);
            (bool isError, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isError.Should().BeFalse(entrada);
            _ = entrada.Should().Contain("leida", "precondición: el comando de B recibió la línea");
        }

        // Las formas con que un secreto puede salir transformado: tal cual, escapado como texto del servidor (U+2028 como \u2028),
        // como lo da un JSON (la comilla escapada) y sin sus separadores.
        private static string[] Formas(string secreto) =>
        [
            secreto,
            secreto.Replace("\u2028", "\\u2028", StringComparison.Ordinal),
            JsonSerializer.Serialize(secreto)[1..^1],
            secreto.Replace("\u2028", string.Empty, StringComparison.Ordinal)
        ];

        // Escapado: el nombre del directorio es el secreto de B, con una comilla y U+2028 (o una barra), que el escape cambia. El
        // control: uno sin nada que escapar, que ya salía tapado en el log.
        [Theory]
        [InlineData("Qx7v\"Wz\u2028n-k9")]
        [InlineData("DOM\\adm\u2028in9Z")]
        [InlineData("QwZk4Tm9Lp7x")]
        public async Task RutaResueltaConElSecretoDeOtraSesion_NoSaleEnLaRespuestaNiEnElLog(string secreto)
        {
            // Arrange
            await PrepararAsync(":");
            string directorio = Path.Combine(_directorio, "h1", secreto);
            _ = Directory.CreateDirectory(directorio);
            await File.WriteAllTextAsync(Path.Combine(directorio, "ya_existe.txt"), "viejo\n");
            string enlace = Path.Combine(_directorio, "enlace");
            _ = File.CreateSymbolicLink(enlace, directorio);
            (bool _, string abierta) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = AliasA, ["comando"] = "echo A" });
            await RegistrarEnBAsync(secreto);
            (bool isErrorCwd, string cwd) = await _cliente.LlamarAsync("ssh_set_cwd", new JsonObject { ["destino"] = AliasA, ["ruta"] = enlace });

            // Act
            (bool isError, string respuesta) = await _cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = AliasA, ["ruta"] = "ya_existe.txt", ["contenido"] = "nuevo\n" });
            string log = SinTrazaInterna(await _cliente.TerminarAsync());

            // Assert
            salida.WriteLine($"respuesta: {respuesta}");
            string[] lineasDelError = [.. log.Split('\n').Where(l => l.Contains("ya_existe.txt", StringComparison.Ordinal))];
            using AssertionScope condiciones = new();
            _ = abierta.Should().Contain("A", "precondición: la sesión A está abierta");
            _ = isErrorCwd.Should().BeFalse(cwd);
            _ = isError.Should().BeTrue(respuesta);
            _ = respuesta.Should().Contain("ya_existe.txt").And.Contain(TapadoSecretos.Marca, "la ruta resuelta lleva el secreto de B, tapado");
            _ = CorteSinTrozoFuzzTests.Trozo(respuesta, Formas(secreto)).Should().BeNull("ningún trozo del secreto de B en la respuesta de A");
            _ = lineasDelError.Should().NotBeEmpty("precondición: el error llega al log");
            _ = string.Join('\n', lineasDelError).Should().Contain(TapadoSecretos.Marca);
            _ = Extremo(log, Formas(secreto)).Should().BeNull("ningún trozo del secreto de B en el log");
        }

        // Cortado: lo último que el perfil escribió en stderr antes de salir, cortado a su tope con el secreto de B cruzándolo
        // (quedaban 15, 10 y 5 de sus 22 caracteres, que ni la respuesta ni el log reconocían).
        [Theory]
        [InlineData(285)]
        [InlineData(290)]
        [InlineData(295)]
        public async Task LineaDelPerfilCortadaConElSecretoDeOtraSesion_NoDejaSuPrincipio(int delante)
        {
            // Arrange
            const string Secreto = "Kq7Wz3Pm9RtXv5Jb8Hn2Ld";
            await PrepararAsync($"printf '%s%s fin\\n' \"$(head -c {delante} /dev/zero | tr '\\0' p)\" \"$(cat '{ArchivoSecreto}')\" >&2\nexit 3");
            await File.WriteAllTextAsync(ArchivoSecreto, Secreto);
            string leible = Path.Combine(_directorio, "leible.txt");
            await File.WriteAllTextAsync(leible, "hola\n");
            (bool _, string abierta) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = AliasA, ["comando"] = "echo A" });
            await RegistrarEnBAsync(Secreto);
            await File.WriteAllTextAsync(Bandera, string.Empty);

            // Act
            (bool isError, string respuesta) = await _cliente.LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = AliasA, ["ruta"] = leible });
            string log = SinTrazaInterna(await _cliente.TerminarAsync());

            // Assert
            salida.WriteLine($"respuesta: {respuesta}");
            using AssertionScope condiciones = new();
            _ = abierta.Should().Contain("A", "precondición: la sesión A está abierta");
            _ = isError.Should().BeTrue(respuesta);
            _ = respuesta.Should().Contain("terminó antes de ejecutar la orden").And.Contain("ppppp", "precondición: se cita lo que escribió el perfil");
            _ = log.Should().Contain("ppppp", "precondición: el error llega al log");
            _ = CorteSinTrozoFuzzTests.Trozo(respuesta, [Secreto]).Should().BeNull("ningún trozo del secreto de B en la respuesta de A");
            _ = Extremo(log, [Secreto]).Should().BeNull("ningún trozo del secreto de B en el log");
        }

        // El log del binario sin la traza interna de depuración (solo en Debug, con DEBUG_INTERNAL_LOG; en el AOT no existe), que
        // cita a propósito las rutas y los textos en crudo para depurar: lo que se mira es el log de producción.
        private static string SinTrazaInterna(string log) =>
            string.Join('\n', log.Split('\n').Where(l => !l.StartsWith(NativeSsh.Comun.DepuracionInterna.Prefijo, StringComparison.Ordinal)));

        // El principio o el final más largo (5 caracteres o más) de alguna de las formas que sale en 'texto', o null: lo que deja
        // un corte, o la forma entera. En el log (en Trace) un trozo de en medio de 4 caracteres sale en palabras ajenas
        // («admi» en «admite»); el principio y el final, no.
        private static string? Extremo(string texto, string[] formas)
        {
            string sinMarcas = texto.Replace(TapadoSecretos.Marca, "\u0001", StringComparison.Ordinal);
            string mayor = string.Empty;
            foreach (string forma in formas)
                for (int largo = forma.Length; largo >= 5 && largo > mayor.Length; largo--)
                {
                    string principio = forma[..largo];
                    string final = forma[^largo..];
                    string? visto = sinMarcas.Contains(principio, StringComparison.Ordinal) ? principio : sinMarcas.Contains(final, StringComparison.Ordinal) ? final : null;
                    if (visto is not null)
                    {
                        mayor = visto;
                        break;
                    }
                }

            return mayor.Length > 0 ? mayor : null;
        }
    }
}
