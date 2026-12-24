using System.ComponentModel;
using System.Text;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        [McpServerTool(Name = "ssh_disconnect", Destructive = true, Idempotent = true)]
        [Description("Cierra la conexión con un destino. Cancela lo que esté en ejecución o en cola (las transferencias de ssh_upload_file y ssh_download_file terminan con error y conservan lo transferido, sin borrarlo como ssh_cancel: repítelas con la ruta absoluta que da su error para reanudar) y olvida el directorio de trabajo fijado con ssh_set_cwd. BORRA del servidor todos los archivos de salida guardados con guardarSalida en las sesiones que cierra (el directorio de cada shell entero, también lo que un comando dejara dentro), salvo si la conexión va a un destino de solo lectura o no se puede comprobar si va (entonces no borra nada y la respuesta lo dice): léelos antes. BORRA también los archivos LOCALES que guardó ssh_logs con guardarLocal en esas sesiones. La próxima herramienta que use ese destino abrirá una conexión nueva (cuenta para el límite de conexiones del servidor). Con un alias de ~/.ssh/config cierra solo las sesiones de ese alias con su usuario y puerto (usuario@alias o alias:puerto con otros son otro destino); con usuario@servidor[:puerto], todas las de ese destino. La respuesta dice cuáles cerró y, con un alias, qué otras sesiones suyas siguen abiertas, con qué destino cerrarlas y qué más cerraría ese destino. Lee lo que cerraría además antes de usarlo: si dice que ningún destino las cierra solas, cerrarlas cierra también las sesiones (y cancela los comandos) que nombra.")]
        public async Task<ResultadoAccion> DesconectarAsync(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino}");
            DestinoSsh resuelto = gestor.ParsearDestino(destino);
            SesionCerrada[] cerradasConLimpieza = await gestor.DesconectarConLimpiezaAsync(resuelto, cancellationToken).ConfigureAwait(false);
            DestinoSsh[] cerradas = new DestinoSsh[cerradasConLimpieza.Length];
            for (int i = 0; i < cerradas.Length; i++)
                cerradas[i] = cerradasConLimpieza[i].Destino;
            string mensaje = cerradas.Length switch
            {
                0 when resuelto.Alias is { } alias => $"No había conexión con '{alias}' ({resuelto.Clave}).",
                0 => "No había conexión con ese destino.",
                _ => DescribirDesconexion(cerradasConLimpieza)
            };
            // Las cerradas ya no están en el gestor: las pistas son de las que siguen abiertas.
            string? pistas = TextoPistas(resuelto, gestor.BuscarPistasAlias(resuelto), gestor);
            mensaje += DescribirSustituidaSinPerfil(cerradasConLimpieza) + DescribirSustitutaCambiada(cerradasConLimpieza) + DescribirCanalesCortados(cerradasConLimpieza) + DescribirTransferenciasSinTerminar(cerradasConLimpieza, gestor.EsperaTransferenciasCortadas) + DescribirBorradoAlDesconectar(cerradasConLimpieza) + DescribirLogsLocalesAlDesconectar(cerradasConLimpieza);
            return new ResultadoAccion(cerradas.Length == 1 ? cerradas[0].Clave : resuelto.Clave, cerradas.Length > 0, pistas is null ? mensaje : $"{mensaje} {pistas}");
        }

        // ssh_disconnect: un ssh_reset_shell con sinPerfil=true que llegó después de él ya se había aplicado (su respuesta dice, o
        // dirá, que deja la sesión SIN PERFIL: GestorSesiones.DejarSinPerfilSiLoPidioUnResetPosterior): en su lugar queda una sin
        // conectar, que ssh_status muestra; nada si no. Sin esto la respuesta decía que había descartado la sesión, y ssh_status
        // mostraba otra. Solo las que siguen así al responder: las que cambió una llamada posterior, DescribirSustitutaCambiada.
        private static string DescribirSustituidaSinPerfil(ReadOnlySpan<SesionCerrada> cerradas)
        {
            int sustituidas = 0;
            foreach (SesionCerrada cerrada in cerradas)
                if (cerrada.IsSustituidaSinPerfil && !cerrada.IsSustitutaCambiada)
                    sustituidas++;

            return sustituidas switch
            {
                0 => string.Empty,
                1 => " Un ssh_reset_shell con sinPerfil=true lanzado después de este ssh_disconnect ya se había aplicado: queda en su lugar una sesión sin conectar SIN PERFIL (ssh_status la muestra con isConectada=false e isSinPerfil=true), que se conectará con el próximo comando.",
                _ => $" Varios ssh_reset_shell con sinPerfil=true lanzados después de este ssh_disconnect ya se habían aplicado: quedan en su lugar {sustituidas} sesiones sin conectar SIN PERFIL (ssh_status las muestra con isConectada=false e isSinPerfil=true), que se conectarán con el próximo comando de cada una."
            };
        }

        // ssh_disconnect: la sustituta SIN PERFIL que una llamada posterior del mismo turno ya conectó, cerró o dejó con perfil
        // mientras se cerraba la anterior (GestorSesiones: la mira al responder). Antes la respuesta la describía como quedó al
        // retirar la sesión, sin conectar y SIN PERFIL, aunque ssh_status ya mostrara otra cosa. Nada si no hay ninguna.
        private static string DescribirSustitutaCambiada(ReadOnlySpan<SesionCerrada> cerradas)
        {
            int cambiadas = 0;
            foreach (SesionCerrada cerrada in cerradas)
                if (cerrada.IsSustitutaCambiada)
                    cambiadas++;

            return cambiadas switch
            {
                0 => string.Empty,
                1 => " Un ssh_reset_shell con sinPerfil=true lanzado después de este ssh_disconnect ya se había aplicado y dejó en su lugar una sesión SIN PERFIL, que una llamada posterior ya ha usado o cambiado: ssh_status dice cómo está.",
                _ => $" Varios ssh_reset_shell con sinPerfil=true lanzados después de este ssh_disconnect ya se habían aplicado y dejaron en su lugar {cambiadas} sesiones SIN PERFIL, que llamadas posteriores ya han usado o cambiado: ssh_status dice cómo están."
            };
        }

        // ssh_disconnect: cuántos canales aparte del shell en curso (los de canalesExecActivos en ssh_status, que cuenta también los
        // canales sftp de las transferencias) cortó el cierre, en total; nada si ninguno. Antes los llamaba a todos canales exec.
        private static string DescribirCanalesCortados(ReadOnlySpan<SesionCerrada> cerradas)
        {
            int total = 0;
            foreach (SesionCerrada cerrada in cerradas)
                total += cerrada.CanalesExec;
            return total switch
            {
                0 => string.Empty,
                1 => " El cierre cortó 1 canal aparte en curso (una lectura, una transferencia —por exec o por sftp— o una tarea de native_ssh): esa herramienta termina con error.",
                _ => $" El cierre cortó {total} canales aparte en curso (lecturas, transferencias —por exec o por sftp— o tareas de native_ssh): esas herramientas terminan con error."
            };
        }

        // ssh_disconnect: las transferencias que cortó el cierre y no publicaron su final en el tope de su espera: hasta que
        // terminen, repetirlas choca con ellas. Nada si todas terminaron (lo normal: el cierre las corta y responden en seguida).
        private static string DescribirTransferenciasSinTerminar(ReadOnlySpan<SesionCerrada> cerradas, TimeSpan tope)
        {
            List<string> ids = [];
            foreach (SesionCerrada cerrada in cerradas)
                if (cerrada.TransferenciasSinTerminar is { } sinTerminar)
                    ids.AddRange(sinTerminar);
            return ids.Count switch
            {
                0 => string.Empty,
                1 => $" La transferencia {ids[0]} que cortó el cierre no publicó su final en {tope.TotalSeconds:0} s: hasta que termine, repetirla choca con ella («Ya hay otra … en curso»); espera a su final con ssh_output.",
                _ => $" Las transferencias {string.Join(", ", ids)} que cortó el cierre no publicaron su final en {tope.TotalSeconds:0} s: hasta que terminen, repetirlas choca con ellas («Ya hay otra … en curso»); espera a su final con ssh_output."
            };
        }

        // ssh_disconnect: los archivos locales de ssh_logs (guardarLocal) que se borraron de la bandeja, en total; nada si no había.
        private static string DescribirLogsLocalesAlDesconectar(ReadOnlySpan<SesionCerrada> cerradas)
        {
            int archivos = 0;
            int sinBorrar = 0;
            foreach (SesionCerrada cerrada in cerradas)
                if (cerrada.LogsLocales is { } limpieza)
                {
                    archivos += limpieza.Archivos;
                    sinBorrar += limpieza.SinBorrar;
                }

            return archivos == 0 ? string.Empty
                : sinBorrar == 0 ? $" Se borraron de la bandeja local los {archivos} archivo(s) de ssh_logs con guardarLocal de esta sesión."
                : $" De los {archivos} archivo(s) locales de ssh_logs con guardarLocal, NO se pudieron borrar {sinBorrar} (siguen en la bandeja local, en logs/; bórralos con las herramientas de tu cliente o los quitará el barrido de 24 h).";
        }

        // ssh_disconnect: con una sesión cerrada, lo que pasó con sus archivos de guardarSalida; con varias, lo de cada una
        // que tenía algo que decir, precedido de cuál es.
        private static string DescribirBorradoAlDesconectar(ReadOnlySpan<SesionCerrada> cerradas)
        {
            if (cerradas.Length == 1)
                return DescribirBorradoAlDesconectar(cerradas[0].Limpieza);

            StringBuilder texto = new();
            foreach (SesionCerrada cerrada in cerradas)
            {
                string borrado = DescribirBorradoAlDesconectar(cerrada.Limpieza);
                if (borrado.Length > 0)
                    _ = texto.Append(" En la sesión ").Append(DescribirCerradas([cerrada.Destino], isConDestino: true)).Append(':').Append(borrado);
            }

            return texto.ToString();
        }

        // ssh_disconnect con alguna sesión cerrada: las que estaban conectadas (conexiones cerradas) y las que no llegaron a
        // conectarse (sesiones descartadas, sin conexión que cerrar), por separado. Varias del mismo usuario@servidor:puerto
        // solo pueden diferir en las claves (son sesiones distintas): entonces se nombran solo sus claves.
        private static string DescribirDesconexion(ReadOnlySpan<SesionCerrada> cerradas)
        {
            using PooledListRef<DestinoSsh> conectadas = new();
            using PooledListRef<DestinoSsh> sinConectar = new();
            foreach (SesionCerrada cerrada in cerradas)
                if (cerrada.IsSinConectar)
                    sinConectar.Add(cerrada.Destino);
                else
                    conectadas.Add(cerrada.Destino);

            DestinoSsh[] todas = [.. conectadas.Span, .. sinConectar.Span];
            bool isMismoDestino = todas.Length > 1 && IsMismoDestino(todas);
            string conDestino = isMismoDestino ? $" con {todas[0].Clave}" : string.Empty;
            string porClaves = isMismoDestino ? ", una por cada juego de claves" : string.Empty;
            string deConectadas = conectadas.Tamaño switch
            {
                0 => string.Empty,
                1 => $"Conexión cerrada{conDestino}: {DescribirCerradas(conectadas.Span, isConDestino: !isMismoDestino)}.",
                _ => $"Se cerraron {conectadas.Tamaño} conexiones{conDestino}{porClaves}: {DescribirCerradas(conectadas.Span, isConDestino: !isMismoDestino)}."
            };
            string deSinConectar = sinConectar.Tamaño switch
            {
                0 => string.Empty,
                1 => $"Sesión sin conectar descartada{conDestino}: {DescribirCerradas(sinConectar.Span, isConDestino: !isMismoDestino)}; no llegó a conectarse, así que no había conexión que cerrar.",
                _ => $"{sinConectar.Tamaño} sesiones sin conectar descartadas{conDestino}: {DescribirCerradas(sinConectar.Span, isConDestino: !isMismoDestino)}; no llegaron a conectarse, así que no había conexión que cerrar."
            };
            return deConectadas.Length > 0 && deSinConectar.Length > 0 ? $"{deConectadas} {deSinConectar}" : deConectadas + deSinConectar;
        }

        private static bool IsMismoDestino(DestinoSsh[] destinos)
        {
            foreach (DestinoSsh destino in destinos)
                if (!string.Equals(destino.Clave, destinos[0].Clave, StringComparison.Ordinal))
                    return false;

            return true;
        }

        // ssh_disconnect: lo que contó el servidor al borrar (no lo que se creó: alguno pudo borrarse antes con 'rm'), lo que
        // quedó si algún directorio no se pudo borrar, o que no se pudo comprobar nada.
        private static string DescribirBorradoAlDesconectar(LimpiezaGuardados limpieza)
        {
            const string Quitar = "siguen en /tmp/native_ssh-<usuario> del servidor hasta que el barrido de 24 h de otra sesión los quite; bórralos con ssh_exec ('chmod -R u+w -- <directorio>' y 'rm -r -- <directorio>') si contienen datos sensibles (en un destino de solo lectura ssh_exec se rechaza: pídeselo al usuario).";
            bool isSinNada = limpieza.Creados == 0 && limpieza.Contados is null or 0 && !limpieza.IsFallida && !limpieza.IsSinComprobar;
            return isSinNada ? ""
                : limpieza.IsEnSoloLectura ? $" NO se han borrado del servidor los archivos de salida guardados con guardarSalida en esta sesión (hasta {limpieza.Creados} creados): {(limpieza.IsSoloLecturaSinComprobar ? "no se pudo comprobar si la conexión de la sesión va a un destino de solo lectura y native_ssh no borra nada sin comprobarlo" : "la conexión de la sesión va a un destino de solo lectura y native_ssh no borra nada en él")}. Siguen en /tmp/native_ssh-<usuario> del servidor en que se crearon hasta que el barrido de 24 h de otra sesión que pueda escribir allí los quite; si contienen datos sensibles, pídele al usuario que los borre."
                : limpieza.IsSinComprobar ? $" No se pudo comprobar en el servidor si quedaban archivos de salida guardados con guardarSalida en esta sesión{(limpieza.Creados > 0 ? $" (hasta {limpieza.Creados} creados)" : string.Empty)} y no se ha borrado nada: el directorio /tmp/native_ssh-<usuario> no estaba, no era un directorio propio (o era un enlace) o no se pudo saber el usuario. Si lo moviste o lo sustituiste, revisa tú lo que contenga."
                : limpieza.IsSinMarcaInicio ? $" No se pudo comprobar si se borraron del servidor los archivos de salida guardados con guardarSalida en esta sesión (hasta {limpieza.Creados} creados): la orden de borrado no dio un resultado fiable (el perfil del usuario terminó su shell de login, le cerró las salidas, mezcla sus errores con su salida o escribe después de ella; las lecturas dan el mismo error). Si no se borraron, {Quitar}"
                : limpieza.IsPedidaSinResultado ? $" No se pudo comprobar si se borraron del servidor los archivos de salida guardados con guardarSalida en esta sesión (hasta {limpieza.Creados} creados): la orden de borrado se pidió y no terminó (no respondió a tiempo o cayó la conexión). Si no se borraron, {Quitar}"
                : limpieza is { IsFallida: true, Contados: { } contados, Quedan: 0, Otros: { } otros } ? $"{DescribirBorradas(contados)}, pero el directorio de algún shell {(otros == 0 ? "quedó vacío y no se pudo quitar (p. ej. el directorio que lo contiene, /tmp/native_ssh-<usuario>, no tiene permiso de escritura): quítalo con ssh_exec ('chmod u+w' sobre ese directorio y 'rmdir' sobre el del shell; en un destino de solo lectura ssh_exec se rechaza: pídeselo al usuario)" : $"no se pudo borrar del todo: tiene {otros} entrada(s) que no son salidas de guardarSalida")}."
                : limpieza is { IsFallida: true, Contados: { } antes, Quedan: { } quedan } ? $" NO se pudieron borrar {quedan} de los {antes} archivo(s) de salida guardados con guardarSalida que quedaban de esta sesión{(antes > quedan ? $" (los otros {antes - quedan} sí se borraron)" : "")}: el directorio de su shell no se pudo borrar (p. ej. sin permiso de escritura); {Quitar}"
                : limpieza.IsFallida ? $" NO se pudieron borrar los archivos de salida guardados con guardarSalida en esta sesión (hasta {limpieza.Creados} creados; sin conexión o falló la limpieza, sin saber cuántos quedan): {Quitar}"
                : limpieza.Contados switch
                {
                    null => $" Se borraron del servidor los directorios de las salidas guardadas con guardarSalida en esta sesión (hasta {limpieza.Creados} archivo(s) creados; no se pudo saber cuántos quedaban).",
                    0 => " No quedaba en el servidor ningún archivo de salida guardado con guardarSalida en esta sesión (ya se habían borrado).",
                    int borrados => $" Se borraron del servidor los {borrados} archivo(s) de salida guardados con guardarSalida que quedaban de esta sesión."
                };
        }

        private static string DescribirBorradas(int contados) => contados == 0
            ? " No quedaba en el servidor ningún archivo de salida guardado con guardarSalida en esta sesión"
            : $" Se borraron del servidor los {contados} archivo(s) de salida guardados con guardarSalida que quedaban de esta sesión";
    }
}
