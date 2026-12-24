using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace NativeSsh.Protocolo.Comando
{
    // Las líneas que ejecuta el shell de la sesión tras abrirse: el envío de cada comando, su cola, la recuperación tras Ctrl+C
    // y la red del prompt. Reglas de todas (medidas con una matriz de estados del shell):
    // - El shell del usuario solo ejecuta órdenes entre comillas ("eval", "command"/"builtin" "cd", "trap", "readonly", "kill", "exit") y rutas
    //   absolutas medidas al abrir (RutasShell), con una grafía aleatoria nueva en cada aparición ('/./' y '//' entre los
    //   componentes): una función con el nombre exacto de la ruta ('function /usr/bin/env {…}', que bash admite y que sustituye a
    //   la ruta entre comillas) no coincide con ella. Las expansiones que usa son "$?", "$$", "$PPID", "${__NS_TESTIGO-}" y "${BASHPID-}"; ni
    //   variables del protocolo ni palabras reservadas que un alias pueda romper. Lo único que hace además, en la red, es vaciar PS1
    //   y PS0 (VaciarPrompt). Lo demás lo hacen procesos limpios ('env -i bash --norc --noprofile -c'), que no heredan funciones,
    //   alias, trampas, opciones, atributos ni builtins desactivados.
    // - E lee la carga del envío del terminal (no de sus argumentos: nada del comando en argv ni en el entorno de ningún
    //   proceso), comprueba que es la enviada y que la ejecuta el shell de la sesión, e imprime lo que el padre evalúa: el
    //   'cd' al directorio esperado (si el shell no está ya en él), V y el comando.
    // - V, hijo directo del shell, comprueba que su padre es el shell de la sesión y su directorio (el suyo, que hereda del
    //   shell al arrancar: no necesita /proc, que en un chroot o un contenedor mínimo puede no estar montado) el
    //   esperado, e imprime la marca de inicio __NSS_<id>__ (la puerta de ssh_input: C# solo deja teclear tras ella) o
    //   __NSS_<id>_<código>__ con la causa por la que no se ejecutó.
    // - T restaura el terminal (stty -g de la apertura), comprueba la identidad, imprime el marcador __NSX_<id>_<código>__,
    //   descarta lo tecleado hasta el centinela y lo cuenta en __NSN_<id>_<n>__, y sale con 97. Si no puede imprimir el
    //   marcador o leer el terminal, mata él mismo al shell ('kill -s KILL', builtin de su bash limpio); cualquier otro
    //   estado (T no arrancó, o el cargador salió con 0 sin ejecutarlo) cierra el shell con 'kill' y 'exit' del propio shell.
    //   (Antes lo hacía K, otro bash limpio: con la ruta de bash y la de env cuatro veces en la línea principal, un bash en
    //   una ruta larga la hacía pasar de los 4095 bytes de una línea del terminal; K solo servía cuando T arrancaba y fallaba,
    //   que ahora cubre T, y si T no arranca tampoco arranca K, que es el mismo programa.)
    // - Las líneas que el shell lee enteras llevan cada ruta (bash y env) las veces justas: la principal, dos (E y T); la
    //   recuperación, dos (T); la red, la suya. El 'cd' al directorio de trabajo, con su comprobación, va en la carga de E (no
    //   en la línea). Al abrir, LineaMasLarga calcula con las rutas medidas y todas las grafías en su máximo la más larga, y
    //   si pasa de MaxBytesLineaTerminal el shell no abre (SesionShell.CapturarRutasAsync).
    // - G, la red del prompt: 'readonly PROMPT_COMMAND' (EscribirRed) con un proceso limpio que descarta lo tecleado hasta el
    //   segundo centinela. Si bash abandona la línea de un comando (un error aritmético al asignar a una variable entera, sin
    //   procesos), vuelve al prompt y G se come lo tecleado en vez de ejecutarlo; su marca __NSR_<idred>__ tras la de inicio
    //   dice a C# que la línea se abandonó. Delante de G, la red vacía el prompt que haya dejado un comando (VaciarPrompt).
    // - Cada línea empieza quitando la trampa DEBUG ("trap" - DEBUG): una que deje un comando no pasa al siguiente. Una trampa
    //   DEBUG que se salte órdenes dentro de la misma línea sigue pudiendo saltarse las del protocolo.
    // - Ningún 'read' de T ni de G lleva -n, -d, -s ni -t: no cambian el modo del terminal ni cortan una línea.
    public static partial class ConstructorComando
    {
        // Elementos aleatorios ('./' o '/') tras cada '/' de una ruta: 2^22 grafías por componente.
        private const int BitsGrafia = 22;

        // Los caracteres de base64 por línea de la carga de E y de los datos de una escritura: una línea del terminal en modo
        // canónico no pasa de 4095 bytes.
        public const int Base64PorLineaCarga = 3000;

        // Id de las marcas de recuento que imprime G (la red): no son de ningún envío.
        public const string IdRecuentoRed = "00000000000000000000000000000000";

        // Código con que sale T cuando todo fue bien: cualquier otro cierra el shell.
        public const int CodigoColaCorrecta = 97;

        // Lo más que puede medir una línea del terminal en modo canónico sin el salto (N_TTY_BUF_SIZE, 4096 con él): lo que
        // pasa de ahí se pierde y bash se queda esperando el resto de una línea cortada.
        public const int MaxBytesLineaTerminal = 4095;

        // Solo mientras LineaMasLarga compone: todas las grafías con su máximo ('./' en cada elemento) y el espacio de más de EscribirLineaDelShell.
        [ThreadStatic]
        private static bool t_isGrafiaMaxima;

        // La ruta con otra grafía: tras cada '/', BitsGrafia elementos aleatorios './' o '/'.
        internal static string Grafia(string ruta)
        {
            StringBuilder texto = new(ruta.Length * 8);
            Span<byte> azar = stackalloc byte[(BitsGrafia + 7) / 8];
            bool isMaxima = t_isGrafiaMaxima;
            foreach (string componente in ruta.Split('/')[1..])
            {
                RandomNumberGenerator.Fill(azar);
                _ = texto.Append('/');
                for (int i = 0; i < BitsGrafia; i++)
                    _ = texto.Append(isMaxima || ((azar[i / 8] >> (i % 8)) & 1) == 0 ? "./" : "/");
                _ = texto.Append(componente);
            }

            return texto.ToString();
        }

        // La línea más larga, en bytes, de las que el shell lee enteras y que crecen con las rutas medidas (la principal de un
        // comando y la de una herramienta, la recuperación y la red), con estas rutas y esta identidad y todas las grafías en
        // su máximo, más MargenNumerosCarga: ninguna línea que se componga después con ellas pasa de esto. Las demás
        // (centinelas, carga y datos en trozos de Base64PorLineaCarga, la del directorio de V) no dependen de las rutas y
        // caben siempre.
        public static int LineaMasLarga(RutasShell rutas, IdentidadShell identidad)
        {
            ArrayBufferWriter<byte> escritor = new(32 * 1024);
            Guid centinela = IdentidadShell.NuevoTestigo();
            t_isGrafiaMaxima = true;
            try
            {
                EscribirComando(":", Guid.NewGuid(), centinela, escritor, identidad, rutas, "/");
                EscribirComando(":", Guid.NewGuid(), centinela, escritor, identidad, rutas, "/", new ScriptHerramienta(":", [], [], rutas.Sudo.Length > 0), new EntornoHerramienta(EntornoHerramienta.PathPorDefecto, "/"), isHerramienta: true);
                EscribirRecuperacion(Guid.NewGuid(), centinela, escritor, identidad, rutas);
                EscribirRed(Guid.NewGuid(), centinela, escritor, identidad, rutas, TextoRed(centinela, Guid.NewGuid(), identidad, rutas));
            }
            finally
            {
                t_isGrafiaMaxima = false;
            }

            int maxima = 0;
            foreach (Range linea in escritor.WrittenSpan.Split((byte)'\n'))
                maxima = Math.Max(maxima, linea.End.GetOffset(escritor.WrittenCount) - linea.Start.GetOffset(escritor.WrittenCount));
            return maxima + MargenNumerosCarga;
        }

        // La línea principal lleva la longitud de la carga de E y su número de líneas (ScriptCarga), que con ':' tienen una o
        // dos cifras y con un comando grande hasta las de un int: lo que pueden crecer las dos.
        private const int MargenNumerosCarga = 2 * 9;

        // Entre comillas simples para bash.
        internal static string Q(string texto) => $"'{texto.Replace("'", "'\\''", StringComparison.Ordinal)}'";

        // Un proceso limpio: 'env -i' (sin el entorno del shell) y bash sin perfil, con el script como argumento ($0 = x). Sin
        // su stderr, que iría a la salida del comando: bash avisa al arrancar si el directorio del shell ya no existe
        // ('shell-init: error retrieving current directory') y de un byte nulo en lo que decodifica E (medido); lo que
        // tienen que decir lo dicen por sus marcas.
        private static string Limpio(RutasShell rutas, string script) => $"\"{Grafia(rutas.Env)}\" -i \"{Grafia(rutas.Bash)}\" --norc --noprofile -c {Q(script)} x 2>/dev/null";

        // Restaura el terminal al estado de la apertura antes de leer.
        private static string Terminal(RutasShell rutas) => $"{Q(rutas.Stty)} {Q(rutas.SttyG)} 2>/dev/null; ";

        private static string Identidad(IdentidadShell identidad) => string.Create(CultureInfo.InvariantCulture, $"{identidad.Pid} {identidad.PidPadre} {identidad.Testigo:N}");

        // T. $1: el código del comando; $2-$4: "$$", "$PPID" y el testigo del shell que ejecuta la línea; $5: el "$BASHPID" del subshell que la
        // lanza. Con otra identidad la lanzó otro shell: MarcadorFin.CodigoShellAnidado. Con la del shell de la sesión, pero con otro padre
        // que ese subshell, o con él ya muerto, es huérfana (un Ctrl+C justo al lanzarla mata al subshell, y ella sigue): sale sin tocar el
        // terminal (leía de él junto a quien esperara, y se comía parte de la orden siguiente). De quién cuelga no se mira en /proc, que
        // puede no dejarlo ver (hidepid con un bash que el usuario no puede leer, el de otro espacio de pid, ningún descriptor libre): se
        // creía huérfana sin serlo, y una orden ya hecha se daba por no ejecutada. Sin $5 ('unset BASHPID' en el perfil), solo cuenta que su
        // padre viva. Las líneas que empiezan por '#<nonce>' (la carga y los datos de este envío, si E no los leyó) no se cuentan. Si no puede
        // imprimir el marcador (96) o lee 1000 veces seguidas sin éxito (98: un terminal que ya no existe), mata al shell ("$2", 'kill' de su
        // propio bash limpio, que nada redefine) antes de salir.
        private static string ScriptCola(Guid id, Guid centinela, IdentidadShell identidad, RutasShell rutas, Guid? nonce)
        {
            string sinContar = nonce is { } n ? $"[[ $d == {Q($"#{n:N}")}* ]] && continue; " : string.Empty;
            return "LC_ALL=C; IFS=; TMOUT=; r=$1; "
                + $"if [[ \"$2 $3 $4\" == {Q(Identidad(identidad))} ]]; then {{ [[ -z $5 || $PPID == \"$5\" ]] && kill -0 $PPID; }} || exit {CodigoColaCorrecta}; else r={MarcadorFin.CodigoShellAnidado}; fi; {Terminal(rutas)}"
                + $"printf '%s_%s_%d__\\n' __NSX {Q(id.ToString("N"))} \"$r\" || {{ kill -s KILL \"$2\"; exit 96; }}; c=0; v=0; e=0; "
                + $"while :; do d=; read -r d; s=$?; [[ $d == *{Q($"#{centinela:N}")} ]] && break; {sinContar}"
                + "if (( s )); then (( ++e < 1000 )) || { kill -s KILL \"$2\"; exit 98; }; else e=0; fi; "
                + $"(( c += v + (${{#d}} > 0), v = ${{#d}} == 0, c > {MarcadorFin.MaxLineasDescartadas} )) && c={MarcadorFin.MaxLineasDescartadas}; done; "
                + $"printf '%s_%s_%d__\\n' __NSN {Q(id.ToString("N"))} \"$c\"; exit {CodigoColaCorrecta}";
        }

        // La cola de una línea: T en un subshell; dentro, solo su 97 es éxito (un 0 no prueba que T corrió: con LD_DEBUG=help
        // el cargador sale con 0 sin ejecutar nada). Si no, 'kill' y 'exit' del propio shell (si T arrancó y falló, ya lo mató
        // él). Todo en una sola lista && / ||: con 'set -e' un estado distinto de 0 fuera de una lista cerraba el shell.
        private static string Cola(Guid id, Guid centinela, IdentidadShell identidad, RutasShell rutas, string codigo, Guid? nonce) =>
            $"( {Limpio(rutas, ScriptCola(id, centinela, identidad, rutas, nonce))} {codigo} \"$$\" \"$PPID\" \"${{__NS_TESTIGO-}}\" \"${{BASHPID-}}\" && (( 0 )) || (( $? == {CodigoColaCorrecta} )) ) || "
            + "( \"kill\" -s KILL \"$$\"; (( 0 )) ) || \"exit\" 1 || \"kill\" -s KILL \"$$\"";

        // '\n#c\n' termina la espera de T (el salto, una línea a medias tecleada con enter=false); '##c\n', la de G.
        private static void EscribirPrefijo(Guid centinela, IBufferWriter<byte> escritor)
        {
            escritor.Write("\n"u8);
            EscribirCentinelas(centinela, escritor);
        }

        private static void EscribirCentinelas(Guid centinela, IBufferWriter<byte> escritor)
        {
            EscribirLineaCentinela(centinela, escritor);
            escritor.Write("##"u8);
            EscribirTestigo(centinela, escritor);
            escritor.Write("\n"u8);
        }

        // Ninguna línea del shell mide un múltiplo de esto (EscribirLineaDelShell).
        private const int MultiploProhibido = 64;

        // La línea que ejecuta el shell de la sesión, detrás de los centinelas: la trampa DEBUG fuera, la orden y, en la recuperación, su comentario.
        // Si mide un múltiplo de 64, lleva un espacio más al acabar la orden, porque detrás puede haber ya otra línea que es de otro proceso: la carga,
        // que lee E, o el reenvío de la recuperación. Linux, hasta su commit 3593030761630e (en 5.17 y en las estables 5.10 y 5.15; no en 4.14, 4.19 ni
        // 5.4), si una lectura del terminal corta justo antes del salto de una línea, da en la siguiente ese salto y también la línea de detrás. Hasta
        // 5.11 corta en lo que pide cada read, que en bash son 128 bytes (de 4.2 a 5.0) o 1024 (desde 5.1); de 5.12 a 5.16, cada 64 bytes, pida lo que
        // pida. Lo de bash está medido. Lo del núcleo, leído en su código, y medido solo en el 4.18.0-553.187.1 de AlmaLinux 8.10: bash se llevaba el
        // principio de la carga, la orden no se ejecutaba y la siguiente se quedaba sin empezar. La longitud cambia con la grafía de las rutas y con el
        // pid: según el texto del protocolo, no pasaba nunca o hasta en casi 5 de cada 100 órdenes (calculado). Las demás líneas que pueden llevar otra
        // detrás no miden un múltiplo de 64: las de base64, 34 más un múltiplo de 4, y las otras tienen longitud fija.
        private static void EscribirLineaDelShell(string orden, string comentario, IBufferWriter<byte> escritor)
        {
            string linea = $"\"trap\" - DEBUG; {orden}";
            bool isMultiplo = Encoding.UTF8.GetByteCount(linea + comentario) % MultiploProhibido == 0;
            EscribirUtf8($"{linea}{(isMultiplo || t_isGrafiaMaxima ? " " : string.Empty)}{comentario}\n", escritor);
        }

        // V. El directorio esperado lo lee del terminal, la línea
        // '#<nonce>/<base64>' que va detrás de la carga de E: ni en sus argumentos ni por un here-string (que en bash < 5.1, y
        // en todos por encima de unos 8 KiB, es un temporal de $TMPDIR: con /tmp lleno o de solo lectura no correría ningún
        // comando). Sin esa línea, MarcadorFin.CodigoEnvioIncompleto. libre: sin directorio que comprobar.
        private static string ScriptInicio(Guid id, IdentidadShell identidad, RutasShell rutas, bool isLibre, Guid nonce)
        {
            string marca = Q(id.ToString("N"));
            string pid = identidad.Pid.ToString(CultureInfo.InvariantCulture);
            return isLibre
                ? $"LC_ALL=C; if [[ $PPID == {pid} ]]; then printf '%s_%s__\\n' __NSS {marca}; else printf '%s_%s_%d__\\n' __NSS {marca} {MarcadorFin.CodigoEvalNoFiable}; exit 1; fi"
                : $"LC_ALL=C; IFS=; x=; read -r x; d=; [[ $x == {Q($"#{nonce:N}/")}* ]] && d=$(printf %s \"${{x:{MarcadorFin.LongitudId + 2}}}\" | {Q(rutas.Base64)} -d 2>/dev/null; printf x); d=${{d%x}}; "
                    + $"if [[ -n $d && $PPID == {pid} && -d $d && -x $d && . -ef $d ]]; then printf '%s_%s__\\n' __NSS {marca}; "
                    + $"else c={MarcadorFin.CodigoFueraDelDirectorio}; [[ -d $d && -x $d ]] || c={MarcadorFin.CodigoDirectorioSinPaso}; [[ -e $d ]] || c={MarcadorFin.CodigoDirectorioInexistente}; [[ -n $d ]] || c={MarcadorFin.CodigoEnvioIncompleto}; [[ $PPID == {pid} ]] || c={MarcadorFin.CodigoEvalNoFiable}; "
                    + $"printf '%s_%s_%d__\\n' __NSS {marca} $c; exit 1; fi";
        }

        // El 'cd' que imprime E (va en su carga, con el directorio entre comillas simples): "builtin" "cd" y, si falla o si el
        // shell no quedó en el directorio, "command" "cd". Lo segundo lo comprueba un proceso limpio, hijo del shell, que hereda
        // su directorio: con 'enable -n builtin' y un 'builtin' externo (el /usr/bin/builtin de la familia Red Hat, que hace el
        // 'cd' en otro proceso y sale con 0) el shell no se movía y "command" "cd" no llegaba a probarse (medido en los seis
        // entornos de la matriz). Todo en una lista que acaba en '(( 1 ))': con 'set -e' de un comando anterior, que falle
        // ninguna parte no cierra el shell. En la carga y no en el script de E (que va en la línea principal): así su proceso
        // limpio no suma otra vez las rutas de bash y env a esa línea.
        private static string CambioDirectorio(RutasShell rutas, string directorio)
        {
            string d = Q(directorio);
            return $"\"builtin\" \"cd\" -P -- {d} 2>/dev/null && {Limpio(rutas, "[[ . -ef $1 ]]")} {d} || \"command\" \"cd\" -P -- {d} 2>/dev/null || (( 1 )); ";
        }

        // E. Lee las líneas '#<nonce>:<base64>' hasta '#<nonce>.'; una que acaba en el centinela es del envío siguiente (este
        // se cortó): sale sin imprimir nada, como si falta o sobra algo. La carga es
        // '<directorio>\n<nonce>\n<cd>\n<nonce>\n<texto>\n<nonce>' (directorio y cd vacíos: sin directorio). Imprime el 'cd'
        // (CambioDirectorio: con "builtin" y, si falla o el shell no quedó en el directorio, con "command": una función 'cd' del
        // usuario, como la de rvm o nvm, no lo sustituye; una función 'command' que sale con 0 sin hacer nada, como una que solo
        // escribe sus argumentos, tampoco, porque no se llega a ella (antes iba primero y el comando no corría: 993); una función
        // 'builtin' así sí lo impide, y V lo dice) solo si el shell no está ya en el directorio (así no toca
        // OLDPWD) y después el texto. El directorio del 'cd', citado por C# (antes, 'printf %q' en E: va en la carga para no
        // alargar la línea principal). Sin -n/-d/-s/-t en read. E corre en '( E >&3 )' dentro de "$( )" y no comprueba su
        // ascendencia (leer /proc/<pid>/stat tras leer del terminal devolvía, con readline activo, la línea siguiente del
        // terminal: medido); quien comprueba que lo ejecuta el shell de la sesión es V, hijo directo, antes del comando.
        private static string ScriptCarga(Guid nonce, Guid centinela, IdentidadShell identidad, RutasShell rutas, int longitud, int maxLineas)
        {
            string n = nonce.ToString("N");
            return $"LC_ALL=C; IFS=; p=; k=0; while :; do d=; read -r d || exit 0; [[ $d == {Q($"#{n}.")} ]] && break; "
                + $"[[ $d == *{Q($"#{centinela:N}")} ]] && exit 0; (( ++k > {maxLineas} )) && exit 0; "
                + $"[[ $d == {Q($"#{n}:")}* ]] || exit 0; p+=${{d:{n.Length + 2}}}; done; "
                + $"[[ \"$1 $2 $3\" == {Q(Identidad(identidad))} ]] && (( ${{#p}} == {longitud} )) || exit 0; "
                + $"t=$(printf %s \"$p\" | {Q(rutas.Base64)} -d 2>/dev/null; printf x); t=${{t%x}}; n=$'\\n'{n}; "
                + "[[ $t == *\"$n\" ]] || exit 0; t=${t%\"$n\"}; w=${t%%\"$n\"*}; [[ $w != \"$t\" ]] || exit 0; t=${t#*\"$n\"}; "
                + "c=${t%%\"$n\"*}; [[ $c != \"$t\" ]] || exit 0; t=${t#*\"$n\"}; [[ -z $w || . -ef $w ]] || printf '%s\\n' \"$c\"; printf '%s\\n' \"$t\"";
        }

        // Lo que evalúa el padre tras E: V y, si V dio la marca de inicio, el comando. El eval del comando va al final de la
        // lista: con 'set -e' de un comando anterior, un comando que falla cierra el shell, como siempre (en las herramientas,
        // el '&& (( 1 ))' de la línea principal lo evita: EscribirComando).
        private static string TextoEvaluado(Guid id, IdentidadShell identidad, RutasShell rutas, string comando, string? esperado, Guid nonce) =>
            $"{Limpio(rutas, ScriptInicio(id, identidad, rutas, esperado is null, nonce))} && \"eval\" {Q(comando)}";

        // El envío de un comando (SesionShell). esperado: el directorio en que tiene que correr (el fijado con ssh_set_cwd o el
        // de partida de la conexión); null, para las órdenes que no dependen de él (Peticion.IsDirectorioLibre): V no lo
        // comprueba. herramienta: el script de
        // una herramienta (Peticion.ScriptHerramienta): lo evaluado es entonces el lanzador (InvocacionLanzador, con el entorno
        // de 'entorno') y sus líneas van detrás de las de E y V (EscribirLineasHerramienta).
        // isHerramienta: la petición es de una herramienta (no el texto de ssh_exec). Su línea lleva '&& (( 1 ))' tras el
        // "eval" exterior: con 'set -e' de un comando anterior, un fallo de la herramienta (un rechazo limpio, como un archivo
        // que no existe) cerraba el shell, que native_ssh daba por perdido con un diagnóstico falso; con él, errexit
        // no se aplica a esa lista y "$?" sigue siendo el código de la herramienta (medido en bash 5.3.20 y 4.2.46). En
        // ssh_exec no: un 'set -e' propio sigue cerrando el shell cuando el comando falla, como siempre.
        public static void EscribirComando(string comando, Guid id, Guid centinela, IBufferWriter<byte> escritor, IdentidadShell identidad, RutasShell rutas, string? esperado, ScriptHerramienta? herramienta = null, EntornoHerramienta? entorno = null, bool isHerramienta = false)
        {
            Guid nonce = IdentidadShell.NuevoTestigo();
            string n = nonce.ToString("N");
            string evaluado = herramienta is null ? comando : InvocacionLanzador(rutas, n, herramienta, entorno ?? new EntornoHerramienta(EntornoHerramienta.PathPorDefecto, "/"));
            string cambio = esperado is null ? string.Empty : CambioDirectorio(rutas, esperado);
            string carga = $"{esperado ?? string.Empty}\n{n}\n{cambio}\n{n}\n{TextoEvaluado(id, identidad, rutas, evaluado, esperado, nonce)}\n{n}";
            string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(carga));
            int lineas = Math.Max(1, (base64.Length + Base64PorLineaCarga - 1) / Base64PorLineaCarga);
            EscribirPrefijo(centinela, escritor);
            // '( E >&3 ) 3>&1 >/dev/null': con 'set -x' y BASH_XTRACEFD=1 la traza de la invocación de E iría a la salida que
            // captura "$( )" y el padre la evaluaría (lanzaba E otra vez); así va a /dev/null y a "$( )" solo llega lo que
            // imprime E.
            EscribirLineaDelShell($"\"eval\" \"$( ( {Limpio(rutas, ScriptCarga(nonce, centinela, identidad, rutas, base64.Length, lineas + 1))} \"$$\" \"$PPID\" \"${{__NS_TESTIGO-}}\" >&3 ) 3>&1 >/dev/null )\"{(isHerramienta || herramienta is not null ? " && (( 1 ))" : string.Empty)}; {Cola(id, centinela, identidad, rutas, "\"$?\"", nonce)}", string.Empty, escritor);
            for (int i = 0; i < lineas; i++)
            {
                EscribirUtf8($"#{n}:", escritor);
                EscribirUtf8(base64.Substring(i * Base64PorLineaCarga, Math.Min(Base64PorLineaCarga, base64.Length - (i * Base64PorLineaCarga))), escritor);
                escritor.Write("\n"u8);
            }

            EscribirUtf8($"#{n}.\n", escritor);
            if (esperado is not null)
                EscribirUtf8($"#{n}/{Convert.ToBase64String(Encoding.UTF8.GetBytes(esperado))}\n", escritor);
            if (herramienta is not null)
                EscribirLineasHerramienta(n, herramienta, herramienta.IsSudo && rutas.Sudo.Length == 0, escritor);
        }

        // Tras Ctrl+C: el prefijo (termina la espera de una cola o de la red que siguiera viva), con otra línea '#c' en lugar del salto, y una
        // cola con 130. Un programa de la orden que siga vivo y lea del terminal recibe esa primera línea: un salto era el «sí» de un
        // '[S/n]'. Detrás de una línea a medias (enter=false) vale igual: la cola termina con lo que acabe en '#c', y la red lo salta. La
        // cola con 130 va terminada en el centinela como comentario: si un programa se come las dos primeras líneas, la cola del comando
        // interrumpido lee esta, la reconoce por el final y termina sin contarla. Si la ejecuta otro shell que el Ctrl+C no terminó (uno
        // interactivo anidado o uno que sustituyó al de la sesión con exec), su marcador lleva MarcadorFin.CodigoShellAnidado.
        public static void EscribirRecuperacion(Guid id, Guid centinela, IBufferWriter<byte> escritor, IdentidadShell identidad, RutasShell rutas)
        {
            EscribirLineaCentinela(centinela, escritor);
            EscribirCentinelas(centinela, escritor);
            EscribirLineaDelShell(Cola(id, centinela, identidad, rutas, "130", null), $" #{centinela:N}", escritor);
        }

        // Con que sale el guion de ScriptColgar si el bash de la sesión ha muerto, pero al cerrarse el canal puede seguir con lo que haya detrás
        // de su 'read' un descendiente suyo: ignora o atrapa SIGHUP y tiene el terminal en la entrada, o es de otro usuario (con sudo delante) y
        // no se le puede mandar. A ese le llega la del núcleo, a veces cuando su 'read' ya ha acabado (medido con carga: 126 de 619 siguieron).
        public const int CodigoPuedeSeguirAlguien = 3;

        // Para un canal exec, antes de cerrar el del shell (SesionShell.TryColgarAsync): SIGHUP al bash de la sesión, si su padre es el suyo, y al
        // grupo en primer plano de su terminal. Al grupo, porque con una trampa HUP en la sesión bash no se la pasa al programa de delante, y
        // espera a que acabe para hacerla correr (sin trampa se la pasa él al morir). Si es el mismo grupo, una sola señal: con dos, la segunda
        // mataba al programa que acababa de lanzar la limpieza de la sesión (hasta bash 5.1, SIGHUP hace correr la trampa EXIT). Con 'set -m'
        // es otro, y primero va bash: si muriera antes lo que espera delante, seguiría con la lista.
        // SIGKILL, solo a ese bash y solo si no puede atender otra señal: ignora SIGHUP ("trap '' HUP"; SigIgn impar), y entonces en el acto, o
        // gira sin fin por un fallo de bash de 4.4 a 5.2 (un Ctrl+C entre que wait_for instala su manejador de SIGINT y guarda el anterior; en
        // 5.3 no pasa), que se ve por su SIGINT pendiente en alguna de las diez vueltas. A otro que siga vivo a los 0,5 s, no: está con una
        // limpieza, y al cerrarse el terminal la acaba. Tampoco a un programa del usuario que ocupe su pid ('exec nohup …'): el bash de
        // native_ssh se reconoce por cómo lo lanza (EscribirInicializacion, SesionShell.ComandoSinPerfil).
        // Si 'sleep' no admite fracciones, espera 1 s. Sale con 0 si ese proceso ya no está (o es un zombi), con CodigoPuedeSeguirAlguien
        // y, si sigue vivo o no se le pudo mandar, con 1. Que es él se comprueba por su padre la primera vez y después por el instante en que
        // arrancó: el padre puede estar en su mismo grupo y morir con la señal. A quien puede seguir se le busca antes de mandarla: muerto
        // bash, sshd cierra el terminal al momento y un guion corto ya ha acabado. Solo entre los descendientes de ese bash, por los hijos que
        // da /proc (recorrerlo entero retrasaba la señal), y él mismo si es ya un programa del usuario (sin $n). Uno que acaba mientras se mira no
        // cuenta: lo dice el error de 'kill', y no /proc, que con hidepid no enseña los de otro usuario. De /proc/<pid>/stat, detrás del nombre
        // entre paréntesis: $1 es el estado, $2 el padre, $3 su grupo, $6 el de primer plano y $20 el instante. /proc/<pid>/status se lee de una
        // vez: línea a línea, bash vuelve atrás tras cada una y el núcleo lo genera otra vez, y si el proceso pasa entretanto de dormir a
        // correr, la que se busca sale corrida (medido: 2 de cada 100). También cuenta quien atrapa la señal, que puede seguir después de atenderla;
        // no la copia de ese bash (con $n) que es el subshell de un '$( )', con su misma línea de órdenes: en bash 4.4 hereda su manejador, y con
        // la señal muere.
        public static string ScriptColgar(IdentidadShell identidad)
        {
            string pid = identidad.Pid.ToString(CultureInfo.InvariantCulture);
            string padre = identidad.PidPadre.ToString(CultureInfo.InvariantCulture);
            return $$"""
                m= n= q= x= y=
                v() { read -r s < /proc/{{pid}}/stat && set -- ${s##*) } && [[ $1 != Z && ( -z $m || ${20} == "$m" ) ]] && e=$2 h=$3 t=$6 i=${20}; } 2>/dev/null
                c() { b=; IFS= read -r -d '' b < "/proc/$1/status"; b=${b#*$'\n'$2:}; [[ ${b%%$'\n'*} == *[$3] ]]; } 2>/dev/null
                v && [[ $e == {{padre}} ]] && (( t > 1 )) || exit 1
                m=$i g=$t
                while IFS= read -r -d '' a; do x+=" $a"; done 2>/dev/null < /proc/{{pid}}/cmdline
                [[ $x == *' --noediting --norc --noprofile' ]] && n=1
                l=({{pid}})
                for (( j = 0; j < ${#l[@]}; j++ )); do k=(); read -r -a k < "/proc/${l[j]}/task/${l[j]}/children"; l+=("${k[@]}"); done 2>/dev/null
                copia() { local a w=; while IFS= read -r -d '' a; do w+=" $a"; done < "/proc/$1/cmdline"; [[ $n && $w == "$x" ]]; }
                for p in "${l[@]:n}"; do kill -0 "$p" || [[ $(LC_ALL=C; kill -0 "$p" 2>&1) == *'No such process' ]] || y={{CodigoPuedeSeguirAlguien}}; { c "$p" SigIgn 13579bdf || { c "$p" SigCgt 13579bdf && ! copia "$p"; }; } && case $(readlink "/proc/$p/fd/0") in /dev/pts/* | /dev/tty*) y={{CodigoPuedeSeguirAlguien}} ;; esac; done 2>/dev/null
                if [[ $n ]] && c {{pid}} SigIgn 13579bdf; then kill -KILL {{pid}}; kill -HUP -- "-$g"
                elif (( g == h )); then kill -HUP -- "-$g"
                else kill -HUP {{pid}}; kill -HUP -- "-$g"; fi 2>/dev/null
                for (( j = 0; j < 10; j++ )); do v || break; c {{pid}} ShdPnd 2367abef && q=1; sleep 0.05 || { sleep 1 && break; } || exit 1; done
                if v; then
                  [[ $n && $q ]] || exit 1
                  kill -KILL {{pid}}
                  for p in 0.02 0.05 0.1; do v || break; sleep $p || sleep 1 || exit 1; done
                  v && exit 1
                fi
                exit ${y:-0}
                """.ReplaceLineEndings("\n");
        }

        // Lo que sale de ScriptOtroLector: otro proceso lee el terminal, o queda vivo uno de la orden que aún puede leerlo.
        public const int CodigoOtroLector = 10;
        public const int CodigoPuedeLeer = 11;

        // Para un canal exec, con el shell de vuelta en su prompt tras un Ctrl+C (SesionShell.QuienLeeAsync): ¿lee alguien más de su
        // terminal? No vale contar a quien lo tiene abierto: con 'a & b &' lo conserva en el descriptor 0 el segundo, y con 'a | b &', el
        // primero. Lo dice el núcleo, que solo deja leer un terminal a uno a la vez: el primero espera los datos y los demás, su turno, y
        // /proc/<pid>/wchan da la función en que espera cada uno (de los procesos propios, sin ser root): wait_woken quien espera los datos,
        // n_tty_read quien espera el turno (medido en Linux 6.12 y 7.3). Así que hay otro si la cola o la red de esta sesión, que están leyendo y se
        // reconocen por el testigo de sus argumentos, esperan su turno, o si lo espera un proceso en primer plano en ese terminal. wait_woken no basta:
        // también es la espera de un socket TCP, de un inotify o de quien escribe en un terminal lleno. Del nombre se quita lo que le añada el compilador
        // ('.cold', '.isra.0').
        // Si el turno lo tienen los nuestros, puede haber otro esperándolo detrás de quien no se pueda ver en qué espera: uno de otro usuario (sudo), de otra
        // sesión (setsid, 'su -c') o de otro grupo del terminal ('set -m'). Se les hace soltarlo (cede): un SIGCHLD, que bash atrapa siempre, les interrumpe el
        // 'read', que vuelve a empezar, y si había otro se lo queda él. La primera vez pueden cogerlo ellos antes de que el otro despierte; a la segunda, el
        // núcleo se lo da (desde el 4.10). No leen ni escriben nada de más.
        // Cómo llama este núcleo a cada espera se sabe con dos propios que leen un terminal recién creado (n), y que dicen lo mismo dos veces seguidas. El
        // 4.18 de RHEL 8 da un 0 de quien espera los datos, y ese 0 vale como wait_woken. Si da lo mismo de los dos, no se sabe quién tiene el turno: el
        // 5.10, un 0; los anteriores al 3.19 (medido en el 3.10 de CentOS 7), n_tty_read. Ahí lee quien espere así, tenga el turno o no: también en otro
        // grupo o fuera de este terminal, y de uno que no se deja mirar basta eso, porque esos núcleos lo dicen de cualquiera, si no tiene otro terminal suyo
        // ('sudo tmux'). Un 0 lo da también quien está en marcha: solo vale lo que se lee de uno dormido y que no ha corrido entretanto (sus cambios de contexto). Y quien espera a un hijo: si uno de los
        // nuestros lo tiene, no lee. Donde se espera un nombre, un 0 suelto de los nuestros no dice nada (medido en 7.3, de vez en cuando): se vuelve a leer.
        // Cuando da un 0 de los dos, quién tiene el turno se ve tocando el terminal (toca): poner su modo, aunque no cambie nada (un seudoterminal lleva
        // siempre cs8), despierta a quien espera los datos y no a quien espera su turno, y que despertó se ve en sus cambios de contexto, que lee cualquiera.
        // Con -drain, que no espera a que salga lo escrito: sin él, con la salida llena no vuelve, y con una señal gira en el núcleo (medido en 5.10 y 7.3). Un
        // stty que no lo admita falla sin tocar nada, y no se sabe. Los nuestros tienen el turno si despiertan con dos toques seguidos. Lo tiene otro si ellos
        // no despiertan en ninguno y él sí, tres veces, y entre toque y toque no: así no cuenta el que despierta por su cuenta. Se busca entre los que nacieron
        // después que el bash de la sesión y tienen el terminal abierto o no se dejan mirar. Si no despierta nadie, no se sabe. En los demás núcleos no se toca.
        // Un programa de la orden puede no estar leyendo cuando se mira, y preguntar después (un 'sleep' o un 'date' en su trampa INT), también
        // si su entrada es otra, abriendo /dev/tty. Es cualquiera que arrancó con ella ('deLaOrden' antes que la cola o la red, como mucho) y sigue
        // vivo, salvo lo que bash lanza con '&' sin control de trabajos, que ignora SIGINT y SIGQUIT: el Ctrl+C no lo ha movido de donde estuviera.
        // De eso, solo el que conserva el terminal en el descriptor 0, como 'b' en 'a & b &'. Puede no preguntar nunca, así que solo se le mira un
        // poco más: 'servidor &' no alarga una cancelación. Cuándo arrancó se mira en lo que cuelga del bash de la sesión (o en el más alto que
        // quede, si su padre murió), no en él: lo que lanza sin parar un bucle que dejó otra orden acaba de arrancar. /proc/<pid>/status se lee de una
        // vez: bash vuelve atrás tras cada línea, el núcleo lo genera de nuevo y, si el proceso despierta en medio, las líneas salen corridas.
        // También puede leer lo que la orden dejó fuera de este terminal: 'su -c', 'runuser -l -c' y setsid dan a su mandato otra sesión, a la que el Ctrl+C no
        // llega. Es de la orden si arrancaron con ella él y el más alto de sus antepasados, hasta el bash de la sesión, sin pasar por un sshd: lo que cuelga de
        // otro es de otro canal, como esta mirada, o de otra conexión. Y puede leerlo si lo tiene abierto en un descriptor que no sea el 1, el 2 o el 255; si no
        // se deja mirar, basta que esté en el grupo de control de la sesión. Se buscan una vez, la primera que se ve a los nuestros; después solo se mira si
        // siguen vivos. No cuentan como quien lee, salvo donde da n_tty_read de los dos: en los demás núcleos, si leen, se ve por el turno.
        // Sale con 0 en cuanto no queda ninguno de los dos; con CodigoOtroLector si alguien lee pasado 'hasta' (0, en cuanto se le ve); con CodigoPuedeLeer
        // si en 'dudas' nadie ha leído y queda uno de la orden; con 1 si no se puede saber, también si los nuestros no llegan a dormirse. Los tres
        // tiempos, en centésimas, como los de /proc, y medidos con su reloj: contar vueltas de 0,1 s se quedaba corto, y con el servidor cargado
        // la respuesta no llegaba. Antes de la primera mirada deja pasar 0,15 s desde que arrancó la cola o la red, lo que tarda en volver a
        // preguntar quien atrapa el Ctrl+C. De /proc/<pid>/stat, detrás del nombre entre paréntesis: $1 es Z si ya acabó y nadie lo ha recogido, $2 el
        // padre, $3 su grupo, $5 el terminal, $6 el grupo en primer plano y $20 cuándo arrancó. Quien espera con 'select' o 'poll' no se ve: no se
        // distingue de un servidor de fondo.
        public static string ScriptOtroLector(IdentidadShell identidad, int hasta, int dudas, int deLaOrden) => string.Create(CultureInfo.InvariantCulture, $$"""
            exec 2>/dev/null; LC_ALL=C; p=/proc/{{identidad.Pid}} n= z= nace=() madre=() otros=() fuera=() censo= vistos=()
            read -r s < $p/stat; set -- ${s##*) }
            [[ $2 == {{identidad.PidPadre}} ]] && (( ($5 >> 8 & 4095) == 136 && $6 > 1 )) || exit 1
            IFS= read -r -d '' grupo < $p/cgroup; antes=${20}
            t="$5 $6" y=/dev/pts/$(( $5 & 255 | $5 >> 12 & 1048320 ))
            duerme() { sleep $1 || sleep 1 || exit 1; }
            ahora() { local s; read -r u s < /proc/uptime || exit 1; u=${u/./}; }
            donde() { e=; read -r e < $1/wchan; e=${e%%.*}; }
            dormido() { local s; IFS= read -r -d '' s < $1/status; v=${s##*$'\n'voluntary_ctxt_switches:}; v=${v%%$'\n'*}; [[ $s == *$'\n'State:?S* ]]; }
            firme() { local c; dormido $1 && c=$v && donde $1 && dormido $1 && [[ $v == "$c" ]]; }
            nucleo() {
              local a b c d
              exec 3<>/dev/ptmx
              read -r s <&3 & a=$!
              read -r s <&3 & b=$!
              for s in 1 2 3 4 5 6; do
                duerme 0.02; firme /proc/$a && d=$e && firme /proc/$b || { c=; continue; }
                [[ "$d $e" == "$c" ]] && n=- && break; c="$d $e"
              done
              case $n$c in '-n_tty_read n_tty_read') ;; '-n_tty_read '*) n=$e ;; -*' n_tty_read') n=$d ;; esac
              kill $a $b; exec 3>&-
            }
            toca() {
              local d s=()
              o=()
              for d in "${@:2}"; do dormido $d && s+=($d "$v"); done
              if [[ $1 == si ]]; then stty -F $y -drain cs8 < /dev/null || exit 1; else duerme 0.005; fi
              for (( d = 0; d < ${#s[@]}; d += 2 )); do
                dormido ${s[d]} && [[ $v == "${s[d+1]}" ]] || [[ ! $v ]] || o+=(${s[d]})
              done
            }
            tiene() {
              local d
              if [[ -e $1/cwd ]]; then
                for d in $1/fd/*; do [[ $d -ef $y || $d -ef /dev/tty ]] && return; done
                return 1
              fi
              IFS= read -r -d '' d < $1/cgroup; [[ $d && $d == "$grupo" ]]
            }
            toque() {
              local c d k s=()
              toca si "$@"; [[ ! $o ]] || { toca si "$@"; [[ ! $o ]] || w=nuestro; return; }
              if [[ ! $vistos ]]; then
                for d in ${!nace[@]}; do [[ " $* " == *" /proc/$d "* ]] || s+=(/proc/$d/task/*); done
                toca si "${s[@]}"
                for d in "${o[@]}"; do tiene ${d%/task/*} && vistos+=($d); done
              fi
              for k in 1 2 3; do
                toca no "${vistos[@]}"; c=" ${o[*]} " s=()
                for d in "${vistos[@]}"; do [[ $c == *" $d "* ]] || s+=($d); done
                toca si "$@" "${s[@]}"; vistos=("${o[@]}")
                for d; do [[ " ${o[*]} " != *" $d "* ]] || { vistos=(); return; }; done
              done
              if [[ $vistos ]]; then w=ajeno; else censo=; fi
            }
            turno() {
              local c d j=()
              w=
              for d in "${r[@]}"; do
                [[ " ${m[*]} " != *" ${d#/proc/} "* ]] || continue
                for s in {1..20}; do
                  c=; firme $d && c=$e
                  case $c in wait_woken) n=$c ;; 0|n_tty_read) [[ $n ]] || nucleo; [[ $n ]] || break ;; esac
                  [[ $n$c == -0 || $c && ( $c == "$n" || $c == n_tty_read ) ]] && break
                  duerme 0.01
                done
                [[ $n && $c == "$n" ]] && { w=nuestro; return; }
                [[ $n && $c == n_tty_read ]] && { w=ajeno; [[ $n == - ]] && w=igual; }
                [[ $n$c == -0 ]] && j+=($d)
              done
              [[ ! $j ]] || toque "${j[@]}"
            }
            cede() {
              local c d k
              for k in 1 2 3; do
                for d in "${r[@]}"; do
                  dormido $d; c=$v; kill -CHLD ${d#/proc/}
                  for s in {1..20}; do dormido $d && [[ $v != "$c" ]] && break; duerme 0.01; done
                  [[ $v != "$c" ]] || { w=; return; }
                done
                turno; [[ $w == nuestro ]] || return
                (( k == 3 )) || duerme 0.01
              done
            }
            fondo() { local b=; IFS= read -r -d '' b < $1/status; b=${b#*SigIgn:}; b=${b%%$'\n'*}; [[ $b != *[0-589a-d] ]]; }
            suyo() {
              [[ $w != igual || -e $1/cwd ]] || return 0
              local l=$(ls -l $1/fd) r=1
              while [[ $l == *' -> '* ]]; do
                l=${l#* -> }
                case ${l%%$'\n'*} in $y|/dev/tty) r=0 ;; /dev/ptmx|/dev/pts/*) return 1 ;; esac
              done
              return $r
            }
            lector() { local h; for h in $1/task/*; do donde $h; [[ $e == n_tty_read ]] && suyo $1 && lee=1; done; }
            alcanza() {
              local c d q=$1
              while (( madre[q] > 1 && madre[q] != {{identidad.Pid}} )); do q=${madre[q]}; [[ ${nace[q]} ]] || return; done
              (( nace[q] >= g - {{deLaOrden}} )) || return
              if [[ -e /proc/$1/cwd ]]; then
                for d in /proc/$1/fd/*; do case $d in */[12]|*/255) ;; *) [[ $d -ef $y || $d -ef /dev/tty ]] && return ;; esac; done
                return 1
              fi
              IFS= read -r -d '' c < /proc/$1/cgroup; [[ $c && $c == "$grupo" ]]
            }
            mira() {
              local d f c q s a=() b=() l=() x=
              g=0 lee= puede= m=() r=()
              for d in /proc/[0-9]*; do
                [[ $d != "$p" ]] || continue
                q=${d#/proc/}
                if [[ $censo ]]; then read -r s < $d/stat && [[ $s == *" $t "* ]] || continue; set -- ${s##*) }
                else
                  read -r -a f < $d/stat || continue
                  [[ ${f[1]} == *')' ]] || { s="${f[*]}"; f=(- - ${s##*) }); }
                  (( f[21] > antes )) && [[ ${f[1]} != '(sshd'* ]] && { nace[q]=${f[21]} madre[q]=${f[3]}; [[ ${f[2]} == Z || ${f[6]} == "${t% *}" ]] || otros[q]=${f[6]}; }
                  [[ ${f[7]} == "${t#* }" ]] || continue
                  set -- ${f[@]:2}
                fi
                [[ "$5 $6" == "$t" && $1 != Z ]] || continue
                c=; while IFS= read -r -d '' s; do c+=$s; done < $d/cmdline
                [[ $3 == "$6" ]] || { [[ $c == *{{identidad.Testigo:N}}* ]] || l+=($d); continue; }
                m[q]=$2; b[q]=${20}
                if [[ $c == *{{identidad.Testigo:N}}* ]]; then
                  g=${20} x=/proc/$2; r+=($d)
                else a+=($d); fi
              done
              turno
              for d in "${a[@]}"; do
                [[ $d != "$x" ]] || continue
                lector $d
                q=${d#/proc/}; while [[ ${m[m[q]]} ]]; do q=${m[q]}; done
                (( b[q] >= g - {{deLaOrden}} )) && { [[ $d/fd/0 -ef $y || $d/fd/0 -ef /dev/tty ]] || ! fondo $d; } && puede=1
              done
              [[ $censo ]] || (( ! g )) || { censo=1; for q in ${!otros[@]}; do alcanza $q && fuera+=(/proc/$q); done; }
              for d in "${fuera[@]}"; do read -r s < $d/stat && [[ $s != *') Z '* ]] && puede=1; done
              [[ $w != igual ]] || for d in "${l[@]}" "${fuera[@]}"; do [[ -e $d/cwd || ${otros[${d#/proc/}]:-0} == 0 ]] && lector $d; done
              ahora; (( u < g || u - g >= 15 )) || w=
              [[ $w == nuestro && ! $lee ]] && cede
              [[ $w == ajeno ]] && lee=1
            }
            for (( i = 0; ; i++ )); do
              mira; [[ $w ]] && break
              (( i < 4 )) || exit 1
              duerme 0.05
            done
            i=$u k=$u
            while [[ $lee$puede || ! $w ]]; do
              ahora; [[ $lee ]] && k=$u
              (( u - i >= {{hasta}} )) && [[ $lee ]] && exit {{CodigoOtroLector}}
              if (( {{hasta}} && u - i >= {{hasta}} || u - k >= {{dudas}} )); then
                [[ $w ]] && exit {{CodigoPuedeLeer}}
                (( ++z < 4 )) || exit 1
              fi
              duerme 0.1; mira
            done
            exit 0
            """).ReplaceLineEndings("\n");

        // Lo primero que ejecuta la red, delante de G: vacía PS1 y PS0 si un comando les dejó texto ('source venv/bin/activate',
        // 'source ~/.bashrc'). Bash escribe PS1 en el terminal al acabar PROMPT_COMMAND y PS0 tras leer la línea siguiente, con otra
        // petición ya en marcha: el prompt salía delante de la salida de cada ssh_exec, y ssh_set_cwd y
        // ssh_replace_file_content, que leen la suya entre marcadores, fallaban siempre desde ahí. El subshell mira si tienen texto y
        // prueba a vaciarlos. Con los dos ya vacíos, lo normal, el shell de la sesión no ejecuta ninguna orden: no salta una trampa
        // DEBUG ni 'set -x' escribe nada. Con uno de solo lectura, la asignación que falla no abandona el resto de la línea, que es G,
        // ni cierra un shell con 'set -e'; el prompt sigue saliendo. Lo que escriba el subshell (la traza, una trampa DEBUG heredada con
        // 'set -T') se descarta. Con '(( ))' y no con '[[ ]]': bash lee este texto otra vez en cada prompt, y un alias '[[' de un comando
        // lo dejaría con un error de sintaxis, sin G. Medido en bash 4.2.46, 4.4.20, 5.0.17, 5.1.8, 5.2.26, 5.2.37 y 5.3.9.
        private const string VaciarPrompt = "( (( ${PS1:+1}${PS0:+1}0 )) && PS1= PS0= ) >/dev/null 2>&1 && PS1= PS0=; ";

        // G: imprime la marca «prompt alcanzado» (__NSR_<idred>__), restaura el terminal y descarta lo tecleado hasta la línea
        // '##<centinela>' del envío siguiente (la '#<centinela>' que la precede, también). Si descartó algo, lo dice en un
        // recuento con IdRecuentoRed. En un subshell: una trampa DEBUG no se la salta. Solo si lo ejecuta el shell de la sesión
        // (la identidad, como T: "$$", "$PPID" y el testigo que le pasa quien la ejecuta) y su padre es él, porque bash no bifurca otra vez
        // para la única orden de un subshell: otro proceso que ejecute el mismo texto (un 'bash -c "$PROMPT_COMMAND"'), o ella misma
        // huérfana, sale sin imprimir nada ni leer el terminal.
        public static string TextoRed(Guid centinela, Guid idRed, IdentidadShell identidad, RutasShell rutas) =>
            VaciarPrompt + "( " + Limpio(rutas, "LC_ALL=C; IFS=; TMOUT=; "
                + $"[[ \"$1 $2 $3\" == {Q(Identidad(identidad))} && $PPID == \"$1\" ]] || exit 0; "
                + $"{Terminal(rutas)}printf '%s_%s__\\n' __NSR {Q(idRed.ToString("N"))}; c=0; v=0; e=0; "
                + $"while :; do d=; read -r d; s=$?; [[ $d == {Q($"##{centinela:N}")} ]] && break; [[ $d == *{Q($"#{centinela:N}")} ]] && continue; "
                + "if (( s )); then (( ++e < 1000 )) || exit 98; else e=0; fi; "
                + $"(( c += v + (${{#d}} > 0), v = ${{#d}} == 0, c > {MarcadorFin.MaxLineasDescartadas} )) && c={MarcadorFin.MaxLineasDescartadas}; done; "
                + $"(( c )) && printf '%s_%s_%d__\\n' __NSN {IdRecuentoRed} \"$c\"; exit 0") + " \"$$\" \"$PPID\" \"${__NS_TESTIGO-}\" )";

        // La red: PROMPT_COMMAND como array de solo lectura de un elemento, con G (TextoRed). Un array no se pasa
        // nunca a los hijos, ni con 'export' ni con 'set -a' (un escalar sí: un 'bash -i' hijo lanzaba G y se daba por
        // abandonado un comando vivo); con un elemento se ejecuta igual en bash 4.2-5.3 (medido). La asignación del
        // array va sin orden (ninguna función ni alias la intercepta) y el "readonly" con solo el nombre (con 'NOMBRE=(…)'
        // detrás de una orden entre comillas bash no reconoce la asignación compuesta: error de sintaxis); solo si un subshell
        // puede asignarlo: si ya es de solo lectura (el perfil lo dejó así y el 'exec bash' no se hizo), asignarlo en el shell
        // abandonaría la línea entera, sin marcador, y la apertura agotaría su plazo en vez de decir por qué (medido); así la
        // comprobación da 3. La comprobación sin
        // '${…@a}' (bash 4.4; el suelo es 4.2), R2C: asignar en un subshell tiene que fallar para el testigo y para
        // PROMPT_COMMAND (de solo lectura), y si fallan las dos, env por su ruta da la marca NS_RO=1. Todo eso, dentro del
        // primer subshell de la tubería: con 'set -e' (un perfil con 'set -e; export SHELLOPTS', que el 'exec bash' hereda)
        // una lista que acaba en una asignación que falla, en la línea del shell, lo cerraba (medido); en un subshell que no es
        // el último de una tubería, no. Después, en modo POSIX (una asignación que activa el modo y que nada
        // intercepta: ahí "export", orden especial, va antes que una función con su nombre) se exportan los dos y env, por su
        // ruta, no puede listar ninguno (un array no se exporta) y tiene que dar la marca NS_FIN=1 (sin ella, el subshell no
        // llegó: p. ej. un POSIXLY_CORRECT de solo lectura del perfil); y un hijo limpio, directo del shell (el último de la
        // tubería), comprueba la identidad, la cuenta (1) y el valor. El marcador lleva 0 si todo cuadra; si no, el shell no
        // abre (SesionShell). El valor no va entero en la comprobación: G con su identidad mide unos 1300 bytes y, comparado
        // literal (citado dos veces dentro del script), la línea pasaba de los 4095 de una línea del terminal y la apertura se
        // colgaba (medido: 4079 caracteres con las grafías de un caso normal, que varían). Basta su longitud y el centinela del
        // canal (en bytes: la comprobación corre con LC_ALL=C), que va dentro de G y que el perfil no puede conocer: un PROMPT_COMMAND de solo lectura que dejó el perfil no
        // los tiene. Medido con las mismas celdas que '${…@a}' en 4.2.46, 4.4.20, 5.0.17, 5.2.37 y 5.3.20.
        // texto: el de TextoRed, el mismo que comprueba.
        public static void EscribirRed(Guid id, Guid centinela, IBufferWriter<byte> escritor, IdentidadShell identidad, RutasShell rutas, string texto)
        {
            string comprobacion = $"LC_ALL=C; r=5; o=0; while IFS= read -r l; do case $l in NS_RO=1) o=1;; PROMPT_COMMAND=*|__NS_TESTIGO=*) r=4;; NS_FIN=1) (( r == 5 )) && r=0;; esac; done; (( o || r == 4 )) || r=2; "
                + $"[[ $4 == 1 && ${{#5}} == {Encoding.UTF8.GetByteCount(texto).ToString(CultureInfo.InvariantCulture)} && $5 == *{centinela:N}* ]] || r=3; [[ \"$1 $2 $3\" == {Q(Identidad(identidad))} && $PPID == \"$1\" ]] || r=1; printf '%s_%s_%d__\\n' __NSX {Q(id.ToString("N"))} \"$r\"";
            EscribirLineaCentinela(centinela, escritor);
            EscribirUtf8($"( PROMPT_COMMAND= ) 2>/dev/null && PROMPT_COMMAND=({Q(texto)}); \"readonly\" PROMPT_COMMAND; "
                + $"( ( __NS_TESTIGO= ) 2>/dev/null || ( PROMPT_COMMAND= ) 2>/dev/null || \"{Grafia(rutas.Env)}\" NS_RO=1; POSIXLY_CORRECT=y; \"export\" __NS_TESTIGO PROMPT_COMMAND 2>/dev/null; \"{Grafia(rutas.Env)}\" NS_FIN=1 ) | "
                + $"\"{Grafia(rutas.Env)}\" -i \"{Grafia(rutas.Bash)}\" --norc --noprofile -c {Q(comprobacion)} x \"$$\" \"$PPID\" \"${{__NS_TESTIGO-}}\" \"${{#PROMPT_COMMAND[@]}}\" \"${{PROMPT_COMMAND-}}\"\n", escritor);
        }

        private static void EscribirUtf8(string texto, IBufferWriter<byte> escritor)
        {
            Span<byte> destino = escritor.GetSpan(Encoding.UTF8.GetMaxByteCount(texto.Length));
            escritor.Advance(Encoding.UTF8.GetBytes(texto, destino));
        }
    }
}
