using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using NativeSsh.Comun;

namespace NativeSsh.Test.Utilidades
{
    // Un relevo TCP de una conexión entre native_ssh y un servidor de pruebas que hace de servidor lejano: lo que manda cada lado llega
    // al otro pasada Latencia, en su orden. No limita el caudal: lo que llega mientras tanto se pone detrás con su propia hora.
    internal sealed class RelevoLejano : IAsyncDisposable
    {
        private readonly TcpListener _escucha = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cierre = new();
        private readonly Task _relevar;
        private long _latencia;

        public RelevoLejano(int puertoServidor)
        {
            _escucha.Start();
            Puerto = ((IPEndPoint)_escucha.LocalEndpoint).Port;
            _relevar = RelevarAsync(puertoServidor);
        }

        public int Puerto { get; }

        // Lo que tarda en llegar cada envío, en cada sentido: la ida y vuelta es el doble. Se puede cambiar con la conexión abierta.
        public TimeSpan Latencia
        {
            get => new(Interlocked.Read(ref _latencia));
            set => _ = Interlocked.Exchange(ref _latencia, value.Ticks);
        }

        public async ValueTask DisposeAsync()
        {
            await _cierre.CancelAsync();
            _escucha.Stop();
            await _relevar.WaitAsync(TimeSpan.FromSeconds(5));
            _cierre.Dispose();
        }

        private async Task RelevarAsync(int puertoServidor)
        {
            try
            {
                using Socket cliente = await _escucha.AcceptSocketAsync(_cierre.Token);
                using Socket servidor = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                cliente.NoDelay = true;
                await servidor.ConnectAsync(IPAddress.Loopback, puertoServidor, _cierre.Token);
                await Task.WhenAll(SentidoAsync(cliente, servidor), SentidoAsync(servidor, cliente));
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                // Flujo normal: un extremo cerró o se libera el relevo.
                DepuracionInterna.Escribir($"relevo de la prueba cerrado: {ex.GetType().Name}");
            }
        }

        private async Task SentidoAsync(Socket de, Socket a)
        {
            Channel<(long Llega, byte[] Datos)> enCamino = Channel.CreateUnbounded<(long, byte[])>();
            await Task.WhenAll(RecibirAsync(de, enCamino.Writer), EntregarAsync(a, enCamino.Reader));
        }

        private async Task RecibirAsync(Socket de, ChannelWriter<(long Llega, byte[] Datos)> enCamino)
        {
            byte[] bufer = new byte[64 * 1024];
            try
            {
                while (await de.ReceiveAsync(bufer, SocketFlags.None, _cierre.Token) is > 0 and int leidos)
                    _ = enCamino.TryWrite((Stopwatch.GetTimestamp() + (long)(Latencia.TotalSeconds * Stopwatch.Frequency), bufer[..leidos]));
            }
            finally
            {
                enCamino.Complete();
            }
        }

        private async Task EntregarAsync(Socket a, ChannelReader<(long Llega, byte[] Datos)> enCamino)
        {
            await foreach ((long llega, byte[] datos) in enCamino.ReadAllAsync(_cierre.Token))
            {
                if (Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), llega) is { Ticks: > 0 } falta)
                    await Task.Delay(falta, _cierre.Token);
                _ = await a.SendAsync(datos, SocketFlags.None, _cierre.Token);
            }

            a.Shutdown(SocketShutdown.Send);
        }
    }
}
