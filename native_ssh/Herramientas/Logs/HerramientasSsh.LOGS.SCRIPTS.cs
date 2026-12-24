using System.Globalization;
using System.Text;
using NativeSsh.Sesion;

namespace NativeSsh.Herramientas
{
    // Los scripts de ssh_logs: órdenes fijas construidas por native_ssh con valores ya validados (HerramientasSsh.LOGS.VALIDACION)
    // y escapados. Ninguno escribe en el servidor (sin temporales, sin redirecciones a archivos) ni usa sudo; nunca llevan
    // opciones que escriban o sigan (journalctl --vacuum-*, --rotate, --flush, -f; pm2; docker exec, rm, stop, restart).
    // - La cabecera (ConstruirCabeceraLogs): lo que sabe ssh_info de las fuentes (SondeoLogs, las mismas comprobaciones) y lo
    //   propio de la fuente pedida: el estado de la unidad (systemctl show, solo esas propiedades), los archivos de la app de
    //   pm2 o el estado del contenedor (container inspect). En 'clave=base64', como el sondeo de ssh_info.
    // - El cuerpo (ConstruirCuerpoLogs): las líneas del log. Con filtro, grep -a -F -e '<texto>' y después tail -n (las últimas
    //   'lineas' de las que lo contienen); sin él, la propia opción de líneas de cada programa. -a: sin ella, GNU grep en el
    //   locale de los canales exec (POSIX) da por binario un archivo o una tubería con un NUL o con bytes que no son UTF-8 y calla
    //   las líneas que casan («binary file matches»); con ella las da tal cual, y la respuesta avisa de los NUL y del UTF-8
    //   inválido (medido en Debian 13, CentOS Stream 10 y UBI 9; el grep de busybox corta la línea en el NUL).
    public sealed partial class HerramientasSsh
    {
        private const string PrefijoMarcaLogs = "__NS_LOGS_";

        // Las propiedades de la cabecera de systemd: el estado que hace falta para diagnosticar un servicio, y LoadState (not-found = la
        // unidad no existe: journalctl -u de un nombre mal escrito da '-- No entries --' con código 0).
        internal const string PropiedadesSystemd = "LoadState,ActiveState,SubState,NRestarts,ActiveEnterTimestamp,UnitFileState";

        // Máximo de archivos de una app de pm2 (out, error y uno de cada por instancia en modo cluster).
        internal const int MaxArchivosPm2 = 32;

        private static string ProgramaContenedor(FuenteLogsEnum fuente) => fuente == FuenteLogsEnum.Podman ? "podman" : "docker";

        // Los archivos de log de pm2 de la app (nombre de archivo ya calculado con NombreArchivoPm2), en este orden: out, error,
        // out-N y error-N (una instancia de cluster sin merge_logs).
        private static string PatronesPm2(string archivo)
        {
            string n = Escapar(archivo);
            return $"\"$d\"/{n}-out.log \"$d\"/{n}-error.log \"$d\"/{n}-out-[0-9]*.log \"$d\"/{n}-error-[0-9]*.log";
        }

        // Dentro del bucle de PatronesPm2: salta lo que no es exactamente <n>-out.log, <n>-error.log, <n>-out-<dígitos>.log o
        // <n>-error-<dígitos>.log (el glob [0-9]* recogía también los de otra app: api-out-2-out.log es de 'api-out-2'). Cada
        // forma es una rama aparte, que quita solo su prefijo: los dos recortes seguidos sobre el mismo nombre dejaban pasar el
        // de otra app cuyo nombre empieza igual (de 1-out-1-error-0.log, el error de la app '1-out-1', quedaba '0' para la app
        // '1').
        private static string SoloArchivosPm2(string archivo)
        {
            string n = Escapar(archivo);
            return $"  b=${{f##*/}}; m=${{b%.log}}; case $b in {n}-out.log|{n}-error.log) m=0 ;; {n}-out-*) m=${{m#{n}-out-}} ;; {n}-error-*) m=${{m#{n}-error-}} ;; *) continue ;; esac; case $m in ''|*[!0-9]*) continue ;; esac\n";
        }

        // El HOME de los scripts que dependen del directorio de la cuenta (pm2, docker, podman y su almacén): el directorio de
        // partida de la conexión (SesionShell.HomeDeLaConexion), el mismo de todo lo demás, no el $HOME que deje el perfil en
        // el canal exec; sin él, ninguno (pm2 sin PM2_HOME y el contexto de docker sin DOCKER_CONFIG quedan sin saberse).
        internal static string PrefijoHome(string? home) => home is null ? "unset HOME\n" : $"HOME={Escapar(home)}; export HOME\n";

