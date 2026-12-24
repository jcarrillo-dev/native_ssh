using System.Security.Cryptography;

namespace NativeSsh.Transporte
{
    // El 'texto' de un ssh_input con secreto=true, apartado por FiltroSecretos antes de que el SDK de MCP lo copie: los bytes
    // UTF-8 ya sin escapes, en un array propio fijado (el recolector no lo mueve, así que no deja copias al compactar). Viaja
    // en los Items del mensaje hasta la herramienta (HerramientasSsh.EnviarEntradaAsync); por eso es una clase y no un ref
    // struct, que no se puede guardar en un diccionario. Su vida la gobierna el try/finally del filtro, que lo pone a cero
    // cuando la llamada termina (también si la herramienta falla), no la herramienta.
    // La herramienta lo reclama (Reclamar) antes de leer nada de él; hasta entonces se puede anular (Anular: otra petición con
    // el mismo id llegó con esta en vuelo), y entonces la herramienta recibe el rechazo y no envía nada.
    public sealed class SecretoApartado
    {
        private const int Libre = 0;
        private const int Reclamado = 1;
        private const int Anulado = 2;

        private readonly byte[] _bytes;
        private readonly int _longitud;
        private readonly string? _rechazo;
        private int _estado;
        private string? _anulacion;

        internal SecretoApartado(byte[] bytes, int longitud, string? rechazo)
        {
            _bytes = bytes;
            _longitud = longitud;
            _rechazo = rechazo;
        }

        // Válido hasta que el filtro lo borra (al terminar la llamada).
        public ReadOnlySpan<byte> Bytes => _bytes.AsSpan(0, _longitud);

        // Si el texto no se pudo apartar (repetido o con escapes que no son UTF-16 válido) o se anuló antes de reclamarlo: el
        // error para el cliente, sin el texto; entonces no se envía nada.
        public string? Rechazo => _rechazo ?? (Volatile.Read(ref _estado) == Anulado ? Volatile.Read(ref _anulacion) : null);

        // La herramienta, antes de leer Bytes: null si puede usarlo (desde aquí ya no se anula) o el rechazo que debe dar.
        public string? Reclamar() =>
            _rechazo ?? (Interlocked.CompareExchange(ref _estado, Reclamado, Libre) == Libre ? null : Volatile.Read(ref _anulacion));

        // Si la herramienta aún no lo ha reclamado: a cero y, en su lugar, el rechazo 'mensaje'. Si ya lo reclamó (su texto
        // puede estar ya enviado, a su propio shell), no lo toca: lo pone a cero el filtro al terminar la llamada.
        internal void Anular(string mensaje)
        {
            Volatile.Write(ref _anulacion, mensaje);
            if (Interlocked.CompareExchange(ref _estado, Anulado, Libre) == Libre)
                Borrar();
        }

        internal void Borrar() => CryptographicOperations.ZeroMemory(_bytes);
    }
}
