using System.Collections.Concurrent;
using BenchmarkDotNet.Attributes;
using NativeSsh.Benchmarks.Copias;
using NativeSsh.Benchmarks.Infraestructura;
using NativeSsh.Sesion;

namespace NativeSsh.Benchmarks
{
    // Elección de las 'exceso' peticiones terminadas más antiguas de RegistroPeticiones.Podar. Se mide solo la elección sobre un
    // ConcurrentDictionary con Peticion reales que no cambia (una de cada cuatro en curso, fines sin empates): Podar borra y una
    // iteración por poda mediría sobre todo el relleno. 65 es el caso real: con MaxPeticionesRetenidas=64, Registrar poda 1 cada vez.
    public class PodaPeticionesBenchmarks
    {
        public enum ExcesoEnum
        {
            Uno,
            Decimo,
            Mitad
        }

        private ConcurrentDictionary<string, Peticion> _registro = null!;
        private int _exceso;

        [Params(20, 65, 200, 2000)]
        public int Peticiones { get; set; }

        [ParamsAllValues]
        public ExcesoEnum Exceso { get; set; }

        [GlobalSetup]
        public void Preparar()
        {
            _registro = PeticionesDePrueba.Registro(Peticiones, 20261101);
            _exceso = Exceso switch
            {
                ExcesoEnum.Uno => 1,
                ExcesoEnum.Decimo => Math.Max(1, Peticiones / 10),
                ExcesoEnum.Mitad => Peticiones / 2,
                _ => throw new InvalidOperationException($"Exceso desconocido: {Exceso}.")
            };
        }

        [Benchmark(Baseline = true)]
        public int A_Actual()
        {
            Suma suma = default;
            PodaPeticionesVariantes.Actual(_registro, _exceso, ref suma);
            return suma.Total;
        }

        [Benchmark]
        public int A_ConDesempate()
        {
            Suma suma = default;
            PodaPeticionesVariantes.ActualConDesempate(_registro, _exceso, ref suma);
            return suma.Total;
        }

        [Benchmark]
        public int B_WhereDelay()
        {
            Suma suma = default;
            PodaPeticionesVariantes.WhereDelay(_registro, _exceso, ref suma);
            return suma.Total;
        }

        [Benchmark]
        public int C_MinimoKVeces()
        {
            Suma suma = default;
            PodaPeticionesVariantes.MinimoKVeces(_registro, _exceso, ref suma);
            return suma.Total;
        }

        [Benchmark]
        public int C_Monticulo()
        {
            Suma suma = default;
            PodaPeticionesVariantes.Monticulo(_registro, _exceso, ref suma);
            return suma.Total;
        }

        private struct Suma : IQuitador
        {
            public int Total;

            public void Quitar(string id) => Total += id.Length;
        }
    }
}
