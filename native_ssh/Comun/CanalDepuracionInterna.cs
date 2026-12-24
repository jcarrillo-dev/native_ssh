using System.Text;

namespace NativeSsh.Comun
{
    // El destino de la traza interna (DestinoDepuracionInterna tiene uno por proceso) y su estado. Todo bajo un solo SpinLock:
    // la resolución perezosa del destino la primera vez (una sola apertura aunque varios hilos escriban a la vez), cada
    // escritura (una sola llamada por línea, con su salto) y el paso a stderr si una escritura falla (una sola vez: el aviso,
    // la línea que falló en stderr y el cierre del flujo que falló). La línea llega ya compuesta: dentro del candado solo se
    // abre (una vez) y se escribe. El SpinLock es un struct: campo no readonly, que nunca se copia.
    // La traza nunca rompe el programa: si el destino no se puede abrir o escribir, se sigue en stderr; si tampoco se puede
    // escribir en stderr, la línea se pierde.
    // abrir: el destino y si ya es stderr (sin variable, o con un archivo que no se pudo abrir); abrirStderr: stderr.
    internal sealed class CanalDepuracionInterna(Func<(Stream Flujo, bool IsStderr)> abrir, Func<Stream> abrirStderr)
    {
        private SpinLock _candado = new(enableThreadOwnerTracking: false);
        private Stream? _destino;
        private bool _isEnStderr;

        public void Escribir(string linea)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(linea + "\n");
            bool isTomado = false;
            try
            {
                _candado.Enter(ref isTomado);
                if (_destino is null)
                    (_destino, _isEnStderr) = abrir();
                if (EscribirEn(_destino, bytes, out string? error) || _isEnStderr)
                    return;

                Stream fallido = _destino;
                _destino = abrirStderr();
                _isEnStderr = true;
                _ = EscribirEn(_destino, Encoding.UTF8.GetBytes(FormatoDepuracionInterna.Linea($"no se pudo escribir la traza interna ({error}); sigue en stderr", nameof(Escribir), nameof(DestinoDepuracionInterna) + ".cs", 0) + "\n"), out _);
                _ = EscribirEn(_destino, bytes, out _);
                Cerrar(fallido);
            }
            finally
            {
                if (isTomado)
                    _candado.Exit();
            }
        }

        // Una línea entera en una sola escritura. false (con el motivo) si falla.
        private static bool EscribirEn(Stream destino, byte[] bytes, out string? error)
        {
            try
            {
                destino.Write(bytes);
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException or UnauthorizedAccessException)
            {
                // Flujo normal: la traza no puede romper el programa; quien llama pasa a stderr y lo dice.
                error = ex.Message;
                return false;
            }
        }

        private static void Cerrar(Stream flujo)
        {
            try
            {
                flujo.Dispose();
            }
            catch (IOException)
            {
                // Flujo normal: cerrar un archivo de la traza que ya falló puede fallar también; la traza no rompe nada.
            }
        }
    }
}
