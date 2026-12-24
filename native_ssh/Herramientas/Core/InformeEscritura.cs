using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Transporte;

namespace NativeSsh.Herramientas.Core
{
    internal enum LimpiezaEscrituraEnum
    {
        // El script no llegó a decir qué hizo con el temporal y la copia de seguridad.
        Desconocida,

        // Los borró.
        Limpio,

        // Intentó borrarlos y alguno sigue en el servidor.
        Restos,

        // Los dejó a propósito: el destino no está escrito ni restaurado.
        Conservados
    }

    // Lo que el script anunció del candado del archivo ("candado <estado>", ver HerramientasSsh.DefinicionCandado).
    internal enum CandadoEscrituraEnum
    {
        // Sin anuncio: el archivo no existía (escritura nueva) o el script no llegó a tomarlo.
        SinAnuncio,

        // "tomado": excluye a las demás operaciones sobre el archivo mientras el script siga en marcha.
        Tomado,

        // "sin_comprobar": tomado, pero no se pudo comprobar que esté sobre el archivo que sigue en la ruta (sin /proc ni
        // stat de GNU coreutils, python3 o perl en el servidor, o la ruta no se pudo consultar por algo distinto de que no
        // exista, p. ej. sin permiso para atravesar un directorio).
        SinComprobar,

        // "ninguno": ninguna herramienta pudo tomarlo (no hay flock, python3 ni perl que funcionen, o el sistema de
        // archivos no admite flock).
        SinHerramienta,

        // "sin_abrir": el archivo no se pudo abrir ni para leer ni para anexar (sin permiso, o desapareció entretanto).
        SinAbrir
    }

    // Lo que el script de una escritura (ssh_write_file, ssh_replace_file_content) anuncia mientras trabaja, en líneas
    // "__NS_W_<id>__ <clave> [<valor>]" de su salida con el id de la petición (nada ajeno puede imitarlo):
    // - "tmp <base64>" y "copia <base64>": rutas del temporal con el contenido nuevo y de la copia de seguridad del
    //   original, en cuanto se crean; "capacidad <base64>": cómo devolver a mano la security.capability original;
    // - "fase <nombre> [perdidos]": colocando/colocado (renombrado atómico del temporal, o enlace del archivo nuevo),
    //   creando/creado (archivo nuevo copiado sin enlace), escribiendo/escrito (escritura en el sitio), restaurando/
    //   restaurado (vuelta al original desde la copia), fallido (ni escrito ni restaurado), anexando/anexado (append).
    //   Tras escrito y restaurado, lo que el núcleo quitó al escribir y no se pudo devolver: setuid, setgid, capacidades,
    //   o capacidades? (no se pudo comprobar si las tenía), separados por comas, o '-'. Solo si no falta nada se dice que
    //   todo se devolvió y se comprobó;
    // - "candado <estado>": qué pasó al tomar el candado del archivo (flock, ver DefinicionCandado) antes de tocar nada:
    //   tomado, sin_comprobar (tomado sin poder comprobar que esté sobre el archivo de la ruta), ninguno (no hubo
    //   herramienta que lo tomara) o sin_abrir (no se pudo abrir ni para leer ni para anexar); en los dos últimos sigue
    //   sin exclusión (CandadoEscrituraEnum). Sin anuncio, el archivo no existía, o el anuncio no llegó;
    // - el final, "<conservados|limpio|restos> <fase|ninguna> <perdidos|-> <tmp|-> <copia|-> <capacidad|-> <largo>": qué hizo al
    //   salir con el temporal y la copia y, otra vez, la última fase y lo que haya que citar (en base64). El largo es el de lo
    //   que va delante: una línea a la que le falta algo no cuenta.
    // Si la escritura no termina (tiempo agotado, cancelación, conexión perdida), el error dice qué pasó con el archivo
    // según lo último que el script llegó a anunciar, y nada más. El anuncio final de la trampa de salida confirma que el
    // script terminó, y lo que dice manda sobre los anteriores, que pudieron no llegar todos: al recibir Ctrl+C (el de una
    // cancelación o un plazo), el terminal descarta lo que aún no ha entregado (con otro proceso escribiendo en él, también
    // anuncios), y el final se escribe después. Que falte un anuncio no quiere decir que no se hiciera lo que anunciaba. Sin el
    // final (la salida se cortó al cerrarse el canal o perderse la conexión, o el script sigue en marcha) el script pudo seguir
    // después, y el error lo dice: interrumpido escribiendo o restaurando en el sitio, el script sigue hasta restaurar o
    // conservar las copias. Si termina con un código distinto de 0 sin ese anuncio (lo mató SIGKILL a mitad, o anexaba), el
    // error dice lo mismo según lo anunciado, con el código y el id. Texto: la salida sin los anuncios ni los avisos de bash
    // sobre hijos muertos por una señal. Si la salida superó el máximo por petición y se descartó su principio
    // (IsSalidaIncompleta), pueden faltar anuncios: los mensajes lo dicen y no aseguran que el archivo no se modificó; como lo
    // que se conserva es el final, si el anuncio final llegó dicen que el script anunció que terminó (no que no lo confirmó). Si
    // native_ssh la descartó entera antes de leerla (PorQueSinSalida), no se sabe nada de lo anterior, y se dice con esa causa.
    internal sealed partial record InformeEscritura(string? Fase, string[] Perdidos, string? Temporal, string? Copia, string? Capacidad, LimpiezaEscrituraEnum Limpieza, string Texto)
    {
        internal const string PrefijoMarca = "__NS_W_";

