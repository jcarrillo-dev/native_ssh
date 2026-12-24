using FluentAssertions;

namespace NativeSsh.Test.Utilidades
{
    // Los bucles de las pruebas que piden páginas mientras el producto diga que hay más: cada página que lo dice avanza, y el
    // bucle tiene un tope de vueltas. Sin esto, un paginador que no avanza (una regresión del paginador o de lo dado) colgaba la
    // prueba hasta el plazo de la pasada, y la traza de cada vuelta llenaba el log (se midieron 2,1 GB en 170 s); con ello, la
    // prueba falla en la primera página que no avanza, con su texto.
    public static class PaginasPrueba
    {
        // Más vueltas que páginas tiene cualquier salida de las pruebas que paginan así.
        public const int MaxVueltas = 10_000;

        // El siguiente punto de lectura, si avanza desde 'anterior'; si no, o si el bucle pasó del tope, la prueba falla aquí.
        public static long Avanza(long anterior, long siguiente, int vuelta)
        {
            _ = vuelta.Should().BeLessThan(MaxVueltas, "un bucle de páginas termina");
            _ = siguiente.Should().BeGreaterThan(anterior, "cada página que dice que hay más avanza");
            return siguiente;
        }
    }
}
