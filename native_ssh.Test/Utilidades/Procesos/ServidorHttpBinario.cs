using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using NativeSsh.Seguridad;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // El binario NativeSsh en modo HTTP como subproceso de una prueba, por un solo sitio: lo arranca con el entorno cerrado
    // (sin las credenciales, el token ni el interruptor de volcados del proceso de pruebas, sin la configuración de ssh del
    // usuario y solo contra sshd confinados: SshdConfinados), pasa todo lo que se le manda por la guarda de sudo
    // (GuardaSudoBinario), también lo que va crudo por un socket, y exige al pararlo que termine limpio: con SIGTERM, el
    // anfitrión de ASP.NET Core se para en orden y sale con el código que devuelve Program (0); uno distinto, o la muerte por
    // una señal, es un fallo con su stderr.
    [SupportedOSPlatform("linux")]
    public sealed class ServidorHttpBinario : IAsyncDisposable
    {
        private static readonly string[] Heredadas = [TokenHttp.VariableToken, TokenHttp.VariableFichero, "NATIVE_SSH_PUERTO_HTTP", "NATIVE_SSH_PASSWORD", "NATIVE_SSH_PASSPHRASE", "NATIVE_SSH_PASSPHRASE_FICHERO", "NATIVE_SSH_DIRECTORIO_SSH", ProteccionMemoria.VariablePermitirVolcadosPrueba];

        private readonly Process _proceso;
        private readonly StringBuilder _errores = new();
        private readonly Task _lectura;
        private readonly TaskCompletionSource _listo = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly string? _bandeja;
        private bool _isTerminado;

        private ServidorHttpBinario(Process proceso, int puerto, string? bandeja)
        {
            _proceso = proceso;
            Puerto = puerto;
            _bandeja = bandeja;
            _lectura = ClienteMcpBinario.EnHiloPropio(LeerErrores);
            _ = Task.Run(() => proceso.StandardOutput.ReadToEndAsync());
        }

        public int Puerto { get; }

        public int Pid => _proceso.Id;

        public bool HasTerminado => _proceso.HasExited;

        // Todo lo que el servidor ha escrito en stderr hasta ahora.
        public string Errores
        {
            get
            {
                lock (_errores)
                    return _errores.ToString();
            }
        }

        // modo: --http o --http-unsecure. entorno: lo que la prueba pone encima del entorno cerrado (el token, el directorio de
        // ssh de un sshd confinado, el interruptor de volcados…). envoltorio: un programa con sus argumentos que lanza el
        // binario (va detrás, como su último argumento), p. ej. para comprobar qué pasa si muere por una señal.
        public static ServidorHttpBinario Arrancar(int puerto, IReadOnlyDictionary<string, string> entorno, string modo = "--http", IReadOnlyList<string>? envoltorio = null)
        {
            ProcessStartInfo inicio = new(envoltorio is null ? ClienteMcpBinario.RutaBinario : envoltorio[0])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            if (envoltorio is not null)
            {
                for (int i = 1; i < envoltorio.Count; i++)
                    inicio.ArgumentList.Add(envoltorio[i]);
                inicio.ArgumentList.Add(ClienteMcpBinario.RutaBinario);
            }

            foreach (string argumento in (string[])[modo, "--puerto", puerto.ToString(CultureInfo.InvariantCulture)])
                inicio.ArgumentList.Add(argumento);
            foreach (string variable in Heredadas)
                _ = inicio.Environment.Remove(variable);
            inicio.Environment["NATIVE_SSH_CONFIG_SSH"] = "none";
            foreach ((string clave, string valor) in entorno)
                inicio.Environment[clave] = valor;
            // Su bandeja local, como la del binario por stdio (ClienteMcpBinario.PonerBandeja).
            string? bandeja = ClienteMcpBinario.PonerBandeja(inicio.Environment, entorno);
            SshdConfinados.CerrarEntorno(inicio.Environment);
            return new ServidorHttpBinario(Process.Start(inicio)!, puerto, bandeja);
        }

        // El binario en modo HTTP en un puerto de Libre(), ya escuchando (con su línea de listo). Si no pudo escuchar porque el
        // puerto ya estaba en uso (PuertosPruebas.EnPuertoLibre: entre la sonda y su escucha pasa su arranque), termina con 1 y su
        // error lo dice: ese intento se descarta, sin exigirle salida limpia (no llegó a escuchar), y se arranca en otro puerto,
        // hasta PuertosPruebas.IntentosPuertoTomado veces. Cualquier otro fallo sale tal cual, con el binario parado.
        public static async Task<ServidorHttpBinario> ArrancarEnPuertoLibreAsync(IReadOnlyDictionary<string, string> entorno, string modo = "--http", IReadOnlyList<string>? envoltorio = null)
        {
            for (int intento = 1; ; intento++)
            {
                ServidorHttpBinario servidor = Arrancar(PuertosPruebas.Libre(), entorno, modo, envoltorio);
                try
                {
                    await servidor.EsperarListoAsync();
                    return servidor;
                }
                catch (InvalidOperationException)
                {
                    // Terminó sin la línea de listo: su código y su error dicen si fue por el puerto.
                    int codigo = await servidor.EsperarFinAsync(TimeSpan.FromSeconds(10));
                    await servidor.DisposeAsync();
                    if (intento >= PuertosPruebas.IntentosPuertoTomado || !servidor.IsPuertoTomado(codigo))
                        throw;
                    PuertosPruebas.AnotarPuertoTomado("binario por HTTP", servidor.Puerto, intento);
                }
                catch
                {
                    // Relanza con el binario parado: quien llama no llegó a tenerlo y no lo pararía.
                    await servidor.DescartarAsync();
                    throw;
                }
            }
        }

        // Hasta la línea de listo de este servidor ('MCP escuchando en …', tras abrir todas sus escuchas); si termina antes,
        // falla con su stderr.
        public Task EsperarListoAsync() => _listo.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Para un servidor que tiene que terminar solo (p. ej. sin token no arranca): su código, sin exigir que sea 0. Si no
        // termina en 'plazo', se mata y es un TimeoutException con su stderr.
        public async Task<int> EsperarFinAsync(TimeSpan plazo)
        {
            _isTerminado = true;
            using CancellationTokenSource limite = new(plazo);
            try
            {
                await _proceso.WaitForExitAsync(limite.Token);
            }
            catch (OperationCanceledException ex)
            {
                NativeSsh.Comun.DepuracionInterna.Escribir($"el servidor HTTP {_proceso.Id} no terminó solo en {plazo.TotalSeconds:0} s: {ex.Message}");
                _proceso.Kill(entireProcessTree: true);
                await _proceso.WaitForExitAsync();
                throw new TimeoutException($"El servidor HTTP no terminó solo en {plazo.TotalSeconds:0} s (se ha matado). stderr:\n{Errores}");
            }

            await _lectura;
            return _proceso.ExitCode;
        }

        // Un socket conectado al servidor con estos bytes ya escritos (una petición que HttpClient no deja escribir así), después
        // de pasarlos por la guarda de sudo; quien llama lee la respuesta y lo cierra.
        public async Task<TcpClient> AbrirConAsync(byte[] cabeceras, byte[] cuerpo)
        {
            GuardaSudoBinario.Exigir(Encoding.UTF8.GetString(cabeceras), isServidorAjeno: false);
            GuardaSudoBinario.Exigir(Encoding.UTF8.GetString(cuerpo), isServidorAjeno: false);
            TcpClient cliente = new();
            try
            {
                await cliente.ConnectAsync(IPAddress.Loopback, Puerto);
                NetworkStream red = cliente.GetStream();
                await red.WriteAsync(cabeceras);
                await red.WriteAsync(cuerpo);
                return cliente;
            }
            catch
            {
                cliente.Dispose();
                throw;
            }
        }

        // Una petición por HTTP, con su cuerpo antes por la guarda de sudo.
        public async Task<HttpResponseMessage> EnviarAsync(HttpClient http, HttpRequestMessage peticion)
        {
            if (peticion.Content is not null)
                GuardaSudoBinario.Exigir(await peticion.Content.ReadAsStringAsync(), isServidorAjeno: false);
            return await http.SendAsync(peticion);
        }

        // Bytes crudos por un socket (una petición cortada a propósito, con FIN o con RST), también por la guarda de sudo.
        public void EnviarCrudo(byte[] cabeceras, byte[] cuerpo, bool isRst)
        {
            GuardaSudoBinario.Exigir(Encoding.UTF8.GetString(cabeceras), isServidorAjeno: false);
            GuardaSudoBinario.Exigir(Encoding.UTF8.GetString(cuerpo), isServidorAjeno: false);
            using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Connect(IPAddress.Loopback, Puerto);
            _ = socket.Send(cabeceras);
            _ = socket.Send(cuerpo);
            if (isRst)
                socket.LingerState = new LingerOption(enable: true, seconds: 0);
            socket.Close();
        }

        // Lo para con SIGTERM y exige que termine en 10 s con el código 0; devuelve su stderr. Si no termina, se mata y es un
        // TimeoutException con su stderr.
        public async Task<string> DetenerAsync()
        {
            _isTerminado = true;
            if (!_proceso.HasExited)
                MandarSigterm(_proceso.Id);

            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(10));
            try
            {
                await _proceso.WaitForExitAsync(plazo.Token);
            }
            catch (OperationCanceledException ex)
            {
                NativeSsh.Comun.DepuracionInterna.Escribir($"el servidor HTTP {_proceso.Id} no terminó en 10 s tras SIGTERM: {ex.Message}");
                _proceso.Kill(entireProcessTree: true);
                await _proceso.WaitForExitAsync();
                throw new TimeoutException($"El servidor HTTP no terminó en 10 s tras SIGTERM (se ha matado). stderr:\n{Errores}");
            }

            await _lectura;
            ClienteMcpBinario.ExigirSalidaLimpia(_proceso, "al pararlo con SIGTERM", Errores);
            return Errores;
        }

        // No pudo escuchar porque el puerto ya estaba en uso: termina con 1 y su error lo dice (Program.cs, con el mensaje de
        // Kestrel).
        private bool IsPuertoTomado(int codigo) =>
            codigo == 1
            && Errores.Contains($"Error al iniciar el servidor HTTP en el puerto {Puerto.ToString(CultureInfo.InvariantCulture)}: ", StringComparison.Ordinal)
            && Errores.Contains("address already in use", StringComparison.OrdinalIgnoreCase);

        // Lo para sin exigirle nada (SIGKILL si sigue vivo): un arranque que ya falló por otra causa, que es la que sale.
        private async Task DescartarAsync()
        {
            _isTerminado = true;
            if (!_proceso.HasExited)
                _proceso.Kill(entireProcessTree: true);
            await _proceso.WaitForExitAsync();
            _proceso.Dispose();
            ClienteMcpBinario.BorrarBandeja(_bandeja);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_isTerminado)
                {
                    if (!_proceso.HasExited)
                        _ = await DetenerAsync();
                    else
                    {
                        await _lectura;
                        ClienteMcpBinario.ExigirSalidaLimpia(_proceso, "antes de que la prueba lo parara", Errores);
                    }
                }
            }
            finally
            {
                _proceso.Dispose();
                ClienteMcpBinario.BorrarBandeja(_bandeja);
            }
        }

        private string LeerErrores()
        {
            while (_proceso.StandardError.ReadLine() is { } linea)
            {
                lock (_errores)
                    _ = _errores.Append(linea).Append('\n');
                if (linea.Contains("MCP escuchando en", StringComparison.Ordinal))
                    _ = _listo.TrySetResult();
            }

            _ = _listo.TrySetException(new InvalidOperationException($"El servidor terminó sin la línea de listo. stderr:\n{Errores}"));
            return Errores;
        }

        // SIGTERM solo al proceso que arrancó esta instancia y que sigue vivo (su pid no se ha podido reutilizar: no se ha
        // recogido), con kill(1) y el pid como argumento, sin pasar por un shell. También la usa ClienteMcpBinario con el suyo.
        internal static void MandarSigterm(int pid)
        {
            using Process kill = Process.Start(new ProcessStartInfo("kill", ["-TERM", pid.ToString(CultureInfo.InvariantCulture)]) { RedirectStandardError = true })!;
            string error = kill.StandardError.ReadToEnd();
            kill.WaitForExit();
            if (kill.ExitCode != 0)
                throw new InvalidOperationException($"No se pudo mandar SIGTERM al binario {pid}: {error}");
        }
    }
}