        // isConHome: con el HOME de la conexión (PrefijoHome(home)); sin él, el del canal (solo pruebas de los scripts).
        internal static string ConstruirCabeceraLogs(FuenteLogsEnum fuente, string nombre, string idMarca, bool isSoloLectura = false, MarcasDockerGuardadas? marcas = null, bool isConHome = false, string? home = null)
        {
            StringBuilder script = new(4096);
            _ = script.Append("printf '%s\\n' '").Append(PrefijoMarcaLogs).Append(idMarca).Append("__'\n").Append(isConHome ? PrefijoHome(home) : string.Empty).Append(PrefijoMarcasDocker(marcas));
            _ = script.Append(FuncionValor.ReplaceLineEndings("\n")).Append('\n').Append(SondeoLogs);
            string n = Escapar(nombre);
            switch (fuente)
            {
                case FuenteLogsEnum.Systemd:
                    _ = script.Append("if command -v systemctl >/dev/null 2>&1 && [ -d /run/systemd/system ]; then\n")
                        .Append("  o=$(systemctl show --no-pager -p ").Append(PropiedadesSystemd).Append(" -- ").Append(n).Append(" 2>&1); r=$?\n")
                        .Append("  v showcodigo \"$r\"\n")
                        .Append("  if [ \"$r\" -eq 0 ]; then\n")
                        .Append("    printf '%s\\n' \"$o\" | while IFS= read -r l; do case ${l%%=*} in LoadState|ActiveState|SubState|NRestarts|ActiveEnterTimestamp|UnitFileState) v \"p_${l%%=*}\" \"${l#*=}\" ;; esac; done\n")
                        .Append("  else v showerror \"$o\"; fi\n")
                        .Append("fi\n");
                    break;
                case FuenteLogsEnum.Pm2:
                    _ = script.Append("d=\"").Append(Protocolo.Comando.DeteccionesServidor.DirectorioPm2).Append("/logs\"\n")
                        .Append("i=0\n")
                        .Append("dreal=$(readlink -f -- \"$d\" 2>/dev/null)\n")
                        .Append("for f in ").Append(PatronesPm2(NombreArchivoPm2(nombre))).Append("; do\n")
                        .Append(SoloArchivosPm2(NombreArchivoPm2(nombre)))
                        .Append("  [ -e \"$f\" ] || [ -L \"$f\" ] || continue\n")
                        .Append("  if [ \"$i\" -ge ").Append(MaxArchivosPm2.ToString(CultureInfo.InvariantCulture)).Append(" ]; then v pm2mas si; break; fi\n")
                        .Append("  v \"f$i\" \"${f##*/}\"\n")
                        .Append("  if [ -f \"$f\" ] && [ -r \"$f\" ]; then v \"fr$i\" si; else v \"fr$i\" no; fi\n")
                        .Append("  if [ -L \"$f\" ]; then r=$(readlink -f -- \"$f\" 2>/dev/null); case $r in \"$dreal\"/*) ;; *) v \"fl$i\" \"${r:-?}\" ;; esac; fi\n")
                        .Append("  i=$((i + 1))\n")
                        .Append("done\n")
                        .Append("v pm2archivos \"$i\"\n");
                    break;
                case FuenteLogsEnum.Docker or FuenteLogsEnum.Podman:
                    // docker solo si el socket es usable o remoto (si no, inspect solo daría su error de permiso: ya se sabe).
                    // En solo lectura, docker solo si no es podman (CondicionDockerNoPodman), y se ejecuta la ruta real comprobada
                    // ("$dr"), no el 'docker' del PATH; podman ni llega aquí (se rechaza antes).
                    string programa = fuente == FuenteLogsEnum.Docker && isSoloLectura ? "\"$dr\"" : ProgramaContenedor(fuente);
                    string condicion = fuente != FuenteLogsEnum.Docker ? "command -v podman >/dev/null 2>&1"
                        : isSoloLectura ? "command -v docker >/dev/null 2>&1 && " + Protocolo.Comando.DeteccionesServidor.CondicionDockerNoPodman
                        : "command -v docker >/dev/null 2>&1 && case $da in si|remoto) true ;; *) false ;; esac";
                    _ = script.Append("if ").Append(condicion).Append("; then\n")
                        .Append("  o=$(").Append(programa).Append(" container inspect --format '{{.State.Status}}|{{.RestartCount}}|{{.State.StartedAt}}' -- ").Append(n).Append(" 2>&1); r=$?\n")
                        .Append("  v inspcodigo \"$r\"; v insp \"$o\"\n")
                        .Append("fi\n");
                    break;
                default:
                    throw new System.Diagnostics.UnreachableException($"Fuente desconocida: {fuente}");
            }

            _ = script.Append("v fin si\n");
            return script.ToString();
        }

