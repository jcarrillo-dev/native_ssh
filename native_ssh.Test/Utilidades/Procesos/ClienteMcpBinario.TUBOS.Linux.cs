using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Cuánto hay sin leer en el tubo de stdout o de stderr del binario y cuánto cabe, vistos desde el extremo de la prueba
    // (FIONREAD y F_GETPIPE_SZ, que en Linux da el tamaño del mismo tubo por cualquiera de sus dos extremos): para esperar por
    // condición a que el binario haya llenado el tubo y esté parado escribiendo en él. La capacidad no se supone: un tubo nuevo
    // puede tener 8 KiB en lugar de 64 si el usuario pasa de pipe-user-pages-soft (man 7 pipe).
    public sealed partial class ClienteMcpBinario
    {
        private const nuint Fionread = 0x541B;
        private const int FGetpipeSz = 1032;

        public (int Bytes, int Capacidad) TuboStdout() => Tubo(_proceso.StandardOutput.BaseStream);

        public (int Bytes, int Capacidad) TuboStderr() => Tubo(_proceso.StandardError.BaseStream);

        private static (int Bytes, int Capacidad) Tubo(Stream flujo)
        {
            PipeStream tubo = flujo as PipeStream ?? throw new InvalidOperationException($"El flujo redirigido no es un tubo: {flujo.GetType().Name}.");
            bool isTomado = false;
            try
            {
                tubo.SafePipeHandle.DangerousAddRef(ref isTomado);
                int fd = (int)tubo.SafePipeHandle.DangerousGetHandle();
                if (Ioctl(fd, Fionread, out int bytes) != 0)
                    throw new InvalidOperationException($"FIONREAD falló: errno {Marshal.GetLastPInvokeError()}.");
                int capacidad = Fcntl(fd, FGetpipeSz, 0);
                return capacidad < 0 ? throw new InvalidOperationException($"F_GETPIPE_SZ falló: errno {Marshal.GetLastPInvokeError()}.") : (bytes, capacidad);
            }
            finally
            {
                if (isTomado)
                    tubo.SafePipeHandle.DangerousRelease();
            }
        }

        [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
        private static partial int Ioctl(int fd, nuint peticion, out int valor);

        [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        private static partial int Fcntl(int fd, int orden, int argumento);
    }
}
