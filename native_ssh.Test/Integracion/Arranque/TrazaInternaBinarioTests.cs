using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Arranque
{
    // La traza interna del binario (NATIVE_SSH_TRAZA_INTERNA, un archivo por proceso): cada línea que se escribe mientras se
    // atiende una petición lleva su id y el destino de la llamada ('[p=<id> d=<destino>]'), también las de dentro de la
    // herramienta, aunque el SDK procese el mensaje en otro flujo asíncrono que el del transporte (stdio), y el contexto de
    // una llamada no se queda en las líneas de la siguiente. Sin la traza compilada (NativeSshTrazaInterna=false, y siempre en
    // Release), no hay archivo. Lo que se mira es el binario probado (NATIVE_SSH_BINARIO, p. ej. el publicado), no la constante
    // del ensamblado de las pruebas: con el publicado (Release) y las pruebas en Debug, se afirmaban unas líneas que el binario
    // no escribe.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class TrazaInternaBinarioTests(ITestOutputHelper salida) : IDisposable
    {
        private readonly string _directorio = Directory.CreateTempSubdirectory("ns_traza_").FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        // Si el binario probado tiene la traza compilada: sin NATIVE_SSH_TRAZA_INTERNA la escribe en stderr, e initialize ya
        // escribe una línea. Se lanza una vez por proceso de pruebas (sin la variable, aunque la tenga el entorno: con ella iría
        // a un archivo). Con el binario de esta compilación, tiene que decir lo mismo que el ensamblado de las pruebas.
        private static readonly Lazy<Task<bool>> TrazaDelBinario = new(async () =>
        {
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { ["NATIVE_SSH_TRAZA_INTERNA"] = string.Empty });
            string errores = await cliente.TerminarAsync();
            return errores.Contains(DepuracionInterna.Prefijo, StringComparison.Ordinal);
        });

        private static async Task<bool> IsTrazaDelBinarioAsync()
        {
            bool isTraza = await TrazaDelBinario.Value;
            if (Environment.GetEnvironmentVariable("NATIVE_SSH_BINARIO") is not { Length: > 0 })
                _ = isTraza.Should().Be(DepuracionInterna.IsActiva, "el binario de esta compilación lleva la traza si la lleva el ensamblado de las pruebas");
            return isTraza;
        }

        [Fact]
        public async Task CadaLineaDeUnaPeticion_LlevaSuIdYSuDestino()
        {
            // Arrange: dos destinos sin nadie escuchando (el puerto 1 de loopback), para que fallen enseguida sin servidor, y una
            // lista de solo lectura que no los incluye, para que la comprobación (dentro de la herramienta) escriba su línea.
            string traza = Path.Combine(_directorio, "t");
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { ["NATIVE_SSH_TRAZA_INTERNA"] = traza, ["NATIVE_SSH_SOLO_LECTURA"] = "127.0.0.9" });
            const string DestinoA = "ana@127.0.0.1:1";
            const string DestinoB = "beto@127.0.0.1:1";

            // Act: initialize (id 1) y dos llamadas (ids 2 y 3; el cliente de las pruebas espera cada respuesta).
            (bool isErrorA, string textoA) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = DestinoA, ["comando"] = "true" });
            (bool isErrorB, string _) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = DestinoB, ["comando"] = "true" });
            _ = await cliente.TerminarAsync();
            salida.WriteLine($"A: {isErrorA} {textoA}");
            string[] archivos = Directory.GetFiles(_directorio);
            string[] lineas = archivos.Length == 1 ? File.ReadAllLines(archivos[0]) : [];
            salida.WriteLine(string.Join('\n', lineas));

            // Assert
            _ = isErrorA.Should().BeTrue("no hay nadie en el puerto 1");
            _ = isErrorB.Should().BeTrue();
            if (!await IsTrazaDelBinarioAsync())
            {
                _ = archivos.Should().BeEmpty("sin la traza compilada no se escribe nada");
                return;
            }

            _ = archivos.Should().ContainSingle().Which.Should().EndWith($"t.{cliente.Pid}");
            string[] deA = [.. lineas.Where(l => l.Contains($"d={DestinoA}", StringComparison.Ordinal))];
            string[] deB = [.. lineas.Where(l => l.Contains($"d={DestinoB}", StringComparison.Ordinal))];
            _ = deA.Should().NotBeEmpty().And.OnlyContain(l => l.Contains("[p=2 ", StringComparison.Ordinal));
            _ = deB.Should().NotBeEmpty().And.OnlyContain(l => l.Contains("[p=3 ", StringComparison.Ordinal));
            _ = deA.Should().Contain(l => l.Contains("DestinosSoloLectura.cs", StringComparison.Ordinal),
                "también llevan el contexto las líneas de dentro de la llamada, no solo las del filtro que lo fija");
            _ = lineas.Should().Contain(l => l.Contains("[p=1 d=-] initialize", StringComparison.Ordinal), "una petición sin destino lleva su id");
        }

        // El 'contenido' grande de ssh_write_file se vuelca en el transporte, antes del filtro de las llamadas que fija el
        // destino: la línea del volcado era la única de una llamada con 'd=-'. Ahora la lleva, leído del propio mensaje.
        [Fact]
        public async Task VolcadoDelContenidoGrande_LaLineaDelTransporteLlevaElDestino()
        {
            // Arrange: un destino sin nadie escuchando (la herramienta falla enseguida; el volcado ya se hizo en el transporte).
            string traza = Path.Combine(_directorio, "t");
            string bandeja = Directory.CreateDirectory(Path.Combine(_directorio, "bandeja")).FullName;
            File.SetUnixFileMode(bandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { ["NATIVE_SSH_TRAZA_INTERNA"] = traza, ["NATIVE_SSH_BANDEJA"] = bandeja });
            const string Destino = "ana@127.0.0.1:1";

            // Act
            (bool isError, string texto) = await cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = Destino, ["ruta"] = "/tmp/ns_no_se_escribe", ["contenido"] = new string('v', 400 * 1024) });
            _ = await cliente.TerminarAsync();
            string[] archivos = Directory.GetFiles(_directorio);
            string[] lineas = archivos.Length == 1 ? File.ReadAllLines(archivos[0]) : [];
            salida.WriteLine(string.Join('\n', lineas.Where(l => l.Contains("ContenidosEntrantes.cs", StringComparison.Ordinal))));

            // Assert
            _ = isError.Should().BeTrue(texto);
            if (!await IsTrazaDelBinarioAsync())
            {
                _ = archivos.Should().BeEmpty("sin la traza compilada no se escribe nada");
                return;
            }

            _ = lineas.Where(l => l.Contains("ContenidosEntrantes.cs", StringComparison.Ordinal) && l.Contains("tal como llega", StringComparison.Ordinal))
                .Should().ContainSingle().Which.Should().Contain($"[p=2 d={Destino}]");
        }

        // El bucle de comandos de la sesión se creaba con Task.Run en el flujo de la llamada que
        // abrió la sesión, y sus líneas (las marcas de guardarSalida, la reapertura del shell) llevaban el id de esa primera
        // llamada en todas las siguientes. Ahora cada petición lleva el contexto de la llamada que la creó y el bucle lo fija
        // al ejecutarla. Llamadas al mismo destino: abrir (2), guardarSalida (3), cerrar el shell (4) y reabrirlo (5).
        [Fact]
        public async Task LlamadasAlMismoDestino_LasLineasDelBucleLlevanLaSuyaNoLaQueAbrioLaSesion()
        {
            // Arrange
            using SshdPropio sshd = new(string.Empty);
            string traza = Path.Combine(_directorio, "t");
            string destino = sshd.Sshd.Destino.Clave;
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_TRAZA_INTERNA"] = traza,
                ["NATIVE_SSH_DIRECTORIO_SSH"] = sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = sshd.Sshd.RutaClave
            });

            // Act
            _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo uno" });
            (bool isErrorGuardado, string guardado) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "seq 1 5", ["guardarSalida"] = true });
            _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "exit 0" });
            (bool isErrorReabierto, string reabierto) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo cuatro" });
            _ = await cliente.TerminarAsync();
            string[] archivos = Directory.GetFiles(_directorio);
            string[] lineas = archivos.Length == 1 ? File.ReadAllLines(archivos[0]) : [];
            salida.WriteLine(string.Join('\n', lineas));

            // Assert
            _ = isErrorGuardado.Should().BeFalse(guardado);
            _ = isErrorReabierto.Should().BeFalse(reabierto);
            if (!await IsTrazaDelBinarioAsync())
            {
                _ = archivos.Should().BeEmpty("sin la traza compilada no se escribe nada");
                return;
            }

            int inicioTercera = Array.FindIndex(lineas, l => l.Contains("[p=3 d=-] tools/call", StringComparison.Ordinal));
            _ = inicioTercera.Should().BeGreaterThan(0);
            _ = lineas[inicioTercera..].Should().NotContain(l => l.Contains("[p=2 ", StringComparison.Ordinal), "el contexto de la primera llamada no pasa a las siguientes");
            _ = lineas.Where(l => l.Contains("SalidaGuardada.cs", StringComparison.Ordinal) && l.Contains("Aplicar", StringComparison.Ordinal))
                .Should().NotBeEmpty().And.OnlyContain(l => l.Contains($"[p=3 d={destino}]", StringComparison.Ordinal));
            _ = lineas.Where(l => l.Contains("LectorCapturaPath.cs", StringComparison.Ordinal)).Should().HaveCount(2)
                .And.SatisfyRespectively(l => l.Should().Contain($"[p=2 d={destino}]"), l => l.Should().Contain($"[p=5 d={destino}]"));
            // La captura del PATH al abrir el shell va con su longitud, no entera (era uno de los puntos que más llenaban la
            // traza), y la revisión de known_hosts no escribe una línea por conexión.
            _ = lineas.Should().NotContain(l => l.Contains("LectorCapturaPath.cs", StringComparison.Ordinal) && l.Contains("__NS", StringComparison.Ordinal));
            _ = lineas.Should().NotContain(l => l.Contains("RevisarKnownHosts", StringComparison.Ordinal));
        }
    }
}
