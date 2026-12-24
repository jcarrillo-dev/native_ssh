using NativeSsh.Buffers;

namespace NativeSsh.Test.Buffers
{
    // Lo que una acción (síncrona o asíncrona) devuelve al pool de arrays fijados, visto en el momento de devolverlo: el pool
    // lo comparten todos los hilos y después otra prueba puede haber alquilado el array y escrito en él.
    // El gancho (PoolFijado.AlDevolverPrueba) es un AsyncLocal: lo heredan las tareas que la acción deje en marcha, que pueden
    // seguir devolviendo cosas cuando la captura ya terminó; eso no se anota (la captura se desactiva al terminar). Y no lo
    // ven los hilos que no heredan el contexto de la prueba, como el bucle de comandos de SesionShell (SuppressFlow) y el
    // lector del shell (Bombear, UnsafeStart): lo que se devuelve allí no aparece aquí. Para eso, el escáner de memoria o la
    // fábrica que anota los resultados de los canales (Utilidades/Falsos/FabricaQueAnotaResultados).
    internal static class DevolucionesPoolFijado
    {
        // «Fijado» es que el array lo creó PoolFijado (PoolFijado.IsCreadoFijado), no su generación: .NET no da una forma de saber
        // si un array está en el montón de objetos fijados, y a uno del montón de objetos grandes (un 'new byte[1 << 20]')
        // GC.GetGeneration le da la misma que a uno fijado, así que un array grande normal pasaba por fijado.

        // Ejecuta 'accion' en este flujo y da, de cada array de bytes que devolvió, su longitud y si llegó al pool a cero.
        public static List<(int Longitud, bool IsACero)> Capturar(Action accion)
        {
            List<(int Longitud, bool IsACero)> devueltos = [];
            Anotar(accion, array => (array.Length, !array.AsSpan().ContainsAnyExcept((byte)0)), devueltos);
            return devueltos;
        }

        // Como Capturar, indicando además si el array está en el montón de objetos fijados.
        public static List<(int Longitud, bool IsACero, bool IsFijado)> CapturarDetallado(Action accion)
        {
            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos = [];
            Anotar(accion, Detalle, devueltos);
            return devueltos;
        }

        // Igual que CapturarDetallado para acciones asíncronas cuyo finally puede ejecutarse en otro hilo.
        public static async Task<List<(int Longitud, bool IsACero, bool IsFijado)>> CapturarDetalladoAsync(Func<Task> accion)
        {
            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos = [];
            Lock candado = new();
            bool isActiva = true;
            PoolFijado.AlDevolverPrueba.Value = array =>
            {
                lock (candado)
                    if (isActiva)
                        devueltos.Add(Detalle(array));
            };
            try
            {
                await accion();
            }
            finally
            {
                lock (candado)
                    isActiva = false;
                PoolFijado.AlDevolverPrueba.Value = null;
            }

            return devueltos;
        }

        // Igual que CapturarDetallado para el pool fijado de caracteres (PoolFijado.AlquilarCaracteres/DevolverCaracteres).
        public static List<(int Longitud, bool IsACero, bool IsFijado)> CapturarCaracteresDetallado(Action accion)
        {
            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos = [];
            Lock candado = new();
            bool isActiva = true;
            PoolFijado.AlDevolverCaracteresPrueba.Value = array =>
            {
                lock (candado)
                    if (isActiva)
                        devueltos.Add((array.Length, !array.AsSpan().ContainsAnyExcept('\0'), PoolFijado.IsCreadoFijado(array)));
            };
            try
            {
                accion();
            }
            finally
            {
                lock (candado)
                    isActiva = false;
                PoolFijado.AlDevolverCaracteresPrueba.Value = null;
            }

            return devueltos;
        }

        private static (int Longitud, bool IsACero, bool IsFijado) Detalle(byte[] array) =>
            (array.Length, !array.AsSpan().ContainsAnyExcept((byte)0), PoolFijado.IsCreadoFijado(array));

        // Anota lo que se devuelve mientras dura 'accion'; al terminar, la captura deja de anotar aunque alguna tarea siga.
        private static void Anotar<T>(Action accion, Func<byte[], T> describir, List<T> devueltos)
        {
            Lock candado = new();
            bool isActiva = true;
            PoolFijado.AlDevolverPrueba.Value = array =>
            {
                lock (candado)
                    if (isActiva)
                        devueltos.Add(describir(array));
            };
            try
            {
                accion();
            }
            finally
            {
                lock (candado)
                    isActiva = false;
                PoolFijado.AlDevolverPrueba.Value = null;
            }
        }
    }
}
