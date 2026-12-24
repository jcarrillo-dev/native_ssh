using ModelContextProtocol.Protocol;

namespace NativeSsh.Transporte
{
    // Lo apartado de UN mensaje en el transporte (SecretosEntrantes), atado a ese mensaje: el id con que llegó y su apartado.
    // Lo toma una sola llamada (Tomar); hasta entonces el transporte lo puede convertir en un rechazo (Rechazar: id repetido
    // en vuelo, respuesta a su id sin que nadie lo tomara, o la petición HTTP ha terminado), que pone el secreto a cero.
    // Después de tomarlo, su vida la gobierna el filtro (FiltroSecretos), que lo pone a cero al terminar la llamada.
    public sealed class SecretoRetenido
    {
        private readonly Lock _candado = new();
        private SecretoApartado _apartado;
        private bool _isTomado;

        internal SecretoRetenido(RequestId? id, SecretoApartado apartado)
        {
            Id = id;
            _apartado = apartado;
        }

        public RequestId? Id { get; }

        internal bool IsTomado
        {
            get
            {
                lock (_candado)
                    return _isTomado;
            }
        }

        // Para la llamada 'id': el apartado, o un rechazo si ya se tomó, si se convirtió en rechazo o si 'id' no es el suyo.
        internal SecretoApartado Tomar(RequestId id)
        {
            lock (_candado)
            {
                if (_isTomado || Id is not { } propio || !propio.Equals(id))
                {
                    _apartado.Borrar();
                    _apartado = new SecretoApartado([], 0, SecretosEntrantes.MensajeNoEsDeEstaLlamada);
                }

                _isTomado = true;
                return _apartado;
            }
        }

        // Otra petición con el mismo id llegó con esta en vuelo: el rechazo 'mensaje', se haya tomado o no, mientras la
        // herramienta no haya reclamado el texto (SecretoApartado.Anular).
        internal void Anular(string mensaje)
        {
            lock (_candado)
            {
                if (_isTomado)
                    _apartado.Anular(mensaje);
                else
                {
                    _apartado.Borrar();
                    if (_apartado.Rechazo is null)
                        _apartado = new SecretoApartado([], 0, mensaje);
                }
            }
        }

        // Si nadie lo ha tomado: a cero y, en su lugar, el rechazo 'mensaje' (lo que lo tome después no envía nada). Si ya se
        // tomó, no lo toca: lo pone a cero el filtro al terminar la llamada.
        internal void Rechazar(string mensaje)
        {
            lock (_candado)
            {
                if (_isTomado)
                    return;
                _apartado.Borrar();
                if (_apartado.Rechazo is null)
                    _apartado = new SecretoApartado([], 0, mensaje);
            }
        }
    }
}