        // Lo que se incluye de la salida del script en un error (ninguna herramienta da la de una petición interna).
        internal const int MaxCaracteresSalidaEnError = 2000;

        // Si la salida se descartó en parte, se conserva su final: el anuncio final del script, si llegó, sigue ahí.
        private string AvisoSalidaIncompleta => IsFinalRecibido
            ? "La salida del script superó el máximo de bytes por petición y se descartó su principio: el script anunció que terminó, pero puede faltar parte de lo que anunció antes."
            : "La salida del script superó el máximo de bytes por petición y se descartó su principio: puede faltar parte de lo que anunció.";

        public bool IsSalidaIncompleta { get; init; }

        // Por qué native_ssh no pudo leer la salida del script (HerramientasSsh.PorQueSinSalida); null si la leyó. Con ella, que falte
        // un anuncio no dice nada.
        public string? PorQueSinSalida { get; init; }

        // Ver el anuncio "candado".
        public CandadoEscrituraEnum Candado { get; init; }

        // Lo que comprobó el script de lo que le llegó antes de colocarlo o anexarlo (anuncio "verificacion",
        // HerramientasSsh.DefinicionVerificarContenido): sha256, cksum o tamano (solo el tamaño); null si no lo anunció.
        public string? Verificacion { get; init; }

        // Los saltos del archivo que se iba a sobrescribir (anuncio "saltos_previos"): '<CRLF> <LF>', '-' o 'fallo'; null
        // si no lo anunció.
        public string? SaltosPrevios { get; init; }

        // El script no anunció nada (ni candado, ni temporal, ni fase, ni su final): no llegó a empezar, o salió antes de
        // anunciar (p. ej. por un error de sus primeras comprobaciones). También sin haber podido leer su salida: solo se mira con un
        // código que da el lanzador antes de ejecutarlo.
        public bool IsSinAnuncios => Fase is null && Temporal is null && Copia is null && Capacidad is null && Candado == CandadoEscrituraEnum.SinAnuncio && Limpieza == LimpiezaEscrituraEnum.Desconocida && Verificacion is null;

        // Los secretos de la sesión de la petición que escribió la salida: lo que el script anuncia en base64 (las rutas de la copia y
        // del temporal, la orden de las capacidades) se decodifica aquí, después de tapar la salida del shell (base64 no es ninguna
        // forma de un secreto), y se tapa con ellos al citarlo, sin depender del contexto de la llamada.
        internal SecretosSesion? Secretos { get; init; }

        public static InformeEscritura Leer(string salida, string idMarcas, bool isSalidaCompleta = true, SecretosSesion? secretos = null, string? porQueSinSalida = null)
        {
            DepuracionInterna.Escribir($"idMarcas={idMarcas} isSalidaCompleta={isSalidaCompleta} salida={salida}");
            string marca = $"{PrefijoMarca}{idMarcas}__ ";
            StringBuilder texto = new();
            string? fase = null;
            string[] perdidos = [];
            string? temporal = null;
            string? copia = null;
            string? capacidad = null;
            CandadoEscrituraEnum candado = CandadoEscrituraEnum.SinAnuncio;
            string? verificacion = null;
            string? saltosPrevios = null;
            LimpiezaEscrituraEnum limpieza = LimpiezaEscrituraEnum.Desconocida;
            foreach (string linea in salida.Split('\n'))
            {
                int posicion = linea.IndexOf(marca, StringComparison.Ordinal);
                if (posicion < 0)
                {
                    if (!RegexAvisoDeBash().IsMatch(linea))
                        _ = texto.Append(linea).Append('\n');
                    continue;
                }

                // Lo que otro proceso escribió en el terminal justo antes del anuncio, en la misma línea, es texto. Un anuncio que
                // el terminal cortó tiene pegado el siguiente: cuenta el último.
                if (posicion > 0)
                    _ = texto.Append(linea, 0, posicion).Append('\n');

                string anuncio = linea[(linea.LastIndexOf(marca, StringComparison.Ordinal) + marca.Length)..];
                string[] partes = anuncio.Split(' ');
                bool hasValor = partes.Length > 1;
                switch (partes[0])
                {
                    case "tmp" when hasValor:
                        temporal = DecodificarRuta(partes[1], secretos);
                        break;
                    case "copia" when hasValor:
                        copia = DecodificarRuta(partes[1], secretos);
                        break;
                    case "capacidad" when hasValor:
                        capacidad = DecodificarOrden(partes[1], secretos);
                        break;
                    case "candado" when hasValor:
                        candado = LeerCandado(partes[1]);
                        break;
                    case "verificacion" when hasValor:
                        verificacion = partes[1];
                        break;
                    case "saltos_previos" when hasValor:
                        saltosPrevios = string.Join(' ', partes[1..]);
                        break;
                    case "fase" when hasValor:
                        fase = partes[1];
                        perdidos = partes.Length > 2 && partes[2] != "-" ? partes[2].Split(',') : [];
                        break;
                    // El final, entero (con su largo): lo que dice sustituye a lo anterior, y '-' deja lo que hubiera.
                    case "conservados" or "limpio" or "restos" when partes is [_, _, _, _, _, _, var largo] && largo == (anuncio.Length - largo.Length - 1).ToString(CultureInfo.InvariantCulture):
                        limpieza = partes[0] switch { "conservados" => LimpiezaEscrituraEnum.Conservados, "limpio" => LimpiezaEscrituraEnum.Limpio, _ => LimpiezaEscrituraEnum.Restos };
                        fase = partes[1] == "ninguna" ? null : partes[1];
                        perdidos = partes[2] == "-" ? [] : partes[2].Split(',');
                        temporal = partes[3] == "-" ? temporal : DecodificarRuta(partes[3], secretos);
                        copia = partes[4] == "-" ? copia : DecodificarRuta(partes[4], secretos);
                        capacidad = partes[5] == "-" ? capacidad : DecodificarOrden(partes[5], secretos);
                        break;
                    default:
                        break;
                }
            }

            return new InformeEscritura(fase, perdidos, temporal, copia, capacidad, limpieza, texto.ToString().Trim()) { IsSalidaIncompleta = !isSalidaCompleta, PorQueSinSalida = porQueSinSalida, Candado = candado, Verificacion = verificacion, SaltosPrevios = saltosPrevios, Secretos = secretos };
        }

