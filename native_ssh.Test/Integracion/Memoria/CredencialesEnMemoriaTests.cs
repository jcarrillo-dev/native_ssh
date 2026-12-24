using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Memoria
{
    // Las credenciales en la memoria del proceso: la contraseña de NATIVE_SSH_PASSWORD, la passphrase del fichero de
    // NATIVE_SSH_PASSPHRASE_FICHERO, la clave privada (cifrada y sin cifrar) y el token HTTP de NATIVE_SSH_TOKEN_HTTP_FICHERO.
    // Por el binario, contra un sshd propio, en cuatro instantes: antes de conectar, con la sesión abierta, tras
    // ssh_disconnect y en reposo (tras 20 llamadas que no conectan: ssh_status sin destino). En cada uno busca en
    // /proc/<pid>/mem cada credencial en sus formas (UTF-8 y UTF-16; de la clave, la semilla Ed25519 y la parte privada
    // k || A en binario, y el base64 de esa parte tal como está en el fichero).
    // Lo que se exige es lo que native_ssh y su SSH.NET pueden poner a cero; lo demás se mide y se deja en la salida:
    // - el valor de una variable de entorno está en el bloque de entorno del proceso (región [stack]) y, como string, en la
    //   configuración de native_ssh, que lo usa en cada conexión: se cuenta aparte (entorno) y no se exige;
    // - la clave abierta se guarda por su ruta para las conexiones siguientes: su semilla queda una vez, en la clave;
    // - el texto PEM de la clave se lee como string (las expresiones regulares de SSH.NET): su UTF-16 no se exige;
    // - el token llega en cada petición y Kestrel lo pasa a string: tras las peticiones, su UTF-16 no se exige.
    // Control positivo: una variable de entorno de control (región [stack]) en todos los instantes y, con la sesión ya
    // abierta, la salida de un ssh_exec que hace cat de un archivo de control (se queda en el registro de peticiones).
    // El binario se lanza, por stdio y con --http, con el interruptor de las pruebas (VariablePermitirVolcadosPrueba):
    // sin él se marca como no volcable y otro proceso del mismo usuario, como esta prueba, no puede abrir su
    // /proc/<pid>/mem.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class CredencialesEnMemoriaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const int Rellenos = 20;
        private const int LongitudCanario = 30;
        private const int BytesVentanaBase64 = 12;
        private const string VariableControl = "NS_CONTROL_MEMORIA";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_credenciales_{Guid.NewGuid():N}")).FullName;
        private readonly List<(string Clase, byte[] Bytes)> _agujas = [];
        private readonly Dictionary<string, Dictionary<string, int>> _maximos = [];
        private readonly List<string> _textosNuncaEnRespuestas = [];
        private readonly List<string> _fallos = [];
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };
        private readonly string _control = NuevoCanario("QZK");
        private readonly string _controlEntorno = NuevoCanario("QZE");
        private SshdPropio? _sshd;
        private SshdPropio? _sshdContrasena;
        private ClienteMcpBinario? _cliente;
        private ServidorHttpBinario? _servidorHttp;
        private int _puertoHttp;
        private string _token = string.Empty;
        private string _fila = string.Empty;
        private string _variableEnEntorno = string.Empty;
        private bool _isControlPlantado;
        private int _siguienteId;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            _http.Dispose();
            // El binario que murió mal hace que su DisposeAsync lance (ExigirSalidaLimpia): el sshd y lo demás se liberan igual.
            try
            {
                if (_cliente is not null)
                    await _cliente.DisposeAsync();
            }
            finally
            {
                try
                {
                    if (_servidorHttp is not null)
                        await _servidorHttp.DisposeAsync();
                }
                finally
                {
                    _sshd?.Dispose();
                    _sshdContrasena?.Dispose();
                    Directory.Delete(_directorio, recursive: true);
                }
            }
        }

        private static string NuevoCanario(string prefijo) => (prefijo + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(LongitudCanario)))[..LongitudCanario];

        private int Pid => _cliente?.Pid ?? _servidorHttp!.Pid;

        private void Anadir(string clase, string texto)
        {
            _agujas.Add(($"{clase}_utf8", Encoding.UTF8.GetBytes(texto)));
            _agujas.Add(($"{clase}_utf16", Encoding.Unicode.GetBytes(texto)));
        }

        // Lo que se exige en un instante: como mucho 'maximo' copias de esa clase.
        private void Exigir(string instante, string clase, int maximo)
        {
            if (!_maximos.TryGetValue(instante, out Dictionary<string, int>? porClase))
                _maximos[instante] = porClase = [];
            porClase[clase] = maximo;
        }

        private void ExigirEn(string[] instantes, string clase, int maximo)
        {
            foreach (string instante in instantes)
                Exigir(instante, clase, maximo);
        }

        // Una clave sin cifrar en formato OpenSSH: la semilla Ed25519 (k), la parte privada tal como va en el fichero
        // (k || A) y, de la semilla, las ventanas de base64 de 16 caracteres que caben enteras en una línea del fichero (A es
        // la clave pública, que también va en claro en la parte pública del fichero y en authorized_keys).
        private static (byte[] Semilla, byte[] Privada, List<string> Base64) LeerClaveOpenSsh(string ruta)
        {
            string[] lineas = File.ReadAllLines(ruta);
            List<string> cuerpo = [.. lineas.Where(l => l.Length > 0 && !l.StartsWith("-----", StringComparison.Ordinal))];
            string base64 = string.Concat(cuerpo);
            byte[] blob = Convert.FromBase64String(base64);
            int posicion = 0;
            byte[] Leer(int n)
            {
                byte[] trozo = blob.AsSpan(posicion, n).ToArray();
                posicion += n;
                return trozo;
            }

            int LeerEntero() => (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(Leer(4));
            byte[] LeerCadena() => Leer(LeerEntero());
            _ = Leer("openssh-key-v1\0".Length);
            _ = Encoding.ASCII.GetString(LeerCadena()).Should().Be("none", "la clave de la prueba no está cifrada");
            _ = LeerCadena();
            _ = LeerCadena();
            _ = LeerEntero();
            _ = LeerCadena();
            _ = LeerEntero();
            _ = LeerEntero();
            _ = LeerEntero();
            _ = Encoding.ASCII.GetString(LeerCadena()).Should().Be("ssh-ed25519");
            _ = LeerCadena();
            int inicioPrivada = posicion + 4;
            byte[] privada = LeerCadena();
            _ = privada.Length.Should().Be(64);

            // Cada 4 caracteres de base64 dan 3 bytes: las ventanas que empiezan en un múltiplo de 4 y cubren solo bytes de la
            // semilla, y que no cruzan un salto de línea del fichero.
            const int LongitudSemilla = 32;
            List<string> ventanas = [];
            int anchoLinea = cuerpo[0].Length;
            for (int grupo = (inicioPrivada + 2) / 3; (grupo * 3) + BytesVentanaBase64 <= inicioPrivada + LongitudSemilla; grupo++)
            {
                int caracter = grupo * 4;
                if (caracter / anchoLinea == (caracter + 15) / anchoLinea)
                    ventanas.Add(base64.Substring(caracter, 16));
            }

            _ = ventanas.Should().NotBeEmpty();
            return (privada[..LongitudSemilla], privada, ventanas);
        }

        private void AnadirClave(string ruta, bool isBase64Exigido)
        {
            (byte[] semilla, byte[] privada, List<string> base64) = LeerClaveOpenSsh(ruta);
            _agujas.Add(("clave_semilla_bin", semilla));
            _agujas.Add(("clave_privada_bin", privada));
            _agujas.Add(("clave_expandida_bin", SHA512.HashData(semilla)));
            foreach (string ventana in base64)
                Anadir("clave_pem_base64", ventana);
            string[] conClave = ["abierta", "tras", "reposo"];
            ExigirEn(conClave, "clave_semilla_bin", 1);
            ExigirEn(["antes", .. conClave], "clave_privada_bin", 0);
            if (isBase64Exigido)
                ExigirEn(["antes", .. conClave], "clave_pem_base64_utf8", 0);
        }

        private Dictionary<string, string> EntornoBase(SshdPropio sshd, string identidad) => new()
        {
            ["NATIVE_SSH_DIRECTORIO_SSH"] = sshd.Sshd.DirectorioEstado,
            ["NATIVE_SSH_IDENTIDADES"] = identidad,
            [VariableControl] = _controlEntorno
        };

        private async Task IniciarStdioAsync(string fila, Dictionary<string, string> entorno, string? variableEnEntorno = null)
        {
            _fila = fila;
            _variableEnEntorno = variableEnEntorno ?? string.Empty;
            Anadir("control_entorno", _controlEntorno);
            Anadir("control", _control);
            entorno[ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1";
            _cliente = await ClienteMcpBinario.IniciarAsync(entorno);
        }

        // Una pasada del escáner: una línea por clase con sus copias (las de la variable de entorno de la fila, aparte) y
        // las direcciones de lo que se exige. El control tiene que estar.
        private void Medir(string instante)
        {
            List<AparicionMemoria> apariciones = EscanerMemoria.Buscar(Pid, _agujas);
            SortedDictionary<string, int> copias = new(StringComparer.Ordinal);
            foreach ((string clase, byte[] _) in _agujas)
                if (_variableEnEntorno.Length > 0 && clase.EndsWith("_utf8", StringComparison.Ordinal) && !clase.StartsWith("control", StringComparison.Ordinal))
                {
                    copias[clase + "_entorno"] = 0;
                    copias[clase + "_fuera_del_entorno"] = 0;
                }
                else
                    copias[clase] = 0;
            byte[] prefijoEntorno = Encoding.ASCII.GetBytes(_variableEnEntorno + "=");
            foreach (AparicionMemoria aparicion in apariciones)
            {
                string clase = aparicion.Forma;
                if (_variableEnEntorno.Length > 0 && clase.EndsWith("_utf8", StringComparison.Ordinal) && !clase.StartsWith("control", StringComparison.Ordinal))
                    clase += aparicion.Contexto.AsSpan(0, aparicion.Inicio).EndsWith(prefijoEntorno) ? "_entorno" : "_fuera_del_entorno";
                copias[clase] = copias.GetValueOrDefault(clase) + 1;
            }

            _ = _maximos.TryGetValue(instante, out Dictionary<string, int>? maximos);
            foreach ((string clase, int cuantas) in copias)
            {
                bool isExigida = maximos?.ContainsKey(clase) ?? false;
                salida.WriteLine($"MEMORIA fila={_fila} instante={instante} forma={clase} exigida={(isExigida ? "si" : "no")} copias={cuantas}");
            }

            foreach (AparicionMemoria aparicion in apariciones.Where(a => !a.Forma.StartsWith("control", StringComparison.Ordinal)).Take(30))
                salida.WriteLine($"DONDE fila={_fila} instante={instante} forma={aparicion.Forma} 0x{aparicion.Direccion:x} ({aparicion.Region}): {Convert.ToHexString(aparicion.Contexto)}");

            if (copias["control_entorno_utf8"] == 0)
                _fallos.Add($"{instante}: el escáner no encontró la variable de entorno de control");
            if (_isControlPlantado && copias["control_utf8"] + copias["control_utf16"] == 0)
                _fallos.Add($"{instante}: el escáner no encontró la salida de control");
            if (maximos is null)
                return;

            foreach ((string clase, int maximo) in maximos)
                if (copias.GetValueOrDefault(clase) > maximo)
                    _fallos.Add($"{instante}: {clase}={copias.GetValueOrDefault(clase)} (como mucho {maximo})");
        }

        private async Task<string> LlamarAsync(string herramienta, JsonObject argumentos, bool isErrorEsperado = false)
        {
            (bool isError, string texto) = _cliente is not null ? await _cliente.LlamarAsync(herramienta, argumentos) : await LlamarHttpAsync(herramienta, argumentos);
            _ = isError.Should().Be(isErrorEsperado, $"{herramienta}: {texto}");
            return texto;
        }

        // El control en el registro de peticiones: un ssh_exec que hace cat de un archivo con el canario de control.
        private async Task PlantarControlAsync(string destino)
        {
            string archivo = Path.Combine(_directorio, "control.txt");
            await File.WriteAllTextAsync(archivo, $"{_control}\n");
            string texto = await LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"cat {archivo}", ["esperarSegundos"] = 30 });
            _ = texto.Should().Contain(_control);
            _isControlPlantado = true;
        }

        private async Task RellenarAsync()
        {
            for (int i = 0; i < Rellenos; i++)
                _ = await LlamarAsync("ssh_status", []);
        }

        private void ExigirAlFinal()
        {
            string respuestas = _cliente?.Salida ?? string.Empty;
            foreach (string texto in _textosNuncaEnRespuestas)
                _ = respuestas.Contains(texto, StringComparison.Ordinal).Should().BeFalse("ninguna credencial puede salir en una respuesta");
            _ = _fallos.Should().BeEmpty($"las credenciales que native_ssh puede poner a cero no deben quedar en su memoria ({_fila})");
        }

        // NATIVE_SSH_PASSWORD, con un destino que solo admite clave (el método de contraseña se crea y no se usa) y otro que
        // admite también contraseña y no conoce la clave del binario (la de su sshd es otra): la contraseña va por la conexión
        // y el sshd, que no es root y no puede leer /etc/shadow, la rechaza. Fuera del bloque de entorno, ninguna copia.
        [Fact]
        public async Task Contrasena_FueraDelEntornoNoQueda()
        {
            // Arrange
            string contrasena = NuevoCanario("QZC");
            _sshd = new SshdPropio(string.Empty);
            _sshdContrasena = new SshdPropio("Match all\n    PasswordAuthentication yes");
            string directorioSsh = Directory.CreateDirectory(Path.Combine(_directorio, "ssh")).FullName;
            await File.WriteAllLinesAsync(Path.Combine(directorioSsh, "known_hosts"), [.. File.ReadAllLines(_sshd.Sshd.RutaKnownHosts), .. File.ReadAllLines(_sshdContrasena.Sshd.RutaKnownHosts)]);
            File.SetUnixFileMode(Path.Combine(directorioSsh, "known_hosts"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Dictionary<string, string> entorno = EntornoBase(_sshd, _sshd.Sshd.RutaClave);
            entorno["NATIVE_SSH_DIRECTORIO_SSH"] = directorioSsh;
            entorno["NATIVE_SSH_PASSWORD"] = contrasena;
            await IniciarStdioAsync("contrasena", entorno, "NATIVE_SSH_PASSWORD");
            Anadir("contrasena", contrasena);
            _textosNuncaEnRespuestas.Add(contrasena);
            ExigirEn(["abierta", "tras", "reposo"], "contrasena_utf8_fuera_del_entorno", 0);
            Medir("antes");

            // Act
            await PlantarControlAsync(_sshd.Sshd.Destino.Clave);
            // El rechazo es la respuesta de ssh_exec (estado Error y su aviso), no un error de la herramienta.
            string rechazo = await LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _sshdContrasena.Sshd.Destino.Clave, ["comando"] = "true", ["esperarSegundos"] = 30 });
            salida.WriteLine($"RECHAZO {rechazo}");
            foreach (string linea in File.ReadLines(_sshdContrasena.Sshd.RutaLog).Where(l => l.Contains("password", StringComparison.OrdinalIgnoreCase)))
                salida.WriteLine($"SSHD {linea}");
            Medir("abierta");
            _ = await LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = _sshd.Sshd.Destino.Clave });
            Medir("tras");
            await RellenarAsync();
            Medir("reposo");

            // Assert
            _ = rechazo.Should().Contain("Autenticación rechazada", "la contraseña tiene que haber ido al servidor, que la rechaza");
            ExigirAlFinal();
        }

        // Una clave Ed25519 cifrada con la passphrase en NATIVE_SSH_PASSPHRASE_FICHERO: la passphrase, en ninguna forma; de la
        // clave, solo la semilla que guarda la clave abierta.
        [Fact]
        public async Task ClaveCifradaConPassphraseDeFichero_SoloQuedaLaClaveAbierta()
        {
            // Arrange
            string passphrase = NuevoCanario("QZF");
            _sshd = new SshdPropio(string.Empty);
            string clave = Path.Combine(_directorio, "clave_cifrada");
            File.Copy(_sshd.Sshd.RutaClave, clave);
            File.SetUnixFileMode(clave, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            AnadirClave(clave, isBase64Exigido: false);
            await CifrarAsync(clave, passphrase);
            string fichero = Path.Combine(_directorio, "passphrase");
            await File.WriteAllTextAsync(fichero, passphrase + "\n");
            File.SetUnixFileMode(fichero, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Dictionary<string, string> entorno = EntornoBase(_sshd, clave);
            entorno["NATIVE_SSH_PASSPHRASE_FICHERO"] = fichero;
            await IniciarStdioAsync("clave_cifrada", entorno);
            Anadir("passphrase", passphrase);
            _textosNuncaEnRespuestas.Add(passphrase);
            ExigirEn(["antes", "abierta", "tras", "reposo"], "passphrase_utf8", 0);
            ExigirEn(["antes", "abierta", "tras", "reposo"], "passphrase_utf16", 0);
            Medir("antes");

            // Act
            await PlantarControlAsync(_sshd.Sshd.Destino.Clave);
            Medir("abierta");
            _ = await LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = _sshd.Sshd.Destino.Clave });
            Medir("tras");
            await RellenarAsync();
            Medir("reposo");

            // Assert
            ExigirAlFinal();
        }

        // La misma clave sin cifrar: de lo leído del fichero, ni el base64 en UTF-8 ni la parte privada en binario; la
        // semilla, solo en la clave abierta.
        [Fact]
        public async Task ClaveSinCifrar_SoloQuedaLaClaveAbierta()
        {
            // Arrange
            _sshd = new SshdPropio(string.Empty);
            AnadirClave(_sshd.Sshd.RutaClave, isBase64Exigido: true);
            await IniciarStdioAsync("clave_sin_cifrar", EntornoBase(_sshd, _sshd.Sshd.RutaClave));
            Medir("antes");

            // Act
            await PlantarControlAsync(_sshd.Sshd.Destino.Clave);
            Medir("abierta");
            _ = await LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = _sshd.Sshd.Destino.Clave });
            Medir("tras");
            await RellenarAsync();
            Medir("reposo");

            // Assert
            ExigirAlFinal();
        }

        // El token del modo HTTP leído de NATIVE_SSH_TOKEN_HTTP_FICHERO: al arrancar, en ninguna forma (solo se guarda su
        // sha256); tras las peticiones, que lo llevan en su cabecera, ninguna copia en UTF-8 (Kestrel lo pasa a string: el
        // UTF-16 se mide).
        [Fact]
        public async Task TokenHttpDeFichero_NoQuedaMasQueEnLasCabeceras()
        {
            // Arrange
            _token = NuevoCanario("QZT");
            _sshd = new SshdPropio(string.Empty);
            string fichero = Path.Combine(_directorio, "token");
            await File.WriteAllTextAsync(fichero, _token + "\n");
            File.SetUnixFileMode(fichero, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            _fila = "token_http";
            Anadir("control_entorno", _controlEntorno);
            Anadir("control", _control);
            Anadir("token", _token);
            Exigir("cargado", "token_utf8", 0);
            Exigir("cargado", "token_utf16", 0);
            ExigirEn(["tras", "reposo"], "token_utf8", 0);
            await ArrancarHttpAsync(fichero);
            Medir("cargado");

            // Act
            await PlantarControlAsync(_sshd.Sshd.Destino.Clave);
            Medir("tras");
            await RellenarAsync();
            Medir("reposo");

            // Assert
            ExigirAlFinal();
        }

        // ssh-keygen -p cifra la copia con la passphrase, con su formato y su kdf por defecto (bcrypt, aes256-ctr).
        private static async Task CifrarAsync(string clave, string passphrase)
        {
            ProcessStartInfo inicio = new("ssh-keygen", ["-q", "-p", "-P", string.Empty, "-N", passphrase, "-f", clave]) { RedirectStandardOutput = true, RedirectStandardError = true };
            using Process proceso = Process.Start(inicio)!;
            string errores = await proceso.StandardError.ReadToEndAsync();
            await proceso.WaitForExitAsync();
            _ = proceso.ExitCode.Should().Be(0, errores);
            _ = (await File.ReadAllTextAsync(clave)).Should().Contain("BEGIN OPENSSH PRIVATE KEY");
        }

        private async Task ArrancarHttpAsync(string ficheroToken)
        {
            Dictionary<string, string> entorno = EntornoBase(_sshd!, _sshd!.Sshd.RutaClave);
            entorno[TokenHttp.VariableFichero] = ficheroToken;
            entorno[ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1";
            _servidorHttp = await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(entorno);
            _puertoHttp = _servidorHttp.Puerto;
        }

        // tools/call por HTTP (sin estado: cada POST es una petición completa), con el token en la cabecera.
        private async Task<(bool IsError, string Texto)> LlamarHttpAsync(string herramienta, JsonObject argumentos)
        {
            string cuerpo = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = Interlocked.Increment(ref _siguienteId),
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = herramienta, ["arguments"] = argumentos }
            }.ToJsonString();
            using HttpRequestMessage peticion = new(HttpMethod.Post, $"http://127.0.0.1:{_puertoHttp}/mcp") { Content = new StringContent(cuerpo, Encoding.UTF8, "application/json") };
            peticion.Headers.Accept.ParseAdd("application/json");
            peticion.Headers.Accept.ParseAdd("text/event-stream");
            _ = peticion.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_token}");
            using HttpResponseMessage respuesta = await _servidorHttp!.EnviarAsync(_http, peticion);
            string texto = await respuesta.Content.ReadAsStringAsync();
            string json = texto.Split('\n').FirstOrDefault(l => l.StartsWith("data: ", StringComparison.Ordinal)) is { } dato ? dato["data: ".Length..] : texto;
            JsonNode resultado = JsonNode.Parse(json)!["result"] ?? throw new InvalidOperationException($"Respuesta sin 'result' ({(int)respuesta.StatusCode}): {texto}");
            string bloques = string.Join('\n', resultado["content"]!.AsArray().Select(b => b!["text"]?.GetValue<string>() ?? string.Empty));
            return (resultado["isError"]?.GetValue<bool>() ?? false, bloques);
        }
    }
}
