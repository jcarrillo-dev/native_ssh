using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace NativeSsh.Sistema
{
    // Llamadas a libc que .NET no expone (getaddrinfo de una sola familia está en ResolucionPorFamilia.Linux.cs): abrir sin
    // seguir un enlace ni bloquearse (O_NOFOLLOW | O_NONBLOCK) y leer el tipo, el dueño y los permisos del descriptor ya
    // abierto (statx), para comprobar exactamente lo que se va a leer. statx tiene la misma disposición en todas las
    // arquitecturas de Linux (struct stat no); los valores de O_NOFOLLOW cambian.
    [SupportedOSPlatform("linux")]
    internal static partial class InteropLinux
    {
        public const int ErrorEnlace = 40; // ELOOP
        public const int ErrorNoExiste = 2; // ENOENT
        public const int ErrorNoDirectorio = 20; // ENOTDIR

        private const int SoloLectura = 0; // O_RDONLY
        private const int SinBloqueo = 0x800; // O_NONBLOCK
        private const int CerrarAlEjecutar = 0x80000; // O_CLOEXEC
        private const int RutaVacia = 0x1000; // AT_EMPTY_PATH
        private const uint CamposPedidos = 0x1 | 0x2 | 0x8 | 0x200; // STATX_TYPE | STATX_MODE | STATX_UID | STATX_SIZE
        private const uint CamposImprescindibles = 0x1 | 0x2 | 0x8;
        private const int TamanoStatx = 256;

        public const int TipoMascara = 0xF000; // S_IFMT
        public const int TipoFichero = 0x8000; // S_IFREG
        public const int TipoDirectorio = 0x4000; // S_IFDIR
        public const int TipoFifo = 0x1000; // S_IFIFO
        public const int TipoSocket = 0xC000; // S_IFSOCK
        public const int TipoEnlace = 0xA000; // S_IFLNK

        public readonly record struct Estado(int Modo, uint Dueno, long Longitud);

        // O_NOFOLLOW: 0100000 en arm, arm64 y powerpc; 0400000 en las demás (x86, x64, riscv64, s390x, loongarch64).
        private static int NoSeguirEnlace => RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm or Architecture.Arm64 or Architecture.Armv6 or Architecture.Ppc64le => 0x8000,
            Architecture.X86 or Architecture.X64 or Architecture.Wasm or Architecture.S390x or Architecture.LoongArch64 or Architecture.RiscV64 => 0x20000,
            _ => 0x20000
        };

        // Abre para leer sin seguir un enlace en el último componente y sin bloquearse (una FIFO sin escritor). Devuelve el
        // descriptor o el errno.
        public static SafeFileHandle AbrirSinSeguirEnlace(string ruta, out int error) => Abrir(ruta, NoSeguirEnlace, out error);

        // Lo mismo siguiendo los enlaces, como cualquier programa.
        public static SafeFileHandle Abrir(string ruta, out int error) => Abrir(ruta, 0, out error);

        private static SafeFileHandle Abrir(string ruta, int opciones, out int error)
        {
            int descriptor = Open(ruta, SoloLectura | SinBloqueo | CerrarAlEjecutar | opciones);
            error = descriptor < 0 ? Marshal.GetLastPInvokeError() : 0;
            return new SafeFileHandle(descriptor, ownsHandle: true);
        }

        // Tipo y permisos (st_mode), dueño y tamaño del descriptor abierto; false con el errno si no se pudieron leer.
        public static bool TryLeerEstado(SafeFileHandle descriptor, out Estado estado, out int error)
        {
            Span<byte> buffer = stackalloc byte[TamanoStatx];
            buffer.Clear();
            bool isAnadido = false;
            try
            {
                descriptor.DangerousAddRef(ref isAnadido);
                int resultado = Statx((int)descriptor.DangerousGetHandle(), string.Empty, RutaVacia, CamposPedidos, ref MemoryMarshal.GetReference(buffer));
                error = resultado < 0 ? Marshal.GetLastPInvokeError() : 0;
            }
            finally
            {
                if (isAnadido)
                    descriptor.DangerousRelease();
            }

            // struct statx: stx_mask (u32) en 0.
            uint campos = MemoryMarshal.Read<uint>(buffer);
            bool isCompleto = error == 0 && (campos & CamposImprescindibles) == CamposImprescindibles;
            estado = isCompleto ? InterpretarStatx(buffer) : default;
            return isCompleto;
        }

        // Tipo y permisos, dueño y tamaño de la ruta sin seguir un enlace en el último componente (statx con
        // AT_SYMLINK_NOFOLLOW): un enlace se ve como enlace. Con isSeguirEnlace, los del archivo al que lleva (como stat). false
        // con el errno si no se pudieron leer.
        public static bool TryLeerEstadoRuta(string ruta, out Estado estado, out int error, bool isSeguirEnlace = false)
        {
            Span<byte> buffer = stackalloc byte[TamanoStatx];
            buffer.Clear();
            int resultado = Statx(DirectorioActual, ruta, isSeguirEnlace ? 0 : SinSeguirEnlace, CamposPedidos, ref MemoryMarshal.GetReference(buffer));
            error = resultado < 0 ? Marshal.GetLastPInvokeError() : 0;
            uint campos = MemoryMarshal.Read<uint>(buffer);
            bool isCompleto = error == 0 && (campos & CamposImprescindibles) == CamposImprescindibles;
            estado = isCompleto ? InterpretarStatx(buffer) : default;
            return isCompleto;
        }

        // Qué archivo hay en una ruta, siguiendo los enlaces, y desde cuándo está como está: su identidad, sus permisos, su dueño y, de uno
        // regular, su tamaño y su ctime, que cambia al escribirlo, renombrarlo o cambiarle los permisos y no se puede fijar. De lo demás no: a
        // una FIFO se los cambia quien escribe en ella. Todo a cero si no está o no se puede mirar. Hasta el núcleo 6.12, dos cambios del
        // mismo tic de su reloj (de 1 a 10 ms) dan el mismo ctime.
        public readonly record struct Version(Identidad Archivo, ushort Modo, uint Usuario, uint Grupo, long Longitud, long CambiadoSegundos, uint CambiadoNanosegundos);

        // STATX_TYPE | STATX_MODE | STATX_UID | STATX_GID | STATX_CTIME | STATX_INO | STATX_SIZE
        private const uint VersionPedida = 0x1 | 0x2 | 0x8 | 0x10 | 0x80 | InodoPedido | 0x200;

        public static Version LeerVersionRuta(string ruta)
        {
            Span<byte> buffer = stackalloc byte[TamanoStatx];
            buffer.Clear();
            return Statx(DirectorioActual, ruta, 0, VersionPedida, ref MemoryMarshal.GetReference(buffer)) < 0 ? default : InterpretarVersion(buffer);
        }

        // struct statx: stx_uid y stx_gid (u32) en 20 y 24, stx_mode (u16) en 28, stx_size (u64) en 40, stx_ctime en 96 (tv_sec, s64, y
        // tv_nsec, u32).
        internal static Version InterpretarVersion(ReadOnlySpan<byte> buffer)
        {
            _ = LeerIdentidad(buffer, 0, out Identidad identidad);
            ushort modo = MemoryMarshal.Read<ushort>(buffer[28..]);
            Version version = new(identidad, modo, MemoryMarshal.Read<uint>(buffer[20..]), MemoryMarshal.Read<uint>(buffer[24..]), 0, 0, 0);
            return (modo & TipoMascara) != TipoFichero ? version : version with
            {
                Longitud = MemoryMarshal.Read<long>(buffer[40..]),
                CambiadoSegundos = MemoryMarshal.Read<long>(buffer[96..]),
                CambiadoNanosegundos = MemoryMarshal.Read<uint>(buffer[104..])
            };
        }

        // El identificador del montaje en que está el archivo al que lleva la ruta (statx con STATX_MNT_ID, siguiendo los
        // enlaces): el primer campo de su línea en /proc/self/mountinfo. false si el núcleo no lo da (anterior a 5.8).
        public static bool TryLeerIdMontaje(string ruta, out ulong idMontaje)
        {
            Span<byte> buffer = stackalloc byte[TamanoStatx];
            buffer.Clear();
            int resultado = Statx(DirectorioActual, ruta, 0, IdMontajePedido, ref MemoryMarshal.GetReference(buffer));
            // struct statx: stx_mask (u32) en 0, stx_mnt_id (u64) en 144.
            bool isLeido = resultado == 0 && (MemoryMarshal.Read<uint>(buffer) & IdMontajePedido) != 0;
            idMontaje = isLeido ? MemoryMarshal.Read<ulong>(buffer[144..]) : 0;
            return isLeido;
        }

        private const uint IdMontajePedido = 0x1000; // STATX_MNT_ID

        // Dispositivo e inodo de un archivo: dos con los mismos son el mismo archivo.
        public readonly record struct Identidad(uint DispositivoMayor, uint DispositivoMenor, ulong Inodo);

        private const uint InodoPedido = 0x100; // STATX_INO

        // Dispositivo e inodo del descriptor abierto (statx con AT_EMPTY_PATH); false con el errno si no se pudieron leer (con 0
        // si el núcleo no dio el inodo).
        public static bool TryLeerIdentidad(SafeFileHandle descriptor, out Identidad identidad, out int error)
        {
            Span<byte> buffer = stackalloc byte[TamanoStatx];
            buffer.Clear();
            bool isAnadido = false;
            try
            {
                descriptor.DangerousAddRef(ref isAnadido);
                int resultado = Statx((int)descriptor.DangerousGetHandle(), string.Empty, RutaVacia, InodoPedido, ref MemoryMarshal.GetReference(buffer));
                error = resultado < 0 ? Marshal.GetLastPInvokeError() : 0;
            }
            finally
            {
                if (isAnadido)
                    descriptor.DangerousRelease();
            }

            return LeerIdentidad(buffer, error, out identidad);
        }

        // Los de la ruta, sin seguir un enlace en el último componente (AT_SYMLINK_NOFOLLOW).
        public static bool TryLeerIdentidadRuta(string ruta, out Identidad identidad, out int error)
        {
            Span<byte> buffer = stackalloc byte[TamanoStatx];
            buffer.Clear();
            int resultado = Statx(DirectorioActual, ruta, SinSeguirEnlace, InodoPedido, ref MemoryMarshal.GetReference(buffer));
            error = resultado < 0 ? Marshal.GetLastPInvokeError() : 0;
            return LeerIdentidad(buffer, error, out identidad);
        }

        // struct statx: stx_mask (u32) en 0, stx_ino (u64) en 32, stx_dev_major y stx_dev_minor (u32) en 136 y 140 (el núcleo
        // los da siempre).
        private static bool LeerIdentidad(ReadOnlySpan<byte> buffer, int error, out Identidad identidad)
        {
            bool isLeido = error == 0 && (MemoryMarshal.Read<uint>(buffer) & InodoPedido) != 0;
            identidad = isLeido ? new Identidad(MemoryMarshal.Read<uint>(buffer[136..]), MemoryMarshal.Read<uint>(buffer[140..]), MemoryMarshal.Read<ulong>(buffer[32..])) : default;
            return isLeido;
        }

        private const uint BloquesPedidos = 0x400; // STATX_BLOCKS

        // Los bytes asignados al descriptor abierto: stx_blocks (u64, en 48), en bloques de 512 bytes, que cuenta también lo
        // reservado más allá del tamaño (fallocate con FALLOC_FL_KEEP_SIZE). false con el errno, o con 0 si el núcleo no
        // dio los bloques.
        public static bool TryLeerAsignados(SafeFileHandle descriptor, out long bytes, out int error)
        {
            Span<byte> buffer = stackalloc byte[TamanoStatx];
            buffer.Clear();
            bool isAnadido = false;
            try
            {
                descriptor.DangerousAddRef(ref isAnadido);
                int resultado = Statx((int)descriptor.DangerousGetHandle(), string.Empty, RutaVacia, BloquesPedidos, ref MemoryMarshal.GetReference(buffer));
                error = resultado < 0 ? Marshal.GetLastPInvokeError() : 0;
            }
            finally
            {
                if (isAnadido)
                    descriptor.DangerousRelease();
            }

            bool isLeido = error == 0 && (MemoryMarshal.Read<uint>(buffer) & BloquesPedidos) != 0;
            bytes = isLeido ? checked((long)MemoryMarshal.Read<ulong>(buffer[48..]) * 512) : 0;
            return isLeido;
        }

        // STATX_MTIME | STATX_CTIME | STATX_INO | STATX_SIZE | STATX_MNT_ID
        private const uint FirmaPedida = 0x40 | 0x80 | 0x100 | 0x200 | 0x1000;

        // Lo que identifica una versión de un archivo sin leerlo (para no volver a mirar lo que no ha cambiado): montaje,
        // inodo, ctime (cambia también con los permisos o la ACL), mtime y tamaño.
        public readonly record struct Firma(ulong Montaje, ulong Inodo, long CambioSegundos, uint CambioNanos, long ModificacionSegundos, uint ModificacionNanos, ulong Longitud);

        // La firma del archivo al que lleva la ruta (statx siguiendo los enlaces); false si el núcleo no da todos sus campos.
        public static bool TryLeerFirma(string ruta, out Firma firma)
        {
            Span<byte> buffer = stackalloc byte[TamanoStatx];
            buffer.Clear();
            int resultado = Statx(DirectorioActual, ruta, 0, FirmaPedida, ref MemoryMarshal.GetReference(buffer));
            bool isLeida = resultado == 0 && (MemoryMarshal.Read<uint>(buffer) & FirmaPedida) == FirmaPedida;
            firma = isLeida ? InterpretarFirma(buffer) : default;
            return isLeida;
        }

        // struct statx (linux/stat.h): stx_ino (u64) en 32, stx_size (u64) en 40, stx_ctime en 96 y stx_mtime en 112
        // (statx_timestamp: tv_sec s64 y tv_nsec u32), stx_mnt_id (u64) en 144.
        internal static Firma InterpretarFirma(ReadOnlySpan<byte> buffer) => new(
            MemoryMarshal.Read<ulong>(buffer[144..]), MemoryMarshal.Read<ulong>(buffer[32..]),
            MemoryMarshal.Read<long>(buffer[96..]), MemoryMarshal.Read<uint>(buffer[104..]),
            MemoryMarshal.Read<long>(buffer[112..]), MemoryMarshal.Read<uint>(buffer[120..]),
            MemoryMarshal.Read<ulong>(buffer[40..]));

        private const int DirectorioActual = -100; // AT_FDCWD
        private const int SinSeguirEnlace = 0x100; // AT_SYMLINK_NOFOLLOW

        // struct statx: stx_uid (u32) en 20 (stx_gid, en 24, no cuenta), stx_mode (u16) en 28, stx_size (u64) en 40.
        internal static Estado InterpretarStatx(ReadOnlySpan<byte> buffer) =>
            new(MemoryMarshal.Read<ushort>(buffer[28..]), MemoryMarshal.Read<uint>(buffer[20..]), (long)MemoryMarshal.Read<ulong>(buffer[40..]));

        public static uint UsuarioEfectivo() => GetEuid();

        // struct passwd de glibc y de musl.
        [StructLayout(LayoutKind.Sequential)]
        private struct EntradaUsuario
        {
            public nint Nombre;
            public nint Contrasena;
            public uint Usuario;
            public uint Grupo;
            public nint Descripcion;
            public nint Directorio;
            public nint Shell;
        }

        private const int ErrorSinSitio = 34; // ERANGE
        private const int MaxTextosUsuario = 1024 * 1024;

        // El directorio personal del usuario del proceso en la base de usuarios (getpwuid_r), que puede no ser $HOME; null si el
        // usuario no está en ella o no se pudo leer.
        public static string? DirectorioPersonal()
        {
            for (int tamano = 1024; tamano <= MaxTextosUsuario; tamano *= 4)
            {
                // Los punteros de la entrada llevan a estos bytes: fijados, y vivos hasta haberlos leído.
                byte[] textos = GC.AllocateUninitializedArray<byte>(tamano, pinned: true);
                int error = GetPwUid(GetUid(), out EntradaUsuario entrada, ref MemoryMarshal.GetArrayDataReference(textos), (nuint)tamano, out nint encontrada);
                if (error == ErrorSinSitio)
                    continue;

                string? directorio = error == 0 && encontrada != 0 ? Marshal.PtrToStringUTF8(entrada.Directorio) : null;
                GC.KeepAlive(textos);
                return directorio;
            }

            return null;
        }

        // SIGKILL a todo un grupo de procesos (kill(-grupo)); false si ya no queda ninguno (ESRCH) u otro error.
        public static bool MatarGrupo(int grupo) => grupo > 1 && Kill(-grupo, SenalMatar) == 0;

        [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static partial int Open(string ruta, int flags);

        [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static partial int Statx(int directorio, string ruta, int flags, uint campos, ref byte buffer);

        private const int SenalMatar = 9; // SIGKILL

        [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
        private static partial int Kill(int proceso, int senal);

        [LibraryImport("libc", EntryPoint = "geteuid")]
        private static partial uint GetEuid();

        [LibraryImport("libc", EntryPoint = "getuid")]
        private static partial uint GetUid();

        [LibraryImport("libc", EntryPoint = "getpwuid_r")]
        private static partial int GetPwUid(uint usuario, out EntradaUsuario entrada, ref byte textos, nuint tamano, out nint encontrada);
    }
}
