using Microsoft.Win32.SafeHandles;
using ModelContextProtocol.Protocol;

namespace NativeSsh.Transporte
{
    // El 'contenido' grande de UN ssh_write_file, volcado por el transporte (ContenidosEntrantes) a un archivo efímero de la
    // bandeja (BandejaLocal.CrearEfimero: sin nombre en Linux y Unix, DeleteOnClose en Windows), atado a su mensaje como el
    // secreto de ssh_input (SecretoRetenido): el id con que llegó, la marca que lo sustituye en el mensaje y el archivo.
    // - Lo toma una sola llamada (Tomar), la de su mensaje y su id; hasta entonces el transporte lo puede soltar (Dispose:
    //   respuesta a su id sin que nadie lo tomara, la petición HTTP ha terminado, el transporte se cierra). Lo tomado lo
    //   suelta el filtro de mensaje (FiltroContenidos) al terminar la llamada, también si la herramienta falla, se cancela o
    //   agota su plazo.
    // - Fallo cerrado: si no se pudo volcar entero (disco lleno, un escape no válido), lleva el Rechazo y ningún archivo; si se
    //   toma dos veces, con otro id o ya soltado, el que lo toma recibe un Rechazo. La herramienta nunca escribe nada con un
    //   Rechazo.
    public sealed class ContenidoVolcado : IDisposable
    {
        private readonly Lock _candado = new();
        private FileStream? _archivo;
        private bool _isTomado;

        internal ContenidoVolcado(RequestId? id, string marca, FileStream? archivo, long longitud, string? rechazo)
        {
            Id = id;
            Marca = marca;
            _archivo = archivo;
            Longitud = longitud;
            Rechazo = rechazo;
        }

        public RequestId? Id { get; }

        // El texto que sustituye al contenido en el mensaje ('contenido' llega a la herramienta con este valor).
        public string Marca { get; }

        // Los bytes del contenido decodificado (UTF-8), tal como están en el archivo.
        public long Longitud { get; }

        // Si no se puede usar: el error para el cliente (no se escribe nada).
        public string? Rechazo { get; private set; }

        // Un Rechazo que es de validación del argumento (un texto que no se puede decodificar): lo da FiltroRechazo con el
        // formato del validador.
        public bool IsRechazoDeValidacion { get; init; }

        // El archivo, para leerlo por su descriptor (RandomAccess); válido hasta Dispose.
        public SafeFileHandle Archivo => _archivo?.SafeFileHandle ?? throw new ObjectDisposedException(nameof(ContenidoVolcado));

        // Para la llamada 'id': él mismo, que pasa a ser de esa llamada; si ya se tomó, se soltó o el id no es el suyo, a partir
        // de aquí es un Rechazo (sin archivo).
        internal ContenidoVolcado Tomar(RequestId id)
        {
            lock (_candado)
            {
                if (_isTomado || Id is not { } propio || !propio.Equals(id))
                    SoltarConRechazo(ContenidosEntrantes.MensajeNoEsDeEstaLlamada);
                _isTomado = true;
                return this;
            }
        }

        // Si nadie lo ha tomado, lo suelta (el transporte, al responder a su id). Lo tomado lo suelta quien lo tomó.
        internal void SoltarSiNoTomado()
        {
            lock (_candado)
                if (!_isTomado)
                    SoltarConRechazo(ContenidosEntrantes.MensajeNoEsDeEstaLlamada);
        }

        public void Dispose()
        {
            lock (_candado)
                SoltarConRechazo(ContenidosEntrantes.MensajeNoEsDeEstaLlamada);
        }

        private void SoltarConRechazo(string mensaje)
        {
            if (_archivo is { } archivo)
            {
                _archivo = null;
                archivo.Dispose();
            }

            Rechazo ??= mensaje;
        }
    }
}
