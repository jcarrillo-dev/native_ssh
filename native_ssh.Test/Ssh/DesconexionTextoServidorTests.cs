using System.Buffers.Binary;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;
using Renci.SshNet;

namespace NativeSsh.Test.Ssh
{
    // La descripción de un SSH_MSG_DISCONNECT que cita un secreto de la sesión, con la excepción de verdad: la que lanza la
    // biblioteca (externo/SSH.NET) cuando un servidor falso, tras su banner, se despide con ella (antes del intercambio de
    // claves). La biblioteca la cita escapada y cortada en su mensaje (ServerText); lo que sube del adaptador no puede llevar esa
    // forma, ni dentro: el error que la cita y el log (que escribe la excepción entera, con las de dentro, y tapa los secretos
    // antes de escapar) dejarían el secreto escrito con \xNN, o su principio si cruza el corte. Dos caminos del adaptador: la
    // conexión (FabricaConexionSsh) y una operación sftp (CanalSftpSshNet.Traducir, con el error de la transferencia, MensajeDe).
    // Los casos «enteroCorto», «barra» y «espacio» son de control.
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class DesconexionTextoServidorTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_desctextoproc_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        public static TheoryData<string, string> Casos => new()
        {
            { "corte", "Kq7Zp2Wm9Xv4Rt6Yh3Ns" },
            { "noascii", "Hñ7qZ€3vB9xKw" },
            { "enteroCorto", "Bv5Nx8Kq2Lm7" },
            { "barra", "Pw\\Lm8Qz5Rx2Tn" },
            { "espacio", "Gd4 Jk7Pq2Wx" }
        };

