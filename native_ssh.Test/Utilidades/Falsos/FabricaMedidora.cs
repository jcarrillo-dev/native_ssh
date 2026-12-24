using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using NativeSsh.Comun;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Utilidades.Falsos
{
    // Decorador de una fábrica real: anota los bytes (stdout + stderr) que llegan por cada canal exec, sin las líneas de inicio y
    // de fin de stderr del programa (llevan el nonce de la llamada: no son salida del script).
    public sealed class FabricaMedidora(IFabricaConexion interna) : IFabricaConexion
    {
        public ConcurrentQueue<(string Comando, int Bytes)> Exec { get; } = new();

        public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
            new ConexionMedida(await interna.ConectarAsync(destino, cancellationToken), Exec);

        public int UltimosBytes(string fragmentoScript) =>
            Exec.Last(e => ScriptExec.Decodificar(e.Comando).Contains(fragmentoScript, StringComparison.Ordinal)).Bytes;

        private sealed class ConexionMedida(IConexionSsh interna, ConcurrentQueue<(string, int)> exec) : IConexionSsh
        {
            public bool IsConectada => interna.IsConectada;

            public IPAddress? DireccionRemota => interna.DireccionRemota;
            public bool IsServidorWindows => interna.IsServidorWindows;
            public string? HuellaHost => interna.HuellaHost;
            public string? DescripcionSsh => interna.DescripcionSsh;

            public ICanalShell AbrirShell(bool isSinPerfil) => interna.AbrirShell(isSinPerfil);

            public async Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken)
            {
                ResultadoCanalExec resultado = await interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken);
                int marca = 0;
                foreach (string linea in (string[])[ConstructorComandoExec.LineaErrores(ScriptExec.Nonce(comando)), ConstructorComandoExec.LineaFinErrores(ScriptExec.Nonce(comando))])
                    marca += resultado.Errores.Span.IndexOf(System.Text.Encoding.ASCII.GetBytes(linea)) >= 0 ? linea.Length : 0;
                exec.Enqueue((comando, resultado.Salida.Length + resultado.Errores.Length - marca));
                return resultado;
            }

            public Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken);

            public ICanalSftp AbrirSftp() => interna.AbrirSftp();

            public void Dispose() => interna.Dispose();
        }
    }
}
