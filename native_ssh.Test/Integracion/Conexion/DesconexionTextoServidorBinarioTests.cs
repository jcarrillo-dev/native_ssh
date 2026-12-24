using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Comun;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Conexion
{
    // Por el binario, de punta a punta, en la respuesta y en el log: la descripción de un SSH_MSG_DISCONNECT que cita un secreto
    // que el modelo mandó antes con ssh_input y secreto=true en esa sesión. La biblioteca (externo/SSH.NET) escapaba y cortaba esa
    // descripción en su excepción (ServerText) antes de que native_ssh tapara: un secreto con letras fuera de US-ASCII salía
    // entero con \xNN, y uno en el corte de 256 caracteres, su principio. native_ssh lo tapa sobre el texto tal como llegó, lo
    // acota y lo escapa después.
    // Un proxy delante del sshd confinado: la primera conexión llega al sshd (el shell, ssh_input); después corta y las siguientes
    // las atiende él como un servidor que, tras su banner, se despide con un SSH_MSG_DISCONNECT (antes del intercambio de claves:
    // lo único que se puede fabricar sin un servidor SSH propio). La sesión es la misma, con sus secretos: el siguiente comando
    // reconecta y su error cita la descripción. Los casos «enteroCorto», «barra» y «espacio» son de control, como en el sftp.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class DesconexionTextoServidorBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Marca = "[native_ssh: secreto oculto]";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_desctexto_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private Proxy? _proxy;
        private ClienteMcpBinario? _cliente;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_cliente is not null)
                    await _cliente.DisposeAsync();
                if (_proxy is not null)
                    await _proxy.DisposeAsync();
                _sshd?.Dispose();
            }
            finally
            {
                Directory.Delete(_directorio, recursive: true);
            }
        }

        [Theory]
        [InlineData("corte", "Kq7Zp2Wm9Xv4Rt6Yh3Ns")]
        [InlineData("noascii", "Hñ7qZ€3vB9xKw")]
        [InlineData("enteroCorto", "Bv5Nx8Kq2Lm7")]
        [InlineData("barra", "Pw\\Lm8Qz5Rx2Tn")]
        [InlineData("espacio", "Gd4 Jk7Pq2Wx")]
        public async Task DescripcionConElSecreto_NiEnteraNiEnTrozo_EnLaRespuestaYEnElLog(string caso, string secreto)
        {
            // Arrange: el sshd, el proxy delante (su known_hosts lleva la clave del sshd con el puerto del proxy), el binario y el
            // secreto ya enviado por el proxy con secreto=true.
            _sshd = new SshdPropio(string.Empty);
            _proxy = new Proxy(_sshd.Sshd.Puerto);
            string directorioSsh = Directory.CreateDirectory(Path.Combine(_directorio, "ssh")).FullName;
            File.SetUnixFileMode(directorioSsh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string linea = File.ReadAllLines(_sshd.Sshd.RutaKnownHosts).Single(static l => l.Trim().Length > 0);
            await File.WriteAllTextAsync(Path.Combine(directorioSsh, "known_hosts"), $"[127.0.0.1]:{_proxy.Puerto.ToString(CultureInfo.InvariantCulture)} {linea[(linea.IndexOf(' ', StringComparison.Ordinal) + 1)..]}\n");
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = directorioSsh,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Path.Combine(_directorio, "bandeja")
            });
            string destino = $"{_sshd.Sshd.Usuario}@127.0.0.1:{_proxy.Puerto.ToString(CultureInfo.InvariantCulture)}";
            await RegistrarAsync(destino, secreto);

            // Act: el proxy corta y se despide desde entonces con la descripción; los comandos siguientes reconectan hasta que uno
            // dice que no pudo conectar (el primero puede ver antes la conexión perdida).
            string prefijo = caso == "corte" ? new string('E', 240) : "Fallo del servidor: ";
            _proxy.Cortar(Encoding.UTF8.GetBytes(prefijo + secreto + " fin"));
            List<string> respuestas = [];
            for (int intento = 0; intento < 5 && !respuestas.Any(static r => r.Contains("No se pudo conectar", StringComparison.Ordinal)); intento++)
            {
                (bool _, string respuesta) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo hola" });
                respuestas.Add(respuesta);
            }

            string log = await _cliente.TerminarAsync();

            // Assert
            foreach (string respuesta in respuestas)
                salida.WriteLine($"ssh_exec: {respuesta}");
            string sinTraza = string.Join('\n', log.Split('\n').Where(static l => !l.Contains("[DEBUG-INTERNAL]", StringComparison.Ordinal)));
            using (new AssertionScope())
            {
                _ = _proxy.Despedidas.Should().BeGreaterThan(0, "algún comando reconectó y recibió la despedida");
                _ = respuestas.Should().Contain(static r => r.Contains("No se pudo conectar", StringComparison.Ordinal), "el error de la reconexión cita la descripción");
                foreach (string respuesta in respuestas)
                    SinTrozo(respuesta, secreto, "la respuesta");
                SinTrozo(sinTraza, secreto, "el log");
                if (caso != "corte")
                    _ = respuestas.Should().Contain(static r => r.Contains(Marca, StringComparison.Ordinal), "el secreto, dentro de la descripción, sale como la marca");
            }
        }

        // Ningún trozo del secreto de 4 caracteres o más (ninguno de los secretos de esta prueba comparte uno con los textos de
        // native_ssh). Un secreto escapado por la biblioteca (\xNN, \\) deja a la vista sus trozos de solo ASCII.
        private static void SinTrozo(string texto, string secreto, string que)
        {
            for (int inicio = 0; inicio + 4 <= secreto.Length; inicio++)
                _ = texto.Should().NotContain(secreto.Substring(inicio, 4), $"{que}: un trozo del secreto desde el carácter {inicio}");
        }

        // Un comando que pide el secreto y lo lee: se espera a que lo pida (que ya esté leyendo) y se manda con secreto=true.
        private async Task RegistrarAsync(string destino, string secreto)
        {
            (bool _, string lanzada) = await _cliente!.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "printf 'clave: '; read -r -s V; echo leida", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(lanzada.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await _cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "clave:");

            (bool isError, string entrada) = await _cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            _ = isError.Should().BeFalse(entrada);
            _ = entrada.Should().Contain("leida", "el comando leyó el secreto y terminó");
        }

        // Escucha en un puerto de las pruebas. Hasta Cortar, reenvía cada conexión al sshd; Cortar cierra las reenviadas y, desde
        // entonces, cada conexión nueva recibe el banner y, tras la línea del cliente, un SSH_MSG_DISCONNECT con la descripción.
        // Sus tareas recogen sus excepciones (un cliente que corta, el cierre del proxy): ninguna queda sin observar.
        private sealed class Proxy : IAsyncDisposable
        {
            private readonly TcpListener _escucha = PuertosPruebas.Ocupar(IPAddress.Loopback);
            private readonly int _puertoSshd;
            private readonly CancellationTokenSource _fin = new();
            private readonly List<TcpClient> _reenviadas = [];
            private readonly List<Task> _tareas = [];
            private readonly Lock _candado = new();
            private readonly Task _aceptar;
            private byte[]? _descripcion;
            private int _despedidas;

            public Proxy(int puertoSshd)
            {
                _puertoSshd = puertoSshd;
                _aceptar = AceptarAsync();
            }

            public int Puerto => ((IPEndPoint)_escucha.LocalEndpoint).Port;

            public int Despedidas => Volatile.Read(ref _despedidas);

            public void Cortar(byte[] descripcion)
            {
                lock (_candado)
                {
                    _descripcion = descripcion;
                    foreach (TcpClient reenviada in _reenviadas)
                        reenviada.Dispose();
                    _reenviadas.Clear();
                }
            }

            public async ValueTask DisposeAsync()
            {
                await _fin.CancelAsync();
                _escucha.Stop();
                lock (_candado)
                {
                    foreach (TcpClient reenviada in _reenviadas)
                        reenviada.Dispose();
                    _reenviadas.Clear();
                }

                Task[] tareas;
                lock (_candado)
                    tareas = [.. _tareas, _aceptar];
                try
                {
                    await Task.WhenAll(tareas).WaitAsync(TimeSpan.FromSeconds(30));
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
                {
                    // Flujo normal: el cierre del proxy corta las tareas que quedaban esperando.
                    DepuracionInterna.Escribir($"proxy cerrado: {ex.GetType().Name}: {ex.Message}");
                }

                _fin.Dispose();
            }

            private async Task AceptarAsync()
            {
                while (!_fin.IsCancellationRequested)
                {
                    TcpClient cliente;
                    try
                    {
                        cliente = await _escucha.AcceptTcpClientAsync(_fin.Token);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                    {
                        // Flujo normal: el proxy se cierra.
                        DepuracionInterna.Escribir($"proxy: deja de aceptar: {ex.GetType().Name}: {ex.Message}");
                        return;
                    }

                    Task tarea = AtenderAsync(cliente);
                    lock (_candado)
                        _tareas.Add(tarea);
                }
            }

            private async Task AtenderAsync(TcpClient cliente)
            {
                byte[]? descripcion;
                lock (_candado)
                {
                    descripcion = _descripcion;
                    if (descripcion is null)
                        _reenviadas.Add(cliente);
                }

                try
                {
                    if (descripcion is null)
                        await ReenviarAsync(cliente);
                    else
                        await DespedirAsync(cliente, descripcion);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // Flujo normal: un lado cortó (Cortar, el cliente o el cierre del proxy).
                    DepuracionInterna.Escribir($"proxy: conexión terminada: {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    cliente.Dispose();
                }
            }

            private async Task ReenviarAsync(TcpClient cliente)
            {
                using TcpClient sshd = new();
                lock (_candado)
                    _reenviadas.Add(sshd);
                await sshd.ConnectAsync(IPAddress.Loopback, _puertoSshd, _fin.Token);
                NetworkStream deCliente = cliente.GetStream();
                NetworkStream deSshd = sshd.GetStream();
                Task ida = deCliente.CopyToAsync(deSshd, _fin.Token);
                Task vuelta = deSshd.CopyToAsync(deCliente, _fin.Token);
                Task primera = await Task.WhenAny(ida, vuelta);
                cliente.Dispose();
                sshd.Dispose();
                try
                {
                    await Task.WhenAll(ida, vuelta);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
                {
                    // Flujo normal: al cerrar un lado, la copia del otro falla.
                    DepuracionInterna.Escribir($"proxy: reenvío cortado ({(primera == ida ? "ida" : "vuelta")}): {ex.GetType().Name}: {ex.Message}");
                }
            }

            // El banner, la línea del cliente y un SSH_MSG_DISCONNECT sin cifrar (SSH_DISCONNECT_PROTOCOL_ERROR, la descripción, el
            // idioma vacío); después, lee hasta que el cliente cierra.
            private async Task DespedirAsync(TcpClient cliente, byte[] descripcion)
            {
                NetworkStream flujo = cliente.GetStream();
                await flujo.WriteAsync("SSH-2.0-OpenSSH_9.9\r\n"u8.ToArray(), _fin.Token);
                byte[] unByte = new byte[1];
                int leidos;
                do
                    leidos = await flujo.ReadAsync(unByte, _fin.Token);
                while (leidos > 0 && unByte[0] != (byte)'\n');

                using MemoryStream carga = new();
                carga.WriteByte(1);
                carga.Write([0, 0, 0, 2]);
                byte[] largo = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(largo, (uint)descripcion.Length);
                carga.Write(largo);
                carga.Write(descripcion);
                carga.Write([0, 0, 0, 0]);
                int relleno = 8 - (((int)carga.Length + 5) % 8);
                if (relleno < 4)
                    relleno += 8;
                byte[] paquete = new byte[5 + carga.Length + relleno];
                BinaryPrimitives.WriteUInt32BigEndian(paquete, (uint)(carga.Length + relleno + 1));
                paquete[4] = (byte)relleno;
                carga.ToArray().CopyTo(paquete, 5);
                await flujo.WriteAsync(paquete, _fin.Token);
                _ = Interlocked.Increment(ref _despedidas);
                byte[] resto = new byte[4096];
                do
                    leidos = await flujo.ReadAsync(resto, _fin.Token);
                while (leidos > 0);
            }
        }
    }
}
