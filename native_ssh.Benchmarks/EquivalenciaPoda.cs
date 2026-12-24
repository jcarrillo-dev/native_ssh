using System.Collections.Concurrent;
using NativeSsh.Benchmarks.Copias;
using NativeSsh.Benchmarks.Infraestructura;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;

namespace NativeSsh.Benchmarks
{
    // --equivalencia-poda [ensayos] [semilla]: con datos aleatorios y empates forzados, las variantes con desempate por id quitan
    // exactamente las mismas peticiones. Controles: sin empates, RegistroPeticiones.Podar de verdad debe coincidir; con empates,
    // ese Podar y Actual (sin desempate) pueden no coincidir, y si nunca difieren, la prueba no estaría forzando empates.
    public static class EquivalenciaPoda
    {
        private delegate void Variante(ConcurrentDictionary<string, Peticion> peticiones, int exceso, ref Coleccion quitador);

        private static readonly (string Nombre, Variante Elegir)[] ConDesempate =
        [
            ("WhereDelay", PodaPeticionesVariantes.WhereDelay),
            ("MinimoKVeces", PodaPeticionesVariantes.MinimoKVeces),
            ("Monticulo", PodaPeticionesVariantes.Monticulo)
        ];

        public static int Ejecutar(int ensayos, int semilla)
        {
            Random azar = new(semilla);
            int distintas = 0;
            int conEmpates = 0;
            int actualDistinta = 0;
            int registroDistinta = 0;
            int sinEmpates = 0;
            int registroDistintaSinEmpates = 0;
            for (int ensayo = 0; ensayo < ensayos; ensayo++)
            {
                int n = azar.Next(0, 300);
                bool isConEmpates = azar.Next(2) == 0;
                int instantes = isConEmpates ? azar.Next(1, Math.Max(2, n / 4)) : int.MaxValue;
                int porcentajeEnCurso = azar.Next(0, 60);
                int exceso = azar.Next(4) == 0 ? 1 : azar.Next(0, n + 6);
                (ConcurrentDictionary<string, Peticion> registro, RegistroPeticiones real) = Crear(azar, n, instantes, porcentajeEnCurso, exceso);
                string[] esperadas = Elegidas(PodaPeticionesVariantes.ActualConDesempate, registro, exceso);
                foreach ((string nombre, Variante elegir) in ConDesempate)
                    if (!esperadas.AsSpan().SequenceEqual(Elegidas(elegir, registro, exceso)))
                    {
                        distintas++;
                        Console.WriteLine($"DISTINTA {nombre}: ensayo {ensayo}, n={n}, exceso={exceso}");
                    }

                bool isActualDistinta = !esperadas.AsSpan().SequenceEqual(Elegidas(PodaPeticionesVariantes.Actual, registro, exceso));
                real.Podar();
                bool isRealDistinta = !esperadas.AsSpan().SequenceEqual(QuitadasPor(real, registro));
                if (isConEmpates)
                {
                    conEmpates++;
                    actualDistinta += isActualDistinta ? 1 : 0;
                    registroDistinta += isRealDistinta ? 1 : 0;
                    continue;
                }

                sinEmpates++;
                registroDistintaSinEmpates += isRealDistinta || isActualDistinta ? 1 : 0;
            }

            Console.WriteLine($"ensayos={ensayos} semilla={semilla} variantes={ConDesempate.Length}+1");
            Console.WriteLine($"variantes con desempate distintas: {distintas}");
            Console.WriteLine($"sin empates ({sinEmpates} ensayos): Podar real o Actual distintos: {registroDistintaSinEmpates}");
            Console.WriteLine($"con empates ({conEmpates} ensayos), control: Actual distinta en {actualDistinta}, Podar real distinto en {registroDistinta}");
            return distintas == 0 && registroDistintaSinEmpates == 0 && actualDistinta > 0 ? 0 : 1;
        }

        // Las mismas peticiones en el diccionario y en un RegistroPeticiones real. Se registran todas en curso, para que Registrar no
        // pode nada, y se terminan después.
        private static (ConcurrentDictionary<string, Peticion>, RegistroPeticiones) Crear(Random azar, int n, int instantes, int porcentajeEnCurso, int exceso)
        {
            RelojManual reloj = new();
            RegistroPeticiones real = new(new OpcionesNativeSsh { MaxPeticionesRetenidas = Math.Max(0, n - exceso) }, reloj);
            ConcurrentDictionary<string, Peticion> registro = new(StringComparer.Ordinal);
            long[] fines = new long[n];
            for (int i = 0; i < n; i++)
                fines[i] = instantes == int.MaxValue ? i + 1 : azar.Next(1, instantes + 1);

            azar.Shuffle(fines);
            Peticion[] creadas = new Peticion[n];
            for (int i = 0; i < n; i++)
            {
                creadas[i] = PeticionesDePrueba.Crear(reloj, null);
                registro[creadas[i].IdTexto] = creadas[i];
                real.Registrar(creadas[i]);
            }

            for (int i = 0; i < n; i++)
                if (azar.Next(100) >= porcentajeEnCurso)
                    _ = TerminarEn(creadas[i], reloj, fines[i]);

            reloj.Ahora = n + 1;
            return (registro, real);
        }

        private static bool TerminarEn(Peticion peticion, RelojManual reloj, long fin)
        {
            reloj.Ahora = fin;
            return peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
        }

        private static string[] Elegidas(Variante elegir, ConcurrentDictionary<string, Peticion> registro, int exceso)
        {
            Coleccion coleccion = new([]);
            elegir(registro, exceso, ref coleccion);
            return Ordenadas(coleccion.Ids);
        }

        private static string[] QuitadasPor(RegistroPeticiones real, ConcurrentDictionary<string, Peticion> registro)
        {
            List<string> quitadas = [];
            foreach (string id in registro.Keys)
                if (real.Buscar(id) is null)
                    quitadas.Add(id);

            return Ordenadas(quitadas);
        }

        private static string[] Ordenadas(List<string> ids)
        {
            string[] ordenadas = [.. ids];
            Array.Sort(ordenadas, StringComparer.Ordinal);
            return ordenadas;
        }

        private readonly struct Coleccion(List<string> ids) : IQuitador
        {
            public List<string> Ids { get; } = ids;

            public void Quitar(string id) => Ids.Add(id);
        }
    }
}
