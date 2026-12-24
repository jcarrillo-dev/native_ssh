using System.Runtime.InteropServices;

// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
namespace NativeSsh.Comun
{
    // Los demás Unix (macOS, FreeBSD…): el hilo de la cola escribe en el descriptor 2 con write(). No por la consola de .NET,
    // que escribe stdout y stderr bajo el mismo candado (con stderr lleno, las respuestas esperaban), ni por un FileStream, que
    // con stderr en un archivo escribiría con pwrite en su propia posición, encima de lo que otro escriba con la del descriptor.
    internal sealed partial class SalidaErrores
    {
        internal static SalidaErrores Crear() => new(EscribirEnElDescriptor);

        // La entrada entera (EscribirEntera), con write() en el descriptor 2.
        private static void EscribirEnElDescriptor(string texto) => EscribirEntera(Utf8SinMarca.GetBytes(texto), EscribirUnaVez);

        private static nint EscribirUnaVez(ReadOnlySpan<byte> bytes, out int errno)
        {
            nint n = Write(2, bytes, (nuint)bytes.Length);
            errno = n < 0 ? Marshal.GetLastPInvokeError() : 0;
            return n;
        }

        [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
        private static partial nint Write(int fd, ReadOnlySpan<byte> buffer, nuint count);
    }
}
