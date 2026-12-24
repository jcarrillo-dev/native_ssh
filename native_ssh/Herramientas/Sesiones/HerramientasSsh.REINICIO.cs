using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        [McpServerTool(Name = "ssh_reset_shell", Destructive = true, Idempotent = true)]
        [Description("Cierra al momento el shell actual, sin Ctrl+C, como al cerrar el terminal, y el próximo comando abre uno limpio sobre la misma conexión: se pierden sus variables exportadas y muere lo que corre en él, el comando en ejecución con el resto de su línea (termina Cancelado) y lo lanzado con '&'; solo sigue lo lanzado con setsid (con nohup depende del programa: node muere). Excepción, de bash: parte de lo que va detrás de una orden que espera algo del terminal (un read, o un programa que lo lee) aún puede ejecutarse. Lo que espera en la cola de este destino se ejecuta después en el shell nuevo; con vaciarCola=true, lo que llegó antes que el reset no llega al shell: lo que espera en la cola se quita (como ssh_cancel con cada uno, y la respuesta dice cuáles) y lo que aún no había entrado en ella falla sin enviar nada. Con sinPerfil=true lo abre SIN ~/.profile ni ~/.bashrc (salvo lo que bash lee de ~/.bashrc en los comandos sin terminal: ver sinPerfil); úsalo cuando el login no termina (un perfil roto con un 'sleep', un 'read' o un 'exit') para repararlo con ssh_exec, ssh_write_file o ssh_replace_file_content. Conserva el directorio de trabajo fijado con ssh_set_cwd. BORRA del servidor todos los archivos de salida guardados con guardarSalida en esta sesión (el directorio de cada uno de sus shells entero, también lo que un comando dejara dentro): léelos antes. Si la conexión de la sesión va a un destino de solo lectura (o no se puede comprobar si va), no borra nada: lo dicen el siguiente ssh_reset_shell y ssh_disconnect.")]
        public ResultadoAccion ReiniciarShell(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            [Description("true: el shell nuevo (y los que se reabran solos) se abre sin perfil, con una petición 'exec' de 'exec env -u ENV bash --noediting --norc --noprofile' en lugar del login: sin ~/.profile ni ~/.bashrc ni sus alias (lo que exporte la parte de ~/.bashrc que bash ejecuta sin terminal —variables, funciones, cambios de PATH— sí llega: ver abajo; ssh_status lo muestra con isSinPerfil). Dura hasta otro ssh_reset_shell sin sinPerfil (vuelve al login) o ssh_disconnect. Si el servidor tiene un ForceCommand, este sustituye la petición y el shell es el de siempre. sshd pasa la petición al shell del usuario con '-c' y bash lee ~/.bashrc también ahí (entero en la familia Red Hat —RHEL, CentOS—, cuyo ~/.bashrc de serie no comprueba si el shell es interactivo; en Debian, lo que esté antes de esa comprobación): un 'sleep', un 'read' o un 'exit' en esa parte lo bloquea igual: repáralo entonces con el shell de login de siempre (ssh_reset_shell sin sinPerfil), que tiene terminal y no lo ejecuta si el 'exit' solo actúa sin ella ('[ -z \"$PS1\" ] && exit'), o, si tampoco abre, por otra vía (otro usuario con permisos o la consola del servidor). Por defecto false.")] bool sinPerfil = false,
            [Description("true: lo de este destino que llegó antes que el reset no llega al shell: se quita lo que espera en la cola y falla lo que aún no había entrado en ella (por ejemplo, si dependía de lo que cortas). Por defecto, false.")] bool vaciarCola = false,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} sinPerfil={sinPerfil} vaciarCola={vaciarCola}");
            // Cuándo llegó este reset: con vaciarCola, lo que llegó antes que él no llega al shell, aunque entre en la cola después.
            long instante = InstantesLlamadas.DeEstaLlamada();
            DestinoSsh resuelto = gestor.ParsearDestino(destino);
            string clave = resuelto.Clave;
            // Con la llamada cancelada (el cliente, o la parada del host) el reset no espera más a la confirmación del cierre del canal
            // ni al borrado, pero hace lo mismo: lo que responde sigue siendo cierto (el borrado se lanza, no se promete hecho).
            ResultadoReinicio reinicio = gestor.ReiniciarShellConLimpieza(resuelto, sinPerfil, vaciarCola, instante, cancellationToken);
            string enVuelo = vaciarCola ? AvisoEnVueloConVaciarCola : string.Empty;
            // Lo que hizo en las sesiones que tomó y que un ssh_disconnect cerró mientras se aplicaba: nunca «no había sesión».
            string enCerradas = DescribirEnCerradas(reinicio.EnCerradas);
            if (reinicio.IsCortado)
                return new ResultadoAccion(clave, false, $"Este ssh_reset_shell tomó la sesión con {clave}, pero un ssh_disconnect de {clave} lanzado después la cerró mientras se aplicaba, y lo lanzado antes de un ssh_disconnect no crea ni reinicia ninguna sesión después de él. Lo de después va a la conexión de después del corte, con el shell de siempre{(sinPerfil ? " (con el perfil: si aún lo quieres SIN PERFIL, repite ssh_reset_shell con sinPerfil=true)" : string.Empty)}.{enCerradas}{enVuelo}");

            string cerradaAntes = reinicio.EnCerradas.Length == 0 ? string.Empty : $"Este ssh_reset_shell tomó la sesión con {clave}, pero un ssh_disconnect lanzado antes que él la cerró mientras se aplicaba.{enCerradas} ";
            if (reinicio.Limpieza is not { } limpieza)
                return new ResultadoAccion(clave, false, reinicio.EnCerradas.Length == 0 ? $"{NoHabiaSesion(resuelto)}." : $"{cerradaAntes}{NoHabiaSesion(resuelto, isYaNo: true)}: el próximo comando abrirá una conexión nueva.{enVuelo}");

            string borrado = limpieza.Creados == 0
                ? ""
                : $" Se borran del servidor, por un canal aparte, los archivos de salida guardados con guardarSalida en esta sesión que sigan ahí (hasta {limpieza.Creados}: los que se crearon, menos los que ya se hubieran borrado), salvo si la conexión va a un destino de solo lectura (o no se puede comprobar si va): entonces no se borra nada; si el servidor no admite otro canal (MaxSessions), el borrado falla o no se hizo por el solo lectura, se dirá en el siguiente ssh_reset_shell y se volverán a intentar en él o con ssh_disconnect, que dice cuántos quedan.";
            // Sin sesión, sinPerfil la crea sin conectar (GestorSesiones.ReiniciarShellConLimpieza): no se descartó nada, salvo el
            // shell de la que cerró en medio el ssh_disconnect (cerradaAntes).
            string shell = reinicio.IsSesionNueva
                ? reinicio.EnCerradas.Length == 0
                    ? $"{NoHabiaSesion(resuelto)}: no se ha descartado ningún shell. {PreparadaSinPerfil}"
                    : $"{NoHabiaSesion(resuelto, isYaNo: true)}. {PreparadaSinPerfil}"
                : sinPerfil
                    ? "El próximo comando usará un shell nuevo SIN PERFIL (sin ~/.profile ni ~/.bashrc ni sus alias; lo que exporte la parte de ~/.bashrc que bash ejecuta sin terminal —variables, funciones, cambios de PATH— sí llega). Lo usan ssh_exec, ssh_write_file, ssh_replace_file_content, ssh_set_cwd y la colocación de ssh_upload_file, y también los shells que se reabran solos, hasta ssh_reset_shell sin sinPerfil (vuelve al login) o ssh_disconnect."
                    : "El próximo comando usará un shell nuevo.";
            return new ResultadoAccion(clave, true, $"{cerradaAntes}{shell}{DescribirQuitadasDeLaCola(limpieza.QuitadasDeLaCola)}{enVuelo}{borrado}{DescribirBorradoAnteriorFallido(limpieza)}");
        }

        // La sesión que ssh_reset_shell con sinPerfil crea sin conectar (GestorSesiones.ReiniciarShellConLimpieza).
        private const string PreparadaSinPerfil = "Se ha preparado una sin conectar (ssh_status la muestra con isConectada=false e isSinPerfil=true), que se conectará con el próximo comando y abrirá su shell SIN PERFIL (sin ~/.profile ni ~/.bashrc ni sus alias; lo que exporte la parte de ~/.bashrc que bash ejecuta sin terminal —variables, funciones, cambios de PATH— sí llega). Lo usan ssh_exec, ssh_write_file, ssh_replace_file_content, ssh_set_cwd y la colocación de ssh_upload_file, y también los shells que se reabran solos, hasta ssh_reset_shell sin sinPerfil (vuelve al login) o ssh_disconnect.";

        // Lo que ssh_reset_shell hizo en las sesiones que tomó y que un ssh_disconnect cerró mientras se aplicaba
        // (ResultadoReinicio.EnCerradas): el shell que cerró y el comando que cortó en él, la orden que paró sin enviarla, lo que
        // quitó de su cola y el borrado de sus guardados, que lanzó por un canal aparte (el cierre de ese ssh_disconnect también
        // los borra, y su respuesta dice lo suyo); nada si ninguna. Solo lo que hizo él: si el ssh_disconnect la cerró antes, no
        // cerró ningún shell.
        internal static string DescribirEnCerradas(LimpiezaGuardados[] cerradas)
        {
            if (cerradas.Length == 0)
                return string.Empty;

            int creados = 0;
            int shells = 0;
            List<string> quitadas = [];
            List<string> cortadas = [];
            List<string> paradas = [];
            foreach (LimpiezaGuardados limpieza in cerradas)
            {
                creados += limpieza.Creados;
                quitadas.AddRange(limpieza.QuitadasDeLaCola);
                if (limpieza.IsShellCerrado)
                    shells++;
                if (limpieza.CortadaEnElShell is { } cortada)
                    cortadas.Add(cortada);
                if (limpieza.ParadaSinEnviar is { } parada)
                    paradas.Add(parada);
            }

            string sesion = cerradas.Length == 1 ? "esa sesión" : "esas sesiones";
            string comandos = cortadas.Count switch
            {
                0 => string.Empty,
                1 => $", y el comando que corría en él terminó Cancelado: {cortadas[0]}",
                _ => $", y los comandos que corrían en ellos terminaron Cancelado: {string.Join(", ", cortadas)}"
            };
            string shell = shells == 0 ? string.Empty : $" En {sesion}, este ssh_reset_shell cerró {(shells == 1 ? "el shell" : "los shells")}, sin Ctrl+C, como al cerrar el terminal{comandos}.";
            string sinEnviar = paradas.Count switch
            {
                0 => string.Empty,
                1 => $" Este ssh_reset_shell paró sin enviarla al servidor la orden que la cola ya había tomado, que terminó Cancelado: {paradas[0]}.",
                _ => $" Este ssh_reset_shell paró sin enviarlas al servidor las órdenes que la cola ya había tomado, que terminaron Cancelado: {string.Join(", ", paradas)}."
            };
            string borrado = creados == 0 ? string.Empty : $" En {sesion} se lanzó, por un canal aparte, el borrado de los archivos de salida guardados con guardarSalida que sigan ahí (hasta {creados}: los que se crearon, menos los que ya se hubieran borrado).";
            return $"{shell}{sinEnviar}{DescribirQuitadasDeLaCola([.. quitadas])}{borrado}";
        }

        // ssh_reset_shell con vaciarCola=true: lo de este destino que ya estaba en marcha y aún no había entrado en la cola tampoco
        // llega al shell (SesionShell.Encolar, AvisoParadaPorElReset; la barrera de ssh_set_cwd); lo que va por canales aparte
        // sigue.
        internal const string AvisoEnVueloConVaciarCola = " Lo que ya estaba en marcha en este destino y aún no había llegado a la cola (lo que esperaba a un ssh_set_cwd, el segundo paso de una herramienta, la colocación de una subida o de una escritura grande, la apertura del shell para medir el $HOME) tampoco llegará al shell (salvo el borrado de los temporales que deja native_ssh): falla sin enviar nada. Las bajadas, y una subida mientras manda su contenido a un temporal por canales aparte, siguen; esa subida no se coloca y su respuesta dice qué queda en el servidor.";

        // ssh_reset_shell con vaciarCola=true: las peticiones que paró sin enviarlas: la que la cola ya había tomado y aún no había
        // enviado, las de la cola y las que esperaban su turno para entrar en ella (SesionShell.SolicitarResetConLimpieza y
        // VaciarColaBajoCandado); nada si ninguna.
        private static string DescribirQuitadasDeLaCola(string[] ids) => ids.Length switch
        {
            0 => "",
            1 => $" Se quitó 1 petición sin enviarla al servidor (esperaba en la cola, su turno para entrar en ella o su envío): {ids[0]}.",
            _ => $" Se quitaron {ids.Length} peticiones sin enviarlas al servidor (esperaban en la cola, su turno para entrar en ella o su envío): {string.Join(", ", ids)}."
        };

        // ssh_reset_shell sin sesión con las claves del destino: «No había sesión con ese destino» (con isYaNo, «Ya no queda
        // sesión…»: la que tomó la cerró en medio un ssh_disconnect) y, si hay otras del mismo usuario@servidor:puerto con otras
        // claves (otro alias con su IdentityFile, o las de native_ssh), cuáles: no se tocan.
        private string NoHabiaSesion(DestinoSsh destino, bool isYaNo = false)
        {
            string ninguna = isYaNo ? "Ya no queda sesión con ese destino" : "No había sesión con ese destino";
            SesionShell[] otras = gestor.OtrasSesionesDelDestino(destino);
            if (otras.Length == 0)
                return ninguna;

            StringBuilder texto = new($"{ninguna} y esas claves ({DescribirCerradas([destino], isConDestino: false)}); ");
            bool isUnaOtra = otras.Length == 1;
            _ = texto.Append(isUnaOtra ? "hay otra de " : $"hay {otras.Length} más de ").Append(destino.Clave).Append(" con otras claves, que ").Append(isUnaOtra ? "no se toca: " : "no se tocan: ");
            for (int i = 0; i < otras.Length; i++)
            {
                if (i > 0)
                    _ = texto.Append("; ");
                DescribirSesion(texto, otras[i], gestor);
            }

            return texto.ToString();
        }

        // ssh_reset_shell: el borrado del anterior (cuyo resultado no lee) no se completó; sus shells están entre los de este.
        private static string DescribirBorradoAnteriorFallido(LimpiezaGuardados limpieza)
        {
            if (!limpieza.IsAnteriorFallido)
                return "";

            if (limpieza.IsAnteriorSoloLectura)
                return " Ojo: el borrado del ssh_reset_shell anterior no se completó (la conexión de la sesión va a un destino de solo lectura, o no se pudo comprobar si va, y native_ssh no borra nada en él; si contienen datos sensibles, pídele al usuario que los borre); se vuelve a intentar ahora con el resto, y lo que no se pueda borrar lo dirá el siguiente ssh_reset_shell o ssh_disconnect.";

            if (limpieza.IsAnteriorSinComprobar)
                return " Ojo: no se pudo comprobar si el borrado del ssh_reset_shell anterior se hizo (su orden no dio un resultado fiable: el perfil del usuario terminó su shell de login, le cerró las salidas, mezcla sus errores con su salida o escribe después de ella); se vuelve a intentar ahora con el resto, y lo que no se pueda borrar lo dirá el siguiente ssh_reset_shell o ssh_disconnect.";

            string motivo = limpieza.SinBorrarAnterior switch
            {
                0 => "sus salidas de guardarSalida sí se borraron, pero el directorio de algún shell no se pudo quitar: p. ej. sin permiso de escritura en el directorio que lo contiene (/tmp/native_ssh-<usuario>), y queda vacío, o con otras cosas que dejó un comando dentro",
                int quedan => $"no se pudieron borrar {quedan} archivo(s) de salida guardados con guardarSalida (p. ej. un directorio sin permiso de escritura: arréglalo con 'chmod u+w' por ssh_exec o, en un destino de solo lectura, pídeselo al usuario)",
                null => "sin conexión, el servidor no admitió otro canal, falló en el servidor o no se pudo listar algún directorio"
            };
            return $" Ojo: el borrado del ssh_reset_shell anterior no se completó ({motivo}); se vuelve a intentar ahora con el resto, y lo que no se pueda borrar lo dirá el siguiente ssh_reset_shell o ssh_disconnect.";
        }
    }
}