        // Aviso que el bash del script ("ns", su $0) escribe en su stderr al recoger un hijo que murió por una señal: «ns: línea
        // 155: 2904918 Superado el límite de tamaño de fichero (`core' generado) cat -- "$tmp" > "$destino"» (la palabra
        // «línea» y la descripción van en el idioma del servidor). No es un error del script: no pasa al texto del informe.
        // Forma completa (pretty_print_job de bash): tras el número de línea, el PID con «%5ld» (alineado con espacios si es
        // corto), la descripción y la orden tal como está escrita en el script, con sus variables sin expandir. Todas las
        // órdenes del script que pueden morir así nombran sus archivos con una variable entre comillas ("$tmp", "$destino",
        // "$1"...), y eso es lo que distingue el aviso de un error de bash con una ruta del usuario, que va expandida: «ns:
        // línea 12: 12 x: Permiso denegado» (ruta relativa que empieza por dígitos y un espacio) se queda en el texto, como
        // «ns: línea 3: base64: orden no encontrada». Solo se perdería el error de una ruta que, además de empezar por dígitos
        // y un espacio, contenga literalmente comillas, '$' y una letra.
        [GeneratedRegex(@"^ns: [^:]+ [0-9]+: +[0-9]+ .*""\$[{A-Za-z0-9_]", RegexOptions.CultureInvariant)]
        private static partial Regex RegexAvisoDeBash();

        private static CandadoEscrituraEnum LeerCandado(string estado) => estado switch
        {
            "tomado" => CandadoEscrituraEnum.Tomado,
            "sin_comprobar" => CandadoEscrituraEnum.SinComprobar,
            "ninguno" => CandadoEscrituraEnum.SinHerramienta,
            "sin_abrir" => CandadoEscrituraEnum.SinAbrir,
            _ => CandadoEscrituraEnum.SinAnuncio
        };

        // Solo un renombrado (mv) o un enlace (ln) colocan el contenido nuevo de una vez.
        public bool IsAtomica => Fase == "colocado";

        // El script anunció que el archivo ya tiene el contenido nuevo completo (colocado, creado, escrito en el sitio o
        // anexado), aunque después no terminara: lo que venía detrás (borrar el temporal de una subida) pudo no hacerse.
        public bool IsContenidoColocado => Fase is "colocado" or "creado" or "escrito" or "anexado";

        // El script acabó con 0 y anunció que el contenido quedó puesto. Un 0 sin ese anuncio no es un éxito: bash puede abandonar la orden que
        // lo coloca y seguir con el script (HerramientasSsh.DefinicionConservarAtributos), o el cargador no llegar a ejecutarlo.
        public bool IsHecha(int codigo) => codigo == 0 && IsContenidoColocado;

        // Con estas fases no se sabe si el contenido quedó puesto, entero o en parte. Repetir la llamada a ciegas duplica lo anexado, o la línea que
        // inserta un reemplazo cuyo texto nuevo contiene el buscado.
        private bool IsColocacionIncierta => Fase is "colocando" or "creando" or "anexando";
        private const string ComprobarAntesDeRepetir = " Compruébalo con ssh_stat o ssh_read_file antes de repetirla.";

        // Lo que se añade al mensaje de una escritura terminada con éxito (IsHecha).
        public string AvisoExito() => (IsSalidaIncompleta ? $"{AvisoExitoSegunFase()} {AvisoSalidaIncompleta}" : AvisoExitoSegunFase()) + AvisoSinCandado() + AvisoVerificacion();

