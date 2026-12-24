// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
namespace NativeSsh.Comun
{
    // Windows: el hilo de la cola escribe por el Console.Error que había (el de Arranque.PrepararSalidaDeErroresDelSistema:
    // UTF-8 si es una tubería o un archivo, el de .NET en una consola de verdad). Allí la consola no comparte candado entre stdout
    // y stderr: lo que hace falta es que quien registra no espere a que se lea.
    internal sealed partial class SalidaErrores
    {
        internal static SalidaErrores Crear()
        {
            TextWriter original = Console.Error;
            return new(texto =>
            {
                original.Write(texto);
                original.Flush();
            });
        }
    }
}
