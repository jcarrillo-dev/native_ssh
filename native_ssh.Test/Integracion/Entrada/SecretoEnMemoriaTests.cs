using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Seguridad;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // El texto de ssh_input con secreto=true no queda en la memoria del proceso en reposo más que en la copia fijada con que su
    // sesión lo tapa, y tras ssh_disconnect en ninguna (punto 1 de SEC; la copia de la sesión, del tapado en toda respuesta
    // posterior). Por el binario y por stdio: ssh_exec deja un 'read -rs' esperando, ssh_input le manda el secreto (que el
    // comando lee y no muestra), y tras 20 llamadas más se buscan en /proc/<pid>/mem todas sus formas (UTF-8, UTF-16 y, si
    // no es ASCII, escapado como en JSON): solo la de la sesión, en UTF-8; y tras ssh_disconnect y otras 20, ninguna. Antes de
    // SEC quedaban 6 (3 en UTF-8 y 3 en UTF-16): el string de la línea de stdin, la copia de 'params' del SDK, el string del
    // argumento, el string que creaba el lector de las llegadas y la copia para enmascarar.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class SecretoEnMemoriaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            _sshd.Dispose();
            return Task.CompletedTask;
        }

        [Theory]
        [InlineData("QZX{0}SECRETOK", false)]
        [InlineData("QZñé{0}ÜSECRETÓ€", false)]
        [InlineData("QZñé{0}ÜSECRETÓ€", true)]
        public async Task SshInputConSecreto_NoQuedaEnMemoriaEnReposo(string plantilla, bool isSinEscapar)
        {
            // Arrange
            string secreto = string.Format(System.Globalization.CultureInfo.InvariantCulture, plantilla, Random.Shared.Next(10_000_000, 99_999_999));
            string destino = _sshd.Sshd.Destino.Clave;
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno, isSinEscapar);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs x; printf 'bytes=%s\\n' \"$(printf %s \"$x\" | wc -c)\"; unset x", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");

            // Act
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> apariciones = EscanerMemoria.Buscar(cliente.Pid, secreto);
            (bool isErrorDesconexion, string desconexion) = await cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = destino });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> trasDesconectar = EscanerMemoria.Buscar(cliente.Pid, secreto);
            foreach (string aparicion in apariciones)
                salida.WriteLine($"en reposo: {aparicion}");
            foreach (string aparicion in trasDesconectar)
                salida.WriteLine($"tras ssh_disconnect: {aparicion}");

            // Assert
            _ = isError.Should().BeFalse(entrada);
            _ = isErrorDesconexion.Should().BeFalse(desconexion);
            _ = entrada.Should().Contain($"bytes={System.Text.Encoding.UTF8.GetByteCount(secreto)}", "el comando recibió el secreto entero");
            _ = apariciones.Should().ContainSingle("solo queda la copia fijada con que la sesión lo tapa").Which.Should().StartWith("utf8 en ");
            _ = trasDesconectar.Should().BeEmpty("ssh_disconnect pone a cero la copia de la sesión");
        }

        // El programa escribe el secreto que leyó (el shell de native_ssh no hace eco de lo tecleado: lo devuelve el programa), y
        // llega a la salida del comando, que lo tapa. Con la sesión abierta se dice cuántas copias quedan (la de la sesión y la
        // que llegó del servidor, que la salida guarda tal cual mientras la sesión vive); tras ssh_disconnect y otras 20
        // llamadas, ninguna: la salida se sella (rellena lo que tapa) antes de liberar los secretos.
        [Fact]
        public async Task SecretoEnLaSalida_TrasDesconectarNoQuedaEnMemoria()
        {
            // Arrange
            string secreto = $"QZECO{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string destino = _sshd.Sshd.Destino.Clave;
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -r x; printf 'eco=%s\\n' \"$x\"; printf 'bytes=%s\\n' \"$(printf %s \"$x\" | wc -c)\"; unset x", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo", TimeSpan.FromSeconds(60));

            // Act
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> abierta = EscanerMemoria.Buscar(cliente.Pid, secreto);
            (bool isErrorDesconexion, string desconexion) = await cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = destino });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> trasDesconectar = EscanerMemoria.Buscar(cliente.Pid, secreto);
            salida.WriteLine($"con la sesión abierta: {abierta.Count} copias");
            foreach (string aparicion in abierta)
                salida.WriteLine($"con la sesión abierta: {aparicion}");
            foreach (string aparicion in trasDesconectar)
                salida.WriteLine($"tras ssh_disconnect: {aparicion}");

            // Assert
            _ = isError.Should().BeFalse(entrada);
            _ = isErrorDesconexion.Should().BeFalse(desconexion);
            _ = entrada.Should().Contain($"bytes={System.Text.Encoding.UTF8.GetByteCount(secreto)}", "el comando recibió el secreto entero").And.Contain($"eco={TapadoSecretos.Marca}", "lo que escribió el programa sale tapado").And.NotContain(secreto);
            _ = trasDesconectar.Should().BeEmpty("ssh_disconnect pone a cero la copia de la sesión y rellena lo que guarda la salida");
        }

        // El login de un shell nuevo (tras ssh_reset_shell) escribe el secreto mientras se inicializa: native_ssh guarda lo que
        // escribe el shell en ese tiempo para decir por qué falla si falla, y aquí no falla. Tras ssh_disconnect y otras 20
        // llamadas no queda ninguna copia: lo guardado se borra al terminar la inicialización y no se pasa a texto si no se cita.
        // Antes quedaban una en UTF-8 (la cola, sin borrar) y otra en UTF-16 (el texto que se componía y se tiraba).
        [Fact]
        public async Task SecretoQueEscribeElLoginTrasUnReset_TrasDesconectarNoQuedaEnMemoria()
        {
            // Arrange
            string secreto = $"QZLOGIN{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string destino = _sshd.Sshd.Destino.Clave;
            string perfil = Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile");
            string previo = File.Exists(perfil) ? await File.ReadAllTextAsync(perfil) : "[ -f ~/.profile ] && . ~/.profile\n";
            await File.WriteAllTextAsync(perfil, previo + "[ -f ~/.nscola ] && cat ~/.nscola\n");
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs x; printf '%s\\n' \"$x\" > ~/.nscola; printf 'bytes=%s\\n' \"$(printf %s \"$x\" | wc -c)\"; unset x", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo", TimeSpan.FromSeconds(60));
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Act: el shell nuevo lo escribe al iniciarse y el comando borra el archivo.
            (bool isErrorReset, string reset) = await cliente.LlamarAsync("ssh_reset_shell", new JsonObject { ["destino"] = destino });
            (bool isErrorLimpio, string limpio) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "rm -f ~/.nscola; echo limpio", ["esperarSegundos"] = 30 });
            (bool isErrorDesconexion, string desconexion) = await cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = destino });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> trasDesconectar = EscanerMemoria.Buscar(cliente.Pid, secreto);
            salida.WriteLine($"tras ssh_disconnect: {trasDesconectar.Count} copias");
            foreach (string aparicion in trasDesconectar)
                salida.WriteLine($"tras ssh_disconnect: {aparicion}");

            // Assert
            _ = isError.Should().BeFalse(entrada);
            _ = entrada.Should().Contain($"bytes={System.Text.Encoding.UTF8.GetByteCount(secreto)}", "el comando recibió el secreto entero");
            _ = isErrorReset.Should().BeFalse(reset);
            _ = isErrorLimpio.Should().BeFalse(limpio);
            _ = limpio.Should().Contain("limpio").And.NotContain(secreto);
            _ = isErrorDesconexion.Should().BeFalse(desconexion);
            _ = trasDesconectar.Should().BeEmpty("lo que el login escribió al iniciarse se borra y no se pasa a texto");
        }

        // Lo mismo cuando la inicialización del shell nuevo falla con una excepción (no por el plazo ni por el cierre del canal):
        // el login escribe el secreto y después la medida de las rutas no se acepta (el bash de la sesión está en una ruta con un
        // espacio, que native_ssh no admite: RutasShell). Lo guardado de lo que escribió el login se pone a cero en ese fallo
        // también (SesionShell.InicializarShellAsync, su catch): tras ssh_disconnect y otras 20 llamadas no queda ninguna copia.
        // Sin ponerla a cero, la cola fijada se quedaba con el secreto hasta que el recolector reutilizara su memoria.
        [Fact]
        public async Task SecretoQueEscribeElLoginYLaInicializacionFallaConUnError_TrasDesconectarNoQuedaEnMemoria()
        {
            // Arrange
            string secreto = $"QZFALLO{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string destino = _sshd.Sshd.Destino.Clave;
            string perfil = Path.Combine(_sshd.Sshd.HomePruebas, ".bash_profile");
            string cola = Path.Combine(_sshd.Sshd.HomePruebas, ".nscola");
            string conEspacio = Path.Combine(_sshd.Sshd.HomePruebas, "bin con espacio");
            _ = Directory.CreateDirectory(conEspacio);
            // Una copia (no un enlace: la ruta medida sería la del destino del enlace), instalada por otro proceso para que ningún
            // descriptor de escritura siga abierto al ejecutarla (ETXTBSY).
            _ = BashLocal.Ejecutar($"install -m 755 /bin/bash '{Path.Combine(conEspacio, "bash")}'");
            string previo = File.Exists(perfil) ? await File.ReadAllTextAsync(perfil) : "[ -f ~/.profile ] && . ~/.profile\n";
            await File.WriteAllTextAsync(perfil, previo + $"[ -f ~/.nscola ] && {{ cat ~/.nscola; PATH=\"{conEspacio}:$PATH\"; }}\n");
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs x; printf '%s\\n' \"$x\" > ~/.nscola; printf 'bytes=%s\\n' \"$(printf %s \"$x\" | wc -c)\"; unset x", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo", TimeSpan.FromSeconds(60));
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Act: el shell nuevo escribe el secreto al iniciarse y su inicialización falla; después, sin el archivo, abre bien.
            (bool _, string reset) = await cliente.LlamarAsync("ssh_reset_shell", new JsonObject { ["destino"] = destino });
            (bool _, string fallido) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo no-llega", ["esperarSegundos"] = 30 });
            File.Delete(cola);
            (bool isErrorDesconexion, string desconexion) = await cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = destino });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> trasDesconectar = EscanerMemoria.Buscar(cliente.Pid, secreto);
            salida.WriteLine($"fallido: {fallido}");
            salida.WriteLine($"tras ssh_disconnect: {trasDesconectar.Count} copias");
            foreach (string aparicion in trasDesconectar)
                salida.WriteLine($"tras ssh_disconnect: {aparicion}");

            // Assert
            _ = isError.Should().BeFalse(entrada);
            _ = entrada.Should().Contain($"bytes={System.Text.Encoding.UTF8.GetByteCount(secreto)}", "el comando recibió el secreto entero");
            _ = reset.Should().NotBeNullOrEmpty();
            // ssh_exec no da isError por un shell que no se abre: su respuesta dice el estado («Error») y el aviso.
            _ = JsonNode.Parse(fallido.Split('\n')[0])?["estado"]?.GetValue<string>().Should().Be("Error", fallido);
            _ = fallido.Should().Contain("no está en una ruta absoluta de caracteres seguros", "precondición: la inicialización falló con el error de la medida de las rutas, no por el plazo ni por el cierre").And.NotContain(secreto);
            _ = isErrorDesconexion.Should().BeFalse(desconexion);
            _ = trasDesconectar.Should().BeEmpty("lo que el login escribió al iniciarse se pone a cero también cuando la inicialización falla con un error");
        }


        // El programa escribe el secreto que leyó y, detrás, más de lo que cabe en la salida de un comando (1 MiB): lo que la
        // salida descarta por su tope, con el secreto en claro (la salida lo guarda tal cual mientras la sesión vive), vuelve a
        // cero al soltarse (PoolFijado.Devolver). Con la sesión todavía abierta solo queda la copia de la sesión: en cuanto el
        // comando termina (antes de que la memoria de lo descartado se pueda reutilizar para otra cosa, que la pondría a cero
        // por su cuenta) y tras otras 20 llamadas.
        [Fact]
        public async Task SecretoEnLoQueDescartaElTopeDeLaSalida_NoQuedaEnMemoriaConLaSesionAbierta()
        {
            // Arrange
            string secreto = $"QZDESC{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string destino = _sshd.Sshd.Destino.Clave;
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -r x; printf 'eco=%s\\n' \"$x\"; unset x; head -c 1300000 /dev/zero | tr '\\0' r; echo; echo fin-relleno", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo", TimeSpan.FromSeconds(60));

            // Act: el secreto, y esperar a que el comando termine con lo del principio ya descartado.
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            JsonNode control = JsonNode.Parse((await EsperasPrueba.EsperarRespuestaPorMcpAsync(async () => (await cliente.LlamarAsync("ssh_output", new JsonObject { ["id"] = id, ["desdeByte"] = 0 })).Texto, r => EsperasPrueba.EstadoDe(r) == "Completado", $"el final (Completado) de {id}", TimeSpan.FromSeconds(60))).Split('\n')[0])!;
            List<string> alTerminar = EscanerMemoria.Buscar(cliente.Pid, secreto);
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> abierta = EscanerMemoria.Buscar(cliente.Pid, secreto);
            salida.WriteLine($"con la sesión abierta y lo del principio descartado: {alTerminar.Count} copias al terminar el comando, {abierta.Count} tras 20 llamadas");
            foreach (string aparicion in alTerminar)
                salida.WriteLine($"al terminar el comando: {aparicion}");
            foreach (string aparicion in abierta)
                salida.WriteLine($"tras 20 llamadas: {aparicion}");

            // Assert
            _ = isError.Should().BeFalse(entrada);
            _ = (control["hasSalidaDescartada"]?.GetValue<bool>() == true).Should().BeTrue("el principio, con el eco del secreto, se descartó por el tope");
            _ = alTerminar.Should().ContainSingle("lo descartado vuelve a cero al soltarse: solo queda la copia fijada de la sesión").Which.Should().StartWith("utf8 en ");
            _ = abierta.Should().ContainSingle("solo queda la copia fijada con que la sesión lo tapa").Which.Should().StartWith("utf8 en ");
        }

        // Con guardarSalida, la vista previa (las primeras líneas del archivo, leídas por un canal exec) lleva el secreto que el
        // programa escribió en él: se compone tapada en un búfer fijado que vuelve a cero, y tras ssh_disconnect y otras 20
        // llamadas no queda ninguna copia del secreto, como sin guardarSalida. Antes quedaban 2: la copia de la vista previa
        // que retenía la petición (hasta 30 min) y la de cada línea al componerla.
        [Fact]
        public async Task GuardarSalida_LaVistaPreviaNoDejaElSecretoEnMemoriaTrasDesconectar()
        {
            // Arrange
            string secreto = $"QZVISTA{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string destino = _sshd.Sshd.Destino.Clave;
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs PW; echo leida", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });

            // Act
            (bool isErrorGuardado, string guardado) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "printf 'clave=%s\\n' \"$PW\"; unset PW", ["esperarSegundos"] = 10, ["guardarSalida"] = true });
            (bool isErrorDesconexion, string desconexion) = await cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = destino });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> trasDesconectar = EscanerMemoria.Buscar(cliente.Pid, secreto);
            foreach (string aparicion in trasDesconectar)
                salida.WriteLine($"tras ssh_disconnect: {aparicion}");

            // Assert
            _ = isError.Should().BeFalse(entrada);
            _ = isErrorGuardado.Should().BeFalse(guardado);
            _ = isErrorDesconexion.Should().BeFalse(desconexion);
            _ = guardado.Should().Contain("clave=[native_ssh: secreto oculto]", "la vista previa se mostró, tapada");
            _ = trasDesconectar.Should().BeEmpty("ni la vista previa ni su composición dejan copias");
        }

        // Medida a mano (NATIVE_SSH_MEDIR): lo que ya estaba en un string antes de enviar el secreto (el servidor lo devolvió
        // antes de que ssh_input lo declarara secreto, fuera de lo que se tapa) no se rellena al sellar. Cuántas copias del secreto quedan en memoria
        // con la sesión abierta y tras ssh_disconnect y 20 llamadas más, en UTF-8 y en UTF-16, según lo que lo llevó: la
        // respuesta de un ssh_exec ('respuesta'), la vista previa de guardarSalida ('vista_previa'), las dos ('ambas') o nada
        // ('control': el secreto solo después de enviarlo). El secreto va en un archivo del servidor escrito por la prueba,
        // nunca en un argumento. No afirma la cifra (varía con el recolector): la imprime («MEDIDA …») para docs/seguridad.md.
        [TheoryRequisito(RequisitoEnum.Medida)]
        [InlineData("respuesta")]
        [InlineData("vista_previa")]
        [InlineData("ambas")]
        [InlineData("control")]
        public async Task LoDevueltoAntesDeEnviarElSecreto_CopiasEnMemoria(string caso)
        {
            // Arrange
            string secreto = $"QZPREV{Random.Shared.Next(10_000_000, 99_999_999)}SECRETOK";
            string destino = _sshd.Sshd.Destino.Clave;
            string archivo = Path.Combine(_sshd.Directorio, $"con_secreto_{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(archivo, $"clave={secreto}\n");
            Dictionary<string, string> entorno = new()
            {
                ["NATIVE_SSH_DIRECTORIO_SSH"] = _sshd.Sshd.DirectorioEstado,
                ["NATIVE_SSH_IDENTIDADES"] = _sshd.Sshd.RutaClave,
                [ProteccionMemoria.VariablePermitirVolcadosPrueba] = "1"
            };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
            List<string> antes = [];
            if (caso is "respuesta" or "ambas")
                antes.Add((await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"cat '{archivo}'", ["esperarSegundos"] = 10 })).Texto);
            if (caso is "vista_previa" or "ambas")
                antes.Add((await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"cat '{archivo}'", ["esperarSegundos"] = 10, ["guardarSalida"] = true })).Texto);
            (bool _, string exec) = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "echo listo; read -rs PW; echo leida; unset PW", ["esperarSegundos"] = 0 });
            string id = JsonNode.Parse(exec.Split('\n')[0])!["id"]!.GetValue<string>();
            await EsperasPrueba.EsperarSalidaPorMcpAsync(async (herramienta, argumentos) => (await cliente.LlamarAsync(herramienta, argumentos)).Texto, id, "listo");

            // Act
            (bool isError, string entrada) = await cliente.LlamarAsync("ssh_input", new JsonObject { ["id"] = id, ["texto"] = secreto, ["esperarSegundos"] = 10, ["secreto"] = true });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> abierta = EscanerMemoria.Buscar(cliente.Pid, secreto);
            (bool isErrorDesconexion, string desconexion) = await cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = destino });
            for (int i = 0; i < 20; i++)
                _ = await cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = $"echo relleno-relleno-relleno-{i}", ["esperarSegundos"] = 10 });
            List<string> trasDesconectar = EscanerMemoria.Buscar(cliente.Pid, secreto);
            static string Recuento(List<string> apariciones) =>
                $"utf8={apariciones.Count(a => a.StartsWith("utf8 ", StringComparison.Ordinal))} utf16={apariciones.Count(a => a.StartsWith("utf16 ", StringComparison.Ordinal))} total={apariciones.Count}";
            salida.WriteLine($"MEDIDA caso={caso} binario={ClienteMcpBinario.RutaBinario} abierta: {Recuento(abierta)} tras_ssh_disconnect: {Recuento(trasDesconectar)}");
            foreach (string aparicion in trasDesconectar)
                salida.WriteLine($"tras ssh_disconnect: {aparicion}");

            // Assert: las precondiciones (lo de antes lo llevaba en claro; el secreto llegó; ssh_disconnect respondió).
            _ = antes.Where(r => !r.Contains(secreto, StringComparison.Ordinal)).Should().BeEmpty("lo devuelto antes de enviar el secreto sale en claro: es lo que se mide");
            _ = isError.Should().BeFalse(entrada);
            _ = entrada.Should().Contain("leida");
            _ = isErrorDesconexion.Should().BeFalse(desconexion);
        }
    }
}
