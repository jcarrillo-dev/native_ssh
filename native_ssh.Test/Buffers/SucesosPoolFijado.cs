using System.Collections.Concurrent;
using NativeSsh.Buffers;

namespace NativeSsh.Test.Buffers
{
    // Lo que una operación hizo con el pool de arrays fijados, en el orden en que pasó: cada alquiler y cada devolución, por
    // referencia (PoolFijado.AlAlquilarPrueba y AlDevolverPrueba, en el flujo asíncrono de la operación y en los que nacen de él).
    // Un array que se alquila y se devuelve varias veces es correcto mientras alternen; dos devoluciones seguidas del mismo array
    // lo dejan dos veces en el pool, y un alquiler sin devolución es un array que nadie pone a cero.
    internal sealed class SucesosPoolFijado : IDisposable
    {
        private readonly ConcurrentQueue<(byte[] Array, bool IsAlquiler)> _sucesos = new();
        private readonly Action<byte[]>? _alquilerAnterior = PoolFijado.AlAlquilarPrueba.Value;
        private readonly Action<byte[]>? _devolucionAnterior = PoolFijado.AlDevolverPrueba.Value;
        private volatile bool _isActiva = true;

        // Empieza a anotar en el flujo actual (y en los que nazcan de él). Las tareas que sigan vivas al terminar no anotan nada
        // más: la caja se desactiva en Dispose.
        public SucesosPoolFijado()
        {
            PoolFijado.AlAlquilarPrueba.Value = array =>
            {
                if (_isActiva)
                    _sucesos.Enqueue((array, true));
            };
            PoolFijado.AlDevolverPrueba.Value = array =>
            {
                if (_isActiva)
                    _sucesos.Enqueue((array, false));
            };
        }

        public (byte[] Array, bool IsAlquiler)[] Vistos => [.. _sucesos];

        public void Dispose()
        {
            _isActiva = false;
            PoolFijado.AlAlquilarPrueba.Value = _alquilerAnterior;
            PoolFijado.AlDevolverPrueba.Value = _devolucionAnterior;
        }

        // Los arrays cuyo último suceso es un alquiler: nadie los devolvió.
        public static List<byte[]> SinDevolver((byte[] Array, bool IsAlquiler)[] sucesos)
        {
            Dictionary<byte[], bool> ultimo = new(ReferenceEqualityComparer.Instance);
            foreach ((byte[] array, bool isAlquiler) in sucesos)
                ultimo[array] = isAlquiler;
            List<byte[]> sinDevolver = [];
            foreach ((byte[] array, bool isAlquiler) in ultimo)
                if (isAlquiler)
                    sinDevolver.Add(array);
            return sinDevolver;
        }

        // Los arrays devueltos dos veces seguidas, sin un alquiler entre medias.
        public static List<byte[]> DevueltosDosVeces((byte[] Array, bool IsAlquiler)[] sucesos)
        {
            Dictionary<byte[], bool> ultimo = new(ReferenceEqualityComparer.Instance);
            List<byte[]> dobles = [];
            foreach ((byte[] array, bool isAlquiler) in sucesos)
            {
                if (!isAlquiler && ultimo.TryGetValue(array, out bool isAlquilerAnterior) && !isAlquilerAnterior)
                    dobles.Add(array);
                ultimo[array] = isAlquiler;
            }

            return dobles;
        }
    }
}
