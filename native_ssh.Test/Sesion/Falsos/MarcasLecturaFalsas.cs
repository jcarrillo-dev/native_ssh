using System.Text.RegularExpressions;

namespace NativeSsh.Test.Sesion.Falsos
{
    // Las marcas con nonce que escriben los scripts de las cuatro lecturas (HerramientasSsh.MarcaLectura), con el nonce que
    // lleva el script recibido: para que un guion del bash falso responda como el script de verdad.
    internal static partial class MarcasLecturaFalsas
    {
        // Nonce fijo para las pruebas que construyen el script a mano (ConstruirComandoBusqueda, ConstruirComandoLectura).
        public const string IdPrueba = "0123456789abcdef0123456789abcdef";

        // Prefijo de la línea del motor de ssh_search con IdPrueba.
        public const string MotorPrueba = "__NS_MOTOR_" + IdPrueba + ":";

        // Principio de la sección de ssh_search que va detrás de las líneas, con los archivos que casan y no salen enteros, con IdPrueba.
        public const string BinariosPrueba = "\0__NS_BINARIOS_" + IdPrueba + ":";

        // La salida de un script de ssh_find o ssh_list_dir sin su último registro (el de fin con 'id'), que debe estar.
        public static string QuitarFin(string salida, string id)
        {
            string fin = $"__NS_FIN_{id}__\0";
            return salida.EndsWith(fin, StringComparison.Ordinal) ? salida[..^fin.Length] : throw new InvalidOperationException($"La salida no termina con la marca de fin: {salida}");
        }

        // La respuesta de un guion con la marca que el script de una lectura escribe al ejecutarse: delante, en ssh_read_file;
        // en la línea del motor ('__NS_MOTOR:' sin nonce), en ssh_search; detrás, en ssh_find y ssh_list_dir si terminan con
        // 0 (con otro código, su error sale antes de llegar a la marca). Otros scripts, tal cual.
        public static RespuestaFalsa Marcar(string script, RespuestaFalsa respuesta)
        {
            if (script.Contains("__NS_LECTURA_", StringComparison.Ordinal))
            {
                string marca = Lectura(script);
                return respuesta with { Salida = marca + respuesta.Salida, Bytes = respuesta.Bytes is { } bytes ? [.. System.Text.Encoding.ASCII.GetBytes(marca), .. bytes] : null };
            }

            return script.Contains("__NS_MOTOR_", StringComparison.Ordinal) ? respuesta with { Salida = respuesta.Salida.Replace("__NS_MOTOR:", Motor(script), StringComparison.Ordinal) }
                : script.Contains("__NS_FIN_", StringComparison.Ordinal) && respuesta.Codigo == 0 ? respuesta with { Salida = respuesta.Salida + Fin(script) }
                : respuesta;
        }

        // ssh_read_file: la línea del principio.
        public static string Lectura(string script) => $"__NS_LECTURA_{Id(script, NonceLectura())}__\n";

        // ssh_search: el prefijo de la línea del motor.
        public static string Motor(string script) => $"__NS_MOTOR_{Id(script, NonceMotor())}:";

        // ssh_find y ssh_list_dir: el último registro.
        public static string Fin(string script) => $"__NS_FIN_{Id(script, NonceFin())}__\0";

        private static string Id(string script, Regex nonce) => nonce.Match(script) is { Success: true } encontrado
            ? encontrado.Groups[1].Value
            : throw new InvalidOperationException($"El script no lleva la marca ({nonce}).");

        [GeneratedRegex("__NS_LECTURA_([0-9a-f]{32})__")]
        private static partial Regex NonceLectura();

        [GeneratedRegex("__NS_MOTOR_([0-9a-f]{32}):")]
        private static partial Regex NonceMotor();

        [GeneratedRegex("__NS_FIN_([0-9a-f]{32})__")]
        private static partial Regex NonceFin();
    }
}
