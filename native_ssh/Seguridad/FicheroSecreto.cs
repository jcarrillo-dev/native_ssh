using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Seguridad.Permisos;
using NativeSsh.Sistema;

namespace NativeSsh.Seguridad
{
    // Lo que contiene un fichero secreto, para los mensajes: Del = "del token del modo HTTP", ElSecreto = "el token",
    // UnSecreto = "un token"; Variable: la que da la ruta; Alternativa: lo que se usa fuera de Linux.
    internal readonly record struct DescripcionSecreto(string Del, string ElSecreto, string UnSecreto, string Variable, string Alternativa);

    // Un secreto leído de su fichero sin pasar por un string, que no se puede poner a cero y quedaba en el montón hasta que el
    // recolector pisara su memoria: sus caracteres (para comprobarlo) y su UTF-8 (para usarlo), en arrays fijados (el
    // recolector no los mueve: no queda una copia vieja) que Dispose pone a cero. El UTF-8 es el de esos caracteres: un
    // fichero que no es UTF-8 válido da lo mismo que daba el string, con U+FFFD en lo que no se podía leer.
    internal sealed class SecretoLeido(byte[] bytes, int longitudBytes, char[] caracteres, int longitudCaracteres) : IDisposable
    {
        private byte[]? _bytes = bytes;
        private char[]? _caracteres = caracteres;

        // Un secreto que ya es un string (el de una variable de entorno): su UTF-8 y una copia de sus caracteres, igual que si se
        // hubiera leído de un fichero. El string sigue donde estaba.
        public static SecretoLeido Desde(ReadOnlySpan<char> texto)
        {
            char[] copia = GC.AllocateArray<char>(Math.Max(1, texto.Length), pinned: true);
            texto.CopyTo(copia);
            int longitudUtf8 = Encoding.UTF8.GetByteCount(texto);
            byte[] utf8 = PoolFijado.Alquilar(longitudUtf8);
            _ = Encoding.UTF8.GetBytes(texto, utf8);
            return new SecretoLeido(utf8, longitudUtf8, copia, texto.Length);
        }

        public int LongitudBytes { get; } = longitudBytes;

        public int LongitudCaracteres { get; } = longitudCaracteres;

        public ReadOnlySpan<byte> Bytes => (_bytes ?? throw new ObjectDisposedException(nameof(SecretoLeido))).AsSpan(0, LongitudBytes);

        public ReadOnlySpan<char> Caracteres => (_caracteres ?? throw new ObjectDisposedException(nameof(SecretoLeido))).AsSpan(0, LongitudCaracteres);

        public void Dispose()
        {
            byte[]? usados = _bytes;
            char[]? caracteresUsados = _caracteres;
            _bytes = null;
            _caracteres = null;
            if (usados is not null)
                PoolFijado.Devolver(usados);
            caracteresUsados?.AsSpan().Clear();
        }
    }

    // Lectura de un fichero con un secreto (el token del modo HTTP, la passphrase de las claves): debe ser un fichero normal
    // (no un enlace, una FIFO ni un directorio) del usuario del proceso y sin ningún permiso para el grupo ni para otros
    // (0600 o 0400): si no, otro usuario de la máquina podría leerlo o elegir su contenido. Se abre sin seguir un enlace en
    // el último componente y sin bloquearse (O_NOFOLLOW | O_NONBLOCK: una FIFO no cuelga a quien lo lee), y el tipo, el dueño
    // y los permisos se comprueban en el descriptor ya abierto (statx), no en la ruta: lo comprobado es lo que se lee, sin
    // carrera entre comprobar y abrir. Un enlace en un directorio intermedio se acepta a propósito (p. ej. /home -> /var/home):
    // aunque lo controle otro usuario, solo puede llevar a un fichero propio y 0600, cuyo contenido ese usuario no conoce.
    // Se quitan los saltos de línea finales. Ningún mensaje lleva el contenido. Solo en Linux. El contenido no pasa por un
    // string: se lee a un array fijado que se pone a cero y se entrega como SecretoLeido, que quien lo usa libera.
    [UnsupportedOSPlatform("windows")]
    internal static class FicheroSecreto
    {
        public const int MaxBytes = 4096;

        // Para las pruebas: lee en lugar de RandomAccess.Read en el flujo asíncrono que lo fija. Una lectura que falla a mitad
        // (un EIO del disco) no se puede provocar con un fichero normal, y es el camino en que lo ya leído tiene que volver
        // igualmente a cero a su pool.
        internal delegate int LectorPrueba(SafeFileHandle descriptor, Span<byte> destino, long desplazamiento);

        internal static readonly AsyncLocal<LectorPrueba?> LecturaPrueba = new();

        private const int PermisosAjenos = 0x3F; // 0077: cualquier permiso del grupo o de otros.
        private const int PermisosTodos = 0xFFF; // 07777

