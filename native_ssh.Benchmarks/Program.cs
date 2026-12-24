using System.Globalization;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Running;
using NativeSsh.Benchmarks.Infraestructura;

namespace NativeSsh.Benchmarks
{
    public class Program
    {
        // --perfil-gc: perfil de GC con EventPipe (ConfiguracionPerfilGc) en lugar de la configuración normal.
        // --equivalencia-poda [ensayos] [semilla]: la prueba de EquivalenciaPoda, sin benchmarks.
        public static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--equivalencia-poda")
                return EquivalenciaPoda.Ejecutar(args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 20000, args.Length > 2 ? int.Parse(args[2], CultureInfo.InvariantCulture) : 20261101);

            bool isPerfilGc = Array.IndexOf(args, "--perfil-gc") >= 0;
            string[] resto = isPerfilGc ? Array.FindAll(args, a => a != "--perfil-gc") : args;
            ManualConfig configuracion = isPerfilGc ? new ConfiguracionPerfilGc() : new ConfiguracionBenchmarks();
            _ = BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(resto, configuracion);
            return 0;
        }
    }
}
