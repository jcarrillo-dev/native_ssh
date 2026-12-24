using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Transporte;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        // Tope de rutas de ssh_stat con 'rutas'.
        internal const int MaxRutasStat = 50;

        [McpServerTool(Name = "ssh_stat", ReadOnly = true, Idempotent = true)]
        [Description("Va por un canal exec propio, no por el shell de ssh_exec: no espera a sus comandos y funciona aunque el login de ese shell falle, salvo que ~/.bashrc, que bash ejecuta también en los comandos sin terminal, los termine, les cierre o mezcle las salidas o escriba en su salida mientras corren o después de ellos (entonces da un error que lo dice) o se quede esperando en ellos (un 'read', un 'sleep': entonces se agota su plazo). Devuelve metadatos de un archivo o carpeta en formato estructurado (existe, tipo, tamaño en bytes, tamaño legible, permisos en octal, ultimaModificacion —fecha y hora de la última modificación—, propietario, grupo y, si es un enlace simbólico, destinoEnlace) sin seguir el enlace. El tipo es uno de estos valores fijos, iguales en cualquier servidor e idioma: 'archivo regular', 'directorio', 'enlace simbólico', 'fifo', 'socket', 'dispositivo de caracteres', 'dispositivo de bloques' o 'desconocido'. Herramienta canónica para ver permisos, dueño, tamaño, fecha o tipo: úsala en lugar de 'ls -l' o 'stat' por ssh_exec, y solo cuando los necesites: no hace falta antes de ssh_read_file, que ya lee por tramos (800 líneas sin lineaFin) y dice si el archivo no existe. Con 'ruta', una: existe=false solo si la ruta no existe; si algún directorio de la ruta no se puede atravesar, devuelve un error. Con 'rutas', varias de una vez (hasta 50, en una sola llamada): responde {\"entradas\": [...]}, una entrada por ruta en el orden pedido, con los mismos campos; la de una ruta que falla lleva 'error' (y no existe) sin que fallen las demás. Pasa 'ruta' o 'rutas', no las dos.")]
        public async Task<CallToolResult> ConsultarMetadatosHerramientaAsync(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            [Description("Ruta del archivo o carpeta a inspeccionar (absoluta o relativa al directorio de trabajo fijado con ssh_set_cwd, por defecto el directorio de la cuenta en passwd ($HOME); " + DescripcionTilde + "). Para varias, usa 'rutas'.")] string? ruta = null,
            [Description("Varias rutas (de 1 a 50), cada una como 'ruta'. La respuesta trae una entrada por ruta, en este orden, y la de una ruta que falla lleva 'error' sin que fallen las demás. No se combina con 'ruta'.")] string[]? rutas = null,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} ruta={ruta} rutas={(rutas is null ? "-" : string.Join('|', rutas))}");
            if (rutas is null)
                return TextoJson(await ConsultarMetadatosAsync(destino, ruta!, cancellationToken).ConfigureAwait(false), TipoMetadatos);

            if (ruta is not null)
                throw new NativeSshException("Pasa 'ruta' (una) o 'rutas' (varias), no las dos. No se ha enviado nada.");

            if (rutas.Length is 0 or > MaxRutasStat)
                throw new NativeSshException($"'rutas' debe tener entre 1 y {MaxRutasStat} rutas (llegaron {rutas.Length}). No se ha enviado nada.");

            for (int i = 0; i < rutas.Length; i++)
            {
                if (string.IsNullOrEmpty(rutas[i]))
                    throw new NativeSshException($"La ruta {i + 1} de 'rutas' está vacía. No se ha enviado nada.");

                ExigirValorLiteral(rutas[i], $"La ruta {i + 1} de 'rutas'");
            }

            SesionDeLlamada llamada = gestor.Atar(destino);
            string[] expandidas = new string[rutas.Length];
            for (int i = 0; i < rutas.Length; i++)
                expandidas[i] = await ExpandirTildeAsync(llamada, rutas[i], cancellationToken).ConfigureAwait(false);

            return TextoJson(new ResultadoMetadatosVarios(await ConsultarVariosAsync(llamada, expandidas, cancellationToken).ConfigureAwait(false)), TipoMetadatosVarios);
        }

        private static JsonTypeInfo<ResultadoMetadatos> TipoMetadatos => field ??= (JsonTypeInfo<ResultadoMetadatos>)ContextoJsonNativeSsh.OpcionesHerramientas.GetTypeInfo(typeof(ResultadoMetadatos));

        private static JsonTypeInfo<ResultadoMetadatosVarios> TipoMetadatosVarios => field ??= (JsonTypeInfo<ResultadoMetadatosVarios>)ContextoJsonNativeSsh.OpcionesHerramientas.GetTypeInfo(typeof(ResultadoMetadatosVarios));

        // Un resultado como lo serializa el SDK de MCP para una herramienta que devuelve un objeto: un bloque de texto con su
        // JSON (sin structuredContent).
        private static CallToolResult TextoJson<T>(T valor, JsonTypeInfo<T> tipo) => new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(valor, tipo) }] };

        // ssh_stat de una ruta: la misma respuesta de siempre; un error de la ruta es un error de la herramienta.
        internal async Task<ResultadoMetadatos> ConsultarMetadatosAsync(string destino, string ruta, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(ruta))
                throw new NativeSshException("La ruta no puede estar vacía.");

            ExigirValorLiteral(ruta, "La ruta");
            SesionDeLlamada llamada = gestor.Atar(destino);
            ruta = await ExpandirTildeAsync(llamada, ruta, cancellationToken).ConfigureAwait(false);
            ResultadoMetadatos[] una = await ConsultarVariosAsync(llamada, [ruta], cancellationToken).ConfigureAwait(false);
            return una[0].Error is { } error ? throw new NativeSshException(error) : una[0];
        }

        // Script de ssh_stat: la función 'metadatos' de cada ruta (lo que antes era el script entero de una), con su salida y sus
        // errores entre marcas propias de la petición (un id aleatorio: ningún nombre las imita) y su código detrás. Así las
        // rutas van en un solo canal, en el orden pedido, y el error de una no corta las demás.
        internal static string ConstruirComandoMetadatos(ReadOnlySpan<string> rutas, string idMarca)
        {
            StringBuilder llamadas = new();
            for (int i = 0; i < rutas.Length; i++)
                _ = llamadas.Append(CultureInfo.InvariantCulture, $"command printf '{PrefijoMarcaStat}%s_INI_{i}__\\n' {idMarca}; metadatos {Escapar(RutaOperando(rutas[i]))} {Escapar(rutas[i])} 2>&1; c=$?; command printf '\\n{PrefijoMarcaStat}%s_FIN_{i}__ %s\\n' {idMarca} \"$c\"\n");

            return PlantillaBash.Crear($$"""
                (
                {{DefinicionSinAcceso}}
                metadatos() {
                  if [ ! -e "$1" ] && [ ! -L "$1" ]; then
                    sin_acceso "$1" 0 "$2" && return 1
                    echo "NO_EXISTE"
                    return 0
                  fi
                  # El tipo no sale de 'stat' (su texto depende del idioma del servidor y de la implementación): es uno de
                  # unos valores fijos.
                  if [ -L "$1" ]; then tipo='{{TipoEnlace}}'
                  elif [ -d "$1" ]; then tipo=directorio
                  elif [ -f "$1" ]; then tipo='archivo regular'
                  elif [ -p "$1" ]; then tipo=fifo
                  elif [ -S "$1" ]; then tipo=socket
                  elif [ -c "$1" ]; then tipo='dispositivo de caracteres'
                  elif [ -b "$1" ]; then tipo='dispositivo de bloques'
                  else tipo=desconocido
                  fi
                  printf '%s|' "$tipo"
                  {{DeteccionesServidor.StatC}} "$1" 2>/dev/null || {{DeteccionesServidor.StatF}} "$1" 2>/dev/null
                  if [ -L "$1" ]; then
                    if enlace=$(readlink -- "$1" 2>&1; c=$?; printf x; exit "$c"); then
                      printf '%s%s' '{{MarcaDestino(idMarca)}}' "${enlace%x}"
                    else
                      printf '%s%s' '{{MarcaSinDestino(idMarca)}}' "${enlace%x}"
                    fi
                  fi
                  return 0
                }
                {{llamadas}}
                )
                """);
        }

        private const string PrefijoMarcaStat = "__NS_STAT_";

        // El tipo de un enlace simbólico, como lo escribe el script (ConstruirComandoMetadatos) y lo lee InterpretarMetadatos.
        private const string TipoEnlace = "enlace simbólico";

        // Detrás de la línea de stat de un enlace, la marca de la petición y su destino (lo que dio readlink, con su salto) o,
        // si readlink falló, la otra marca y su error. Con el id aleatorio de la petición, ningún nombre (ni un dueño o un
        // grupo con un salto, de otra fuente de cuentas) puede imitarlas ni hacerse pasar por el destino: con 'ENLACE:' en la
        // salida, lo de detrás del salto de un nombre se tomaba por el destino.
        private static string MarcaDestino(string idMarca) => $"{PrefijoMarcaStat}{idMarca}_DESTINO__";

        private static string MarcaSinDestino(string idMarca) => $"{PrefijoMarcaStat}{idMarca}_SINDESTINO__";

        // Las rutas ya expandidas, en un solo canal exec: una entrada por ruta y en su orden; la de una ruta que falla lleva
        // Error (el mensaje del script, o el de native_ssh si no dijo nada) y Existe=null.
        private async Task<ResultadoMetadatos[]> ConsultarVariosAsync(SesionDeLlamada llamada, string[] rutas, CancellationToken cancellationToken)
        {
            string idMarca = Guid.NewGuid().ToString("N");
            string comando = ConstruirComandoMetadatos(rutas, idMarca);
            // Para esperar a un ssh_set_cwd en curso basta con una relativa (cualquiera depende del directorio de trabajo).
            string rutaPedida = Array.Find(rutas, static r => !IsIndependienteDelDirectorio(r)) ?? rutas[0];
            SalidaLectura lectura;
            try
            {
                lectura = await EjecutarLecturaAsync(llamada, comando, TimeoutMetadatosSegundos, "Revisa las rutas.", rutaPedida, marca: null, cancellationToken).ConfigureAwait(false);
            }
            catch (NativeSshException ex) when (ex.InnerException is DirectorioPerdidoException && Array.Exists(rutas, IsIndependienteDelDirectorio))
            {
                // Con el directorio de trabajo perdido, el canal no corre si alguna ruta es relativa; las absolutas no dependen
                // de él: van en otro canal y solo las relativas llevan el error (antes fallaba la llamada entera).
                DepuracionInterna.Escribir($"directorio de trabajo perdido con rutas mezcladas: se consultan solo las absolutas ({ex.Message})");
                return await ConsultarSinLasRelativasAsync(llamada, rutas, ex.Message, cancellationToken).ConfigureAwait(false);
            }

            if (lectura.Codigo != 0)
                throw new NativeSshException(lectura.Error(rutas.Length == 1 ? $"Error al consultar metadatos de '{RutaVisible(rutas[0])}'" : "Error al consultar metadatos"));

            ResultadoMetadatos[] entradas = new ResultadoMetadatos[rutas.Length];
            int desde = 0;
            string salida = lectura.Salida;
            for (int i = 0; i < rutas.Length; i++)
            {
                string inicio = $"{PrefijoMarcaStat}{idMarca}_INI_{i.ToString(CultureInfo.InvariantCulture)}__\n";
                string fin = $"\n{PrefijoMarcaStat}{idMarca}_FIN_{i.ToString(CultureInfo.InvariantCulture)}__ ";
                int posInicio = salida.IndexOf(inicio, desde, StringComparison.Ordinal);
                int posFin = posInicio < 0 ? -1 : salida.IndexOf(fin, posInicio + inicio.Length, StringComparison.Ordinal);
                int finLinea = posFin < 0 ? -1 : salida.IndexOf('\n', posFin + fin.Length);
                if (finLinea < 0)
                {
                    entradas[i] = ErrorMetadatos(rutas[i], $"Error al consultar metadatos de '{RutaVisible(rutas[i])}': la respuesta del servidor no trae su resultado.");
                    continue;
                }

                string contenido = salida[(posInicio + inicio.Length)..posFin];
                // Un código ilegible es un error (fallo cerrado) que lo da tal como llegó.
                string codigoTexto = salida[(posFin + fin.Length)..finLinea];
                bool isCodigo = int.TryParse(codigoTexto, NumberStyles.None, CultureInfo.InvariantCulture, out int codigo);
                if (!isCodigo)
                    DepuracionInterna.Escribir($"código ilegible de '{rutas[i]}': '{codigoTexto}'");
                desde = finLinea + 1;
                // El error de la ruta: lo que escribió su función (con rutas que resolvió el servidor, como el directorio sin
                // permiso de paso, que native_ssh no conoce) o el código ilegible, tapados y escapados como el demás texto del
                // servidor en los errores (EscaparTextoServidor). Se tapa antes de quitar los espacios de los lados: un secreto que
                // empieza o acaba en uno, en el borde, se quedaba sin él y ya no se reconocía.
                entradas[i] = !isCodigo || codigo != 0
                    ? ErrorMetadatos(rutas[i], string.IsNullOrWhiteSpace(contenido) ? $"Error al consultar metadatos de '{RutaVisible(rutas[i])}' (código {(isCodigo ? codigo.ToString(CultureInfo.InvariantCulture) : $"ilegible: '{EscaparTextoServidor(codigoTexto)}'")})." : EscaparTextoServidor(FiltroTapado.TaparAntesDeTransformar(contenido).Trim()))
                    : InterpretarMetadatos(rutas[i], contenido, idMarca);
            }

            return entradas;
        }

        private static ResultadoMetadatos ErrorMetadatos(string ruta, string error) => new(RutaEnCampo(ruta), null, Error: error);

        // Las absolutas de 'rutas', en su propio canal; las relativas, con 'error' (el del directorio perdido), en su sitio.
        private async Task<ResultadoMetadatos[]> ConsultarSinLasRelativasAsync(SesionDeLlamada llamada, string[] rutas, string error, CancellationToken cancellationToken)
        {
            string[] absolutas = Array.FindAll(rutas, IsIndependienteDelDirectorio);
            ResultadoMetadatos[] deLasAbsolutas = await ConsultarVariosAsync(llamada, absolutas, cancellationToken).ConfigureAwait(false);
            ResultadoMetadatos[] entradas = new ResultadoMetadatos[rutas.Length];
            int siguiente = 0;
            for (int i = 0; i < rutas.Length; i++)
                entradas[i] = IsIndependienteDelDirectorio(rutas[i]) ? deLasAbsolutas[siguiente++] : ErrorMetadatos(rutas[i], error);

            return entradas;
        }

        // La salida de 'metadatos' de una ruta: la línea de stat con su salto y, en un enlace, una de sus marcas (MarcaDestino o
        // MarcaSinDestino) con lo de detrás. Sin Trim ni Split por líneas sobre la salida completa: el destino del enlace puede
        // contener o terminar en saltos de línea, '\r' o espacios.
        // La línea de stat es 'tipo|tamaño|permisos|fecha|dueño:grupo:' (DeteccionesServidor.StatC y StatF). Los cuatro primeros
        // campos no llevan '|' (el tipo es uno de unos valores fijos; el tamaño y los permisos son cifras; la fecha sale con
        // LC_ALL=C), así que lo que queda tras el cuarto son el dueño y el grupo enteros, con los '|' que lleven. Ni passwd ni
        // group admiten ':' ni el salto de línea en un nombre: lo que queda lleva exactamente dos ':', el último al final. Si no
        // (un nombre de otra fuente de cuentas, como LDAP, con un ':' o con un salto que corta la línea), es un error: antes, con
        // '|' detrás de cada uno, un nombre que lo llevaba corría el grupo y la respuesta lo daba por bueno.
        // Y stat da exactamente esa línea: un nombre con ':' y un salto detrás deja la primera línea bien formada, pero lo de
        // detrás del salto sobra y es un error (antes se tomaba por el resto, y llegaba a falsear el destino de un enlace).
        private static ResultadoMetadatos InterpretarMetadatos(string ruta, string salida, string idMarca)
        {
            if (salida.Trim() == "NO_EXISTE")
                return new ResultadoMetadatos(RutaEnCampo(ruta), false, "El archivo o directorio no existe.");

            string marcaDestino = MarcaDestino(idMarca);
            string marcaSinDestino = MarcaSinDestino(idMarca);
            int posDestino = salida.IndexOf(marcaDestino, StringComparison.Ordinal);
            int posSinDestino = salida.IndexOf(marcaSinDestino, StringComparison.Ordinal);
            bool isSinDestino = posSinDestino >= 0 && (posDestino < 0 || posSinDestino < posDestino);
            int posMarca = isSinDestino ? posSinDestino : posDestino;
            string deStat = posMarca < 0 ? salida : salida[..posMarca];
            int finStat = deStat.IndexOf('\n', StringComparison.Ordinal);
            bool hasResto = finStat >= 0;
            string[] partes = (hasResto ? deStat[..finStat] : deStat).Split('|', 5);
            if (partes.Length < 5)
                return ErrorMetadatos(ruta, $"Error al consultar metadatos de '{RutaVisible(ruta)}': stat no dio los metadatos en el formato esperado (puede que no exista en el servidor o que fallara: sus errores no se recogen).");

            // Los campos que se dan tal cual (tipo, permisos, fecha, dueño y grupo) no se recortan: ni stat ni el printf del tipo
            // ponen espacios alrededor, así que los que haya son del valor. Recortado, un valor igual a un secreto que empieza o
            // acaba en un espacio salía sin él, que ya no es ninguna de sus formas, y la frontera no lo tapaba. Se tapan antes de
            // serializarlos a JSON (TaparAntesDeTransformar), que escapa los controles y las comillas: así se ve un secreto partido
            // por un control o por una secuencia, y los de todas las sesiones abiertas.
            string tipo = partes[0];
            // Un tamaño que no es un número entero no pasa por 0 bytes: error con lo que dio stat.
            string tamanoTexto = partes[1].Trim();
            long tamanoBytes;
            try
            {
                tamanoBytes = long.Parse(tamanoTexto, NumberStyles.None, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                string linea = hasResto ? deStat[..finStat] : deStat;
                DepuracionInterna.Escribir($"tamaño ilegible de '{ruta}' ('{tamanoTexto}', línea '{linea}'): {ex.GetType().Name}: {ex.Message}");
                // El campo se cita tapado antes de quitarle los espacios (como el error de una ruta, arriba), y tapado sobre la línea
                // entera: partido por el '|' antes de tapar, un secreto que lo lleva dentro dejaba su trozo.
                return ErrorMetadatos(ruta, $"Error al consultar metadatos de '{RutaVisible(ruta)}': stat dio un tamaño que no es un número entero ('{EscaparTextoServidor(FiltroTapado.TaparTrozo(linea, partes[0].Length + 1, partes[1].Length, null).Trim())}'; su línea: '{EscaparTextoServidor(linea)}').");
            }

            string duenoYGrupo = partes[4];
            int separador = duenoYGrupo.IndexOf(':', StringComparison.Ordinal);
            if (separador < 0 || duenoYGrupo.IndexOf(':', separador + 1) != duenoYGrupo.Length - 1)
            {
                DepuracionInterna.Escribir($"dueño y grupo ambiguos de '{ruta}' ('{duenoYGrupo}')");
                return ErrorMetadatos(ruta, $"Error al consultar metadatos de '{RutaVisible(ruta)}': stat dio un dueño y un grupo que no se pueden separar sin ambigüedad ('{EscaparTextoServidor(FiltroTapado.TaparAntesDeTransformar(duenoYGrupo))}'): alguno lleva ':' o un salto de línea, que passwd y group no admiten.");
            }

            string tamanoHumano = FormatearTamano(tamanoBytes);
            string permisos = partes[2];
            string ultimaModificacion = partes[3];
            string propietario = duenoYGrupo[..separador];
            string grupo = duenoYGrupo[(separador + 1)..^1];
            // stat da exactamente su línea, con su salto: lo de detrás, delante de la marca del destino si la hay, es de un nombre
            // con un salto (otra fuente de cuentas). Se cita entero, tapado (un secreto dentro de un nombre sale como la marca, no
            // partido) y escapado.
            if (!hasResto || finStat != deStat.Length - 1)
                return ErrorMetadatos(ruta, hasResto
                    ? $"Error al consultar metadatos de '{RutaVisible(ruta)}': stat dio más de una línea ('{EscaparTextoServidor(deStat)}'): un dueño o un grupo con un salto de línea, que passwd y group no admiten (puede venir de otra fuente de cuentas, como LDAP). No se da ningún campo por bueno."
                    : $"Error al consultar metadatos de '{RutaVisible(ruta)}': stat no dio los metadatos en el formato esperado (puede que no exista en el servidor o que fallara: sus errores no se recogen).");

            // Lo de detrás de la línea de stat tiene que casar con el tipo: en un enlace, la marca del destino, el destino y el salto
            // de readlink; en lo demás, nada. Si no, la ruta cambió entre las comprobaciones del script (se borró o se cambió por
            // otra cosa) y es un error que lo dice. Antes un enlace sin su destino salía con destinoEnlace null o vacío, y un
            // destino en lo que no es un enlace, dado por bueno. Un destino vacío que readlink sí dio (su salto solo) se da tal
            // cual, como cualquier otro: Linux no deja crear un enlace así (symlink(2) da ENOENT), y uno de un sistema de ficheros
            // escrito de otra forma no es un cambio durante la consulta, que es lo que dice el error.
            const string VolverAConsultar = "vuelve a consultar la ruta.";
            string tras = posMarca < 0 ? string.Empty : salida[(posMarca + (isSinDestino ? marcaSinDestino.Length : marcaDestino.Length))..];
            string? destinoEnlace = null;
            if (tipo == TipoEnlace)
            {
                if (posMarca < 0)
                    return ErrorMetadatos(ruta, $"Error al consultar metadatos de '{RutaVisible(ruta)}': es un enlace simbólico, pero no llegó su destino. Puede que lo cambiaran mientras se consultaba: {VolverAConsultar}");
                if (isSinDestino || !tras.EndsWith('\n'))
                    return ErrorMetadatos(ruta, $"Error al consultar metadatos de '{RutaVisible(ruta)}': es un enlace simbólico, pero no se pudo leer su destino ('{EscaparTextoServidor(tras)}'). Puede que lo cambiaran o lo borraran mientras se consultaba: {VolverAConsultar}");
                // El destino lo da el servidor y puede llevar controles: el JSON de la respuesta los escapa («\u001B») y la frontera
                // ya no reconocería un secreto partido por ellos. Se tapa antes, viéndolo a través (como un nombre de un listado).
                destinoEnlace = FiltroTapado.TaparAntesDeTransformar(tras[..^1]);
            }
            else if (posMarca >= 0)
                return ErrorMetadatos(ruta, $"Error al consultar metadatos de '{RutaVisible(ruta)}': su tipo es '{EscaparTextoServidor(tipo)}', pero detrás llegó '{EscaparTextoServidor(tras)}', que no corresponde a ese tipo. Puede que lo cambiaran mientras se consultaba: {VolverAConsultar}");

            return new ResultadoMetadatos(
                RutaEnCampo(ruta),
                true,
                null,
                FiltroTapado.TaparAntesDeTransformar(tipo),
                tamanoBytes,
                tamanoHumano,
                FiltroTapado.TaparAntesDeTransformar(permisos),
                FiltroTapado.TaparAntesDeTransformar(ultimaModificacion),
                FiltroTapado.TaparAntesDeTransformar(propietario),
                FiltroTapado.TaparAntesDeTransformar(grupo),
                destinoEnlace);
        }
    }
}
