using System.Collections.Concurrent;
using System.Net;
using NativeSsh.Comun;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Utilidades.Falsos
{
    // Decorador de una fábrica real que anota lo que sale hacia el servidor: cada canal exec (su comando y si llevaba
    // entrada), cada canal sftp que se pide y los bytes que se escriben en el shell. Con IsCanalesExecRechazados, los canales
    // exec se rechazan como un servidor con MaxSessions 1 y el shell ya abierto (CanalRechazadoException), sin abrirlos.
    public sealed class FabricaVigilada(IFabricaConexion interna) : IFabricaConexion
    {
        // Los bytes escritos en el shell y los canales sftp pedidos, con Interlocked (se suman desde varios hilos).
        private readonly long[] _cuentas = new long[2];

        public ConcurrentQueue<(string Comando, bool IsConEntrada)> Exec { get; } = new();

        public bool IsCanalesExecRechazados { get; set; }

        public long BytesShell => Interlocked.Read(ref _cuentas[0]);

        public long Sftp => Interlocked.Read(ref _cuentas[1]);

        public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
            new ConexionVigilada(await interna.ConectarAsync(destino, cancellationToken), this);

        private sealed class ConexionVigilada(IConexionSsh interna, FabricaVigilada fabrica) : IConexionSsh
        {
            public bool IsConectada => interna.IsConectada;
            public IPAddress? DireccionRemota => interna.DireccionRemota;
            public bool IsServidorWindows => interna.IsServidorWindows;
            public string? HuellaHost => interna.HuellaHost;
            public string? DescripcionSsh => interna.DescripcionSsh;

            public ICanalShell AbrirShell(bool isSinPerfil) => new CanalShellVigilado(interna.AbrirShell(isSinPerfil), fabrica);

            public Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
            {
                fabrica.Exec.Enqueue((comando, false));
                return fabrica.IsCanalesExecRechazados
                    ? throw new CanalRechazadoException("open failed: administratively prohibited (canal rechazado por la prueba)")
                    : interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);
            }

            public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
            {
                fabrica.Exec.Enqueue((comando, entrada is not null));
                return fabrica.IsCanalesExecRechazados
                    ? throw new CanalRechazadoException("open failed: administratively prohibited (canal rechazado por la prueba)")
                    : interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);
            }

            public ICanalSftp AbrirSftp()
            {
                _ = Interlocked.Increment(ref fabrica._cuentas[1]);
                return interna.AbrirSftp();
            }

            public void Dispose() => interna.Dispose();
        }

        private sealed class CanalShellVigilado(ICanalShell interno, FabricaVigilada fabrica) : ICanalShell
        {
            public int Leer(Span<byte> destino) => interno.Leer(destino);

            public void Escribir(ReadOnlySpan<byte> datos)
            {
                _ = Interlocked.Add(ref fabrica._cuentas[0], datos.Length);
                interno.Escribir(datos);
            }

            public void Dispose() => interno.Dispose();
        }
    }
}
