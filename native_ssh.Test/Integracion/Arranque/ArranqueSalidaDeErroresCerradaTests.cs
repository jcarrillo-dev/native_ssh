using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Seguridad;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Arranque
{
    // El binario de verdad con la salida de errores cerrada ('2>&-') o abierta solo para leer ('2</dev/null'): un mensaje del
    // arranque (un aviso, o el error con que no arranca) no lo tumba con un aborto (134). El error sale con su código (2, o 1 si
    // el puerto HTTP está ocupado) y el aviso de NATIVE_SSH_NIVEL_LOG deja arrancar y responder. Con '2>&-', .NET ocupa el
    // descriptor 2 al arrancar con /dev/urandom de solo lectura, y escribir en él lanza UnauthorizedAccessException (EBADF),
    // no IOException. Sin el interruptor de los volcados: el binario no es volcable, así que un aborto no deja ninguno.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ArranqueSalidaDeErroresCerradaTests
    {
        // Cómo queda el descriptor 2 del binario: cerrado, o abierto solo para leer.
        public static TheoryData<string> Redirecciones() => ["2>&-", "2</dev/null"];

        // El binario lanzado por /bin/sh con exec, el descriptor 2 como dice 'redireccion', sus argumentos y el entorno de las
        // pruebas sin secretos ni el interruptor de volcados, más 'entorno'. Su código de salida.
        private static async Task<int> EjecutarAsync(string redireccion, string[] argumentos, IReadOnlyDictionary<string, string> entorno)
        {
            ProcessStartInfo inicio = new("/bin/sh") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.ArgumentList.Add("-c");
            inicio.ArgumentList.Add($"exec \"$0\" \"$@\" {redireccion}");
            inicio.ArgumentList.Add(ClienteMcpBinario.RutaBinario);
            foreach (string argumento in argumentos)
                inicio.ArgumentList.Add(argumento);
            foreach (string variable in (string[])["NATIVE_SSH_PASSWORD", "NATIVE_SSH_PASSPHRASE", "NATIVE_SSH_PASSPHRASE_FICHERO", "NATIVE_SSH_TOKEN_HTTP", "NATIVE_SSH_TOKEN_HTTP_FICHERO", "NATIVE_SSH_PUERTO_HTTP", "NATIVE_SSH_NIVEL_LOG", "NATIVE_SSH_DIRECTORIO_SSH", DestinosSoloLectura.Variable, DestinosSoloLectura.VariableActivo, ProteccionMemoria.VariablePermitirVolcadosPrueba])
                _ = inicio.Environment.Remove(variable);
            inicio.Environment["NATIVE_SSH_CONFIG_SSH"] = "none";
            foreach ((string clave, string valor) in entorno)
                inicio.Environment[clave] = valor;

            using Process proceso = Process.Start(inicio)!;
            proceso.StandardInput.Close();
            Task<string> salida = proceso.StandardOutput.ReadToEndAsync();
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(60));
            try
            {
                await proceso.WaitForExitAsync(plazo.Token);
            }
            catch (OperationCanceledException ex)
            {
                NativeSsh.Comun.DepuracionInterna.Escribir($"el binario {proceso.Id} no terminó en 60 s: {ex.Message}");
                proceso.Kill(entireProcessTree: true);
                await proceso.WaitForExitAsync();
                throw new TimeoutException($"El binario no terminó en 60 s (se ha matado). stdout: {await salida}");
            }

            _ = await salida;
            _ = await errores;
            return proceso.ExitCode;
        }

        public static TheoryData<string, string, int> Errores() => new()
        {
            { "2>&-", "opcion", 2 },
            { "2>&-", "puerto", 2 },
            { "2>&-", "solo_lectura", 2 },
            { "2>&-", "solo_lectura_activo", 2 },
            { "2>&-", "resolver_interno", 2 },
            { "2>&-", "http_sin_token", 2 },
            { "2</dev/null", "opcion", 2 },
            { "2</dev/null", "puerto", 2 },
            { "2</dev/null", "solo_lectura", 2 },
            { "2</dev/null", "solo_lectura_activo", 2 },
            { "2</dev/null", "resolver_interno", 2 },
            { "2</dev/null", "http_sin_token", 2 }
        };

        [Theory]
        [MemberData(nameof(Errores))]
        public async Task ErrorDelArranque_SaleConSuCodigoSinAbortar(string redireccion, string caso, int esperado)
        {
            // Arrange
            string[] argumentos = caso switch
            {
                "opcion" => ["--opcion-que-no-existe"],
                "resolver_interno" => ["--resolver-interno"],
                "http_sin_token" => ["--http"],
                _ => []
            };
            Dictionary<string, string> entorno = caso switch
            {
                "puerto" => new() { ["NATIVE_SSH_PUERTO_HTTP"] = "abc" },
                "solo_lectura" => new() { [DestinosSoloLectura.Variable] = "root@prod@" },
                "solo_lectura_activo" => new() { [DestinosSoloLectura.VariableActivo] = "quizas" },
                _ => []
            };

            // Act
            int codigo = await EjecutarAsync(redireccion, argumentos, entorno);

            // Assert
            _ = codigo.Should().Be(esperado, "un mensaje del arranque sin dónde escribirlo no es un aborto (134)");
        }

        // El puerto HTTP ocupado: el error de Kestrel se escribe en la salida de errores y native_ssh sale con 1.
        [Theory]
        [MemberData(nameof(Redirecciones))]
        public async Task PuertoHttpOcupado_SaleConUnoSinAbortar(string redireccion)
        {
            // Arrange
            using TcpListener ocupado = PuertosPruebas.Ocupar(IPAddress.Loopback);
            string puerto = ((IPEndPoint)ocupado.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
            Dictionary<string, string> entorno = new() { ["NATIVE_SSH_PUERTO_HTTP"] = puerto, ["NATIVE_SSH_TOKEN_HTTP"] = "token-de-prueba-no-real-0123456789" };

            // Act
            int codigo = await EjecutarAsync(redireccion, ["--http"], entorno);

            // Assert
            _ = codigo.Should().Be(1, "no pudo escuchar en el puerto y lo dice con su código, no con un aborto (134)");
        }

        // Un aviso del arranque (NATIVE_SSH_NIVEL_LOG con un valor que no es un nivel) no impide arrancar: responde a initialize y
        // termina con 0 al cerrar su entrada.
        [Theory]
        [MemberData(nameof(Redirecciones))]
        public async Task AvisoDelArranque_ArrancaYResponde(string redireccion)
        {
            // Arrange + Act
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(new Dictionary<string, string> { ["NATIVE_SSH_NIVEL_LOG"] = "nivelquenoexiste" }, envoltorio: ["/bin/sh", "-c", $"exec \"$0\" {redireccion}"]);
            string[] herramientas = await cliente.ListarHerramientasAsync();
            _ = await cliente.TerminarAsync();

            // Assert
            _ = herramientas.Should().Contain("ssh_exec");
        }

        // Lo mismo con la traza interna (Debug) pedida en un archivo que no se puede abrir: su aviso va a la salida de errores,
        // que no admite escritura, y tampoco tumba el arranque. Con el binario AOT no hay traza interna: el caso es el de arriba.
        [Theory]
        [MemberData(nameof(Redirecciones))]
        public async Task AvisoDelArranqueConLaTrazaInternaSinArchivo_ArrancaYResponde(string redireccion)
        {
            // Arrange + Act
            Dictionary<string, string> entorno = new() { ["NATIVE_SSH_NIVEL_LOG"] = "nivelquenoexiste", ["NATIVE_SSH_TRAZA_INTERNA"] = "/proc/no-existe/traza" };
            await using ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno, envoltorio: ["/bin/sh", "-c", $"exec \"$0\" {redireccion}"]);
            string[] herramientas = await cliente.ListarHerramientasAsync();
            _ = await cliente.TerminarAsync();

            // Assert
            _ = herramientas.Should().Contain("ssh_exec");
        }
    }
}
