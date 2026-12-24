using System.Globalization;
using System.Linq;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Señales del arnés a procesos que la prueba comprueba como suyos en la misma orden de bash que las manda. El servidor de
    // las pruebas es esta máquina y los procesos son del usuario: un pid sacado en el momento de señalar (el padre de un falso
    // con 'ps -o ppid=') es el del gestor de servicios del usuario si el padre ya murió, porque el huérfano pasa a su
    // subreaper. Por eso, antes de mandar nada, cada objetivo tiene que cumplir las tres cosas:
    // - su pid y su instante de arranque los anotó el propio proceso al arrancar, o su hijo con él vivo (el falso que anota
    //   $PPID), y ese pid sigue siendo ese proceso (el instante coincide);
    // - su nombre (comm) es el esperado;
    // - desciende del maestro del sshd propio de las pruebas, que sigue siendo el que arrancó (su instante).
    // Un grupo solo se señala si un miembro anotado (el propio falso) cumple lo anterior y sigue en ese grupo: un grupo con un
    // miembro vivo no se reutiliza. Los hijos (pkill -P) solo los de un proceso que cumple lo anterior.
    // Si un objetivo no cumple algo, no se manda nada a ninguno y la prueba falla con el motivo.
    // Límite: entre la comprobación y la señal pasa un instante, dentro del mismo bash.
    public static class SenalesComprobadas
    {
        // El envío por defecto. Las pruebas de la guarda pasan otro que solo anota lo que se mandaría.
        internal const string EnvioReal = "ns_enviar() { case $1 in pid) kill -\"$2\" -- \"$3\" ;; grupo) kill -\"$2\" -- -\"$3\" ;; hijos) pkill -\"$2\" -P \"$3\" ;; esac; }";

        // El instante de arranque (campo 22 de /proc/<pid>/stat), el padre (campo 4) y el grupo (campo 5): campos 20, 2 y 3 tras
        // el último ') ', porque el nombre puede llevar espacios y paréntesis. Vacío si el proceso ya no está.
        private const string Funciones =
            "nsc() { l=; read -r l 2>/dev/null < \"/proc/$1/stat\" || return 0; l=${l##*) }; set -- $l; echo \"$1 $2 $3 ${20}\"; }; " +
            "nsi() { set -- $(nsc \"$1\"); echo \"$4\"; }; nspp() { set -- $(nsc \"$1\"); echo \"$2\"; }; nspg() { set -- $(nsc \"$1\"); echo \"$3\"; }; " +
            "nscomm() { c=; read -r c 2>/dev/null < \"/proc/$1/comm\"; echo \"$c\"; }; " +
            "nsdesc() { p=$(nspp \"$1\"); n=0; while [ -n \"$p\" ] && [ \"$p\" -gt 1 ] && [ $n -lt 256 ]; do [ \"$p\" = \"$2\" ] && return 0; p=$(nspp \"$p\"); n=$((n+1)); done; return 1; }; ";

        // Un proceso anotado: pid, instante de arranque anotado y el nombre que tiene que tener.
        public sealed record Proceso(int Pid, string Instante, string Comm);

        // Lo que se señala: el proceso, sus hijos (pkill -P), o el grupo de 'Proceso' (que tiene que seguir siendo 'Pgid').
        public enum Alcance
        {
            Proceso,
            Hijos,
            Grupo
        }

        public sealed record Objetivo(Proceso Proceso, Alcance Alcance = Alcance.Proceso, int Pgid = 0);

        // El maestro del sshd propio, con el instante con que arrancó.
        public sealed record Maestro(int Pid, string Instante);

        // Manda 'senal' a los objetivos si todos se comprueban; si no, falla con el motivo sin mandar nada. 'envio' es la
        // definición de bash de ns_enviar (la real por defecto).
        public static void Mandar(string senal, Maestro maestro, IReadOnlyList<Objetivo> objetivos, string envio = EnvioReal)
        {
            string salida = BashLocal.Ejecutar(Orden(senal, maestro, objetivos, envio));
            if (salida != "ENVIADA")
                throw new InvalidOperationException($"No se manda SIG{senal} ({string.Join(", ", objetivos.Select(Describir))}): {salida}");
        }

        // La orden de bash: comprueba el maestro y cada objetivo y, solo si todo cuadra, manda la señal a cada uno; escribe
        // ENVIADA o «RECHAZADA: <motivos>».
        internal static string Orden(string senal, Maestro maestro, IReadOnlyList<Objetivo> objetivos, string envio = EnvioReal)
        {
            if (!senal.All(char.IsAsciiLetterOrDigit) || !char.IsAsciiLetterUpper(senal[0]) || objetivos.Count == 0)
                throw new ArgumentException($"señal '{senal}' u objetivos no válidos", nameof(senal));
            if (!maestro.Instante.All(char.IsAsciiDigit) || maestro.Instante.Length == 0)
                throw new ArgumentException($"instante del maestro no válido: '{maestro.Instante}'", nameof(maestro));
            string m = Numero(maestro.Pid);
            List<string> comprobaciones = [$"[ \"$(nsi {m})\" = '{maestro.Instante}' ] || r=\"$r; el maestro del sshd propio ({m}) ya no es el proceso que arrancó\";"];
            List<string> envios = [];
            foreach (Objetivo objetivo in objetivos)
            {
                Proceso p = objetivo.Proceso;
                if (!p.Instante.All(char.IsAsciiDigit) || !p.Comm.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                    throw new ArgumentException($"instante o nombre no válido en {Describir(objetivo)}", nameof(objetivos));
                string pid = Numero(p.Pid);
                comprobaciones.Add(Comprobar(pid, $"'{p.Instante}'", p.Comm, m));
                switch (objetivo.Alcance)
                {
                    case Alcance.Proceso:
                        envios.Add($"ns_enviar pid {senal} {pid};");
                        break;
                    case Alcance.Hijos:
                        envios.Add($"ns_enviar hijos {senal} {pid};");
                        break;
                    case Alcance.Grupo:
                        string grupo = Numero(objetivo.Pgid);
                        comprobaciones.Add($"[ \"$(nspg {pid})\" = '{grupo}' ] || r=\"$r; el pid {pid} ya no está en el grupo {grupo}\";");
                        envios.Add($"ns_enviar grupo {senal} {grupo};");
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(objetivos));
                }
            }

            return $"{Funciones}{envio}; r=; {string.Join(' ', comprobaciones)} if [ -z \"$r\" ]; then {string.Join(' ', envios)} echo ENVIADA; else echo \"RECHAZADA: ${{r#; }}\"; fi";
        }

        // Para dentro de un falso, que no puede saber de antemano el pid del script que lo lanzó: manda la señal a su ancestro
        // 'niveles' por encima (1, su padre) si se llama 'comm', sigue siendo su ancestro (no quedó huérfano) y desciende del
        // maestro, que sigue siendo el que arrancó; el instante es el que tiene al leerlo. Si algo no cuadra, no manda nada y
        // anota el motivo en 'ficheroRechazo', que la prueba comprueba.
        public static string OrdenAlAncestro(string senal, Maestro maestro, int niveles, string comm, string ficheroRechazo, string envio = EnvioReal)
        {
            if (!senal.All(char.IsAsciiLetterOrDigit) || !char.IsAsciiLetterUpper(senal[0]) || niveles < 1 || ficheroRechazo.Contains('\'', StringComparison.Ordinal) || !comm.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                throw new ArgumentException("señal, niveles, nombre o fichero no válidos", nameof(senal));
            if (!maestro.Instante.All(char.IsAsciiDigit) || maestro.Instante.Length == 0)
                throw new ArgumentException($"instante del maestro no válido: '{maestro.Instante}'", nameof(maestro));
            string m = Numero(maestro.Pid);
            return $"{Funciones}{envio}; r=; a=$$; i=0; while [ $i -lt {niveles.ToString(CultureInfo.InvariantCulture)} ]; do a=$(nspp \"$a\"); i=$((i+1)); done; ia=$(nsi \"$a\"); " +
                $"[ \"$(nsi {m})\" = '{maestro.Instante}' ] || r=\"$r; el maestro del sshd propio ({m}) ya no es el proceso que arrancó\"; " +
                $"nsdesc $$ \"$a\" || r=\"$r; el pid $a ya no es un ancestro del falso\"; {Comprobar("\"$a\"", "\"$ia\"", comm, m)} " +
                $"if [ -z \"$r\" ]; then ns_enviar pid {senal} \"$a\"; else printf '%s\\n' \"RECHAZADA: ${{r#; }}\" >> '{ficheroRechazo}'; fi";
        }

        // Para los listados de los procesos del sshd propio (SshdLocal.ProcesosDeConexion y Descendientes), cuyos pids las
        // pruebas señalan después: corre 'cuerpo' solo si el maestro sigue siendo el proceso que arrancó, en el mismo bash; si
        // no, falla sin listar nada. El pid del maestro lo escribe el propio sshd en su sshd.pid: si el maestro muriera a mitad
        // de una clase y otro proceso tomara su pid, lo que cuelga de ese otro proceso no se lista.
        // Límite: entre el listado y la señal de quien lo usa pasa un instante, y los pids listados no llevan su instante.
        public static string ListarDelMaestro(Maestro maestro, string cuerpo)
        {
            if (!maestro.Instante.All(char.IsAsciiDigit) || maestro.Instante.Length == 0)
                throw new ArgumentException($"instante del maestro no válido: '{maestro.Instante}'", nameof(maestro));
            string m = Numero(maestro.Pid);
            string salida = BashLocal.Ejecutar($"{Funciones}i=$(nsi {m}); if [ \"$i\" != '{maestro.Instante}' ]; then echo \"{MarcaMaestroCambiado} $i\"; exit 0; fi; {cuerpo}");
            return salida.StartsWith(MarcaMaestroCambiado, StringComparison.Ordinal)
                ? throw new InvalidOperationException($"No se listan los procesos del maestro del sshd propio ({m}): ya no es el proceso que arrancó (instante anotado {maestro.Instante}, ahora «{salida[MarcaMaestroCambiado.Length..].Trim()}»).")
                : salida;
        }

        private const string MarcaMaestroCambiado = "NS_MAESTRO_CAMBIADO";

        // La comprobación de un objetivo (pid e instante, palabras de bash ya entre comillas): añade a $r el motivo si no cuadra.
        private static string Comprobar(string pid, string instante, string comm, string m) =>
            $"if [ -z {instante} ] || [ \"$(nsi {pid})\" != {instante} ]; then r=\"$r; el pid {pid} ya no es el proceso anotado (instante anotado «\"{instante}\"», ahora «$(nsi {pid})»)\"; " +
            $"elif [ \"$(nscomm {pid})\" != '{comm}' ]; then r=\"$r; el pid {pid} se llama «$(nscomm {pid})», no «{comm}»\"; " +
            $"elif ! nsdesc {pid} {m}; then r=\"$r; el pid {pid} no desciende del maestro del sshd propio ({m}): su padre es $(nspp {pid}) («$(nscomm $(nspp {pid}))»)\"; fi;";

        private static string Numero(int pid) => pid > 1
            ? pid.ToString(CultureInfo.InvariantCulture)
            : throw new ArgumentOutOfRangeException(nameof(pid), pid, "un pid o un grupo 0 o 1 nunca se señala");

        private static string Describir(Objetivo o) => o.Alcance switch
        {
            Alcance.Grupo => $"grupo {o.Pgid.ToString(CultureInfo.InvariantCulture)} de {o.Proceso.Comm} {o.Proceso.Pid.ToString(CultureInfo.InvariantCulture)}",
            Alcance.Hijos => $"hijos de {o.Proceso.Comm} {o.Proceso.Pid.ToString(CultureInfo.InvariantCulture)}",
            Alcance.Proceso => $"{o.Proceso.Comm} {o.Proceso.Pid.ToString(CultureInfo.InvariantCulture)}",
            _ => throw new ArgumentOutOfRangeException(nameof(o))
        };
    }
}
