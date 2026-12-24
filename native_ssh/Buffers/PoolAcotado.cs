using System.Buffers;

namespace NativeSsh.Buffers
{
    // La devolución al pool compartido de los búferes que dependen del tamaño de un mensaje. ArrayPool<T>.Shared guarda arrays de
    // hasta 1 GiB por núcleo y no los suelta sin presión de memoria: cada comando de 20 MiB dejaba tres arrays grandes vivos
    // (medido: 117 MiB por comando tras una recolección forzada). Por encima de MaxBytesEnPool el array se suelta al recolector,
    // ya a cero si así se pide.
    public static class PoolAcotado
    {
        public const int MaxBytesEnPool = 1024 * 1024;

        public static void Devolver<T>(T[] array, bool isACero = false)
        {
            if (array.Length * (long)System.Runtime.CompilerServices.Unsafe.SizeOf<T>() <= MaxBytesEnPool)
            {
                ArrayPool<T>.Shared.Return(array, isACero);
                return;
            }

            if (isACero)
                Array.Clear(array);
        }
    }
}
