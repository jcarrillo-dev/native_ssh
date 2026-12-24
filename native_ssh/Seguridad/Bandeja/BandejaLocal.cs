using System.Globalization;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Comun;

namespace NativeSsh.Seguridad.Bandeja
{
    // Bandejas locales de ssh_upload_file y ssh_download_file: la subida solo lee de <base>/send y la bajada
    // solo escribe en <base>/recv, con <base> = Path.GetTempPath()/native_ssh-<usuario> (en Linux, $TMPDIR o /tmp; en Windows,
    // %TEMP%) o la ruta de NATIVE_SSH_BANDEJA. El cliente MCP solo da nombres relativos dentro de la bandeja: native_ssh no
    // puede ser la vía para sacar del equipo un archivo cualquiera ni para escribir fuera de ella (si el cliente tiene un
    // shell local, puede copiar lo que quiera a send o usar scp: eso no lo impide).
    // - Directorios propios: <base>, send y recv deben ser del usuario del proceso y solo suyos (Linux y Unix: 0700, dueño
    //   comprobado; Windows: dueño el usuario y sin permisos para nadie más que él, SYSTEM y Administradores). Se crean así si
    //   no existen; si existen de otra forma, no se usan y el error dice cómo arreglarlo. Con la ruta por defecto, el
    //   directorio que contiene <base> debe tener el bit sticky o ser del usuario (como /tmp), para que otro usuario no
    //   pueda sustituir <base>.
    // - Nombres: relativos, con '/' (y '\' en Windows) como separador; '..' se resuelve sin salir nunca de la bandeja; sin
    //   NUL ni componentes vacíos al final. Ningún componente que ya exista puede ser un enlace simbólico (ni una unión en
    //   Windows), y el archivo de la subida se abre sin seguir un enlace (Linux: O_NOFOLLOW; en los demás sistemas se
    //   comprueba justo antes de abrir: dentro de un directorio solo del usuario, solo él podría cambiarlo entre medias).
    // - Es un directorio temporal: el sistema lo vacía (en Linux suele ser tmpfs y se borra al reiniciar). Lo bajado que
    //   deba quedarse hay que copiarlo a su sitio.
    public sealed partial class BandejaLocal
    {
        public const string Variable = "NATIVE_SSH_BANDEJA";
        public const string NombreEnvio = "send";
        public const string NombreRecepcion = "recv";

        // Los temporales de las bajadas ('.<nombre>.ns_parcial'), con la misma estructura de subdirectorios que recv. Fuera de
        // recv a propósito: ningún 'nombreLocal' llega aquí, así que el cliente no puede nombrar (ni pisar, ni dejar al barrido)
        // un archivo que native_ssh trate como su temporal. Antes vivían junto al destino, dentro de recv.
        public const string NombreParcialesRecepcion = "recv.parcial";

        // El 'contenido' grande de ssh_write_file, volcado por el transporte (ContenidosEntrantes): interno, el cliente no lo ve.
        public const string NombreEscritura = "write";

        // La salida completa de ssh_logs con guardarLocal: archivos '<id>.log' que nombra native_ssh (el cliente no elige nada).
        public const string NombreLogs = "logs";

        private BandejaLocal(string raiz, bool isPorDefecto)
        {
            Raiz = raiz;
            IsPorDefecto = isPorDefecto;
        }

        public string Raiz { get; }

        // La ruta por defecto (en el directorio temporal del sistema): se comprueba también su directorio padre.
        public bool IsPorDefecto { get; }

        public string Envio => Path.Combine(Raiz, NombreEnvio);

        public string Recepcion => Path.Combine(Raiz, NombreRecepcion);

        public string ParcialesRecepcion => Path.Combine(Raiz, NombreParcialesRecepcion);

        public string Escritura => Path.Combine(Raiz, NombreEscritura);

        public string Logs => Path.Combine(Raiz, NombreLogs);

