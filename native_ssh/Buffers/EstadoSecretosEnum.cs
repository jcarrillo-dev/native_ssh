namespace NativeSsh.Buffers
{
    // Lo que da una consulta de los secretos de una sesión (SecretosSesion.Buscar, LongitudPrefijoAlFinal), decidido en la
    // misma toma del candado que la búsqueda: Ninguno, no hay ninguno que buscar (nunca se registró uno, o salieron todos con
    // Quitar); Buscados, se buscaron los que hay; Liberados, la sesión se cerró (ssh_disconnect) después de tener alguno y ya
    // no se pueden buscar.
    public enum EstadoSecretosEnum
    {
        Ninguno,
        Buscados,
        Liberados
    }
}
