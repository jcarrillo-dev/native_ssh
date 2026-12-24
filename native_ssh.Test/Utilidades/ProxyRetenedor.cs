using System.Net;
using System.Net.Sockets;
using NativeSsh.Comun;

namespace NativeSsh.Test.Utilidades
{
    // Un proxy TCP de una conexión entre native_ssh y un servidor de pruebas: reenvía en los dos sentidos y, mientras retiene,
    // guarda lo que envía el cliente para soltarlo después en un solo envío. Así lo que el cliente manda en momentos distintos
    // le llega al servidor en una sola lectura (p. ej. el CLOSE de un canal y la apertura del siguiente).
    internal sealed class ProxyRetenedor : IAsyncDisposable
    {
        private readonly TcpListener _escucha = new(IPAddress.Loopback, 0);
        private readonly Lock _candado = new();
        private readonly MemoryStream _retenido = new();
        private readonly List<Socket> _sockets = [];
        private readonly Task _aceptar;
        private bool _isRetener;
        private Socket? _haciaServidor;

        public ProxyRetenedor(int puertoServidor)
        {
            _escucha.Start();
            Puerto = ((IPEndPoint)_escucha.LocalEndpoint).Port;
            _aceptar = AceptarAsync(puertoServidor);
        }

        public int Puerto { get; }

        // Bytes del cliente retenidos ahora.
        public int RetenidosCliente
        {
            get
            {
                lock (_candado)
                    return (int)_retenido.Length;
            }
        }

        public void RetenerCliente()
        {
            lock (_candado)
                _isRetener = true;
        }

        // Envía al servidor de una vez lo retenido y deja de retener.
        public void SoltarCliente()
        {
            lock (_candado)
            {
                _isRetener = false;
                if (_retenido.Length > 0)
                    _ = _haciaServidor!.Send(_retenido.GetBuffer().AsSpan(0, (int)_retenido.Length), SocketFlags.None);
                _retenido.SetLength(0);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _escucha.Stop();
            lock (_candado)
                foreach (Socket socket in _sockets)
                    socket.Dispose();
            try
            {
                await _aceptar.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or TimeoutException)
            {
                // Flujo normal: al cerrar los sockets, las bombas o la aceptación terminan con un error de socket.
                AnotarCierre(ex);
            }
        }

        private static void AnotarCierre(Exception ex) => DepuracionInterna.Escribir($"proxy de la prueba cerrado: {ex.GetType().Name}");

        private async Task AceptarAsync(int puertoServidor)
        {
            Socket cliente = await _escucha.AcceptSocketAsync();
            Socket servidor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            cliente.NoDelay = true;
            lock (_candado)
            {
                _sockets.Add(cliente);
                _sockets.Add(servidor);
                _haciaServidor = servidor;
            }

            await servidor.ConnectAsync(IPAddress.Loopback, puertoServidor);
            await Task.WhenAll(BombaAsync(cliente, servidor, isDelCliente: true), BombaAsync(servidor, cliente, isDelCliente: false));
        }

        private async Task BombaAsync(Socket de, Socket a, bool isDelCliente)
        {
            byte[] bufer = new byte[64 * 1024];
            try
            {
                while (true)
                {
                    int leidos = await de.ReceiveAsync(bufer, SocketFlags.None);
                    if (leidos == 0)
                    {
                        a.Shutdown(SocketShutdown.Send);
                        return;
                    }

                    lock (_candado)
                    {
                        if (isDelCliente && _isRetener)
                            _retenido.Write(bufer, 0, leidos);
                        else
                            _ = a.Send(bufer.AsSpan(0, leidos), SocketFlags.None);
                    }
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Flujo normal: el otro extremo cerró o se libera el proxy.
                AnotarCierre(ex);
            }
        }
    }
}
