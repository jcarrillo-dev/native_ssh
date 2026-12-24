using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;

namespace NativeSsh.Herramientas
{
    // La sección de ssh_info de las fuentes de ssh_logs: qué fuentes funcionarán en el servidor. El mismo fragmento del sondeo
    // (SondeoLogs) abre la cabecera de cada ssh_logs, que decide con él si la fuente se puede leer: las dos cosas salen de las
    // mismas comprobaciones (DeteccionesServidor), sin tabla aparte.
    public sealed partial class HerramientasSsh
    {
        // Datos: systemd (si/no), journalctl y systemctl (sus rutas), journal (AccesoJournal), pm2 (ruta), pm2home, pm2var (si
        // viene de PM2_HOME), pm2logs (si/no), docker (ruta), dockersocket, dockeracceso (AccesoSocketDocker), dockerpermisos
        // (ls -ld del socket), dockerreal, dockertipo y dockersocketreal (TipoDocker), dockermarca, dockermarcapodman,
        // dockerespodman y dockeridentidad (MarcasDocker) y podman (ruta). Solo lee: ni sondea
        // journalctl ni habla con docker.
        internal const string SondeoLogs =
            DeteccionesServidor.SinOpcionesGrep + "\n" +
            "if " + DeteccionesServidor.CondicionSystemd + "; then v systemd si; else v systemd no; fi\n" +
            "v journalctl \"$(command -v journalctl 2>/dev/null)\"\n" +
            "v systemctl \"$(command -v systemctl 2>/dev/null)\"\n" +
            "v journal \"$(" + DeteccionesServidor.AccesoJournal + ")\"\n" +
            "v pm2 \"$(command -v pm2 2>/dev/null)\"\n" +
            "p2=\"" + DeteccionesServidor.DirectorioPm2 + "\"\n" +
            "v pm2home \"$p2\"\n" +
            "v pm2var \"${PM2_HOME:+si}\"\n" +
            "if [ -n \"$p2\" ] && [ -d \"$p2/logs\" ]; then v pm2logs si; else v pm2logs no; fi\n" +
            "v docker \"$(command -v docker 2>/dev/null)\"\n" +
            DeteccionesServidor.SocketDocker + "\n" +
            "v dockersocket \"$sock\"\n" +
            "da=$(" + DeteccionesServidor.AccesoSocketDocker + ")\n" +
            "v dockeracceso \"$da\"\n" +
            DeteccionesServidor.TipoDocker + "\n" +
            "v dockerreal \"$dr\"\n" +
            "v dockertipo \"$dt\"\n" +
            "v dockersocketreal \"$sr\"\n" +
            DeteccionesServidor.MarcasDocker + "\n" +
            "v dockermarca \"$dkm\"\n" +
            "v dockermarcapodman \"$dkp\"\n" +
            "v dockerespodman \"$dke\"\n" +
            "v dockeridentidad \"$dkg\"\n" +
            DeteccionesServidor.ContextoDocker + "\n" +
            "v dockercontexto \"$dkc\"\n" +
            "dp=; if [ -n \"$sock\" ] && [ -e \"$sock\" ]; then dp=$(ls -ld -- \"$sock\" 2>/dev/null); fi; v dockerpermisos \"$dp\"\n" +
            "v podman \"$(command -v podman 2>/dev/null)\"\n" +
            "v grepreal \"$(readlink -f -- \"$(command -v grep 2>/dev/null)\" 2>/dev/null)\"\n";

        // Lo guardado de las marcas del docker del servidor en forma de variables para MarcasDocker. Va siempre, también sin nada
        // guardado (vacías): el entorno de un perfil puede traerlas y deben ser las de native_ssh. Valores del servidor, escapados
        // como cualquier dato.
        internal static string PrefijoMarcasDocker(MarcasDockerGuardadas? marcas) => marcas is null
            ? "ckr=; cki=; ckm=; ckp=\n"
            : $"ckr={Escapar(marcas.RutaReal)}; cki={Escapar(marcas.Identidad)}; ckm={Escapar(marcas.MarcaDocker)}; ckp={Escapar(marcas.MarcaPodman)}\n";

        // Lo guardado, si es de la clave de host de la conexión vigente.
        internal static MarcasDockerGuardadas? MarcasVigentes(MarcasDockerGuardadas? marcas, string? huellaHost) =>
            marcas is not null && huellaHost is not null && string.Equals(marcas.HuellaHost, huellaHost, StringComparison.Ordinal) ? marcas : null;

