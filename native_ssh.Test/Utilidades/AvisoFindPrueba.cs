using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Utilidades
{
    // La respuesta de ssh_find o de ssh_list_dir sin la línea del aviso de find (código 1: algo de la ruta no se pudo recorrer),
    // para las pruebas que comparan la respuesta entera en un árbol donde find encuentra un directorio sin permiso o un bucle de
    // enlaces (/, /proc/self) que no es lo que miran: el resto se sigue comparando entero, y el aviso, si está, tiene que ser
    // una línea entera, con su principio y su cierre.
    internal static class AvisoFindPrueba
    {
        internal static string Quitar(string respuesta)
        {
            string inicio = "\n\n" + HerramientasSsh.InicioAvisoFind;
            int posicion = respuesta.IndexOf(inicio, StringComparison.Ordinal);
            if (posicion < 0)
                return respuesta;

            int fin = respuesta.IndexOf('\n', posicion + 2);
            string linea = fin < 0 ? respuesta[(posicion + 2)..] : respuesta[(posicion + 2)..fin];
            _ = linea.Should().EndWith("]", "el aviso de find es una línea entera");
            return fin < 0 ? respuesta[..posicion] : respuesta[..posicion] + respuesta[fin..];
        }
    }
}
