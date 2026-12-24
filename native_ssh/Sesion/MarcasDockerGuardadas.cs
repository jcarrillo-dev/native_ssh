namespace NativeSsh.Sesion
{
    // Lo que dijeron los dos grep de MarcasDocker (DeteccionesServidor) de un binario: 'si' o 'no' de cada marca, nunca 'error'.
    // Identidad: dispositivo, inodo, tamaño, mtime y ctime tal como los da stat (mtime lo puede devolver atrás cualquiera que
    // escriba en el archivo; ctime, no). Lo decide siempre el script del servidor, en su propio canal: solo se salta los grep si
    // su ruta real y su identidad son exactamente estas. Va ligado a la huella de la clave de host con que se comprobó.
    public sealed record MarcasDockerGuardadas(string RutaReal, string Identidad, string MarcaDocker, string MarcaPodman, string? HuellaHost);
}
