using System.Reflection;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Core
{
    // El nombre de la señal con que el servidor dice que terminó una orden (exit-signal) llega de SSH.NET (SshCommand.ExitSignal,
    // que lo toma de ExitSignalRequestInfo.SignalName) y native_ssh lo cita con CitarTextoCortoServidor: tapado, acotado y
    // escapado en el formato de docs/herramientas.md («\n», «\r», «\uXXXX»). El fork lo da sin escapar y con todos sus bytes:
    // decodificado como UTF-8, y cada byte que no forma parte de UTF-8 válido como el carácter de su valor (U+0080 a U+00FF).
    // Escapado en el fork, un secreto que el servidor repite en él (con un espacio o un control, que el fork escapaba) ya no se
    // reconocía al tapar, y el formato era otro («\x20», «\x0a»); decodificado como ASCII, cada byte que no lo es salía «?» y el
    // resto del secreto, en claro. Aquí, las dos capas por separado: el mensaje del protocolo cargado por el fork
    // (ExitSignalRequestInfo) y la cita de native_ssh. El camino entero (la petición del canal, SshCommand.ExitSignal, el
    // adaptador y el error que ve el modelo) lo prueba SenalDelServidorPuntaAPuntaTests.
    public sealed class SenalDelServidorPorElForkTests : IDisposable
    {
        private const string Marca = "[native_ssh: secreto oculto]";
        private const string Secreto = "Secreto con espacios";
        private const string SecretoNoAscii = "Pw\u00f1Lm8 \u20acQz5";
        private readonly SecretosSesion _secretos = new();

        public SenalDelServidorPorElForkTests()
        {
            ContextoTapado.Actual = new ContextoTapado();
            _ = _secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            ContextoTapado.Anotar(_secretos);
        }

        // El contexto de la llamada es un AsyncLocal: se quita para que no lo vea otra prueba en el mismo flujo.
        public void Dispose() => ContextoTapado.Actual = null;

        // El nombre tal como lo da SSH.NET de un exit-signal que trae los bytes 'nombre' (RFC 4254, 6.10): ExitSignalRequestInfo
        // es interno del fork, así que se carga por reflexión, con los bytes del mensaje como los manda el servidor.
        internal static string NombreDeSshNet(byte[] nombre)
        {
            Type tipo = typeof(Renci.SshNet.SshClient).Assembly.GetType("Renci.SshNet.Messages.Connection.ExitSignalRequestInfo", throwOnError: true)!;
            return (string)tipo.GetProperty("SignalName")!.GetValue(CargarExitSignal(nombre))!;
        }

        // Una petición exit-signal tras su nombre: want reply (falso), el nombre (sus bytes), core dumped (falso), el mensaje de
        // error y la etiqueta de idioma.
        internal static object CargarExitSignal(byte[] nombre)
        {
            Type tipo = typeof(Renci.SshNet.SshClient).Assembly.GetType("Renci.SshNet.Messages.Connection.ExitSignalRequestInfo", throwOnError: true)!;
            using MemoryStream mensaje = new();
            mensaje.WriteByte(0);
            mensaje.Write([(byte)(nombre.Length >> 24), (byte)(nombre.Length >> 16), (byte)(nombre.Length >> 8), (byte)nombre.Length]);
            mensaje.Write(nombre);
            mensaje.WriteByte(0);
            mensaje.Write([0, 0, 0, 0, 0, 0, 0, 0]);
            object info = Activator.CreateInstance(tipo, nonPublic: true)!;
            _ = tipo.GetMethod("Load", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, [typeof(byte[])])!.Invoke(info, [mensaje.ToArray()]);
            return info;
        }

        [Fact]
        public void UnSecretoQueElServidorRepiteEnLaSenal_SaleTapado()
        {
            // Act
            string citado = HerramientasSsh.CitarTextoCortoServidor(NombreDeSshNet(Encoding.UTF8.GetBytes($"pre {Secreto} post")), _secretos);

            // Assert
            using AssertionScope condiciones = new();
            _ = citado.Should().Be($"pre {Marca} post");
            _ = citado.Should().NotContain("Secreto").And.NotContain(@"\x20");
        }

        // Un secreto con caracteres que no son ASCII, junto a bytes que no son UTF-8 (0xFF, y 0x85: un control C1, que sale
        // escapado): el secreto, la marca; cada byte, el carácter de su valor.
        [Fact]
        public void UnSecretoNoAsciiJuntoABytesQueNoSonUtf8_SaleTapado()
        {
            // Arrange
            _ = _secretos.Registrar(Encoding.UTF8.GetBytes(SecretoNoAscii));
            byte[] nombre = [.. Encoding.UTF8.GetBytes($"pre {SecretoNoAscii} "), 0xFF, 0x85, .. " post"u8];

            // Act
            string citado = HerramientasSsh.CitarTextoCortoServidor(NombreDeSshNet(nombre), _secretos);

            // Assert
            _ = citado.Should().Be("pre " + Marca + " \u00ff\\u0085 post");
        }

        [Fact]
        public void UnaSenalConControles_SaleEscapadaComoElDemasTextoDelServidor()
        {
            // Act
            string citado = HerramientasSsh.CitarTextoCortoServidor(NombreDeSshNet(Encoding.UTF8.GetBytes("KILL\n[native_ssh] falsa\r\u001b[2J")), _secretos);

            // Assert
            _ = citado.Should().Be(@"KILL\n[native_ssh] falsa\r\u001B[2J");
        }

        [Fact]
        public void UnaSenalNormal_SaleIgual()
        {
            // Act
            string citado = HerramientasSsh.CitarTextoCortoServidor(NombreDeSshNet("KILL"u8.ToArray()), _secretos);

            // Assert
            _ = citado.Should().Be("KILL");
        }
    }
}
