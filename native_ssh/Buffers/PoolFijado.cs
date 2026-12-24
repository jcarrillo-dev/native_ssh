using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using NativeSsh.Comun;
using NativeSsh.Configuracion;

namespace NativeSsh.Buffers
{
    // Arrays fijados para lo que lleva contenido (la salida del terminal, el archivo que lee o escribe una herramienta,
    // secretos o entradas): el recolector no los mueve. Un array del ArrayPool compartido o un 'new byte[]' pequeño nace en
    // la generación 0 y, mientras es joven, una recolección que compacta lo cambia de sitio: la copia vieja se queda, con el
    // contenido, en la memoria que deja libre, aunque el array se ponga a cero después (medido con el escáner de memoria tras
    // ssh_replace_file_content: parte del archivo en base64 en 4 de 10 pasadas; con el proceso sin recolecciones, en 0 de 20).
    // Fijado no hay copia vieja: el único ejemplar es el que se pone a cero al devolverlo.
    // Se reutilizan, por tamaños potencia de dos y con un tope por tamaño, para no llenar el montón de objetos fijados, que
    // solo se recoge en las recolecciones completas. Por encima de MaxBytesEnPool el array se crea a medida y no se guarda.
    public static class PoolFijado
    {
        public const int MaxBytesEnPool = 1024 * 1024;

        private const int MinBytes = 1024;
        private const int MaxCaracteresEnPool = MaxBytesEnPool / sizeof(char);
        private const int MinCaracteres = MinBytes / sizeof(char);

        // Lo que se guarda como mucho de cada tamaño.
        private const int MaxBytesGuardadosPorTamano = 2 * 1024 * 1024;
        private const int MaxCaracteresGuardadosPorTamano = MaxBytesGuardadosPorTamano / sizeof(char);

        private static readonly ConcurrentQueue<byte[]>[] Libres = CrearColas<byte>(MaxBytesEnPool / MinBytes);
        private static readonly int[] Guardados = new int[Libres.Length];
        private static readonly ConcurrentQueue<char[]>[] LibresCaracteres = CrearColas<char>(MaxCaracteresEnPool / MinCaracteres);
        private static readonly int[] GuardadosCaracteres = new int[LibresCaracteres.Length];

        // Los arrays que están ahora en las colas, por referencia. Devolver uno que ya está en ellas (una devolución doble) lo
        // dejaba dos veces, y dos alquileres de cualquier sesión lo recibían a la vez: no se guarda otra vez y se registra como
        // error, con quién devuelve. Límite: solo se ve la devolución de un array que sigue en la cola; la de uno que otro ya
        // volvió a alquilar no se distingue de la suya. Esa la evita quien devuelve (FlujoBorrable, con su lector vivo).
        private static readonly ConcurrentDictionary<byte[], byte> EnCola = new(ReferenceEqualityComparer.Instance);
        private static readonly ConcurrentDictionary<char[], byte> EnColaCaracteres = new(ReferenceEqualityComparer.Instance);

        // Para las pruebas: recibe, en el flujo asíncrono que lo devuelve, cada array devuelto, ya a cero y antes de que nadie
        // más pueda alquilarlo (el pool lo comparten todos los hilos: después otro puede estar escribiendo en él).
        internal static readonly AsyncLocal<Action<byte[]>?> AlDevolverPrueba = new();
        internal static readonly AsyncLocal<Action<char[]>?> AlDevolverCaracteresPrueba = new();

        // Para las pruebas: recibe, en el flujo asíncrono que lo alquila, cada array de bytes que sale del pool (nuevo o reutilizado).
        internal static readonly AsyncLocal<Action<byte[]>?> AlAlquilarPrueba = new();

        // Donde se registran los errores del pool (Program lo fija al arrancar; sin él, solo la traza interna).
        internal static ILogger? Registro { get; set; }

        // Los arrays que creó este pool (todos fijados), por referencia y sin retenerlos, para que una prueba distinga uno de
        // ellos de un array normal: .NET no dice si un array está en el montón de objetos fijados, y a uno del montón de
        // objetos grandes GC.GetGeneration le da la misma generación (la más vieja) que a uno fijado.
        private static readonly ConditionalWeakTable<byte[], object> Creados = [];
        private static readonly ConditionalWeakTable<char[], object> CreadosCaracteres = [];
        private static readonly object Creado = new();

        // Para las pruebas: si el array lo creó este pool (y por tanto está fijado).
        internal static bool IsCreadoFijado(byte[] array) => Creados.TryGetValue(array, out _);

        internal static bool IsCreadoFijado(char[] array) => CreadosCaracteres.TryGetValue(array, out _);

