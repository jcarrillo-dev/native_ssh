using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;
using Renci.SshNet.Common;

namespace NativeSsh.Test.Ssh
{
    // Al abrir una conexión SSH, FabricaConexionSsh retira los intercambios de claves con SHA-1 (incluido group1), los cifrados
    // CBC (incluidos 3des-cbc y aes*-cbc) y los MAC con SHA-1 (hmac-sha1 y hmac-sha1-etm@openssh.com) antes de enviar su
    // SSH_MSG_KEXINIT, manteniendo los algoritmos modernos (curve25519, ecdh-sha2, group14/16/18-sha2, chacha20-poly1305,
    // aes-gcm, aes-ctr y hmac-sha2). Tampoco ofrece compresión.
    [SupportedOSPlatform("linux")]
    public sealed class AlgoritmosSshDebilesTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_kex_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private static async Task<string[][]> LeerListasKexInitDelClienteAsync(TcpClient servidor, CancellationToken token)
        {
            NetworkStream flujo = servidor.GetStream();
            byte[] saludoServidor = "SSH-2.0-OpenSSH_9.9\r\n"u8.ToArray();
            await flujo.WriteAsync(saludoServidor, token);

            // Leer la línea de versión del cliente byte a byte hasta '\n' para no consumir el paquete binario que sigue.
            List<byte> linea = [];
            byte[] unByte = new byte[1];
            while (true)
            {
                int n = await flujo.ReadAsync(unByte, token);
                if (n == 0)
                    throw new EndOfStreamException("El cliente cerró antes de completar el saludo SSH.");
                linea.Add(unByte[0]);
                if (unByte[0] == (byte)'\n')
                {
                    string texto = Encoding.ASCII.GetString([.. linea]);
                    linea.Clear();
                    if (texto.StartsWith("SSH-2.0-", StringComparison.Ordinal))
                        break;
                }
            }

            byte[] cabecera = new byte[5];
            await flujo.ReadExactlyAsync(cabecera, token);
            int longitudPaquete = checked((int)BinaryPrimitives.ReadUInt32BigEndian(cabecera.AsSpan(0, 4)));
            int relleno = cabecera[4];
            byte[] resto = new byte[longitudPaquete - 1];
            await flujo.ReadExactlyAsync(resto, token);
            ReadOnlySpan<byte> carga = resto.AsSpan(0, resto.Length - relleno);
            _ = carga[0].Should().Be(20, "el primer paquete tras el saludo es SSH_MSG_KEXINIT");

            // RFC 4253 §7.1: tras el byte 20 y los 16 bytes de cookie vienen las 10 name-list del cliente.
            int pos = 17;
            string[][] listas = new string[10][];
            for (int i = 0; i < 10; i++)
            {
                int largo = checked((int)BinaryPrimitives.ReadUInt32BigEndian(carga.Slice(pos, 4)));
                pos += 4;
                string cruda = Encoding.ASCII.GetString(carga.Slice(pos, largo));
                pos += largo;
                listas[i] = cruda.Length == 0 ? [] : cruda.Split(',');
            }

            return listas;
        }

