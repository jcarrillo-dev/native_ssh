using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Las clases de prueba que pueden arrancar un sshd con la vista del anfitrión (sin confinar): las que nombra la lista de
    // docs/pruebas.md («Ningún programa privilegiado del anfitrión»), la que sigue a «Piden la vista del anfitrión». El arnés
    // (SshdLocal, al arrancarlo) y la guarda de los lanzamientos de sshd (LanzamientosSshdTests, leyendo el código) usan esta
    // misma lista.
    internal static partial class VistaDelAnfitrion
    {
        private const string Inicio = "Piden la vista del anfitrión";

        // Lo que no es la prueba que lo pide, sino el arnés por el que pasa.
        private static readonly HashSet<Type> Arnes = [typeof(SshdLocal), typeof(SshdPropio), typeof(PuertosPruebas), typeof(VistaDelAnfitrion)];

        // docs/pruebas.md del repositorio (al lado de pruebas/).
        internal static string RutaPruebasMd() => Path.Combine(Path.GetDirectoryName(SshdLocal.BuscarDirectorioPruebas())!, "docs", "pruebas.md");

        // Las clases de los puntos de esa lista: los nombres entre comillas invertidas, en mayúsculas y minúsculas, que van
        // delante de los dos puntos de cada punto (detrás va el porqué).
        internal static IReadOnlySet<string> Documentadas(string rutaPruebasMd)
        {
            string[] lineas = File.ReadAllLines(rutaPruebasMd);
            int i = Array.FindIndex(lineas, l => l.Contains(Inicio, StringComparison.Ordinal));
            if (i < 0)
                throw new InvalidOperationException($"{rutaPruebasMd} no tiene la lista «{Inicio}…»: sin ella, ninguna prueba puede pedir la vista del anfitrión.");

            HashSet<string> clases = new(StringComparer.Ordinal);
            for (i++; i < lineas.Length && lineas[i].StartsWith("  - ", StringComparison.Ordinal); i++)
            {
                int dosPuntos = lineas[i].IndexOf(':', StringComparison.Ordinal);
                foreach (Match nombre in Nombre().Matches(dosPuntos < 0 ? lineas[i] : lineas[i][..dosPuntos]))
                    _ = clases.Add(nombre.Groups[1].Value);
            }
            return clases;
        }

        // La clase de prueba que pide el sshd: la primera de la pila que no es del arnés (de un tipo que genera el compilador, un
        // método asíncrono o una lambda, la clase que lo contiene), por su tipo: Exigir la compara con la lista por su tipo, no
        // por su nombre (IsPermitida). Null si no hay ninguna del espacio de nombres de las pruebas.
        internal static Type? ClaseQueLaPide()
        {
            foreach (StackFrame marco in new StackTrace().GetFrames())
            {
                Type? tipo = marco.GetMethod()?.DeclaringType;
                while (tipo is { DeclaringType: { } contenedora } && tipo.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
                    tipo = contenedora;
                if (tipo?.Namespace?.StartsWith("NativeSsh.Test", StringComparison.Ordinal) == true && !Arnes.Contains(tipo))
                    return tipo;
            }

            return null;
        }

        // Para SshdLocal: si la clase que pide la vista del anfitrión no está en la lista, la prueba falla antes de arrancar nada.
        internal static void Exigir()
        {
            Type? clase = ClaseQueLaPide();
            string ruta = RutaPruebasMd();
            IReadOnlySet<string> lista = Documentadas(ruta);
            if (clase is null || !IsPermitida(clase, lista, typeof(VistaDelAnfitrion).Assembly.GetTypes()))
                throw new InvalidOperationException($"Arnés de pruebas cerrado: {clase?.FullName ?? "(ninguna clase de prueba en la pila)"} pide un sshd con la vista del anfitrión (sin confinar) y no está en la lista de {ruta} ({string.Join(", ", lista.Order(StringComparer.Ordinal))}).");
        }

        // Si 'clase' es una de la lista: de primer nivel (una anidada que se llame como una de la lista no lo es), con un nombre
        // de la lista que no lleva ninguna otra de primer nivel de 'tipos' (los de las pruebas). La lista da nombres sin
        // espacio de nombres: con dos clases que se llamen igual, no se sabría cuál es la de la lista, y no vale ninguna.
        internal static bool IsPermitida(Type clase, IReadOnlySet<string> lista, IEnumerable<Type> tipos) =>
            clase.DeclaringType is null && lista.Contains(clase.Name) && tipos.Count(t => t.DeclaringType is null && t.Name == clase.Name) == 1;

        [GeneratedRegex(@"`([A-Z][a-z][A-Za-z0-9]*)`")]
        private static partial Regex Nombre();
    }
}
