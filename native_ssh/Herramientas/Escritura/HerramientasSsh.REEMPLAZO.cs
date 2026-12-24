using System.Buffers;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        // ssh_replace_file_content lee el archivo con 'base64', que parte en líneas de 76 caracteres + '\n':
        // cada línea de 77 bytes de salida codifica 57 bytes del archivo. Se reserva un margen para avisos (sudo, stderr).
        // Con MaxBytesSalidaPorPeticion por defecto (1 MiB) el archivo editable más grande es de 773 184 bytes (≈755 KiB).
        internal const int MargenSalidaBase64 = 4096;
        private const int BytesLineaBase64 = 77;
        private const int BytesArchivoPorLineaBase64 = 57;

        // Solo para pruebas: se llama justo antes de encolar la lectura ("lectura") y la escritura ("escritura") de
        // ssh_replace_file_content, ya tomada la instantánea del directorio (p. ej. para cambiar el directorio o cerrar la sesión
        // en medio de la llamada).
        internal Func<string, Task>? AntesDeEncolarReemplazoPrueba { get; init; }

        internal static long CalcularMaxBytesArchivoEditable(int maxBytesSalida)
        {
            long disponible = (long)maxBytesSalida - MargenSalidaBase64;
            if (disponible <= 0)
                return 0;

            // La última línea incompleta admite grupos de 4 caracteres (3 bytes) más su '\n'.
            long resto = disponible % BytesLineaBase64;
            long gruposFinales = resto > 0 ? (resto - 1) / 4 : 0;
            return (disponible / BytesLineaBase64 * BytesArchivoPorLineaBase64) + (gruposFinales * 3);
        }

        [McpServerTool(Name = "ssh_replace_file_content", Destructive = true)]
        [Description("Va por el shell persistente de ssh_exec, en su cola: espera a los comandos en curso y necesita que el login de ese shell termine (si el perfil está roto, ssh_reset_shell con sinPerfil=true). Herramienta canónica y obligatoria para editar parte de un archivo: NUNCA uses sed -i, perl -i, echo >, tee ni heredocs por ssh_exec (salvo un archivo mayor que el límite: ver abajo).\nBusca 'targetContent' en todo el archivo o, con lineaInicio y lineaFin, solo en ese rango, y lo sustituye por 'replacementContent' (obligatorio; para borrar, \"\"). Exige una coincidencia única salvo allowMultiple=true.\nPara varias ediciones del mismo archivo usa SIEMPRE 'ediciones' en una sola llamada: sin rango de líneas, en orden, cada una sobre el resultado de las anteriores, y todas o ninguna (si una no se encuentra o se repite sin allowMultiple, no se escribe nada y el error dice cuál).\nLos saltos '\\r\\n' y '\\n' de los textos se adaptan a los del archivo (CRLF si todos lo son, LF si ninguno). Si mezcla los dos y ningún texto lleva salto (cambios dentro de una línea; varios, con 'ediciones'), se edita conservando el salto de cada línea; si alguno lo lleva, da error sin escribir y hay que repetir con 'saltos', que convierte todo el archivo a ese salto (díselo al usuario antes; para conservar los dos, ssh_write_file: ssh_guide(edicion-grande)). Cualquier otro carácter se busca y se escribe tal cual.\nSolo texto UTF-8 válido (conserva el BOM y, sin 'saltos', los saltos) de hasta 773184 bytes (≈755 KiB, límite fijo): rechaza sin escribir los binarios, otras codificaciones y los mayores. Para esos casos, en orden: ssh_guide(edicion-grande); NUNCA con echo >, tee ni heredocs.\nJusto antes de escribir comprueba que el archivo sigue siendo el que leyó: si otro proceso lo cambió, no escribe y da error (vuelve a intentarlo).\nLa escritura tiene las garantías de ssh_write_file con overwrite=true (atómica, o en el sitio con copia de seguridad, isAtomica=false), el mismo candado y el mismo informe si se interrumpe: ssh_guide(escritura).\nDevuelve ruta (absoluta: la relativa, resuelta con el directorio de trabajo), bytes (tamaño final), reemplazos (el total), isAtomica y mensaje.\nPor HTTP, o con otro texto de destino, no se garantiza el orden; ahí, espera la respuesta antes de lanzar lo que dependa de ella.")]
        public async Task<ResultadoEscritura> ReemplazarContenidoArchivoAsync(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            [Description("Ruta del archivo remoto (absoluta o relativa al directorio de trabajo fijado con ssh_set_cwd, por defecto el directorio de la cuenta en passwd ($HOME); " + DescripcionTilde + ").")] string ruta,
            [Description("Texto exacto a reemplazar (incluyendo espacios e indentación). Obligatorio salvo con 'ediciones'.")] string? targetContent = null,
            [Description("Nuevo texto que reemplazará a targetContent. Obligatorio salvo con 'ediciones' (para borrar targetContent, pásalo vacío: \"\"); si falta, no se escribe nada.")] string? replacementContent = null,
            [Description("Línea inicial (1-indexed) del rango donde buscar targetContent. Opcional: sin lineaInicio ni lineaFin se busca en todo el archivo; si se indica, lineaFin es obligatoria.")] int? lineaInicio = null,
            [Description("Línea final (1-indexed, inclusive) del rango donde buscar targetContent. Opcional: sin lineaInicio ni lineaFin se busca en todo el archivo; si se indica, lineaInicio es obligatoria.")] int? lineaFin = null,
            [Description("Si es true, permite reemplazar si targetContent aparece múltiples veces en el archivo o el rango (reemplaza todas). Por defecto false (falla si hay ambigüedad).")] bool allowMultiple = false,
            [Description("Leer y escribir con sudo (por defecto false).")] bool sudo = false,
            [Description("Varias ediciones del mismo archivo en una llamada, SIN rango de líneas: se aplican en orden, cada una buscada en todo el archivo tal como lo dejaron las anteriores, y todas o ninguna. Lista de {targetContent, replacementContent, allowMultiple (opcional, por defecto false)}; replacementContent es obligatorio en cada una (\"\" para borrar su targetContent). No se combina con targetContent, replacementContent, lineaInicio, lineaFin ni allowMultiple.")] EdicionTexto[]? ediciones = null,
            [Description("Salto de línea: 'crlf' o 'lf'. Opcional: sin él, el texto nuevo lleva el salto del archivo; si el archivo mezcla CRLF y LF, sin él solo se edita cuando ningún texto lleva salto (se conserva el de cada línea) y, si alguno lo lleva, da error sin escribir. Con él, convierte TODO el archivo a ese salto (un '\\r' suelto no se toca; con 'lf', un '\\r' justo antes de un CRLF da error sin escribir) y aplica el reemplazo en la misma escritura. Con 'ediciones', uno para toda la llamada.")] string? saltos = null,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} ruta={ruta} target={targetContent?.Length} replacement={replacementContent?.Length} lineaInicio={lineaInicio} lineaFin={lineaFin} allowMultiple={allowMultiple} sudo={sudo} ediciones={ediciones?.Length} saltos={saltos}");
            // La sesión que había al entrar (Entrar): el atado tras las comprobaciones exige la misma.
            DestinoDeLlamada entrada = gestor.Entrar(destino);
            await ExigirEscrituraPermitidaAsync(entrada.Destino, "ssh_replace_file_content", cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(ruta))
                throw new NativeSshException("La ruta del archivo no puede estar vacía.");

            bool hasEdiciones = ediciones is { Length: > 0 };
            if (hasEdiciones && (targetContent is not null || replacementContent is not null || lineaInicio is not null || lineaFin is not null || allowMultiple))
                throw new NativeSshException("Usa 'ediciones' o targetContent/replacementContent (con lineaInicio, lineaFin y allowMultiple), no los dos a la vez: con 'ediciones', cada edición lleva su targetContent, su replacementContent y su allowMultiple. No se ha enviado nada.");

            if (!hasEdiciones && string.IsNullOrEmpty(targetContent))
                throw new NativeSshException("El texto a reemplazar (targetContent) no puede estar vacío.");

            // Sin replacementContent no se toma "" (borraría targetContent en silencio): para borrar hay que pedirlo.
            if (!hasEdiciones && replacementContent is null)
                throw new NativeSshException("Falta replacementContent: es obligatorio (para borrar targetContent, pásalo vacío: \"\"). No se ha enviado nada.");

            for (int i = 0; hasEdiciones && i < ediciones!.Length; i++)
            {
                EdicionTexto? edicion = ediciones[i];
                if (string.IsNullOrEmpty(edicion?.TargetContent))
                    throw new NativeSshException($"Edición {i + 1} de {ediciones.Length}: su targetContent no puede estar vacío. No se ha enviado nada.");

                if (edicion.ReplacementContent is null)
                    throw new NativeSshException($"Edición {i + 1} de {ediciones.Length}: falta su replacementContent; es obligatorio (para borrar su targetContent, pásalo vacío: \"\"). No se ha enviado nada.");

                ExigirUtf16Valido(edicion.TargetContent, $"El targetContent de la edición {i + 1}");
                ExigirUtf16Valido(edicion.ReplacementContent, $"El replacementContent de la edición {i + 1}");
                if (TapadoSecretos.IsConMarca(edicion.TargetContent) || TapadoSecretos.IsConMarca(edicion.ReplacementContent))
                    throw new NativeSshException(TapadoSecretos.MensajeRechazo($"la edición {i + 1} de {ediciones.Length}"));
            }

            // La marca de un secreto tapado no se escribe: el archivo se quedaría sin el secreto real (TapadoSecretos).
            if (TapadoSecretos.IsConMarca(targetContent))
                throw new NativeSshException(TapadoSecretos.MensajeRechazo("targetContent"));
            if (TapadoSecretos.IsConMarca(replacementContent))
                throw new NativeSshException(TapadoSecretos.MensajeRechazo("replacementContent"));

            bool hasInicio = lineaInicio is not null;
            bool hasFin = lineaFin is not null;
            if (hasInicio != hasFin)
                throw new NativeSshException("Indica lineaInicio y lineaFin juntos (rango de líneas) u omite los dos para buscar en todo el archivo.");

            bool isConRango = hasInicio;
            if (isConRango && lineaInicio < 1)
                throw new NativeSshException("La línea inicial debe ser mayor o igual a 1.");

            if (isConRango && lineaFin < lineaInicio)
                throw new NativeSshException($"La línea final ({lineaFin}) no puede ser menor que la línea inicial ({lineaInicio}).");

            string? separadorPedido = SeparadorPedido(saltos);
            ExigirValorLiteral(ruta, "La ruta");
            ExigirUtf16Valido(targetContent ?? string.Empty, "targetContent");
            // Antes de abrir nada (la ruta relativa puede abrir el shell para saber su $HOME: RutaAbsolutaAsync).
            ExigirUtf16Valido(replacementContent ?? string.Empty, "replacementContent");
            // La lectura y la escritura van en la sesión de la llamada, con cualquier ruta: si se cierra o el destino pasa a
            // otra entre las dos, se rechaza la que falte sin enviar nada a otra sesión.
            SesionDeLlamada llamada = gestor.Atar(entrada);
            Guid grupo = Guid.NewGuid();
            ruta = await ExpandirTildeAsync(llamada, ruta, cancellationToken, "ssh_replace_file_content", "La escritura en", grupo).ConfigureAwait(false);
            _ = await EsperarCambiosDirectorioAsync(llamada, ruta, TimeoutForzado ?? TimeSpan.FromSeconds(TimeoutEscrituraSegundos), cancellationToken).ConfigureAwait(false);
            // Con ruta relativa, la lectura y la escritura van al directorio de ahora aunque otra llamada lo cambie entre las dos
            // (si no, se leería un archivo y se escribiría el de otro directorio): la ruta se resuelve a absoluta con su
            // instantánea, tomada justo tras la espera (sin directorio fijado, con el $HOME que capturó el shell:
            // RutaAbsolutaAsync), y las dos peticiones la llevan (la entrada del protocolo exige que ese
            // directorio siga existiendo y que el shell esté en él).
            InstantaneaDirectorio? instantanea = IsIndependienteDelDirectorio(ruta) ? null : llamada.Sesion.TomarInstantaneaDirectorio();
            ruta = await RutaAbsolutaAsync(llamada, ruta, instantanea, "ssh_replace_file_content", "La escritura en", grupo, cancellationToken).ConfigureAwait(false);
            string rutaEscapada = Escapar(ruta);
            long maxBytesEditable = CalcularMaxBytesArchivoEditable(opciones.MaxBytesSalidaPorPeticion);
            string idMarcas = Guid.NewGuid().ToString("N");
            // Con sudo=true todas las comprobaciones van con sudo: sin él, un archivo en un directorio que el usuario no
            // puede atravesar parece no existir. El base64 se imprime entre marcadores (ver ExtraerArchivoEntreMarcadores)
            // y se lee entero antes del primero, así que el stderr de cat y base64 nunca cae entre ellos. Los marcadores se
            // componen con printf para que su texto literal no aparezca en el propio script. Cada error conocido sale con su
            // código (CodigoErrorLectura) y sin texto: el error de la herramienta lo construye native_ssh con la ruta
            // (MensajeErrorLecturaReplace), nunca con la salida de la lectura, que puede ser el archivo.
            ScriptHerramienta scriptLectura = EnvolverEnBash(PlantillaBash.Crear($$"""
                ruta=$1
                {{DefinicionSinAcceso}}
                if [ ! -e "$ruta" ]; then
                  sin_acceso "$ruta" >/dev/null 2>&1 && exit {{(int)CodigoErrorLecturaEnum.SinAcceso}}
                  exit {{(int)CodigoErrorLecturaEnum.NoExiste}}
                fi
                [ -d "$ruta" ] && exit {{(int)CodigoErrorLecturaEnum.Directorio}}
                [ -f "$ruta" ] || exit {{(int)CodigoErrorLecturaEnum.NoRegular}}
                [ -r "$ruta" ] || exit {{(int)CodigoErrorLecturaEnum.SinPermisoLectura}}
                {{DefinicionCandado}}
                destino=$ruta
                if ! tomar_candado -s 2>/dev/null; then
                  [ "$estado_candado" = sustituido ] && exit {{(int)CodigoErrorLecturaEnum.Sustituido}}
                  exit {{(int)CodigoErrorLecturaEnum.Candado}}
                fi
                tam=$(stat -L -c %s -- "$ruta" 2>/dev/null || stat -L -f %z -- "$ruta" 2>/dev/null)
                [ -z "$tam" ] && exit {{(int)CodigoErrorLecturaEnum.SinTamano}}
                [ "$tam" -gt {{maxBytesEditable}} ] && exit {{(int)CodigoErrorLecturaEnum.DemasiadoGrande}}
                b64=$(cat -- "$ruta" | base64) || exit {{(int)CodigoErrorLecturaEnum.NoLeido}}
                printf '{{PrefijoMarcaBase64}}%s_%s__\n' INICIO {{idMarcas}}
                printf '%s\n' "$b64"
                printf '{{PrefijoMarcaBase64}}%s_%s__ %s\n' FIN {{idMarcas}} "$tam"
                """), sudo, rutaEscapada);

            string sinModificar = $"No se ha modificado '{RutaVisible(ruta)}'.";
            // La lectura previa va por el shell: con herramientaEscritura, la sesión comprueba la dirección de su conexión antes
            // de abrirlo (y de enviarla), y en un destino de solo lectura ni se abre el shell ni se lee nada.
            if (AntesDeEncolarReemplazoPrueba is { } antesLectura)
                await antesLectura("lectura").ConfigureAwait(false);
            // El archivo leído sale de la salida de la lectura en bytes, nunca en un string (LeerArchivoDeLaLectura), y la salida
            // se pone a cero en cuanto se ha extraído y en cualquier otro final de la lectura: que termine con un código
            // distinto de 0, que venza o se cancele (EjecutarHerramientaAsync lanza sin devolver la petición: llega por
            // lecturaCreada), que el shell se pierda o que no se pueda extraer. El registro conserva la petición terminada
            // (ssh_status) y nada la vuelve a leer: sin esto se quedaba con hasta 1 MiB del archivo en base64. Lo leído, su texto,
            // el convertido, el modificado y sus bytes van en búferes que se ponen a cero al soltarlos (TextoBorrable); lo que
            // queda en strings son los textos de la llamada (targetContent, replacementContent, ediciones), que ya llegan así del
            // SDK.
            StrongBox<Peticion?> lecturaCreada = new();
            Peticion peticionLectura;
            byte[] bytesLeidos;
            try
            {
                peticionLectura = await EjecutarHerramientaAsync(llamada, scriptLectura.Script, "ssh_replace_file_content", DescribirHerramienta("ssh_replace_file_content", ruta, "lectura"), grupo, TimeoutLecturaSegundos, _ => sinModificar, cancellationToken, herramientaEscritura: "ssh_replace_file_content", instantanea: instantanea, isDirectorioLibre: instantanea is null, script: scriptLectura, peticionCreada: lecturaCreada).ConfigureAwait(false);
                if (peticionLectura.IsRechazadaSoloLectura)
                    throw new NativeSshException($"La escritura en '{RutaVisible(ruta)}' no se hizo y '{RutaVisible(ruta)}' no se ha modificado. {peticionLectura.Aviso}", new ConexionSoloLecturaException(peticionLectura.IsRechazoSinComprobar));
                if (IsNoEnviadaPorDescarte(peticionLectura))
                    throw ErrorDescartada(peticionLectura);
                if (peticionLectura.IsRechazadaOtraSesion)
                    throw new NativeSshException(MensajeOtraSesionSinTemporal("La lectura previa de", ruta, llamada.Sesion.Destino.Clave, "al empezar la llamada"), new OtraSesionException());
                ExigirCompletada(peticionLectura, _ => sinModificar, isConSalida: false);

                // sudo=true sin sudo en el servidor: el lanzador no ejecutó la lectura. La salida no se enseña (podría ser el
                // archivo), así que lo dice la sesión, que lo sabe al enviarla, y el error es el de la escritura; antes era el
                // genérico de la lectura, que culpaba a la contraseña o a los permisos de sudo.
                if (peticionLectura.CodigoSalida != 0)
                    throw new NativeSshException(peticionLectura.MensajeSinSudoEnElServidor ?? MensajeErrorLecturaReplace(peticionLectura.CodigoSalida, ruta, sudo, maxBytesEditable));

                bytesLeidos = LeerArchivoDeLaLectura(peticionLectura, idMarcas, ruta, llamada.Sesion);
            }
            finally
            {
                lecturaCreada.Value?.Salida.Liberar();
            }

            int convertidos = 0;
            int ocurrencias;
            long bytesEscritos;
            string separador;
            bool isMixtoConservado;
            string idEscritura = Guid.NewGuid().ToString("N");
            ScriptHerramienta scriptEscritura;
            TextoBorrable? original = null;
            TextoBorrable? convertido = null;
            TextoBorrable? modificado = null;
            byte[]? bytesModificados = null;
            try
            {
                original = DecodificarArchivoUtf8(bytesLeidos, ruta);

                // Sin 'saltos', el del archivo; si mezcla CRLF y LF, solo se edita si ningún texto lleva '\n' (no hay salto que
                // elegir; se parte por '\n', como ssh_read_file, y cada salto queda como estaba) y, si alguno lo lleva, error. Con
                // 'saltos', el archivo entero pasa a ese salto y se busca y reemplaza sobre el convertido: la conversión no cambia
                // cuántos '\n' hay, así que las líneas del rango son las mismas que da ssh_read_file sobre el original.
                bool isSinSaltosEnTextos = hasEdiciones ? IsSinSaltos(ediciones!) : !targetContent!.Contains('\n', StringComparison.Ordinal) && !replacementContent!.Contains('\n', StringComparison.Ordinal);
                (separador, isMixtoConservado) = separadorPedido is not null ? (separadorPedido, false) : SeparadorDelArchivo(original.Span, ruta, isSinSaltosEnTextos);
                if (separadorPedido == SaltoLf)
                    ExigirSinCrAntesDeCrlf(original.Span, ruta);

                if (separadorPedido is not null)
                    convertido = ConvertirSaltos(original.Span, separadorPedido, out convertidos);

                ReadOnlySpan<char> textoBase = (convertido ?? original).Span;
                (modificado, ocurrencias) = hasEdiciones
                    ? AplicarEdiciones(textoBase, ediciones!, separador, ruta)
                    : AplicarReemplazo(textoBase, targetContent!, replacementContent!, separador, lineaInicio, lineaFin, allowMultiple, ruta);
                if (isMixtoConservado)
                    ExigirSaltosConservados(original.Span, modificado.Span, ruta);
                else
                    ExigirSoloSaltoUsado(modificado.Span, separador, ruta);

                bytesModificados = GC.AllocateUninitializedArray<byte>(Encoding.UTF8.GetByteCount(modificado.Span), pinned: true);
                _ = Encoding.UTF8.GetBytes(modificado.Span, bytesModificados);
                bytesEscritos = bytesModificados.LongLength;
                // Sus huellas y el base64 del modificado van en el script, en bytes que también se ponen a cero
                // (ScriptHerramienta.Crear).
                scriptEscritura = ScriptEscritura(rutaEscapada, bytesModificados, sudo, isSobrescribir: true, idEscritura, bytesLeidos);
            }
            finally
            {
                modificado?.Dispose();
                convertido?.Dispose();
                original?.Dispose();
                if (bytesModificados is not null)
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytesModificados);
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytesLeidos);
            }

            if (AntesDeEncolarReemplazoPrueba is { } antesEscritura)
                await antesEscritura("escritura").ConfigureAwait(false);
            (Peticion peticionEscritura, InformeEscritura informe) = await EjecutarEscrituraAsync(llamada, scriptEscritura, idEscritura, ruta, "ssh_replace_file_content", DescribirHerramienta("ssh_replace_file_content", ruta, "escritura"), grupo, cancellationToken, instantanea: instantanea, cuandoOtraSesion: "entre la lectura y la escritura", isUltimoPaso: true).ConfigureAwait(false);
            if (peticionEscritura.CodigoSalida == CodigoContenidoNoIntegro)
                throw new NativeSshException(MensajeContenidoNoIntegro(ruta, bytesEscritos, isAnexar: false));

            if (peticionEscritura.CodigoSalida == CodigoSinVerificador)
                throw new NativeSshException(MensajeSinVerificador(ruta, isAnexar: false));

            if (peticionEscritura.CodigoSalida == CodigoEnvioHerramientaIncompleto && informe.IsSinAnuncios)
                throw new NativeSshException(MensajeEnvioHerramientaIncompleto(ruta, isAnexar: false));

            if (sudo && peticionEscritura.CodigoSalida == CodigoSudoYaNoEsta && informe.IsSinAnuncios)
                throw new NativeSshException(ConstructorComando.MensajeSudoYaNoEsta);

            // Sin un sudo que se pueda ejecutar, el lanzador no ejecutó la escritura y escribe siempre MensajeSinSudo: el texto lo
            // da la sesión, con la medida del shell que la envió (otro, si se volvió a abrir tras la lectura), como en la lectura.
            if (sudo && peticionEscritura.CodigoSalida != 0 && peticionEscritura.MensajeSinSudoEnElServidor is { } sinSudo && informe.IsSinAnuncios)
                throw new NativeSshException(sinSudo);

            string cuantas = hasEdiciones ? $"{ediciones!.Length} ediciones, " : string.Empty;
            // El resultado puede quedar por encima del límite de edición (p. ej. al convertir a CRLF un archivo cercano a él): se
            // escribe igual, pero la llamada siguiente ya no podría leerlo, así que la respuesta lo dice.
            string avisoLimite = bytesEscritos > maxBytesEditable
                ? $" El archivo queda con {bytesEscritos.ToString(CultureInfo.InvariantCulture)} bytes, más que el límite de ssh_replace_file_content ({maxBytesEditable.ToString(CultureInfo.InvariantCulture)} bytes): para volver a editarlo, ssh_guide(edicion-grande)."
                : string.Empty;
            return !informe.IsHecha(peticionEscritura.CodigoSalida)
                ? throw new NativeSshException(informe.MensajeError($"Error al escribir el archivo modificado en {RutaVisible(ruta)} (código {peticionEscritura.CodigoSalida}).", ruta, peticionEscritura.CodigoSalida, peticionEscritura.IdTexto))
                : new ResultadoEscritura(RutaEnCampo(ruta), bytesEscritos, ocurrencias, informe.IsAtomica, $"Archivo modificado quirúrgicamente con éxito: {RutaVisible(ruta)} ({cuantas}{ocurrencias} reemplazo(s) realizado(s); {(isMixtoConservado ? SaltoMixtoConservado : DescribirSaltoUsado(separador, convertidos))}).{avisoLimite}{informe.AvisoExito()}{AvisoDelShell(Unir(peticionLectura.Aviso, peticionEscritura.Aviso))}");
        }

        // Una sola edición (targetContent), en todo el archivo o en el rango de líneas: el texto nuevo (a cero al soltarlo) y las
        // apariciones reemplazadas. Las líneas son los tramos entre separadores, como las parte String.Split; el rango va del
        // principio de la línea inicial al final de la final, con su separador (en todo el archivo, hasta el final, como en
        // 'ediciones'). Antes ese separador quedaba fuera, salvo si sin él no aparecía: con un targetContent acabado en salto
        // («clave=0\n») repetido, el de la última línea no se contaba, el otro pasaba por único y se cambiaba sin error; y con
        // allowMultiple el último se quedaba sin cambiar. Solo queda fuera si targetContent es un salto suelto en un rango: es
        // el de entre sus líneas, y el de la última la uniría con la siguiente, que no está en el rango (si no hay otro, sí).
        private static (TextoBorrable Texto, int Ocurrencias) AplicarReemplazo(ReadOnlySpan<char> texto, string targetContent, string replacementContent, string separador, int? lineaInicio, int? lineaFin, bool isAllowMultiple, string ruta)
        {
            bool isConRango = lineaInicio is not null;
            string targetNormalizado = AdaptarSaltos(targetContent, separador);
            string replacementNormalizado = AdaptarSaltos(replacementContent, separador);

            int separadores = ContarApariciones(texto, separador);
            bool hasSaltoFinal = texto.EndsWith(separador, StringComparison.Ordinal);
            int totalLineas = hasSaltoFinal ? Math.Max(0, separadores) : separadores + 1;

            int inicio = lineaInicio ?? 1;
            int fin = lineaFin ?? Math.Max(1, totalLineas);
            if (isConRango && inicio > totalLineas)
                throw new NativeSshException($"La línea inicial ({inicio}) excede el total de líneas del archivo ({totalLineas}).");

            string ambito = isConRango ? $"el rango de líneas {inicio}-{fin}" : "todo el archivo";
            int idxInicio = inicio - 1;
            int idxFin = Math.Max(idxInicio, Math.Min(fin, totalLineas) - 1);

            int desde = idxInicio > 0 ? PosicionSeparador(texto, separador, idxInicio) + separador.Length : 0;
            int hasta = idxFin < separadores ? PosicionSeparador(texto, separador, idxFin + 1) : texto.Length;
            bool isSaltoEntreLineasDelRango = isConRango && targetNormalizado == separador && texto[desde..hasta].Contains(separador, StringComparison.Ordinal);
            if (!isSaltoEntreLineasDelRango && texto[hasta..].StartsWith(separador, StringComparison.Ordinal))
                hasta += separador.Length;

            ReadOnlySpan<char> rango = texto[desde..hasta];
            int ocurrencias = ContarApariciones(rango, targetNormalizado);
            return ocurrencias == 0
                ? throw new NativeSshException(isConRango
                    ? $"No se encontró 'targetContent' en {ambito} de '{RutaVisible(ruta)}'. Revisa la indentación y el rango exacto."
                    : $"No se encontró 'targetContent' en {ambito} '{RutaVisible(ruta)}'. Revisa la indentación y los saltos de línea exactos.")
                : ocurrencias > 1 && !isAllowMultiple
                ? throw new NativeSshException($"Se encontraron {ocurrencias} apariciones de 'targetContent' en {ambito}. Especifica 'allowMultiple=true', amplía targetContent con contexto o acota con lineaInicio/lineaFin.")
                : (Reemplazar(texto, desde, hasta, targetNormalizado, replacementNormalizado, isAllowMultiple), ocurrencias);
        }

        // Varias ediciones (CI5): en orden, cada una en todo el texto que dejaron las anteriores; si una no se encuentra o es
        // ambigua sin su allowMultiple, error sin escribir nada (todas o ninguna). El texto nuevo (a cero al soltarlo, como cada
        // intermedio) y el total de apariciones reemplazadas.
        private static (TextoBorrable Texto, int Ocurrencias) AplicarEdiciones(ReadOnlySpan<char> textoOriginal, EdicionTexto[] ediciones, string separador, string ruta)
        {
            const string NadaEscrito = "No se ha modificado el archivo: con 'ediciones' se aplican todas o ninguna.";
            TextoBorrable texto = TextoBorrable.Unir(textoOriginal, [], []);
            int total = 0;
            try
            {
                for (int i = 0; i < ediciones.Length; i++)
                {
                    EdicionTexto edicion = ediciones[i];
                    string target = AdaptarSaltos(edicion.TargetContent, separador);
                    string reemplazo = AdaptarSaltos(edicion.ReplacementContent!, separador);
                    int ocurrencias = ContarApariciones(texto.Span, target);
                    string cual = $"Edición {i + 1} de {ediciones.Length}";
                    if (ocurrencias == 0)
                        throw new NativeSshException($"{cual}: no se encontró su 'targetContent' en '{RutaVisible(ruta)}' (se busca en todo el archivo, tras aplicar las ediciones anteriores). Revisa la indentación y los saltos de línea exactos. {NadaEscrito}");

                    if (ocurrencias > 1 && !edicion.AllowMultiple)
                        throw new NativeSshException($"{cual}: se encontraron {ocurrencias} apariciones de su 'targetContent' en todo el archivo. Pon allowMultiple=true en esa edición o amplía su targetContent con contexto. {NadaEscrito}");

                    TextoBorrable siguiente = Reemplazar(texto.Span, 0, texto.Longitud, target, reemplazo, edicion.AllowMultiple);
                    texto.Dispose();
                    texto = siguiente;
                    total += ocurrencias;
                }
            }
            catch
            {
                texto.Dispose();
                throw;
            }

            return (texto, total);
        }

        // El texto con 'buscado' reemplazado (la primera aparición o todas) solo dentro de [desde, hasta).
        private static TextoBorrable Reemplazar(ReadOnlySpan<char> texto, int desde, int hasta, string buscado, string reemplazo, bool isTodas)
        {
            ReadOnlySpan<char> rango = texto[desde..hasta];
            int veces = isTodas ? ContarApariciones(rango, buscado) : 1;
            TextoBorrable resultado = new(texto.Length + (veces * (reemplazo.Length - buscado.Length)));
            Span<char> destino = resultado.Span;
            texto[..desde].CopyTo(destino);
            int escritos = desde;
            int pos = 0;
            for (int n = 0; n < veces; n++)
            {
                int encontrado = pos + rango[pos..].IndexOf(buscado, StringComparison.Ordinal);
                rango[pos..encontrado].CopyTo(destino[escritos..]);
                escritos += encontrado - pos;
                reemplazo.CopyTo(destino[escritos..]);
                escritos += reemplazo.Length;
                pos = encontrado + buscado.Length;
            }

            rango[pos..].CopyTo(destino[escritos..]);
            escritos += rango.Length - pos;
            texto[hasta..].CopyTo(destino[escritos..]);
            return resultado;
        }

        // Dónde empieza el separador número 'n' (desde 1), contando sin solaparse de izquierda a derecha, como String.Split.
        private static int PosicionSeparador(ReadOnlySpan<char> texto, string separador, int n)
        {
            int pos = 0;
            for (int k = 1; ; k++)
            {
                int encontrado = pos + texto[pos..].IndexOf(separador, StringComparison.Ordinal);
                if (k == n)
                    return encontrado;
                pos = encontrado + separador.Length;
            }
        }

        private static int ContarApariciones(ReadOnlySpan<char> texto, string buscado)
        {
            int ocurrencias = 0;
            int pos = 0;
            int encontrado;
            while ((encontrado = texto[pos..].IndexOf(buscado, StringComparison.Ordinal)) != -1)
            {
                ocurrencias++;
                pos += encontrado + buscado.Length;
            }

            return ocurrencias;
        }

        private const string PrefijoMarcaBase64 = "__NS_B64_";
        private static readonly SearchValues<byte> CaracteresBase64 = SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/="u8);

        // La lectura previa de ssh_replace_file_content va por el PTY, donde el stderr (avisos de sudo, trabajos en segundo
        // plano...) se mezcla con stdout: un aviso de solo letras se colaría como base64 válido. El script imprime el base64
        // entre una línea "__NS_B64_INICIO_<id>__" y otra "__NS_B64_FIN_<id>__ <tamaño según stat>", con un id aleatorio
        // por petición que nada ajeno puede imitar (y el base64 no contiene '_'). Solo se decodifica lo que hay entre ellas:
        // cada marcador debe aparecer exactamente una vez y en orden, entre ellos solo puede haber base64 y lo decodificado
        // debe medir lo que dijo stat (así tampoco pasa una línea ajena de solo letras ni un archivo que cambió al leerlo).
        // Los marcadores caben de sobra en MargenSalidaBase64.
        // Sobre la salida en bytes, sin los '\r' (la de un PTY lleva CRLF), y nunca en un string: es el archivo en base64. El
        // base64 de entre los marcadores pasa por un búfer del pool que vuelve a cero, y lo decodificado es el archivo, que quien
        // llama pone a cero.
        internal static byte[] ExtraerArchivoEntreMarcadores(ReadOnlySpan<byte> salida, string idMarcas, string ruta)
        {
            byte[] marcaInicio = Encoding.ASCII.GetBytes($"{PrefijoMarcaBase64}INICIO_{idMarcas}__");
            byte[] marcaFin = Encoding.ASCII.GetBytes($"{PrefijoMarcaBase64}FIN_{idMarcas}__ ");
            int desdeContenido = -1;
            int hastaContenido = -1;
            int inicioFin = -1;
            int finFin = -1;
            int inicios = 0;
            int fines = 0;
            int pos = 0;
            while (pos <= salida.Length)
            {
                int salto = salida[pos..].IndexOf((byte)'\n');
                int finLinea = salto < 0 ? salida.Length : pos + salto;
                ReadOnlySpan<byte> linea = salida[pos..finLinea];
                if (linea.SequenceEqual(marcaInicio))
                {
                    inicios++;
                    desdeContenido = finLinea + 1;
                }
                else if (linea.StartsWith(marcaFin))
                {
                    fines++;
                    hastaContenido = pos;
                    (inicioFin, finFin) = (pos, finLinea);
                }

                pos = finLinea + 1;
            }

            string sinEscribir = $"No se ha escrito nada en '{RutaVisible(ruta)}'.";
            if (inicios != 1 || fines != 1 || hastaContenido < desdeContenido)
                throw new NativeSshException($"La lectura de '{RutaVisible(ruta)}' no devolvió su contenido entre los marcadores esperados (inicio: {inicios}, fin: {fines}); ¿se interrumpió o se mezcló otra salida del terminal? {sinEscribir}");

            // Sin el tamaño en el marcador final no se edita: el error lo dice y la traza guarda la línea cruda (no va al mensaje,
            // que no muestra nada de la lectura: puede ser el archivo).
            ReadOnlySpan<byte> cifras = salida[(inicioFin + marcaFin.Length)..finFin];
            if (cifras.IsEmpty || cifras.ContainsAnyExceptInRange((byte)'0', (byte)'9') || !System.Buffers.Text.Utf8Parser.TryParse(cifras, out long tamanoEsperado, out int consumidos) || consumidos != cifras.Length)
            {
                DepuracionInterna.Escribir($"marcador final sin tamaño en la lectura de '{ruta}': línea cruda '{Encoding.UTF8.GetString(salida[inicioFin..finFin])}'");
                throw new NativeSshException($"La lectura de '{RutaVisible(ruta)}' no indicó el tamaño del archivo en su marcador final. {sinEscribir}");
            }

            // Las líneas de entre los marcadores, juntas (sin sus '\n').
            ReadOnlySpan<byte> entre = salida[desdeContenido..hastaContenido];
            // Este búfer y los del archivo decodificado nacen fijados (PoolFijado): sin fijar, el recolector podía moverlos con
            // el archivo dentro y dejar la copia vieja sin borrar.
            byte[] base64 = PoolFijado.Alquilar(Math.Max(1, entre.Length));
            int longitud = 0;
            try
            {
                foreach (byte b in entre)
                    if (b != (byte)'\n')
                        base64[longitud++] = b;

                ReadOnlySpan<byte> contenido = base64.AsSpan(0, longitud);
                if (contenido.ContainsAnyExcept(CaracteresBase64))
                    throw new NativeSshException($"La lectura de '{RutaVisible(ruta)}' tiene texto ajeno al base64 entre sus marcadores (¿avisos de sudo o de otro proceso mezclados con la salida?). {sinEscribir}");

                byte[] bytes = GC.AllocateUninitializedArray<byte>(System.Buffers.Text.Base64.GetMaxDecodedFromUtf8Length(longitud), pinned: true);
                if (System.Buffers.Text.Base64.DecodeFromUtf8(contenido, bytes, out _, out int escritos) != OperationStatus.Done)
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
                    DepuracionInterna.Escribir($"base64 inválido en la lectura de '{ruta}' ({longitud} caracteres)");
                    throw new NativeSshException($"La lectura de '{RutaVisible(ruta)}' no devolvió base64 válido entre sus marcadores (¿avisos de sudo o de otro proceso mezclados con la salida?). {sinEscribir}");
                }

                if (escritos != bytes.Length)
                {
                    byte[] justo = GC.AllocateUninitializedArray<byte>(escritos, pinned: true);
                    bytes.AsSpan(0, escritos).CopyTo(justo);
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
                    bytes = justo;
                }

                if (bytes.LongLength != tamanoEsperado)
                {
                    long leidos = bytes.LongLength;
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
                    throw new NativeSshException($"Se leyeron {leidos} bytes de '{RutaVisible(ruta)}', pero stat indicó {tamanoEsperado}: el archivo cambió mientras se leía o se mezcló otra salida del terminal. {sinEscribir}");
                }

                return bytes;
            }
            finally
            {
                PoolFijado.Devolver(base64);
            }
        }

        // Para las pruebas de la extracción: el texto de la salida, en bytes y sin los '\r', como lo pasa LeerArchivoDeLaLectura.
        internal static byte[] ExtraerArchivoEntreMarcadores(string salida, string idMarcas, string ruta) =>
            ExtraerArchivoEntreMarcadores(Encoding.UTF8.GetBytes(salida.Replace("\r", string.Empty, StringComparison.Ordinal)), idMarcas, ruta);

        // Los errores conocidos de la lectura previa de ssh_replace_file_content: el script sale con estos códigos, sin texto.
        internal enum CodigoErrorLecturaEnum
        {
            NoExiste = 80,
            SinAcceso = 81,
            Directorio = 82,
            NoRegular = 83,
            SinPermisoLectura = 84,
            Candado = 85,
            SinTamano = 86,
            DemasiadoGrande = 87,
            NoLeido = 88,
            Sustituido = 89
        }

        // El error de la lectura previa de ssh_replace_file_content que terminó con un código distinto de 0. Nunca lleva su
        // salida: a partir del marcador de inicio es el archivo en base64, y un 'printf' redefinido en el shell puede dejar
        // el base64 (o el archivo en claro) sin marcadores. Para los errores conocidos, el mensaje que native_ssh construye
        // con el código y la ruta; para cualquier otro código, el código (con sudo=true, también si sudo no llegó a ejecutar
        // la lectura). Con sudo=true y la ruta de sudo medida que ya no es un ejecutable, que sudo ya no está (los códigos de
        // la lectura son del 80 al 89).
        internal static string MensajeErrorLecturaReplace(int codigo, string ruta, bool isSudo, long maxBytesEditable) => codigo == CodigoEnvioHerramientaIncompleto ? MensajeEnvioHerramientaIncompleto(ruta, isAnexar: false) : isSudo && codigo == CodigoSudoYaNoEsta ? ConstructorComando.MensajeSudoYaNoEsta : (CodigoErrorLecturaEnum)codigo switch
        {
            CodigoErrorLecturaEnum.NoExiste => $"Error: el archivo no existe: {RutaVisible(ruta)}",
            CodigoErrorLecturaEnum.SinAcceso => $"Error: sin permiso para acceder a la ruta: {RutaVisible(ruta)} (algún directorio de la ruta no se puede atravesar; prueba con sudo=true).",
            CodigoErrorLecturaEnum.Directorio => $"Error: la ruta es un directorio: {RutaVisible(ruta)}",
            CodigoErrorLecturaEnum.NoRegular => $"Error: {RutaVisible(ruta)} no es un archivo regular (es una FIFO, un socket o un dispositivo): no se lee ni se escribe en él. No se ha modificado.",
            CodigoErrorLecturaEnum.SinPermisoLectura => $"Error: sin permiso de lectura: {RutaVisible(ruta)} (prueba con sudo=true).",
            CodigoErrorLecturaEnum.Candado => $"Error: hay otra escritura, reemplazo o restauración en curso sobre {RutaVisible(ruta)} (otro proceso tiene tomado su candado, flock: otra operación sobre el archivo o un programa que lo tiene abierto con candado, como una aplicación .NET). No se ha modificado: reintenta cuando termine.",
            CodigoErrorLecturaEnum.Sustituido => $"Error: {RutaVisible(ruta)} se sustituyó por otro archivo cada vez que se tomaba su candado. No se ha modificado: reintenta.",
            CodigoErrorLecturaEnum.SinTamano => $"Error: no se pudo obtener el tamaño de: {RutaVisible(ruta)}",
            CodigoErrorLecturaEnum.DemasiadoGrande => $"Error: el archivo {RutaVisible(ruta)} supera el máximo editable con ssh_replace_file_content ({maxBytesEditable} bytes, límite fijo). No se ha modificado. Para un archivo mayor, en este orden: (1) si el cambio es localizado, edítalo con herramientas del servidor por ssh_exec (como sed -i); (2) si no, y puedes emitir el archivo entero en una sola llamada, reescríbelo con UNA ssh_write_file con overwrite=true; (3) solo si no puedes emitirlo entero, escríbelo por partes con ssh_write_file (la primera con overwrite=true y las demás con append=true): NO es atómico y un fallo a mitad deja el archivo a medias. NUNCA con echo >, tee ni heredocs.",
            CodigoErrorLecturaEnum.NoLeido => $"Error: no se pudo leer {RutaVisible(ruta)} (cat o base64 fallaron). No se ha modificado.",
            _ => $"Error al leer el archivo para reemplazo (código {codigo}{(isSudo ? "; con sudo=true, también si sudo no llegó a ejecutar la lectura: contraseña incorrecta o sin permiso de sudo" : string.Empty)}). No se muestra la salida de la lectura, que puede ser el archivo. No se ha modificado '{RutaVisible(ruta)}'."
        };

        // Solo se edita lo que sobrevive a bytes → UTF-8 → bytes: UTF-8 estricto (el BOM se conserva como U+FEFF) y sin NUL. El
        // texto, en un búfer que se pone a cero al soltarlo (TextoBorrable).
        private static TextoBorrable DecodificarArchivoUtf8(byte[] bytes, string ruta)
        {
            int caracteres;
            try
            {
                caracteres = Utf8Estricto.GetCharCount(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                DepuracionInterna.Escribir($"'{ruta}' no es UTF-8 ({bytes.Length} bytes): {ex.GetType().Name}: {ex.Message}");
                throw new NativeSshException($"'{RutaVisible(ruta)}' no es texto UTF-8 válido (¿otra codificación, p. ej. Latin-1, o un archivo binario?): ssh_replace_file_content no lo edita para no corromperlo. No se ha escrito nada.");
            }

            TextoBorrable texto = new(caracteres);
            _ = Utf8Estricto.GetChars(bytes, texto.Span);
            if (texto.Span.Contains('\0'))
            {
                texto.Dispose();
                throw new NativeSshException($"'{RutaVisible(ruta)}' parece un archivo binario (contiene bytes NUL): ssh_replace_file_content no lo edita. No se ha escrito nada.");
            }

            return texto;
        }

        // El archivo leído: la salida de la lectura en bytes, en un búfer del pool que vuelve a cero, sin las secuencias de
        // escape ni los '\r' (ConversorTexto.LimpiarAnsi, como al leerla en texto); nunca en un string, que se quedaba con el
        // archivo en base64 (y sus páginas, sus líneas y su concatenación). Nunca devuelve la cola como si fuera el contenido
        // completo: si se descartó el principio, error, salvo si lo que queda empieza a contar desde la marca de inicio del
        // archivo (con su id aleatorio, una sola vez): lo descartado es anterior a ella, lo que el shell de la sesión escribió
        // antes de que corriera la lectura (la traza de un 'set -xv' con un PS4 largo pasaba del margen), y el archivo
        // entre las marcas está entero (ExtraerArchivoEntreMarcadores comprueba además su tamaño). Si native_ssh ya había descartado la
        // salida (PorQueSinSalida, con la sesión de la petición), error con esa causa.
        private byte[] LeerArchivoDeLaLectura(Peticion peticion, string idMarcas, string ruta, SesionShell sesion)
        {
            int longitud = (int)Math.Min(peticion.Salida.Longitud, int.MaxValue);
            byte[] salida = PoolFijado.Alquilar(Math.Max(1, longitud));
            try
            {
                LecturaSalida lectura = peticion.Salida.Leer(0, salida.AsSpan(0, longitud));
                if (lectura.IsLiberada)
                    throw new NativeSshException($"No se ha escrito nada en '{RutaVisible(ruta)}': no se pudo leer lo que dio la lectura previa, porque {PorQueSinSalida(sesion)}. Repite la llamada con la ruta '{RutaVisible(ruta)}'.");
                int utiles = ConversorTexto.LimpiarAnsi(salida.AsSpan(0, lectura.Copiados));
                Span<byte> texto = salida.AsSpan(0, utiles);
                int sinCr = 0;
                foreach (byte b in texto)
                    if (b != (byte)'\r')
                        texto[sinCr++] = b;
                texto = texto[..sinCr];

                ReadOnlySpan<byte> marcaInicio = Encoding.ASCII.GetBytes($"{PrefijoMarcaBase64}INICIO_{idMarcas}__\n");
                int primera = texto.IndexOf(marcaInicio);
                bool isDescartadoAntesDeLaMarca = primera >= 0 && texto[(primera + 1)..].IndexOf(marcaInicio) < 0;
                return lectura.HasDatosDescartados && !isDescartadoAntesDeLaMarca
                    ? throw new NativeSshException($"La salida superó el máximo de {opciones.MaxBytesSalidaPorPeticion} bytes por petición y se descartó su principio. No se ha escrito nada en '{RutaVisible(ruta)}'.")
                    : ExtraerArchivoEntreMarcadores(texto, idMarcas, ruta);
            }
            finally
            {
                PoolFijado.Devolver(salida);
            }
        }
    }
}
