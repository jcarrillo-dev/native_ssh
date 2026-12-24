using System.Globalization;
using NativeSsh.Comun;

namespace NativeSsh.Herramientas
{
    // Validación de los parámetros de ssh_logs. Ningún valor del cliente llega al servidor sin pasar por aquí: el nombre, por
    // una lista blanca estricta (por fuente) y después por una lista negra de palabras de órdenes que escriben (segunda capa,
    // con su propio mensaje); 'desde', por un formato cerrado que se reconstruye (al servidor va el texto de native_ssh, no el
    // del cliente); el filtro es un dato (el patrón literal de grep -F detrás de -e), sin controles. Después cada valor va
    // entre comillas simples escapadas (Escapar) y en la forma --opcion=valor o detrás de '--': el canal exec pasa por el
    // shell de login del usuario y escapar evita la inyección en el shell, pero no la de opciones, que cierra la lista blanca.
    public sealed partial class HerramientasSsh
    {
        internal enum FuenteLogsEnum
        {
            Systemd,
            Pm2,
            Docker,
            Podman
        }

        internal const int LineasLogsPorDefecto = 100;
        internal const int MaxLineasLogs = 2000;
        internal const int MaxLineasLogsLocal = 100_000;
        internal const int MaxCaracteresNombreLogs = 128;
        internal const int MaxCaracteresFiltroLogs = 200;
        internal const int MaxUnidadesDesdeLogs = 9999;

        // Lista negra (segunda capa, decisión del usuario: opción mixta). Las largas se buscan como subcadena, en cualquier parte
        // del nombre y sin distinguir mayúsculas (logrotate, systemd-journal-flush, podman-restart, factory-reset); las cortas,
        // como palabra, separando por cualquier carácter que no sea letra ni dígito, para no rechazar desktop, firmware ni term.
        internal static readonly string[] SubcadenasVetadasLogs = ["vacuum", "flush", "rotate", "delete", "kill", "reset", "restart", "purge", "prune", "remove", "follow"];

        internal static readonly string[] PalabrasVetadasLogs = ["stop", "rm", "exec", "sudo"];

        internal static FuenteLogsEnum ValidarFuenteLogs(string? fuente) => fuente switch
        {
            "systemd" => FuenteLogsEnum.Systemd,
            "pm2" => FuenteLogsEnum.Pm2,
            "docker" => FuenteLogsEnum.Docker,
            "podman" => FuenteLogsEnum.Podman,
            _ => throw new NativeSshException($"fuente '{Sanear(fuente ?? string.Empty)}' no es válida: usa 'systemd', 'pm2', 'docker' o 'podman'. No se ha enviado nada.")
        };

        internal static string NombreFuente(FuenteLogsEnum fuente) => fuente switch
        {
            FuenteLogsEnum.Systemd => "systemd",
            FuenteLogsEnum.Pm2 => "pm2",
            FuenteLogsEnum.Docker => "docker",
            FuenteLogsEnum.Podman => "podman",
            _ => throw new System.Diagnostics.UnreachableException($"Fuente desconocida: {fuente}")
        };

        private static string QueNombra(FuenteLogsEnum fuente) => fuente switch
        {
            FuenteLogsEnum.Systemd => "la unidad de systemd",
            FuenteLogsEnum.Pm2 => "la app de pm2",
            FuenteLogsEnum.Docker or FuenteLogsEnum.Podman => "el contenedor",
            _ => throw new System.Diagnostics.UnreachableException($"Fuente desconocida: {fuente}")
        };

        private static string Admitidos(FuenteLogsEnum fuente) => fuente == FuenteLogsEnum.Systemd
            ? "letras ASCII, dígitos, '_', '.', '@', ':' y '-'"
            : "letras ASCII, dígitos, '_', '.' y '-'";

        private static bool IsCaracterNombreLogs(FuenteLogsEnum fuente, char c) =>
            c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' or '.' or '-'
            || (fuente == FuenteLogsEnum.Systemd && c is '@' or ':');

        // El carácter rechazado, legible en el mensaje: un espacio o un invisible (que Sanear quitaría) se nombran.
        private static string DescribirCaracter(char c) =>
            char.IsControl(c) ? "(un control, p. ej. un salto de línea)"
            : c == ' ' ? "(un espacio)"
            : Sanear(c.ToString()) is { Length: > 0 } visible && !char.IsWhiteSpace(c) ? $"('{visible}')"
            : $"(U+{(int)c:X4})";