        // Las marcas que acaba de dar un sondeo, para guardarlas; null si no se pueden guardar (no es un binario, sin identidad
        // estable o sin un resultado claro de los dos grep: 'error' se vuelve a comprobar siempre).
        internal static MarcasDockerGuardadas? MarcasDelSondeo(IReadOnlyDictionary<string, string> datos, string? huellaHost)
        {
            string rutaReal = Dato(datos, ClaveCruda("dockerreal"));
            string identidad = Dato(datos, "dockeridentidad");
            string marcaDocker = Dato(datos, "dockermarca");
            string marcaPodman = Dato(datos, "dockermarcapodman");
            bool isGuardable = huellaHost is not null && rutaReal.Length > 0 && identidad.Length > 0 && Dato(datos, "dockertipo") == "binario" && marcaDocker is "si" or "no" && marcaPodman is "si" or "no";
            return isGuardable ? new MarcasDockerGuardadas(rutaReal, identidad, marcaDocker, marcaPodman, huellaHost) : null;
        }

        private static (string Linea, string Detalle) SeccionLogs(IReadOnlyDictionary<string, string> datos, EstadoSoloLectura soloLectura)
        {
            string linea = $"systemd: {DescribirSystemd(datos)}; pm2: {DescribirPm2(datos)}; docker: {DescribirDocker(datos, soloLectura)}; podman: {DescribirPodman(datos, soloLectura)}.";
            string detalle = $"journalctl {Citar(Dato(datos, "journalctl"))}, systemctl {Citar(Dato(datos, "systemctl"))}; pm2 {Citar(Dato(datos, "pm2"))}; docker {Citar(Dato(datos, "docker"))}, socket {Citar(Dato(datos, "dockersocket"))} {Citar(Dato(datos, "dockerpermisos"))}; podman {Citar(Dato(datos, "podman"))}\nssh_logs no usa sudo: sin permiso, lo dice; cada fuente va por una orden fija (journalctl y systemctl show, tail de los archivos de pm2, docker o podman logs e inspect)";
            return (linea, detalle);
        }

        // systemd y el acceso al journal (de los grupos, sin sondear).
        private static string DescribirSystemd(IReadOnlyDictionary<string, string> datos)
        {
            bool isJournalctl = Dato(datos, "journalctl").Length > 0;
            return Dato(datos, "systemd") != "si"
                ? isJournalctl ? "systemd no es el gestor del sistema (journalctl está, pero no hay journal del sistema que leer)" : "no (systemd no es el gestor del sistema y journalctl no está)"
                : !isJournalctl ? "systemd es el gestor, pero journalctl no está en el PATH: no se puede leer el journal" : Dato(datos, "journal") switch
                {
                    "root" => "sí, journal completo (root)",
                    "systemd-journal" => "sí, journal completo (grupo systemd-journal)",
                    "adm" or "wheel" => $"sí; journal completo si la distribución da acceso al grupo {Dato(datos, "journal")} (Debian lo da a adm; Arch y Fedora, a wheel y adm); si no, solo tus propias entradas",
                    "propio" => "sí, pero solo tus propias entradas (sin root ni los grupos systemd-journal, adm o wheel): las unidades del sistema saldrán vacías",
                    _ => $"sí; acceso al journal desconocido {Citar(Dato(datos, "journal"))}"
                };
        }

        internal static string DescribirPm2(IReadOnlyDictionary<string, string> datos)
        {
            string origen = Dato(datos, "pm2var") == "si" ? "PM2_HOME" : "por defecto";
            string enPath = Dato(datos, "pm2").Length > 0 ? "pm2 en el PATH" : "pm2 no está en el PATH (no hace falta: se leen sus archivos)";
            return Dato(datos, "pm2home").Length == 0
                ? $"no se sabe dónde estarían sus archivos: PM2_HOME no está definido y la conexión no tiene directorio de partida; {enPath}"
                : Dato(datos, "pm2logs") == "si"
                ? $"sí, archivos de log en {Citar(Dato(datos, "pm2home") + "/logs")} ({origen}); {enPath}"
                : $"no hay {Citar(Dato(datos, "pm2home") + "/logs")} ({origen}); {enPath}";
        }