        // Un array fijado, a cero, de al menos 'minimo' bytes.
        public static byte[] Alquilar(int minimo)
        {
            byte[] array = AlquilarSinAnotar(minimo);
            AlAlquilarPrueba.Value?.Invoke(array);
            return array;
        }

        private static byte[] AlquilarSinAnotar(int minimo)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(minimo);
            if (minimo > MaxBytesEnPool)
                return Nuevo(minimo, Creados);

            int indice = Indice(minimo, MinBytes);
            if (Libres[indice].TryDequeue(out byte[]? libre))
            {
                _ = Interlocked.Decrement(ref Guardados[indice]);
                _ = EnCola.TryRemove(libre, out _);
                return libre;
            }

            return Nuevo(MinBytes << indice, Creados);
        }

        // Entero a cero y, si es de un tamaño del pool y cabe, guardado para el siguiente alquiler. Solo arrays de Alquilar.
        public static void Devolver(byte[] array)
        {
            CryptographicOperations.ZeroMemory(array);
            AlDevolverPrueba.Value?.Invoke(array);
            if (array.Length is < MinBytes or > MaxBytesEnPool || !BitOperations.IsPow2(array.Length))
                return;

            if (!EnCola.TryAdd(array, 0))
            {
                AnotarDevolucionDoble(array.Length, "bytes");
                return;
            }

            int indice = Indice(array.Length, MinBytes);
            if (Interlocked.Increment(ref Guardados[indice]) * (long)array.Length > MaxBytesGuardadosPorTamano)
            {
                _ = Interlocked.Decrement(ref Guardados[indice]);
                _ = EnCola.TryRemove(array, out _);
                return;
            }

            Libres[indice].Enqueue(array);
        }

        // Un array fijado de caracteres, a cero, de al menos 'minimo' caracteres.
        public static char[] AlquilarCaracteres(int minimo)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(minimo);
            if (minimo > MaxCaracteresEnPool)
                return Nuevo(minimo, CreadosCaracteres);

            int indice = Indice(minimo, MinCaracteres);
            if (LibresCaracteres[indice].TryDequeue(out char[]? libre))
            {
                _ = Interlocked.Decrement(ref GuardadosCaracteres[indice]);
                _ = EnColaCaracteres.TryRemove(libre, out _);
                return libre;
            }

            return Nuevo(MinCaracteres << indice, CreadosCaracteres);
        }

        // Entero a cero y, si es de un tamaño del pool y cabe, guardado para el siguiente alquiler. Solo arrays de AlquilarCaracteres.
        public static void DevolverCaracteres(char[] array)
        {
            CryptographicOperations.ZeroMemory(MemoryMarshal.AsBytes(array.AsSpan()));
            AlDevolverCaracteresPrueba.Value?.Invoke(array);
            if (array.Length is < MinCaracteres or > MaxCaracteresEnPool || !BitOperations.IsPow2(array.Length))
                return;

            if (!EnColaCaracteres.TryAdd(array, 0))
            {
                AnotarDevolucionDoble(array.Length, "caracteres");
                return;
            }

            int indice = Indice(array.Length, MinCaracteres);
            if (Interlocked.Increment(ref GuardadosCaracteres[indice]) * (long)array.Length > MaxCaracteresGuardadosPorTamano)
            {
                _ = Interlocked.Decrement(ref GuardadosCaracteres[indice]);
                _ = EnColaCaracteres.TryRemove(array, out _);
                return;
            }

            LibresCaracteres[indice].Enqueue(array);
        }

        // Un fallo de native_ssh, no de los datos: el array ya está a cero y no se guarda otra vez. La pila dice quién lo devolvió.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void AnotarDevolucionDoble(int longitud, string unidad)
        {
            string pila = new StackTrace(1, fNeedFileInfo: false).ToString();
            DepuracionInterna.Escribir($"devolución doble de un array de {longitud} {unidad}: {pila}");
            Registro?.DevolucionDoblePoolFijado(longitud, unidad, pila);
        }

        private static T[] Nuevo<T>(int longitud, ConditionalWeakTable<T[], object> creados)
        {
            T[] array = GC.AllocateArray<T>(longitud, pinned: true);
            creados.Add(array, Creado);
            return array;
        }

        private static int Indice(int elementos, int minimo) => elementos <= minimo ? 0 : BitOperations.Log2((uint)(elementos - 1) / (uint)minimo) + 1;

        private static ConcurrentQueue<T[]>[] CrearColas<T>(int razon)
        {
            ConcurrentQueue<T[]>[] colas = new ConcurrentQueue<T[]>[BitOperations.Log2((uint)razon) + 1];
            for (int i = 0; i < colas.Length; i++)
                colas[i] = new ConcurrentQueue<T[]>();
            return colas;
        }
    }
}