        // El nombre (unidad, app o contenedor), tal cual si es válido. Primera capa: lista blanca; segunda: lista negra.
        internal static string ValidarNombreLogs(FuenteLogsEnum fuente, string? nombre)
        {
            string que = QueNombra(fuente);
            if (string.IsNullOrEmpty(nombre))
                throw new NativeSshException($"'nombre' está vacío: indica {que}. No se ha enviado nada.");
            if (nombre.Length > MaxCaracteresNombreLogs)
                throw new NativeSshException($"'nombre' tiene {nombre.Length} caracteres; el máximo es {MaxCaracteresNombreLogs}. No se ha enviado nada.");
            foreach (char c in nombre)
                if (!IsCaracterNombreLogs(fuente, c))
                    throw new NativeSshException($"'nombre' ('{Sanear(nombre)}') lleva un carácter no admitido {DescribirCaracter(c)}: para {que} solo se admiten {Admitidos(fuente)}, sin espacios, comillas, '/', '$', ';' ni órdenes. Es un nombre, no un comando ni opciones. No se ha enviado nada.");
            if (nombre[0] is '-' or '.')
                throw new NativeSshException($"'nombre' ('{nombre}') empieza por '{nombre[0]}': {que} no puede empezar así (se tomaría por una opción o un archivo oculto). No se ha enviado nada.");
            if (nombre.Contains("..", StringComparison.Ordinal))
                throw new NativeSshException($"'nombre' ('{nombre}') lleva '..': no se admite. No se ha enviado nada.");
            if (fuente is FuenteLogsEnum.Docker or FuenteLogsEnum.Podman && !char.IsAsciiLetterOrDigit(nombre[0]))
                throw new NativeSshException($"'nombre' ('{nombre}') debe empezar por una letra o un dígito, como los nombres de contenedor. No se ha enviado nada.");

            // Segunda capa: aunque pase la lista blanca, nada que parezca una orden que escribe.
            if (nombre.Contains("--", StringComparison.Ordinal))
                throw new NativeSshException($"'nombre' ('{nombre}') lleva '--': ssh_logs no admite nada que parezca una opción. Si {que} se llama así de verdad, pídele al usuario que lo lea él. No se ha enviado nada.");
            foreach (string vetada in SubcadenasVetadasLogs)
                if (nombre.Contains(vetada, StringComparison.OrdinalIgnoreCase))
                    throw new NativeSshException($"'nombre' ('{nombre}') lleva '{vetada}', de una orden que escribe o para servicios: ssh_logs solo lee y no la admite en un nombre. Si {que} se llama así de verdad, pídele al usuario que lo lea él. No se ha enviado nada.");
            int inicio = 0;
            for (int i = 0; i <= nombre.Length; i++)
            {
                if (i < nombre.Length && char.IsAsciiLetterOrDigit(nombre[i]))
                    continue;

                ReadOnlySpan<char> palabra = nombre.AsSpan(inicio, i - inicio);
                foreach (string vetada in PalabrasVetadasLogs)
                    if (palabra.Equals(vetada, StringComparison.OrdinalIgnoreCase))
                        throw new NativeSshException($"'nombre' ('{nombre}') lleva la palabra '{vetada}', de una orden que escribe o para servicios: ssh_logs solo lee y no la admite en un nombre. Si {que} se llama así de verdad, pídele al usuario que lo lea él. No se ha enviado nada.");
                inicio = i + 1;
            }

            return nombre;
        }

        // 'desde' en el formato de cada programa, reconstruido por native_ssh: Journalctl y Docker van al servidor; Texto, a
        // la respuesta.
        // MinutosAtras (relativo) o Fecha (ISO), para comparar 'desde' y 'hasta'; Original, el valor pedido (para el error).
        internal readonly record struct DesdeLogs(string Journalctl, string Docker, string Texto, long? MinutosAtras = null, DateTime? Fecha = null, string Original = "");

        private static readonly string[] FormatosDesde = ["yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss"];

        // null si no se pidió. Formatos cerrados: una fecha ISO (AAAA-MM-DD, con hora HH:MM o HH:MM:SS tras un espacio o una
        // 'T'; hora local del servidor) o un tiempo relativo: N min, N h o N d (N de 1 a 9999, sin espacio: '30min', '2h',
        // '1d').
        internal static DesdeLogs? ValidarDesdeLogs(string? desde) => ValidarMomentoLogs(desde, isHasta: false);

