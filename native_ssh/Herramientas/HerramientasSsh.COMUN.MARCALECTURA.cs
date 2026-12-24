using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace NativeSsh.Herramientas
{
    // Marca de resultado de las cuatro lecturas (ssh_read_file, ssh_search, ssh_find, ssh_list_dir): su script la escribe
    // siempre en stdout cuando se ejecuta, con un nonce por petición (CrearIdMarca), y EjecutarLecturaAsync la exige antes de
    // dar nada por bueno. Sin ella, una salida vacía no es «el archivo está vacío» ni «no hay coincidencias»: el script no se
    // ejecutó (o no entero) y es un error. Se busca sobre los bytes de stdout, sin copiarlos, y solo se decodifica lo que va
    // detrás (o delante) de la marca:
    // - Inicio (ssh_read_file, ssh_search): la primera vez que aparece; lo de delante es lo que escribió el perfil antes del
    //   script (un 'echo' en ~/.bashrc) y se descarta. El nonce no puede estar en ese ruido, así que la primera aparición
    //   es la del script. Va al principio para no tocar nunca el final del contenido (sin salto final, binario o cerca del
    //   tope): con IsConservada se deja la marca (la línea del motor de ssh_search, que se interpreta después).
    // - Fin (ssh_find, ssh_list_dir): el último registro de la lista, terminado en NUL como los nombres; se quita.
    public sealed partial class HerramientasSsh
    {
        // 128 bits de RandomNumberGenerator en 32 hexadecimales en minúsculas: sin caracteres especiales para el shell ni para
        // un patrón, y ningún contenido leído ni el ruido del perfil lo pueden traer.
        internal static string CrearIdMarca()
        {
            Span<byte> bytes = stackalloc byte[16];
            RandomNumberGenerator.Fill(bytes);
            return Convert.ToHexStringLower(bytes);
        }

        internal readonly struct MarcaLectura
        {
            private readonly byte[] _bytes;
            private readonly bool _isFin;
            private readonly bool _isConservada;

            private MarcaLectura(string texto, bool isFin, bool isConservada)
            {
                Debug.Assert(texto.Length > 0, "La marca no puede estar vacía.");
                _bytes = Encoding.ASCII.GetBytes(texto);
                _isFin = isFin;
                _isConservada = isConservada;
            }

            public static MarcaLectura Inicio(string texto, bool isConservada = false) => new(texto, isFin: false, isConservada);

            public static MarcaLectura Fin(string texto) => new(texto, isFin: true, isConservada: false);

            // El tramo de 'salida' que es el resultado (sin la marca, o desde ella con IsConservada); false si no está.
            public bool TryRecortar(ReadOnlySpan<byte> salida, out Range resultado)
            {
                if (_isFin)
                {
                    bool isAlFinal = salida.EndsWith(_bytes);
                    resultado = isAlFinal ? ..(salida.Length - _bytes.Length) : default;
                    return isAlFinal;
                }

                int inicio = salida.IndexOf(_bytes);
                resultado = inicio < 0 ? default : (_isConservada ? inicio : inicio + _bytes.Length)..;
                return inicio >= 0;
            }
        }

        // La respuesta llegó con código y sin la marca de la lectura, y no es un error del propio script (código distinto de 0
        // con su mensaje en stderr, antes de llegar a la marca). Sin la marca de stdout del programa no se llega aquí:
        // SesionShell da antes el error de la salida perdida.
        private static string DescribirLecturaSinMarca(int codigo) =>
            $"La respuesta del servidor no trae la marca de su resultado (código {codigo}): el script de la lectura no llegó a ejecutarse entero, así que no hay resultado que dar (no es una respuesta vacía ni un «no se encontraron»). Vuelve a lanzar la operación; si se repite, revisa el ~/.bashrc del usuario en el servidor (un 'exit' o algo que corte los comandos que lanza sshd).";
    }
}
