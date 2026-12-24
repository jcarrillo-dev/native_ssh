using System.Collections.Concurrent;
using System.Net;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Utilidades.Falsos
{
    // Envuelve la fábrica de verdad y anota cada resultado de canal exec que da (con su script), para mirar al acabar una
    // operación si quien lo recibió lo borró (ResultadoCanalExec.Borrar): sus flujos vacíos (devueltos al pool) y sus arrays
    // propios a cero. Mira el estado de cada resultado, no el pool: sirve también para lo que pasa en los hilos de la sesión que
    // no heredan el contexto de la prueba (el bucle del shell).
    public sealed class FabricaQueAnotaResultados(IFabricaConexion interna) : IFabricaConexion
    {
        private readonly ConcurrentQueue<(string Script, ResultadoCanalExec Resultado)> _resultados = new();

        public async Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
            new Conexion(await interna.ConectarAsync(destino, cancellationToken).ConfigureAwait(false), _resultados);

        // Los scripts de los resultados que siguen sin borrar y cuyo script contiene 'aguja'.
        public List<string> SinBorrar(string aguja)
        {
            List<string> sinBorrar = [];
            foreach ((string script, ResultadoCanalExec resultado) in _resultados)
                if (script.Contains(aguja, StringComparison.Ordinal) && !IsBorrado(resultado))
                    sinBorrar.Add(script);
            return sinBorrar;
        }

        // Cuántos resultados dio un script que contiene 'aguja' (para comprobar que la prueba llegó a él).
        public int Contar(string aguja)
        {
            int veces = 0;
            foreach ((string script, ResultadoCanalExec _) in _resultados)
                if (script.Contains(aguja, StringComparison.Ordinal))
                    veces++;
            return veces;
        }

        // Un adaptador sin flujos (los falsos de las pruebas) da arrays sueltos que la sesión apunta en una copia del resultado
        // (ConBuferes): los arrays de sus tramos, que son los mismos, se miran aquí apuntándolos igual.
        private static bool IsBorrado(ResultadoCanalExec resultado)
        {
            foreach (FlujoBorrable flujo in resultado.Flujos)
                if (flujo.Bufer.Length > 0)
                    return false;
            foreach (byte[] bufer in resultado.ConBuferes().Buferes)
                if (bufer.AsSpan().ContainsAnyExcept((byte)0))
                    return false;
            return true;
        }

        private sealed class Conexion(IConexionSsh interna, ConcurrentQueue<(string Script, ResultadoCanalExec Resultado)> resultados) : IConexionSsh
        {
            public bool IsConectada => interna.IsConectada;
            public IPAddress? DireccionRemota => interna.DireccionRemota;
            public bool IsServidorWindows => interna.IsServidorWindows;
            public string? HuellaHost => interna.HuellaHost;
            public string? DescripcionSsh => interna.DescripcionSsh;

            public ICanalShell AbrirShell(bool isSinPerfil) => interna.AbrirShell(isSinPerfil);

            public async Task<ResultadoCanalExec> EjecutarExecAsync(string comando, int maxBytesSalida, Action alConfirmarseApertura, CancellationToken cancellationToken) =>
                Anotar(comando, await interna.EjecutarExecAsync(comando, maxBytesSalida, alConfirmarseApertura, cancellationToken).ConfigureAwait(false));

            public async Task<ResultadoCanalExec> EjecutarExecConFlujoAsync(string comando, Stream? entrada, Stream? salida, int maxBytesErrores, Action<long> alAvanzar, Action alConfirmarseApertura, CancellationToken cancellationToken)
            {
                try
                {
                    return Anotar(comando, await interna.EjecutarExecConFlujoAsync(comando, entrada, salida, maxBytesErrores, alAvanzar, alConfirmarseApertura, cancellationToken).ConfigureAwait(false));
                }
                catch (EntradaSinLeerException ex)
                {
                    _ = Anotar(comando, ex.Resultado);
                    throw;
                }
            }

            public ICanalSftp AbrirSftp() => interna.AbrirSftp();

            public void Dispose() => interna.Dispose();

            private ResultadoCanalExec Anotar(string comando, ResultadoCanalExec resultado)
            {
                resultados.Enqueue((ScriptExec.Decodificar(comando), resultado));
                return resultado;
            }
        }
    }
}
