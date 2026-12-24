using Microsoft.Win32.SafeHandles;
using NativeSsh.Comun;

namespace NativeSsh.Herramientas.Transferencia
{
    // El temporal local de ssh_download_file (en recv.parcial): uno nuevo o el de una bajada anterior, sin un hueco entre
    // mirar si existe y abrirlo. Se abre con FileShare.None (en Linux y macOS, un flock): mientras una bajada lo tiene, otra
    // —también de otro proceso de native_ssh con la misma bandeja— no puede abrirlo (IsEnUso). Lo de cada sistema, en
    // ParcialBajada.Linux.cs, .Unix.cs y .Windows.cs.
    internal static partial class ParcialBajada
    {
        // Coloca el temporal ya comprobado en 'rutaLocal' y lo cierra: donde el sistema lo deja, renombrándolo aún abierto, para
        // que nadie lo abra por su nombre entre cerrarlo y renombrarlo (otro proceso lo tomaba como el de una bajada anterior y
        // escribía en él lo suyo, y el archivo que esta daba por verificado acababa con lo del otro). Cierra 'local' también
        // si falla.
        public static partial void Colocar(SafeFileHandle local, string parcial, string rutaLocal, bool isSobrescribir);

        // El fallo al abrir un temporal que otro tiene abierto (su bloqueo).
        public static partial bool IsEnUso(IOException ex);

        // Al ir a colocarlo, el nombre del temporal ya no es el archivo que esta bajada abrió, bajó y comprobó (Colocar lo mira
        // en Linux justo antes de renombrar): otro lo borró por su nombre y puso otro. Lo hace .NET cuando a otra bajada al mismo
        // nombre le falla la reserva sin sitio: SafeFileHandle cierra lo que acaba de crear (suelta su bloqueo) y después lo borra
        // por su nombre, y entre las dos esta pudo abrirlo y tomarlo; si una tercera crea después otro con ese nombre, esta lo
        // colocaba como suyo y lo daba por verificado; sin tercera, el nombre ya no existe. No se coloca nada y lo que hay en el
        // nombre, si hay algo, no se toca.
        internal sealed class TemporalAjenoException(string parcial) : IOException($"El temporal {parcial} ya no es el archivo que esta bajada bajó y comprobó (otra bajada lo borró por su nombre justo antes de colocarlo, y quizá puso otro): no se ha colocado nada.");

        // Un nombre o una ruta como los compara el sistema de archivos de la bandeja: tal cual donde distingue mayúsculas (Linux) y
        // en mayúsculas donde no (Windows y macOS: NTFS y APFS de serie, donde 'A.bin' y 'a.bin' son el mismo archivo). De aquí
        // salen la clave de las bajadas en curso y el sha256 del temporal de un nombre largo (HerramientasSsh.NombreTemporalLocal),
        // así que dos nombres que el sistema toma por el mismo dan el mismo temporal, se excluyen y se reanudan entre sí.
        public static partial string NombreComparable(string nombre);

        // La clave del temporal en las bajadas en curso de este proceso.
        public static string ClaveEnUso(string parcial) => "l:" + NombreComparable(parcial);

        // Toma el bloqueo exclusivo del temporal con un flock propio sobre el descriptor que abrió .NET. Si .NET ya lo tomó
        // (FileShare.None), es el mismo y no cambia nada; si no (DOTNET_SYSTEM_IO_DISABLEFILELOCKING, o un error de flock que .NET
        // calla, como ENOTSUP en un sistema de archivos que no lo admite), lo toma ahora o sabe que no puede. null con el bloqueo
        // tomado; si el sistema de archivos no lo admite, el porqué. Si otro lo tiene, la IOException de «en uso» (IsEnUso). En
        // Windows el bloqueo lo da el modo de compartir de la apertura: null.
        public static partial string? TomarBloqueo(SafeFileHandle local, string parcial);

        // Si el descriptor abierto y el nombre son el mismo archivo: false si el nombre ya no existe o es otro (en Linux,
        // dispositivo e inodo).
        public static partial bool IsMismoArchivo(SafeFileHandle local, string parcial);

