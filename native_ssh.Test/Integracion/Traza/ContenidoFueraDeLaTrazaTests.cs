#if DEBUG
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Traza
{
    // El contenido de los archivos no entra en la traza interna (Debug): ni lo que se escribe (ssh_write_file, también con un
    // contenido volcado que sube por el shell con MaxSessions 1, y ssh_replace_file_content: el comando lleva el contenido en
    // base64) ni lo que se lee (ssh_read_file, ssh_search: la salida de los canales exec). Por el binario, con la traza en un
    // archivo, buscando un contenido conocido en claro, en base64 (las tres alineaciones) y en hexadecimal.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class ContenidoFueraDeLaTrazaTests : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_trazacont_{Guid.NewGuid():N}")).FullName;
        private readonly string _marca = $"Cont{Guid.NewGuid():N}"[..24];
        private SshdPropio? _sshd;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd?.Dispose();
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        private async Task<(ClienteMcpBinario Cliente, string Prefijo, string Destino)> IniciarAsync(string configuracionSshd)
        {
            _sshd = new SshdPropio(configuracionSshd);
            string bandeja = Directory.CreateDirectory(Path.Combine(_directorio, "bandeja")).FullName;
            File.SetUnixFileMode(bandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string prefijo = Path.Combine(_directorio, "traza");
            ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                ["NATIVE_SSH_BANDEJA"] = bandeja,
                ["NATIVE_SSH_TRAZA_INTERNA"] = prefijo
            });
            return (cliente, prefijo, _sshd.Sshd.Destino.Clave);
        }

        // Ventanas del contenido (principio y medio) en las formas en que podría llegar a la traza.
        private static IEnumerable<(string Forma, string Valor)> Formas(string contenido)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(contenido);
            foreach (int desde in new[] { 0, bytes.Length / 2 })
            {
                byte[] ventana = bytes[desde..Math.Min(bytes.Length, desde + 30)];
                yield return ($"claro@{desde}", Encoding.UTF8.GetString(ventana));
                yield return ($"hex@{desde}", Convert.ToHexString(ventana));
                yield return ($"hexmin@{desde}", Convert.ToHexStringLower(ventana));
                for (int k = 0; k < 3; k++)
                {
                    byte[] alineado = ventana[k..];
                    alineado = alineado[..(alineado.Length / 3 * 3)];
                    yield return ($"b64+{k}@{desde}", Convert.ToBase64String(alineado)[..^4]);
                }
            }
        }

        private static string Trazas(string prefijo)
        {
            string[] archivos = Directory.GetFiles(Path.GetDirectoryName(prefijo)!, Path.GetFileName(prefijo) + ".*");
            _ = archivos.Should().NotBeEmpty("la prueba necesita la traza interna (Debug con NativeSshTrazaInterna=true)");
            return string.Concat(archivos.Select(File.ReadAllText));
        }

        private static void ExigirFuera(string trazas, string contenido, string que)
        {
            List<string> encontradas = [.. Formas(contenido).Where(f => trazas.Contains(f.Valor, StringComparison.Ordinal)).Select(f => f.Forma)];
            _ = encontradas.Should().BeEmpty($"el contenido de {que} no debe llegar a la traza interna");
        }

        [Fact]
        public async Task EscriturasYLecturas_ElContenidoNoLlegaALaTraza()
        {
            // Arrange
            (ClienteMcpBinario cliente, string prefijo, string destino) = await IniciarAsync(string.Empty);
            string escrito = $"{_marca}Escrito{new string('e', 200)}Fin\n";
            string reemplazo = $"{_marca}Reemplazo";
            string leido = $"{_marca}Leido{new string('l', 200)}Fin\n";
            string archivo = Path.Combine(_directorio, "escrito.txt");
            string archivoLeido = Path.Combine(_directorio, "leido.txt");
            await File.WriteAllTextAsync(archivoLeido, leido);

            // Act
            await using (cliente)
            {
                (bool isErrorEscritura, string escritura) = await cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivo, ["contenido"] = escrito });
                (bool isErrorReemplazo, string textoReemplazo) = await cliente.LlamarAsync("ssh_replace_file_content", new JsonObject { ["destino"] = destino, ["ruta"] = archivo, ["targetContent"] = "Escrito", ["replacementContent"] = reemplazo });
                (bool isErrorLectura, string lectura) = await cliente.LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivoLeido });
                (bool isErrorBusqueda, string busqueda) = await cliente.LlamarAsync("ssh_search", new JsonObject { ["destino"] = destino, ["patron"] = "Leido", ["ruta"] = archivoLeido });
                _ = isErrorEscritura.Should().BeFalse(escritura);
                _ = isErrorReemplazo.Should().BeFalse(textoReemplazo);
                _ = isErrorLectura.Should().BeFalse(lectura);
                _ = isErrorBusqueda.Should().BeFalse(busqueda);
                _ = lectura.Should().Contain(_marca);
                _ = busqueda.Should().Contain(_marca);
            }

            // Assert
            string trazas = Trazas(prefijo);
            _ = trazas.Should().Contain("ssh_write_file").And.Contain("ssh_replace_file_content");
            ExigirFuera(trazas, escrito, "ssh_write_file");
            ExigirFuera(trazas, reemplazo, "ssh_replace_file_content");
            ExigirFuera(trazas, leido, "ssh_read_file y ssh_search");
        }

        // Con MaxSessions 1, un contenido volcado (más del umbral) sube por el shell en órdenes de 512 KiB con el base64 dentro.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_ElContenidoNoLlegaALaTraza()
        {
            // Arrange
            (ClienteMcpBinario cliente, string prefijo, string destino) = await IniciarAsync("MaxSessions 1");
            StringBuilder grande = new(_marca);
            for (int i = 0; grande.Length < 400 * 1024; i++)
                _ = grande.Append(i.ToString("D8", System.Globalization.CultureInfo.InvariantCulture)).Append("volcado ");
            string escrito = grande.Append('\n').ToString();
            string archivo = Path.Combine(_directorio, "volcado.txt");

            // Act
            await using (cliente)
            {
                // El shell abierto ocupa la única sesión: la escritura no tiene otro canal y sube por él.
                (bool isErrorExec, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "true" });
                _ = isErrorExec.Should().BeFalse(exec);
                (bool isError, string texto) = await cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivo, ["contenido"] = escrito });
                _ = isError.Should().BeFalse(texto);
            }

            // Assert
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be(escrito);
            string trazas = Trazas(prefijo);
            _ = trazas.Should().Contain("sigue por el shell");
            ExigirFuera(trazas, escrito, "la escritura volcada por el shell");
        }

        // Un perfil que manda la salida estándar a la de errores ('exec 1>&2' al principio de ~/.bashrc, que bash lee también
        // en los comandos que lanza sshd): las lecturas fallan (su salida no llega), pero lo leído viaja por stderr, y la traza
        // no debe llevarlo. Aquí el perfil va en BASH_ENV (SetEnv del sshd), que bash lee igual en el shell del canal exec.
        [Theory]
        [InlineData("exec 1>&2")]
        [InlineData("exec 1> >(cat >&2)")]
        public async Task LecturasConUnPerfilQueMandaLaSalidaAErrores_ElContenidoNoLlegaALaTraza(string perfil)
        {
            // Arrange
            string rutaPerfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(rutaPerfil, perfil + "\n");
            (ClienteMcpBinario cliente, string prefijo, string destino) = await IniciarAsync($"SetEnv BASH_ENV={rutaPerfil}");
            string leido = $"{_marca}Leido{new string('l', 200)}Fin\n";
            string archivoLeido = Path.Combine(_directorio, "leido.txt");
            await File.WriteAllTextAsync(archivoLeido, leido);

            // Act
            await using (cliente)
            {
                (bool isErrorLectura, string lectura) = await cliente.LlamarAsync("ssh_read_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivoLeido });
                (bool isErrorBusqueda, string busqueda) = await cliente.LlamarAsync("ssh_search", new JsonObject { ["destino"] = destino, ["patron"] = "Leido", ["ruta"] = archivoLeido });
                _ = isErrorLectura.Should().BeTrue("con la salida estándar en la de errores, la lectura no llega: " + lectura);
                _ = isErrorBusqueda.Should().BeTrue("con la salida estándar en la de errores, la búsqueda no llega: " + busqueda);
                _ = lectura.Should().NotContain(_marca);
                _ = busqueda.Should().NotContain(_marca);
            }

            // Assert
            string trazas = Trazas(prefijo);
            _ = trazas.Should().Contain("bytesErrores=", "la traza registra el canal de la lectura");
            ExigirFuera(trazas, leido, "ssh_read_file y ssh_search con la salida estándar en la de errores");
        }

        // ssh_logs: las líneas del log no entran en la traza, ni en el modo normal ni con guardarLocal (el flujo al archivo
        // local), ni con un perfil que manda la salida estándar a la de errores. Los logs son los archivos de pm2 de un
        // PM2_HOME propio (SetEnv del sshd).
        [Theory]
        [InlineData("")]
        [InlineData("exec 1>&2")]
        public async Task Logs_ElContenidoNoLlegaALaTraza(string perfil)
        {
            // Arrange
            string pm2 = Directory.CreateDirectory(Path.Combine(_directorio, "pm2", "logs")).FullName;
            string log = $"{_marca}Log{new string('g', 200)}Fin\n";
            await File.WriteAllTextAsync(Path.Combine(pm2, "app-out.log"), log);
            string rutaPerfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(rutaPerfil, perfil + "\n");
            (ClienteMcpBinario cliente, string prefijo, string destino) = await IniciarAsync($"SetEnv PM2_HOME={Path.GetDirectoryName(pm2)} BASH_ENV={rutaPerfil}");

            // Act
            await using (cliente)
            {
                (bool isError, string texto) = await cliente.LlamarAsync("ssh_logs", new JsonObject { ["destino"] = destino, ["fuente"] = "pm2", ["nombre"] = "app" });
                (bool isErrorLocal, string local) = await cliente.LlamarAsync("ssh_logs", new JsonObject { ["destino"] = destino, ["fuente"] = "pm2", ["nombre"] = "app", ["guardarLocal"] = true });
                if (perfil.Length == 0)
                {
                    _ = isError.Should().BeFalse(texto);
                    _ = texto.Should().Contain(_marca);
                    _ = isErrorLocal.Should().BeFalse(local);
                }
                else
                {
                    _ = isError.Should().BeTrue("con la salida estándar en la de errores, la lectura no llega: " + texto);
                    _ = isErrorLocal.Should().BeTrue("con la salida estándar en la de errores, la lectura no llega: " + local);
                }
            }

            // Assert
            string trazas = Trazas(prefijo);
            _ = trazas.Should().Contain("LeerLogsAsync").And.Contain("fuente=pm2");
            ExigirFuera(trazas, log, "ssh_logs");
        }

        // Los canales de los trozos de una transferencia (SesionShell.EjecutarExecConFlujoAsync) llevan el contenido del
        // archivo: su stderr no entra en la traza, solo su tamaño. Con el perfil de arriba ('exec 1>&2' para todo) falla antes
        // el canal que prepara la bajada y no se llega a los trozos; aquí el perfil manda la salida estándar a la de errores
        // solo en el canal que lee un trozo (su script, en base64 en la orden, llama a 'leer_tramo … || exit 3'), así que lo
        // bajado viaja por stderr. ssh_download_file sin sftp en el servidor va por esos canales exec.
        [Fact]
        public async Task BajadaConUnPerfilQueMandaLaSalidaDeLosTrozosAErrores_ElContenidoNoLlegaALaTraza()
        {
            // Arrange
            string rutaPerfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(rutaPerfil, """
                b=${BASH_EXECUTION_STRING##*"' ns "}; b=${b%% *}
                case $(printf %s "$b" | base64 -d 2>/dev/null) in *"leer_tramo "*"|| exit 3"*) exec 1>&2 ;; esac

                """);
            (ClienteMcpBinario cliente, string prefijo, string destino) = await IniciarAsync($"SetEnv BASH_ENV={rutaPerfil}");
            string bajado = $"{_marca}Bajado{new string('b', 200)}Fin\n";
            string archivoBajado = Path.Combine(_directorio, "bajado.txt");
            await File.WriteAllTextAsync(archivoBajado, bajado);

            // Act
            await using (cliente)
            {
                (bool _, string bajada) = await cliente.LlamarAsync("ssh_download_file", new JsonObject { ["destino"] = destino, ["ruta"] = archivoBajado, ["nombreLocal"] = "bajado.txt" });
                _ = bajada.Should().NotContain(_marca);
            }

            // Assert
            string trazas = Trazas(prefijo);
            _ = trazas.Should().Contain("conSalida=True", "la bajada llega a los canales de los trozos");
            _ = trazas.Split("bytesErrores=")[1..].Select(t => int.Parse(t[..t.IndexOf(' ', StringComparison.Ordinal)], System.Globalization.CultureInfo.InvariantCulture))
                .Should().Contain(n => n >= bajado.Length, "el contenido del trozo viajó por stderr");
            ExigirFuera(trazas, bajado, "ssh_download_file con la salida de los trozos en la de errores");
        }

        // El sondeo de ssh_info con un perfil que manda toda la salida estándar a la de errores ('exec 1>&2'): su salida (los
        // datos del servidor, 'clave=base64') viaja por stderr y la traza solo lleva su tamaño, como en las lecturas (ni en
        // claro ni en el hexadecimal de los scripts de control).
        [Fact]
        public async Task InfoConUnPerfilQueMandaLaSalidaAErrores_SuSalidaNoLlegaALaTraza()
        {
            // Arrange
            string rutaPerfil = Path.Combine(_directorio, "perfil.sh");
            await File.WriteAllTextAsync(rutaPerfil, "exec 1>&2\n");
            (ClienteMcpBinario cliente, string prefijo, string destino) = await IniciarAsync($"SetEnv BASH_ENV={rutaPerfil}");

            // Act
            await using (cliente)
            {
                (bool isError, string texto) = await cliente.LlamarAsync("ssh_info", new JsonObject { ["destino"] = destino });
                _ = isError.Should().BeTrue("con la salida estándar en la de errores, el sondeo no llega: " + texto);
                // Y por el camino sin candado (una sección que no es la de las escrituras).
                (bool isErrorBusqueda, string textoBusqueda) = await cliente.LlamarAsync("ssh_info", new JsonObject { ["destino"] = destino, ["herramienta"] = "ssh_search" });
                _ = isErrorBusqueda.Should().BeTrue("tampoco por el camino sin candado: " + textoBusqueda);
            }

            // Assert
            string trazas = Trazas(prefijo);
            _ = trazas.Should().Contain("bytesErrores=", "la traza registra el canal del sondeo");
            foreach (string clave in (string[])["nucleo=", "arquitectura=", "motor="])
            {
                byte[] bytes = Encoding.ASCII.GetBytes(clave);
                _ = trazas.Should().NotContain(clave).And.NotContain(Convert.ToHexString(bytes)).And.NotContain(Convert.ToHexStringLower(bytes), "la salida del sondeo no debe llegar a la traza");
            }
        }
    }
}
#endif
