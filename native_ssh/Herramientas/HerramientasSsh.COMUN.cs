using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.Unicode;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Transporte;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        // 'test -e' falla igual si la ruta no existe que si un directorio de la ruta no se puede atravesar (EACCES). Para
        // distinguirlos no se lee ningún mensaje (el de stat lleva la ruta dentro, y una ruta inexistente que contenga
        // "Permission denied" engañaría): se sube por los directorios de la ruta hasta el primero que existe y se mira si
        // se puede atravesar (-x, con el usuario efectivo, ACL incluidas). Un enlace que no se puede seguir se resuelve un
        // nivel (readlink) y se sigue por su destino, hasta 40 saltos. Si un directorio lo impide, sin_acceso lo nombra
        // ($3 es la ruta pedida) y devuelve 0; si no, no imprime nada y devuelve 1 (el script dice entonces que no existe).
        // Las sustituciones conservan un salto de línea final del nombre (ver SustitucionLiteral).
        internal static readonly string DefinicionSinAcceso = """
            sin_acceso() {
              local ruta=$1 saltos=${2:-0} pedida=${3:-$1} padre destino bloqueo
              command [ "$saltos" -gt 40 ] && return 1
              command [ -e "$ruta" ] && return 1
              padre=$(command dirname -- "$ruta"; command printf x); padre=${padre%x}; padre=${padre%$'\n'}
              if command [ -L "$ruta" ]; then
                destino=$(command readlink -- "$ruta"; command printf x); destino=${destino%x}; destino=${destino%$'\n'}
                case $destino in
                  /*) ;;
                  *) destino=$padre/$destino ;;
                esac
                sin_acceso "$destino" $(( saltos + 1 )) "$pedida"
                return
              fi
              command [ "$padre" = "$ruta" ] && return 1
              if command [ -d "$padre" ]; then
                command [ -x "$padre" ] && return 1
                bloqueo=$(command readlink -f -- "$padre" 2>/dev/null; command printf x); bloqueo=${bloqueo%x}; bloqueo=${bloqueo%$'\n'}
                command printf 'Error: sin permiso para acceder a la ruta: %s (el directorio %s no se puede atravesar).\n' "$pedida" "${bloqueo:-$padre}" >&2
                return 0
              fi
              sin_acceso "$padre" $(( saltos + 1 )) "$pedida"
            }
            """.ReplaceLineEndings("\n");

        private static string Escapar(string valor) => "'" + valor.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

        // Una ruta como operando de una utilidad del servidor (tail, head, stat, cd): una relativa va con './' delante. Así '-'
        // es el archivo o el directorio que se llama así, no la entrada estándar (tail, head, stat) ni $OLDPWD (cd), aunque vaya
        // tras '--' (POSIX lo deja así), y cd no la busca en el CDPATH. Las absolutas y las que ya empiezan por './' o '../' (o
        // son '.' o '..') no cambian. Los mensajes siguen con la ruta pedida. ssh_search hace lo mismo con su motor (RutaMotor).
        internal static string RutaOperando(string ruta) =>
            ruta.StartsWith('/') || ruta is "." or ".." || ruta.StartsWith("./", StringComparison.Ordinal) || ruta.StartsWith("../", StringComparison.Ordinal) ? ruta : "./" + ruta;

        // Fin de los listados de ssh_find y ssh_list_dir: lee los nombres que da 'find -print0' (ya ordenados con 'sort -z'),
        // les quita el "./" inicial y escribe como mucho 'maximo', terminados en NUL. Un nombre con '\n' sigue siendo uno
        // solo: con 'sed | sort | head -n' se partía en dos líneas, que además se ordenaban por separado.
        // Un 'read' que sale con más de 128 (un TMOUT, una señal) no es el fin de la lista: lo dice por stderr y sale con
        // CodigoLecturaCortada (antes daba la lista cortada, o vacía, como completa).
        private static string LimitarNombres(int maximo) =>
            PlantillaBash.Crear($$"""{ n=0; r=0; while [ "$n" -lt {{maximo}} ]; do IFS= read -r -d '' nombre || { r=$?; break; }; printf '%s\0' "${nombre#./}"; n=$((n + 1)); done; {{FinLecturaNombres}} }""");

        // Lo que hace un bucle de nombres al salir (LimitarNombres, LimitarNombresMarcandoDirectorios y el de tamaños de ssh_find).
        // Si ya tiene todos los suyos (r=0), lee y tira los que sobran: así 'sort' termina de escribir y su código dice si la
        // lista está bien. Si dejara de leer, sort moriría por SIGPIPE o, con ella ignorada en el servidor (un perfil con «trap ''
        // PIPE»), saldría con 2, como con el disco lleno, y la herramienta daría un error en lugar de la lista. Con cat, que lee
        // por bloques y no se corta con un TMOUT, y no con otro 'read', que lee byte a byte.
        internal const string FinLecturaNombres = "[ \"$r\" != 0 ] || command cat >/dev/null; [ \"$r\" -le 128 ] || { printf '" + AvisoLecturaCortada + "\\n' \"$r\" >&2; exit 3; };";

        // El código con el que sale el bucle de nombres si se cortó su lectura (FinLecturaNombres).
        internal const int CodigoLecturaCortada = 3;

        internal const string AvisoLecturaCortada = "Error: la lectura de la lista de nombres se cortó en el servidor (read salió con el código %s, p. ej. por un TMOUT): el listado no está completo y no se devuelve.";

        // Nombres de un listado terminados en NUL (el último NUL no deja un nombre vacío detrás).
        private static string[] SepararNombres(string salida) =>
            salida.Length == 0 ? [] : (salida.EndsWith('\0') ? salida[..^1] : salida).Split('\0');

        // Los 'cantidad' primeros nombres, uno por línea (EscaparNombre).
        private static string UnirNombres(ReadOnlySpan<string> nombres, int cantidad)
        {
            StringBuilder listado = new();
            int total = Math.Min(nombres.Length, cantidad);
            for (int i = 0; i < total; i++)
            {
                if (i > 0)
                    _ = listado.Append('\n');
                EscaparNombre(listado, nombres[i]);
            }

            return listado.ToString();
        }

        // Un nombre de un listado en una sola línea: tal cual, salvo si contiene caracteres de control (categoría Cc:
        // U+0000–U+001F y U+007F–U+009F, como '\n', '\r', '\t' o NEL), los separadores de línea y de párrafo de Unicode
        // (U+2028 y U+2029, que no son de control pero muchos lectores toman como un salto) o empieza por comillas dobles o
        // por '[' (así ningún nombre imita las líneas '[Límite alcanzado: …]' y '[montajes_no_explorados: …]' que añade
        // native_ssh); entonces va entre comillas dobles y escapado como una cadena JSON (\n, \r, \t, \f, \b, \uXXXX, \" y \\),
        // que se puede pegar tal cual como cadena JSON. Un nombre sin escapar nunca empieza por comillas, así que no hay ambigüedad;
        // una barra invertida o unas comillas en medio (p. ej. las unidades de systemd con \x2d) no cambian el nombre.
        // Los secretos de ssh_input de la llamada se tapan antes de escapar: escapado, el filtro de las respuestas no reconocía
        // uno con comillas o barras, ni el de un carácter fuera del plano básico.
        private static void EscaparNombre(StringBuilder listado, string nombre)
        {
            nombre = FiltroTapado.TaparAntesDeTransformar(nombre);
            if (!nombre.AsSpan().ContainsAny(CaracteresQuitados.QuitadosAlLimpiar) && !nombre.StartsWith('"') && !nombre.StartsWith('['))
            {
                _ = listado.Append(nombre);
                return;
            }

            _ = listado.Append('"');
            foreach (char c in nombre)
                _ = c switch
                {
                    '"' => listado.Append("\\\""),
                    '\\' => listado.Append("\\\\"),
                    '\n' => listado.Append("\\n"),
                    '\r' => listado.Append("\\r"),
                    '\t' => listado.Append("\\t"),
                    '\f' => listado.Append("\\f"),
                    '\b' => listado.Append("\\b"),
                    _ when CaracteresQuitados.QuitadosAlLimpiar.Contains(c) => listado.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture)),
                    _ => listado.Append(c)
                };
            _ = listado.Append('"');
        }

        // Un valor que va dentro del script debe llegar al servidor tal cual. Un NUL no cabe en un argumento y bash lo
        // descarta al decodificar el script con '$(... | base64 -d)': la ruta o el patrón serían otros. Se rechaza antes de
        // enviar nada, igual que un texto que no es UTF-16 válido (ExigirUtf16Valido).
        private static void ExigirValorLiteral(string valor, string nombre, string queNoPuedeSer = "de una ruta ni de un patrón.")
        {
            if (valor.Contains('\0', StringComparison.Ordinal))
                throw new NativeSshException($"{nombre} contiene un carácter NUL (\\0), que no puede formar parte {queNoPuedeSer}");

            ExigirUtf16Valido(valor, nombre);
        }

        // Un sustituto UTF-16 suelto no tiene representación en UTF-8: al codificarlo se cambiaría por U+FFFD y la ruta, el
        // patrón o el contenido llegarían cambiados. Se rechaza antes de enviar nada.
        private static void ExigirUtf16Valido(string valor, string nombre)
        {
            try
            {
                _ = Utf8Estricto.GetByteCount(valor);
            }
            catch (EncoderFallbackException ex)
            {
                DepuracionInterna.Escribir($"{nombre} con un sustituto UTF-16 suelto: {ex.GetType().Name}: {ex.Message}");
                throw new NativeSshException($"{nombre} contiene un carácter UTF-16 inválido (un sustituto suelto) que no se puede representar en UTF-8: llegaría cambiado por U+FFFD. No se ha enviado nada.");
            }
        }

        private static string FormatearTamano(long bytes) =>
            bytes < 1024
                ? $"{bytes} B"
                : bytes < 1024L * 1024L
                    ? (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KiB"
                    : bytes < 1024L * 1024L * 1024L
                        ? (bytes / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture) + " MiB"
                        : (bytes / (1024.0 * 1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture) + " GiB";

        // Interrumpida (ssh_cancel, el plazo o el token) y ya terminada sin que el comando llegara a escribirse en el shell:
        // en la cola (SolicitarCancelacion la finaliza bajo el mismo candado que la marca como en ejecución) o mientras se
        // abría el shell. Solo con la petición terminada: mientras sigue en ejecución, la sesión aún puede enviarlo (entre
        // su última comprobación del token y la escritura). El estado se lee antes que la señal, que la sesión marca antes de
        // finalizarla. Tampoco cuenta si la escritura del comando ya había empezado (IsEnvioIniciado): pudo quedarse a medias,
        // tanto si terminó en ShellPerdido como en Cancelado porque el cierre de la sesión (ssh_disconnect) la cortó.
        internal static bool IsInterrumpidaSinEnviar(Peticion peticion) =>
            peticion.Estado is EstadoPeticionEnum.Cancelado or EstadoPeticionEnum.TiempoAgotado && !peticion.IsComandoEnviado && !peticion.IsEnvioIniciado;

        // $(cmd) quita TODOS los saltos de línea finales, también los que forman parte de un nombre de archivo ("victima\n"
        // acabaría en "victima"). Se añade un centinela 'x' tras la salida y se quita después junto con el único '\n' que
        // añade el propio comando. Requiere bash ($'\n'): los scripts se ejecutan siempre con EnvolverEnBash.
        private static string SustitucionLiteral(string variable, string comando) =>
            $"{variable}=$({comando}; command printf x); {variable}=${{{variable}%x}}; {variable}=${{{variable}%$'\\n'}}";

        // La salida entera de una petición en texto. La de una herramienta por el shell no se tapa al escribirse (native_ssh la
        // interpreta: su búfer no lleva la sesión) y la página la limpia: con secretos en la sesión, se lee entera y se tapa
        // en crudo antes de limpiarla, y otra vez limpia (ConversorTexto.ATextoTapado). Antes la limpiaba la página y la
        // tapaban después TaparAntesDeTransformar o la frontera: un ESC suelto del servidor justo antes de un secreto (en una
        // ruta resuelta con un $HOME así) se comía su primera letra, y el resto salía en el error.
        // leida: si llegó entera. Descartada a mitad de leerla no devuelve nada: lo leído, sin lo demás, no dice cómo acabó el script.
        internal string ReconstruirSalida(Peticion peticion, out SalidaLeidaEnum leida)
        {
            if (peticion.Salida.SecretosDeSesion is null && (peticion.SecretosSesion is { HasRegistrado: true } || SecretosVivos.HasVivosEnAmbito(peticion.SecretosSesion is null ? null : [peticion.SecretosSesion])))
                return ReconstruirTapada(peticion, peticion.SecretosSesion, out leida);

            StringBuilder sb = new();
            long desde = 0;
            leida = SalidaLeidaEnum.Entera;
            while (true)
            {
                PaginaSalida pagina = PaginadorSalida.Leer(peticion.Salida, desde, opciones.MaxBytesPorRespuesta, peticion.Estado.IsFinal());
                if (pagina.IsLiberada)
                {
                    leida = SalidaLeidaEnum.Descartada;
                    return string.Empty;
                }

                if (pagina.HasDatosDescartados)
                    leida = SalidaLeidaEnum.SinPrincipio;
                _ = sb.Append(pagina.Texto);
                if (!pagina.HasMas)
                    break;
                // Guarda de avance: una página que dice que hay más sin avanzar dejaría este bucle dando vueltas para siempre. Se
                // termina con lo que hay y se dice que falta algo (SinPrincipio); el paginador no las da, esto es la defensa.
                if (pagina.Siguiente <= desde)
                {
                    DepuracionInterna.Escribir($"la página desde {desde} dice que hay más sin avanzar (siguiente={pagina.Siguiente}, fin={pagina.Fin}): se termina con lo que hay");
                    leida = SalidaLeidaEnum.SinPrincipio;
                    break;
                }

                desde = pagina.Siguiente;
            }

            return sb.ToString();
        }


        private static string ReconstruirTapada(Peticion peticion, SecretosSesion? secretos, out SalidaLeidaEnum leida)
        {
            int longitud = (int)Math.Min(peticion.Salida.Longitud, int.MaxValue);
            using BufferAlquilado buffer = new(Math.Max(1, longitud));
            LecturaSalida lectura = peticion.Salida.Leer(0, buffer.Span[..longitud]);
            // Descartada, no hay nada que tapar: con los secretos de la sesión ya liberados, hasta un texto vacío saldría como la marca.
            if (lectura.IsLiberada)
            {
                leida = SalidaLeidaEnum.Descartada;
                return string.Empty;
            }

            leida = lectura.HasDatosDescartados ? SalidaLeidaEnum.SinPrincipio : SalidaLeidaEnum.Entera;
            Span<byte> datos = buffer.Span[..lectura.Copiados];
            // Lo que quedó del principio de un carácter descartado, y una secuencia UTF-8 a medias al final mientras no termina.
            if (lectura.Desde > 0)
                datos = datos[ConversorTexto.ContarContinuacionesIniciales(datos)..];
            if (!peticion.Estado.IsFinal())
                datos = datos[..ConversorTexto.AjustarFinUtf8(datos)];
            return ConversorTexto.ATextoTapado(datos, secretos, isComoTerminal: false);
        }

        // Por qué native_ssh ya no tenía la salida de una petición de 'sesion' al ir a leerla (SalidaLeidaEnum.Descartada). Por el
        // estado de la sesión, no por el búfer: la descarta su cierre (GestorSesiones.SoltarSalidasInternas) o, con ella abierta, la
        // poda del registro si hay en curso más peticiones de las que conserva (RegistroPeticiones).
        private static string PorQueSinSalida(SesionShell sesion) => sesion.IsCerrada
            ? "el cierre de la sesión (ssh_disconnect) descartó su salida antes de que se leyera"
            : "native_ssh descartó su salida antes de leerla (tenía demasiadas peticiones en curso)";

        // El aviso del estado final con el de las líneas tecleadas descartadas, si ninguna respuesta lo ha dado aún.
        private static string? AvisoConTecleado(Peticion peticion) => peticion.TryTomarAvisoTecleado()
            ? Unir(peticion.Aviso, SesionShell.DescribirTecleadoDescartado(peticion.LineasTecleadoDescartadas, peticion.IdComandoQueNoLeyo))
            : peticion.Aviso;

        // Los avisos de las peticiones anteriores del shell enlazadas (Peticion.AnteriorConTecleadoDescartado) que ninguna
        // respuesta ha dado aún, del más antiguo al más reciente. El de una herramienta no cita su id (Peticion.IsHerramienta).
        // No dicen «de este shell»: la petición enlazada puede ser de un shell anterior (ssh_reset_shell). Recorrido iterativo
        // y con tope (Peticion.MaxAvisosTecleadoEnlazados): de una cadena más larga solo se dan los avisos de las más
        // recientes (antes era recursivo y una cadena de decenas de miles desbordaba la pila del servidor).
        internal static string? AvisosTecleadoDeAnteriores(Peticion? anterior)
        {
            if (anterior is null)
                return null;

            Peticion[] enlazadas = new Peticion[Peticion.MaxAvisosTecleadoEnlazados];
            int cuantas = 0;
            for (Peticion? actual = anterior; actual is not null && cuantas < enlazadas.Length; actual = actual.AnteriorConTecleadoDescartado)
                enlazadas[cuantas++] = actual;

            string? avisos = null;
            for (int i = cuantas - 1; i >= 0; i--)
            {
                Peticion enlazada = enlazadas[i];
                if (!enlazada.TryTomarAvisoTecleado())
                    continue;

                string quien = enlazada.IdComandoQueNoLeyo is { } idQueNoLeyo ? $"el comando {idQueNoLeyo}" : $"el comando anterior a {(enlazada.IsHerramienta ? "ella" : "él")}";
                string lineas = SesionShell.DescribirLineas(enlazada.LineasTecleadoDescartadas);
                avisos = Unir(avisos, enlazada.IsHerramienta
                    ? $"Una herramienta de archivo o ssh_set_cwd anterior avisa de que {quien} no leyó {lineas} de entrada tecleada con ssh_input: se descartaron sin ejecutarse al llegar ella (ninguna se ejecutó como orden)."
                    : $"El final del comando {enlazada.IdTexto}, que aún no se ha leído, avisa de que {quien} no leyó {lineas} de entrada tecleada con ssh_input: se descartaron sin ejecutarse (ninguna se ejecutó como orden).");
            }

            return avisos;
        }

        // El resumen de los avisos que la compactación soltó por el tope (Peticion.CompactarAvisosTecleadoPendientes), una sola
        // vez: la cuenta exacta de comandos y de líneas, sin detallarlos.
        internal static string? DescribirAvisosOmitidos(AvisosTecleadoOmitidos? omitidos)
        {
            if (omitidos is null || !omitidos.TryTomar(out int peticiones, out int lineas, out bool isAlMenos))
                return null;

            string comandos = peticiones == 1 ? "otro comando anterior no leyó" : $"otros {peticiones} comandos anteriores no leyeron";
            string cuantas = isAlMenos ? $"{lineas} o más líneas" : SesionShell.DescribirLineas(lineas);
            return $"Además, {comandos} {cuantas} de entrada tecleada con ssh_input: se descartaron sin ejecutarse (ninguna se ejecutó como orden). No se detallan uno por uno: cada respuesta detalla como mucho {Peticion.MaxAvisosTecleadoEnlazados}.";
        }

        // Respuesta de ssh_exec, ssh_output, ssh_input y ssh_cancel en dos bloques de texto MCP, siempre los dos y en este orden:
        // el control (ControlComando, JSON compacto en una línea) y la salida tal cual, sin escapar (vacía si no hay). Así el
        // cliente ve saltos de línea reales y, si el cliente vuelca la respuesta a un archivo (algún cliente lo hace por encima de unos
        // pocos KB), el archivo tiene líneas reales y empieza por el control. Solo tipos del SDK y el contexto JSON generado:
        // sin reflexión (Native AOT).
        internal static CallToolResult DosBloques(ResultadoComando resultado) => new()
        {
            Content =
            [
                new TextContentBlock { Text = JsonSerializer.Serialize(resultado.Control(), TipoControl) },
                new TextContentBlock { Text = resultado.Salida }
            ]
        };

        private static JsonTypeInfo<ControlComando> TipoControl => field ??= (JsonTypeInfo<ControlComando>)ContextoJsonNativeSsh.OpcionesHerramientas.GetTypeInfo(typeof(ControlComando));

        // El control de una respuesta de dos bloques con 'aviso' detrás del suyo (FiltroTapado, el aviso de la marca), o null si
        // 'control' no es uno: solo si leerlo y volver a escribirlo da el mismo texto, así que no cambia nada más. Un secreto
        // con la forma del JSON del control (p. ej. '{"id":"') lo deja tapado sin poder leerse: entonces el aviso va aparte.
        internal static string? ConAvisoEnElControl(string control, string aviso)
        {
            ControlComando? leido;
            try
            {
                leido = JsonSerializer.Deserialize(control, TipoControl);
            }
            catch (JsonException ex)
            {
                DepuracionInterna.Escribir($"el control no se lee ({ex.GetType().Name}): el aviso de la marca va aparte");
                return null;
            }

            return leido is not null && JsonSerializer.Serialize(leido, TipoControl) == control
                ? JsonSerializer.Serialize(leido with { Aviso = Unir(leido.Aviso, aviso) }, TipoControl)
                : null;
        }

        private ResultadoComando Resultado(Peticion peticion, long desdeByte)
        {
            // Se lee el estado antes que la salida: si ya era final, la salida está completa.
            EstadoPeticionEnum estado = peticion.Estado;
            opciones.EstadoLeidoPrueba?.Invoke(peticion);
            TimeSpan? tiempoSinSalida = peticion.TiempoSinSalida;
            // Lo dado solo lo mueve una página pedida desde lo dado o antes (sin desdeByte, o con uno que no pasa de lo dado;
            // ssh_exec y ssh_cancel piden desde 0). Una pedida más adelante (un salto con desdeByte, más allá del final o dentro
            // de lo que se retiene por si es el principio de un secreto) no lo mueve, dé lo que dé: lo de en medio aún no lo dio
            // ninguna respuesta. Si lo movía, la respuesta siguiente sin desdeByte empezaba detrás de un secreto a medias que esa
            // página no veía (con más de MiradaSecuencias de secuencias en medio) y daba su final. Se mira lo pedido, antes de
            // leer, y no dónde empieza la página: tras un descarte del búfer, la pedida desde lo dado empieza más allá
            // (PaginadorSalida), y tiene que moverlo, o cada ssh_output sin desdeByte repetiría la misma página.
            bool isDesdeLoDado = desdeByte <= peticion.SiguienteSinDar;
            PaginaSalida pagina = PaginadorSalida.Leer(peticion.Salida, desdeByte, opciones.MaxBytesPorRespuesta, estado.IsFinal(), isComoTerminal: true);
            if (isDesdeLoDado)
                peticion.AnotarDado(pagina.Siguiente);

            // El aviso de las líneas tecleadas descartadas sale una sola vez: en el final de este comando o, si nadie lo ha leído
            // aún (p. ej. se lanzó con esperarSegundos=0 y después otro ssh_exec), en la primera respuesta de un comando
            // posterior del mismo shell, aunque en medio haya herramientas de archivo o ssh_set_cwd (Peticion.TryTomarAvisoTecleado).
            // Dados los avisos de las enlazadas, el enlace se suelta: no se retienen ni se vuelven a recorrer.
            string? avisoFinal = estado.IsFinal() ? AvisoConTecleado(peticion) : peticion.AvisoSegun(estado);
            Peticion? anterior = peticion.AnteriorConTecleadoDescartado;
            avisoFinal = Unir(avisoFinal, AvisosTecleadoDeAnteriores(anterior));
            if (anterior is not null)
                peticion.SoltarAnteriorConTecleadoDescartado(anterior);
            avisoFinal = Unir(avisoFinal, DescribirAvisosOmitidos(peticion.AvisosTecleadoOmitidos));

            // El comando, con la sesión para citarlo (Peticion.SesionParaCitar): el aviso puede citar un archivo suyo.
            SecretosSesion? sesionParaCitar = peticion.SesionParaCitar();
            string? avisoAntipatron = peticion.Transferencia is null ? DetectarAvisoAntipatron(Peticion.CitarEnJson(peticion.Comando, sesionParaCitar)) : null;
            if (avisoAntipatron is not null)
                avisoFinal = Unir(avisoFinal, avisoAntipatron);

            ResultadoComando resultado = new(
                peticion.IdTexto,
                peticion.Destino.Clave,
                estado,
                Codigo(peticion, estado),
                pagina.Texto,
                pagina.Desde,
                pagina.Siguiente,
                pagina.HasMas,
                pagina.HasDatosDescartados,
                Math.Round(peticion.TiempoEjecucion.TotalSeconds, 1),
                tiempoSinSalida is { } sinSalida ? Math.Round(sinSalida.TotalSeconds, 1) : null,
                avisoFinal);
            // El aviso de la marca de los secretos tapados lo pone la frontera (FiltroTapado), en el aviso de este control.
            return peticion.InformeParaCitar() is { } informe ? ConSalidaGuardada(resultado, peticion, informe, estado) : resultado;
        }

        // Cuándo se borra el archivo de guardarSalida (SesionShell: los directorios de todos los shells de la sesión).
        // Lo que se dice de un archivo de guardarSalida cuyo shell ya mandó borrar ssh_reset_shell o ssh_disconnect.
        internal const string AvisoBorradoGuardadoPedido = "mandó borrarla después con las demás salidas guardadas de su shell (si no se pudo borrar, lo dice la respuesta de ssh_disconnect, o la del ssh_reset_shell siguiente si fue un reset)";

        internal const string ReglaBorradoGuardado = "Se borra con ssh_reset_shell, ssh_disconnect o al cerrarse la sesión (al cerrarse native_ssh, solo si el servidor responde a tiempo: si no, lo barre otro shell que use guardarSalida pasadas 24 h); un shell nuevo que se abra solo (tras un plazo agotado, una cancelación o una caída del shell) no lo borra.";

        // ssh_exec con guardarSalida (SalidaGuardada): el control lleva el archivo, sus líneas y sus bytes, y el bloque de salida
        // sus primeras líneas en lugar de la salida. Lo que el comando escribió directamente en el terminal (no está en el
        // archivo: la petición de contraseña de sudo, un programa que escribe en /dev/tty) va detrás, separado. Las marcas del
        // envoltorio nunca están en la salida (FiltroMarcasGuardado). La vista previa la leyó la sesión por un canal exec al
        // terminar el comando, y no la hay si a esta petición se le envió un secreto corto con ssh_input (el archivo no pasa por
        // el enmascarado de la salida); los de la sesión se tapan en ella al componerla.
        // La ruta del archivo la da el envoltorio en el servidor (la marca A): sale como las demás rutas del servidor en los textos
        // (RutaVisible); el campo 'archivo' del control la lleva tal cual (JSON).
        private static ResultadoComando ConSalidaGuardada(ResultadoComando resultado, Peticion peticion, InformeGuardado informe, EstadoPeticionEnum estado)
        {
            string terminal = resultado.Salida;
            string? aviso;
            string vista = string.Empty;
            if (informe.Error is not null)
                aviso = null;
            else if (informe.IsTerminado && (informe.Lineas is null || informe.Bytes is null))
                aviso = $"El comando terminó, pero su archivo {RutaVisible(informe.Archivo ?? string.Empty)} ya no estaba al contar sus líneas y sus bytes: lo borró o lo movió el propio comando u otro proceso, o lo borró el barrido de restos antiguos (sin cambios en 24 h) de otra sesión de native_ssh. No hay recuento ni vista previa.";
            else if (informe.IsTerminado)
            {
                bool isSecreto = peticion.Salida.HasSecretos;
                // Compuesta ya al leerla, con los secretos de la sesión tapados (SesionShell.LeerVistaPreviaAsync).
                vista = isSecreto ? string.Empty : informe.VistaPrevia ?? string.Empty;
                long lineas = informe.Lineas ?? 0;
                // La vista previa va en el bloque de la salida con un rótulo delante (6d): sin él se confundía con la salida
                // completa o con el aviso. El JSON de control no cambia.
                if (vista.Length > 0)
                    vista = RotuloVistaPrevia(lineas) + "\n" + vista;
                bool isSinVista = isSecreto || (lineas > 0 && informe.VistaPrevia is null);
                string cuenta = $"{lineas} líneas, {informe.Bytes} bytes; aquí solo {(isSinVista ? "el control" : $"sus {Math.Min(lineas, SalidaGuardada.LineasVistaPrevia)} primeras líneas")}";
                // Con el borrado de su shell ya mandado (ssh_reset_shell o ssh_disconnect, también si terminó a la vez), no se
                // anuncia para leerlo un archivo que ya no estará.
                // Sin sitio donde se guarda, lo que el comando siguió escribiendo se perdió: no se da por completa.
                string completa = informe.IsSinEspacio ? string.Empty : " completa";
                string cortada = informe.IsSinEspacio ? " PUEDE ESTAR CORTADA: al acabar el comando no quedaba espacio en el disco donde se guarda, y lo que no cupo se perdió. No la des por completa: repite el comando acotando su salida, o cuando haya sitio." : string.Empty;
                aviso = peticion.IsBorradoGuardadoPedido
                    ? $"La salida{completa} se guardó en {RutaVisible(informe.Archivo ?? string.Empty)} ({cuenta}), pero ssh_reset_shell o ssh_disconnect {AvisoBorradoGuardadoPedido}.{cortada}"
                    : $"Salida{completa} guardada en {RutaVisible(informe.Archivo ?? string.Empty)} ({cuenta}).{cortada} Léela por tramos con ssh_read_file (lineaInicio/lineaFin) o busca en ella con ssh_search (ruta = el archivo, o su directorio para buscar en todas las salidas guardadas de este shell); NO la vuelques entera con cat. {ReglaBorradoGuardado} Ese directorio es de native_ssh: no lo borres a mano mientras la sesión siga abierta.";
                if (isSecreto)
                    aviso += " Sin vista previa: se envió un secreto con ssh_input y el archivo no pasa por el enmascarado (tiene lo que imprimió el programa).";
                else if (isSinVista)
                    aviso += $" Sin vista previa: no se pudo leer el principio del archivo ({informe.MotivoSinVistaPrevia ?? "motivo desconocido"}).";
            }
            else if (!estado.IsFinal())
                aviso = informe.Archivo is { } archivo
                    ? $"Sigue en ejecución y su salida se está guardando en {RutaVisible(archivo)}: cuando termine, ssh_output (con este id) da sus líneas, sus bytes y sus primeras líneas. Mientras tanto, el bloque de salida solo lleva lo que el comando escribe directamente en el terminal (p. ej. la petición de contraseña de sudo). {ReglaBorradoGuardado}"
                    : "Su salida irá a un archivo del servidor (guardarSalida), pero el comando aún no ha empezado: ssh_output (con este id) dará la ruta.";
            else
                aviso = informe.Archivo is not { } archivo ? null
                    : peticion.IsBorradoGuardadoPedido
                    ? $"El comando no terminó normalmente (estado {estado}): su salida hasta entonces fue a {RutaVisible(archivo)}, sin recuento de líneas ni vista previa, pero ssh_reset_shell o ssh_disconnect {AvisoBorradoGuardadoPedido}."
                    : estado == EstadoPeticionEnum.Cancelado
                    ? $"El comando no terminó normalmente (estado {estado}): lo que escribió hasta entonces está en {RutaVisible(archivo)}, sin recuento de líneas ni vista previa (si lo canceló ssh_reset_shell o ssh_disconnect, ya se borró con su directorio); léelo con ssh_read_file. {ReglaBorradoGuardado}"
                    : $"El comando no terminó normalmente (estado {estado}): lo que escribió hasta entonces está en {RutaVisible(archivo)}, sin recuento de líneas ni vista previa; léelo con ssh_read_file. {ReglaBorradoGuardado}";

            string salida = terminal.Length == 0 ? vista
                : vista.Length == 0 ? terminal
                : $"{vista}{(vista.EndsWith('\n') ? "" : "\n")}--- escrito directamente en el terminal (no está en el archivo) ---\n{terminal}";
            return resultado with
            {
                Salida = salida,
                // Primero lo de guardarSalida (la ruta y cómo leerla) y después lo demás (sugerencias de rendimiento incluidas): con
                // varios avisos, la ruta quedaba al final de cientos de caracteres (RC8).
                Aviso = Unir(aviso, resultado.Aviso),
                Archivo = informe.Archivo,
                Lineas = informe.Lineas,
                Bytes = informe.Bytes
            };
        }

        // Primera línea del bloque de la salida con guardarSalida, delante de la vista previa (que nunca está vacía aquí).
        internal static string RotuloVistaPrevia(long lineas) => lineas <= SalidaGuardada.LineasVistaPrevia
            ? (lineas == 1 ? "[vista previa: la única línea de la salida; también está en el archivo]" : $"[vista previa: las {lineas} líneas de la salida; también están en el archivo]")
            : $"[vista previa: {SalidaGuardada.LineasVistaPrevia} primeras líneas de {lineas}; el resto, en el archivo]";

        private static string? Unir(string? primero, string? segundo) =>
            primero is null ? segundo : segundo is null ? primero : $"{primero} {segundo}";

        // El código va con el estado ya leído, como el aviso (Peticion.AvisoSegun): si la petición termina entre las dos lecturas,
        // la respuesta no junta «Ejecutando» con el 130 del final. El código se escribe antes que el estado: con uno final, está.
        private static int? Codigo(Peticion peticion, EstadoPeticionEnum estado) => estado.IsFinal() ? peticion.CodigoSalida : null;

        // Descripción de una petición interna de una herramienta (Peticion.Descripcion): «[herramienta] ruta» y, si la llamada
        // hace varias, la fase. Nunca el script ni el contenido.
        private static string DescribirHerramienta(string herramienta, string ruta, string? fase = null) =>
            fase is null ? $"[{herramienta}] {RutaVisible(ruta)}" : $"[{herramienta}] {RutaVisible(ruta)} ({fase})";

        // Solo para pruebas: se llama con la descripción ya leída, antes de taparla, para colocar ahí el cierre de su sesión (un
        // ssh_disconnect que sella y libera entre la lectura y el tapado, que en producción solo llega por una carrera).
        internal static Action<string>? AntesDeTaparDescripcionPrueba { get; set; }

        // Sin partir un par sustituto (un carácter fuera del plano básico): medio par no es texto válido. Ni la marca de un
        // secreto tapado. La descripción de una herramienta lleva su ruta, que puede venir del servidor ($HOME, pwd -P) y se
        // compuso antes de que la sesión conociera un secreto (RutaVisible la tapó con los de entonces): se tapa entera con los
        // de su sesión ('secretos', la de la petición) antes de recortarla. Antes se recortaba sin taparla y el principio del
        // secreto salía en claro.
        // La descripción de una petición, recortada: la sellada tal cual (sin buscar en su sesión ya liberada), la que no, tapada
        // con su sesión (Peticion.DescripcionParaCitar).
        private static string RecortarDescripcion(Peticion peticion)
        {
            (string descripcion, SecretosSesion? sesion) = peticion.DescripcionParaCitar();
            return Recortar(descripcion, sesion);
        }

        private static string Recortar(string comando, SecretosSesion? secretos)
        {
            AntesDeTaparDescripcionPrueba?.Invoke(comando);
            string linea = FiltroTapado.TaparCon(comando, secretos).ReplaceLineEndings(" ");
            if (linea.Length <= MaxCaracteresComando)
                return linea;

            int corte = MaxCaracteresComando - 1;
            if (char.IsHighSurrogate(linea[corte - 1]))
                corte--;
            return string.Concat(linea.AsSpan(0, TapadoSecretos.CorteDelTexto(linea, corte, isAlFinal: false)), "…");
        }

        // consecuencia: lo que no llegó a pasar si la operación no termina (p. ej. "No se ha modificado ..."), para el error.
        // 'consecuencia' se calcula con la petición ya cancelada (si seguía en la cola, ya no se ejecutará).
        // descripcion y grupo: lo que ssh_status muestra de la petición y la llamada a la que pertenece (Peticion.Descripcion).
        // herramientaEscritura: la sesión comprueba con la dirección de su conexión que el destino no es de solo lectura antes de
        // abrir el shell y de enviar la petición (Peticion.IsRechazadaSoloLectura si lo es; quien llama lo mira).
        // instantanea: el directorio de trabajo de
        // cuando empezó la llamada (Peticion.Instantanea). Va en la sesión de la llamada: si se cerró o el destino ya lleva a
        // otra, la petición se rechaza sin enviarla (Peticion.IsRechazadaOtraSesion; quien llama lo mira).
        // script: el de la herramienta, con sus argumentos y sus datos (ScriptHerramienta.Crear); comando es entonces su script.
        // Si no llega a crearse la petición, sus bytes se ponen a cero aquí (si no, lo hace la petición al enviarla o al terminar).
        // peticionCreada: recibe la petición en cuanto existe, para quien tiene que soltar su salida también cuando esta espera
        // lanza (la lectura previa de ssh_replace_file_content).
        // isUltimoPaso: la última orden por el shell de la llamada (GestorSesiones: desde que entra en la cola, lo que llegó
        // detrás con el mismo texto de destino puede entrar).
        private async Task<Peticion> EjecutarHerramientaAsync(SesionDeLlamada llamada, string comando, string herramienta, string descripcion, Guid grupo, int timeoutSegundos, Func<Peticion, string>? consecuencia, CancellationToken cancellationToken, string? herramientaEscritura = null, InstantaneaDirectorio? instantanea = null, bool isDirectorioLibre = false, bool isSoloApertura = false, ScriptHerramienta? script = null, StrongBox<Peticion?>? peticionCreada = null, bool isUltimoPaso = false)
        {
            TimeSpan timeout = TimeoutForzado ?? TimeSpan.FromSeconds(timeoutSegundos);
            Peticion peticion;
            try
            {
                peticion = gestor.Ejecutar(llamada, script?.Script ?? comando, timeout, herramienta: herramienta, herramientaEscritura: herramientaEscritura, descripcion: descripcion, grupo: grupo, instantanea: instantanea, isDirectorioLibre: isDirectorioLibre, isSoloApertura: isSoloApertura, script: script, isUltimoPaso: isUltimoPaso);
            }
            catch
            {
                script?.Borrar();
                throw;
            }

            peticionCreada?.Value = peticion;
            bool isSinTerminar = false;
            OperationCanceledException? cancelacion = null;
            try
            {
                await peticion.Finalizacion.WaitAsync(timeout + opciones.EsperaTrasCtrlC + MargenEsperaHerramienta, RelojPlazosPrueba, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                // Sigue encolada o el shell no respondió al Ctrl+C: se cancela para no bloquear la cola. El estado y la
                // consecuencia se leen con la petición ya terminada (como EjecutarEscrituraEnShellAsync): leídos antes, el error
                // decía «Encolado» y ssh_status «TiempoAgotado», o que el comando pudo enviarse cuando aún no se sabía.
                DepuracionInterna.Escribir($"{herramienta} {peticion.IdTexto} sin terminar tras {timeout} (estado {peticion.Estado}): {ex.GetType().Name}: {ex.Message}");
                isSinTerminar = true;
            }
            catch (OperationCanceledException ex)
            {
                // Lo mismo al cancelarla quien llama: mientras se abre el shell la petición sigue en ejecución hasta que la sesión
                // la termina, y solo entonces se sabe si el comando llegó a enviarse (IsInterrumpidaSinEnviar).
                DepuracionInterna.Escribir($"{herramienta} {peticion.IdTexto} cancelada: {ex.GetType().Name}: {ex.Message}");
                cancelacion = ex;
            }

            if (isSinTerminar || cancelacion is not null)
            {
                _ = peticion.SolicitarCancelacion(isSinTerminar ? timeout : null);
                await EsperarFinalizacionAsync(peticion).ConfigureAwait(false);
            }

            if (TrasFinalizarHerramientaPrueba is { } trasFinalizar)
                await trasFinalizar(peticion).ConfigureAwait(false);

            // Un final que no es TiempoAgotado ni Cancelado (como terminan una petición el plazo y la cancelación) es una causa
            // propia y precede a los dos: cada llamador la despacha sobre la petición devuelta (como EjecutarEscrituraEnShellAsync).
            // Así, un shell perdido (otro leía de su terminal) y un error, también con el comando ya enviado: antes, un error solo
            // contaba sin enviarlo (solo lectura, otra sesión, clave del host, plazo de conexión), y con él enviado la respuesta
            // decía que venció el plazo o que se canceló, sin la causa ni qué hacer. El descarte de la sesión y el rechazo del shell
            // antes de ejecutarlo lo son con cualquier estado. Completada precede al plazo, pero no a la cancelación de quien llama.
            EstadoPeticionEnum estado = peticion.Estado;
            bool isFinalPropio = (estado == EstadoPeticionEnum.Completado && cancelacion is null)
                || estado is EstadoPeticionEnum.ShellPerdido or EstadoPeticionEnum.Error
                || IsNoEnviadaPorDescarte(peticion)
                || peticion.IsNoEjecutada;
            if ((!isSinTerminar && cancelacion is null) || isFinalPropio)
                return peticion;

            if (cancelacion is not null)
            {
                // Sin consecuencia, la misma cancelación, con su pila (como el 'throw;' de antes).
                if (consecuencia is null)
                    ExceptionDispatchInfo.Throw(cancelacion);
                throw new OperationCanceledException($"Se canceló la operación (petición {peticion.IdTexto}). {consecuencia(peticion)}", cancelacion, cancellationToken);
            }

            throw new NativeSshException($"La operación no terminó en {timeout.TotalSeconds:0} s (estado: {estado}); se ha cancelado la petición {peticion.IdTexto}.{(consecuencia is null ? string.Empty : " " + consecuencia(peticion))}");
        }

        // Solo para pruebas: se llama con la petición de una herramienta ya terminada y antes de que la herramienta mire cómo
        // terminó (EjecutarHerramientaAsync, EjecutarEscrituraAsync), para colocar ahí lo que en producción solo coincide por una
        // carrera (un ssh_disconnect que descarta su sesión después de que la petición terminara por otra causa).
        internal Func<Peticion, Task>? TrasFinalizarHerramientaPrueba { get; init; }

        internal const string CausaStderrCortado = "El ~/.bashrc (o el perfil del shell de login) corta o tira la salida de errores de los comandos sin terminal: solo llegó un trozo de la marca de native_ssh y no se pudo leer la causa del fallo.";

        // El stderr del script sin espacios a los lados, o la causa real si llegó cortado por el perfil y no queda ningún error: el
        // trozo de la marca que deja un perfil como 'exec 2> >(head -c 20 >&2)' ya lo quitó SesionShell, que conoce el nonce de
        // la llamada (ResultadoCanalExec.IsErroresCortados). Antes se buscaba aquí sin el nonce y
        // se escapaban los trozos de 1 y 2 caracteres y los que iban detrás de un error real.
        // Los secretos de ssh_input de la sesión (secretos), tapados en bytes: el stderr acaba en el error de la herramienta.
        // Todo llamador los da. Si a stderr pudo faltarle el final (ResultadoCanalExec.IsErroresIncompletos), lo que queda al
        // final puede ser el principio de un secreto, que no es el secreto entero y nadie más reconocería: se quita con el corte
        // sin trozo (TapadoSecretos.CorteSinTrozo, que no le quita el final a una aparición entera), y quien lo cite pone detrás
        // la marca « […]» (ErroresCanal), que es lo único que dice que puede faltar el final.
        internal static ErroresCanal DepurarErrores(ResultadoCanalExec resultado, SecretosSesion? secretos)
        {
            ReadOnlySpan<byte> bytes = resultado.Errores.Span;
            if (resultado.IsErroresIncompletos)
                bytes = bytes.TrimEnd(" \t\r\n"u8);

            string errores = TapadoSecretos.ATextoSinTrozo(bytes, bytes.Length, resultado.IsErroresIncompletos, secretos).Trim();
            return errores.Length == 0 && resultado.IsErroresCortados ? new ErroresCanal(CausaStderrCortado, false) : new ErroresCanal(errores, resultado.IsErroresIncompletos);
        }

        // El stderr de un canal exec, depurado para citarlo (DepurarErrores): el texto del servidor y si pudo faltarle el final
        // (ResultadoCanalExec.IsErroresIncompletos). La marca « […]» que lo dice es de native_ssh: no va dentro de Texto, que es
        // lo que se compara, se analiza, se escapa y se acota, sino detrás de lo que se cite de él (Marca). Así ni el escape ni
        // el acotado la tocan, nada de lo que analiza el stderr la ve, y un servidor no la puede falsificar: un stderr entero que
        // termina en « […]» es Texto y se escapa como tal.
        internal readonly record struct ErroresCanal(string Texto, bool IsPuedeFaltarFinal)
        {
            internal const string MarcaFinal = " […]";

            // La marca, si pudo faltarle el final y hay algo que citar; vacía si no.
            public string Marca => IsPuedeFaltarFinal && Texto.Length > 0 ? MarcaFinal : string.Empty;

            // La cita del stderr en un error, la única: el texto (que ya llega tapado de DepurarErrores) escapado como el demás
            // texto del servidor en los errores (EscaparTextoServidor) y, detrás y fuera del escape, la marca de native_ssh.
            public string Citado => EscaparTextoServidor(Texto) + Marca;
        }

        // IsUtf8Valido: stdout era UTF-8 válido (si no, Salida lleva U+FFFD en lugar de los bytes inválidos). Errores: el texto
        // de stderr, sin la marca de native_ssh; IsErroresIncompletos: si pudo faltarle el final (Stderr, con su marca).
        internal readonly record struct SalidaLectura(int Codigo, string Salida, string Errores, bool IsUtf8Valido = true, bool IsErroresIncompletos = false)
        {
            public ErroresCanal Stderr => new(Errores, IsErroresIncompletos);

            // Mensaje de error: stderr del script ("Error: ..."), citado como todo stderr en un error (ErroresCanal.Citado:
            // escapado, con la marca si pudo faltarle el final), o el código. Nunca stdout: puede ser contenido del archivo, y el
            // mensaje de error de una herramienta también va al log.
            public string Error(string contexto) =>
                !string.IsNullOrWhiteSpace(Errores) ? new ErroresCanal(Errores.Trim(), IsErroresIncompletos).Citado : $"{contexto} (código {Codigo}).";
        }

        // Herramientas de solo lectura: canal exec sobre la conexión de la sesión, sin cola, sin PTY ni limpieza ANSI
        // (la salida llega tal cual, \r incluidos). Salida por encima del tope o sin código = error, nunca parcial.
        // rutaPedida: la ruta de la herramienta; si es relativa, antes se espera a los ssh_set_cwd en curso del destino.
        // marca: la que el script escribe siempre en stdout (MarcaLectura); sin ella es un error, salvo si el script dio el
        // suyo (código distinto de 0 con stderr). Salida es solo el resultado, sin la marca. Sin marca (null), ssh_stat, que
        // comprueba las suyas por ruta.
        // escritura: el script puede escribir en el servidor (ssh_logs con podman): antes de abrir el canal se comprueba con la
        // dirección de la conexión que el destino no es de solo lectura (ConexionSoloLecturaException si lo es, sin enviar nada).
        // En la sesión de la llamada: si, tras la espera, se cerró o el destino ya lleva a otra, error sin enviar nada.
        // isDirectorioExigido (por defecto, si rutaPedida es relativa): si el directorio de trabajo ya no existe o no se puede
        // atravesar, no se ejecuta (la ruta relativa iría contra $HOME) y el error lo dice.
        // instantanea: quien llama ya esperó a los ssh_set_cwd y tomó la instantánea del directorio, y el canal entra en el de
        // ella (no en el que haya al abrirlo), sin volver a esperar.
        // isTaparSalida: la salida va tal cual a la respuesta (ssh_read_file), y los secretos de ssh_input de la sesión se tapan ya
        // al pasarla a texto; las demás la interpretan antes (un secreto de 4 bytes aparece por casualidad en un tamaño o un
        // nombre) y lo que de ella llega al modelo lo tapa el filtro de las llamadas (FiltroTapado). El stderr, siempre.
        private async Task<SalidaLectura> EjecutarLecturaAsync(SesionDeLlamada llamada, string script, int timeoutSegundos, string consejo, string rutaPedida, MarcaLectura? marca, CancellationToken cancellationToken, EscrituraPedida? escritura = null, bool? isDirectorioExigido = null, InstantaneaDirectorio? instantanea = null, bool isTaparSalida = false)
        {
            TimeSpan timeout = TimeoutForzado ?? TimeSpan.FromSeconds(timeoutSegundos);
            if (instantanea is null)
                _ = await EsperarCambiosDirectorioAsync(llamada, rutaPedida, timeout, cancellationToken).ConfigureAwait(false);
            long inicio = Stopwatch.GetTimestamp();
            ResultadoCanalExec resultado;
            if (escritura is { } pedida && isDirectorioExigido != true && instantanea is null)
            {
                gestor.ExigirVigente(llamada);
                resultado = await llamada.Sesion.EjecutarExecConEscrituraAsync(script, timeout, pedida, cancellationToken).ConfigureAwait(false);
            }
            else
                resultado = await gestor.EjecutarExecAsync(llamada, script, timeout, cancellationToken, isDirectorioExigido ?? !IsIndependienteDelDirectorio(rutaPedida), instantanea, escritura).ConfigureAwait(false);
            TimeSpan transcurrido = Stopwatch.GetElapsedTime(inicio);
            // Los bytes del canal solo sirven hasta aquí: de ellos sale el texto de la respuesta (o el error), y quedan a cero.
            // Lo que no llega a la respuesta (lo de delante de la marca, la salida de una lectura que falló o venció) no se queda
            // en memoria hasta que el recolector lo pise.
            try
            {
                if (resultado.HasExcedidoTope)
                    throw new NativeSshException($"La salida superó el máximo de {opciones.MaxBytesSalidaPorPeticion} bytes por petición; no se devuelve contenido parcial. {consejo}");

                ErroresCanal errores = DepurarErrores(resultado, llamada.Sesion.Secretos);
                int codigo = resultado.CodigoSalida switch
                {
                    null => throw new NativeSshException(resultado.SenalSalida is { Length: > 0 } senal
                        ? $"La operación terminó por la señal {CitarTextoCortoServidor(senal, llamada.Sesion.Secretos)} sin código de salida."
                        : "La operación terminó sin código de salida (¿se cerró el canal?)."),
                    int valor when IsTiempoAgotadoRemoto(valor, transcurrido, timeout) => throw new NativeSshException($"La operación no terminó en {timeout.TotalSeconds:0.#} s (tiempo agotado); se detuvo en el servidor."),
                    int valor when valor is CodigoTimeoutRemotoKill or CodigoTimeoutRemotoTerm => throw new NativeSshException(DescribirMuertePorSenal(valor, transcurrido, timeout, errores.Texto)),
                    int valor => valor
                };
                ReadOnlySpan<byte> salida = resultado.Salida.Span;
                if (marca is { } esperada)
                    if (esperada.TryRecortar(salida, out Range tramo))
                        salida = salida[tramo];
                    else if (codigo == 0 || string.IsNullOrWhiteSpace(errores.Texto))
                        throw new NativeSshException(DescribirLecturaSinMarca(codigo));

                string texto;
                texto = isTaparSalida ? TapadoSecretos.ATexto(salida, llamada.Sesion.Secretos, out _) : Encoding.UTF8.GetString(salida);
                return new SalidaLectura(codigo, texto, errores.Texto, Utf8.IsValid(salida), errores.IsPuedeFaltarFinal);
            }
            finally
            {
                resultado.Borrar();
            }
        }

        // El comando no llegó al shell: la sesión finaliza la petición en Error sin haberlo escrito en el canal
        // (Peticion.IsComandoEnviado) cuando falla la conexión o la apertura e inicialización del shell (en un servidor sin
        // bash, con el aviso de RespuestaSinBash, que ya dice que no se ejecutó nada y que ninguna herramienta funcionará),
        // cuando la sesión ya está cerrada o con un error interno antes de enviarlo. Entonces no se ejecutó nada y el error no
        // da el id de la petición ni remite a ssh_stat o ssh_read_file (no hay nada que comprobar; sin bash, tampoco
        // funcionan). Es el único sitio que lo decide para ExigirCompletada, EjecutarEscrituraAsync y ConsecuenciaCwd (estas
        // dos añaden IsInterrumpidaSinEnviar). El estado se lee antes que la señal, que la sesión marca antes de finalizarla.
        internal static bool IsNoEnviadaAlShell(Peticion peticion) =>
            peticion.Estado == EstadoPeticionEnum.Error && !peticion.IsComandoEnviado;

        // La petición terminó sin enviarse PORQUE un ssh_disconnect descartó su sesión, que no llegó a conectarse
        // (Peticion.IsTerminadaPorDescarte, decidido al terminar: SesionShell.FinalizarSinEnviarAlCerrar y el rechazo al encolar):
        // el error es el de la sesión descartada solo, sin el genérico de lo no enviado (NoEnviadaAlShell), cuyas causas (no se
        // pudo abrir la conexión…) no pasaron. Va antes que cualquier otro desenlace de la petición. Antes se miraba la sesión al
        // componer el error: una petición que ya había terminado por otra causa (la conexión falló, la clave del host, ssh_cancel,
        // vaciarCola) salía como descartada si un ssh_disconnect la descartaba después, y el aviso de la clave del host no llegaba.
        private static bool IsNoEnviadaPorDescarte(Peticion peticion) => peticion.IsTerminadaPorDescarte;

        private static NativeSshException ErrorDescartada(Peticion peticion) => new(SesionShell.MensajeDescartadaSinConectar(peticion.Destino.Clave), new OtraSesionException());

        private const string NoEnviadaAlShell = "el comando no llegó a ejecutarse (no se envió al shell de ssh_exec: no se pudo abrir —conexión, inicio de sesión o inicialización— o la sesión ya estaba cerrada).";

        // Con la petición terminada por un fallo interno de native_ssh antes de enviarla (Peticion.IsErrorInterno), la apertura y
        // el cierre del shell no tuvieron nada que ver: se dice lo que pasó, y el «Error interno: …» de su aviso, que va detrás,
        // dice cuál fue.
        private const string NoEnviadaPorErrorInterno = "el comando no llegó a ejecutarse (no se envió al shell de ssh_exec: lo paró antes un fallo interno de native_ssh, el «Error interno» que sigue).";

        private static string DescribirNoEnviada(Peticion peticion) => peticion.IsErrorInterno ? NoEnviadaPorErrorInterno : NoEnviadaAlShell;

        // La sesión finaliza la petición (TiempoAgotado tras el Ctrl+C, Cancelado al cerrarse la sesión, ShellPerdido) antes de
        // que venza la espera de EjecutarHerramientaAsync: el error lleva también el id (el de ssh_status) y, con isConSalida, lo
        // que escribió el script (sin las líneas de sus marcadores), ya que ssh_output no da la salida de una petición interna.
        // isConSalida=false en la lectura previa de ssh_replace_file_content: su salida es el archivo en base64 (si termina con
        // un código distinto de 0, el error lo da MensajeErrorLecturaReplace).
        // 'consecuencia' solo se calcula si la petición no se completó.
        // Si la petición terminó sin enviarse porque un ssh_disconnect descartó su sesión (IsNoEnviadaPorDescarte), el texto de la
        // sesión descartada (SesionShell.MensajeDescartadaSinConectar); si terminó por otra causa, esa.
        private void ExigirCompletada(Peticion peticion, Func<Peticion, string>? consecuencia = null, bool isConSalida = true)
        {
            if (IsNoEnviadaPorDescarte(peticion))
                throw ErrorDescartada(peticion);

            if (IsNoEnviadaAlShell(peticion))
                throw new NativeSshException($"La operación no se hizo: {DescribirNoEnviada(peticion)} {peticion.Aviso}{(consecuencia is null ? string.Empty : " " + consecuencia(peticion))}");

            EstadoPeticionEnum estado = peticion.Estado;
            if (estado != EstadoPeticionEnum.Completado)
                throw new NativeSshException($"La operación no se completó (estado: {estado}; petición {peticion.IdTexto}).{(AvisoConTecleado(peticion) is { Length: > 0 } aviso ? " " + aviso : string.Empty)}{(consecuencia is null ? string.Empty : " " + consecuencia(peticion))}{(isConSalida ? SalidaSinMarcadores(peticion) : string.Empty)}");
        }

        // La salida de una petición interna de ssh_set_cwd para su error, sin las líneas de los marcadores del script; vacía si
        // no escribió nada más.
        private string SalidaSinMarcadores(Peticion peticion)
        {
            StringBuilder texto = new();
            string salida = ReconstruirSalida(peticion, out _);
            foreach (string linea in salida.Split('\n'))
                if (!linea.Contains("__NS_", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(linea))
                    _ = texto.Append(texto.Length == 0 ? string.Empty : "\n").Append(linea.TrimEnd());

            return texto.Length == 0 ? string.Empty : InformeEscritura.DescribirSalidaDelScript(texto.ToString());
        }

        private static async Task EsperarAsync(Task tarea, int segundos, CancellationToken cancellationToken)
        {
            int acotados = Math.Clamp(segundos, 0, MaxSegundosEspera);
            try
            {
                if (acotados > 0 && !tarea.IsCompleted)
                    await tarea.WaitAsync(TimeSpan.FromSeconds(acotados), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                // Flujo normal: sigue en ejecución; se devuelve el estado parcial.
                DepuracionInterna.Escribir($"sigue en ejecución tras {acotados} s: {ex.GetType().Name}: {ex.Message}");
            }

            // Una llamada cancelada no compone su respuesta: el SDK no la enviaría, y lo que llevara contaría como dado
            // (Peticion.AnotarDado), con un hueco delante de la siguiente. Antes, sin espera o con la tarea ya terminada, no se
            // miraba el token.
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
}
