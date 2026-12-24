using System.Collections.Concurrent;
using BenchmarkDotNet.Attributes;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using JCarrillo.AOT.Core.Extensiones.ValueLINQ;
using NativeSsh.Benchmarks.Copias;
using NativeSsh.Benchmarks.Infraestructura;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo;
using NativeSsh.Sesion;

namespace NativeSsh.Benchmarks
{
    // De Take a un bucle con contador (6d5d403), en los dos sitios que cambió. El antes es 6a625e0, no c79d300: c79d300 introdujo
    // el patrón, pero 6a625e0 es lo que aquel commit sustituyó, y el código de las dos líneas es el mismo.
    // - Poda_*: Podar sobre un registro fijo (PodaPeticionesBenchmarks), con todo el Sort común.
    // - Estado_*: las 20 primeras de un Peticion[] ya ordenado, como en ssh_status; la mitad con Grupo, cada una el suyo.
    //   El resumen va sin Codigo ni Recortar (privados, y comunes a las variantes). Estado_Actual es la cabeza: ya no hay break
    //   (recorre todas para las transferencias), agrupa por Grupo y usa PooledListRef.
    public class TakePeticionesBenchmarks
    {
        private const int MaxPeticionesEnEstado = 20;

        private ConcurrentDictionary<string, Peticion> _registro = null!;
        private Peticion[] _ordenadas = [];
        private int _exceso;

        [Params(20, 200, 2000)]
        public int Peticiones { get; set; }

        [GlobalSetup]
        public void Preparar()
        {
            _registro = PeticionesDePrueba.Registro(Peticiones, 20261101);
            _exceso = Peticiones / 2;
            RelojManual reloj = new();
            _ordenadas = new Peticion[Peticiones];
            for (int i = 0; i < Peticiones; i++)
                _ordenadas[i] = PeticionesDePrueba.Crear(reloj, i + 1, i % 2 == 0 ? Guid.NewGuid() : null);
        }

        [Benchmark(Baseline = true)]
        public int Poda_Bucle()
        {
            Suma suma = default;
            PodaPeticionesVariantes.Actual(_registro, _exceso, ref suma);
            return suma.Total;
        }

        [Benchmark]
        public int Poda_TakeLiteral()
        {
            Suma suma = default;
            PodaPeticionesVariantes.TakeLiteral(_registro, _exceso, ref suma);
            return suma.Total;
        }

        [Benchmark]
        public int Poda_TakeConCopia()
        {
            Suma suma = default;
            PodaPeticionesVariantes.TakeConCopia(_registro, _exceso, ref suma);
            return suma.Total;
        }

        [Benchmark]
        public int Poda_TakeSinCopia()
        {
            Suma suma = default;
            PodaPeticionesVariantes.TakeSinCopia(_registro, _exceso, ref suma);
            return suma.Total;
        }

        // 6a625e0: lista de candidatas, copia a array y Take; lista de resúmenes.
        [Benchmark]
        public int Estado_TakeLiteral()
        {
            List<Peticion> candidatas = [];
            foreach (Peticion p in _ordenadas)
                candidatas.Add(p);

            List<ResumenPeticion> peticiones = [];
            Peticion[] arrayPeticiones = [.. candidatas];
            foreach (Peticion p in arrayPeticiones.ToValueQuery().Delay().Take(MaxPeticionesEnEstado))
                peticiones.Add(Resumir(p));

            return peticiones.Count;
        }

        // 6d5d403: el bucle con contador y break.
        [Benchmark]
        public int Estado_Bucle6d5d403()
        {
            List<ResumenPeticion> peticiones = [];
            foreach (Peticion p in _ordenadas)
            {
                if (peticiones.Count == MaxPeticionesEnEstado)
                    break;

                peticiones.Add(Resumir(p));
            }

            return peticiones.Count;
        }

        // La cabeza (HerramientasSsh.ESTADO).
        [Benchmark]
        public int Estado_Actual()
        {
            using PooledListRef<ResumenPeticion> peticiones = new();
            using PooledListRef<int> transferencias = new();
            HashSet<Guid> grupos = [];
            foreach (Peticion p in _ordenadas)
            {
                if (p.Transferencia is not null && transferencias.Tamaño < MaxPeticionesEnEstado)
                    transferencias.Add(0);

                if (peticiones.Tamaño < MaxPeticionesEnEstado && (p.Grupo is not { } grupo || grupos.Add(grupo)))
                    peticiones.Add(Resumir(p));
            }

            return peticiones.Span.ToArray().Length;
        }

        private static ResumenPeticion Resumir(Peticion p) =>
            new(p.IdTexto, p.Destino.Clave, p.Estado, p.CodigoSalida, p.Descripcion, Math.Round(p.TiempoEjecucion.TotalSeconds, 1));

        private struct Suma : IQuitador
        {
            public int Total;

            public void Quitar(string id) => Total += id.Length;
        }
    }
}
