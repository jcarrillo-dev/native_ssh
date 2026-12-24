using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Comun;
using NativeSsh.Seguridad.Permisos;
using NativeSsh.Sistema;

// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props): las API de Unix que usa no
// llegan nunca a un binario de Windows.
#pragma warning disable CA1416

namespace NativeSsh.Seguridad.Bandeja
{
    // Lo de Linux de la bandeja: el tipo, el dueño y los permisos se leen con statx sin seguir enlaces (InteropLinux), y el
    // archivo de la subida se abre con O_NOFOLLOW | O_NONBLOCK y se comprueba en el descriptor ya abierto.
    public sealed partial class BandejaLocal
    {
        private const int Sticky = 0x200; // 01000
        private const int PermisosTodos = 0x1FF; // 0777
        private const int SoloDueno = 0x1C0; // 0700
        private const UnixFileMode ModoDirectorio = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        private static partial void AsegurarDirectorioPropio(string ruta, bool isComprobarPadre)
        {
            uint usuario = InteropLinux.UsuarioEfectivo();
            if (isComprobarPadre && Path.GetDirectoryName(ruta) is { } padre)
            {
                if (!InteropLinux.TryLeerEstadoRuta(padre, out InteropLinux.Estado estadoPadre, out int errorPadre))
                    throw new NativeSshException($"No se pudo comprobar el directorio temporal {padre} de la bandeja: {Describir(errorPadre)}. Define {Variable} con la ruta de un directorio propio.");
                if ((estadoPadre.Modo & Sticky) == 0 && estadoPadre.Dueno != usuario)
                    throw new NativeSshException($"El directorio temporal {padre} no tiene el bit sticky ni es tuyo: otro usuario podría sustituir la bandeja ({ruta}). Define {Variable} con la ruta de un directorio propio.");
            }

            // En el disco de Windows (DiscoWindows): se mira antes de crear nada (la propia ruta o, si no existe, su padre).
            if (DiscoWindows.IsDiscoWindows(Directory.Exists(ruta) ? ruta : Path.GetDirectoryName(ruta) ?? ruta))
                throw new NativeSshException(DiscoWindows.Motivo("La bandeja", ruta, $"Define {Variable} con una ruta del sistema de archivos de Linux"));

            bool isCreado = false;
            if (!InteropLinux.TryLeerEstadoRuta(ruta, out InteropLinux.Estado estado, out int error))
            {
                if (error != InteropLinux.ErrorNoExiste)
                    throw new NativeSshException($"No se pudo comprobar el directorio de la bandeja {ruta}: {Describir(error)}.");

                try
                {
                    _ = Directory.CreateDirectory(ruta, ModoDirectorio);
                    File.SetUnixFileMode(ruta, ModoDirectorio);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Relanza con el motivo: quien llama lo dice (o usa el shell para lo pequeño).
                    DepuracionInterna.Escribir($"no se pudo crear la bandeja {ruta}: {ex.GetType().Name}: {ex.Message}");
                    throw new NativeSshException($"No se pudo crear el directorio de la bandeja {ruta}: {ex.Message}");
                }

                isCreado = true;
                if (!InteropLinux.TryLeerEstadoRuta(ruta, out estado, out error))
                    throw new NativeSshException($"No se pudo comprobar el directorio de la bandeja {ruta}: {Describir(error)}.");
            }

            // En el disco de Windows en WSL sin 'metadata', chmod no surte efecto (y uno recién creado ya sale 0777): el consejo
            // lo dice, también para el recién creado.
            // En el disco de Windows (DiscoWindows): también la recién creada.
            if (DiscoWindows.IsDiscoWindows(ruta))
                throw new NativeSshException(DiscoWindows.Motivo("La bandeja", ruta, $"Define {Variable} con una ruta del sistema de archivos de Linux"));

            string arreglo = isCreado ? string.Empty : $" Arréglalo (p. ej. 'chmod 700 {ruta}' si es tuyo) o define {Variable} con otra ruta.";
            int tipo = estado.Modo & InteropLinux.TipoMascara;
            if (tipo == InteropLinux.TipoEnlace)
                throw new NativeSshException($"El directorio de la bandeja {ruta} es un enlace simbólico: no se usa.{arreglo}");
            if (tipo != InteropLinux.TipoDirectorio)
                throw new NativeSshException($"{ruta} existe y no es un directorio: no se puede usar como bandeja.{arreglo}");
            if (estado.Dueno != usuario)
                throw new NativeSshException($"El directorio de la bandeja {ruta} es del usuario con uid {estado.Dueno}, no del que ejecuta native_ssh (uid {usuario}): no se usa.{arreglo}");
            if ((estado.Modo & PermisosTodos) != SoloDueno)
                throw new NativeSshException($"El directorio de la bandeja {ruta} tiene permisos {Convert.ToString(estado.Modo & 0xFFF, 8).PadLeft(4, '0')}, no 0700: otros usuarios podrían ver o cambiar lo que contiene.{arreglo}");
        }

