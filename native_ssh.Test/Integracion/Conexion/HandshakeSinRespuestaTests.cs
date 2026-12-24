using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Conexion
{
    // Servidor que acepta la conexión y envía su identificación, pero no responde al intercambio de claves (congelado o
    // saturado tras el banner). SSH.NET 2026.0.0 solo atendía el token de ConnectAsync hasta el intercambio de versiones:
    // el intercambio de claves, la petición del servicio y la autenticación esperaban hasta ConnectionInfo.Timeout cada
    // uno, así que ni ssh_disconnect ni el límite de TimeoutConexion de SesionShell cortaban la conexión antes. Corregido
    // en externo/SSH.NET ("Observe the cancellation token of ConnectAsync during the handshake"): cancelar cierra el socket.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class HandshakeSinRespuestaTests
    {
        private static readonly TimeSpan Cancelacion = TimeSpan.FromSeconds(1);

        // Muy por encima de la cancelación: sin la corrección, ConnectAsync vuelve al vencer este plazo de SSH.NET.
        private static readonly TimeSpan TimeoutConexion = TimeSpan.FromSeconds(30);

        [Fact]
        public async Task ServidorQueNoRespondeTrasSuIdentificacion_LaCancelacionCortaElHandshakeAlMomento()
        {
            // Arrange
            using TcpListener servidor = PuertosPruebas.Ocupar(IPAddress.Loopback);
            int puerto = ((IPEndPoint)servidor.LocalEndpoint).Port;
            OpcionesNativeSsh opciones = new() { Contrasena = "sin-uso", TimeoutConexion = TimeoutConexion };
            string knownHosts = Path.Combine(Path.GetTempPath(), $"ns_known_hosts_{Guid.NewGuid():N}");
            using FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([knownHosts]), NullLogger<FabricaConexionSsh>.Instance);
            _ = DestinoSsh.TryParse($"{Environment.UserName}@127.0.0.1:{puerto}", "x", out DestinoSsh destino);
            // La cancelación empieza a contar con el intercambio de claves ya empezado, que es lo que se prueba: el servidor
            // manda su identificación y su KEXINIT, y se espera al KEXINIT del cliente (que lo manda al recibir el del servidor,
            // así que ya leyó todo lo que este le envió). Contando desde antes de conectar, con la carga de la suite vencía antes
            // de que la conexión llegara a aceptarse; contando desde la identificación, con carga el cliente aún no la había leído
            // y, al cerrar con datos sin leer, su sistema mandaba RST en lugar de FIN (la lectura de abajo fallaba con «Connection
            // reset by peer»), y la prueba no pasaba por el intercambio de claves.
            using CancellationTokenSource cancelacion = new();
            Task<IConexionSsh> conexion = fabrica.ConectarAsync(destino, cancelacion.Token);
            using Socket aceptada = await servidor.AcceptSocketAsync().WaitAsync(TimeSpan.FromSeconds(10));
            aceptada.ReceiveTimeout = 10_000;
            _ = aceptada.Send("SSH-2.0-OpenSSH_10.0\r\n"u8);
            _ = aceptada.Send(KexInitDelServidor());
            LeerHastaElKexInitDelCliente(aceptada);
            cancelacion.CancelAfter(Cancelacion);
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            Func<Task> conectar = () => conexion.WaitAsync(TimeoutConexion + TimeSpan.FromSeconds(10));

            // Assert: la cancelación (no el plazo de SSH.NET) termina la conexión, y el socket se cierra.
            _ = await conectar.Should().ThrowAsync<OperationCanceledException>();
            _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
            aceptada.ReceiveTimeout = 10_000;
            byte[] bloque = new byte[4096];
            int leidos;
            do
                leidos = aceptada.Receive(bloque);
            while (leidos > 0);
            _ = leidos.Should().Be(0);
        }

        // Lee la identificación del cliente y su KEXINIT detrás (el primer paquete, sin cifrar: su sexto byte es el tipo, 20).
        private static void LeerHastaElKexInitDelCliente(Socket socket)
        {
            List<byte> leido = [];
            byte[] bloque = new byte[4096];
            while (true)
            {
                int n = socket.Receive(bloque);
                if (n <= 0)
                    throw new InvalidOperationException("El cliente cerró antes de mandar su KEXINIT.");
                leido.AddRange(bloque.AsSpan(0, n).ToArray());
                int salto = leido.IndexOf((byte)'\n');
                if (salto >= 0 && leido.Count - salto - 1 >= 6 && leido[salto + 1 + 5] == 20)
                    return;
            }
        }

        // Un SSH_MSG_KEXINIT del servidor, con algoritmos que SSH.NET admite (sin cifrar: antes del primer NEWKEYS).
        private static byte[] KexInitDelServidor()
        {
            using MemoryStream carga = new();
            carga.WriteByte(20);
            carga.Write(new byte[16]);
            foreach (string lista in new[] { "curve25519-sha256", "ssh-ed25519", "aes128-ctr", "aes128-ctr", "hmac-sha2-256", "hmac-sha2-256", "none", "none", "", "" })
            {
                byte[] texto = Encoding.ASCII.GetBytes(lista);
                byte[] largo = new byte[4];
                BinaryPrimitives.WriteUInt32BigEndian(largo, (uint)texto.Length);
                carga.Write(largo);
                carga.Write(texto);
            }

            carga.WriteByte(0);
            carga.Write(new byte[4]);
            byte[] cuerpo = carga.ToArray();
            int relleno = 8 - ((5 + cuerpo.Length) % 8);
            if (relleno < 4)
                relleno += 8;
            byte[] paquete = new byte[4 + 1 + cuerpo.Length + relleno];
            BinaryPrimitives.WriteUInt32BigEndian(paquete, (uint)(1 + cuerpo.Length + relleno));
            paquete[4] = (byte)relleno;
            cuerpo.CopyTo(paquete, 5);
            return paquete;
        }
    }
}
