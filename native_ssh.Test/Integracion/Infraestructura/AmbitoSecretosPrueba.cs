using System.Runtime.CompilerServices;
using NativeSsh.Buffers;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // El ámbito de los secretos de cada prueba (SecretosVivos.CapturaAmbitoPrueba). La lista de los almacenes de secretos con
    // que se tapa el log es del proceso, y en el de pruebas corren muchas pruebas a la vez, cada una con sus sesiones: el log
    // de una se tapaba con los secretos de otra, la búsqueda pasaba por los ganchos de prueba (SecretosSesion.ConsultaPrueba)
    // de los almacenes de otra, y lo que una prueba no liberaba se quedaba en la lista para todas las demás (41.501 almacenes
    // tras CorteSinTrozoFuzzTests). El marco (MarcoConGuardianPty) abre un ámbito por prueba: el log de esa prueba ve sus
    // almacenes y los que no son de ninguna (los de un fixture), y al terminar se liberan los suyos que sigan en la lista.
    internal static class AmbitoSecretosPrueba
    {
        private static readonly AsyncLocal<object?> Actual = new();

        [ModuleInitializer]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "El ámbito tiene que estar puesto antes de que ninguna prueba cree un almacén de secretos.")]
        internal static void Instalar() => SecretosVivos.CapturaAmbitoPrueba = static () => Actual.Value;

        // Un ámbito nuevo para lo que corre desde aquí (el flujo de la prueba y lo que lance).
        internal static object Empezar() => Actual.Value = new object();

        // Sin ámbito para lo que corre desde aquí (como fuera de una prueba): solo para comprobar lo que ve una búsqueda sin él.
        internal static void Quitar() => Actual.Value = null;

        // Libera los almacenes de 'ambito' que siguen en la lista (los que la prueba no liberó). Devuelve cuántos.
        internal static int Cerrar(object ambito)
        {
            int liberados = 0;
            foreach (SecretosSesion almacen in SecretosVivos.Instantanea)
            {
                if (!ReferenceEquals(almacen.AmbitoPrueba, ambito))
                    continue;
                almacen.Liberar();
                liberados++;
            }

            return liberados;
        }
    }
}