        // Lo que se añade al éxito si del contenido que llegó al servidor solo se pudo comprobar el tamaño.
        public string AvisoVerificacion() => Verificacion == "tamano"
            ? " Del contenido que llegó al servidor solo se comprobó el tamaño (el servidor no tiene sha256sum ni cksum): no se pudo comprobar que los bytes sean los enviados."
            : string.Empty;

        private string AvisoExitoSegunFase() => Fase switch
        {
            "escrito" => $" Escritura no atómica: el archivo tiene enlaces duros, su directorio no admite escritura o no se pudieron copiar y comprobar en un temporal todos sus atributos (propietario, grupo, modo, ACL, atributos extendidos, contexto SELinux), así que se sobrescribió en el sitio {CopiaDeSeguridadTrasExito} conservando inodo, enlaces duros, propietario, grupo, ACL, atributos extendidos y contexto SELinux. {(Perdidos.Length == 0 ? "El modo con sus bits setuid y setgid y las capacidades (security.capability), que el núcleo quita al escribir en un archivo (los bits, salvo si escribe root), se devolvieron y se comprobaron." : "El núcleo quita al escribir en un archivo los bits setuid y setgid (salvo si escribe root) y las capacidades (security.capability); lo que el archivo tenía se le devolvió y se comprobó, con estas excepciones.")}{AvisoPerdidos}",
            "creado" => " Escritura no atómica: ahí no se pueden crear enlaces duros, así que el archivo nuevo se creó copiando el contenido.",
            _ => string.Empty
        };

        // Error de una escritura que no está hecha (IsHecha). Con un código distinto de 0, si el script confirmó cómo terminó (su
        // anuncio final) o falló antes de anunciar nada, es el error que dio (sin los anuncios) y, si se restauró el original, lo que no se
        // le pudo devolver. Si no, el script murió a mitad (SIGKILL del OOM killer, kill -9) o no tiene trampa de salida
        // (anexar): qué pasó con el archivo según lo último anunciado, lo que queda en el servidor, el código, el id de la
        // petición y lo que el script llegó a escribir. Lo que escribió el script en el servidor sale tapado y escapado como el
        // demás texto del servidor en los errores, también cuando es el mensaje entero (corto).
        public string MensajeError(string porDefecto, string ruta, int codigo, string idPeticion)
        {
            string texto = HerramientasSsh.RutasVisiblesEn(Texto, ruta);
            ruta = HerramientasSsh.RutaVisible(ruta);
            if (PorQueSinSalida is not null)
                return $"La escritura en '{ruta}' terminó con el código {codigo}{DescribirSenal(codigo)} (petición {idPeticion}). {DescribirSinSalida(ruta, isScriptTerminado: true)}";
            bool hasAnuncios = Fase is not null || Temporal is not null || Copia is not null;
            // Con el contenido ya puesto, o si al script lo acabó una señal (su trampa sale con 128 + ella; antes de ponerla, lo mata), no pudo
            // restaurar el original o falló al copiar el contenido en un archivo nuevo, se dice cómo quedó; no si el script ya lo dice, entero, en
            // su error (la señal pudo llegar antes de escribirlo).
            bool isDichoPorElScript = Fase is "restaurado" or "fallido" && texto.Length is > 0 and <= MaxCaracteresSalidaEnError;
            bool isPorUnaSenal = DescribirSenal(codigo).Length > 0;
            bool isSegunFase = codigo == 0 || IsContenidoColocado || ((isPorUnaSenal || (IsFinalConfirmado && Fase is "creando" or "fallido")) && !isDichoPorElScript);
            if (!isSegunFase && (IsFinalConfirmado || (!hasAnuncios && !IsSalidaIncompleta)))
                return (texto.Length == 0 ? porDefecto : texto.Length <= MaxCaracteresSalidaEnError ? HerramientasSsh.EscaparTextoServidor(texto) : $"{porDefecto} {AcotarSalidaDelScript(texto)}") + (Fase == "restaurado" ? AvisoPerdidos : string.Empty);

            string final = codigo == 0 ? " sin que el script confirmara que el contenido quedó puesto"
                : IsFinalConfirmado ? string.Empty
                : IsFinalRecibido ? "; el script anunció que terminó, pero se descartó el principio de su salida" : " sin que el script confirmara cómo terminó";
            StringBuilder mensaje = new($"La escritura en '{ruta}' terminó con el código {codigo}{DescribirSenal(codigo)}{final} (petición {idPeticion}). ");
            // Sin ninguna fase anunciada no se tocó el archivo, salvo que se perdiera lo anunciado: falta parte de la salida o, con el Ctrl+C
            // de un ssh_input (130), el terminal tiró lo que aún no había entregado.
            bool isSinSaberse = Fase is null && !IsFinalRecibido && (IsSalidaIncompleta || codigo == 130);
            _ = mensaje.Append(isSinSaberse ? $"No se sabe si '{ruta}' se modificó." : DescribirArchivo(ruta, isScriptTerminado: true)).Append(DescribirRestos(ruta));
            if (codigo == 0 || isSinSaberse || IsColocacionIncierta)
                _ = mensaje.Append(ComprobarAntesDeRepetir);
            if (IsSalidaIncompleta)
                _ = mensaje.Append(' ').Append(AvisoSalidaIncompleta);
            if (texto.Length > 0)
                _ = mensaje.Append(DescribirSalidaDelScript(texto));
            return mensaje.ToString();
        }

