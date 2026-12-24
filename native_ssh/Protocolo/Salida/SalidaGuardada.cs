using System.Globalization;
using System.Text;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Protocolo.Salida
{
    // Lo que contó en el servidor el borrado de los directorios de guardarSalida (SalidaGuardada.ScriptLimpieza): las
    // salidas que había antes de borrar, las que quedan en los directorios que no se pudieron borrar, esos shells y lo demás
    // que queda en ellos (entradas que no son salidas del protocolo). Quedan y Otros son null si alguno de esos directorios no
    // se pudo listar (p. ej. sin permiso de lectura): entonces no se sabe lo que queda.
    public sealed record RecuentoLimpieza(int Contados, int? Quedan, Guid[] ShellsQueSiguen, int? Otros);

    // Lo que se sabe del archivo de un comando lanzado con guardarSalida. Archivo, Lineas, Bytes, IsSinSaltoFinal, IsTerminado
    // y Error vienen de las marcas que el envoltorio deja en el terminal (FiltroMarcasGuardado): la ruta al empezar (A), el
    // recuento al terminar (F) o, si no llegó a ejecutarse, el motivo (E). Lineas y Bytes son null si no se pudieron contar (el
    // archivo ya no estaba al terminar). VistaPrevia la lee después la sesión por un canal exec (SesionShell), nunca si la
    // petición tiene un secreto propio, y la guarda ya compuesta (SalidaGuardada.ComponerVistaPrevia: el texto, con los
    // secretos de la sesión tapados); MotivoSinVistaPrevia dice por qué no la hay cuando debía haberla. IsSinEspacio: al acabar el
    // comando no quedaba sitio donde se guardó, así que el archivo puede estar cortado; se mira en el mismo canal.
    public sealed record InformeGuardado(string? Archivo, long? Lineas, long? Bytes, string? VistaPrevia, string? Error, bool IsSinSaltoFinal = false)
    {
        public bool IsTerminado { get; init; }

        public string? MotivoSinVistaPrevia { get; init; }

        public bool IsSinEspacio { get; init; }
    }

    // ssh_exec con guardarSalida=true: la salida completa del comando (stdout y stderr, como en el terminal) va a un
    // archivo del servidor y no a la respuesta. El comando del usuario se envuelve al enviarlo al shell (SesionShell, que
    // conoce el shell que lo ejecuta) y viaja por el protocolo de siempre (ConstructorComando.EscribirComando): por el PTY,
    // con la cola y el centinela intactos; el envoltorio es solo el texto que se evalúa.
    // Archivo: /tmp/native_ssh-<usuario>/<id del shell>/<id de la petición>.out, donde <usuario> es el de la sesión en el
    // servidor ('id -un' en el propio servidor: es el que cuenta para los permisos) y <id del shell> es aleatorio (128 bits)
    // y propio de cada shell de la sesión. Seguridad (un /tmp común lo pueden tocar otros usuarios del servidor):
    // - /tmp debe tener el bit sticky (o ser del propio usuario): sin él, otro usuario podría renombrar el directorio base y
    //   poner el suyo entre la comprobación y el uso;
    // - el directorio base se crea con 'mkdir -m 700' seguido de 'chmod 700' (con una ACL por defecto en /tmp, la máscara
    //   queda así sin permisos y ninguna entrada con nombre da acceso) y, exista ya o no, se comprueba que no es un enlace,
    //   que es un directorio, que es del usuario (-O) y que 'ls -ld' da exactamente drwx------ (el de GNU coreutils añade
    //   '+' si hay ACL, y entonces se rechaza; el de busybox no la muestra): si no, error sin escribir nada (un
    //   /tmp/native_ssh común lo podría crear antes otro usuario para leer o redirigir las salidas, incluidas las de root).
    //   Si lo acaba de crear el propio envoltorio y no cumple (una ACL por defecto en /tmp que el 'ls' de GNU marca con '+'),
    //   lo vuelve a borrar ('rmdir': está vacío) y el error lo dice así, no que ya existía.
    //   Con el base así, nadie más puede crear, renombrar ni sustituir nada dentro;
    // - el directorio del shell se crea igual ('mkdir -m 700' y 'chmod 700', exclusivo como 'mktemp -d': falla si ya
    //   existe) y se comprueba igual; el nombre lo fija C#, así que la limpieza (ScriptLimpieza) sabe qué borrar sin leer
    //   nada del shell;
    // - el archivo se crea en una subshell con umask 077 y noclobber ('set -C'), y después 'chmod 600' (una ACL por defecto
    //   anula la umask al crearlo): nunca pisa uno que exista; el comando escribe en él anexando (un 'set -C' del usuario no
    //   lo impide).
    // El comando se evalúa en el shell de la sesión (como sin guardarSalida: sus 'export' y 'cd' cuentan) con su salida y su
    // error redirigidos al archivo; la entrada sigue siendo el terminal (ssh_input funciona y sudo pide la contraseña por el
    // terminal, que sí se ve). El código de salida es el del comando. Si no se pudo preparar el archivo, el comando no se
    // ejecuta y la marca E dice por qué (la sesión lo termina en Error: SesionShell.EjecutarAsync).
    // Al crear el directorio de un shell se barren los de otros shells del mismo base sin nada modificado en 24 h (restos de
    // un proceso que murió sin limpiar; un comando que sigue escribiendo mantiene reciente su archivo). Antes de cada comando
    // se comprueba el cupo del shell (MaxArchivosPorShell, MaxBytesPorShell): por encima, error sin ejecutarlo. No se corta
    // un comando a medias: el cupo se mira antes, y un solo comando puede escribir más.
    // Nada derivado de lo que hay en el archivo viaja por el terminal: las marcas solo llevan números (líneas, bytes) y la
    // ruta, que no sale de la salida; la vista previa la lee la sesión después por un canal exec (ScriptVistaPrevia), y no se
    // lee si se envió un secreto. Las marcas no llegan al búfer de la salida (FiltroMarcasGuardado las quita al pasar), así
    // que ninguna página ni desdeByte puede enseñar un trozo. Van al terminal con printf '%s_%s', así que el texto del
    // envoltorio no las contiene (una traza de 'set -v' no las imita); llevan un nonce por petición. La preparación y el
    // resumen son procesos limpios (sin las opciones ni la traza del shell); lo que el shell de la sesión traza con 'set -x'
    // es la invocación de los dos, '(( 1 ))' y los "eval" del comando con su ruta: los ids y la ruta, nunca la salida.
    public static class SalidaGuardada
    {
        public const int MaxArchivosPorShell = 100;
        public const long MaxBytesPorShell = 256L * 1024 * 1024;
        public const int LineasVistaPrevia = 5;
        public const int MaxBytesLineaVistaPrevia = 512;

        // Lo que lee la vista previa (ScriptVistaPrevia): el primer MiB del archivo (una primera línea enorme no se lee
        // entera), sus 5 primeras líneas, de cada una lo que sigue a su último '\r' seguido de algo que no es otro '\r' (como en un terminal: de
        // una barra de progreso, lo último que mostró, aunque la línea pase del recorte; RC3), cortadas a 513 bytes (el byte de más dice que la línea seguía) y, en total, como
        // mucho esto.
        public const int MaxBytesVistaPrevia = LineasVistaPrevia * (MaxBytesLineaVistaPrevia + 2);

        // El texto que se evalúa en el shell en lugar del comando. nonce: el de las marcas (FiltroMarcasGuardado).
        // idShell: el del shell que lo ejecuta (su directorio). prefijo: OpcionesNativeSsh.PrefijoGuardado ('/tmp/native_ssh');
        // el base es prefijo + '-<usuario>' (RutasShell.Usuario, medido al abrir con 'id -un') y su padre, el directorio que
        // debe tener el bit sticky. En el shell de la sesión solo quedan tres cosas: la preparación, en un proceso limpio por
        // las rutas medidas (crea y comprueba el archivo y da la marca A o la E con el motivo); el comando, evaluado en el shell
        // (sus 'cd' y 'export' cuentan, como sin guardarSalida) con su salida anexada a la ruta literal que compone C#; y el
        // resumen, en otro proceso limpio, con "$?" (da la marca F y sale con el código del comando; su F no cuenta si no hubo A:
        // FiltroMarcasGuardado). Siempre la F y el código: si el archivo ya no está (el barrido de 24 h de otra sesión), la F lo
        // dice con -1 y el código sigue siendo el del comando. La preparación sale con CodigoPreparada si dejó el archivo listo
        // y con 0 si no (tras su marca E): '<preparación> || (( $? != CodigoPreparada )) || "eval" '(( 1 )) && "eval" <comando>
        // >><ruta> 2>&1''. Así una preparación que rechaza queda a la izquierda de '||' y la lista termina con 0, y con 'set -e'
        // de un comando anterior el shell sigue (antes, '<preparación> && "eval" …; <resumen>' acababa en el resumen, que salía
        // con el 1 de la preparación como última orden de la línea, y errexit cerraba el shell: la respuesta era la de un shell
        // perdido en vez del motivo); una preparación que no llegó a correr o que murió (otro código: 126, 127, 128 + la señal)
        // tampoco ejecuta el comando. El "eval" de fuera empieza con el 1 de '(( 80 != 80 ))': '(( 1 ))' deja $? en 0 antes del
        // "eval" del comando, que empieza así con el mismo $? que sin guardarSalida (antes iba justo detrás del '||': 'echo $?'
        // daba 1 y, con 'set -e', '(exit)' cerraba el shell). La redirección va en el "eval" de dentro: con 'set -x', la traza de
        // '(( 1 ))' y de los "eval" va al terminal y al archivo solo la del comando. El texto de dentro es de una línea: el
        // comando sigue en la línea en que acaba la preparación ($LINENO, como antes). Los dos "eval" van al final de su lista:
        // con 'set -e', un comando que falla cierra el shell, igual que sin guardarSalida. Sin llaves ni '!' (palabras
        // reservadas, que un alias rompe) ni '&& (( 1 ))' detrás del comando (con él, 'set -e' dejaba de aplicarse dentro del
        // comando en bash 5.3 y no en 4.2); '((' no es una palabra: ni un alias ni una función pueden llamarse así. Ni
        // variables, ni 'builtin', ni nada que un comando anterior pueda cambiar (antes, 'readonly n', 'declare -u u' o una
        // función 'builtin' rompían el envoltorio o lo hacían mentir). Medido en bash 4.2.46,
        // 4.4.20, 5.0.17 y 5.3.20 con la tabla de efectos de las pruebas (TablaCodigoInicial: preparación lista, que rechaza,
        // que muere o que no corre × 'set -e' × comando, contra lo mismo sin guardarSalida).
        // Lo que se traza con 'set -x' en el shell: la ruta y los ids, nunca la salida.
        public static string Envolver(string comando, Guid nonce, Guid idShell, string idPeticion, string prefijo, RutasShell rutas, string path)
        {
            string n = nonce.ToString("N");
            string s = idShell.ToString("N");
            if (rutas.Usuario is not { } usuario)
                return ConstructorComando.ProcesoLimpio(rutas, path, $"printf '%s_%s_E_usuario__0_0__\\n' '__NSG' '{n}' >&2", string.Empty);

            string ruta = $"{prefijo}-{usuario}/{s}/{idPeticion}.out";
            string preparacion = ConstructorComando.ProcesoLimpio(rutas, path, Sustituir(PlantillaPreparacion, n, s, idPeticion, prefijo), Literal(usuario));
            string resumen = ConstructorComando.ProcesoLimpio(rutas, path, Sustituir(PlantillaResumen, n, s, idPeticion, prefijo), $"\"$?\" {Literal(ruta)}");
            string evaluado = $"(( 1 )) && \"eval\" {Literal(comando)} >>{Literal(ruta)} 2>&1";
            return string.Create(CultureInfo.InvariantCulture, $"{preparacion} || (( $? != {CodigoPreparada} )) || \"eval\" {Literal(evaluado)}; {resumen}");
        }

        // Código con que sale la preparación cuando el archivo quedó listo (cualquier otro: el comando no se ejecuta).
        public const int CodigoPreparada = 80;

        // Las plantillas corren en procesos limpios (ConstructorComando.ProcesoLimpio): sin nada del shell de la sesión.
        private static string Sustituir(string plantilla, string n, string s, string idPeticion, string prefijo) => plantilla
            .Replace("@PREFIJO@", Literal(prefijo), StringComparison.Ordinal)
            .Replace("@PADRE@", Literal(Padre(prefijo)), StringComparison.Ordinal)
            .Replace("@N@", n, StringComparison.Ordinal)
            .Replace("@S@", s, StringComparison.Ordinal)
            .Replace("@I@", idPeticion, StringComparison.Ordinal)
            .Replace("@MAXF@", MaxArchivosPorShell.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("@MAXB@", MaxBytesPorShell.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("@PREPARADA@", CodigoPreparada.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("@SHELL@", PatronDirectorioShell, StringComparison.Ordinal);

        // El nombre del directorio de un shell (su id con el formato "N": 32 hexadecimales en minúsculas) como patrón de 'case':
        // el barrido de 24 h solo mira esos. En el mismo base puede haber lo que no es de ningún shell: contra la propia máquina,
        // con el mismo usuario y el temporal de serie, la bandeja local de native_ssh (<temporal>/native_ssh-<usuario>) es este
        // mismo directorio, y el barrido se llevaba su send, recv y logs. Cada carácter con su lista, sin rangos: un rango sigue
        // el orden del locale.
        private static readonly string PatronDirectorioShell = new StringBuilder().Insert(0, "[0123456789abcdef]", 32).ToString();

        // En lugar de Envolver cuando la sesión ya tiene MaxShellsConGuardado shells con salidas guardadas sin borrar y este
        // shell aún no tiene directorio (SesionShell): no crea nada ni ejecuta el comando; solo la marca E con el tope.
        public static string EnvolverSinCupoShells(Guid nonce, int maxShells, RutasShell rutas, string path) =>
            ConstructorComando.ProcesoLimpio(rutas, path, $"printf '%s_%s_E_shells__%d_0__\\n' '__NSG' '{nonce:N}' {maxShells.ToString(CultureInfo.InvariantCulture)} >&2", string.Empty);

        // En un proceso limpio (ConstructorComando.ProcesoLimpio): sus opciones y funciones no tocan el shell de la sesión. Da
        // la marca A con la ruta del archivo y sale con CodigoPreparada o, si algo no cumple, la marca E en el terminal (stderr)
        // y sale con 0, que deja la lista de Envolver en éxito sin ejecutar el comando. Sin traza
        // ('set -x', 'set -v'), 'set -e', 'set -u', 'set -f', failglob ni nullglob del usuario; LC_ALL=C para leer el modo de
        // 'ls'.
        private static readonly string PlantillaPreparacion = """
            { builtin set +x +v; } 2>/dev/null
            builtin set +e +u +f; builtin shopt -u failglob nullglob 2>/dev/null; builtin unset GLOBIGNORE
            __ns_ge() { builtin printf '%s_%s_E_%s_%s_%s_%s__\n' '__NSG' '@N@' "$1" "$(builtin printf '%s' "${2-}" | command base64 | command tr -d '\n')" "${3:-0}" "${4:-0}" >&2; builtin exit 0; }
            __ns_gk() { builtin [ ! -L "$1" ] && builtin [ -d "$1" ] && builtin [ -O "$1" ] && case $(LC_ALL=C command ls -ld -- "$1" 2>/dev/null) in 'drwx------ '*|'drwx------. '*) builtin true ;; *) builtin false ;; esac; }
            u=$(command id -un 2>/dev/null)
            case $u in ''|*/*|.|..) __ns_ge usuario "$u" ;; esac
            builtin [ "$u" = "$1" ] || __ns_ge usuario "$u"
            builtin [ -k @PADRE@ ] || builtin [ -O @PADRE@ ] || __ns_ge tmp @PADRE@
            b=@PREFIJO@-$u
            if command mkdir -m 700 -- "$b" 2>/dev/null; then
              command chmod -- 700 "$b" 2>/dev/null
              __ns_gk "$b" || { command rmdir -- "$b" 2>/dev/null && __ns_ge basenuevo "$b" 1; __ns_ge basenuevo "$b" 0; }
            fi
            __ns_gk "$b" || __ns_ge base "$b"
            d=$b/@S@
            if command mkdir -m 700 -- "$d" 2>/dev/null; then
              command chmod -- 700 "$d" 2>/dev/null
              for x in "$b"/*; do
                { builtin [ "$x" != "$d" ] && builtin [ -d "$x" ] && builtin [ ! -L "$x" ]; } || continue
                case ${x##*/} in @SHELL@) ;; *) continue ;; esac
                r=$(command find "$x" -mmin -1440 2>/dev/null) && builtin [ -z "$r" ] && command rm -rf -- "$x"
              done
            fi
            __ns_gk "$d" || __ns_ge sesion "$d"
            n=0; t=0
            for x in "$d"/*; do
              builtin [ -f "$x" ] || continue
              s=$(command wc -c < "$x" 2>/dev/null) || s=0
              n=$((n + 1)); t=$((t + s))
            done
            builtin [ "$n" -lt @MAXF@ ] || __ns_ge archivos "$d" "$n" "$t"
            builtin [ "$t" -lt @MAXB@ ] || __ns_ge bytes "$d" "$n" "$t"
            f=$d/@I@.out
            { (builtin umask 077; builtin set -C; builtin : >"$f") && command chmod -- 600 "$f"; } 2>/dev/null || __ns_ge archivo "$f"
            builtin printf '%s_%s_A_%s__\n' '__NSG' '@N@' "$(builtin printf '%s' "$f" | command base64 | command tr -d '\n')"
            builtin exit @PREPARADA@
            """.ReplaceLineEndings("\n");

        // Un proceso limpio justo detrás del comando, con su código ("$?" del shell) en $1 y la ruta en $2: imprime la marca F y
        // sale con él, así que el código del envoltorio es el del comando. Solo números: líneas, bytes y si el archivo no termina
        // en salto (1).
        // Líneas: las de 'wc -l' más una si el archivo no termina en salto (una última línea sin '\n' cuenta, como en la
        // cabecera de ssh_read_file); -1 si no se pudo contar (el archivo ya no estaba). Parámetros posicionales ($1 código, $2
        // ruta, $3 bytes, $4 líneas, $5 sin salto final).
        private static readonly string PlantillaResumen = """
            builtin set +e +u +f
            builtin set -- "$1" "$2" "$(command wc -c 2>/dev/null <"$2" || builtin printf '%s' -1)" "$(command wc -l 2>/dev/null <"$2" || builtin printf '%s' -1)"
            builtin set -- "$1" "$2" "$(($3))" "$(($4))" 0
            if builtin [ "$3" -gt 0 ] && builtin [ "$4" -ge 0 ] && builtin [ "$(command tail -c 1 "$2" 2>/dev/null | command wc -l)" -eq 0 ]; then builtin set -- "$1" "$2" "$3" "$(($4 + 1))" 1; fi
            builtin printf '%s_%s_F_%d_%d_%d__\n' '__NSG' '@N@' "$4" "$3" "$5"
            builtin exit "$1"
            """.ReplaceLineEndings("\n");

        // Por un canal exec (sin el shell ni el terminal), acotado como ssh_read_file: el principio del archivo para la vista
        // previa. Solo un archivo regular que no sea un enlace (código 3 si no). Si sus primeras líneas no caben en lo que se
        // lee (1 MiB), la última que da llegó cortada: lo dice con el código CodigoVistaPreviaCortada (la vista previa es la
        // misma), porque lo que queda de esa línea tras quitar la barra de progreso ('\r') puede ser un principio de secreto.
        public static string ScriptVistaPrevia(string archivo) => $$"""
            f={{Literal(archivo)}}
            { [ -f "$f" ] && [ ! -L "$f" ]; } || exit 3
            head -c {{MaxBytesLecturaVistaPrevia}} -- "$f" | head -n {{LineasVistaPrevia}} | LC_ALL=C sed 's/.*'$'\r''\([^'$'\r'']\)/\1/' | cut -b 1-{{MaxBytesLineaVistaPrevia + 1}} | head -c {{MaxBytesVistaPrevia}}
            c=0
            [ "$(head -n {{LineasVistaPrevia}} -- "$f" | head -c {{MaxBytesLecturaVistaPrevia + 1}} | wc -c)" -le {{MaxBytesLecturaVistaPrevia}} ] || c={{CodigoVistaPreviaCortada}}
            {{SumarSinEspacio}}
            exit "$c"
            """.ReplaceLineEndings("\n");

        // Solo si queda sitio, sin leer nada del archivo: con un secreto propio de la petición no se lee, y sin líneas no hay qué
        // enseñar, pero con el disco lleno desde el principio la salida también queda en nada.
        public static string ScriptEspacio(string archivo) => $$"""
            f={{Literal(archivo)}}
            { [ -f "$f" ] && [ ! -L "$f" ]; } || exit 3
            c=0
            {{SumarSinEspacio}}
            exit "$c"
            """.ReplaceLineEndings("\n");

        // Sin un bloque libre para la cuenta donde está el archivo, lo que el comando siguió escribiendo se perdió, y con ello su propio
        // error, que va al mismo archivo. 'stat -f' (GNU y busybox) mira solo ese sistema de archivos. Uno que no dice cuántos bloques
        // tiene da 0 de 0: no se sabe. Una cuota agotada no se ve así.
        private static string SumarSinEspacio => $"case $(stat -f -c %a/%b -- \"$f\" 2>/dev/null) in 0/[1-9]*) c=$((c + {CodigoSinEspacio})) ;; esac";

        // Lo que se lee del archivo para la vista previa, y el código con que su script dice que la última línea quedó cortada.
        private const int MaxBytesLecturaVistaPrevia = 1024 * 1024;
        public const int CodigoVistaPreviaCortada = 4;

        // Lo que se suma al código de los dos scripts si no queda sitio (SumarSinEspacio).
        public const int CodigoSinEspacio = 8;

        // La ruta que dio la marca A es la que corresponde a este shell y esta petición (prefijo-<usuario>/<shell>/<id>.out):
        // la vista previa solo lee esa.
        public static bool IsRutaEsperada(string archivo, string prefijo, Guid idShell, string idPeticion)
        {
            string inicio = prefijo + "-";
            string sufijo = $"/{idShell:N}/{idPeticion}.out";
            return archivo.Length > inicio.Length + sufijo.Length
                && archivo.StartsWith(inicio, StringComparison.Ordinal)
                && archivo.EndsWith(sufijo, StringComparison.Ordinal)
                && !archivo.AsSpan(inicio.Length, archivo.Length - inicio.Length - sufijo.Length).Contains('/');
        }

        // Por un canal exec (sin el shell): borra los directorios de los shells indicados, solo si el base sigue siendo un
        // directorio propio y no un enlace. Los nombres son hexadecimales (los fija C#). Cuenta las salidas del protocolo
        // (los '<id>.out' regulares de primer nivel, no lo que el comando dejara allí) antes de borrar y, en los directorios
        // que siguen existiendo después (el borrado falló, p. ej. un directorio sin permiso de escritura, o el base sin él:
        // entonces el directorio queda vacío), las que quedan y cuántas otras entradas; lo dice en su última línea
        // ('__ns_archivos=<antes>_<quedan>_<shells que siguen, separados por comas>_<otras>', RecuentoLimpieza; <otras> es -1
        // si algún directorio no se pudo listar). Código 0 si se borró todo, 1 si algún directorio sigue, 2 si no se pudo comprobar nada (no se
        // supo el usuario, o el base es un enlace, no es un directorio o no es propio) y 3 si el base no está (ni como enlace): en los dos
        // últimos no borra nada. Quien llama distingue así un base que no está, donde no queda nada que revisar si no se creó nada,
        // de uno sustituido.
        public const int CodigoLimpiezaParcial = 1;
        public const int CodigoLimpiezaSinComprobar = 2;
        public const int CodigoLimpiezaSinBase = 3;

        public static string ScriptLimpieza(ReadOnlySpan<Guid> idsShell, string prefijo)
        {
            StringBuilder ids = new();
            foreach (Guid id in idsShell)
                _ = ids.Append(' ').Append(id.ToString("N"));

            return $$"""
                c=0
                q=0
                o=0
                k=0
                r=2
                s=
                u=$(id -un 2>/dev/null)
                b={{Literal(prefijo)}}-$u
                if [ -n "$u" ] && [ ! -e "$b" ] && [ ! -L "$b" ]; then
                  r=3
                elif [ -n "$u" ] && [ -d "$b" ] && [ ! -L "$b" ] && [ -O "$b" ]; then
                  r=0
                  for g in{{ids}}; do
                    d=$b/$g
                    { [ -d "$d" ] && [ ! -L "$d" ]; } || continue
                    { [ -r "$d" ] && [ -x "$d" ]; } || k=1
                    for x in "$d"/*.out; do
                      { [ -f "$x" ] && [ ! -L "$x" ]; } && c=$((c + 1))
                    done
                    rm -rf -- "$d" 2>/dev/null
                    if [ -e "$d" ]; then
                      r=1
                      s=$s,$g
                      { [ -r "$d" ] && [ -x "$d" ]; } || k=1
                      for x in "$d"/*.out; do
                        { [ -f "$x" ] && [ ! -L "$x" ]; } && q=$((q + 1)) && o=$((o - 1))
                      done
                      for x in "$d"/* "$d"/.[!.]* "$d"/..?*; do
                        { [ -e "$x" ] || [ -L "$x" ]; } && o=$((o + 1))
                      done
                    fi
                  done
                fi
                [ "$k" = 0 ] || o=-1
                printf '\n__ns_archivos=%d_%d_%s_%d\n' "$c" "$q" "${s#,}" "$o"
                exit $r
                """.ReplaceLineEndings("\n");
        }

        // Lo que contó ScriptLimpieza (su última línea); null si la salida no la trae o no cuadra.
        public static RecuentoLimpieza? LeerRecuentoLimpieza(ReadOnlySpan<byte> salida)
        {
            ReadOnlySpan<byte> etiqueta = "\n__ns_archivos="u8;
            int inicio = salida.LastIndexOf(etiqueta);
            if (inicio < 0)
                return null;

            ReadOnlySpan<byte> resto = salida[(inicio + etiqueta.Length)..];
            int fin = resto.IndexOf((byte)'\n');
            string linea = Encoding.ASCII.GetString(fin < 0 ? resto : resto[..fin]);
            DepuracionInterna.Escribir($"recuento de la limpieza: '{linea}'");
            string[] campos = linea.Split('_');
            if (campos.Length != 4)
                return SinRecuento(linea, $"{campos.Length} campos en lugar de 4");

            // Enteros anchos (long, y double si tampoco caben) sin TryParse: un campo raro queda en la traza con la línea cruda.
            if (Entero(campos[0], linea) is not { } contados || Entero(campos[1], linea) is not { } quedan || Entero(campos[3], linea) is not { } otros)
                return null;
            if (contados is < 0 or > int.MaxValue || quedan is < 0 or > int.MaxValue || otros is < -1 or > int.MaxValue)
                return SinRecuento(linea, $"un recuento fuera de rango ({contados}, {quedan}, {otros})");

            using PooledListRef<Guid> siguen = new();
            foreach (string id in campos[2].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Guid.TryParseExact(id, "N", out Guid shell))
                    return SinRecuento(linea, $"'{id}' no es el id de un shell");
                siguen.Add(shell);
            }

            bool isListado = otros >= 0;
            return new RecuentoLimpieza((int)contados, isListado ? (int)quedan : null, siguen.Span.ToArray(), isListado ? (int)otros : null);
        }

        // La línea del recuento no cuadra con lo que escribe ScriptLimpieza: quien llama lo trata como un recuento desconocido
        // (sin comprobar), y en la traza queda la línea cruda con el motivo.
        private static RecuentoLimpieza? SinRecuento(string linea, string motivo)
        {
            DepuracionInterna.Escribir($"recuento de la limpieza que no cuadra ({motivo}): '{linea}'");
            return null;
        }

        // Un entero de una marca o del recuento, leído como long (y como double si no cabe, para dejar el valor en la traza),
        // o null con la línea cruda en la traza si no es un número. Lo escribe un script propio: un valor así es un fallo
        // nuestro o una salida alterada, nunca algo que se descarte en silencio.
        private static long? Entero(string campo, string linea)
        {
            try
            {
                return long.Parse(campo, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            }
            catch (OverflowException ex)
            {
                DepuracionInterna.Escribir($"entero que no cabe en long ('{campo}' = {double.Parse(campo, NumberStyles.Float, CultureInfo.InvariantCulture).ToString("R", CultureInfo.InvariantCulture)}) en '{linea}': {ex.Message}");
                return null;
            }
            catch (FormatException ex)
            {
                DepuracionInterna.Escribir($"campo que no es un entero ('{campo}') en '{linea}': {ex.Message}");
                return null;
            }
        }

        // Una marca ya separada por FiltroMarcasGuardado: tipo ('A', 'F' o 'E') y sus campos. Devuelve el informe con ella
        // aplicada (una marca con otros campos no cambia nada).
        public static InformeGuardado Aplicar(InformeGuardado informe, char tipo, string[] campos)
        {
            DepuracionInterna.Escribir($"marca {tipo}: {string.Join('_', campos)}");
            return AplicarMarca(informe, tipo, campos);
        }

        private static InformeGuardado AplicarMarca(InformeGuardado informe, char tipo, string[] campos) => (tipo, campos) switch
        {
            ('A', [string ruta]) => informe with { Archivo = Decodificar(ruta) ?? informe.Archivo },
            // Un recuento negativo (-1) es el archivo que ya no estaba al contarlo; uno que no es un número, null con la marca en
            // la traza (Entero).
            ('F', [string l, string b, string z]) => informe with
            {
                Lineas = Entero(l, $"F_{l}_{b}_{z}") is >= 0 and var nl ? nl : null,
                Bytes = Entero(b, $"F_{l}_{b}_{z}") is >= 0 and var nb ? nb : null,
                IsSinSaltoFinal = z == "1",
                IsTerminado = true
            },
            ('E', [string codigo, string ruta, string n, string t]) => informe with { Error = DescribirError(codigo, Decodificar(ruta) ?? string.Empty, n, t) },
            _ => informe
        };

        // El error de la marca E como lo cita la respuesta. Sus campos llegaron del servidor (la ruta, el código y los números de una
        // marca que pudo mezclarse en el pseudoterminal): escapado como el demás texto del servidor en los errores. Se escapa al
        // citarlo, en la cola del shell con los secretos de la sesión de la petición ('secretos', y los del contexto), y no al leer la marca: la bomba del shell la lee
        // sin contexto, y escapado antes de tapar, un secreto con un control o un separador de Unicode ya no se reconocería. Lo que
        // el error decide (el código, «n == 1») se decide sobre los campos tal como llegaron.
        public static string? ErrorVisible(InformeGuardado informe, SecretosSesion? secretos = null) => informe.Error is { } error ? Herramientas.HerramientasSsh.EscaparTextoServidor(error, secretos) : null;

        // Campos de cada tipo de marca (FiltroMarcasGuardado: una marca con otro número no se toma).
        public static int CamposDe(byte tipo) => tipo switch
        {
            (byte)'A' => 1,
            (byte)'F' => 3,
            (byte)'E' => 4,
            _ => -1
        };

        // Las 5 primeras líneas (como mucho) en texto, de lo que dio ScriptVistaPrevia: cada una cortada a
        // MaxBytesLineaVistaPrevia bytes sin partir un carácter UTF-8 y con ' […]' si seguía; sin secuencias ANSI ni el CR de los
        // CRLF. 'cut' termina siempre la última línea con un salto: si la vista previa es el archivo entero (como mucho 5 líneas)
        // y este no terminaba en salto, se quita. isCortadaAlFinal: el script dijo que la última línea llegó cortada por lo que
        // lee (CodigoVistaPreviaCortada).
        // Con secretos de ssh_input en la sesión (el archivo no pasa por el enmascarado de la salida), cada uno sale como la
        // marca de TapadoSecretos. Se buscan en la línea tal cual, como en la salida de los comandos (BufferSalida): antes se
        // buscaban solo en la línea ya limpia, y una secuencia a medias justo delante de uno ('\e', '\e(' o una CSI cuyo byte
        // final es su primera letra) se comía al limpiar su primer byte, y el resto, ya sin reconocer, salía a la vista. Y, a
        // la vez, en lo que queda al limpiarla, que junta un secreto con una secuencia en medio ('SEC' + '\e[0m' + 'RET'): las
        // dos búsquedas sobre la línea como llegó (TapadoSecretos.TramosConLimpieza), y se tapa la unión; buscar la segunda en
        // la línea ya tapada dejaba el resto de un secreto que llevaba dentro otro (una contraseña y su variante). La
        // limpieza no entra en las marcas (ConversorTexto.SaltarEscape), que no cuentan en el tope de la línea (ocupan lo que su
        // secreto). El corte es el sin trozo (TapadoSecretos.CorteSinTrozo) sobre la línea limpia: cae fuera de las apariciones
        // y no parte ninguna marca. En una línea que cortó el servidor (más de MaxBytesLineaVistaPrevia bytes antes de
        // limpiarla, o la última con isCortadaAlFinal), lo que al final puede ser el principio de un secreto se decide una
        // vez, sobre lo limpio, y sin pasar de donde acaba en la línea limpia lo dudoso de la cruda (buscado en ella y en lo que
        // queda al limpiarla, TapadoSecretos.DudosoConLimpieza): una secuencia a medias
        // delante de ese principio se come al limpiar su primer byte, y el resto ya no sería el principio de nada. Antes se
        // quitaba en crudo y otra vez en lo limpio: a un secreto entero partido por una secuencia le quitaba su última letra
        // y desaparecía sin marca, o lanzaba ArgumentOutOfRangeException con su final en el corte (un comando ya terminado con
        // 0 quedaba en Error). La última línea de un archivo entero que acaba sin salto es el final de la salida (el comando
        // terminó, o 'head -c' lo cortó): lo que al final puede ser el principio de un secreto sale como la marca, como en la
        // salida del comando (BufferSalida.Cerrar y PaginadorSalida); antes salía en claro. La sesión la compone una vez, al
        // leerla (SesionShell), en un búfer fijado que vuelve a cero: no se guarda ninguna copia de lo leído, solo el texto ya
        // tapado.
        public static string ComponerVistaPrevia(ReadOnlySpan<byte> vista, long? lineasArchivo, bool isSinSaltoFinal, bool isCortadaAlFinal, SecretosSesion? secretos)
        {
            SecretosSesion? activos = secretos is { HasRegistrado: true } ? secretos : null;
            bool isArchivoEntero = lineasArchivo is { } total && total <= LineasVistaPrevia;
            StringBuilder texto = new();
            using BufferAlquilado copia = new(Math.Max(1, vista.Length));
            ReadOnlySpan<byte> resto = vista;
            for (int i = 0; i < LineasVistaPrevia && !resto.IsEmpty; i++)
            {
                int salto = resto.IndexOf((byte)'\n');
                bool isUltimaLinea = salto < 0;
                ReadOnlySpan<byte> linea = isUltimaLinea ? resto : resto[..salto];
                resto = isUltimaLinea ? [] : resto[(salto + 1)..];
                bool isCortadaEnElServidor = linea.Length > MaxBytesLineaVistaPrevia || (isCortadaAlFinal && resto.IsEmpty);
                bool isFinalDeLaSalida = isArchivoEntero && isSinSaltoFinal && resto.IsEmpty && !isCortadaEnElServidor;
                Span<byte> cruda = copia.Span[..linea.Length];
                linea.CopyTo(cruda);
                // Con la sesión ya liberada (la lectura terminó tras el cierre) o liberada a mitad, no se puede buscar: tapada entera.
                List<(int Inicio, int Fin)> crudos = [];
                int dudosaCruda = linea.Length;
                if (activos is not null)
                {
                    if (TapadoSecretos.TramosConLimpieza(cruda, activos, out crudos) == EstadoSecretosEnum.Liberados)
                        return TapadoSecretos.Marca;
                    if (isCortadaEnElServidor || isFinalDeLaSalida)
                    {
                        if (TapadoSecretos.DudosoConLimpieza(cruda, activos, out int dudoso) == EstadoSecretosEnum.Liberados)
                            return TapadoSecretos.Marca;
                        dudosaCruda = TapadoSecretos.FueraDeAparicion(crudos, dudoso, isAlFinal: true);
                    }
                }

                using BufferAlquilado conMarcas = new(Math.Max(1, linea.Length + (crudos.Count * TapadoSecretos.MarcaUtf8.Length)));
                Span<byte> limpia = conMarcas.Span[..TapadoSecretos.PonerMarcas(cruda, crudos, conMarcas.Span)];
                // Primero como un terminal (RC3: de una barra de progreso queda lo último que mostró) y después el recorte.
                int longitud = ConversorTexto.LimpiarAnsi(limpia, isComoTerminal: true);
                int tope = MaxBytesLineaVistaPrevia + Crecimiento(cruda, crudos);
                bool isCortada = isCortadaEnElServidor || longitud > tope;
                // En una línea que cortó el servidor, lo dudoso de su final no se enseña aunque el corte del tope caiga antes (una
                // aparición puede cruzar los dos cortes). El carácter UTF-8 que quede partido se quita después (no puede ser el
                // final de una aparición: un secreto es UTF-8 válido).
                int corte = isCortada ? Math.Min(longitud, tope) : longitud;
                List<(int Inicio, int Fin)>? tramos = null;
                if (activos is not null)
                {
                    if (TapadoSecretos.CorteSinTrozo(limpia[..longitud], corte, isCortadaEnElServidor || isFinalDeLaSalida, activos, out corte, out tramos) == EstadoSecretosEnum.Liberados)
                        return TapadoSecretos.Marca;
                    if (dudosaCruda < linea.Length)
                        corte = Math.Min(corte, TapadoSecretos.FueraDeAparicion(tramos, LimpiaHasta(cruda[..dudosaCruda], crudos), isAlFinal: true));
                    // Al final de la salida, lo dudoso no se quita (como en una línea que cortó el servidor): sale como la marca, y
                    // las apariciones que caían en ello van dentro de ella.
                    if (isFinalDeLaSalida && corte < longitud)
                    {
                        while (tramos.Count > 0 && tramos[^1].Inicio >= corte)
                            tramos.RemoveAt(tramos.Count - 1);
                        tramos.Add((corte, longitud));
                        corte = longitud;
                    }
                }

                if (isCortada)
                    corte = TapadoSecretos.CorteFueraDeMarca(limpia, ConversorTexto.AjustarFinUtf8(limpia[..corte]));
                if (tramos is not null)
                {
                    while (tramos.Count > 0 && tramos[^1].Fin > corte)
                        tramos.RemoveAt(tramos.Count - 1);
                    _ = TapadoSecretos.Anadir(texto, limpia[..corte], tramos);
                }
                else
                    _ = texto.Append(ConversorTexto.ATexto(limpia[..corte]));
                if (isCortada)
                    _ = texto.Append(" […]");
                if (salto >= 0 || isCortada)
                    _ = texto.Append('\n');
            }

            if (isArchivoEntero && isSinSaltoFinal && texto.Length > 0 && texto[^1] == '\n')
                texto.Length--;
            return texto.ToString();
        }

        // Lo que crece la línea al poner las marcas: cada una ocupa MarcaUtf8 en lugar de su secreto, que es lo que ocupa su tramo
        // limpio (uno recompuesto lleva en crudo las secuencias de en medio, que la limpieza quita igual: contadas, el tope se
        // quedaba corto y el corte se llevaba la marca).
        private static int Crecimiento(ReadOnlySpan<byte> cruda, List<(int Inicio, int Fin)> tramos)
        {
            int crecimiento = 0;
            foreach ((int inicio, int fin) in tramos)
            {
                using BufferAlquilado limpio = new(fin - inicio);
                cruda[inicio..fin].CopyTo(limpio.Span);
                crecimiento += TapadoSecretos.MarcaUtf8.Length - ConversorTexto.LimpiarAnsi(limpio.Span, isComoTerminal: false);
            }

            return crecimiento;
        }

        // Cuánto ocupa, limpio como la línea (con las marcas de 'crudos' que caen dentro y como un terminal), el principio
        // 'cruda' de una línea: dónde acaba en la línea limpia lo que va delante de lo dudoso.
        private static int LimpiaHasta(ReadOnlySpan<byte> cruda, List<(int Inicio, int Fin)> crudos)
        {
            List<(int Inicio, int Fin)> delante = [];
            foreach ((int inicio, int fin) in crudos)
                if (fin <= cruda.Length)
                    delante.Add((inicio, fin));
            using BufferAlquilado conMarcas = new(Math.Max(1, cruda.Length + (delante.Count * TapadoSecretos.MarcaUtf8.Length)));
            int escritos = TapadoSecretos.PonerMarcas(cruda, delante, conMarcas.Span);
            return ConversorTexto.LimpiarAnsi(conMarcas.Span[..escritos], isComoTerminal: true);
        }

        private static string DescribirError(string codigo, string ruta, string n, string t) => codigo switch
        {
            "usuario" => $"{NoEjecutado} no se puede usar el nombre de la cuenta en la ruta del archivo: 'id -un' falló, dio un nombre con caracteres que native_ssh no admite ahí (solo letras de la a a la z, mayúsculas o minúsculas, números, '.', '_', '@' y '-') o ya no da el de cuando se abrió el shell{(ruta.Length > 0 ? $" (ha dado '{ruta}')" : string.Empty)}. Lanza el comando sin guardarSalida o redirige tú su salida a un archivo.",
            "tmp" => $"{NoEjecutado} '{ruta}' no tiene el bit sticky (modo 1777) ni es del usuario de la sesión: cualquier usuario del servidor podría sustituir el directorio de native_ssh entre la comprobación y la escritura. No se ha escrito nada. Lanza el comando sin guardarSalida.",
            "base" => $"{NoEjecutado} '{ruta}' ya existe y no es un directorio propio con permisos 700 (es un enlace, es de otro usuario o tiene otros permisos o una ACL): otro usuario del servidor pudo crearlo para leer o redirigir las salidas. No se ha escrito nada. Compruébalo con ssh_stat: si no es tuyo, no lo uses y avisa al administrador; si es tuyo, déjalo con 'chmod 700' (sin ACL) o bórralo, y vuelve a lanzar el comando.",
            "basenuevo" => $"{NoEjecutado} native_ssh acaba de crear '{ruta}', pero no quedó como un directorio propio con permisos exactos 700: lo habitual es una ACL por defecto en el directorio que lo contiene ('ls -ld' lo marca con '+'), que daría acceso a otros usuarios del servidor. {(n == "1" ? "Se ha vuelto a borrar" : "No se pudo volver a borrar (está vacío: bórralo con 'rmdir')")} y no se ha escrito nada. Lanza el comando sin guardarSalida, o pide al administrador que quite la ACL por defecto de ese directorio ('setfacl -k').",
            "shells" => $"{NoEjecutado} esta sesión ya tiene {n} shells anteriores con salidas guardadas sin borrar (shells que se cerraron tras un plazo agotado, una cancelación o una caída, o cuyo directorio no se pudo borrar con ssh_reset_shell), que es el límite. Lee lo que necesites de esos archivos y usa ssh_reset_shell o ssh_disconnect, que los borran; si un borrado falla (p. ej. un directorio sin permiso de escritura), su respuesta o la del ssh_reset_shell siguiente lo dice: arréglalo ('chmod u+w' sobre ese directorio) y vuelve a usarlos. Después vuelve a lanzar el comando.",
            "sesion" => $"{NoEjecutado} el directorio de este shell, '{ruta}', no es un directorio propio con permisos 700 (se cambió o se sustituyó). No se ha escrito nada. Usa ssh_reset_shell (el shell nuevo usa otro directorio) y vuelve a lanzar el comando.",
            "archivos" or "bytes" => $"{NoEjecutado} este shell ya tiene {n} archivo(s) de salida guardados ({t} bytes) en '{ruta}' y el límite es de {MaxArchivosPorShell} archivos y {MaxBytesPorShell / (1024 * 1024)} MiB por shell. Borra los que ya no necesites (ssh_exec con 'rm -- <ruta>') o usa ssh_reset_shell (borra todos y abre un shell nuevo), y vuelve a lanzarlo.",
            "archivo" => $"{NoEjecutado} no se pudo crear el archivo '{ruta}' con permisos 600 (sin espacio o sin permiso en /tmp, o ya existía: nunca se pisa uno existente).",
            _ => $"{NoEjecutado} no se pudo preparar el archivo de salida ({codigo})."
        };

        private static string Literal(string valor) => "'" + valor.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

        private static string Padre(string prefijo)
        {
            int barra = prefijo.TrimEnd('/').LastIndexOf('/');
            return barra <= 0 ? "/" : prefijo[..barra];
        }

        // Sin ninguna marca (ni A, ni E, ni F): lo habitual es que la preparación no llegara a correr o muriera antes de dar la
        // suya (un env o un bash medidos al abrir que ya no están o no se pueden ejecutar, 126 o 127, o una señal), y entonces
        // el comando no se ejecutó ('(( $? != CodigoPreparada ))' lo corta); pero si lo que se perdió fue la marca A (o no se
        // pudo leer), sí pudo ejecutarse, así que la respuesta no afirma que no. Nada del shell las intercepta: la preparación y
        // el resumen son procesos limpios. El archivo, si se creó, está en el directorio de este shell, que ssh_reset_shell
        // borra; el usuario del servidor no se conoce aquí.
        public static string DescribirSinMarcas(string prefijo, Guid idShell, string idPeticion) =>
            $"No se pudo confirmar si el comando se ejecutó: con guardarSalida=true su salida va a un archivo del servidor, y no llegó ninguna de las marcas con que el envoltorio dice la ruta del archivo, el recuento o por qué no lo ejecutó. Lo habitual es que el proceso que prepara el archivo no llegara a correr o terminara antes de dar su marca (p. ej. el env o el bash que se midieron al abrir el shell ya no están o no se pueden ejecutar, o lo terminó una señal), y entonces el comando no se ejecutó; si lo que se perdió fue la marca, sí pudo ejecutarse. Si se ejecutó, su salida puede estar en '{prefijo}-<usuario>/{idShell:N}/{idPeticion}.out' (<usuario>: el que da 'id -un' en el servidor); compruébalo y léela antes de usar ssh_reset_shell, que la borra. Después usa ssh_reset_shell (abre un shell limpio) y, si no se ejecutó, vuelve a lanzarlo.";

        private const string NoEjecutado = "El comando NO se ejecutó: con guardarSalida=true su salida va a un archivo del servidor y no se pudo preparar:";

        private static string? Decodificar(string base64)
        {
            if (base64.Length == 0)
                return string.Empty;

            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            }
            catch (FormatException ex)
            {
                // Lo escribe un script propio (base64 de la ruta): quien llama se queda con lo que tenía.
                DepuracionInterna.Escribir($"ruta de una marca que no es base64 ('{base64}'): {ex.Message}");
                return null;
            }
        }
    }
}
