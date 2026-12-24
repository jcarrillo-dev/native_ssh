using System.Globalization;
using System.Runtime.Versioning;
using System.Text;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Cuenta las apariciones de un texto en la memoria escribible de un proceso hijo (/proc/<pid>/maps y /proc/<pid>/mem; con
    // ptrace_scope=1, el antecesor puede leerla sin privilegios). Busca el texto en UTF-8 y en UTF-16 y, si no es ASCII,
    // también escapado como en JSON (é y é, en UTF-8 y en UTF-16). Es una foto: no ve lo que pasó entre medias.
    public sealed record AparicionMemoria(string Forma, long Direccion, string Region, byte[] Contexto, int Inicio);

    [SupportedOSPlatform("linux")]
    public static class EscanerMemoria
    {
        private const int Bloque = 1 << 20;

        // Las formas en que se busca el texto: nombre y bytes.
        public static List<(string Forma, byte[] Bytes)> Formas(string texto)
        {
            List<(string, byte[])> formas = [("utf8", Encoding.UTF8.GetBytes(texto)), ("utf16", Encoding.Unicode.GetBytes(texto))];
            bool isAscii = true;
            foreach (char c in texto)
                isAscii &= c < 128;
            if (isAscii)
                return formas;

            foreach (bool isMayusculas in new[] { false, true })
            {
                StringBuilder escapado = new();
                foreach (char c in texto)
                    _ = c < 128 ? escapado.Append(c) : escapado.Append("\\u").Append(((int)c).ToString(isMayusculas ? "X4" : "x4", CultureInfo.InvariantCulture));
                string forma = isMayusculas ? "escapado_mayusculas" : "escapado_minusculas";
                formas.Add((forma + "_utf8", Encoding.UTF8.GetBytes(escapado.ToString())));
                formas.Add((forma + "_utf16", Encoding.Unicode.GetBytes(escapado.ToString())));
            }

            return formas;
        }

        // Cada aparición: la forma, la dirección y la región (nombre de /proc/<pid>/maps), con unos bytes de contexto.
        public static List<string> Buscar(int pid, string texto)
        {
            List<string> apariciones = [];
            foreach (AparicionMemoria aparicion in Buscar(pid, Formas(texto)))
                apariciones.Add($"{aparicion.Forma} en 0x{aparicion.Direccion:x} ({aparicion.Region}): {Convert.ToHexString(aparicion.Contexto)}");
            return apariciones;
        }

        // Lo mismo con las formas ya hechas (varias agujas en una sola pasada por la memoria): cada aparición lleva los bytes de
        // alrededor y dónde empieza en ellos la aguja, para leer lo que la sigue.
        public static List<AparicionMemoria> Buscar(int pid, IReadOnlyList<(string Forma, byte[] Bytes)> formas)
        {
            int solape = 0;
            foreach ((string _, byte[] bytes) in formas)
                solape = Math.Max(solape, bytes.Length);

            List<AparicionMemoria> apariciones = [];
            byte[] bufer = new byte[Bloque + solape];
            using FileStream memoria = new($"/proc/{pid}/mem", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, false);
            foreach (string linea in File.ReadAllLines($"/proc/{pid}/maps"))
            {
                string[] partes = linea.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string region = partes.Length > 5 ? partes[5] : "[anon]";
                if (!partes[1].StartsWith("rw", StringComparison.Ordinal) || region.StartsWith("[vvar", StringComparison.Ordinal) || region.StartsWith("[vsyscall", StringComparison.Ordinal))
                    continue;

                string[] rango = partes[0].Split('-');
                long inicio = long.Parse(rango[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                long fin = long.Parse(rango[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                for (long posicion = inicio; posicion < fin; posicion += Bloque)
                {
                    int pedir = (int)Math.Min(Bloque + solape, fin - posicion);
                    int leidos;
                    try
                    {
                        memoria.Position = posicion;
                        leidos = memoria.Read(bufer, 0, pedir);
                    }
                    catch (IOException ex)
                    {
                        // Flujo normal: la región dejó de ser legible (el proceso la liberó); se pasa a la siguiente.
                        NativeSsh.Comun.DepuracionInterna.Escribir($"región ilegible en {posicion}: {ex.Message}");
                        break;
                    }

                    ReadOnlySpan<byte> vista = bufer.AsSpan(0, leidos);
                    foreach ((string forma, byte[] bytes) in formas)
                    {
                        int desde = 0;
                        int indice;
                        while ((indice = vista[desde..].IndexOf(bytes)) >= 0)
                        {
                            int absoluto = desde + indice;
                            // Lo que empieza en el solape lo cuenta el bloque siguiente.
                            if (absoluto < Bloque)
                            {
                                int contextoInicio = Math.Max(0, absoluto - 32);
                                int contextoFin = Math.Min(leidos, absoluto + bytes.Length + 32);
                                apariciones.Add(new AparicionMemoria(forma, posicion + absoluto, region, vista[contextoInicio..contextoFin].ToArray(), absoluto - contextoInicio));
                            }

                            desde = absoluto + 1;
                        }
                    }

                    if (leidos < pedir)
                        break;
                }
            }

            return apariciones;
        }
    }
}
