// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
using System.Runtime.InteropServices;
using NativeSsh.Comun;

namespace NativeSsh.Seguridad
{
    // En Linux: prctl(PR_SET_DUMPABLE, 0) impide que otros procesos del mismo usuario abran /proc/<pid>/mem,
    // /proc/<pid>/environ, /proc/<pid>/maps o /proc/<pid>/fd (y se adjunten con ptrace), pasa los ficheros de /proc/<pid> a
    // root y desactiva los volcados de memoria. Solo las pruebas de escaneo lo omiten fijando VariablePermitirVolcadosPrueba
    // exactamente a "1" al lanzar el binario (y el servidor lo dice en su salida de errores): quien controla el entorno de
    // arranque ya controla el proceso.
    internal static partial class ProteccionMemoria
    {
        private const int OpcionDumpable = 4; // PR_SET_DUMPABLE
        private const nuint VolcadoDesactivado = 0; // SUID_DUMP_DISABLE

        private static partial string? DesactivarVolcadosDelSistema()
        {
            if (string.Equals(Environment.GetEnvironmentVariable(VariablePermitirVolcadosPrueba), "1", StringComparison.Ordinal))
                return AvisoInterruptorPruebas;

            if (Prctl(OpcionDumpable, VolcadoDesactivado, 0, 0, 0) == 0)
                return null;

            int error = Marshal.GetLastPInvokeError();
            DepuracionInterna.Escribir($"prctl(PR_SET_DUMPABLE, 0) falló (errno={error})");
            return AvisoSinProteccion(error);
        }

        [LibraryImport("libc", EntryPoint = "prctl", SetLastError = true)]
        private static partial int Prctl(int opcion, nuint arg2, nuint arg3, nuint arg4, nuint arg5);
    }
}
