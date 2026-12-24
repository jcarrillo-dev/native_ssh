using System.Collections.Concurrent;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using JCarrillo.AOT.Core.Extensiones.ValueLINQ;
using JCarrillo.AOT.Core.Extensiones.ValueLINQ.Delay;
using JCarrillo.AOT.Core.ValueLINQ.Interfaces;
using NativeSsh.Protocolo;
using NativeSsh.Sesion;

namespace NativeSsh.Benchmarks.Copias
{
    // Lo que recibe cada petición elegida: el Quitar de RegistroPeticiones, igual en todas las variantes, queda fuera de la medida.
    public interface IQuitador
    {
        void Quitar(string id);
    }

    // Formas de elegir las 'exceso' peticiones terminadas más antiguas de RegistroPeticiones.Podar. Solo la elección: sin la
    // pasada de retención ni el Quitar real, que son iguales en todas.
    public static class PodaPeticionesVariantes
    {
        // Por fin y, a igual fin, por id: el orden determinista.
        public static int Comparar(Peticion a, Peticion b)
        {
            int porFin = a.FinTimestamp.CompareTo(b.FinTimestamp);
            return porFin != 0 ? porFin : a.Id.CompareTo(b.Id);
        }

        // 6a625e0, el antes literal de 6d5d403: List, copia a array y Take.
        public static void TakeLiteral<TQuitador>(ConcurrentDictionary<string, Peticion> peticiones, int exceso, ref TQuitador quitador)
            where TQuitador : struct, IQuitador
        {
            List<Peticion> finalizadas = [];
            foreach (Peticion peticion in peticiones.Values)
                if (peticion.IsFinalizada)
                    finalizadas.Add(peticion);

            finalizadas.Sort(static (a, b) => a.FinTimestamp.CompareTo(b.FinTimestamp));
            Peticion[] arrayFinalizadas = [.. finalizadas];
            foreach (Peticion peticion in arrayFinalizadas.ToValueQuery().Delay().Take(exceso))
                quitador.Quitar(peticion.IdTexto);
        }

        // La misma base que la cabeza (PooledListRef y Span.Sort) con la copia a array y Take: solo lo que quitó 6d5d403.
        public static void TakeConCopia<TQuitador>(ConcurrentDictionary<string, Peticion> peticiones, int exceso, ref TQuitador quitador)
            where TQuitador : struct, IQuitador
        {
            using PooledListRef<Peticion> finalizadas = new();
            foreach (Peticion peticion in peticiones.Values)
                if (peticion.IsFinalizada)
                    finalizadas.Add(peticion);

            finalizadas.Span.Sort(static (a, b) => a.FinTimestamp.CompareTo(b.FinTimestamp));
            Peticion[] arrayFinalizadas = finalizadas.Span.ToArray();
            foreach (Peticion peticion in arrayFinalizadas.ToValueQuery().Delay().Take(exceso))
                quitador.Quitar(peticion.IdTexto);
        }

        // Take sin copia: lo que sería volver a ValueLINQ Delay (la extensión local: la librería no trae Take).
        public static void TakeSinCopia<TQuitador>(ConcurrentDictionary<string, Peticion> peticiones, int exceso, ref TQuitador quitador)
            where TQuitador : struct, IQuitador
        {
            using PooledListRef<Peticion> finalizadas = new();
            foreach (Peticion peticion in peticiones.Values)
                if (peticion.IsFinalizada)
                    finalizadas.Add(peticion);

            finalizadas.Span.Sort(static (a, b) => a.FinTimestamp.CompareTo(b.FinTimestamp));
            foreach (ref readonly Peticion peticion in finalizadas.Span.ToValueDelayQuery().Take(exceso))
                quitador.Quitar(peticion.IdTexto);
        }

        // (a) La cabeza, tal cual: filtro, Span.Sort completo y for; a igual fin, el orden no está definido.
        public static void Actual<TQuitador>(ConcurrentDictionary<string, Peticion> peticiones, int exceso, ref TQuitador quitador)
            where TQuitador : struct, IQuitador
        {
            using PooledListRef<Peticion> finalizadas = new();
            foreach (Peticion peticion in peticiones.Values)
                if (peticion.IsFinalizada)
                    finalizadas.Add(peticion);

            finalizadas.Span.Sort(static (a, b) => a.FinTimestamp.CompareTo(b.FinTimestamp));
            int aQuitar = Math.Min(exceso, finalizadas.Tamaño);
            for (int i = 0; i < aQuitar; i++)
                quitador.Quitar(finalizadas[i].IdTexto);
        }

