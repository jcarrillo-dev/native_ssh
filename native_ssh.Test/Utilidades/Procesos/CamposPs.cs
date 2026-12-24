using System.Globalization;
using System.Text;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Los números de la salida de ps (pid, pgid, ppid) y de los ficheros de pids anotados, leídos sin esconder nada: sin
    // TryParse. Un campo que no son solo cifras, o que no cabe en int (se lee como long y, si tampoco cabe, como double,
    // para saber cuánto vale), hace fallar la prueba con un diagnóstico: el valor, la línea cruda, la salida entera, la
    // orden, la carga del momento y si el número, partido en dos, son dos pids de la misma salida (dos columnas pegadas).
    // El diagnóstico se guarda también en un archivo, cuya ruta da el mensaje.
    public static class CamposPs
    {
        // campo: el texto del campo; linea: la línea cruda de la que sale; salida: la salida entera (o el fichero); orden: la
        // orden que la produjo (o la ruta del fichero).
        public static int Entero(string campo, string nombre, string linea, string salida, string orden)
        {
            bool isCifras = campo.Length > 0;
            foreach (char c in campo)
                isCifras &= char.IsAsciiDigit(c);
            if (!isCifras)
                throw Diagnostico($"el campo {nombre} no es un número: \"{Visible(campo)}\"", campo, linea, salida, orden);

            if (campo.Length > 18)
            {
                double enorme = double.Parse(campo, NumberStyles.None, CultureInfo.InvariantCulture);
                throw Diagnostico($"el campo {nombre} no cabe en int ni en long: {enorme.ToString("R", CultureInfo.InvariantCulture)} ({campo.Length} cifras)", campo, linea, salida, orden);
            }

            long valor = long.Parse(campo, NumberStyles.None, CultureInfo.InvariantCulture);
            return valor <= int.MaxValue
                ? (int)valor
                : throw Diagnostico($"el campo {nombre} no cabe en int: {valor.ToString(CultureInfo.InvariantCulture)} ({campo.Length} cifras)", campo, linea, salida, orden);
        }

        // El fallo con el diagnóstico (campo: el número que se intenta partir en dos; vacío si no hay).
        public static InvalidDataException Diagnostico(string motivo, string campo, string linea, string salida, string orden)
        {
            StringBuilder texto = new();
            _ = texto.Append("Salida de ps inesperada: ").Append(motivo).Append('\n')
                .Append("Línea cruda: \"").Append(Visible(linea)).Append("\"\n")
                .Append("Orden: ").Append(orden).Append('\n')
                .Append("Carga (/proc/loadavg): ").Append(Leer("/proc/loadavg")).Append('\n')
                .Append("pid_max: ").Append(Leer("/proc/sys/kernel/pid_max")).Append("; último pid: ").Append(Leer("/proc/sys/kernel/ns_last_pid")).Append('\n')
                .Append("Partido en dos (las dos mitades como pids o pgids de la misma salida): ").Append(Partir(campo, salida)).Append('\n')
                .Append("Salida entera (").Append(salida.Length.ToString(CultureInfo.InvariantCulture)).Append(" caracteres):\n").Append(salida).Append('\n');
            string ruta = Path.Combine(Path.GetTempPath(), $"ns_diag_ps_{DateTime.Now:yyyyMMdd'T'HHmmss}_{Guid.NewGuid():N}.txt");
            File.WriteAllText(ruta, texto.ToString());
            return new InvalidDataException($"{texto}Diagnóstico guardado en {ruta}");
        }

        // Las particiones del número en dos mitades sin ceros a la izquierda en las que las dos salen en las dos primeras columnas
        // de la salida (pid y pgid o ppid).
        private static string Partir(string campo, string salida)
        {
            HashSet<string> pids = [];
            foreach (string linea in salida.Split('\n'))
            {
                // Las dos primeras columnas (pid y pgid o ppid).
                string[] campos = linea.Trim().Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < Math.Min(campos.Length, 2); i++)
                    _ = pids.Add(campos[i]);
            }

            StringBuilder encontradas = new();
            for (int corte = 1; corte < campo.Length; corte++)
            {
                string a = campo[..corte];
                string b = campo[corte..];
                if (b[0] != '0' && pids.Contains(a) && pids.Contains(b))
                    _ = encontradas.Append(a).Append(" + ").Append(b).Append("; ");
            }

            return encontradas.Length > 0 ? encontradas.ToString() : "ninguna";
        }

        // Los caracteres de control, visibles (\n, \t, \0, \uXXXX).
        private static string Visible(string texto)
        {
            StringBuilder visible = new(texto.Length);
            foreach (char c in texto)
                _ = c switch
                {
                    '\n' => visible.Append("\\n"),
                    '\t' => visible.Append("\\t"),
                    '\0' => visible.Append("\\0"),
                    _ when char.IsControl(c) => visible.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture)),
                    _ => visible.Append(c)
                };
            return visible.ToString();
        }

        private static string Leer(string ruta)
        {
            try
            {
                return File.ReadAllText(ruta).Trim();
            }
            catch (IOException ex)
            {
                // Solo para el diagnóstico: se dice por qué falta el dato, sin tapar el fallo que se está describiendo.
                NativeSsh.Comun.DepuracionInterna.Escribir($"no se pudo leer {ruta}: {ex.Message}");
                return $"(no se pudo leer: {ex.Message})";
            }
        }
    }
}
