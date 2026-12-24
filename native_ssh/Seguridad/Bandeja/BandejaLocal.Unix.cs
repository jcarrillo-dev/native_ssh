using Microsoft.Win32.SafeHandles;
using NativeSsh.Comun;

// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props): las API de Unix que usa no
// llegan nunca a un binario de Windows.
#pragma warning disable CA1416

namespace NativeSsh.Seguridad.Bandeja
{
    // Lo de macOS y los demás Unix de la bandeja (sin statx ni los valores de O_NOFOLLOW de Linux): el enlace se mira con
    // lstat (FileSystemInfo.LinkTarget) y los permisos con File.GetUnixFileMode. .NET no da el dueño de un archivo: se
    // comprueba poniéndole 0700 (chmod solo lo admite el dueño o root) y leyéndolos después. Como root, cualquier directorio
    // pasaría por propio. El archivo de la subida se comprueba justo antes de abrirlo (no hay apertura sin seguir enlaces):
    // dentro de un directorio 0700, solo el propio usuario podría cambiarlo entre medias. Límite: .NET no distingue una FIFO
    // de un archivo (FileAttributes.Device no la marca), así que una FIFO sin escritor en send bloquea la subida al abrirla.
    public sealed partial class BandejaLocal
    {
        private const UnixFileMode ModoDirectorio = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        private const UnixFileMode PermisosTodos = (UnixFileMode)0x1FF;

        private static partial void AsegurarDirectorioPropio(string ruta, bool isComprobarPadre)
        {
            if (isComprobarPadre && Path.GetDirectoryName(ruta) is { } padre)
            {
                UnixFileMode modoPadre = File.GetUnixFileMode(padre);
                if ((modoPadre & UnixFileMode.StickyBit) == 0 && (modoPadre & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0)
                    throw new NativeSshException($"El directorio temporal {padre} lo pueden escribir otros y no tiene el bit sticky: otro usuario podría sustituir la bandeja ({ruta}). Define {Variable} con la ruta de un directorio propio.");
            }

            DirectoryInfo info = new(ruta);
            if (info.LinkTarget is not null)
                throw new NativeSshException($"El directorio de la bandeja {ruta} es un enlace simbólico: no se usa. Define {Variable} con otra ruta.");
            if (File.Exists(ruta))
                throw new NativeSshException($"{ruta} existe y no es un directorio: no se puede usar como bandeja.");

            try
            {
                if (!info.Exists)
                    _ = Directory.CreateDirectory(ruta, ModoDirectorio);
                File.SetUnixFileMode(ruta, ModoDirectorio);
            }
            catch (UnauthorizedAccessException ex)
            {
                // Relanza con el motivo.
                DepuracionInterna.Escribir($"sin permiso para fijar 0700 en la bandeja {ruta}: {ex.GetType().Name}: {ex.Message}");
                throw new NativeSshException($"El directorio de la bandeja {ruta} no es tuyo (no se le pueden fijar los permisos 0700): no se usa. Define {Variable} con la ruta de un directorio propio.");
            }
            catch (IOException ex)
            {
                // Relanza con el motivo.
                DepuracionInterna.Escribir($"no se pudo preparar la bandeja {ruta}: {ex.GetType().Name}: {ex.Message}");
                throw new NativeSshException($"No se pudo crear o preparar el directorio de la bandeja {ruta}: {ex.Message}");
            }

            if ((File.GetUnixFileMode(ruta) & PermisosTodos) != ModoDirectorio)
                throw new NativeSshException($"El directorio de la bandeja {ruta} no quedó con permisos 0700: no se usa.");
        }

        private static partial void CrearDirectorioPropio(string ruta) => _ = Directory.CreateDirectory(ruta, ModoDirectorio);

        private static partial SafeFileHandle AbrirSinSeguir(string ruta, string nombre, out long tamano)
        {
            FileInfo info = new(ruta);
            if (info.LinkTarget is not null)
                throw new NativeSshException($"'{nombre}' es un enlace simbólico en la bandeja de envío: no se siguen enlaces. Copia allí el archivo real.");
            if (!info.Exists)
                throw new NativeSshException(Directory.Exists(ruta) ? $"'{nombre}' en la bandeja de envío es un directorio: solo se suben archivos." : $"No existe '{nombre}' en la bandeja de envío ({ruta}). Copia allí el archivo que quieras subir.");
            if ((info.Attributes & (FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                throw new NativeSshException($"'{nombre}' en la bandeja de envío no es un archivo regular: solo se suben archivos.");

            SafeFileHandle descriptor = File.OpenHandle(ruta, FileMode.Open, FileAccess.Read, FileShare.Read);
            tamano = RandomAccess.GetLength(descriptor);
            return descriptor;
        }

        // Límite: en macOS y los demás Unix, .NET no dice si es una FIFO (FileAttributes no lo distingue de un archivo) y abrir
        // sin bloquearse necesita los valores de O_NONBLOCK de cada sistema, sin una máquina donde comprobarlos: una FIFO sin
        // escritor en recv con el nombre de la bajada y overwrite=true la bloquea al abrirla, como la de la subida en send.
        public static partial SafeFileHandle? AbrirBaseBajada(string ruta)
        {
            FileInfo info = new(ruta);
            return !info.Exists || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ? null : File.OpenHandle(ruta, FileMode.Open, FileAccess.Read, FileShare.Read);
        }

        public static partial FileStream CrearEfimero(string directorio)
        {
            string ruta = Path.Combine(directorio, $".ns_{Guid.NewGuid():N}");
            FileStreamOptions opciones = OpcionesArchivoNuevo(FileMode.CreateNew);
            opciones.BufferSize = 0;
            FileStream archivo = new(ruta, opciones);
            try
            {
                File.Delete(ruta);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Sin poder borrar su nombre no se usa: quedaría visible (solo para el usuario) hasta que alguien lo borre.
                DepuracionInterna.Escribir($"no se pudo borrar el nombre del efímero {ruta}: {ex.GetType().Name}: {ex.Message}");
                archivo.Dispose();
                throw new NativeSshException($"No se pudo preparar el archivo efímero {ruta} en la bandeja (se crea y se borra su nombre al momento): {ex.Message}. Bórralo a mano.");
            }

            return archivo;
        }

        public static partial FileStreamOptions OpcionesArchivoNuevo(FileMode modo) => new()
        {
            Mode = modo,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        };
    }
}