        // valorVariable: el de NATIVE_SSH_BANDEJA (vacío = no definida); temporal: Path.GetTempPath(); usuario: el del proceso.
        public static BandejaLocal Crear(string? valorVariable, string temporal, string usuario)
        {
            if (valorVariable is { Length: > 0 })
                DepuracionInterna.Escribir($"{Variable}='{valorVariable}'");
            bool isConVariable = valorVariable is { Length: > 0 };
            return isConVariable && !Path.IsPathFullyQualified(valorVariable!)
                ? throw new NativeSshException($"{Variable}='{valorVariable}' no es una ruta absoluta: indica la ruta completa del directorio de la bandeja.")
                : isConVariable
                ? new BandejaLocal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(valorVariable!)), isPorDefecto: false)
                : usuario.Length == 0 || usuario is "." or ".." || usuario.AsSpan().IndexOfAny('/', '\\', '\0') >= 0
                    ? throw new NativeSshException($"El nombre del usuario local ('{usuario}') no sirve para el directorio de la bandeja: define {Variable} con la ruta de un directorio propio.")
                    : new BandejaLocal(Path.Combine(Path.GetFullPath(temporal), $"native_ssh-{usuario}"), isPorDefecto: true);
        }

        public static BandejaLocal DesdeEntorno() =>
            Crear(Environment.GetEnvironmentVariable(Variable), Path.GetTempPath(), Environment.UserName);

        // Crea (si hace falta) y comprueba <base>, send, recv y recv.parcial. Lanza NativeSshException si alguno no es solo del
        // usuario.
        public void Asegurar()
        {
            AsegurarDirectorioPropio(Raiz, IsPorDefecto);
            AsegurarDirectorioPropio(Envio, isComprobarPadre: false);
            AsegurarDirectorioPropio(Recepcion, isComprobarPadre: false);
            AsegurarDirectorioPropio(ParcialesRecepcion, isComprobarPadre: false);
        }

        // Crea (si hace falta) y comprueba <base> y write, para el contenido volcado de ssh_write_file. Lanza NativeSshException
        // si alguno no es solo del usuario.
        public void AsegurarEscritura()
        {
            AsegurarDirectorioPropio(Raiz, IsPorDefecto);
            AsegurarDirectorioPropio(Escritura, isComprobarPadre: false);
        }

        // Crea (si hace falta) y comprueba <base> y logs, para ssh_logs con guardarLocal. Lanza NativeSshException si alguno no
        // es solo del usuario.
        public void AsegurarLogs()
        {
            AsegurarDirectorioPropio(Raiz, IsPorDefecto);
            AsegurarDirectorioPropio(Logs, isComprobarPadre: false);
        }

        // La ruta absoluta de 'nombre' dentro de 'subdirectorio' (Envio, Recepcion o ParcialesRecepcion), con '..' resuelto y sin salir de él. Los
        // directorios intermedios que existen no pueden ser enlaces; los que no existen se crean (solo del usuario) con
        // isCrearDirectorios, y si no, es un error. La propia ruta final no se comprueba aquí.
        public string Resolver(string subdirectorio, string nombre, string parametro, bool isCrearDirectorios)
        {
            if (string.IsNullOrEmpty(nombre))
                throw new NativeSshException($"'{parametro}' está vacío: indica el nombre de un archivo dentro de la bandeja ({subdirectorio}).");
            if (nombre.Contains('\0'))
                throw new NativeSshException($"'{parametro}' contiene un carácter NUL, que no puede formar parte de un nombre de archivo.");
            if (DescribirNombreIlegible(nombre) is { } ilegible)
                throw new NativeSshException($"'{parametro}' {ilegible}");
            if (Path.IsPathRooted(nombre) || (OperatingSystem.IsWindows() && nombre.Length >= 2 && nombre[1] == ':'))
                throw new NativeSshException($"'{parametro}' ('{nombre}') es una ruta absoluta: solo se admiten nombres relativos dentro de la bandeja ({subdirectorio}). Copia allí el archivo (o cópialo después desde allí) con las herramientas de tu cliente.");

            char ultimo = nombre[^1];
            if (ultimo == '/' || (OperatingSystem.IsWindows() && ultimo == '\\'))
                throw new NativeSshException($"'{parametro}' ('{nombre}') termina en un separador: indica el nombre de un archivo, no de un directorio.");

            string completa = Path.GetFullPath(Path.Combine(subdirectorio, nombre));
            string prefijo = Path.EndsInDirectorySeparator(subdirectorio) ? subdirectorio : subdirectorio + Path.DirectorySeparatorChar;
            StringComparison comparacion = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            // El propio directorio ('.', 'sub/..'): no sale de la bandeja, pero no es un archivo dentro de ella.
            if (string.Equals(Path.TrimEndingDirectorySeparator(completa), Path.TrimEndingDirectorySeparator(subdirectorio), comparacion))
                throw new NativeSshException($"'{parametro}' ('{nombre}') es la propia bandeja ({subdirectorio}), no un archivo dentro de ella: indica el nombre de un archivo.");
            if (!completa.StartsWith(prefijo, comparacion) || completa.Length == prefijo.Length)
                throw new NativeSshException($"'{parametro}' ('{nombre}') sale de la bandeja ({subdirectorio}) al resolver '..': solo se admiten nombres dentro de ella.");

            // Cada directorio intermedio, de la bandeja hacia dentro.
            string? padre = Path.GetDirectoryName(completa);
            int inicio = prefijo.Length;
            while (padre is not null && padre.Length >= inicio)
            {
                int separador = completa.IndexOf(Path.DirectorySeparatorChar, inicio);
                if (separador < 0 || separador > padre.Length)
                    break;

                string intermedio = completa[..separador];
                ComprobarIntermedio(intermedio, nombre, parametro, isCrearDirectorios);
                inicio = separador + 1;
            }

            return completa;
        }

        // Un nombre que no se puede ver ni citar: una parte hecha solo de espacios y puntos que no sea «.» ni «..» (que se resuelven
        // dentro de la bandeja), o un carácter de control o un separador de línea o de párrafo de Unicode en cualquier parte. Se
        // rechaza antes de crear nada (los directorios intermedios incluidos): esos nombres no se distinguen en un listado (o se
        // confunden con «.» o «..»; en Windows, sus puntos y espacios finales se quitan) y partirían las líneas de los textos que
        // los citan. Antes ' ', '. ' y '.\u2028' creaban en la bandeja un archivo con ese nombre (no salían de ella), y después
        // '. .', '...' y '... ' seguían pasando: solo se rechazaba lo que, sin los espacios de los extremos, quedaba en '', '.' o
        // '..'. El texto dice qué carácter y dónde, sin repetir el nombre. null si el nombre se puede ver.
        private static string? DescribirNombreIlegible(string nombre)
        {
            int posicion = 0;
            foreach (Rune runa in nombre.EnumerateRunes())
            {
                posicion++;
                if (Rune.IsControl(runa) || Rune.GetUnicodeCategory(runa) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                    return $"lleva un carácter de control o un separador de línea o de párrafo (U+{runa.Value:X4}, en su carácter {posicion}): partiría las líneas de los textos que lo citan. Indica un nombre sin ellos.";
            }

            foreach (string parte in nombre.Split(OperatingSystem.IsWindows() ? ['/', '\\'] : ['/']))
                if (parte.Length > 0 && parte is not ("." or "..") && IsSoloEspaciosYPuntos(parte))
                    return "tiene una parte hecha solo de espacios y puntos que no es «.» ni «..»: no se distingue en un listado y se confunde con la propia bandeja o con el directorio de arriba. Indica un nombre que se vea.";

            return null;
        }

        private static bool IsSoloEspaciosYPuntos(string parte)
        {
            foreach (char c in parte)
                if (c != '.' && !char.IsWhiteSpace(c))
                    return false;
            return true;
        }

        private static void ComprobarIntermedio(string ruta, string nombre, string parametro, bool isCrear)
        {
            FileSystemInfo info = new DirectoryInfo(ruta);
            if (info.LinkTarget is not null || ((info.Exists || File.Exists(ruta)) && (info.Attributes & FileAttributes.ReparsePoint) != 0))
                throw new NativeSshException($"'{parametro}' ('{nombre}') pasa por {ruta}, que es un enlace simbólico: dentro de la bandeja no se siguen enlaces.");
            if (File.Exists(ruta))
                throw new NativeSshException($"'{parametro}' ('{nombre}') pasa por {ruta}, que es un archivo, no un directorio.");
            if (info.Exists)
                return;
            if (!isCrear)
                throw new NativeSshException($"No existe {Path.GetFileName(ruta)} en la bandeja: '{parametro}' ('{nombre}') no se encuentra ({ruta} no existe).");

            CrearDirectorioPropio(ruta);
        }

        // Abre para leer el archivo de la subida, sin seguir un enlace, y comprueba que es un archivo regular. Lanza
        // NativeSshException con la causa.
        public static SafeFileHandle AbrirParaLeer(string ruta, string nombre, out long tamano) => AbrirSinSeguir(ruta, nombre, out tamano);

        // La base de una bajada con overwrite (el archivo de recv que se va a sustituir), abierta para leer y sin seguir un
        // enlace, o null si no existe, es un enlace o, ya abierta, no es un archivo regular (una FIFO, un directorio): no sirve de
        // base y la bajada empieza de cero (la colocación lo sustituye igual). Una FIFO sin escritor bloqueaba la bajada al
        // abrirla, sin plazo: ni el de la bajada, ni ssh_cancel ni el cierre de la sesión cortan una apertura bloqueada. Lo que
        // no se puede abrir (sin permiso de lectura; un socket, ENXIO en Linux) es un error, como antes.
        public static partial SafeFileHandle? AbrirBaseBajada(string ruta);

        // Lo de cada sistema (BandejaLocal.Linux.cs, .Unix.cs, .Windows.cs).
        private static partial void AsegurarDirectorioPropio(string ruta, bool isComprobarPadre);

        private static partial void CrearDirectorioPropio(string ruta);

        private static partial SafeFileHandle AbrirSinSeguir(string ruta, string nombre, out long tamano);

        // Un archivo nuevo y vacío en 'directorio', solo del usuario, que desaparece al cerrarlo, también si el proceso muere: en
        // Linux y Unix se borra su nombre en cuanto se crea (queda el descriptor abierto; el espacio se libera al cerrarlo); en
        // Windows se abre con DeleteOnClose y sin compartir. Sin búfer propio: se escribe y se lee por su descriptor.
        // Límite: en Linux y Unix queda una ventana entre crearlo y borrar su nombre (dos llamadas al
        // sistema seguidas, antes de escribir nada en él). Si el proceso muere justo ahí, queda un archivo vacío .ns_<guid>,
        // 0600 y en un directorio 0700 solo del usuario, hasta que se borre a mano. O_TMPFILE lo cerraría, pero no está en
        // todos los sistemas de archivos ni en .NET sin interoperabilidad propia.
        public static partial FileStream CrearEfimero(string directorio);

        // Opciones de un archivo nuevo de la bandeja (los temporales de la bajada): solo del usuario donde el sistema lo admite.
        public static partial FileStreamOptions OpcionesArchivoNuevo(FileMode modo);
    }
}
