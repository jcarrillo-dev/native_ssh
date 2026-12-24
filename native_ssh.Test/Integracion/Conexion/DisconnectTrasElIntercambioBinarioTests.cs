using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Conexion
{
    // Por el binario (también el publicado con AOT, con NATIVE_SSH_BINARIO) y con un OpenSSH de verdad: con MaxAuthTries 1 y una
    // clave que no está en authorized_keys, el sshd confinado de la prueba manda, ya hecho el intercambio de claves (cifrado), un
    // SSH_MSG_DISCONNECT con su descripción, «Too many authentication failures». native_ssh la cita en el error de la conexión y
    // tapada con los secretos de las sesiones abiertas (el log, en Trace, no la cita: solo los tipos; no lleva el secreto): la otra sesión (otro alias, con la clave autorizada) registró
    // con ssh_input y secreto=true un trozo de esa descripción, que no sale en ninguno de los dos.
    // Se mira el secreto entero y su principio («authentication fail»): sus trozos cortos («tion», «auth») salen en otras
    // palabras de la respuesta y del log («connection», «SshAuthenticationException»).
    // Límite: OpenSSH fija la descripción, así que por aquí solo se fija el tapado; el escape y el corte de una descripción del
    // servidor los fijan DesconexionTextoServidorBinarioTests (un DISCONNECT fabricado antes del intercambio de claves) y las
    // pruebas en proceso.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class DisconnectTrasElIntercambioBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // Un trozo de la descripción fija de OpenSSH que no sale en ninguna otra línea del log de la prueba.
        private const string Secreto = "authentication failures";
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(60);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_disckex_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;

        public async Task InitializeAsync()
        {
            _sshd = new SshdPropio("MaxAuthTries 1");
            string noAutorizada = Path.Combine(_directorio, "no_autorizada");
            _ = BashLocal.Ejecutar($"ssh-keygen -q -t ed25519 -N '' -f '{noAutorizada}' -C no-autorizada");
            StringBuilder config = new();
            foreach ((string alias, string clave) in new[] { ("sa", _sshd.Sshd.RutaClave), ("sb", noAutorizada) })
                _ = config.Append(CultureInfo.InvariantCulture, $"Host {alias}\n  HostName 127.0.0.1\n  Port {_sshd.Sshd.Puerto}\n  User {Environment.UserName}\n  IdentityFile {clave}\n  IdentitiesOnly yes\n  UserKnownHostsFile {_sshd.Sshd.RutaKnownHosts}\n");
            string rutaConfig = Path.Combine(_directorio, "config");
            await File.WriteAllTextAsync(rutaConfig, config.ToString());
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_CONFIG_SSH"] = rutaConfig,
                // El log entero (Trace): el fallo de la conexión va con el EventId 15 (Debug), solo con sus tipos.
                ["NATIVE_SSH_NIVEL_LOG"] = "Trace"
            });
        }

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

        [Fact]
        public async Task DescripcionDelDisconnectConElSecretoDeOtraSesion_SaleTapadaEnLaRespuestaYEnElLog()
        {
            // Arrange: la sesión 'sa' registra el secreto.
            (bool _, string lectura) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = "sa", ["comando"] = "echo pidiendo; read -rs PW; echo leida", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lectura.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "pidiendo", Limite);
            (bool isErrorEntrada, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = Secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Act: 'sb' conecta con la clave que no está autorizada.
            (bool isError, string respuesta) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = "sb", ["comando"] = "true" });
            string log = SinTrazaInterna(await _cliente.TerminarAsync());

            // Assert
            salida.WriteLine($"respuesta: {respuesta}");
            using AssertionScope condiciones = new();
            _ = isErrorEntrada.Should().BeFalse(entrada);
            _ = entrada.Should().Contain("leida", "precondición: el secreto está registrado en 'sa'");
            _ = isError.Should().BeFalse("ssh_exec responde con el estado de la petición (Error) y el aviso: {0}", respuesta);
            _ = respuesta.Should().Contain("\"estado\":\"Error\"").And.Contain($"The connection was closed by the server: Too many {TapadoSecretos.Marca} (ProtocolError)", "el DISCONNECT del servidor, con el trozo de su descripción que es un secreto de otra sesión tapado");
            _ = respuesta.Should().NotContain(Secreto).And.NotContain("authentication fail");
            // El log no cita la descripción del servidor: el fallo de la conexión va con sus tipos (EventId 15). Lo que se fija es
            // que el log, entero, no lleva el secreto; el control, que el fallo sí llegó a él.
            _ = log.Should().Contain("Falló la conexión con", "precondición: el fallo de la conexión llega al log");
            _ = log.Should().NotContain(Secreto, "el secreto no sale en el log").And.NotContain("authentication fail");
        }

        // El log del binario sin la traza interna de depuración (solo en Debug, con DEBUG_INTERNAL_LOG; en el AOT no existe), que
        // cita a propósito las rutas y los textos en crudo para depurar: lo que se mira es el log de producción.
        private static string SinTrazaInterna(string log) =>
            string.Join('\n', log.Split('\n').Where(l => !l.StartsWith(NativeSsh.Comun.DepuracionInterna.Prefijo, StringComparison.Ordinal)));
    }
}
