using System.Globalization;
using System.Linq;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Procesos que la propia prueba anota al lanzarlos (su pid o su grupo de procesos, en un fichero propio), para comprobar
    // si siguen vivos y matarlos sin buscarlos por su línea de órdenes: un pkill o un pgrep con patrón alcanzaría también
    // los procesos de otras copias de la suite o del usuario que coincidieran. El servidor de las pruebas es esta misma
    // máquina, así que lo que se anota en el servidor se lee aquí.
    public sealed class ProcesosAnotados(string fichero) : IDisposable
    {
        public ProcesosAnotados()
            : this(Path.Combine(Path.GetTempPath(), $"ns_pids_{Guid.NewGuid():N}"))
        {
        }

        public string Fichero { get; } = fichero;

        // Con los procesos de otra cuenta (la de pruebas), la orden de kill va por una sesión suya; sin esto, aquí.
        public Action<string>? EnviarKill { get; init; }

        // Las anotaciones llevan el instante de arranque de cada pid (o, la de un grupo, el instante de la anotación), y las
        // señales solo van a lo que sigue siendo lo anotado: un pid que terminó puede ser ya de otro proceso del usuario.

        // Al principio de un script de bash: anota su grupo de procesos, que heredan los procesos que lance aunque queden
        // huérfanos (en los canales exec, el que crean 'timeout' o el watchdog para el script), con el instante de la anotación
        // en ticks desde el arranque del sistema (/proc/uptime): Matar solo manda la señal al grupo si el proceso con ese
        // número, si existe, arrancó antes (es su líder, no otro que tomó el número después). En una subshell y sin comillas
        // dobles: no toca las variables ni los argumentos del script.
        public string AnotarGrupo => $"(g=$(ps -o pgid= -p $$); read -r u _ < /proc/uptime; case $g in *[0-9]*) echo g $g ${{u%.*}}${{u#*.}} >> '{Fichero}' ;; esac); ";

        // Tras un 'orden &' en bash: anota el pid del proceso en segundo plano y su instante de arranque.
        public string AnotarUltimo => $"n=$!; echo p $n {InstanteDe("$n")} >> '{Fichero}'";

        // Ejecuta la orden en una subshell que anota su pid y su instante de arranque y se sustituye por ella: el proceso de la
        // orden es el anotado y cuelga del shell igual que una orden simple.
        public string Ejecutar(string orden) => $"(n=$BASHPID; echo p $n {InstanteDe("$n")} >> '{Fichero}'; exec {orden})";

        // El script de 'sh -c' que anota su pid y su instante de arranque y ejecuta la orden en su lugar, para un shell que no
        // sea bash (sin comillas: va dentro de un ssh_config).
        public string ScriptSh(string orden) => $"echo p $$ {InstanteDe("$$")} >> {Fichero}; exec {orden}";

        // En sh, la función que da el instante de arranque de un pid (vacío si ya no está), para las órdenes de las señales.
        private const string FuncionInstante = "nsi() { l=$(cat /proc/$1/stat 2>/dev/null) || return 0; l=${l##*) }; set -- $l; echo ${20}; };";

        // El instante de arranque de un pid en sh: el campo 22 de /proc/<pid>/stat (ticks desde el arranque del sistema), el
        // vigésimo tras el último ') ' porque el nombre puede llevar espacios y paréntesis. Sin comillas, para que valga también
        // dentro de un ssh_config; vacío si el proceso ya no está.
        private static string InstanteDe(string pid) => $"$(read -r l 2>/dev/null < /proc/{pid}/stat && l=${{l##*) }} && set -- $l && echo ${{20}})";

        internal const string OrdenPs = "ps -e -o pid=,pgid=,stat=,args=";

        // Los procesos vivos (no zombis) anotados o de un grupo anotado, con su línea de órdenes.
        public IReadOnlyList<(int Pid, string Orden)> Vivos()
        {
            (Dictionary<int, string?> pids, Dictionary<int, string?> grupos) = Leer();
            List<(int, string)> vivos = [];
            if (pids.Count == 0 && grupos.Count == 0)
                return vivos;

            foreach ((int pid, int grupo, string estado, string orden) in LeerPs(BashLocal.Ejecutar(OrdenPs), OrdenPs))
                if (IsVivo(estado, grupo) && (pids.ContainsKey(pid) || grupos.ContainsKey(grupo)))
                    vivos.Add((pid, orden));

            return vivos;
        }

        // Un proceso vivo: ni zombi (Z) ni muriendo (X, o ya sin grupo).
        internal static bool IsVivo(string estado, int grupo) => !estado.StartsWith('Z') && !estado.StartsWith('X') && grupo != -1;

        // El pgid de un proceso que está muriendo: ps lo escribe como -1 en entero sin signo de 32 bits. Es la causa de la
        // OverflowException que se vio al leer ps con carga alta. El núcleo lo da en cuanto el proceso suelta sus señales, antes de que su
        // estado cambie: casi siempre se ve con X, y una vez con R («712959 4294967295 R<+ [ssh]»). Solo exactamente este valor se lee como
        // -1; cualquier otro número que no quepa sigue fallando con el diagnóstico.
        private const string GrupoDeProcesoMuriendo = "4294967295";

        // Las líneas de OrdenPs: pid, grupo, estado y línea de órdenes. Una línea sin los tres primeros campos o con un número
        // que no se puede leer o no cabe en int hace fallar la prueba con el diagnóstico (CamposPs): nunca se salta.
        internal static List<(int Pid, int Grupo, string Estado, string Orden)> LeerPs(string salida, string orden)
        {
            List<(int, int, string, string)> procesos = [];
            foreach (string linea in salida.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] campos = linea.Trim().Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
                if (campos.Length < 3)
                    throw CamposPs.Diagnostico($"la línea tiene {campos.Length.ToString(CultureInfo.InvariantCulture)} campos (se esperan pid, pgid, stat y args)", string.Empty, linea, salida, orden);
                int pid = CamposPs.Entero(campos[0], "pid", linea, salida, orden);
                int grupo = campos[1] == GrupoDeProcesoMuriendo ? -1 : CamposPs.Entero(campos[1], "pgid", linea, salida, orden);
                procesos.Add((pid, grupo, campos[2], campos.Length == 4 ? campos[3].Trim() : string.Empty));
            }

            return procesos;
        }

        // Los vivos cuya línea de órdenes cumple la condición.
        public string[] Vivos(Func<string, bool> isElegido) => [.. Vivos().Where(v => isElegido(v.Orden)).Select(v => v.Pid.ToString(CultureInfo.InvariantCulture))];

        // Manda la señal a cada pid y a cada grupo anotados (los que ya no existen se ignoran).
        // Límite: un grupo cuyo líder ya terminó se da por el anotado (el número de un grupo con miembros vivos no se vuelve a
        // dar: solo sería otro si el grupo entero terminó, el número se dio de nuevo y su nuevo líder también terminó), y entre
        // la comprobación y la señal pasa un instante. Lo anotado sin instante (el proceso ya no estaba) no recibe nada.
        public void Matar(string senal = "KILL")
        {
            (Dictionary<int, string?> pids, Dictionary<int, string?> grupos) = Leer();
            List<string> entradas = [.. pids.Where(p => p.Value is not null).Select(p => $"'p {p.Key.ToString(CultureInfo.InvariantCulture)} {p.Value}'"),
                .. grupos.Where(g => g.Value is not null).Select(g => $"'g {g.Key.ToString(CultureInfo.InvariantCulture)} {g.Value}'")];
            if (entradas.Count == 0)
                return;
            string orden = $"{FuncionInstante} for e in {string.Join(' ', entradas)}; do set -- $e; t=$(nsi $2); case $1 in p) [ \"$t\" = \"$3\" ] && kill -{senal} -- $2 2>/dev/null ;; g) {{ [ -z \"$t\" ] || [ \"$t\" -le \"$3\" ]; }} && kill -{senal} -- -$2 2>/dev/null ;; esac; done; true";
            if (EnviarKill is { } enviar)
                enviar(orden);
            else
                _ = BashLocal.Ejecutar(orden);
        }

        // Manda la señal a los hijos de cada pid anotado que sigue siendo ese proceso (p. ej. el 'sleep' que lanza un
        // 'flock … sleep' anotado).
        public void MatarHijos(string senal = "TERM")
        {
            (Dictionary<int, string?> pids, _) = Leer();
            List<string> entradas = [.. pids.Where(p => p.Value is not null).Select(p => $"'{p.Key.ToString(CultureInfo.InvariantCulture)} {p.Value}'")];
            if (entradas.Count > 0)
                _ = BashLocal.Ejecutar($"{FuncionInstante} for e in {string.Join(' ', entradas)}; do set -- $e; [ \"$(nsi $1)\" = \"$2\" ] && pkill -{senal} -P $1; done; true");
        }

        // El instante de arranque de un pid de esta máquina (campo 22 de /proc/<pid>/stat), para comprobar antes de una señal
        // que sigue siendo el mismo proceso (SiSigueSiendo).
        public static string InstanteArranque(int pid)
        {
            string linea = File.ReadAllText($"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat");
            return linea[(linea.LastIndexOf(')') + 2)..].Split(' ')[19];
        }

        // Si el pid arrancó a 'margen' o menos de 'instante' (UTC): su instante de arranque (ticks desde el arranque del sistema, a
        // 100 por segundo, USER_HZ en Linux) más el btime de /proc/stat. Para un pid que anotó otro programa en un fichero (el
        // pause.pid de podman): la hora del fichero es la de la anotación. False si ya no está.
        public static bool IsArrancadoCercaDe(int pid, DateTime instante, TimeSpan margen)
        {
            string ruta = $"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/stat";
            if (!File.Exists(ruta))
                return false;
            long ticks = long.Parse(InstanteArranque(pid), CultureInfo.InvariantCulture);
            string btime = File.ReadLines("/proc/stat").First(l => l.StartsWith("btime ", StringComparison.Ordinal));
            DateTime arranque = DateTime.UnixEpoch.AddSeconds(long.Parse(btime[6..], CultureInfo.InvariantCulture)).AddTicks(ticks * (TimeSpan.TicksPerSecond / 100));
            return (arranque - instante.ToUniversalTime()).Duration() <= margen;
        }

        // Una orden de bash que solo corre si el pid sigue siendo el proceso de ese instante de arranque.
        public static string SiSigueSiendo(int pid, string instante, string orden) =>
            $"{FuncionInstante} if [ \"$(nsi {pid.ToString(CultureInfo.InvariantCulture)})\" = \"{instante}\" ]; then {orden}; fi; true";

        public void Dispose()
        {
            Matar();
            File.Delete(Fichero);
        }

        // Los pids y los grupos anotados, con su instante (null si la línea no lo trae: no reciben ninguna señal).
        private (Dictionary<int, string?> Pids, Dictionary<int, string?> Grupos) Leer()
        {
            Dictionary<int, string?> pids = [];
            Dictionary<int, string?> grupos = [];
            if (!File.Exists(Fichero))
                return (pids, grupos);

            string contenido = File.ReadAllText(Fichero);
            foreach (string linea in contenido.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                // 'g <pgid> <instante>' o 'p <pid> <instante>', escritas por AnotarGrupo, AnotarUltimo, Ejecutar y ScriptSh (sin
                // instante si el proceso ya no estaba al anotarlo): otra forma es un fallo.
                string[] campos = linea.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (campos.Length is not (2 or 3) || campos[0] is not ("g" or "p") || (campos.Length == 3 && !campos[2].All(char.IsAsciiDigit)))
                    throw CamposPs.Diagnostico("línea del fichero de pids sin la forma 'g <pgid> [<instante>]' o 'p <pid> [<instante>]'", string.Empty, linea, contenido, Fichero);
                int numero = CamposPs.Entero(campos[1], campos[0] == "g" ? "pgid anotado" : "pid anotado", linea, contenido, Fichero);
                // Un grupo 0 o 1 sería el del que manda la señal o el de todo el sistema: nunca se usa.
                if (numero <= 1)
                    continue;
                (campos[0] == "g" ? grupos : pids)[numero] = campos.Length == 3 ? campos[2] : null;
            }

            // Un script lanzado aquí sin grupo propio anotaría el de la propia suite: ni ella ni su grupo se tocan.
            if (grupos.Count > 0)
            {
                string ordenGrupo = $"ps -o pgid= -p {Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}";
                string grupoPropio = BashLocal.Ejecutar(ordenGrupo);
                _ = grupos.Remove(CamposPs.Entero(grupoPropio, "pgid de la suite", grupoPropio, grupoPropio, ordenGrupo));
            }

            _ = pids.Remove(Environment.ProcessId);
            return (pids, grupos);
        }
    }
}