        // Borra el temporal que esta bajada tiene abierto y lo cierra, sin soltar antes su bloqueo donde el sistema lo deja
        // (Linux y macOS: el nombre se borra con el descriptor abierto). Borrar el nombre después de cerrarlo borraría el de otra
        // bajada que lo hubiera abierto entre medias (en Linux y macOS el bloqueo no impide borrar el nombre): esa se quedaría
        // sin nada que colocar, o colocaría lo que otra pusiera después en ese nombre. En Linux, si el nombre ya no es el archivo
        // abierto (IsMismoArchivo), no lo borra. Cierra 'local' también si falla.
        public static partial void Borrar(SafeFileHandle local, string parcial);

        // Lo que hizo BorrarSiLibre.
        internal enum BorradoEnum
        {
            Borrado,
            EnUso,
            NoEstaba,
            SinBloqueo
        }

        // Borra un temporal que esta bajada no tiene abierto solo si nadie lo tiene: lo abre con su bloqueo y lo borra con él
        // tomado (Borrar). Si otra bajada lo tiene, no lo toca; si el bloqueo no se puede tomar (un sistema de archivos sin
        // flock), tampoco, porque nada dice si es de otra (SinBloqueo, con el porqué en sinBloqueo). Un enlace simbólico en su
        // sitio no es un temporal: se borra el enlace, sin seguirlo.
        public static BorradoEnum BorrarSiLibre(string parcial) => BorrarSiLibre(parcial, out _);

        public static BorradoEnum BorrarSiLibre(string parcial, out string? sinBloqueo)
        {
            sinBloqueo = null;
            if (BorrarEnlace(parcial))
                return BorradoEnum.Borrado;

            // Para escribir, aunque no se escriba: en NFS el flock exclusivo (que el cliente emula con fcntl) lo exige (flock(2)), y
            // abierto solo para leer no se tomaría nunca.
            SafeFileHandle local;
            try
            {
                local = AbrirComprobado(parcial, () => File.OpenHandle(parcial, FileMode.Open, FileAccess.ReadWrite, FileShare.None), out sinBloqueo);
            }
            catch (IOException ex) when (IsEnUso(ex))
            {
                return BorradoEnum.EnUso;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return BorradoEnum.NoEstaba;
            }

            if (sinBloqueo is not null)
            {
                local.Dispose();
                return BorradoEnum.SinBloqueo;
            }

            Borrar(local, parcial);
            return BorradoEnum.Borrado;
        }

        // Solo para pruebas: se llaman justo antes de borrar el nombre del temporal (Borrar) y de renombrarlo (Colocar), con su
        // ruta.
        internal static readonly AsyncLocal<Action<string>?> AntesDeBorrarPrueba = new();
        internal static readonly AsyncLocal<Action<string>?> AntesDeRenombrarPrueba = new();

        // Solo para pruebas: se llama, en el flujo asíncrono de la bajada, con el temporal que existía cuando CreateNew falló,
        // antes de abrirlo (para colocar ahí lo que en producción solo hace otro proceso por una carrera: borrarlo).
        internal static readonly AsyncLocal<Action<string>?> AntesDeAbrirElExistentePrueba = new();

        // Solo para pruebas: se llama con el temporal recién abierto (con su bloqueo), antes de devolverlo: para colocar ahí lo
        // que en producción solo pasa en la ventana entre el open y el flock de .NET (otra bajada lo renombra o lo borra, y otra
        // pone uno nuevo con el nombre).
        internal static readonly AsyncLocal<Action<string>?> DespuesDeAbrirPrueba = new();

        // Solo para pruebas: el errno con que falla el flock propio (TomarBloqueo), en vez de llamarlo (p. ej. ENOTSUP, el de un
        // sistema de archivos sin flock, que aquí no se puede montar).
        internal static readonly AsyncLocal<int?> ErrorBloqueoPrueba = new();

