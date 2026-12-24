using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Transporte;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        [McpServerTool(Name = "ssh_write_file", Destructive = true)]
        [Description("Va por el shell persistente de ssh_exec, en su cola: espera a los comandos en curso y necesita que el login de ese shell termine (si el perfil está roto, ssh_reset_shell con sinPerfil=true). Herramienta canónica y obligatoria para crear, sobrescribir o anexar archivos: NUNCA uses echo >, tee ni heredocs por ssh_exec para escribir un archivo. Hasta 64 MiB por mensaje; por encima de 320 KiB native_ssh sube el contenido por un canal aparte antes de colocarlo, con las mismas garantías. Con herramientas locales y un archivo que ya existe en la máquina local, usa ssh_upload_file.\nPor defecto no sobrescribe: la creación es exclusiva y, si el archivo existe o aparece mientras se escribe, falla sin tocarlo; el archivo nuevo se crea completo de una vez (salvo donde no se pueden crear enlaces duros: isAtomica=false), con los permisos por defecto (umask).\noverwrite=true: escribe un temporal con todos los atributos del original, los comprueba y lo renombra encima (atómico; un enlace simbólico se conserva y se escribe su destino). Si no puede (atributos que no se pueden copiar o comprobar, enlaces duros, directorio sin permiso de escritura), sobrescribe en el sitio con copia de seguridad previa que restaura si algo falla (NO atómico: la respuesta lo dice con isAtomica=false). Sobrescribe archivos de solo lectura propios y, con sudo=true, de cualquier usuario, conservando su modo.\nappend=true anexa al final (no atómico).\nAntes de tocar nada comprueba el tamaño y el sha256 de lo recibido; si no coinciden, falla sin tocar el archivo. Un destino que no es un archivo regular (FIFO, socket, dispositivo) falla sin tocarlo.\nMientras otra escritura, anexado o reemplazo tiene el archivo, las nuevas fallan al momento sin tocarlo: reintenta cuando termine.\nSi la escritura se interrumpe, el error dice en qué estado quedó el archivo y las rutas de la copia y del contenido nuevo.\nDetalle de atributos, candado, escritura en el sitio e interrupciones: ssh_guide(escritura).\nDevuelve ruta (absoluta: la relativa, resuelta con el directorio de trabajo), bytes escritos, isAtomica y mensaje.\nPor HTTP, o con otro texto de destino, no se garantiza el orden; ahí, espera la respuesta antes de lanzar lo que dependa de ella.")]
        public async Task<ResultadoEscritura> EscribirArchivoAsync(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            [Description("Ruta del archivo remoto (absoluta o relativa al directorio de trabajo fijado con ssh_set_cwd, por defecto el directorio de la cuenta en passwd ($HOME); " + DescripcionTilde + ").")] string ruta,
            [Description("Texto que se escribe tal cual, en UTF-8 (para un archivo vacío, \"\"). No sirve para datos binarios.")] string contenido,
            [Description("Sobrescribir si el archivo ya existe (por defecto false). También sobrescribe archivos de solo lectura propios, conservando su modo.")] bool overwrite = false,
            [Description("Anexar al final del archivo existente (por defecto false).")] bool append = false,
            [Description("Ejecutar la escritura con sudo (por defecto false).")] bool sudo = false,
            RequestContext<CallToolRequestParams>? contexto = null,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} ruta={ruta} caracteres={contenido?.Length} overwrite={overwrite} append={append} sudo={sudo}");
            // La sesión que había al entrar (Entrar): el atado tras las comprobaciones exige la misma.
            DestinoDeLlamada entrada = gestor.Entrar(destino);
            await ExigirEscrituraPermitidaAsync(entrada.Destino, "ssh_write_file", cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(ruta))
                throw new NativeSshException("La ruta del archivo no puede estar vacía.");

            // El SDK enlaza un null tal cual (ValidadorArgumentos.IsDelTipo) y escribir "nada" vaciaría el archivo con
            // overwrite=true: un null nunca vacía un archivo, hay que pedirlo con "". Es el único texto obligatorio cuyo null
            // tiene un efecto destructivo (los demás dan el error de su herramienta sin tocar nada).
            if (contenido is null)
                throw new NativeSshException("'contenido' llegó como null: no se ha escrito nada. Para un archivo vacío pasa contenido: \"\".");

            if (overwrite && append)
                throw new NativeSshException("No se puede especificar 'overwrite=true' y 'append=true' simultáneamente.");

            ExigirValorLiteral(ruta, "La ruta");
            // Un contenido grande llega volcado por el transporte a la bandeja (ContenidosEntrantes) y 'contenido' es su marca:
            // solo se usa el volcado de ESTA llamada y solo si 'contenido' es exactamente su marca (fallo cerrado de coherencia).
            ContenidoVolcado? volcado = ContenidosEntrantes.Obtener(contexto?.Items);
            if (volcado is not null || contenido.StartsWith(ContenidosEntrantes.PrefijoMarca, StringComparison.Ordinal))
            {
                if (volcado is null)
                    throw new NativeSshException(ContenidosEntrantes.MensajeSinVolcado);
                if (!string.Equals(contenido, volcado.Marca, StringComparison.Ordinal))
                    throw new NativeSshException(ContenidosEntrantes.MensajeVolcadoSinMarca);
                if (volcado.Rechazo is { } rechazo)
                    throw new NativeSshException(rechazo);
            }
            else
                ExigirUtf16Valido(contenido, "El contenido");

            // La marca de un secreto tapado no se escribe: el archivo se quedaría sin el secreto real (TapadoSecretos). El
            // contenido volcado se recorre en la bandeja, antes de enviar nada.
            if (volcado is null ? TapadoSecretos.IsConMarca(contenido) : TapadoSecretos.IsConMarca(volcado.Archivo, volcado.Longitud))
                throw new NativeSshException(TapadoSecretos.MensajeRechazo("el contenido"));

            SesionDeLlamada llamada = gestor.Atar(entrada);
            Guid grupo = Guid.NewGuid();
            ruta = await ExpandirTildeAsync(llamada, ruta, cancellationToken, "ssh_write_file", "La escritura en", grupo).ConfigureAwait(false);
            _ = await EsperarCambiosDirectorioAsync(llamada, ruta, TimeoutForzado ?? TimeSpan.FromSeconds(TimeoutEscrituraSegundos), cancellationToken).ConfigureAwait(false);
            // Con ruta relativa, el directorio de ahora, el de la sesión de la llamada: su instantánea, justo tras la espera y sin
            // ninguna otra en medio (lo que se comprueba y lo que se usa es ese). De ella (o, sin directorio fijado, del $HOME
            // que capturó el shell: RutaAbsolutaAsync) sale la ruta absoluta que recibe el script; la petición lleva la
            // instantánea, así que la entrada del protocolo exige que ese directorio siga existiendo y que el shell esté en él. Un contenido volcado se coloca después de subirlo: en ese mismo directorio, aunque otra
            // llamada lo cambie durante la subida, como una escritura pequeña y ssh_replace_file_content.
            if (volcado is not null && AntesDeInstantaneaVolcadoPrueba is { } antesDeInstantanea)
                await antesDeInstantanea().ConfigureAwait(false);
            InstantaneaDirectorio? instantanea = IsIndependienteDelDirectorio(ruta) ? null : llamada.Sesion.TomarInstantaneaDirectorio();
            ruta = await RutaAbsolutaAsync(llamada, ruta, instantanea, "ssh_write_file", "La escritura en", grupo, cancellationToken).ConfigureAwait(false);
            if (volcado is not null)
                return await EscribirVolcadoConFinalAsync(llamada, ruta, instantanea, volcado, overwrite, append, sudo, cancellationToken).ConfigureAwait(false);

            // El contenido en UTF-8, a cero en cuanto está en el script (sus datos, en base64 en bytes que también se ponen a
            // cero: ScriptHerramienta.Crear); 'contenido' es el string del SDK, que native_ssh no puede borrar.
            byte[] bytesUtf8 = Encoding.UTF8.GetBytes(contenido);
            long bytes = bytesUtf8.Length;
            string rutaEscapada = Escapar(ruta);
            string idMarcas = Guid.NewGuid().ToString("N");

            // Anexar: el fragmento se decodifica en un temporal propio y se verifica (verificar_contenido) antes de abrir el
            // archivo, que se crea si no existía: con el contenido desviado no se toca ni se crea. Se verifica el fragmento, no
            // el archivo tras anexarlo (otro proceso puede estar anexando a la vez y el candado no lo impide si no lo toma). El
            // archivo se abre antes de anunciar que se anexa, para que un fallo normal al abrirlo (permiso denegado) no se
            // describa como una muerte a mitad del anexado.
            // Con ruta absoluta (la pedida: sin instantánea) no depende del directorio de trabajo: se escribe aunque ese ya no
            // exista (EjecutarEscrituraAsync).
            ContadorSaltos saltos = new();
            ScriptHerramienta script;
            try
            {
                saltos.Sumar(bytesUtf8);
                script = append
                    ? ScriptAnexado(rutaEscapada, idMarcas, new ArgumentosScript().HuellaDe(bytesUtf8, isConTamano: true), sudo, bytesUtf8, origenEscapado: null)
                    : ScriptEscritura(rutaEscapada, bytesUtf8, sudo, overwrite, idMarcas, isContarSaltosPrevios: overwrite);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytesUtf8);
            }

            (Peticion peticion, InformeEscritura informe) = await EjecutarEscrituraAsync(llamada, script, idMarcas, ruta, "ssh_write_file", DescribirHerramienta("ssh_write_file", ruta), grupo, cancellationToken, instantanea: instantanea, isUltimoPaso: true).ConfigureAwait(false);
            return ResultadoDeEscritura(peticion, informe, ruta, bytes, saltos, append, sudo);
        }

        // El campo 'ruta' de la respuesta de las escrituras (JSON): la ruta sin escapar, tapada como en RutaVisible (con los
        // secretos de la llamada y de las abiertas, viéndolos a través de un control o de una secuencia de escape). Con una
        // relativa lleva el directorio de trabajo, que da el servidor y admite un tabulador o un salto en su nombre
        // (RechazoDirectorioFisico): el JSON los escapa y la respuesta ya no reconocería un secreto partido por ellos.
        private static string RutaEnCampo(string ruta) => FiltroTapado.TaparAntesDeTransformar(ruta);

        // El resultado de la petición de una escritura de ssh_write_file (por el shell o la colocación de un contenido volcado):
        // los mismos códigos dan los mismos mensajes; un error se lanza. El mensaje dice cuántos saltos CRLF y LF tiene lo
        // escrito (lo anexado, al anexar) y, al sobrescribir, si cambiaron de tipo (AvisoSaltosPrevios).
        // Sin un sudo que se pueda ejecutar, el lanzador no ejecutó nada: el error lo da la sesión, que sabe si no está o si está y
        // no se puede ejecutar (el lanzador solo escribe MensajeSinSudo).
        private static ResultadoEscritura ResultadoDeEscritura(Peticion peticion, InformeEscritura informe, string ruta, long bytes, ContadorSaltos saltos, bool isAppend, bool isSudo) =>
            isSudo && peticion.CodigoSalida != 0 && peticion.MensajeSinSudoEnElServidor is { } sinSudo && informe.IsSinAnuncios
                ? throw new NativeSshException(sinSudo)
                : isSudo && peticion.CodigoSalida == CodigoSudoYaNoEsta && informe.IsSinAnuncios
                ? throw new NativeSshException(ConstructorComando.MensajeSudoYaNoEsta)
                : peticion.CodigoSalida == CodigoContenidoNoIntegro
                ? throw new NativeSshException(MensajeContenidoNoIntegro(ruta, bytes, isAppend))
                : peticion.CodigoSalida == CodigoSinVerificador
                ? throw new NativeSshException(MensajeSinVerificador(ruta, isAppend))
                : peticion.CodigoSalida == CodigoEnvioHerramientaIncompleto && informe.IsSinAnuncios
                ? throw new NativeSshException(MensajeEnvioHerramientaIncompleto(ruta, isAppend))
                : !informe.IsHecha(peticion.CodigoSalida)
                ? throw new NativeSshException(informe.MensajeError($"Fallo al escribir en {RutaVisible(ruta)} (código {peticion.CodigoSalida}).", ruta, peticion.CodigoSalida, peticion.IdTexto))
                : isAppend
                    ? new ResultadoEscritura(RutaEnCampo(ruta), bytes, null, false, $"Contenido anexado correctamente a: {RutaVisible(ruta)} ({bytes} bytes; {DescribirSaltosEscritos(saltos)}).{informe.AvisoSinCandado()}{informe.AvisoVerificacion()}{AvisoDelShell(peticion.Aviso)}")
                    : new ResultadoEscritura(RutaEnCampo(ruta), bytes, null, informe.IsAtomica, $"Archivo escrito correctamente: {RutaVisible(ruta)} ({bytes} bytes; {DescribirSaltosEscritos(saltos)}).{AvisoSaltosPrevios(informe.SaltosPrevios, saltos)}{informe.AvisoExito()}{AvisoDelShell(peticion.Aviso)}");

        // El script de anexado de ssh_write_file: el fragmento llega en base64 por la entrada (contenido) o, con
        // origenEscapado (un contenido volcado), es el temporal ya subido al servidor, que se copia al fragmento y se borra al
        // terminar el anexado.
        // La ruta es absoluta (RutaAbsolutaAsync): no depende del directorio de trabajo (EnvolverEnBash).
        // huellaContenido: la de lo que se anexa ("<bytes> <sha256> '<cksum> <bytes>'"), ya en los bytes de los argumentos; la
        // ruta va delante y el origen detrás (ArgumentosScript: las huellas no pasan por un string).
        private static ScriptHerramienta ScriptAnexado(string rutaEscapada, string idMarcas, ArgumentosScript huellaContenido, bool isSudo, byte[]? contenido, string? origenEscapado)
        {
            string llenar = origenEscapado is null ? "base64 -d > \"$fragmento\" || exit 1" : "command cat -- \"$origen\" > \"$fragmento\" || exit 1";
            string borrarOrigen = origenEscapado is null ? string.Empty : "command rm -f -- \"$origen\"";
            string origen = origenEscapado is null ? string.Empty : $" {origenEscapado}";
            return EnvolverEnBash(PlantillaBash.Crear($$"""
                    ruta=$1
                    tam_esperado=$2
                    sha_esperado=$3
                    cksum_esperado=$4
                    origen=${5:-}
                    marca={{idMarcas}}
                    {{DefinicionAnunciar}}
                    {{DefinicionVerificarContenido}}
                    if [ -d "$ruta" ]; then
                      printf 'Error: la ruta es un directorio: %s\n' "$ruta" >&2
                      exit 1
                    fi
                    if [ -e "$ruta" ] && [ ! -f "$ruta" ]; then
                      {{ErrorNoRegular}}
                    fi
                    {{SustitucionLiteral("dir", "dirname -- \"$ruta\"")}}
                    fragmento=$(command mktemp -- "${TMPDIR:-/tmp}/.ns_anexo.XXXXXX" 2>/dev/null) || fragmento=$(command mktemp -- "$dir/.ns_anexo.XXXXXX" 2>/dev/null) || {
                      printf 'Error: no se pudo crear el archivo temporal del fragmento en %s ni en %s. No se ha anexado nada.\n' "${TMPDIR:-/tmp}" "$dir" >&2
                      exit 1
                    }
                    trap 'command rm -f -- "$fragmento"' EXIT
                    {{llenar}}
                    verificar_contenido "$fragmento" || { [ "$?" = 2 ] && exit {{CodigoSinVerificador}}; exit {{CodigoContenidoNoIntegro}}; }
                    anunciar verificacion "$verificacion"
                    {{DefinicionCandado}}
                    destino=$ruta
                    anexar=si
                    tomar_candado -x || exit 1
                    anunciar candado "$estado_candado"
                    anunciar fase anexando
                    command cat -- "$fragmento" >&"$candado" || exit 1
                    anunciar fase anexado
                    {{borrarOrigen}}
                    """), isSudo, new ArgumentosScript().Texto(rutaEscapada).Texto(" ").Anadir(huellaContenido).Texto(origen), contenido);
        }

        // Script común de ssh_write_file (sin append) y ssh_replace_file_content:
        // - todo el script (comprobaciones incluidas) se ejecuta con el mismo privilegio: con sudo=true, un único 'sudo bash';
        // - un enlace simbólico se resuelve (readlink -f) y se escribe en su destino, nunca se sustituye el enlace;
        // - el temporal se crea con mktemp (0600) en el directorio del destino resuelto o, si el directorio no admite
        //   escritura y el archivo existe, en ${TMPDIR:-/tmp}, y se sobrescribe en el sitio;
        // - un destino que existe y no es un archivo regular (FIFO, socket, dispositivo) se rechaza sin tocarlo;
        // - archivo existente: el temporal recibe todos los atributos del original (conservar_atributos) y se renombra
        //   encima; si no se pueden copiar y comprobar (propietario ajeno sin sudo, cp que no es de GNU, contexto SELinux
        //   que no se puede asignar...) o hay enlaces duros, se escribe en el sitio (no atómico);
        // - ssh_replace_file_content (contenidoLeido): justo antes de colocar, el destino debe seguir siendo el que se leyó
        //   ($3 = sha256, $4 = suma y bytes de cksum); si cambió o desapareció, no se escribe;
        // - archivo nuevo: permisos por la umask del usuario ($2); sin sobrescribir, creación exclusiva con ln (o noclobber);
        // - anuncia (InformeEscritura, con idMarcas) las rutas del temporal y de la copia de seguridad en cuanto las crea, cada
        //   fase de la colocación y, al salir, la última otra vez con lo demás, para que un error por tiempo agotado o
        //   cancelación diga qué pasó con el archivo.
        internal static ScriptHerramienta ScriptEscritura(string rutaEscapada, byte[] contenido, bool isSudo, bool isSobrescribir, string idMarcas, byte[]? contenidoLeido = null, bool isContarSaltosPrevios = false)
        {
            // Las dos huellas, la de lo leído ("<sha256> '<cksum> <bytes>'"; sin lectura, dos palabras vacías) y la de lo que se
            // manda ("<bytes> <sha256> '<cksum> <bytes>'"), se escriben en los bytes de los argumentos sin pasar por un string.
            ArgumentosScript huellas = contenidoLeido is null ? new ArgumentosScript().Texto("'' ''") : new ArgumentosScript().HuellaDe(contenidoLeido, isConTamano: false);
            return ScriptColocacion(rutaEscapada, isSudo, isSobrescribir, idMarcas, huellas.Texto(" ").HuellaDe(contenido, isConTamano: true), contenido, origenEscapado: null, isContarSaltosPrevios);
        }

        // El error de una escritura cuyo contenido no llegó íntegro al script: no se tocó el archivo.
        internal static string MensajeContenidoNoIntegro(string ruta, long bytes, bool isAnexar) =>
            $"Error: el contenido no llegó íntegro al script de escritura en el servidor (no tenía los {bytes} bytes enviados, o su sha256 no coincidía): algo en el shell de la sesión, como una función o un alias (p. ej. de printf o de command), alteró lo que se le pasó. {(isAnexar ? $"No se ha anexado nada a '{RutaVisible(ruta)}'." : $"No se ha modificado '{RutaVisible(ruta)}'.")} Revisa las funciones y alias del shell (p. ej. con ssh_reset_shell, o con sinPerfil=true si vienen del perfil) y vuelve a intentarlo.";
    }
}
