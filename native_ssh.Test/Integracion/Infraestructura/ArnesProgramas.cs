using System.Runtime.CompilerServices;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Los programas que el producto busca por su ruta medida al abrir el shell (RutasShell) y que no puede alcanzar ninguna
    // prueba contra un shell de esta máquina: sudo, que es privilegiado y deja rastro en el anfitrión (la suite lanzó el
    // /usr/bin/sudo real y dejó bloqueos de pam_faillock en la cuenta de quien la pasaba). Cerrado por defecto: toda sesión
    // de las pruebas busca sudo solo en un directorio de stubs bajo Raiz (el común, ProgramasPruebaPorDefecto, o el de la
    // prueba, Para); solo las de un contenedor (ServidorAjeno) lo buscan donde siempre. Y si aun así una sesión que no es de
    // un contenedor mide sudo fuera de Raiz (p. ej. si el producto dejara de hacer caso al gancho), el shell no abre: falla
    // la prueba antes de enviar nada (Comprobar). Los ganchos son internos del producto (InternalsVisibleTo), no entorno ni
    // configuración.
    internal static class ArnesProgramas
    {
        // El stub de sudo de cada directorio hasta que una prueba lo sustituya: no hace nada y falla, como un sudo que no
        // puede autenticarse.
        internal const string SudoNoSimulado = "#!/bin/sh\necho 'sudo de las pruebas: no simulado en esta prueba' >&2\nexit 1\n";

        private const UnixFileMode Modo755 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        // Raíz de todos los directorios de stubs de este proceso: 0755, para que la cuenta de pruebas (otro usuario) pueda
        // atravesarla y ejecutar lo que hay dentro. En Linux, en /tmp con un nombre corto, no en el temporal de las pruebas: sus
        // rutas van en cada línea del protocolo (los grabadores de env y bash sustituyen a las rutas medidas) y una línea no
        // puede pasar del tope del terminal (SesionShell.LineaMasLarga), así que con un TMPDIR largo (de más de unos 13
        // caracteres, medido) el shell no abría; además, un TMPDIR propio 0700 no lo atravesaría la cuenta de pruebas.
        internal static string Raiz { get; } = CrearRaiz();

        // Para las sesiones de un contenedor: sudo donde siempre (el del contenedor) y la comprobación no las toca.
        internal static ProgramasPrueba ServidorAjeno { get; } = new([], isServidorAjeno: true);

        [ModuleInitializer]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "El arnés tiene que estar cerrado antes de que ninguna prueba abra un shell.")]
        internal static void Instalar()
        {
            if (!OperatingSystem.IsLinux())
                return;

            SesionShell.ProgramasPruebaPorDefecto = Para(NuevoDirectorio());
            SesionShell.ComprobacionRutasPrueba = Comprobar;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => BorrarRaiz();
        }

        // Un directorio de stubs nuevo bajo Raiz (0755), con el sudo que falla.
        internal static string NuevoDirectorio()
        {
            DirectoryInfo directorio = Directory.CreateDirectory(Path.Combine(Raiz, Guid.NewGuid().ToString("N")));
            if (!OperatingSystem.IsWindows())
                directorio.UnixFileMode = Modo755;
            Sustituir(directorio.FullName, "sudo", SudoNoSimulado);
            return directorio.FullName;
        }

        // Un subdirectorio corto bajo Raiz (0755) para grabadores de env/bash sin tocar /tmp directamente ni dejar restos al salir.
        internal static string NuevoDirectorioGrabador(string prefijo)
        {
            DirectoryInfo directorio = Directory.CreateDirectory(Path.Combine(Raiz, $"{prefijo}_{Guid.NewGuid().ToString("N")[..12]}"));
            if (!OperatingSystem.IsWindows())
                directorio.UnixFileMode = Modo755;
            return directorio.FullName;
        }

        // Las sesiones que buscan sudo en 'directorio' (su 'sudo', que existe desde NuevoDirectorio).
        internal static ProgramasPrueba Para(string directorio) => new([Path.Combine(directorio, "sudo")]);

        // Escribe el programa 'nombre' de 'directorio' (0755) en un archivo nuevo que pasa a su sitio con un rename: uno que
        // ya esté corriendo sigue con el suyo, y nadie lee uno a medio escribir.
        internal static void Sustituir(string directorio, string nombre, string contenido)
        {
            string ruta = Path.Combine(directorio, nombre);
            string temporal = Path.Combine(directorio, $".{nombre}.{Guid.NewGuid():N}");
            File.WriteAllText(temporal, contenido);
            if (!OperatingSystem.IsWindows())
                ArchivoEjecutable.Reinstalar(temporal, Modo755);
            File.Move(temporal, ruta, overwrite: true);
        }

        // Si 'ruta' (normalizada: sin '/./' ni '//') está dentro de un directorio de stubs de este proceso.
        internal static bool IsStub(string ruta)
        {
            string normal = ruta;
            string anterior;
            do
            {
                anterior = normal;
                normal = normal.Replace("/./", "/", StringComparison.Ordinal).Replace("//", "/", StringComparison.Ordinal);
            }
            while (!string.Equals(anterior, normal, StringComparison.Ordinal));

            return normal.StartsWith(Raiz + "/", StringComparison.Ordinal) && !normal.Contains("/../", StringComparison.Ordinal);
        }

        // La comprobación de las rutas medidas (SesionShell.ComprobacionRutasPrueba): null si el shell puede abrir. Si la
        // prueba pidió grabadores de env y bash (ProgramasPrueba.GrabadorEnv/GrabadorBash), el shell solo abre con ellos: si el
        // producto dejara de usarlos, su oráculo de argv no vería nada y pasaría en falso.
        internal static string? Comprobar(OpcionesNativeSsh opciones, RutasShell rutas)
        {
            ProgramasPrueba? programas = opciones.ProgramasPrueba ?? SesionShell.ProgramasPruebaPorDefecto;
            return (programas?.GrabadorEnv is not null) != (programas?.GrabadorBash is not null)
                ? "Arnés de pruebas cerrado: ProgramasPrueba tiene configurado solo uno de GrabadorEnv y GrabadorBash; hay que fijar los dos o ninguno para no dejar ciego el oráculo de argv."
                : programas is { GrabadorEnv: { } env, GrabadorBash: { } bash } && (rutas.Env != env || rutas.Bash != bash)
                ? $"Arnés de pruebas cerrado: la prueba pidió los grabadores '{env}' y '{bash}' para las rutas medidas de env y bash y el shell usa '{rutas.Env}' y '{rutas.Bash}'; no se abre ni se envía nada."
                : programas?.IsServidorAjeno == true || rutas.Sudo.Length == 0 || IsStub(rutas.Sudo)
                ? null
                : $"Arnés de pruebas cerrado: el shell midió sudo en '{rutas.Sudo}', fuera de los directorios de stubs de las pruebas ({Raiz}); no se abre ni se envía nada. Una sesión contra un contenedor lleva OpcionesNativeSsh.ProgramasPrueba = ArnesProgramas.ServidorAjeno.";
        }

        private static string CrearRaiz()
        {
            string padre = OperatingSystem.IsLinux() ? "/tmp" : Path.GetTempPath();
            DirectoryInfo directorio = Directory.CreateDirectory(Path.Combine(padre, $"nsp_{Environment.ProcessId}_{Guid.NewGuid().ToString("N")[..8]}"));
            if (!OperatingSystem.IsWindows())
                directorio.UnixFileMode = Modo755;
            return directorio.FullName;
        }

        // Al salir del proceso: los stubs son de las pruebas y no se dejan atrás. Un fallo se dice, no se calla.
        private static void BorrarRaiz()
        {
            try
            {
                Directory.Delete(Raiz, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"No se pudo borrar el directorio de stubs de las pruebas {Raiz}: {ex.Message}");
            }
        }
    }
}