        // Lo que ofrece el cliente en su SSH_MSG_KEXINIT a un servidor que cierra al leerlo o que, con 'compresion', contesta con el suyo:
        // las mismas listas y, en las dos de compresión, solo esa. Con lo que acaba la conexión.
        private async Task<(string[][] Listas, Exception? Fallo)> OfrecerAsync(string? compresion = null)
        {
            string knownHosts = Path.Combine(_directorio, "known_hosts");
            File.WriteAllText(knownHosts, string.Empty);
            File.SetUnixFileMode(knownHosts, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using TcpListener escucha = PuertosPruebas.Ocupar(IPAddress.Loopback);
            int puerto = ((IPEndPoint)escucha.LocalEndpoint).Port;

            OpcionesNativeSsh opciones = new()
            {
                Contrasena = "clave-no-real-prueba",
                TimeoutConexion = TimeSpan.FromSeconds(5)
            };
            using FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([knownHosts]), NullLogger<FabricaConexionSsh>.Instance);
            _ = DestinoSsh.TryParse($"127.0.0.1:{puerto}", "ana", out DestinoSsh destino);
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));
            TaskCompletionSource terminado = new(TaskCreationOptions.RunContinuationsAsynchronously);

            Task<string[][]> servidorTask = Task.Run(async () =>
            {
                using TcpClient aceptado = await escucha.AcceptTcpClientAsync(cts.Token);
                string[][] listas = await LeerListasKexInitDelClienteAsync(aceptado, cts.Token);
                if (compresion is not null)
                {
                    await aceptado.GetStream().WriteAsync(KexInit([.. listas[..6], [compresion], [compresion], .. listas[8..]]), cts.Token);
                    // La conexión sigue abierta hasta que el cliente acaba: no es el cierre del servidor lo que lo decide.
                    await terminado.Task;
                }

                return listas;
            }, cts.Token);

            Exception? fallo = null;
            try
            {
                using NativeSsh.Sesion.IConexionSsh _ = await fabrica.ConectarAsync(destino, cts.Token);
            }
            catch (Exception ex)
            {
                fallo = ex;
            }

            terminado.SetResult();
            return (await servidorTask, fallo);
        }

        // El SSH_MSG_KEXINIT de un servidor (RFC 4253 §7.1), en un paquete sin cifrar.
        private static byte[] KexInit(string[][] listas)
        {
            List<byte> carga = [20, .. new byte[16]];
            byte[] numero = new byte[4];
            foreach (string[] lista in listas)
            {
                byte[] texto = Encoding.ASCII.GetBytes(string.Join(',', lista));
                BinaryPrimitives.WriteInt32BigEndian(numero, texto.Length);
                carga.AddRange(numero);
                carga.AddRange(texto);
            }

            carga.AddRange(new byte[5]);
            int relleno = 8 - ((carga.Count + 5) % 8) + 8;
            BinaryPrimitives.WriteInt32BigEndian(numero, carga.Count + 1 + relleno);
            return [.. numero, (byte)relleno, .. carga, .. new byte[relleno]];
        }

        [Fact]
        [Trait("Categoria", "Integracion")]
        [Trait("Categoria", "SoloLinux")]
        public async Task ConectarAsync_KexInitDelCliente_NoOfreceSha1NiCbcNi3Des()
        {
            // Act: el servidor de prueba cierra tras leer SSH_MSG_KEXINIT; lo que importa es lo ofrecido en ese paquete.
            (string[][] listas, _) = await OfrecerAsync();
            string[] kex = listas[0];
            string[] cifradosC2S = listas[2];
            string[] cifradosS2C = listas[3];
            string[] macsC2S = listas[4];
            string[] macsS2C = listas[5];

            // Assert
            _ = kex.Should().NotContain(["diffie-hellman-group1-sha1", "diffie-hellman-group14-sha1", "diffie-hellman-group-exchange-sha1"]);
            _ = kex.Should().NotContain(a => a.EndsWith("-sha1", StringComparison.Ordinal));
            _ = kex.Should().Contain(["curve25519-sha256", "diffie-hellman-group14-sha256"]);

            foreach (string[] cifrados in (string[][])[cifradosC2S, cifradosS2C])
            {
                _ = cifrados.Should().NotContain(["3des-cbc", "aes128-cbc", "aes192-cbc", "aes256-cbc"]);
                _ = cifrados.Should().NotContain(a => a.EndsWith("-cbc", StringComparison.Ordinal));
                _ = cifrados.Should().Contain(["chacha20-poly1305@openssh.com", "aes256-gcm@openssh.com", "aes256-ctr"]);
            }

            foreach (string[] macs in (string[][])[macsC2S, macsS2C])
            {
                _ = macs.Should().NotContain(["hmac-sha1", "hmac-sha1-etm@openssh.com"]);
                _ = macs.Should().NotContain(a => a.Contains("sha1", StringComparison.Ordinal));
                _ = macs.Should().Contain(["hmac-sha2-256-etm@openssh.com", "hmac-sha2-512-etm@openssh.com", "hmac-sha2-256", "hmac-sha2-512"]);
            }
        }

        // Con zlib, un paquete de 65 KB de un servidor hostil se hinchaba en memoria a 64 MiB. OpenSSH admite siempre «none».
        [Fact]
        [Trait("Categoria", "Integracion")]
        [Trait("Categoria", "SoloLinux")]
        public async Task ConectarAsync_KexInitDelCliente_NoOfreceCompresion()
        {
            // Act
            (string[][] listas, _) = await OfrecerAsync();

            // Assert
            _ = listas[6].Should().Equal("none");
            _ = listas[7].Should().Equal("none");
        }

        // Un servidor que exige compresión: el error de la negociación, que la nombra, y no una conexión a medias ni un plazo.
        [Fact]
        [Trait("Categoria", "Integracion")]
        [Trait("Categoria", "SoloLinux")]
        public async Task ConectarAsync_ServidorQueSoloAdmiteCompresion_FallaEnLaNegociacion()
        {
            // Act
            (_, Exception? fallo) = await OfrecerAsync("zlib@openssh.com");

            // Assert
            _ = fallo.Should().BeOfType<SshConnectionException>().Which.Message.Should().Be("No matching client compression algorithm (server offers zlib@openssh.com)");
        }
    }
}
