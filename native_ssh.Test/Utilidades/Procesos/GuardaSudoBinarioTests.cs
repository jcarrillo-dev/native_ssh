using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // El subproceso NativeSsh de las pruebas corre sin stubs: ningún mensaje que pida un programa privilegiado del anfitrión
    // llega a escribirse (GuardaSudoBinario), salvo desde un cliente creado para un contenedor.
    public sealed class GuardaSudoBinarioTests
    {
        [Theory]
        [InlineData("""{"name":"ssh_write_file","arguments":{"ruta":"/x","contenido":"a","sudo":true}}""")]
        [InlineData("""{"name":"ssh_write_file","arguments":{"sudo" :  true}}""")]
        [InlineData("""{"name":"ssh_upload_file","arguments":{"sudo":"true"}}""")]
        [InlineData("""{"name":"ssh_upload_file","arguments":{"sudo":1}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"sudo -n true"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"ls; /usr/bin/sudo id"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"SUDO_ASKPASS=x pkexec id"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"doas id"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"su - root"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"true && (su nadie)"}}""")]
        [InlineData("""{"sudo":true""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"sudoedit /etc/hosts"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"/bin/su -c id root"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"/usr/bin/su -"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"run0 id"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"exec su -"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"env su -"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"echo `su -c id`"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"echo $(su -c id)"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"true\nsu -"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"su\t-"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"su"}}""")]
        [InlineData("""{"name":"ssh_input","arguments":{"id":"1","texto":"su"}}""")]
        [InlineData("""{"name":"ssh_input","arguments":{"id":"1","texto":"su\n"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"s\u0075do -n true"}}""")]
        [InlineData("""{"name":"ssh_write_file","arguments":{"ruta":"/x","contenido":"a","\u0073udo":true}}""")]
        [InlineData("""{"name":"ssh_write_file","arguments":{"ruta":"/x","contenido":"a","Sudo":true}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"\u0073\u0075 -"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"pk\u0065xec id"}}""")]
        [InlineData("{\"name\":\"ssh_exec\",\"comando\":\"su -")]
        // Mal formado y con un escape: solo lo ve la mirada al texto entero con los escapes deshechos (no hay JSON que leer).
        [InlineData("{\"name\":\"ssh_exec\",\"comando\":\"s\\u0075do -n")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"ls"},"arguments":{"comando":"sudo id"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"\ud800 doas id"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"systemd-run --user -t bash"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"ls; /usr/bin/systemd-run --system --pty id"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"systemd\u002drun --user id"}}""")]
        // Un "sudo": dentro del valor de comando no es la clave sudo (en un JSON ya leído, las cadenas no tienen claves).
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"set -- \"sudo\" :false; \"$1\" -n id"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"printf '%s' \"sudo\": false"}}""")]
        // 'su' tras if, while, until, elif o coproc, tras un ')' o entre comillas simples, o con una redirección pegada.
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"if su -c id; then :; fi"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"while su -c id; do :; done"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"until su -c id; do :; done"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"if false; then :; elif su -c id; then :; fi"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"coproc su"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"case x in x) su -c id;; esac"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"'su' -"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"true; 'su' -c id"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"su</dev/null"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"su>/dev/null"}}""")]
        public void MensajeQuePideUnPrivilegiado_NoSeEnvia(string mensaje)
        {
            // Act
            Action accion = () => GuardaSudoBinario.Exigir(mensaje, isServidorAjeno: false);

            // Assert
            _ = accion.Should().Throw<InvalidOperationException>().WithMessage("*Arnés de pruebas cerrado*No se ha enviado*");
            _ = FluentActions.Invoking(() => GuardaSudoBinario.Exigir(mensaje, isServidorAjeno: true)).Should().NotThrow("contra un contenedor, el sudo es el suyo");
        }

        [Theory]
        [InlineData("""{"name":"ssh_write_file","arguments":{"ruta":"/x","contenido":"a","sudo":false}}""")]
        [InlineData("""{"name":"ssh_write_file","arguments":{"sudo" : false}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"echo 'su salida y su código'"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"echo resumen; pseudocodigo; sudoku"}}""")]
        [InlineData("""{"name":"ssh_input","arguments":{"id":"1","texto":"y"}}""")]
        [InlineData("""{"name":"ssh_write_file","arguments":{"ruta":"/x","contenido":"Su salida es la de su orden, y su código el suyo."}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"echo resultado; printf 'sus datos'"}}""")]
        [InlineData("""{"name":"ssh_write_file","arguments":{"ruta":"/x","contenido":"\u00e1rbol y su sombra","sudo":false}}""")]
        // Los mensajes hostiles de las pruebas del transporte (un nombre repetido, un sustituto suelto) pasan por la guarda.
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"ls"},"arguments":{"comando":"pwd"}}""")]
        [InlineData("""{"name":"ssh_input","arguments":{"id":"1","texto":"\ud800"}}""")]
        [InlineData("""{"name":"ssh_input","arguments":{"id":"1","\udc00":"x"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"systemctl status systemd-resolved; echo systemd run; echo run-systemd"}}""")]
        // Entre comillas simples, 'su' solo es una orden si la palabra entrecomillada es su entera y va donde va una orden.
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"echo 'su'; echo 'su casa'"}}""")]
        [InlineData("""{"name":"ssh_exec","arguments":{"comando":"echo (ver la nota) y su casa"}}""")]
        public void MensajeSinPrivilegiados_Pasa(string mensaje) =>
            _ = GuardaSudoBinario.Motivo(mensaje).Should().BeNull();

        // De punta a punta: el cliente del binario no escribe la llamada con sudo=true (el binario no responde a nada: no la
        // recibió) y sigue sirviendo las demás.
        [Fact]
        [Trait("Categoria", "Integracion")]
        [Trait("Categoria", "SoloLinux")]
        [SupportedOSPlatform("linux")]
        public async Task ClienteDelBinario_LlamadaConSudo_NoSaleDelProcesoDePruebas()
        {
            // Arrange
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string>());
            string antes = cliente.Salida;

            // Act
            Func<Task> llamada = () => cliente.LlamarAsync("ssh_write_file", new JsonObject { ["destino"] = "nadie@127.0.0.1:1", ["ruta"] = "/tmp/ns_guarda_sudo", ["contenido"] = "x", ["sudo"] = true });
            Func<Task> cruda = () => cliente.EnviarLineaAsync("""{"jsonrpc":"2.0","id":99,"method":"tools/call","params":{"name":"ssh_exec","arguments":{"destino":"nadie@127.0.0.1:1","comando":"sudo -n true"}}}""");
            Func<Task> notificacion = () => cliente.EnviarLineaSinRespuestaAsync("""{"jsonrpc":"2.0","method":"tools/call","params":{"name":"ssh_exec","arguments":{"destino":"nadie@127.0.0.1:1","comando":"exec su -"}}}""");

            // Assert
            _ = await llamada.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Arnés de pruebas cerrado*");
            _ = await cruda.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Arnés de pruebas cerrado*");
            _ = await notificacion.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Arnés de pruebas cerrado*");
            _ = cliente.Salida.Should().Be(antes, "el binario no recibió nada");
            _ = (await cliente.ListarHerramientasAsync()).Should().Contain("ssh_write_file");
        }

        // Lo mismo por HTTP, por el único emisor de las pruebas (ServidorHttpBinario): ni por HttpClient ni crudo por un socket.
        [Fact]
        [Trait("Categoria", "Integracion")]
        [Trait("Categoria", "SoloLinux")]
        [SupportedOSPlatform("linux")]
        public async Task ServidorHttpDelBinario_PeticionConSudo_NoSaleDelProcesoDePruebas()
        {
            // Arrange
            await using ServidorHttpBinario servidor = await ServidorHttpBinario.ArrancarEnPuertoLibreAsync(new Dictionary<string, string> { [NativeSsh.Transporte.TokenHttp.VariableToken] = "token-de-la-guarda-por-http" });
            using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
            const string Cuerpo = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_exec","arguments":{"destino":"nadie@127.0.0.1:1","comando":"run0 id"}}}""";
            using HttpRequestMessage peticion = new(HttpMethod.Post, $"http://127.0.0.1:{servidor.Puerto}/mcp") { Content = new StringContent(Cuerpo, System.Text.Encoding.UTF8, "application/json") };

            // Act
            Func<Task> porHttp = () => servidor.EnviarAsync(http, peticion);
            Action crudo = () => servidor.EnviarCrudo(System.Text.Encoding.ASCII.GetBytes("POST /mcp HTTP/1.1\r\nHost: localhost\r\nContent-Length: 200\r\n\r\n"), System.Text.Encoding.UTF8.GetBytes(Cuerpo.Replace("run0 id", "s\\u0075do -n id", StringComparison.Ordinal)), isRst: false);
            Action cabecerasCrudas = () => servidor.EnviarCrudo(System.Text.Encoding.ASCII.GetBytes("POST /mcp HTTP/1.1\r\nHost: localhost\r\nX-Orden: doas id\r\nContent-Length: 2\r\n\r\n"), "{}"u8.ToArray(), isRst: false);
            Func<Task> abierta = async () => (await servidor.AbrirConAsync(System.Text.Encoding.ASCII.GetBytes("POST /mcp HTTP/1.1\r\nHost: localhost\r\nContent-Length: 200\r\n\r\n"), System.Text.Encoding.UTF8.GetBytes(Cuerpo.Replace("run0 id", "pkexec id", StringComparison.Ordinal)))).Dispose();

            // Assert: por cada camino de envío al binario (HttpClient, crudo con sus cabeceras y su cuerpo, y la conexión que
            // se deja abierta).
            _ = await porHttp.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Arnés de pruebas cerrado*");
            _ = crudo.Should().Throw<InvalidOperationException>().WithMessage("*Arnés de pruebas cerrado*");
            _ = cabecerasCrudas.Should().Throw<InvalidOperationException>().WithMessage("*Arnés de pruebas cerrado*");
            _ = await abierta.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Arnés de pruebas cerrado*");
            _ = servidor.Errores.Should().NotContain("tools/call");
        }
    }
}
