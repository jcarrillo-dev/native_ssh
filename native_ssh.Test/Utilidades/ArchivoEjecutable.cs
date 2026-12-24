using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;

namespace NativeSsh.Test.Utilidades
{
    // Un programa que la prueba escribe (o copia) y que después se ejecuta (un programa falso, un envoltorio, un script para el
    // servidor de pruebas): el archivo que se ejecuta lo escribe otro proceso (install, de coreutils), nunca el de pruebas. Lo
    // que escribió el proceso de pruebas se aparta con un rename (que no lo abre) y se borra. Si el archivo que se ejecuta lo
    // hubiera abierto para escribir el proceso de pruebas, un hijo que otro hilo lanzara a la vez heredaría ese descriptor hasta
    // su exec, y ejecutar el archivo en ese hueco da ETXTBSY («El fichero de texto está ocupado»): salió así una roja de
    // MotoresBusquedaTests con la suite completa. Medido con cuatro hilos lanzando procesos sin parar: escrito por el propio
    // proceso, de 199 a 232 ejecuciones de 3000 fallan así; escrito por install, ninguna. Sustituye a File.SetUnixFileMode tras
    // File.WriteAllText o File.Copy.
    [UnsupportedOSPlatform("windows")]
    public static class ArchivoEjecutable
    {
        public static void Reinstalar(string ruta, UnixFileMode modo)
        {
            string escrito = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(ruta))!, $".{Path.GetFileName(ruta)}.{Guid.NewGuid():N}.escrito");
            File.Move(ruta, escrito);
            try
            {
                ProcessStartInfo inicio = new("install", ["-m", Convert.ToString((int)modo, 8), "-T", "--", escrito, ruta])
                {
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                using Process install = Process.Start(inicio)!;
                string errores = install.StandardError.ReadToEnd();
                install.WaitForExit();
                if (install.ExitCode != 0)
                    throw new IOException(string.Create(CultureInfo.InvariantCulture, $"install de {escrito} a {ruta} salió con {install.ExitCode}: {errores}"));
            }
            finally
            {
                File.Delete(escrito);
            }
        }
    }
}
