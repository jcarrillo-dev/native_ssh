using BenchmarkDotNet.Attributes;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Benchmarks
{
    // El recorte de stdout de los canales exec hasta la marca de inicio (FiltroMarcaInicio), en el camino caliente de la bajada
    // por exec y de las lecturas: trozos de 32 KiB copiados a un destino, con el filtro y sin él (la línea base, lo de antes).
    // - TrasLaMarca: el caso de casi todos los trozos (la marca ya pasó: el filtro solo mira un booleano);
    // - PrimerTrozo: la marca al principio del primer trozo, como la escribe el programa;
    // - PrimerTrozoConPerfil: 200 bytes de un 'echo' del perfil delante de la marca;
    // - TrasLaMarcaBuscandoLaDeErrores: TrasLaMarca más la búsqueda de la marca de stderr con el nonce (la bajada);
    // - SinMarca: un trozo entero sin la marca (lo que se descarta de un shell de login que no arrancó el programa).
    [MemoryDiagnoser]
    public class FiltroMarcaInicioBenchmarks
    {
        private const int TamanoTrozo = 32 * 1024;
        private const string Nonce = "0123456789abcdef0123456789abcdef";

        private readonly byte[] _destino = new byte[TamanoTrozo];
        private byte[] _trozo = [];
        private byte[] _conMarca = [];
        private byte[] _conPerfil = [];
        private FiltroMarcaInicio _trasLaMarca;
        private BuscadorMarcaErrores _buscador = new("0123456789abcdef0123456789abcdef");

        [GlobalSetup]
        public void Preparar()
        {
            _trozo = new byte[TamanoTrozo];
            Random azar = new(20261020);
            azar.NextBytes(_trozo);
            for (int i = 0; i < _trozo.Length; i++)
                if (_trozo[i] == (byte)'_')
                    _trozo[i] = (byte)'-';

            _conMarca = new byte[TamanoTrozo];
            _trozo.CopyTo(_conMarca, 0);
            System.Text.Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaInicio(Nonce)).CopyTo(_conMarca, 0);

            _conPerfil = new byte[TamanoTrozo];
            _trozo.CopyTo(_conPerfil, 0);
            "Bienvenido al servidor de pruebas\n"u8.CopyTo(_conPerfil);
            System.Text.Encoding.ASCII.GetBytes(ConstructorComandoExec.LineaInicio(Nonce)).CopyTo(_conPerfil, 200);

            _buscador = new BuscadorMarcaErrores(Nonce);
            _trasLaMarca = default;
            _ = _trasLaMarca.Filtrar(_conMarca);
        }

        [Benchmark(Baseline = true)]
        public int SinFiltro()
        {
            _trozo.CopyTo(_destino, 0);
            return _trozo.Length;
        }

        [Benchmark]
        public int TrasLaMarca()
        {
            int desde = _trasLaMarca.Filtrar(_trozo);
            _trozo.AsSpan(desde).CopyTo(_destino);
            return _trozo.Length - desde;
        }

        // Lo mismo que TrasLaMarca más la búsqueda de la marca de stderr con el nonce (BuscadorMarcaErrores), lo que
        // la bajada hace con cada trozo.
        [Benchmark]
        public int TrasLaMarcaBuscandoLaDeErrores()
        {
            int desde = _trasLaMarca.Filtrar(_trozo);
            _buscador.Buscar(_trozo.AsSpan(desde));
            _trozo.AsSpan(desde).CopyTo(_destino);
            return _trozo.Length - desde;
        }

        [Benchmark]
        public int PrimerTrozo()
        {
            FiltroMarcaInicio filtro = default;
            int desde = filtro.Filtrar(_conMarca);
            _conMarca.AsSpan(desde).CopyTo(_destino);
            return _conMarca.Length - desde;
        }

        [Benchmark]
        public int PrimerTrozoConPerfil()
        {
            FiltroMarcaInicio filtro = default;
            int desde = filtro.Filtrar(_conPerfil);
            _conPerfil.AsSpan(desde).CopyTo(_destino);
            return _conPerfil.Length - desde;
        }

        [Benchmark]
        public int SinMarca()
        {
            FiltroMarcaInicio filtro = default;
            int desde = filtro.Filtrar(_trozo);
            _trozo.AsSpan(desde).CopyTo(_destino);
            return _trozo.Length - desde;
        }
    }
}
