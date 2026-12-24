using System.Text;

namespace NativeSsh.Herramientas.Guide
{
    // Un tema de ssh_guide: su nombre, la línea de la lista y el texto entero (el archivo de la skill tal cual).
    internal sealed record TemaGuia(string Nombre, string Resumen, string Texto);

    // Los temas de ssh_guide. 'Todos' lo genera el build (TemasGuia.g.cs, desde skill/native-ssh/temas/*.md, ordenados por
    // nombre): la skill y ssh_guide tienen la misma fuente y no pueden divergir.
    internal static partial class TemasGuia
    {
        // Calculada al pedirla y no en un inicializador: el orden de los inicializadores estáticos entre archivos parciales no
        // está definido, y 'Todos' está en el otro (lo vieron las pruebas: Lista se construía con Todos aún a null).
        public static string Lista => field ??= ConstruirLista();

        public static TemaGuia? Buscar(string nombre)
        {
            foreach (TemaGuia tema in Todos)
                if (string.Equals(tema.Nombre, nombre, StringComparison.Ordinal))
                    return tema;
            return null;
        }

        private static string ConstruirLista()
        {
            StringBuilder lista = new("Temas de ssh_guide (pide uno con ssh_guide(tema)):\n");
            foreach (TemaGuia tema in Todos)
                _ = lista.Append("- ").Append(tema.Nombre).Append(": ").Append(tema.Resumen).Append('\n');
            return lista.ToString();
        }
    }
}