        // Un código de salida de 128 + N es el de un proceso que terminó la señal N.
        private static string DescribirSenal(int codigo) => codigo switch
        {
            137 => " (SIGKILL: p. ej. el OOM killer o un kill -9)",
            > 128 and < 128 + 65 => $" (la señal {codigo - 128})",
            _ => string.Empty
        };

        // Error de una escritura que no terminó: estado y id de la petición, qué pasó con el archivo y qué queda en el servidor.
        // isEjecutada: el comando del script pudo llegar al shell (si no, se sabe con certeza que no se ejecutó: se interrumpió
        // y terminó sin enviarse, en la cola o mientras se abría el shell; ver HerramientasSsh.IsInterrumpidaSinEnviar).
        public string MensajeInterrupcion(string ruta, EstadoPeticionEnum estado, string idPeticion, string? aviso, bool isEjecutada)
        {
            string texto = HerramientasSsh.RutasVisiblesEn(Texto, ruta);
            ruta = HerramientasSsh.RutaVisible(ruta);
            StringBuilder mensaje = new($"La escritura en '{ruta}' no terminó (estado: {estado}; petición {idPeticion}). ");
            if (!isEjecutada)
                _ = mensaje.Append($"No se llegó a ejecutar: '{ruta}' no se ha modificado.");
            else if (PorQueSinSalida is not null)
                _ = mensaje.Append(DescribirSinSalida(ruta, isScriptTerminado: false));
            else
            {
                _ = mensaje.Append(DescribirArchivo(ruta, isScriptTerminado: false)).Append(DescribirRestos(ruta));
                if (!IsFinalRecibido)
                    _ = mensaje.Append(" El script no confirmó cómo terminó (pudo interrumpirse o perderse su salida después de lo anterior, que es lo último que anunció): compruébalo con ssh_stat o ssh_read_file.");
                else if (IsColocacionIncierta)
                    _ = mensaje.Append(ComprobarAntesDeRepetir);
                if (IsSalidaIncompleta)
                    _ = mensaje.Append(' ').Append(AvisoSalidaIncompleta);
            }

            if (aviso is { Length: > 0 })
                _ = mensaje.Append(' ').Append(aviso);
            // También con una fase anunciada: ssh_output no da la salida de una petición interna y esta es la única vía para ver,
            // p. ej., el error de cp o de cat que hizo fallar la escritura. Nunca lleva el contenido (va por stdin).
            if (texto.Length > 0)
                _ = mensaje.Append(DescribirSalidaDelScript(texto));
            return mensaje.ToString();
        }

        // Llegó el anuncio final del script ("conservados", "limpio" o "restos"): terminó.
        public bool IsFinalRecibido => Limpieza != LimpiezaEscrituraEnum.Desconocida;

        // Con la salida incompleta, que quede el anuncio final no confirma lo anterior.
        private bool IsFinalConfirmado => !IsSalidaIncompleta && IsFinalRecibido;

        // Lo que se incluye de las líneas de error de una salida larga (AcotarSalidaDelScript).
        private const int MaxCaracteresLineasErrorEnError = 1000;

        // La salida de un script en un error: entera si es corta; si no, sus líneas de error ('Error: …', las que dan los scripts
        // de native_ssh) y su final acotado (DescribirSalidaDelScript). Con 'set -x' o 'set -v' en el shell de la sesión, la
        // salida de un rechazo lleva decenas de KB de traza del protocolo (lo de antes y lo de después del script), y el error
        // del script queda en medio: entera, iba así al error y al log; acotada solo a su final, se perdía el error.
        // Los secretos de ssh_input se tapan antes de acotarla (FiltroTapado.TaparAntesDeTransformar): el corte dejaría un trozo.
        // Las líneas de error se buscan y el tope se cuenta en el texto sin escapar; lo citado se escapa al final
        // (HerramientasSsh.EscaparTextoServidor), como el demás texto del servidor en los errores.
        internal static string AcotarSalidaDelScript(string texto)
        {
            texto = FiltroTapado.TaparAntesDeTransformar(texto);
            if (texto.Length <= MaxCaracteresSalidaEnError)
                return HerramientasSsh.EscaparTextoServidor(texto);

            StringBuilder errores = new();
            foreach (ReadOnlySpan<char> linea in texto.AsSpan().EnumerateLines())
            {
                ReadOnlySpan<char> recortada = linea.Trim();
                if (!recortada.StartsWith("Error:", StringComparison.Ordinal))
                    continue;
                if (errores.Length + recortada.Length + 1 > MaxCaracteresLineasErrorEnError)
                    break;

                _ = errores.Append(recortada).Append(' ');
            }

            return string.Concat(HerramientasSsh.EscaparTextoServidor(errores.ToString()), DescribirSalidaDelScript(texto).AsSpan(1));
        }

