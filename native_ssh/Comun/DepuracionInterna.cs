#if DEBUG_INTERNAL_LOG && !DEBUG
#error La traza interna (DEBUG_INTERNAL_LOG) no puede compilarse sin DEBUG: nunca en Release.
#endif

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace NativeSsh.Comun
{
    // Traza interna: la entrada de los métodos que pueden fallar con datos del servidor (con todos sus parámetros, para
    // poder replicar el caso y convertirlo en prueba) y la salida por un catch. Una sola línea, con el prefijo (para
    // filtrarlas), el archivo y la línea de la llamada, el método, la petición MCP y el destino en curso
    // (ContextoDepuracionInterna) y el mensaje escapado (FormatoDepuracionInterna). Sin
    // enmascarar secretos: solo se compila con DEBUG_INTERNAL_LOG (NativeSshTrazaInterna, por defecto en Debug y nunca en
    // Release), donde los secretos son inventados; sin ella la llamada desaparece con sus argumentos, y el trimming de AOT
    // quita el formato y el destino. Destino: DestinoDepuracionInterna (un archivo por proceso o stderr; nunca stdout, que es
    // el canal de MCP por stdio).
    internal static class DepuracionInterna
    {
        public const string Prefijo = "[DEBUG-INTERNAL]";

        // Si la traza se compiló (para las pruebas que la miran: sin ella no hay líneas que buscar).
#if DEBUG_INTERNAL_LOG
        internal static bool IsActiva => true;
#else
        internal static bool IsActiva => false;
#endif

        [Conditional("DEBUG_INTERNAL_LOG")]
        public static void Escribir(string mensaje, [CallerMemberName] string metodo = "", [CallerFilePath] string archivo = "", [CallerLineNumber] int linea = 0) =>
            DestinoDepuracionInterna.Escribir(FormatoDepuracionInterna.Linea(mensaje, metodo, archivo, linea, ContextoDepuracionInterna.Actual));
    }
}
