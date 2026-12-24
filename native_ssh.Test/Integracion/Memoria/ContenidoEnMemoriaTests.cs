using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Memoria
{
    // El contenido de los archivos no queda en la memoria del proceso en reposo, herramienta a herramienta. Por el binario y
    // por stdio, contra un sshd propio: cada prueba hace una operación con un contenido que lleva un canario en cada línea,
    // espera a que termine, hace 20 llamadas de relleno y busca en /proc/<pid>/mem el canario en claro (UTF-8 y UTF-16), en
    // base64 (las tres alineaciones, en ventanas más cortas que una línea de base64) y, donde no salen en la respuesta, el
    // sha256 y el cksum del contenido. Mide lo que native_ssh y su SSH.NET borran, no lo que conserva el SDK de MCP:
    // - lo que viaja en los argumentos (el contenido de una escritura que no se vuelca, el texto anexado) lo guarda el SDK en
    //   claro: de eso solo se exige su base64 y sus huellas, que el SDK no ve;
    // - en los caminos de lectura (reemplazo, bajada, lectura, guardarSalida) y en la subida, el archivo lo escribe en disco
    //   el proceso de pruebas: el canario no va en ningún argumento ni en ninguna respuesta (se comprueba), y se exige entero;
    // - el sha256 de una transferencia sale en su respuesta, por diseño: no se busca.
    // Control positivo en cada proceso y en cada pasada del escáner: la salida de un ssh_exec que hace cat de un archivo de
    // control (y su base64) sigue en el registro de peticiones, y el escáner tiene que encontrarla en claro y en base64; sin
    // él, un proceso que no se pudiera leer daría 0 en todo.
    // Las pruebas que suben (subida y escritura volcada) dejan sus temporales en el /var/tmp/native_ssh-<usuario>/subidas de
    // las sesiones, que en el sshd confinado de las pruebas es un tmpfs suyo (pruebas/sshd-local.sh): ni dejan nada en el del
    // usuario que pasa las pruebas ni su barrido de 24 h se lleva lo que él tenga allí. Se mira desde la sesión.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class ContenidoEnMemoriaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const int Rellenos = 20;
        private const int BytesLinea = 64;
        private const int LongitudCanario = 30;
        private const int CifrasLinea = 7;
        private const int BytesVentanaBase64 = 12;

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_memoria_{Guid.NewGuid():N}")).FullName;
        private readonly List<(string Clase, byte[] Bytes)> _agujas = [];
        private readonly HashSet<string> _exigidas = [];
        private readonly List<string> _textosExigidos = [];
        private readonly Dictionary<string, int> _enReposo = [];
        private SshdPropio? _sshd;
        private ClienteMcpBinario? _cliente;
        private string _destino = string.Empty;
        private string _fila = string.Empty;
        private string[] _subidasDelUsuario = [];
        private bool _isSubida;

        private string Bandeja => Path.Combine(_directorio, "bandeja");

        public Task InitializeAsync() => Task.CompletedTask;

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
                _sshd?.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        // Un canario nuevo: letras que no forman ninguna palabra y hexadecimal.
        private static string NuevoCanario(string prefijo) => (prefijo + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(LongitudCanario)))[..LongitudCanario];

        // 'bytes' de contenido en líneas de 64 bytes: el canario, el número de línea en 7 cifras y hexadecimal al azar. Con 64
        // bytes por línea, el canario cae en las tres alineaciones del base64 del contenido. Las 'sinCanario' primeras líneas
        // llevan solo el número y hexadecimal (lo que una respuesta puede enseñar: una vista previa, un rango leído).
        private static string Lineas(string canario, int bytes, int sinCanario = 0)
        {
            StringBuilder texto = new(bytes);
            for (int i = 0; texto.Length < bytes; i++)
            {
                string cabeza = (i < sinCanario ? new string('L', LongitudCanario) : canario) + i.ToString("D7", CultureInfo.InvariantCulture);
                _ = texto.Append(cabeza).Append(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(BytesLinea))[..(BytesLinea - 1 - cabeza.Length)]).Append('\n');
            }

            return texto.ToString();
        }

        // Las agujas de un canario: en claro y, de cada alineación, dos ventanas seguidas de 12 bytes en base64 (16 caracteres
        // cada una: un salto de línea del base64, cada 76, corta como mucho una de las dos). Cada una en UTF-8 y en UTF-16.
        private void AnadirCanario(string nombre, string canario, bool isClaroExigido = true)
        {
            Anadir($"{nombre}_claro", canario, isClaroExigido);
            byte[] bytes = Encoding.ASCII.GetBytes(canario);
            for (int alineacion = 0; alineacion < 3; alineacion++)
                for (int desde = alineacion; desde + BytesVentanaBase64 <= bytes.Length; desde += BytesVentanaBase64)
                    Anadir($"{nombre}_base64", Convert.ToBase64String(bytes, desde, BytesVentanaBase64), isExigida: true);
        }

        // El sha256 (hexadecimal en minúsculas) y el cksum (el número) de un contenido, como los componen los scripts; y el
        // sha256 en binario (los 32 bytes del resumen), como lo guarda native_ssh mientras compara.
        private void AnadirHuellas(string nombre, byte[] contenido)
        {
            _agujas.Add(($"{nombre}_sha256_bin", SHA256.HashData(contenido)));
            _ = _exigidas.Add($"{nombre}_sha256_bin");
            Anadir($"{nombre}_sha256", Convert.ToHexStringLower(SHA256.HashData(contenido)), isExigida: true);
            Anadir($"{nombre}_cksum", $"{CksumPosix.Calcular(contenido).ToString(CultureInfo.InvariantCulture)} {contenido.Length.ToString(CultureInfo.InvariantCulture)}", isExigida: true);
        }

        private void Anadir(string clase, string texto, bool isExigida)
        {
            _agujas.Add(($"{clase}_utf8", Encoding.UTF8.GetBytes(texto)));
            _agujas.Add(($"{clase}_utf16", Encoding.Unicode.GetBytes(texto)));
            if (!isExigida)
                return;

            _ = _exigidas.Add($"{clase}_utf8");
            _ = _exigidas.Add($"{clase}_utf16");
            _textosExigidos.Add(texto);
        }

        // Arranca el sshd y el binario, y planta el control: un ssh_exec cuya salida (el archivo de control, en claro y en
        // base64 con los saltos de 'base64') se queda en el registro de peticiones. Con isSubida, anota lo que hay en el
        // directorio de subidas del usuario que pasa las pruebas, para decir al final si cambió.
        private async Task IniciarAsync(string fila, string configuracionSshd = "", bool isSubida = false)
        {
            _fila = fila;
            _isSubida = isSubida;
            if (isSubida)
                _subidasDelUsuario = ListarSubidasDelUsuario();

            _sshd = new SshdPropio(configuracionSshd);
            _destino = _sshd.Sshd.Destino.Clave;
            foreach (string directorio in (string[])[Bandeja, Path.Combine(Bandeja, "send")])
                File.SetUnixFileMode(Directory.CreateDirectory(directorio).FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = Bandeja,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            });

            string control = NuevoCanario("QZK");
            string archivoControl = Path.Combine(_directorio, "control.txt");
            await File.WriteAllTextAsync(archivoControl, Lineas(control, 4 * BytesLinea));
            Anadir("control_claro", control, isExigida: false);
            byte[] bytesControl = Encoding.ASCII.GetBytes(control);
            for (int alineacion = 0; alineacion < 3; alineacion++)
                for (int desde = alineacion; desde + BytesVentanaBase64 <= bytesControl.Length; desde += BytesVentanaBase64)
                    Anadir("control_base64", Convert.ToBase64String(bytesControl, desde, BytesVentanaBase64), isExigida: false);

            (bool isError, string texto) = await _cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _destino, ["comando"] = $"cat {archivoControl}; base64 {archivoControl}", ["esperarSegundos"] = 30 });
            _ = isError.Should().BeFalse(texto);
            _ = texto.Should().Contain(control, "el control tiene que haber pasado por el proceso");
        }

        private static string[] ListarSubidasDelUsuario() =>
            Directory.Exists(GuardianSubidas.Directorio) ? [.. Directory.GetFileSystemEntries(GuardianSubidas.Directorio).Select(ruta => Path.GetFileName(ruta)).Order(StringComparer.Ordinal)] : [];

        private async Task<string> LlamarAsync(string herramienta, JsonObject argumentos, bool isErrorEsperado = false)
        {
            (bool isError, string texto) = await _cliente!.LlamarAsync(herramienta, argumentos);
            _ = isError.Should().Be(isErrorEsperado, $"{herramienta}: {texto}");
            return texto;
        }

        // Una transferencia tiene que haber terminado antes de mirar: lo que está en vuelo no es reposo.
        private async Task<string> TransferirAsync(string herramienta, JsonObject argumentos)
        {
            argumentos["destino"] = _destino;
            argumentos["esperarSegundos"] = 120;
            string texto = await LlamarAsync(herramienta, argumentos);
            _ = texto.Should().Contain("\"estado\":\"Completado\"", "la transferencia tiene que haber terminado antes de mirar la memoria");
            return texto;
        }

        // Una pasada del escáner con todas las agujas: una línea por clase con sus copias y, del canario en claro, cuántas
        // líneas distintas del contenido y entre cuáles. El control tiene que estar, en claro y en base64.
        private void Medir(string instante)
        {
            List<AparicionMemoria> apariciones = EscanerMemoria.Buscar(_cliente!.Pid, _agujas);
            Dictionary<string, int> copias = [];
            foreach ((string clase, byte[] _) in _agujas)
                copias[clase] = 0;
            Dictionary<string, SortedSet<int>> lineas = [];
            foreach (AparicionMemoria aparicion in apariciones)
            {
                copias[aparicion.Forma]++;
                int trasCanario = aparicion.Inicio + LongitudCanario;
                if (aparicion.Forma.EndsWith("_claro_utf8", StringComparison.Ordinal) && trasCanario + CifrasLinea <= aparicion.Contexto.Length
                    && int.TryParse(aparicion.Contexto.AsSpan(trasCanario, CifrasLinea), NumberStyles.None, CultureInfo.InvariantCulture, out int linea))
                {
                    if (!lineas.TryGetValue(aparicion.Forma, out SortedSet<int>? vistas))
                        lineas[aparicion.Forma] = vistas = [];
                    _ = vistas.Add(linea);
                }
            }

            foreach ((string clase, int cuantas) in copias.OrderBy(par => par.Key, StringComparer.Ordinal))
            {
                string detalle = lineas.TryGetValue(clase, out SortedSet<int>? vistas) ? $" lineas={vistas.Count} primera={vistas.Min} ultima={vistas.Max}" : string.Empty;
                salida.WriteLine($"MEMORIA fila={_fila} instante={instante} forma={clase} exigida={(_exigidas.Contains(clase) ? "si" : "no")} copias={cuantas}{detalle}");
            }

            foreach (AparicionMemoria aparicion in apariciones.Where(a => _exigidas.Contains(a.Forma)).Take(12))
                salida.WriteLine($"DONDE fila={_fila} instante={instante} forma={aparicion.Forma} 0x{aparicion.Direccion:x} ({aparicion.Region}): {Convert.ToHexString(aparicion.Contexto)}");

            _ = (copias["control_claro_utf8"] + copias["control_claro_utf16"]).Should().BePositive($"el escáner tiene que encontrar el control en claro ({instante})");
            _ = (copias["control_base64_utf8"] + copias["control_base64_utf16"]).Should().BePositive($"el escáner tiene que encontrar el control en base64 ({instante})");
            if (instante != "reposo")
                return;

            foreach ((string clase, int cuantas) in copias)
                _enReposo[clase] = cuantas;
        }

        // Tras la operación: mira, hace las llamadas de relleno, vuelve a mirar y exige. Nada de lo que se exige puede haber
        // salido en una respuesta (el SDK la conserva): se comprueba en todo lo que el binario escribió.
        private async Task MedirYExigirAsync()
        {
            Medir("tras");
            for (int i = 0; i < Rellenos; i++)
                _ = await LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            Medir("reposo");

            string respuestas = _cliente!.Salida;
            foreach (string texto in _textosExigidos)
                _ = respuestas.Contains(texto, StringComparison.Ordinal).Should().BeFalse($"lo que se exige no puede haber salido en una respuesta: {texto}");
            if (_isSubida)
            {
                // Desde la sesión: el directorio de subidas existe (la subida pasó por él) y una subida terminada no deja
                // temporales.
                string subidas = await LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _destino, ["comando"] = "d=/var/tmp/native_ssh-$(id -un)/subidas; test -d \"$d\" && echo \"SUBIDAS:$(ls -A -- \"$d\" | tr '\\n' ' ')\"", ["esperarSegundos"] = 30 });
                _ = subidas.Should().Contain("SUBIDAS:\n", "una subida terminada no deja temporales, y su directorio existe");
                // El directorio de subidas del usuario lo puede tocar él mismo (su native_ssh) mientras tanto: lo que cambie
                // se anota, no se exige (que esta prueba no fue allí lo dice el /var/tmp de las sesiones, ConfinamientoSshdTests).
                salida.WriteLine($"SUBIDAS fila={_fila} antes=[{string.Join(' ', _subidasDelUsuario)}] despues=[{string.Join(' ', ListarSubidasDelUsuario())}]");
            }

            string[] presentes = [.. _enReposo.Where(par => _exigidas.Contains(par.Key) && par.Value > 0).OrderBy(par => par.Key, StringComparer.Ordinal).Select(par => $"{par.Key}={par.Value}")];
            _ = presentes.Should().BeEmpty($"tras {Rellenos} llamadas más, el contenido no debe quedar en la memoria de native_ssh ({_fila})");
        }

        // Al menos una ventana de base64 del canario está en el base64 de referencia del contenido, con sus saltos: las agujas
        // son las que dejaría una copia del base64.
        private void ExigirAgujasDeBase64(string nombre, byte[] contenido)
        {
            string referencia = Convert.ToBase64String(contenido, Base64FormattingOptions.InsertLineBreaks);
            _ = _agujas.Where(a => a.Clase == $"{nombre}_base64_utf8").Count(a => referencia.Contains(Encoding.UTF8.GetString(a.Bytes), StringComparison.Ordinal))
                .Should().BePositive("las ventanas de base64 del canario tienen que estar en el base64 del contenido");
        }

        // ssh_write_file con un contenido que no se vuelca: el claro va en los argumentos (lo conserva el SDK); su base64, que
        // viaja en el script, y sus huellas, no.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EscrituraPequena_SuBase64YSusHuellasNoQuedan(bool isAnexado)
        {
            // Arrange
            await IniciarAsync(isAnexado ? "anexado" : "escritura");
            string canario = NuevoCanario("QZW");
            string contenido = Lineas(canario, 8 * 1024);
            string archivo = Path.Combine(_directorio, "escrito.txt");
            string previo = string.Empty;
            if (isAnexado)
            {
                string canarioPrevio = NuevoCanario("QZP");
                previo = Lineas(canarioPrevio, 8 * 1024);
                await File.WriteAllTextAsync(archivo, previo);
                AnadirCanario("previo", canarioPrevio);
                AnadirHuellas("final", Encoding.ASCII.GetBytes(previo + contenido));
            }

            AnadirCanario("contenido", canario, isClaroExigido: false);
            AnadirHuellas("contenido", Encoding.ASCII.GetBytes(contenido));
            ExigirAgujasDeBase64("contenido", Encoding.ASCII.GetBytes(contenido));

            // Act
            _ = await LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = _destino, ["ruta"] = archivo, ["contenido"] = contenido, ["append"] = isAnexado });

            // Assert
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be(previo + contenido);
            await MedirYExigirAsync();
        }

        // ssh_write_file con un contenido volcado (más de 320 KiB): el transporte lo aparta a la bandeja antes del SDK, así que
        // tampoco el claro debe quedar. Por un canal exec (un solo trozo) y, con MaxSessions 1, por el shell.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EscrituraVolcada_ElContenidoNoQueda(bool isPorElShell)
        {
            // Arrange
            await IniciarAsync(isPorElShell ? "volcado_shell" : "volcado_exec", isPorElShell ? "MaxSessions 1" : string.Empty, isSubida: true);
            string canario = NuevoCanario("QZV");
            string contenido = Lineas(canario, 400 * 1024);
            string archivo = Path.Combine(_directorio, "volcado.txt");
            AnadirCanario("contenido", canario);
            AnadirHuellas("contenido", Encoding.ASCII.GetBytes(contenido));
            ExigirAgujasDeBase64("contenido", Encoding.ASCII.GetBytes(contenido));

            // Act
            _ = await LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = _destino, ["ruta"] = archivo, ["contenido"] = contenido });

            // Assert
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be(contenido);
            await MedirYExigirAsync();
        }

        // ssh_replace_file_content: el archivo lo escribe la prueba y el canario no está en lo que se busca ni en lo que se
        // pone, así que todo lo que quede del archivo lo dejó la lectura o la escritura. También sus huellas, antes y después.
        // Sin coincidencia, la lectura termina igual y la llamada falla sin escribir.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Reemplazo_ElArchivoLeidoNoQueda(bool isConCoincidencia)
        {
            // Arrange
            await IniciarAsync(isConCoincidencia ? "reemplazo" : "reemplazo_sin_coincidencia");
            string canario = NuevoCanario("QZR");
            string objetivo = "OBJETIVO" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            string cambiado = "CAMBIADO" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            string mitad = Lineas(canario, 20 * 1024);
            string original = mitad + objetivo + "\n" + mitad;
            string modificado = mitad + cambiado + "\n" + mitad;
            string archivo = Path.Combine(_directorio, "editado.txt");
            await File.WriteAllTextAsync(archivo, original);
            AnadirCanario("archivo", canario);
            AnadirHuellas("original", Encoding.ASCII.GetBytes(original));
            if (isConCoincidencia)
                AnadirHuellas("modificado", Encoding.ASCII.GetBytes(modificado));
            ExigirAgujasDeBase64("archivo", Encoding.ASCII.GetBytes(original));

            // Act
            _ = await LlamarAsync("ssh_replace_file_content", new JsonObject { ["destino"] = _destino, ["ruta"] = archivo, ["targetContent"] = isConCoincidencia ? objetivo : "NOESTA" + objetivo, ["replacementContent"] = cambiado }, isErrorEsperado: !isConCoincidencia);

            // Assert
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be(isConCoincidencia ? modificado : original);
            await MedirYExigirAsync();
        }

        // ssh_upload_file: el archivo de la bandeja lo escribe la prueba. Por sftp y, sin sftp en el servidor, por canales exec.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Subida_ElArchivoNoQueda(bool isSftp)
        {
            // Arrange
            await IniciarAsync(isSftp ? "subida_sftp" : "subida_exec", isSftp ? $"Subsystem sftp {SshdLocalSftp.RutaSftpServer()}" : string.Empty, isSubida: true);
            string canario = NuevoCanario("QZU");
            string contenido = Lineas(canario, 1024 * 1024);
            await File.WriteAllTextAsync(Path.Combine(Bandeja, "send", "subida.txt"), contenido);
            string archivo = Path.Combine(_directorio, "subido.txt");
            AnadirCanario("archivo", canario);

            // Act
            string texto = await TransferirAsync("ssh_upload_file", new JsonObject { ["nombreLocal"] = "subida.txt", ["ruta"] = archivo });

            // Assert
            _ = texto.Should().Contain(isSftp ? "Vía sftp" : "Vía exec");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be(contenido);
            await MedirYExigirAsync();
        }

        // ssh_download_file: el archivo del servidor lo escribe la prueba. Por sftp y por canales exec.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Bajada_ElArchivoNoQueda(bool isSftp)
        {
            // Arrange
            await IniciarAsync(isSftp ? "bajada_sftp" : "bajada_exec", isSftp ? $"Subsystem sftp {SshdLocalSftp.RutaSftpServer()}" : string.Empty);
            string canario = NuevoCanario("QZD");
            string contenido = Lineas(canario, 1024 * 1024);
            string archivo = Path.Combine(_directorio, "remoto.txt");
            await File.WriteAllTextAsync(archivo, contenido);
            AnadirCanario("archivo", canario);

            // Act
            string texto = await TransferirAsync("ssh_download_file", new JsonObject { ["ruta"] = archivo, ["nombreLocal"] = "bajado.txt" });

            // Assert
            _ = texto.Should().Contain(isSftp ? "Vía sftp" : "Vía exec");
            _ = (await File.ReadAllTextAsync(Path.Combine(Bandeja, "recv", "bajado.txt"))).Should().Be(contenido);
            await MedirYExigirAsync();
        }

        // ssh_exec con guardarSalida: la salida va a un archivo del servidor y la respuesta solo trae la vista previa (las 5
        // primeras líneas, aquí sin canario): el resto no tiene por qué pasar por el proceso. Al final se cierra la sesión,
        // que borra del servidor lo guardado.
        [Fact]
        public async Task ExecConGuardarSalida_LoGuardadoNoQueda()
        {
            // Arrange
            await IniciarAsync("guardar_salida");
            string canario = NuevoCanario("QZG");
            string archivo = Path.Combine(_directorio, "salida.txt");
            await File.WriteAllTextAsync(archivo, Lineas(canario, 256 * 1024, sinCanario: 8));
            AnadirCanario("salida", canario);

            // Act
            string texto = await LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _destino, ["comando"] = $"cat {archivo}", ["esperarSegundos"] = 60, ["guardarSalida"] = true });

            // Assert
            _ = texto.Should().Contain("\"estado\":\"Completado\"").And.Contain("vista previa");
            await MedirYExigirAsync();
            _ = await LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = _destino });
        }

        // ssh_read_file con un rango y ssh_search con un patrón que solo está en una línea: lo que no se pidió no sale en la
        // respuesta y no debe quedar (las 8 primeras líneas, las que se piden, van sin canario).
        [Fact]
        public async Task LecturaYBusqueda_LoNoPedidoNoQueda()
        {
            // Arrange
            await IniciarAsync("lectura");
            string canario = NuevoCanario("QZL");
            string archivo = Path.Combine(_directorio, "leido.txt");
            await File.WriteAllTextAsync(archivo, Lineas(canario, 256 * 1024, sinCanario: 8));
            AnadirCanario("archivo", canario);

            // Act
            string lectura = await LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = _destino, ["ruta"] = archivo, ["lineaInicio"] = 1, ["lineaFin"] = 3 });
            string busqueda = await LlamarAsync("ssh_search", new JsonObject { ["destino"] = _destino, ["patron"] = new string('L', LongitudCanario) + "0000002", ["ruta"] = archivo });

            // Assert
            _ = lectura.Should().Contain(new string('L', LongitudCanario) + "0000002");
            _ = busqueda.Should().Contain(new string('L', LongitudCanario) + "0000002");
            await MedirYExigirAsync();
        }

        // ssh_read_file de un rango cuya salida pasa del máximo por petición: el canal se corta, la respuesta no lleva nada de
        // lo leído y lo que llegó hasta el corte (hasta 1 MiB del archivo) no debe quedar.
        [Fact]
        public async Task LecturaPorEncimaDelTope_LoLeidoNoQueda()
        {
            // Arrange
            await IniciarAsync("lectura_tope");
            string canario = NuevoCanario("QZT");
            string archivo = Path.Combine(_directorio, "grande.txt");
            await File.WriteAllTextAsync(archivo, Lineas(canario, 4 * 1024 * 1024));
            AnadirCanario("archivo", canario);

            // Act
            string lectura = await LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = _destino, ["ruta"] = archivo, ["lineaInicio"] = 1, ["lineaFin"] = 60000 }, isErrorEsperado: true);

            // Assert
            _ = lectura.Should().Contain("superó el máximo").And.NotContain(canario);
            await MedirYExigirAsync();
        }

        // ssh_logs con guardarLocal (de pm2, por sus archivos): el log va a un archivo local y la respuesta solo trae la vista
        // previa (sus últimas líneas, que aquí no llevan el canario). Ni tras la llamada, ni tras ssh_disconnect (que borra el
        // archivo), ni tras las llamadas de relleno queda el log en la memoria.
        [Fact]
        public async Task LogsConGuardarLocal_ElLogNoQueda()
        {
            // Arrange: un log de pm2 de 600 líneas; el canario, en las 200 primeras y en las 50 de antes de las 10 últimas (lo
            // último que pasa por un búfer de escritura del archivo).
            string pm2 = Directory.CreateDirectory(Path.Combine(_directorio, "pm2", "logs")).FullName;
            await IniciarAsync("logs", $"SetEnv PM2_HOME={Path.GetDirectoryName(pm2)}");
            string canario = NuevoCanario("QZG");
            StringBuilder log = new();
            for (int i = 0; i < 600; i++)
                _ = log.Append(i is < 200 or (>= 540 and < 590) ? canario : new string('L', LongitudCanario)).Append(i.ToString("D7", CultureInfo.InvariantCulture)).Append(" linea del log de la prueba\n");
            await File.WriteAllTextAsync(Path.Combine(pm2, "api-out.log"), log.ToString());
            AnadirCanario("log", canario);

            // Act
            string texto = await LlamarAsync("ssh_logs", new JsonObject { ["destino"] = _destino, ["fuente"] = "pm2", ["nombre"] = "api", ["guardarLocal"] = true });
            _ = texto.Should().Contain("archivo local:", "el log se guardó en local");
            Medir("tras_llamada");
            _ = await LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = _destino });

            // Assert
            await MedirYExigirAsync();
        }

        // ssh_input con secreto=true: el texto que lee un 'read -rs' (el transporte lo aparta antes del SDK).
        [Fact]
        public async Task EntradaSecreta_ElTextoNoQueda()
        {
            // Arrange
            await IniciarAsync("entrada_secreta");
            string secreto = NuevoCanario("QZS");
            Anadir("secreto_claro", secreto, isExigida: true);
            string exec = await LlamarAsync("ssh_exec", new JsonObject { ["destino"] = _destino, ["comando"] = "echo listo; read -rs x; printf 'bytes=%s\\n' \"$(printf %s \"$x\" | wc -c)\"; unset x", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync((herramienta, argumentos) => LlamarAsync(herramienta, argumentos), id, "listo");

            // Act
            string entrada = await LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Mientras la sesión sigue abierta queda la copia fijada con que lo tapa (en UTF-8); ssh_disconnect la pone a cero.
            List<string> conLaSesion = EscanerMemoria.Buscar(_cliente!.Pid, secreto);
            _ = await LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = _destino });

            // Assert
            _ = entrada.Should().Contain($"bytes={secreto.Length}", "el comando recibió el secreto entero");
            _ = conLaSesion.Should().ContainSingle("solo la copia fijada de la sesión").Which.Should().StartWith("utf8 en ");
            await MedirYExigirAsync();
        }
    }
}
