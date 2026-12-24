using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Segunda barrera para que ninguna prueba toque el home real de quien las pasa: la primera es el home de prueba de cada
    // sshd local (sshd-local.sh y home-pruebas.c), que sshd-local.sh comprueba con una sesión antes de dar el sshd por
    // arrancado. Este guardián toma, al crear cada sshd local, la lista del primer nivel del home real y el tamaño y el
    // sha256 de su historial de bash, y al pararlo falla si cambiaron. Lo que puede saltarse la primera barrera es un proceso
    // que vacía su entorno (env -i: sin la biblioteca, '~' y HISTFILE vuelven al home real) o código de la propia prueba en
    // C#; los dos escriben nombres que elige la prueba, todos con el prefijo de la suite, o el historial. Por eso:
    // - el historial cuenta entero (tamaño y sha256; su contenido no se lee a ninguna salida): el shell de login del usuario
    //   no es bash, y si él usa un bash interactivo mientras corre la suite, el fallo lo dice y basta con repetir;
    // - del primer nivel solo cuentan los nombres que puede crear la suite (IsDeLaSuite): el usuario y sus programas pueden
    //   crear y borrar otros mientras tanto (temporales de su editor o de otras herramientas) y no deben romperla.
    // Vigila el $HOME del proceso y, si es otro, el home de la cuenta en passwd: las tandas corren con un HOME temporal
    // (env -i HOME=…), y lo que vuelve al home real sin la biblioteca (un 'env -i', '~usuario', un ssh que lo busca por
    // getpwuid) va al de passwd, no al $HOME (antes solo vigilaba el $HOME, que en esas tandas era el temporal).
    internal sealed class GuardianHomeReal
    {
        private readonly List<(string Directorio, string Historial, HashSet<string> Nombres, string Huella)> _homes = [];

        internal GuardianHomeReal(string directorio, string historial)
            : this([directorio]) => _homes[0] = (directorio, historial, _homes[0].Nombres, Huella(historial));

        // Cada directorio, con su .bash_history.
        internal GuardianHomeReal(IEnumerable<string> directorios)
        {
            foreach (string directorio in directorios)
            {
                string historial = Path.Combine(directorio, ".bash_history");
                _homes.Add((directorio, historial, Nombres(directorio), Huella(historial)));
            }
        }

        // Los homes que vigila.
        internal IReadOnlyList<string> Directorios => _homes.ConvertAll(h => h.Directorio);

        // El home del usuario que pasa las pruebas: su $HOME y el de su cuenta en passwd.
        internal static GuardianHomeReal DelUsuario() => new(HomesDelUsuario());

        // $HOME y, si es otro, el home de la cuenta en passwd ('getent passwd <uid>', que consulta también LDAP o SSSD), sin
        // repetir. Sin getent (o si no da el home), solo $HOME: se dice en la salida de error, no se calla.
        internal static List<string> HomesDelUsuario()
        {
            List<string> homes = [Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)];
            if (HomeDePasswd() is { } passwd && !homes.Contains(passwd))
                homes.Add(passwd);
            return homes;
        }

        private static string? HomeDePasswd()
        {
            if (!OperatingSystem.IsLinux())
                return null;

            string uid = Ejecutar("/usr/bin/id", "-u").Trim();
            string[] campos = Ejecutar("/usr/bin/getent", "passwd", uid).Trim().Split(':');
            if (campos.Length >= 7 && campos[5].StartsWith('/'))
                return campos[5];

            Console.Error.WriteLine($"Guardián del home real: no se pudo leer el home de passwd del uid {uid}; solo se vigila $HOME.");
            return null;
        }

        private static string Ejecutar(string programa, params string[] argumentos)
        {
            ProcessStartInfo inicio = new(programa, argumentos) { RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.Environment.Clear();
            inicio.Environment["PATH"] = "/usr/bin:/bin";
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = proceso.StandardOutput.ReadToEnd();
            proceso.WaitForExit();
            _ = errores.Result;
            return proceso.ExitCode == 0 ? salida : string.Empty;
        }

        // Los nombres que puede dejar la suite en un home: los de sus pruebas llevan el prefijo «ns_» (o «ns-»), los
        // temporales del producto empiezan por «.ns_» o llevan el nombre del archivo que escriben, y una subida a medias
        // termina en «.parcial». También los del historial de bash (el archivo y su temporal al guardarlo).
        internal static bool IsDeLaSuite(string nombre)
        {
            string minusculas = nombre.ToLowerInvariant();
            return minusculas.Contains("ns_", StringComparison.Ordinal)
                || minusculas.StartsWith("ns-", StringComparison.Ordinal)
                || minusculas.Contains("native", StringComparison.Ordinal)
                || minusculas.EndsWith(".parcial", StringComparison.Ordinal)
                || minusculas.StartsWith(".bash_history", StringComparison.Ordinal);
        }

        // null si nada de lo que vigila cambió; si no, qué cambió (nombres y tamaños, nunca el contenido del historial).
        internal string? Cambios()
        {
            List<string> partes = [];
            foreach ((string directorio, string historial, HashSet<string> nombres, string huellaAntes) in _homes)
            {
                HashSet<string> ahora = Nombres(directorio);
                List<string> nuevos = Diferencia(ahora, nombres);
                List<string> quitados = Diferencia(nombres, ahora);
                string huella = Huella(historial);
                if (nuevos.Count > 0)
                    partes.Add($"nuevos en {directorio}: {string.Join(", ", nuevos)}");
                if (quitados.Count > 0)
                    partes.Add($"desaparecidos de {directorio}: {string.Join(", ", quitados)}");
                if (!string.Equals(huella, huellaAntes, StringComparison.Ordinal))
                    partes.Add($"{historial} cambió (antes {huellaAntes}; ahora {huella})");
            }

            return partes.Count == 0 ? null : string.Join("; ", partes);
        }

        internal void Comprobar()
        {
            if (Cambios() is { } cambios)
                throw new InvalidOperationException($"El home real de quien pasa las pruebas cambió mientras corría un sshd local de pruebas: {cambios}. Ninguna prueba debe escribir ahí; si fuiste tú (p. ej. un bash interactivo propio mientras corría la suite), repite la suite.");
        }

        // Los de 'unos' que no están en 'otros' y puede haber dejado la suite, ordenados.
        private static List<string> Diferencia(HashSet<string> unos, HashSet<string> otros)
        {
            List<string> distintos = [];
            foreach (string nombre in unos)
                if (!otros.Contains(nombre) && IsDeLaSuite(nombre))
                    distintos.Add(nombre);
            distintos.Sort(StringComparer.Ordinal);
            return distintos;
        }

        private static HashSet<string> Nombres(string directorio)
        {
            HashSet<string> nombres = new(StringComparer.Ordinal);
            foreach (string ruta in Directory.EnumerateFileSystemEntries(directorio))
                _ = nombres.Add(Path.GetFileName(ruta));
            return nombres;
        }

        // Tamaño y sha256 del archivo, o que no existe.
        private static string Huella(string ruta)
        {
            if (!File.Exists(ruta))
                return "no existe";

            using FileStream flujo = new(ruta, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            string hash = Convert.ToHexStringLower(SHA256.HashData(flujo));
            return $"{flujo.Length.ToString(CultureInfo.InvariantCulture)} bytes, sha256 {hash}";
        }
    }
}