        // usuario: el uid que debe ser dueño del fichero (el efectivo del proceso; en las pruebas, otro).
        public static bool TryLeer(string ruta, uint usuario, DescripcionSecreto descripcion, [NotNullWhen(true)] out SecretoLeido? secreto, [NotNullWhen(false)] out string? error)
        {
            DepuracionInterna.Escribir($"{descripcion.Variable}: {ruta} (usuario {usuario})");
            secreto = null;
            if (!OperatingSystem.IsLinux())
            {
                error = $"{descripcion.Variable} solo se admite en Linux (allí se comprueban el tipo, el dueño y los permisos del fichero abierto): en este sistema usa {descripcion.Alternativa}.";
                return false;
            }

            using SafeFileHandle descriptor = InteropLinux.AbrirSinSeguirEnlace(ruta, out int errorApertura);
            if (errorApertura != 0)
            {
                error = errorApertura switch
                {
                    InteropLinux.ErrorEnlace => $"El fichero {descripcion.Del} ({ruta}) es un enlace simbólico: indica la ruta del fichero real.",
                    InteropLinux.ErrorNoExiste => $"No existe el fichero {descripcion.Del} ({ruta}, de {descripcion.Variable}).",
                    _ => $"No se pudo abrir el fichero {descripcion.Del} ({ruta}): {Marshal.GetPInvokeErrorMessage(errorApertura)}."
                };
                return false;
            }

            if (!InteropLinux.TryLeerEstado(descriptor, out InteropLinux.Estado estado, out int errorEstado))
            {
                error = $"No se pudo comprobar el fichero {descripcion.Del} ({ruta}): {(errorEstado != 0 ? Marshal.GetPInvokeErrorMessage(errorEstado) : "statx no devolvió el tipo, los permisos y el dueño")}.";
                return false;
            }

            // Antes que los permisos: en el disco de Windows no protegen (DiscoWindows).
            if (DiscoWindows.IsDiscoWindows(ruta))
            {
                error = DiscoWindows.Motivo($"El fichero {descripcion.Del}", ruta, "Ponlo en el sistema de archivos de Linux (p. ej. dentro de tu directorio personal de WSL, con chmod 600)");
                return false;
            }

            int tipo = estado.Modo & InteropLinux.TipoMascara;
            if (tipo != InteropLinux.TipoFichero)
            {
                error = tipo == InteropLinux.TipoDirectorio
                    ? $"El fichero {descripcion.Del} ({ruta}) es un directorio: indica la ruta del fichero que contiene {descripcion.ElSecreto}."
                    : $"El fichero {descripcion.Del} ({ruta}) no es un fichero normal (es {DescribirTipo(tipo)}): indica la ruta de un fichero normal con {descripcion.ElSecreto}.";
                return false;
            }

            if (estado.Dueno != usuario)
            {
                error = $"El fichero {descripcion.Del} ({ruta}) es del usuario con uid {estado.Dueno}, no del que ejecuta native_ssh (uid {usuario}): su dueño podría cambiarlo. Usa un fichero tuyo, solo para ti (chmod 600).";
                return false;
            }

            if ((estado.Modo & PermisosAjenos) != 0)
            {
                error = $"El fichero {descripcion.Del} ({ruta}) tiene permisos {Convert.ToString(estado.Modo & PermisosTodos, 8).PadLeft(4, '0')}: otros usuarios de la máquina podrían leerlo o cambiarlo. Déjalo solo para su dueño (chmod 600 {ruta}).";
                return false;
            }

            if (estado.Longitud > MaxBytes)
            {
                error = $"El fichero {descripcion.Del} ({ruta}) ocupa {estado.Longitud} bytes: no parece {descripcion.UnSecreto} (máximo {MaxBytes}).";
                return false;
            }

            int longitud = (int)estado.Longitud;
            byte[] leido = PoolFijado.Alquilar(longitud);
            int leidos = 0;
            try
            {
                LectorPrueba? lector = LecturaPrueba.Value;
                for (int n = 1; leidos < longitud && n > 0; leidos += n)
                    n = lector is null ? RandomAccess.Read(descriptor, leido.AsSpan(leidos, longitud - leidos), leidos) : lector(descriptor, leido.AsSpan(leidos, longitud - leidos), leidos);
                secreto = Decodificar(leido, leidos);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // El error lo devuelve a quien llama, que lo dice.
                DepuracionInterna.Escribir($"no se pudo leer el fichero {ruta}: {ex.GetType().Name}: {ex.Message}");
                error = $"No se pudo leer el fichero {descripcion.Del} ({ruta}): {ex.Message}";
                return false;
            }
            finally
            {
                PoolFijado.Devolver(leido);
            }

            if (secreto.LongitudCaracteres == 0)
            {
                secreto.Dispose();
                secreto = null;
                error = $"El fichero {descripcion.Del} ({ruta}) está vacío.";
                return false;
            }

            error = null;
            return true;
        }

        // Lo que daba Encoding.UTF8.GetString(...).TrimEnd('\n', '\r'), en caracteres y otra vez en UTF-8, sin string.
        private static SecretoLeido Decodificar(byte[] leido, int leidos)
        {
            int longitudCaracteres = Encoding.UTF8.GetCharCount(leido, 0, leidos);
            char[] caracteres = GC.AllocateArray<char>(Math.Max(1, longitudCaracteres), pinned: true);
            _ = Encoding.UTF8.GetChars(leido, 0, leidos, caracteres, 0);
            while (longitudCaracteres > 0 && caracteres[longitudCaracteres - 1] is '\n' or '\r')
                longitudCaracteres--;
            ReadOnlySpan<char> recortado = caracteres.AsSpan(0, longitudCaracteres);
            int longitudBytes = Encoding.UTF8.GetByteCount(recortado);
            byte[] bytes = PoolFijado.Alquilar(longitudBytes);
            _ = Encoding.UTF8.GetBytes(recortado, bytes);
            return new SecretoLeido(bytes, longitudBytes, caracteres, longitudCaracteres);
        }

        [SupportedOSPlatform("linux")]
        private static string DescribirTipo(int tipo) => tipo switch
        {
            InteropLinux.TipoFifo => "una FIFO",
            InteropLinux.TipoSocket => "un socket",
            InteropLinux.TipoEnlace => "un enlace simbólico",
            _ => "un dispositivo"
        };
    }
}
