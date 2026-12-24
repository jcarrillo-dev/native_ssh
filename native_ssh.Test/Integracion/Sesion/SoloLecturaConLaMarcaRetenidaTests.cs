using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Transporte;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Sesion
{
    // ssh_set_readonly y, detrás en el mismo turno por stdio, lo que cambia con el modo, al mismo servidor. La marca se añade
    // cuando el nombre de la entrada se resuelve (ValidarNombreAsync, antes de TryAnadir); mientras el conjunto está vacío
    // nadie comprueba nada. Aquí lo de detrás pasa por el filtro de llegadas dentro de esa resolución (el resolver de
    // DestinosSoloLectura), con la marca aún sin añadir: sin orden con la marca, entra en su herramienta y llega al servidor;
    // con él, espera a que ssh_set_readonly responda. La resolución no termina hasta que termina lo que entró en su
    // herramienta, y termina al momento si todo quedó esperando: ni la marca puede adelantarse ni corre ningún plazo (el de la
    // resolución, PlazoResolucion, no llega a contar). Con una IP literal (la prueba por el binario) la marca no resuelve
    // nada. Las llamadas van por el orden de llegada del transporte (LlegadasPeticiones: cada línea se anota al leerla, como
    // en TransporteStdio) hasta las herramientas de verdad, sin el reparto del SDK, que las atiende cada una en su tarea.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El sshd y el gestor se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class SoloLecturaConLaMarcaRetenidaTests : IAsyncLifetime
    {
        // Un nombre que solo resuelve el resolver de la prueba (.invalid no existe en ningún DNS: RFC 6761).
        private const string NombreRetenido = "servidor-retenido.invalid";

        private static readonly TimeSpan Espera = TimeSpan.FromSeconds(60);

        // Con LogLevel DEBUG, sshd escribe una línea «session_input_channel_req: session N req <tipo>» por cada petición de
        // canal: el shell de login se ve en el servidor (pty-req y shell), no con un contador de native_ssh.
        private readonly SshdPropio _sshd = new("LogLevel DEBUG");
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
                _sshd.Dispose();
            }
        }

        // La resolución de NombreRetenido: la primera (la de ssh_set_readonly) hace pasar lo de detrás por el filtro
        // (LoDeDetras) y no da sus direcciones hasta que eso termina; las siguientes, al momento.
        private sealed class Retencion
        {
            private int _isHecha;

            public Func<Task>? LoDeDetras { get; set; }

            public Task<IPAddress[]> Resolver(string nombre, CancellationToken _) =>
                nombre != NombreRetenido ? Task.FromResult<IPAddress[]>([])
                : Interlocked.Exchange(ref _isHecha, 1) == 1 ? Task.FromResult<IPAddress[]>([IPAddress.Loopback])
                : TrasLoDeDetrasAsync();

            private async Task<IPAddress[]> TrasLoDeDetrasAsync()
            {
                await LoDeDetras!();
                return [IPAddress.Loopback];
            }
        }

        private HerramientasSsh Herramientas(Retencion retencion)
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = Path.Combine(_sshd.Directorio, "bandeja"), SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(retencion.Resolver) };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        // El siguiente del filtro de llegadas: la herramienta de verdad, con los argumentos de la llamada; anota que se llamó.
        // Un rechazo de la herramienta (NativeSshException) llega como el error que daría el SDK.
        private static McpRequestHandler<CallToolRequestParams, CallToolResult> DeVerdad(HerramientasSsh h, TaskCompletionSource llamada) =>
            async (contexto, token) =>
            {
                _ = llamada.TrySetResult();
                IDictionary<string, JsonElement> argumentos = contexto.Params!.Arguments!;
                string destino = argumentos["destino"].GetString()!;
                try
                {
                    return contexto.Params.Name switch
                    {
                        "ssh_set_readonly" => Texto((await h.ActivarSoloLectura(destino, token)).Mensaje),
                        "ssh_exec" => await h.EjecutarAsync(destino, argumentos["comando"].GetString()!, esperarSegundos: 30, cancellationToken: token),
                        "ssh_write_file" => Texto((await h.EscribirArchivoAsync(destino, argumentos["ruta"].GetString()!, argumentos["contenido"].GetString()!, cancellationToken: token)).Mensaje),
                        "ssh_set_cwd" => Texto((await h.FijarDirectorioAsync(destino, argumentos["ruta"].GetString()!, token)).Mensaje),
                        _ => throw new UnreachableException(contexto.Params.Name)
                    };
                }
                catch (NativeSshException ex)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = ex.Message }] };
                }
            };

        private static CallToolResult Texto(string texto) => new() { Content = [new TextContentBlock { Text = texto }] };

        private static string TextoDe(CallToolResult resultado) => resultado.Content is [TextContentBlock bloque, ..] ? bloque.Text : string.Empty;

        private static string Json(params (string Nombre, string Valor)[] argumentos)
        {
            Dictionary<string, string> valores = [];
            foreach ((string nombre, string valor) in argumentos)
                valores[nombre] = valor;
            return JsonSerializer.Serialize(valores);
        }

        private static Task<CallToolResult> Filtrar(LlegadasPeticiones llegadas, HerramientasSsh h, TaskCompletionSource llamada, int id, string herramienta, string argumentos) =>
            llegadas.Filtro(DeVerdad(h, llamada))(LlegadasPeticionesTests.Contexto(new RequestId(id), herramienta, argumentos), default).AsTask();

        [Fact]
        public async Task MarcaRetenida_ExecYEscrituraDetras_NoLleganAlServidor()
        {
            // Arrange: la sesión, ya abierta.
            Retencion retencion = new();
            HerramientasSsh h = Herramientas(retencion);
            string destino = _sshd.Sshd.Destino.Clave;
            CallToolResult apertura = await h.EjecutarAsync(destino, "true", esperarSegundos: 30);
            _ = TextoDe(apertura).Should().Contain("Completado");
            string rutaExec = Path.Combine(_sshd.Directorio, "por_exec_tras_la_marca");
            string rutaEscritura = Path.Combine(_sshd.Directorio, "por_escritura_tras_la_marca");
            string marca = Json(("destino", $"{_sshd.Sshd.Usuario}@{NombreRetenido}"));
            string exec = Json(("destino", destino), ("comando", $"touch '{rutaExec}'"));
            string escritura = Json(("destino", destino), ("ruta", rutaEscritura), ("contenido", "x\n"));
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_readonly", marca)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, "ssh_exec", exec)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(3, "ssh_write_file", escritura)));
            TaskCompletionSource llamadaMarca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamadaExec = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamadaEscritura = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult>? enExec = null;
            Task<CallToolResult>? enEscritura = null;
            bool isExecDuranteLaMarca = false;
            bool isEscrituraDuranteLaMarca = false;
            retencion.LoDeDetras = async () =>
            {
                enExec = Filtrar(llegadas, h, llamadaExec, 2, "ssh_exec", exec);
                enEscritura = Filtrar(llegadas, h, llamadaEscritura, 3, "ssh_write_file", escritura);
                isExecDuranteLaMarca = llamadaExec.Task.IsCompleted;
                isEscrituraDuranteLaMarca = llamadaEscritura.Task.IsCompleted;
                // Lo que ya entró en su herramienta termina antes de dar la marca: lo que pase con ella no depende de una carrera.
                if (isExecDuranteLaMarca)
                    _ = await enExec.WaitAsync(Espera);
                if (isEscrituraDuranteLaMarca)
                    _ = await enEscritura.WaitAsync(Espera);
            };

            // Act: ssh_set_readonly entra y, mientras resuelve el nombre, el ssh_exec y la escritura pasan por el filtro detrás.
            CallToolResult respuestaMarca = await Filtrar(llegadas, h, llamadaMarca, 1, "ssh_set_readonly", marca).WaitAsync(Espera);
            CallToolResult respuestaExec = await enExec!.WaitAsync(Espera);
            CallToolResult respuestaEscritura = await enEscritura!.WaitAsync(Espera);

            // Assert
            string visto = $"exec='{TextoDe(respuestaExec)}' escritura='{TextoDe(respuestaEscritura)}' marca='{TextoDe(respuestaMarca)}'";
            _ = File.Exists(rutaExec).Should().BeFalse("el ssh_exec lanzado detrás de ssh_set_readonly no debe llegar al servidor: " + visto);
            _ = File.Exists(rutaEscritura).Should().BeFalse("la escritura lanzada detrás de ssh_set_readonly no debe llegar al servidor: " + visto);
            _ = isExecDuranteLaMarca.Should().BeFalse("el ssh_exec espera a que ssh_set_readonly responda");
            _ = isEscrituraDuranteLaMarca.Should().BeFalse("la escritura espera a que ssh_set_readonly responda");
            _ = respuestaMarca.IsError.Should().NotBe(true, visto);
            _ = TextoDe(respuestaMarca).Should().StartWith("Modo solo lectura activado en esta sesión para " + NombreRetenido);
            _ = TextoDe(respuestaExec).Should().Contain("en modo solo lectura (activado en esta sesión con ssh_set_readonly").And.Contain("no se ha enviado");
            _ = respuestaEscritura.IsError.Should().BeTrue(visto);
            _ = TextoDe(respuestaEscritura).Should().Contain("en modo solo lectura (activado en esta sesión con ssh_set_readonly").And.Contain("no se ha enviado");
        }

        // En un destino de solo lectura no se abre el shell persistente (el login, con el perfil y un terminal); fuera del
        // modo, ssh_set_cwd lo abre si aún no lo está. Lanzado detrás de ssh_set_readonly, espera a la marca y no lo abre.
        [Fact]
        public async Task MarcaRetenida_SetCwdDetras_NoAbreElShellDeLogin()
        {
            // Arrange: la sesión conectada por una lectura con ruta absoluta, que no abre el shell.
            Retencion retencion = new();
            HerramientasSsh h = Herramientas(retencion);
            string destino = _sshd.Sshd.Destino.Clave;
            string trabajo = Directory.CreateDirectory(Path.Combine(_sshd.Directorio, "trabajo")).FullName;
            _ = await h.ListarDirectoriosAsync(destino, trabajo);
            int shellsAntes = _sshd.Sshd.ContarLineasLog("req pty-req", "req shell");
            string marca = Json(("destino", $"{_sshd.Sshd.Usuario}@{NombreRetenido}"));
            string setCwd = Json(("destino", destino), ("ruta", trabajo));
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_readonly", marca)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, "ssh_set_cwd", setCwd)));
            TaskCompletionSource llamadaMarca = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamadaSetCwd = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult>? enSetCwd = null;
            bool isSetCwdDuranteLaMarca = false;
            retencion.LoDeDetras = async () =>
            {
                enSetCwd = Filtrar(llegadas, h, llamadaSetCwd, 2, "ssh_set_cwd", setCwd);
                isSetCwdDuranteLaMarca = llamadaSetCwd.Task.IsCompleted;
                // Lo que ya entró en su herramienta termina antes de dar la marca: lo que pase con ella no depende de una carrera.
                if (isSetCwdDuranteLaMarca)
                    _ = await enSetCwd.WaitAsync(Espera);
            };

            // Act
            CallToolResult respuestaMarca = await Filtrar(llegadas, h, llamadaMarca, 1, "ssh_set_readonly", marca).WaitAsync(Espera);
            CallToolResult respuestaSetCwd = await enSetCwd!.WaitAsync(Espera);
            int shellsDespues = _sshd.Sshd.ContarLineasLog("req pty-req", "req shell");

            // Assert
            string visto = $"set_cwd='{TextoDe(respuestaSetCwd)}' marca='{TextoDe(respuestaMarca)}' pty-req/shell antes={shellsAntes} después={shellsDespues}";
            _ = shellsAntes.Should().Be(0, "la lectura con ruta absoluta conecta sin abrir el shell: " + visto);
            _ = shellsDespues.Should().Be(0, "ssh_set_cwd lanzado detrás de ssh_set_readonly no abre el shell de login: " + visto);
            _ = isSetCwdDuranteLaMarca.Should().BeFalse("ssh_set_cwd espera a que ssh_set_readonly responda");
            _ = respuestaMarca.IsError.Should().NotBe(true, visto);
            _ = respuestaSetCwd.IsError.Should().NotBe(true, visto);
            _ = TextoDe(respuestaSetCwd).Should().Contain(trabajo);
        }
    }
}