        private static DesdeLogs? ValidarMomentoLogs(string? desde, bool isHasta)
        {
            if (desde is null)
                return null;

            string parametro = isHasta ? "hasta" : "desde";
            const string Formato = "usa una fecha ISO ('2026-10-29', '2026-10-29 14:00' o '2026-10-29 14:00:00', hora local del servidor) o un tiempo relativo ('30min', '2h' o '1d'; de 1 a 9999)";
            int digitos = 0;
            while (digitos < desde.Length && char.IsAsciiDigit(desde[digitos]))
                digitos++;
            string unidad = desde[digitos..];
            if (digitos is >= 1 and <= 4 && unidad is "min" or "h" or "d")
            {
                int cantidad = int.Parse(desde.AsSpan(0, digitos), NumberStyles.None, CultureInfo.InvariantCulture);
                if (cantidad < 1)
                    throw new NativeSshException($"'{parametro}' ('{desde}') es cero: {Formato}. No se ha enviado nada.");

                string docker = unidad switch
                {
                    "min" => $"{cantidad}m",
                    "h" => $"{cantidad}h",
                    _ => $"{(long)cantidad * 24}h"
                };
                string texto = isHasta
                    ? unidad switch
                    {
                        "min" => $"hasta hace {cantidad} min",
                        "h" => $"hasta hace {cantidad} h",
                        _ => $"hasta hace {cantidad} días"
                    }
                    : unidad switch
                    {
                        "min" => $"los últimos {cantidad} min",
                        "h" => $"las últimas {cantidad} h",
                        _ => $"los últimos {cantidad} días"
                    };
                long minutos = unidad switch
                {
                    "min" => cantidad,
                    "h" => cantidad * 60L,
                    _ => cantidad * 1440L
                };
                return new DesdeLogs($"-{cantidad}{unidad}", docker, texto, MinutosAtras: minutos, Original: desde);
            }

            return DateTime.TryParseExact(desde, FormatosDesde, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime fecha)
                ? new DesdeLogs(fecha.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), fecha.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), $"{parametro} el {fecha.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} (hora local del servidor)", Fecha: fecha, Original: desde)
                : throw new NativeSshException($"'{parametro}' ('{Sanear(desde)}') no tiene un formato admitido: {Formato}. No se ha enviado nada.");
        }

        // 'hasta', con los mismos formatos que 'desde' ('30min' es «hasta hace 30 min»). null si no se pidió.
        internal static DesdeLogs? ValidarHastaLogs(string? hasta) => ValidarMomentoLogs(hasta, isHasta: true);

        // 'hasta' no puede ser anterior a 'desde' cuando se pueden comparar sin el reloj del servidor: los dos relativos (más
        // tiempo atrás es antes) o las dos fechas (hora local del servidor las dos). Uno relativo y otro fecha no se comparan:
        // haría falta la hora del servidor.
        internal static void ExigirHastaNoAnterior(DesdeLogs? desde, DesdeLogs? hasta)
        {
            if (desde is not { } d || hasta is not { } h)
                return;

            bool isAnterior = d.MinutosAtras is { } md && h.MinutosAtras is { } mh ? mh > md
                : d.Fecha is { } fd && h.Fecha is { } fh && fh < fd;
            if (isAnterior)
                throw new NativeSshException($"'hasta' ('{h.Original}') es anterior a 'desde' ('{d.Original}'): no hay nada entre los dos. No se ha enviado nada.");
        }

        // El filtro: texto literal (grep -F), sin controles (un salto de línea serían dos patrones) y acotado. null si no se pidió.
        internal static string? ValidarFiltroLogs(string? filtro)
        {
            if (filtro is null)
                return null;
            if (filtro.Length == 0)
                throw new NativeSshException("'filtro' está vacío: omítelo para no filtrar. No se ha enviado nada.");
            if (filtro.Length > MaxCaracteresFiltroLogs)
                throw new NativeSshException($"'filtro' tiene {filtro.Length} caracteres; el máximo es {MaxCaracteresFiltroLogs}. No se ha enviado nada.");
            foreach (char c in filtro)
                if (char.IsControl(c))
                    throw new NativeSshException("'filtro' lleva un carácter de control (p. ej. un salto de línea o un tabulador): es un texto literal de una sola línea. No se ha enviado nada.");
            return filtro;
        }

        // El nombre de los archivos de una app de pm2: pm2 cambia por '-' todo lo que no sea letra ASCII, dígito, '.' o '-'
        // (Common.prepareAppConf: name.replace(/[^a-zA-Z0-9\\.\\-]/g, '-')). Con la lista blanca, solo cambia '_'.
        internal static string NombreArchivoPm2(string app) => app.Replace('_', '-');
    }
}
