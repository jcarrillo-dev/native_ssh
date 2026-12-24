namespace NativeSsh.Sesion.Shell
{
    // El directorio de trabajo de una sesión en un momento (su versión y el directorio de C#), para las peticiones de una
    // misma llamada que dependen de él: todas corren en el que había cuando la llamada empezó, aunque otra llamada lo cambie
    // entre una y otra (SesionShell.Encolar). Solo vale en la sesión que la tomó: las versiones son de cada sesión, y una petición
    // con la instantánea de una sesión que ya no es la del destino se rechaza sin enviarla (GestorSesiones.Ejecutar).
    public sealed record InstantaneaDirectorio(SesionShell Sesion, long Version, string? Directorio);
}
