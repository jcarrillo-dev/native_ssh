using System.Collections.Concurrent;
using NativeSsh.Comun;
using NativeSsh.Sesion;

namespace NativeSsh.Benchmarks.Infraestructura
{
    public static class PeticionesDePrueba
    {
        private static readonly DestinoSsh Destino = CrearDestino();

        // Una petición en curso o, con fin, terminada en ese instante.
        public static Peticion Crear(RelojManual reloj, long? fin, Guid? grupo = null)
        {
            Peticion peticion = new(Destino, "ls", TimeSpan.FromSeconds(10), 1024, reloj) { Grupo = grupo };
            if (fin is not { } instante)
                return peticion;

            reloj.Ahora = instante;
            return peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, null) ? peticion : throw new InvalidOperationException("La petición ya estaba terminada.");
        }

        // n peticiones, una de cada cuatro en curso, con los fines en orden aleatorio pero repetible y sin empates.
        public static ConcurrentDictionary<string, Peticion> Registro(int n, int semilla)
        {
            RelojManual reloj = new();
            long[] fines = new long[n];
            for (int i = 0; i < n; i++)
                fines[i] = i + 1;

            new Random(semilla).Shuffle(fines);
            ConcurrentDictionary<string, Peticion> registro = new(StringComparer.Ordinal);
            for (int i = 0; i < n; i++)
            {
                Peticion peticion = Crear(reloj, i % 4 == 3 ? null : fines[i]);
                registro[peticion.IdTexto] = peticion;
            }

            return registro;
        }

        private static DestinoSsh CrearDestino() =>
            DestinoSsh.TryParse("ana@servidor", "x", out DestinoSsh destino) ? destino : throw new InvalidOperationException("Destino inválido.");
    }
}
