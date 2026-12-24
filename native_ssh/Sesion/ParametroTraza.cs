namespace NativeSsh.Sesion
{
    // Un parámetro de un punto de control de la traza interna que puede medir megas (un comando con un contenido en base64, la
    // entrada de ssh_input): entero hasta MaxCaracteres; si pasa, su principio y su longitud total. Solo se evalúa como
    // argumento de DepuracionInterna.Escribir, que sin la traza desaparece con sus argumentos.
    internal static class ParametroTraza
    {
        private const int MaxCaracteres = 64 * 1024;

        public static string? Acotar(string? valor) =>
            valor is { Length: > MaxCaracteres } largo ? $"{largo[..MaxCaracteres]}…(cortado en la traza: {largo.Length} caracteres)" : valor;
    }
}
