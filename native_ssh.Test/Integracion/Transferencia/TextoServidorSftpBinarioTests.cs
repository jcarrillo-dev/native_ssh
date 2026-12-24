using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // Por el binario, de punta a punta, en la respuesta y en el log: el mensaje de estado de un servidor sftp que cita un secreto
    // que el modelo mandó antes con ssh_input y secreto=true. La biblioteca (externo/SSH.NET) escapaba y cortaba ese texto en su
    // excepción (ServerText: lo que no es US-ASCII imprimible como \xNN, la barra como \\, y lo de más de 256 caracteres fuera,
    // con «...») antes de que native_ssh tapara: un secreto con letras fuera de US-ASCII salía entero con \xNN, y uno en el corte,
    // su principio. native_ssh lo tapa sobre el texto tal como llegó, lo acota y lo escapa después.
    // El servidor sftp es falso (el subsistema del sshd confinado, en python): contesta bien a INIT y REALPATH y a todo lo demás con
    // SSH_FX_FAILURE y el mensaje. Los casos «enteroCorto», «barra» y «espacio» son de control: salían tapados también antes (el
    // espacio lo deja el escape de los textos libres de la biblioteca; la barra doblada coincide con la forma JSON del secreto).
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class TextoServidorSftpBinarioTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Marca = "[native_ssh: secreto oculto]";

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_sftptexto_{Guid.NewGuid():N}")).FullName;
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;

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

        // El subsistema sftp falso: a INIT, la versión 3; a REALPATH, '/' (o, con isFallarRealpath, el fallo); a todo lo demás,
        // el estado 'codigo' (SSH_FX_FAILURE, 4, si no se dice) con 'mensaje'.
        private static string Servidor(byte[] mensaje, bool isFallarRealpath = false, int codigo = 4) => $$"""
            import sys, struct
            i = sys.stdin.buffer; o = sys.stdout.buffer
            MSG = bytes.fromhex('{{Convert.ToHexString(mensaje)}}')
            def leer(n):
                b = b''
                while len(b) < n:
                    t = i.read(n - len(b))
                    if not t: sys.exit(0)
                    b += t
                return b
            def s(x): return struct.pack('>I', len(x)) + x
            def enviar(tipo, cuerpo):
                o.write(struct.pack('>IB', len(cuerpo) + 1, tipo) + cuerpo); o.flush()
            while True:
                n = struct.unpack('>I', leer(4))[0]
                p = leer(n)
                t = p[0]
                if t == 1:
                    enviar(2, struct.pack('>I', 3))
                    continue
                rid = struct.unpack('>I', p[1:5])[0]
                if t == 16 and not {{(isFallarRealpath ? "True" : "False")}}:
                    enviar(104, struct.pack('>II', rid, 1) + s(b'/') + s(b'/') + struct.pack('>I', 0))
                else:
                    enviar(101, struct.pack('>II', rid, {{codigo}}) + s(MSG) + s(b''))
            """;

        // corte: el secreto, de solo ASCII, cruza los 256 caracteres; noascii: lleva letras fuera de US-ASCII; los demás, de control.
        [Theory]
        [InlineData("corte", "Kq7Zp2Wm9Xv4Rt6Yh3Ns")]
        [InlineData("noascii", "Hñ7qZ€3vB9xKw")]
        [InlineData("enteroCorto", "Bv5Nx8Kq2Lm7")]
        [InlineData("barra", "Pw\\Lm8Qz5Rx2Tn")]
        [InlineData("espacio", "Gd4 Jk7Pq2Wx")]
        public async Task MensajeDeEstadoConElSecreto_NiEnteroNiEnTrozo_EnLaRespuestaYEnElLog(string caso, string secreto)
        {
            // Arrange: el sshd confinado con el subsistema falso, el binario y el secreto ya enviado con secreto=true.
            string prefijo = caso == "corte" ? new string('E', 240) : "Fallo del servidor: ";
            string script = Path.Combine(_directorio, "sftp_falso.py");
            await File.WriteAllTextAsync(script, Servidor(Encoding.UTF8.GetBytes(prefijo + secreto + " fin")));
            File.SetUnixFileMode(_directorio, (UnixFileMode)0b111_101_101);
            ArchivoEjecutable.Reinstalar(script, (UnixFileMode)0b111_101_101);
            _sshd = new SshdPropio($"Subsystem sftp /usr/bin/python3 {script}");
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Path.Combine(_directorio, "bandeja")
            });
            string destino = _sshd.Sshd.Destino.Clave;
            await RegistrarAsync(destino, secreto);

            // Act: la bajada va por sftp, y el servidor contesta a la lectura con el mensaje.
            (bool isError, string respuesta) = await _cliente.LlamarAsync("ssh_download_file", new JsonObject { ["destino"] = destino, ["ruta"] = "/etc/hostname", ["nombreLocal"] = $"{caso}.bin" });
            string log = await _cliente.TerminarAsync();

            // Assert
            salida.WriteLine($"ssh_download_file (error={isError}): {respuesta}");
            string sinTraza = string.Join('\n', log.Split('\n').Where(static l => !l.Contains("[DEBUG-INTERNAL]", StringComparison.Ordinal)));
            using (new AssertionScope())
            {
                _ = isError.Should().BeTrue("el servidor sftp falla la lectura");
                SinTrozo(respuesta, secreto, "la respuesta");
                SinTrozo(sinTraza, secreto, "el log");
                if (caso != "corte")
                    _ = respuesta.Should().Contain(Marca, "el secreto, dentro del texto que se cita, sale como la marca");
            }
        }

        // Las otras dos ramas de estado del adaptador (CanalSftpSshNet.Traducir), por el mismo camino: el servidor contesta a la
        // apertura del archivo con SSH_FX_NO_SUCH_FILE (2) o SSH_FX_PERMISSION_DENIED (3) y el mensaje (la de SSH_FX_FAILURE, arriba).
        [Theory]
        [InlineData(2, "corte", "Kq7Zp2Wm9Xv4Rt6Yh3Ns")]
        [InlineData(2, "noascii", "Hñ7qZ€3vB9xKw")]
        [InlineData(3, "corte", "Kq7Zp2Wm9Xv4Rt6Yh3Ns")]
        [InlineData(3, "noascii", "Hñ7qZ€3vB9xKw")]
        public async Task MensajeDeEstadoDeCadaRamaConElSecreto_NiEnteroNiEnTrozo_EnLaRespuestaYEnElLog(int codigo, string caso, string secreto)
        {
            // Arrange
            string prefijo = caso == "corte" ? new string('E', 240) : "Fallo del servidor: ";
            string script = Path.Combine(_directorio, "sftp_falso.py");
            await File.WriteAllTextAsync(script, Servidor(Encoding.UTF8.GetBytes(prefijo + secreto + " fin"), codigo: codigo));
            File.SetUnixFileMode(_directorio, (UnixFileMode)0b111_101_101);
            ArchivoEjecutable.Reinstalar(script, (UnixFileMode)0b111_101_101);
            _sshd = new SshdPropio($"Subsystem sftp /usr/bin/python3 {script}");
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Path.Combine(_directorio, "bandeja")
            });
            string destino = _sshd.Sshd.Destino.Clave;
            await RegistrarAsync(destino, secreto);

            // Act
            (bool isError, string respuesta) = await _cliente.LlamarAsync("ssh_download_file", new JsonObject { ["destino"] = destino, ["ruta"] = "/etc/hostname", ["nombreLocal"] = $"{caso}{codigo}.bin" });
            string log = await _cliente.TerminarAsync();

            // Assert
            salida.WriteLine($"ssh_download_file (estado={codigo}, error={isError}): {respuesta}");
            string sinTraza = string.Join('\n', log.Split('\n').Where(static l => !l.Contains("[DEBUG-INTERNAL]", StringComparison.Ordinal)));
            using (new AssertionScope())
            {
                _ = isError.Should().BeTrue("el servidor sftp falla la apertura del archivo");
                _ = respuesta.Should().Contain("Falló la transferencia de un trozo:", "el fallo es el del estado del servidor en la apertura del archivo (CanalSftpSshNet.Traducir), no otro anterior");
                SinTrozo(respuesta, secreto, "la respuesta");
                SinTrozo(sinTraza, secreto, "el log");
                if (caso != "corte")
                    _ = respuesta.Should().Contain(Marca, "el secreto, dentro del texto que se cita, sale como la marca");
            }
        }

        // Lo mismo cuando el servidor falla al arrancar sftp: el REALPATH del directorio de trabajo, que la biblioteca pide al
        // abrir el canal (SftpClient.OpenOnSessionOf), con el mensaje. El fallo sale de la apertura del canal, no de una operación.
        [Theory]
        [InlineData("corte", "Kq7Zp2Wm9Xv4Rt6Yh3Ns")]
        [InlineData("noascii", "Hñ7qZ€3vB9xKw")]
        public async Task ArranqueDelSftpConElSecreto_NiEnteroNiEnTrozo_EnLaRespuestaYEnElLog(string caso, string secreto)
        {
            // Arrange
            string prefijo = caso == "corte" ? new string('E', 240) : "Fallo del servidor: ";
            string script = Path.Combine(_directorio, "sftp_falso.py");
            await File.WriteAllTextAsync(script, Servidor(Encoding.UTF8.GetBytes(prefijo + secreto + " fin"), isFallarRealpath: true));
            File.SetUnixFileMode(_directorio, (UnixFileMode)0b111_101_101);
            ArchivoEjecutable.Reinstalar(script, (UnixFileMode)0b111_101_101);
            _sshd = new SshdPropio($"Subsystem sftp /usr/bin/python3 {script}");
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Path.Combine(_directorio, "bandeja")
            });
            string destino = _sshd.Sshd.Destino.Clave;
            await RegistrarAsync(destino, secreto);

            // Act
            (bool isError, string respuesta) = await _cliente.LlamarAsync("ssh_download_file", new JsonObject { ["destino"] = destino, ["ruta"] = "/etc/hostname", ["nombreLocal"] = $"{caso}.bin" });
            string log = await _cliente.TerminarAsync();

            // Assert
            salida.WriteLine($"ssh_download_file (error={isError}): {respuesta}");
            string sinTraza = string.Join('\n', log.Split('\n').Where(static l => !l.Contains("[DEBUG-INTERNAL]", StringComparison.Ordinal)));
            using (new AssertionScope())
            {
                _ = isError.Should().BeTrue("el servidor sftp falla al arrancar");
                SinTrozo(respuesta, secreto, "la respuesta");
                SinTrozo(sinTraza, secreto, "el log");
                if (caso != "corte")
                    _ = respuesta.Should().Contain(Marca, "el secreto, dentro del texto que se cita, sale como la marca");
            }
        }

        // La subida va por el mismo camino (las escrituras sftp de sus trozos): el servidor falla la apertura del temporal con el
        // mensaje.
        [Theory]
        [InlineData("corte", "Kq7Zp2Wm9Xv4Rt6Yh3Ns")]
        [InlineData("noascii", "Hñ7qZ€3vB9xKw")]
        public async Task SubidaConElSecretoEnElMensaje_NiEnteroNiEnTrozo_EnLaRespuestaYEnElLog(string caso, string secreto)
        {
            // Arrange
            string prefijo = caso == "corte" ? new string('E', 240) : "Fallo del servidor: ";
            string script = Path.Combine(_directorio, "sftp_falso.py");
            await File.WriteAllTextAsync(script, Servidor(Encoding.UTF8.GetBytes(prefijo + secreto + " fin")));
            File.SetUnixFileMode(_directorio, (UnixFileMode)0b111_101_101);
            ArchivoEjecutable.Reinstalar(script, (UnixFileMode)0b111_101_101);
            string bandeja = Path.Combine(_directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directorio in (string[])[bandeja, Path.Combine(bandeja, "send"), Path.Combine(bandeja, "recv")])
                File.SetUnixFileMode(Directory.CreateDirectory(directorio).FullName, SoloDueno);
            await File.WriteAllTextAsync(Path.Combine(bandeja, "send", "sub.txt"), "contenido\n");
            _sshd = new SshdPropio($"Subsystem sftp /usr/bin/python3 {script}");
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = bandeja
            });
            string destino = _sshd.Sshd.Destino.Clave;
            await RegistrarAsync(destino, secreto);

            // Act
            (bool isError, string respuesta) = await _cliente.LlamarAsync("ssh_upload_file", new JsonObject { ["destino"] = destino, ["nombreLocal"] = "sub.txt", ["ruta"] = Path.Combine(_sshd.Sshd.HomePruebas, "subido.txt") });
            string log = await _cliente.TerminarAsync();

            // Assert
            salida.WriteLine($"ssh_upload_file (error={isError}): {respuesta}");
            string sinTraza = string.Join('\n', log.Split('\n').Where(static l => !l.Contains("[DEBUG-INTERNAL]", StringComparison.Ordinal)));
            using (new AssertionScope())
            {
                _ = isError.Should().BeTrue("el servidor sftp falla la escritura");
                SinTrozo(respuesta, secreto, "la respuesta");
                SinTrozo(sinTraza, secreto, "el log");
                if (caso != "corte")
                    _ = respuesta.Should().Contain(Marca, "el secreto, dentro del texto que se cita, sale como la marca");
            }
        }

        // Un mensaje de estado de miles de caracteres, en la bajada y en la subida: el error del trozo que falla (la transferencia
        // por trozos lo cita) lo acota a 256 caracteres con «…», como el texto del servidor en los demás errores.
        [Theory]
        [InlineData("ssh_download_file")]
        [InlineData("ssh_upload_file")]
        public async Task MensajeDeEstadoDeMilesDeCaracteres_ElErrorDelTrozoLoAcota(string herramienta)
        {
            // Arrange
            string script = Path.Combine(_directorio, "sftp_falso.py");
            await File.WriteAllTextAsync(script, Servidor(Encoding.UTF8.GetBytes(new string('E', 4000) + " fin")));
            File.SetUnixFileMode(_directorio, (UnixFileMode)0b111_101_101);
            ArchivoEjecutable.Reinstalar(script, (UnixFileMode)0b111_101_101);
            string bandeja = Path.Combine(_directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directorio in (string[])[bandeja, Path.Combine(bandeja, "send"), Path.Combine(bandeja, "recv")])
                File.SetUnixFileMode(Directory.CreateDirectory(directorio).FullName, SoloDueno);
            await File.WriteAllTextAsync(Path.Combine(bandeja, "send", "sub.txt"), "contenido\n");
            _sshd = new SshdPropio($"Subsystem sftp /usr/bin/python3 {script}");
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = bandeja
            });
            string destino = _sshd.Sshd.Destino.Clave;
            JsonObject argumentos = herramienta == "ssh_download_file"
                ? new JsonObject { ["destino"] = destino, ["ruta"] = "/etc/hostname", ["nombreLocal"] = "largo.bin" }
                : new JsonObject { ["destino"] = destino, ["nombreLocal"] = "sub.txt", ["ruta"] = Path.Combine(_sshd.Sshd.HomePruebas, "subido.txt") };

            // Act
            (bool isError, string respuesta) = await _cliente.LlamarAsync(herramienta, argumentos);
            _ = await _cliente.TerminarAsync();

            // Assert
            salida.WriteLine($"{herramienta} (error={isError}): {respuesta}");
            using (new AssertionScope())
            {
                _ = isError.Should().BeTrue("el servidor sftp falla la operación");
                _ = respuesta.Should().Contain("Falló la transferencia de un trozo: " + new string('E', 256) + "…");
                _ = respuesta.Should().NotContain(new string('E', 257), "el texto del servidor sale acotado a 256 caracteres");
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
    }
}