        private static partial void CrearDirectorioPropio(string ruta)
        {
            _ = Directory.CreateDirectory(ruta, ModoDirectorio);
            File.SetUnixFileMode(ruta, ModoDirectorio);
        }

        private static partial SafeFileHandle AbrirSinSeguir(string ruta, string nombre, out long tamano)
        {
            SafeFileHandle descriptor = InteropLinux.AbrirSinSeguirEnlace(ruta, out int error);
            if (error != 0)
            {
                descriptor.Dispose();
                throw new NativeSshException(error switch
                {
                    InteropLinux.ErrorEnlace => $"'{nombre}' es un enlace simbólico en la bandeja de envío: no se siguen enlaces. Copia allí el archivo real.",
                    InteropLinux.ErrorNoExiste => $"No existe '{nombre}' en la bandeja de envío ({ruta}). Copia allí el archivo que quieras subir.",
                    _ => $"No se pudo abrir '{nombre}' en la bandeja de envío ({ruta}): {Describir(error)}."
                });
            }

            if (!InteropLinux.TryLeerEstado(descriptor, out InteropLinux.Estado estado, out int errorEstado))
            {
                descriptor.Dispose();
                throw new NativeSshException($"No se pudo comprobar '{nombre}' en la bandeja de envío: {Describir(errorEstado)}.");
            }

            if ((estado.Modo & InteropLinux.TipoMascara) != InteropLinux.TipoFichero)
            {
                descriptor.Dispose();
                throw new NativeSshException($"'{nombre}' en la bandeja de envío no es un archivo regular (es un directorio, una FIFO, un socket o un dispositivo): solo se suben archivos.");
            }

            tamano = estado.Longitud;
            return descriptor;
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

        // Como la subida: sin seguir un enlace y sin bloquearse (O_NONBLOCK: una FIFO sin escritor), y solo si el descriptor es
        // de un archivo regular.
        public static partial SafeFileHandle? AbrirBaseBajada(string ruta)
        {
            SafeFileHandle descriptor = InteropLinux.AbrirSinSeguirEnlace(ruta, out int error);
            if (error is InteropLinux.ErrorNoExiste or InteropLinux.ErrorEnlace)
            {
                descriptor.Dispose();
                return null;
            }

            if (error != 0)
            {
                descriptor.Dispose();
                throw new IOException($"No se pudo abrir '{ruta}' para usarlo de base: {Describir(error)}.", error);
            }

            if (InteropLinux.TryLeerEstado(descriptor, out InteropLinux.Estado estado, out _) && (estado.Modo & InteropLinux.TipoMascara) == InteropLinux.TipoFichero)
                return descriptor;

            DepuracionInterna.Escribir($"'{ruta}' no sirve de base: no es un archivo regular o no se pudo leer su tipo");
            descriptor.Dispose();
            return null;
        }

        private static string Describir(int error) => error == 0 ? "statx no devolvió el tipo, los permisos y el dueño" : Marshal.GetPInvokeErrorMessage(error);
    }
}