        // La salida del script (sin los anuncios) en un error, acotada a su final.
        // " Salida del script: …" con 'texto' acotado a su final (también la de ssh_set_cwd, HerramientasSsh.ExigirCompletada).
        // Los secretos de ssh_input se tapan antes de acotarla: el corte dejaría el final de uno; y el corte, el de los textos del
        // servidor por el final (TapadoSecretos.CorteDelTexto), no parte la marca ni deja el final de un secreto de una sesión
        // abierta. Lo citado se escapa al final, sobre el texto ya acotado (el tope cuenta los caracteres sin escapar).
        internal static string DescribirSalidaDelScript(string texto)
        {
            texto = FiltroTapado.TaparAntesDeTransformar(texto);
            return texto.Length <= MaxCaracteresSalidaEnError
                ? $" Salida del script: {HerramientasSsh.EscaparTextoServidor(texto)}"
                : $" Salida del script (sus últimos {MaxCaracteresSalidaEnError} caracteres): …{HerramientasSsh.EscaparTextoServidor(texto[TapadoSecretos.CorteDelTexto(texto, texto.Length - MaxCaracteresSalidaEnError, isAlFinal: true)..])}";
        }

        // Sin la salida del script (PorQueSinSalida) no se sabe qué hizo con el archivo ni si borró lo suyo: por qué, que se compruebe y
        // dónde estaría lo que deje.
        private string DescribirSinSalida(string ruta, bool isScriptTerminado) =>
            $"No se sabe si '{ruta}' se modificó: no se pudo leer lo que anunció el script, porque {PorQueSinSalida}.{ComprobarAntesDeRepetir}{(isScriptTerminado ? string.Empty : " El script puede seguir un momento en el servidor (si sobrescribía en el sitio, restaura el original).")} Si el script deja un temporal o la copia de seguridad del original, estará {DondeQuedan(ruta)}.";

        // isScriptTerminado: el script ya no corre (terminó con un código), en lugar de quedar en marcha tras la interrupción.
        private string DescribirArchivo(string ruta, bool isScriptTerminado) => Fase switch
        {
            null => IsFinalConfirmado ? $"No se llegó a modificar '{ruta}'." : $"No consta ninguna modificación de '{ruta}'.",
            // Con el final, su fase es la última: si ln hubiera fallado y el script hubiera pasado a copiar, sería creando. Sin él, pudo
            // pasar a copiar y no llegar el anuncio.
            "colocando" => IsFinalConfirmado
                ? $"Se interrumpió durante el renombrado atómico del contenido nuevo: '{ruta}' tiene su contenido anterior (o no existe, si era nuevo) o el nuevo completo, nunca una mezcla."
                : $"Se interrumpió mientras se colocaba el contenido nuevo: si '{ruta}' ya existía, tiene su contenido anterior o el nuevo completo, nunca una mezcla; si era nuevo, puede que no exista, que esté completo o, si ahí no se pueden crear enlaces duros, que tenga solo una parte.",
            "colocado" => $"'{ruta}' ya tiene el contenido nuevo completo (renombrado atómico).",
            "creando" => $"'{ruta}', que no existía, puede haber quedado creado con solo una parte del contenido nuevo.",
            "creado" => $"'{ruta}' ya se creó con el contenido nuevo completo.",
            // Interrumpido escribiendo o restaurando, el script sigue (ignora ya las señales) hasta restaurar o rendirse; si
            // terminó sin confirmarlo, murió a mitad y la copia sigue en su sitio.
            "escribiendo" or "restaurando" => isScriptTerminado
                ? $"'{ruta}' puede haber quedado a medio escribir y el script ya no lo restaurará: la copia de seguridad del original está en {Citar(Copia)} y el contenido nuevo en {Citar(Temporal)} (para recuperar el original, copia la primera sobre el archivo)."
                : $"'{ruta}' puede haber quedado a medio escribir. Tras la interrupción, el script restaura el original desde la copia de seguridad y solo después borra la copia y el contenido nuevo; si no lo consigue, la copia del original queda en {Citar(Copia)} y el contenido nuevo en {Citar(Temporal)} (para recuperar el original, copia la primera sobre el archivo).{AvisoCandadoEnCurso}",
            "fallido" => $"'{ruta}' quedó a medio escribir y no se pudo restaurar: la copia de seguridad del original está en {Citar(Copia)} y el contenido nuevo en {Citar(Temporal)} (no se han borrado; para recuperar el original, copia la primera sobre el archivo).",
            "restaurado" => $"Se restauró el contenido original de '{ruta}'.{AvisoPerdidos}",
            "escrito" => $"'{ruta}' ya tiene el contenido nuevo completo (escrito en el sitio).{AvisoPerdidos}",
            "anexando" => $"Al final de '{ruta}' puede haberse anexado solo una parte del contenido.",
            "anexado" => $"El contenido ya se anexó completo al final de '{ruta}'.",
            _ => $"No se sabe en qué estado quedó '{ruta}' (fase anunciada: '{HerramientasSsh.EscaparTextoServidor(Fase)}')."
        };