        // (a) con desempate por id.
        public static void ActualConDesempate<TQuitador>(ConcurrentDictionary<string, Peticion> peticiones, int exceso, ref TQuitador quitador)
            where TQuitador : struct, IQuitador
        {
            using PooledListRef<Peticion> finalizadas = new();
            foreach (Peticion peticion in peticiones.Values)
                if (peticion.IsFinalizada)
                    finalizadas.Add(peticion);

            finalizadas.Span.Sort(Comparar);
            int aQuitar = Math.Min(exceso, finalizadas.Tamaño);
            for (int i = 0; i < aQuitar; i++)
                quitador.Quitar(finalizadas[i].IdTexto);
        }

        // (b) Where de ValueLINQ Delay de la librería y Sort sobre el span. Delay no recorre un ICollection: necesita la copia a array.
        public static void WhereDelay<TQuitador>(ConcurrentDictionary<string, Peticion> peticiones, int exceso, ref TQuitador quitador)
            where TQuitador : struct, IQuitador
        {
            ICollection<Peticion> valores = peticiones.Values;
            Peticion[] copia = new Peticion[valores.Count];
            valores.CopyTo(copia, 0);
            using PooledListRef<Peticion> finalizadas = new();
            foreach (ref readonly Peticion peticion in copia.ToValueDelayQuery().Where(new EsFinalizada()))
                finalizadas.Add(peticion);

            finalizadas.Span.Sort(Comparar);
            int aQuitar = Math.Min(exceso, finalizadas.Tamaño);
            for (int i = 0; i < aQuitar; i++)
                quitador.Quitar(finalizadas[i].IdTexto);
        }

        // (c) Selección parcial: el mínimo k veces, sin ordenar el resto; O(n·k), una pasada con k=1.
        public static void MinimoKVeces<TQuitador>(ConcurrentDictionary<string, Peticion> peticiones, int exceso, ref TQuitador quitador)
            where TQuitador : struct, IQuitador
        {
            using PooledListRef<Peticion> finalizadas = new();
            foreach (Peticion peticion in peticiones.Values)
                if (peticion.IsFinalizada)
                    finalizadas.Add(peticion);

            Span<Peticion> resto = finalizadas.Span;
            int aQuitar = Math.Min(exceso, resto.Length);
            for (int i = 0; i < aQuitar; i++)
            {
                int minimo = i;
                for (int j = i + 1; j < resto.Length; j++)
                    if (Comparar(resto[j], resto[minimo]) < 0)
                        minimo = j;

                (resto[i], resto[minimo]) = (resto[minimo], resto[i]);
                quitador.Quitar(resto[i].IdTexto);
            }
        }

        // (c) Selección parcial: montículo de máximos de tamaño k; O(n·log k), y solo guarda k peticiones.
        public static void Monticulo<TQuitador>(ConcurrentDictionary<string, Peticion> peticiones, int exceso, ref TQuitador quitador)
            where TQuitador : struct, IQuitador
        {
            using PooledListRef<Peticion> elegidas = new();
            foreach (Peticion peticion in peticiones.Values)
                if (peticion.IsFinalizada)
                {
                    if (elegidas.Tamaño < exceso)
                    {
                        elegidas.Add(peticion);
                        Subir(elegidas.Span);
                    }
                    else if (exceso > 0 && Comparar(peticion, elegidas[0]) < 0)
                    {
                        elegidas.Span[0] = peticion;
                        Bajar(elegidas.Span);
                    }
                }

            for (int i = 0; i < elegidas.Tamaño; i++)
                quitador.Quitar(elegidas[i].IdTexto);
        }

        private static void Subir(Span<Peticion> monticulo)
        {
            int hijo = monticulo.Length - 1;
            while (hijo > 0)
            {
                int padre = (hijo - 1) / 2;
                if (Comparar(monticulo[hijo], monticulo[padre]) <= 0)
                    return;

                (monticulo[hijo], monticulo[padre]) = (monticulo[padre], monticulo[hijo]);
                hijo = padre;
            }
        }

        private static void Bajar(Span<Peticion> monticulo)
        {
            int padre = 0;
            while (true)
            {
                int mayor = padre;
                int izquierdo = (2 * padre) + 1;
                int derecho = izquierdo + 1;
                if (izquierdo < monticulo.Length && Comparar(monticulo[izquierdo], monticulo[mayor]) > 0)
                    mayor = izquierdo;

                if (derecho < monticulo.Length && Comparar(monticulo[derecho], monticulo[mayor]) > 0)
                    mayor = derecho;

                if (mayor == padre)
                    return;

                (monticulo[padre], monticulo[mayor]) = (monticulo[mayor], monticulo[padre]);
                padre = mayor;
            }
        }

        private readonly struct EsFinalizada : IWhereDelegado<Peticion>
        {
            public bool Ejecutar(Peticion objetoLista) => objetoLista.IsFinalizada;
        }
    }
}