        [Theory]
        [MemberData(nameof(Casos))]
        public async Task Conexion_LaExcepcionQueSubeDelAdaptador_NoLlevaLaDescripcionTransformada(string caso, string secreto)
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(secreto));
            string knownHosts = Path.Combine(_directorio, "known_hosts");
            File.WriteAllText(knownHosts, string.Empty);
            File.SetUnixFileMode(knownHosts, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            OpcionesNativeSsh opciones = new() { Contrasena = "clave-no-real-prueba", TimeoutConexion = TimeSpan.FromSeconds(10) };
            using FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([knownHosts]), NullLogger<FabricaConexionSsh>.Instance);

            // Act: contra un servidor que se despide con el secreto y, de control, contra otro que se despide con un texto neutro
            // de su largo (la misma pila, con las rutas del árbol).
            Exception? capturada = await ConectarAsync(secreto);
            Exception? control = await ConectarAsync(TrozosSecreto.Neutro(secreto));

            // Assert: la excepción entera, como la escribe el log, tapada con los secretos de la sesión.
            _ = capturada.Should().NotBeNull("el servidor se despide antes de autenticar");
            _ = control.Should().NotBeNull("el servidor se despide antes de autenticar");
            TrozosSecreto.NingunoDeMasQueEnElControl(FiltroTapado.TaparTexto(capturada!.ToString(), [secretos], out _), FiltroTapado.TaparTexto(control!.ToString(), [secretos], out _), secreto, "la excepción entera, tapada como en el log");

            async Task<Exception?> ConectarAsync(string delServidor)
            {
                using TcpListener escucha = PuertosPruebas.Ocupar(IPAddress.Loopback);
                int puerto = ((IPEndPoint)escucha.LocalEndpoint).Port;
                _ = DestinoSsh.TryParse($"127.0.0.1:{puerto.ToString(CultureInfo.InvariantCulture)}", "ana", out DestinoSsh destino).Should().BeTrue();
                using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
                Task servidor = DespedirseAsync(escucha, Descripcion(caso, delServidor), plazo.Token);
                Exception? error = null;
                try
                {
                    (await fabrica.ConectarAsync(destino, plazo.Token)).Dispose();
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                await servidor.WaitAsync(TimeSpan.FromSeconds(30));
                return error;
            }
        }

        [Theory]
        [MemberData(nameof(Casos))]
        public async Task OperacionSftp_ElErrorDeLaTransferenciaYSuExcepcion_SinTrozoDelSecreto(string caso, string secreto)
        {
            // Arrange: la excepción de la biblioteca, la de verdad (la de Connect contra el servidor que se despide).
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(secreto));
            MethodInfo traducir = typeof(CanalSftpSshNet).GetMethod("Traducir", BindingFlags.NonPublic | BindingFlags.Static)!;
            MethodInfo mensajeDe = typeof(HerramientasSsh).GetMethod("MensajeDe", BindingFlags.NonPublic | BindingFlags.Static)!;

            // Act: lo que lanza el adaptador si una operación sftp falla con ella (y, de control, con la de un servidor que se
            // despide con un texto neutro del largo del secreto: la misma pila, con las rutas del árbol), y el error de la
            // transferencia que la cita, por la frontera de las respuestas.
            Exception? delAdaptador = await DelAdaptadorAsync(secreto);
            Exception? control = await DelAdaptadorAsync(TrozosSecreto.Neutro(secreto));
            _ = delAdaptador.Should().NotBeNull();
            _ = control.Should().NotBeNull();
            CallToolResult resultado = await FiltroPrueba.PorElFiltro(() =>
            {
                ContextoTapado.Anotar(secretos);
                string mensaje = (string)mensajeDe.Invoke(null, [delAdaptador!, null, null])!;
                return Task.FromResult(new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = mensaje }] });
            });
            string texto = string.Join("\n", resultado.Content.OfType<TextContentBlock>().Select(b => b.Text));

            // Assert
            using (new AssertionScope())
            {
                _ = texto.Should().StartWith("Error del servidor sftp: The connection was closed by the server: ");
                SinTrozo(texto, secreto, "el error de la transferencia");
                TrozosSecreto.NingunoDeMasQueEnElControl(FiltroTapado.TaparTexto(delAdaptador!.ToString(), [secretos], out _), FiltroTapado.TaparTexto(control!.ToString(), [secretos], out _), secreto, "la excepción entera, tapada como en el log");
                if (caso != "corte")
                    _ = texto.Should().Contain("[native_ssh: secreto oculto]");
            }

            async Task<Exception?> DelAdaptadorAsync(string delServidor)
            {
                Exception original = await DeLaBibliotecaAsync(Descripcion(caso, delServidor));
                try
                {
                    _ = traducir.Invoke(null, [(Action)(() => throw original)]);
                }
                catch (TargetInvocationException ex)
                {
                    return ex.InnerException;
                }

                return null;
            }
        }

        // corte: el secreto, de solo ASCII, cruza los 256 caracteres; los demás, dentro de un texto corto.
        private static byte[] Descripcion(string caso, string secreto) =>
            Encoding.UTF8.GetBytes((caso == "corte" ? new string('E', 240) : "Fallo del servidor: ") + secreto + " fin");

        // Ningún trozo del secreto de 4 caracteres o más.
        private static void SinTrozo(string texto, string secreto, string que)
        {
            for (int inicio = 0; inicio + 4 <= secreto.Length; inicio++)
                _ = texto.Should().NotContain(secreto.Substring(inicio, 4), $"{que}: un trozo del secreto desde el carácter {inicio}: '{texto}'");
        }

        // La excepción que lanza SshClient.Connect contra un servidor que se despide con 'descripcion'.
        internal static async Task<Exception> DeLaBibliotecaAsync(byte[] descripcion)
        {
            using TcpListener escucha = PuertosPruebas.Ocupar(IPAddress.Loopback);
            int puerto = ((IPEndPoint)escucha.LocalEndpoint).Port;
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            Task servidor = DespedirseAsync(escucha, descripcion, plazo.Token);
            using PasswordAuthenticationMethod metodo = new("ana", "clave-no-real-prueba");
            using SshClient cliente = new(new ConnectionInfo("127.0.0.1", puerto, "ana", metodo) { Timeout = TimeSpan.FromSeconds(10) });
            Exception? capturada = null;
            try
            {
                await cliente.ConnectAsync(plazo.Token);
            }
            catch (Exception ex)
            {
                capturada = ex;
            }

            await servidor.WaitAsync(TimeSpan.FromSeconds(30));
            return capturada ?? throw new InvalidOperationException("Connect no falló contra el servidor que se despide.");
        }

        // El banner, la línea del cliente y un SSH_MSG_DISCONNECT sin cifrar (SSH_DISCONNECT_PROTOCOL_ERROR, la descripción, el
        // idioma vacío); después, lee hasta que el cliente cierra.
        private static async Task DespedirseAsync(TcpListener escucha, byte[] descripcion, CancellationToken token)
        {
            using TcpClient cliente = await escucha.AcceptTcpClientAsync(token);
            await using NetworkStream flujo = cliente.GetStream();
            await flujo.WriteAsync("SSH-2.0-OpenSSH_9.9\r\n"u8.ToArray(), token);
            byte[] unByte = new byte[1];
            int leidos;
            do
                leidos = await flujo.ReadAsync(unByte, token);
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
            await flujo.WriteAsync(paquete, token);
            byte[] resto = new byte[4096];
            try
            {
                do
                    leidos = await flujo.ReadAsync(resto, token);
                while (leidos > 0);
            }
            catch (IOException ex)
            {
                // Flujo normal: el cliente corta la conexión al recibir la despedida.
                DepuracionInterna.Escribir($"el cliente cerró: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