        // Por qué el docker del servidor puede ser podman (que escribe en su almacén al consultarlo), o null si es un binario que
        // no es podman con un socket usable que no es el de podman. En los destinos de solo lectura, ssh_logs no usa un docker así
        // (fallo cerrado: si no se puede saber, cuenta como podman).
        internal static string? DockerComoPodman(IReadOnlyDictionary<string, string> datos) =>
            Dato(datos, "dockertipo") switch
            {
                "podman" => $"el docker del PATH es podman ({Citar(Dato(datos, "dockerreal"))})",
                "script" => $"el docker del PATH ({Citar(Dato(datos, "dockerreal"))}) es un script, no el binario de docker (p. ej. el de podman-docker, que llama a podman)",
                "binario" when Dato(datos, "dockerreal").Length == 0 => "no se pudo resolver la ruta real del docker del PATH",
                "binario" when Dato(datos, "dockerespodman") == "si" => $"el docker del PATH ({Citar(Dato(datos, "dockerreal"))}) es el mismo archivo que el podman del PATH",
                "binario" when Dato(datos, "dockermarcapodman") != "no" => $"el docker del PATH ({Citar(Dato(datos, "dockerreal"))}) {(Dato(datos, "dockermarcapodman") == "si" ? "lleva dentro la marca de podman (containers/podman)" : "no se pudo leer para comprobar que no es podman")}",
                "binario" when Dato(datos, "dockercontexto") != "defecto" => Dato(datos, "dockercontexto") == "otro" ? "hay un contexto de docker distinto del de por defecto (DOCKER_CONTEXT o currentContext de ~/.docker/config.json): no se puede saber a qué demonio va" : "hay un ~/.docker/config.json que no se puede leer: no se puede saber el contexto de docker",
                "binario" when Dato(datos, "dockermarca") != "si" => $"el docker del PATH ({Citar(Dato(datos, "dockerreal"))}) no lleva la marca del cliente de docker (github.com/docker/cli): no se puede saber si es docker",
                "binario" => Dato(datos, "dockersocketreal") is var socket && socket.Contains("podman", StringComparison.Ordinal) ? $"el socket de docker es el de podman ({Citar(socket)})"
                    : Dato(datos, "dockeracceso") == "remoto" ? "DOCKER_HOST apunta a un demonio que no es un socket local: no se puede saber si es podman"
                    : socket.Length == 0 && Dato(datos, "dockeracceso") == "si" ? "no se pudo resolver la ruta real del socket de docker"
                    : null,
                _ => "no se pudo saber qué es el docker del PATH"
            };

        private static string DescribirDocker(IReadOnlyDictionary<string, string> datos, EstadoSoloLectura soloLectura)
        {
            if (Dato(datos, "docker").Length == 0)
                return "no está";
            if (DockerComoPodman(datos) is { } motivo)
                return soloLectura.IsSoloLectura ? $"instalado, pero {motivo}: {EnEsteDestino(soloLectura)} ssh_logs no lo usa (podman escribe en su almacén al consultarlo)" : $"instalado; {motivo}";

            string socket = Citar(Dato(datos, "dockersocket"));
            return Dato(datos, "dockeracceso") switch
            {
                "si" => $"instalado, con acceso al socket {socket}",
                "no" => $"instalado, sin acceso al socket {socket} ({Citar(Dato(datos, "dockerpermisos"))}; native_ssh no usa sudo)",
                "sin_socket" => $"instalado, sin socket en {socket} (¿el demonio no está en marcha?)",
                "remoto" => "instalado, con DOCKER_HOST a un demonio que no es un socket local (no se comprueba el acceso)",
                _ => $"instalado, acceso desconocido {Citar(Dato(datos, "dockeracceso"))}"
            };
        }

        private static string DescribirPodman(IReadOnlyDictionary<string, string> datos, EstadoSoloLectura soloLectura) =>
            Dato(datos, "podman").Length == 0 ? "no está"
            : soloLectura.IsSoloLectura ? $"instalado, pero {EnEsteDestino(soloLectura)} ssh_logs no lo usa (podman escribe en su almacén al consultarlo)"
            : "instalado (los contenedores de tu usuario)";

        // Sin poder comprobar si es de solo lectura, ssh_logs rechaza igual podman (fallo cerrado), pero no consta que lo sea.
        private static string EnEsteDestino(EstadoSoloLectura soloLectura) =>
            soloLectura.IsSinComprobar ? "en este destino, del que no se pudo comprobar si es de solo lectura," : "en este destino de solo lectura";
    }
}
