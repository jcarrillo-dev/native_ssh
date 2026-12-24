namespace NativeSsh.Buffers
{
    // El turno entre quien escribe en un búfer y su dueño, que puede soltarlo desde otro hilo mientras se escribe: una
    // cancelación deja vivo el lector de un canal exec hasta que el servidor cierra el canal (SesionShell.EjecutarCanalExecAsync)
    // y quien llamó ya ha soltado lo que le dio para escribir. Entonces lo libera la escritura en curso, al acabar: el dueño no
    // espera, y las escrituras siguientes lanzan ObjectDisposedException sin tocar nada. Para un solo escritor.
    internal sealed class TurnoEscritura
    {
        private readonly Lock _candado = new();
        private bool _isEscribiendo;
        private bool _isSoltado;

        // Entra a escribir; ObjectDisposedException si el dueño ya lo soltó.
        public void Entrar(object dueno)
        {
            lock (_candado)
            {
                ObjectDisposedException.ThrowIf(_isSoltado, dueno);
                _isEscribiendo = true;
            }
        }

        // Sale de escribir: true si el dueño lo soltó mientras tanto, y entonces lo libera quien escribía.
        public bool Salir()
        {
            lock (_candado)
            {
                _isEscribiendo = false;
                return _isSoltado;
            }
        }

        // El dueño lo suelta: true si hay que liberarlo ya (nadie escribe); false si ya estaba suelto o lo liberará la escritura
        // en curso.
        public bool Soltar()
        {
            lock (_candado)
            {
                if (_isSoltado)
                    return false;

                _isSoltado = true;
                return !_isEscribiendo;
            }
        }
    }
}