        // Interrumpido escribiendo o restaurando en el sitio, el script sigue en marcha: qué pasa mientras con una escritura
        // nueva sobre el mismo archivo.
        private string AvisoCandadoEnCurso => Candado switch
        {
            CandadoEscrituraEnum.Tomado => $" {CandadoTomadoEnCurso}",
            CandadoEscrituraEnum.SinComprobar => $" {CandadoTomadoEnCurso} Pero {CandadoSinComprobar}: si otro proceso lo sustituyó justo mientras se tomaba, no excluye a nadie.",
            CandadoEscrituraEnum.SinHerramienta => $" {SinCandadoPorHerramientas} {SinCandadoEnCurso}",
            CandadoEscrituraEnum.SinAbrir => $" {SinCandadoPorApertura} {SinCandadoEnCurso}",
            CandadoEscrituraEnum.SinAnuncio => string.Empty,
            _ => string.Empty
        };

        private const string CandadoTomadoEnCurso = "Mientras el script siga en marcha tiene tomado el candado del archivo (flock): las escrituras, los anexados y los reemplazos nuevos sobre él fallan al momento sin tocarlo; reintenta cuando termine.";
        private const string CandadoSinComprobar = "no se pudo comprobar que quedara sobre el archivo que está en la ruta (en el servidor no hay /proc, ni stat de GNU coreutils, python3 o perl con que comparar los inodos, o no se pudo consultar la ruta)";
        private const string SinCandadoPorHerramientas = "El script no pudo tomar el candado del archivo (flock): en el servidor no hay flock (de util-linux, o uno sin -E como el de busybox que funcione), python3 ni perl que lo consigan, o el sistema de archivos no admite flock.";
        private const string SinCandadoPorApertura = "El script no pudo tomar el candado del archivo (flock): no pudo abrirlo ni para leer ni para anexar (sin permiso, o el archivo desapareció entretanto).";
        private const string SinCandadoEnCurso = "Hasta que el script termine, una escritura nueva sobre el archivo podría mezclarse con la restauración: antes de escribir, comprueba con ssh_stat o ssh_read_file que ya terminó.";
        private const string SinProteccion = "no estuvo protegida frente a otra simultánea sobre el mismo archivo.";

        // Lo que se añade al éxito de una escritura que no tuvo un candado comprobado.
        public string AvisoSinCandado() => Candado switch
        {
            CandadoEscrituraEnum.SinComprobar => $" El script tomó el candado del archivo (flock), pero {CandadoSinComprobar}: si otro proceso lo sustituyó justo mientras se tomaba, la escritura {SinProteccion}",
            CandadoEscrituraEnum.SinHerramienta => $" {SinCandadoPorHerramientas} La escritura {SinProteccion}",
            CandadoEscrituraEnum.SinAbrir => $" {SinCandadoPorApertura} La escritura {SinProteccion}",
            CandadoEscrituraEnum.SinAnuncio or CandadoEscrituraEnum.Tomado => string.Empty,
            _ => string.Empty
        };

        // Dónde queda lo que el script no llegó a anunciar. ruta, ya escapada (RutaVisible): de ella sale su nombre. El script resuelve los
        // enlaces simbólicos y lo crea junto al destino, con el nombre de este.
        private static string DondeQuedan(string ruta)
        {
            string nombre = ruta[(ruta.LastIndexOf('/') + 1)..];
            return $"en la carpeta del archivo ('.{nombre}.tmp.*' o '.{nombre}.orig.*'; con un enlace simbólico, la carpeta y el nombre de su destino) o en /tmp ('.ns_*')";
        }

        // Temporales que pueden seguir en el servidor, salvo los que ya se nombraron como conservados.
        private string DescribirRestos(string ruta)
        {
            bool isYaNombrados = Fase is "escribiendo" or "restaurando" or "fallido";
            string rutas = Temporal is null
                ? Copia is null ? string.Empty : $"la copia de seguridad {Citar(Copia)}"
                : Copia is null ? $"el temporal {Citar(Temporal)}" : $"el temporal {Citar(Temporal)} y la copia de seguridad {Citar(Copia)}";
            return Limpieza == LimpiezaEscrituraEnum.Restos && rutas.Length == 0
                ? $" No se pudo borrar un temporal del script: quedó {DondeQuedan(ruta)}."
                : Limpieza == LimpiezaEscrituraEnum.Limpio || isYaNombrados || rutas.Length == 0
                ? string.Empty
                : Limpieza == LimpiezaEscrituraEnum.Restos
                    ? $" No se pudieron borrar del servidor {rutas}."
                    : $" Si la limpieza no llegó a ejecutarse, pueden quedar en el servidor {rutas}.";
        }