        // El cuerpo: idMarca, la marca de lectura de la primera línea (null en el modo local, que va por un flujo sin ella).
        // Sale con el código del programa del log (journalctl, tail o docker/podman logs) o con 90 si falló grep.
        // dockerSoloLectura (docker en un destino de solo lectura): la ruta real del docker que comprobó la cabecera. El cuerpo,
        // que va en otro canal (y puede tener otro PATH: el de los canales exec cambia al abrirse el shell), repite la
        // comprobación en el mismo script, exige que dé la misma ruta y ejecuta esa ruta; si no cuadra, sale con
        // CodigoDockerNoCuadraLogs sin ejecutar nada. marcas: lo que la cabecera comprobó de ese
        // binario; con ellas, el cuerpo no vuelve a leerlo si su identidad es la misma, y con otra identidad tampoco se ejecuta.
        // Sin ellas, o sin un stat que sirva aquí, lo lee entero.
        // lineas null: todas (guardarLocal sin lineas): sin -n, --tail ni tail tras el filtro; en pm2, solo con filtro.
        // marcaPm2 (pm2): lo que va al final de cada cabecera de archivo para que una línea del log igual que la cabecera no
        // pase por una: un id aleatorio por llamada (MarcaCabeceraPm2) que native_ssh quita después.
        internal static string ConstruirCuerpoLogs(FuenteLogsEnum fuente, string nombre, int? lineas, DesdeLogs? desde, string? filtro, string? idMarca, string? dockerSoloLectura = null, MarcasDockerGuardadas? marcas = null, DesdeLogs? hasta = null, string? marcaPm2 = null, bool isConHome = false, string? home = null)
        {
            StringBuilder script = new(1024);
            if (idMarca is not null)
                _ = script.Append("printf '%s\\n' '").Append(PrefijoMarcaLogs).Append(idMarca).Append("__'\n");
            if (isConHome)
                _ = script.Append(PrefijoHome(home));
            _ = script.Append("set +o pipefail\n").Append(Protocolo.Comando.DeteccionesServidor.SinOpcionesGrep).Append('\n');
            string n = Escapar(nombre);
            string? l = lineas?.ToString(CultureInfo.InvariantCulture);
            string grep = filtro is null ? string.Empty : " | grep -a -F -e " + Escapar(filtro) + (l is null ? string.Empty : " | tail -n " + l);
            switch (fuente)
            {
                case FuenteLogsEnum.Systemd:
                    // --all: sin ella journalctl cambia por «[NB blob data]» un mensaje con bytes no UTF-8 o NUL, y con filtro esas
                    // entradas no casaban; con ella salen (cortada en su primer NUL la línea que lo lleva).
                    _ = script.Append("journalctl --no-pager --all -o short-iso --unit=").Append(n);
                    if (desde is { } d)
                        _ = script.Append(" --since=").Append(Escapar(d.Journalctl));
                    if (hasta is { } h)
                        _ = script.Append(" --until=").Append(Escapar(h.Journalctl));
                    // Con 'hasta', las últimas N con tail y no con -n: el journalctl de CentOS Stream 10 no respeta --until con -n
                    // (medido en la prueba de contenedor: con -n daba entradas posteriores a --until; Debian 13 y UBI 9 sí lo respetan).
                    _ = script.Append(filtro is not null ? grep : l is null ? string.Empty : hasta is not null ? " | tail -n " + l : " -n " + l).Append('\n').Append(FinCodigosLogs);
                    break;
                case FuenteLogsEnum.Pm2:
                    // Cada archivo tras su cabecera '==> «nombre» <==' (dato del servidor entre «», como en la cabecera de la
                    // respuesta); SoloArchivosPm2 ya limita el nombre al de la app con -out/-error y dígitos: no puede traer
                    // saltos de línea ni otra cabecera.
                    _ = script.Append("d=\"").Append(Protocolo.Comando.DeteccionesServidor.DirectorioPm2).Append("/logs\"\n")
                        .Append("i=0; c=0\n")
                        .Append("for f in ").Append(PatronesPm2(NombreArchivoPm2(nombre))).Append("; do\n")
                        .Append(SoloArchivosPm2(NombreArchivoPm2(nombre)))
                        .Append("  [ -f \"$f\" ] && [ -r \"$f\" ] || continue\n")
                        .Append("  [ \"$i\" -lt ").Append(MaxArchivosPm2.ToString(CultureInfo.InvariantCulture)).Append(" ] || break\n")
                        .Append("  i=$((i + 1))\n")
                        .Append(marcaPm2 is null ? "  printf '==> «%s» <==\\n' \"${f##*/}\"\n" : $"  printf '==> «%s» <==%s\\n' \"${{f##*/}}\" '{marcaPm2}'\n");
                    // Sin grep (que siempre termina en salto), un archivo que no acaba en salto de línea pegaría la cabecera del
                    // siguiente a su última línea: se añade el salto que le falta.
                    const string SaltoQueFalta = "  [ ! -s \"$f\" ] || [ \"$(tail -c 1 -- \"$f\" | wc -l)\" -eq 1 ] || printf '\\n'\n";
                    // Sin filtro siempre hay 'lineas': pm2 no admite desde ni hasta (LeerLogsAsync), y sin acotador se piden
                    // las últimas MaxLineasLogsLocal.
                    if (filtro is null && l is null)
                        throw new InvalidOperationException("Un cuerpo de pm2 sin filtro lleva siempre 'lineas'.");
                    _ = filtro is null ? script.Append("  tail -n ").Append(l).Append(" -- \"$f\" || c=$?\n").Append(SaltoQueFalta)
                        : l is null ? script.Append("  grep -a -F -e ").Append(Escapar(filtro)).Append(" -- \"$f\"\n  r=$?; [ \"$r\" -le 1 ] || c=90\n")
                        : script.Append("  grep -a -F -e ").Append(Escapar(filtro)).Append(" -- \"$f\" | tail -n ").Append(l).Append("\n  r=(\"${PIPESTATUS[@]}\"); [ \"${r[0]}\" -le 1 ] || c=90; [ \"${r[1]}\" -eq 0 ] || c=${r[1]}\n");
                    _ = script.Append("done\nexit \"$c\"\n");
                    break;
                case FuenteLogsEnum.Docker or FuenteLogsEnum.Podman:
                    // stdout y stderr del contenedor juntos (2>&1: lo que el contenedor escribe en stderr es parte de su log).
                    if (fuente == FuenteLogsEnum.Docker && dockerSoloLectura is not null)
                        _ = script.Append(PrefijoMarcasDocker(marcas)).Append(Protocolo.Comando.DeteccionesServidor.SocketDocker).Append('\n')
                            .Append("da=$(").Append(Protocolo.Comando.DeteccionesServidor.AccesoSocketDocker).Append(")\n")
                            .Append(Protocolo.Comando.DeteccionesServidor.TipoDocker).Append('\n')
                            .Append(Protocolo.Comando.DeteccionesServidor.MarcasDocker).Append('\n')
                            .Append(Protocolo.Comando.DeteccionesServidor.ContextoDocker).Append('\n')
                            .Append("if ! { ").Append(Protocolo.Comando.DeteccionesServidor.CondicionDockerNoPodman).Append(" && [ \"$dr\" = ").Append(Escapar(dockerSoloLectura)).Append(" ] && { [ -z \"$cki\" ] || [ -z \"$dki\" ] || [ \"$dki\" = \"$cki\" ]; }; }; then printf 'ns_logs: el docker comprobado no es el que se ejecutaria (%s)\\n' \"$dr\" >&2; exit ").Append(CodigoDockerNoCuadraLogs.ToString(CultureInfo.InvariantCulture)).Append("; fi\n");
                    _ = script.Append(fuente == FuenteLogsEnum.Docker && dockerSoloLectura is not null ? Escapar(dockerSoloLectura) : ProgramaContenedor(fuente)).Append(" logs --timestamps");
                    if (desde is { } dd)
                        _ = script.Append(" --since=").Append(Escapar(dd.Docker));
                    if (hasta is { } hh)
                        _ = script.Append(" --until=").Append(Escapar(hh.Docker));
                    if (filtro is null && l is not null)
                        _ = script.Append(" --tail=").Append(l);
                    _ = script.Append(" -- ").Append(n).Append(" 2>&1").Append(grep).Append('\n').Append(FinCodigosLogs);
                    break;
                default:
                    throw new System.Diagnostics.UnreachableException($"Fuente desconocida: {fuente}");
            }

            return script.ToString();
        }

        // Tras la tubería: el código del programa del log; si fue bien, 90 si grep dio error (más de 1; 1 es «ninguna línea»).
        private const string FinCodigosLogs = "r=(\"${PIPESTATUS[@]}\")\n[ \"${r[0]}\" -eq 0 ] || exit \"${r[0]}\"\n[ \"${#r[@]}\" -lt 2 ] || [ \"${r[1]}\" -le 1 ] || exit 90\nexit 0\n";

        internal const int CodigoGrepFalloLogs = 90;

        // El cuerpo de docker en solo lectura no ejecutó docker: la comprobación no dio el binario que aprobó la cabecera.
        internal const int CodigoDockerNoCuadraLogs = 91;
    }
}
