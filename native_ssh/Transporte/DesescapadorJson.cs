using System.Diagnostics;
using System.Text.Unicode;

namespace NativeSsh.Transporte
{
    // Desescapa en flujo el interior de una cadena JSON (los bytes entre comillas, tal como llegaron) y escribe sus bytes
    // UTF-8 en un Stream, por trozos de un búfer que da quien llama: sin un búfer del tamaño del valor, que es lo que pide
    // Utf8JsonReader.CopyString (y un token de cadena no se puede leer partido). Lo usa ContenidosEntrantes para volcar el
    // 'contenido' grande de ssh_write_file a un archivo de la bandeja.
    // Da los mismos bytes que System.Text.Json (DesescapadorJsonTests lo compara con CopyString): el UTF-8 sin escapes tal
    // cual; \" \\ \/ \b \f \n \r \t; \uXXXX en UTF-8 (\u0000 es un NUL) y un par sustituto escapado en un solo carácter de 4
    // bytes. Falla cerrado: un escape que no es válido, un sustituto suelto, un control sin escapar, una comilla sin escapar o
    // UTF-8 no válido lanzan InvalidDataException (los transportes ya rechazan esos mensajes, DetectorClavesRepetidas: esto
    // no supone que nadie lo haya mirado antes).
    internal static class DesescapadorJson
    {
        // El carácter más largo en UTF-8: el trozo debe poder guardarlo entero.
        public const int MinTrozo = 4;

        // Devuelve cuántos bytes ha escrito en 'destino'. 'trozo' es el búfer de paso (al menos MinTrozo bytes); queda con
        // datos del valor: quien llama lo pone a cero si hace falta.
        public static long Escribir(ReadOnlySpan<byte> crudo, Stream destino, Span<byte> trozo)
        {
            Debug.Assert(trozo.Length >= MinTrozo, "el trozo guarda al menos un carácter entero");
            long total = 0;
            int lleno = 0;
            int i = 0;
            while (i < crudo.Length)
            {
                int barra = crudo[i..].IndexOf((byte)'\\');
                int fin = barra < 0 ? crudo.Length : i + barra;
                // Entre escapes, UTF-8 tal cual: '\\' es ASCII, así que nunca parte un carácter.
                ReadOnlySpan<byte> literal = crudo[i..fin];
                if (literal.IndexOfAnyInRange((byte)0, (byte)0x1F) >= 0 || literal.IndexOf((byte)'"') >= 0)
                    throw new InvalidDataException("La cadena JSON tiene un carácter de control o una comilla sin escapar.");
                if (!Utf8.IsValid(literal))
                    throw new InvalidDataException("La cadena JSON tiene UTF-8 no válido.");

                while (!literal.IsEmpty)
                {
                    int cabe = Math.Min(literal.Length, trozo.Length - lleno);
                    literal[..cabe].CopyTo(trozo[lleno..]);
                    lleno += cabe;
                    literal = literal[cabe..];
                    if (lleno == trozo.Length)
                        total += Vaciar(destino, trozo, ref lleno);
                }

                i = fin;
                if (i == crudo.Length)
                    break;

                if (trozo.Length - lleno < MinTrozo)
                    total += Vaciar(destino, trozo, ref lleno);
                lleno += Escape(crudo, ref i, trozo[lleno..]);
            }

            total += Vaciar(destino, trozo, ref lleno);
            return total;
        }

        private static int Vaciar(Stream destino, Span<byte> trozo, ref int lleno)
        {
            int escritos = lleno;
            if (escritos > 0)
                destino.Write(trozo[..escritos]);
            lleno = 0;
            return escritos;
        }

        // El escape que empieza en crudo[i] ('\\'), escrito en 'destino' (con sitio para 4 bytes). Avanza i hasta después de él.
        private static int Escape(ReadOnlySpan<byte> crudo, ref int i, Span<byte> destino)
        {
            if (i + 1 >= crudo.Length)
                throw new InvalidDataException("La cadena JSON termina en una barra sin escape.");

            byte letra = crudo[i + 1];
            byte simple = letra switch
            {
                (byte)'"' => (byte)'"',
                (byte)'\\' => (byte)'\\',
                (byte)'/' => (byte)'/',
                (byte)'b' => (byte)'\b',
                (byte)'f' => (byte)'\f',
                (byte)'n' => (byte)'\n',
                (byte)'r' => (byte)'\r',
                (byte)'t' => (byte)'\t',
                _ => 0
            };
            if (letra != (byte)'u')
            {
                if (simple == 0)
                    throw new InvalidDataException("La cadena JSON tiene un escape que no existe.");
                destino[0] = simple;
                i += 2;
                return 1;
            }

            int unidad = Unidad(crudo, i);
            i += 6;
            if (unidad is >= 0xDC00 and <= 0xDFFF)
                throw new InvalidDataException("La cadena JSON tiene la segunda mitad de un par sustituto suelta.");

            int punto = unidad;
            if (unidad is >= 0xD800 and <= 0xDBFF)
            {
                if (i + 1 >= crudo.Length || crudo[i] != (byte)'\\' || crudo[i + 1] != (byte)'u')
                    throw new InvalidDataException("La cadena JSON tiene la primera mitad de un par sustituto suelta.");
                int baja = Unidad(crudo, i);
                if (baja is < 0xDC00 or > 0xDFFF)
                    throw new InvalidDataException("La cadena JSON tiene la primera mitad de un par sustituto suelta.");
                i += 6;
                punto = 0x10000 + ((unidad - 0xD800) << 10) + (baja - 0xDC00);
            }

            return new System.Text.Rune(punto).EncodeToUtf8(destino);
        }

        // Los cuatro dígitos hexadecimales de un \uXXXX que empieza en crudo[i].
        private static int Unidad(ReadOnlySpan<byte> crudo, int i)
        {
            if (i + 6 > crudo.Length)
                throw new InvalidDataException("La cadena JSON tiene un escape \\u incompleto.");

            int valor = 0;
            foreach (byte b in crudo.Slice(i + 2, 4))
            {
                int digito = b switch
                {
                    >= (byte)'0' and <= (byte)'9' => b - '0',
                    >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
                    >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
                    _ => throw new InvalidDataException("La cadena JSON tiene un escape \\u con un dígito que no es hexadecimal.")
                };
                valor = (valor << 4) | digito;
            }

            return valor;
        }
    }
}
