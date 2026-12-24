namespace NativeSsh.Buffers
{
    // La limpieza que acaba de quitar caracteres de un texto del servidor antes de taparlo otra vez: ese tapado busca también la
    // forma de cada secreto sin lo que ella quita (SecretosSesion.Buscar). Ninguno: solo las formas de siempre.
    public enum QuitadoEnum
    {
        Ninguno,
        AlLimpiar,
        AlSanear
    }
}