        // Lo crea (FileMode.CreateNew, que falla si el nombre ya existe) con 'reserva' bytes reservados (0: sin reserva) o, si ya
        // existe, abre el que hay sin reservar: .NET solo reserva al crear (con OpenOrCreate lanza ArgumentException aunque el
        // archivo no exista), así que al reanudar no hay reserva. Un enlace simbólico en su sitio se borra y nunca se sigue:
        // CreateNew falla sobre él (aunque no lleve a ninguna parte) y Open lo seguiría. Un fallo al crearlo o al reservar (sin
        // sitio: .NET borra lo que creó) sale tal cual (IOException).
        // sinBloqueo: si el sistema de archivos no admite el bloqueo, el porqué (TomarBloqueo); null con el bloqueo tomado.
        public static SafeFileHandle Abrir(string parcial, long reserva, out bool isCreado, out string? sinBloqueo)
        {
            bool isCreadoAhora = false;
            SafeFileHandle local = AbrirComprobado(parcial, () => AbrirSinComprobar(parcial, reserva, out isCreadoAhora), out sinBloqueo);
            isCreado = isCreadoAhora;
            return local;
        }

        private const int MaxAperturas = 3;

        // Abre con 'abrir' y se queda con el descriptor solo si, ya con el bloqueo (TomarBloqueo), sigue siendo el archivo del
        // nombre: .NET hace open y después flock, dos llamadas, y entre las dos la bajada que lo tenía pudo colocarlo (renombrarlo
        // a su archivo final) o borrarlo, y otra poner uno nuevo con el nombre. Quedarse con ese descriptor era escribir en el
        // archivo final de otra (o en uno sin nombre) y colocar o borrar después lo que hubiera en el nombre. Si no es el mismo,
        // lo suelta y abre otra vez; a la MaxAperturas, se rinde con una IOException que lo dice.
        private static SafeFileHandle AbrirComprobado(string parcial, Func<SafeFileHandle> abrir, out string? sinBloqueo)
        {
            for (int intento = 1; ; intento++)
            {
                SafeFileHandle local = abrir();
                bool isMismo;
                try
                {
                    DespuesDeAbrirPrueba.Value?.Invoke(parcial);
                    sinBloqueo = TomarBloqueo(local, parcial);
                    isMismo = IsMismoArchivo(local, parcial);
                }
                catch
                {
                    local.Dispose();
                    throw;
                }

                if (isMismo)
                    return local;

                local.Dispose();
                DepuracionInterna.Escribir($"'{parcial}' cambió de archivo mientras se abría (intento {intento} de {MaxAperturas})");
                if (intento == MaxAperturas)
                    throw new IOException($"El temporal '{parcial}' cambió de archivo mientras se abría, {MaxAperturas} veces seguidas: otra bajada al mismo nombre lo coloca o lo borra a la vez que esta lo abre. No se ha bajado nada: espera a que termine y repite la llamada.");
            }
        }

        private static SafeFileHandle AbrirSinComprobar(string parcial, long reserva, out bool isCreado)
        {
            isCreado = true;
            _ = BorrarEnlace(parcial);
            try
            {
                return Crear(parcial, reserva);
            }
            catch (IOException) when (IsPresente(parcial))
            {
                // Ya existe: el de una bajada anterior, salvo un enlace que apareció entre medias (se borra y se crea otro).
                DepuracionInterna.Escribir($"'{parcial}' ya existe: se abre el que hay");
            }

            AntesDeAbrirElExistentePrueba.Value?.Invoke(parcial);

            if (BorrarEnlace(parcial))
                return Crear(parcial, reserva);

            isCreado = false;
            return File.OpenHandle(parcial, FileMode.Open, FileAccess.ReadWrite, FileShare.None, FileOptions.None, preallocationSize: 0);
        }

        private static SafeFileHandle Crear(string parcial, long reserva) =>
            File.OpenHandle(parcial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.None, reserva);

        private static bool IsPresente(string ruta) => File.Exists(ruta) || new FileInfo(ruta).LinkTarget is not null;

        // Borra el nombre si es un enlace simbólico; true si lo era.
        private static bool BorrarEnlace(string ruta)
        {
            if (new FileInfo(ruta).LinkTarget is null)
                return false;

            File.Delete(ruta);
            return true;
        }
    }
}
