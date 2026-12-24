using FluentAssertions;

namespace NativeSsh.Test.Utilidades
{
    // Ningún trozo de 4 caracteres del secreto en un texto que lleva también lo que no depende de la prueba, como la traza de
    // pila de una excepción, con las rutas del árbol en que se compiló: cada trozo sale en 'texto' como mucho tantas veces
    // como en 'control', el mismo texto hecho con lo del servidor sin el secreto. Mirar solo 'texto' hacía depender la prueba
    // de la ruta: compilado en una ruta con «argo», el trozo «argo» de un secreto «…Largo…» salía en la traza aunque el
    // secreto estuviera tapado.
    public static class TrozosSecreto
    {
        public static void NingunoDeMasQueEnElControl(string texto, string control, string secreto, string que)
        {
            for (int inicio = 0; inicio + 4 <= secreto.Length; inicio++)
            {
                string trozo = secreto[inicio..(inicio + 4)];
                _ = Veces(texto, trozo).Should().BeLessThanOrEqualTo(Veces(control, trozo), $"{que}: un trozo del secreto desde el carácter {inicio} ('{trozo}') sale más veces que sin el secreto: '{texto}'");
            }
        }

        // Un texto sin el secreto de su mismo largo, para el control: no comparte con él ningún trozo de 4 caracteres.
        public static string Neutro(string secreto) => new('~', secreto.Length);

        private static int Veces(string texto, string trozo)
        {
            int veces = 0;
            for (int i = texto.IndexOf(trozo, StringComparison.Ordinal); i >= 0; i = texto.IndexOf(trozo, i + 1, StringComparison.Ordinal))
                veces++;
            return veces;
        }
    }
}
