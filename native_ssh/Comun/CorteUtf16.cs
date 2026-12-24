namespace NativeSsh.Comun
{
    // Un corte de un texto por su índice UTF-16 que no deja medio par sustituto (un carácter fuera del plano básico, como un
    // emoji): una mitad suelta no es texto válido, y al escribir la respuesta sale como U+FFFD.
    internal static class CorteUtf16
    {
        // 'corte', o delante del par que partiría; con 'isAlFinal' (un corte que se queda con lo de detrás), detrás de él.
        internal static int SinPartirPar(string texto, int corte, bool isAlFinal = false) =>
            corte > 0 && corte < texto.Length && char.IsHighSurrogate(texto[corte - 1]) && char.IsLowSurrogate(texto[corte])
                ? (isAlFinal ? corte + 1 : corte - 1)
                : corte;
    }
}