        // Lo que el núcleo quitó al escribir en el sitio (o al restaurar) y no se pudo devolver.
        private string AvisoPerdidos
        {
            get
            {
                if (Perdidos.Length == 0)
                    return string.Empty;

                StringBuilder aviso = new(" ATENCIÓN:");
                foreach (string perdido in Perdidos)
                    _ = aviso.Append(' ').Append(perdido switch
                    {
                        "setuid" => "el núcleo quitó al escribir el bit setuid y no se pudo devolver (chmod u+s, como propietario o con sudo=true).",
                        "setgid" => "el núcleo quitó al escribir el bit setgid y no se pudo devolver (chmod g+s: sin sudo=true, el propietario solo puede ponerlo si pertenece al grupo del archivo).",
                        "capacidades" => $"el núcleo borró al escribir las capacidades del archivo (security.capability) y no se pudieron devolver: hace falta sudo=true y setfattr o setcap.{(Capacidad is null ? string.Empty : Capacidad.StartsWith(PrefijoIlegible, StringComparison.Ordinal) ? $" La orden para devolverlas llegó ilegible: {Capacidad}." : $" Para devolverlas, con privilegios: «{HerramientasSsh.EscaparTextoServidor(Capacidad, Secretos)} <archivo>».")}",
                        "capacidades?" => "no se pudo comprobar si el archivo tenía capacidades (security.capability): en el servidor no hay getfattr ni getcap; si las tenía, el núcleo las borró al escribir.",
                        _ => $"no se pudo devolver '{HerramientasSsh.EscaparTextoServidor(perdido)}'."
                    });
                return aviso.ToString();
            }
        }

        // Solo se dice que la copia se borró si el script lo anunció.
        private string CopiaDeSeguridadTrasExito => Limpieza switch
        {
            LimpiezaEscrituraEnum.Limpio => "(con una copia de seguridad previa del original, ya borrada)",
            LimpiezaEscrituraEnum.Restos => $"(con una copia de seguridad previa del original en {Citar(Copia)}, que no se pudo borrar)",
            LimpiezaEscrituraEnum.Desconocida or LimpiezaEscrituraEnum.Conservados => $"(con una copia de seguridad previa del original en {Citar(Copia)}, que puede seguir en el servidor)",
            _ => $"(con una copia de seguridad previa del original en {Citar(Copia)}, que puede seguir en el servidor)"
        };

        private static readonly UTF8Encoding Utf8Estricto = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        // Lo que empieza por aquí es un anuncio que no se pudo leer (DecodificarRuta, DecodificarOrden): va tal cual, sin comillas,
        // porque no es una ruta que copiar.
        private const string PrefijoIlegible = "(ilegible: ";

        // Una ruta entre comillas para copiarla, o el anuncio ilegible tal cual.
        private string Citar(string? ruta) => ruta is not null && ruta.StartsWith(PrefijoIlegible, StringComparison.Ordinal) ? ruta : $"'{HerramientasSsh.RutaVisible(ruta ?? string.Empty, Secretos)}'";

        // La orden de setcap o setfattr que devolvería las capacidades, que el script anuncia en base64 (como las rutas).
        private static string DecodificarOrden(string base64, SecretosSesion? secretos) => DecodificarAnuncio(base64, "la orden", secretos);

        private static string DecodificarRuta(string base64, SecretosSesion? secretos) => DecodificarAnuncio(base64, "la ruta", secretos);

        // Una ruta anunciada que no se puede leer (la línea llegó cortada o mezclada, o el nombre no es UTF-8) no se pierde: se da
        // tal como llegó, para que el mensaje diga dónde buscarla en el servidor, escapada como el demás texto del servidor (una
        // línea mezclada en el pseudoterminal puede traer controles, y Citar no la vuelve a pasar por RutaVisible). Solo va en los
        // mensajes, nunca en una orden.
        private static string DecodificarAnuncio(string base64, string que, SecretosSesion? secretos)
        {
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(base64);
            }
            catch (FormatException ex)
            {
                DepuracionInterna.Escribir($"{que} anunciada no es base64 ('{base64}'): {ex.GetType().Name}: {ex.Message}");
                return $"{PrefijoIlegible}el servidor anunció {que} como '{HerramientasSsh.EscaparTextoServidor(base64, secretos)}', que no es base64 válido)";
            }

            string anuncio;
            try
            {
                anuncio = Utf8Estricto.GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                DepuracionInterna.Escribir($"{que} anunciada no es UTF-8 (base64 '{base64}'): {ex.GetType().Name}: {ex.Message}");
                return $"{PrefijoIlegible}{que} tiene bytes que no son UTF-8; en base64: '{HerramientasSsh.EscaparTextoServidor(base64, secretos)}')";
            }

            // Lo que empieza por PrefijoIlegible lo compone solo esta función, ya escapado, y Citar lo da tal cual: un anuncio que
            // el servidor manda así (base64 y UTF-8 válidos) se cita escapado, como el demás texto del servidor. Antes salía crudo.
            return anuncio.StartsWith(PrefijoIlegible, StringComparison.Ordinal)
                ? $"{PrefijoIlegible}el servidor anunció {que} como '{HerramientasSsh.EscaparTextoServidor(anuncio, secretos)}', que empieza como un anuncio ilegible)"
                : anuncio;
        }
    }
}
