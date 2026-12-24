using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Buffers;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Seguridad;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    // ssh_upload_file y ssh_download_file: copian archivos entre la bandeja local (BandejaLocal) y el servidor sin
    // que el contenido pase por el contexto del cliente, también binarios y grandes.
    // - Asíncronas como ssh_exec: la transferencia es una petición del registro (Peticion.Transferencia) que sigue en segundo
    //   plano si no termina en esperarSegundos; ssh_output con su id espera el final y da el resultado, ssh_cancel la corta y
    //   borra los temporales, y ssh_status lleva su progreso.
    // - Por trozos (TrozosTransferencia) y en flujo, por sftp o, si el servidor no tiene sftp, por canales exec con dd; con
    //   1 a CanalesTransferencia canales a la vez (TransferirTrozosAsync).
    // - Reanudación: un corte (conexión, plazo, cierre de native_ssh) conserva el temporal (remoto al subir, en la bandeja al
    //   bajar), con un nombre que sale de la sesión y de la ruta absoluta (al bajar, del nombre local); la siguiente
    //   transferencia con ese mismo nombre reaprovecha los trozos cuyo
    //   sha256 cuadra y envía solo los demás. Al final se comprueba siempre el sha256 completo.
    // - Subida: el temporal remoto se coloca con el script de ssh_write_file (ScriptColocacion), con sus
    //   garantías: candado, atributos, escritura en el sitio con copia, sudo, verificación y mensajes ante interrupciones.
    public sealed partial class HerramientasSsh
    {
        private const string HerramientaSubida = "ssh_upload_file";
        private const string HerramientaBajada = "ssh_download_file";
        private const int TimeoutScriptsTransferenciaSegundos = 600;
        private const string ExtensionParcialLocal = ".ns_parcial";

        // Transferencias en curso por temporal (remoto: clave de sesión y nombre; local: ruta), con el id de su petición: dos a
        // la vez sobre el mismo temporal se pisarían. Del proceso entero (las instancias de HerramientasSsh son por llamada).
        private static readonly ConcurrentDictionary<string, string> TemporalesEnUso = new(StringComparer.Ordinal);

        // La reserva de un temporal (TemporalesEnUso) para la transferencia de una petición: la toma si está libre; quién la tiene;
        // y soltarla. Una transferencia la suelta antes de publicar su final (quien lo lee puede repetirla en seguida, como pide
        // el error de una cortada, sin chocar con ella) y otra vez al terminar, por si algo falló antes: solo si sigue siendo
        // suya, porque entre medias otra pudo tomarla.
        internal static bool TomarTemporal(string clave, string idPeticion) => TemporalesEnUso.TryAdd(clave, idPeticion);

        internal static string? ReservaDeTemporal(string clave) => TemporalesEnUso.GetValueOrDefault(clave);

        internal static void SoltarTemporal(string clave, string idPeticion)
        {
            DepuracionInterna.Escribir($"suelta la reserva {clave} (petición {idPeticion})");
            _ = TemporalesEnUso.TryRemove(new KeyValuePair<string, string>(clave, idPeticion));
        }

        // Solo para pruebas: otra exclusión de los temporales locales, como la de otro proceso de native_ssh con la misma
        // bandeja (su clave lleva esto detrás), y una espera justo antes de colocar una bajada ya comprobada (para que otro
        // «proceso» baje entonces al mismo nombre).
        internal string ExclusionLocalPrueba { get; init; } = string.Empty;
        internal Func<Task>? AntesDeColocarBajadaPrueba { get; init; }

        // Solo para pruebas: se llama (y se espera) justo antes de mirar con su sha256 cada trozo que una bajada ya tiene entero
        // en su temporal local, con el trozo, y antes del sha256 del archivo bajado entero, con -1: para colocar ahí lo que en
        // producción coincide con ese cálculo (ssh_cancel, ssh_disconnect).
        internal Func<int, Task>? AntesDeSha256LocalPrueba { get; init; }

        // Solo para pruebas: se llama (y se espera) justo antes de colocar una bajada, ya mirada por última vez la cancelación:
        // para colocar ahí lo que en producción solo coincide con la colocación (un ssh_cancel que llega mientras coloca).
        internal Func<Task>? AlColocarBajadaPrueba { get; init; }

        // Solo para pruebas: se llama (y se espera) justo después de publicar el final de una subida o de una bajada (lo que
        // leen ssh_output, ssh_cancel y ssh_status), con su petición: abre la ventana entre ese final y lo que venga después.
        internal Func<Peticion, Task>? TrasPublicarFinalPrueba { get; init; }

        private Task TrasPublicarFinalAsync(Peticion peticion) => TrasPublicarFinalPrueba?.Invoke(peticion) ?? Task.CompletedTask;

        // Solo para pruebas: se llama (y se espera) en el catch de una transferencia cortada (una subida, una bajada o el volcado
        // de una escritura grande), ya resuelto su temporal y justo antes de soltar lo suyo y publicar su final, con su petición.
        // Retenerla ahí deja ver si alguien (ssh_disconnect) responde antes de ese final; lanzar ahí, qué pasa si el catch falla
        // antes de publicarlo.
        internal Func<Peticion, Task>? AntesDeFinalizarCortePrueba { get; init; }

        private Task AntesDeFinalizarCorteAsync(Peticion peticion) => AntesDeFinalizarCortePrueba?.Invoke(peticion) ?? Task.CompletedTask;

        // Solo para pruebas: se llama (y se espera) al empezar a resolver el temporal remoto de una subida cortada
        // (ResolverParcialRemotoAsync: conservarlo o borrarlo), con su ruta. Es lo que protege la reserva de la subida.
        internal static readonly AsyncLocal<Func<string, Task>?> AlResolverParcialRemotoPrueba = new();

        // Solo para pruebas: se llama (y se espera) con el temporal de una subida cancelada justo antes de mandar su borrado, ya
        // comprobado que la sesión no se ha cerrado y sigue conectada. Por flujo (AsyncLocal).
        internal static readonly AsyncLocal<Func<string, Task>?> AntesDeBorrarParcialPrueba = new();

        // El plazo en el servidor del borrado de un temporal por un canal de control (el límite local es algo mayor). Solo para
        // pruebas, otro (PlazoBorradoParcialPrueba, por flujo), para que venza sin esperar los 20 s.
        internal static readonly AsyncLocal<TimeSpan?> PlazoBorradoParcialPrueba = new();

        private static TimeSpan PlazoBorradoParcial => PlazoBorradoParcialPrueba.Value ?? TimeSpan.FromSeconds(20);

        // Solo para pruebas: si la petición tiene tomada alguna reserva de temporal (TemporalesEnUso).
        internal static bool HasReserva(string idPeticion) => TemporalesEnUso.Values.Contains(idPeticion);

        private const string DescripcionEsperarTransferencia = "Cuánto esperar el resultado antes de responder, entre 0 y 120 segundos. Si no ha terminado, responde con estado 'Ejecutando' y su id, y la transferencia sigue en segundo plano: espera el final con ssh_output (con su id y esperarSegundos), mira el progreso con ssh_status o córtala con ssh_cancel.";
        private const string DescripcionTimeoutTransferencia = "Tiempo máximo de la transferencia entera, entre 1 y 3600 segundos. Al agotarse se corta y conserva lo transferido para reanudar.";

        [McpServerTool(Name = "ssh_upload_file", Destructive = true)]
        [Description("Herramienta canónica y obligatoria para copiar al servidor un archivo que YA está en la máquina local (binarios, grandes o cualquier otro): el contenido NO pasa por tu contexto. Lo copia tal cual, sin tapar (un secreto dentro de un .env llega intacto), y ya compara el sha256: no hace falta leerlo ni calcular su hash para comprobarlo. Úsala SOLO si tienes herramientas locales para crear o copiar ese archivo en la bandeja de envío; si solo tienes las herramientas de native_ssh, NO puedes crear ni leer archivos de la bandeja: escribe el archivo con ssh_write_file. NUNCA copies un archivo local al servidor con base64, cat ni heredocs por ssh_exec, ni lo leas para pasar su contenido a ssh_write_file: súbelo con esta herramienta. Solo lee de la bandeja de envío local: el directorio send dentro de la bandeja de native_ssh (<temporal del sistema>/native_ssh-<usuario>/send, o NATIVE_SSH_BANDEJA/send); copia antes ahí el archivo con las herramientas de tu cliente y da su nombre relativo en nombreLocal (nada fuera de la bandeja: ni rutas absolutas ni '..' que salgan de ella, ni enlaces simbólicos). Va por canales aparte (sftp, o canales exec con dd si el servidor no tiene sftp), no por el shell de ssh_exec; la colocación final sí va por su cola, como ssh_write_file, detrás de lo que llegó antes, pero lo que llega después no la espera (la subida puede tardar): si depende del archivo subido, espera a su final con ssh_output. Por defecto no sobrescribe: si el archivo remoto existe, falla sin subir nada. Coloca el archivo con las mismas garantías que ssh_write_file: temporal y renombrado atómico (o en el sitio, con copia del original y restauración si se interrumpe, cuando hay que conservar enlaces duros o atributos que el renombrado no conserva), atributos del original conservados con overwrite=true, candado frente a otras escrituras, sudo=true para destinos de root (la contraseña de sudo la pide la petición interna de la colocación: envíala con ssh_input y secreto=true al id que muestra ssh_status), y sha256 del archivo completo comprobado en el servidor antes de colocarlo (sin sha256sum ni busybox en el servidor, el cksum o solo el tamaño, y la respuesta dice que NO se verificó con sha256). Si se corta (conexión, plazo, cierre de native_ssh), lo subido se conserva en el servidor (/var/tmp/native_ssh-<usuario>/subidas, solo de tu usuario): repetir la llamada con la ruta absoluta que da su error reanuda y envía solo los trozos que faltan o cambiaron (no hay transferencia por diferencias más fina que el trozo). ssh_cancel la corta y borra lo subido (no si la conexión ya cayó o va ya a un destino de solo lectura: el error dice qué queda). Tamaño máximo: NATIVE_SSH_MAX_BYTES_TRANSFERENCIA (por defecto 512 MiB). En un destino de solo lectura se rechaza sin enviar nada. Asíncrona como ssh_exec: si no termina en esperarSegundos, responde con estado 'Ejecutando' y su id, y sigue en segundo plano. La respuesta trae dos bloques, como ssh_exec: el control (JSON con id, estado y aviso con el progreso) y el resultado (rutas, bytes, sha256, vía, si se reanudó y qué se verificó).")]
        public async Task<CallToolResult> SubirArchivoAsync(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            [Description("Nombre del archivo dentro de la bandeja de envío local (send), relativo (p. ej. 'app.tar.gz' o 'build/app.tar.gz').")] string nombreLocal,
            [Description("Ruta del archivo en el servidor (absoluta o relativa al directorio de trabajo fijado con ssh_set_cwd, por defecto el directorio de la cuenta en passwd ($HOME); " + DescripcionTilde + "), incluido su nombre.")] string ruta,
            [Description("Sobrescribir si el archivo ya existe (por defecto false). Conserva los atributos del original, como ssh_write_file.")] bool overwrite = false,
            [Description("Colocar el archivo con sudo (por defecto false), para destinos que exigen root. La subida va a un temporal tuyo y solo la colocación usa sudo.")] bool sudo = false,
            [Description(DescripcionTimeoutTransferencia)] int timeoutSegundos = 1800,
            [Description(DescripcionEsperarTransferencia)] int esperarSegundos = 20,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} nombreLocal={nombreLocal} ruta={ruta} overwrite={overwrite} sudo={sudo} timeoutSegundos={timeoutSegundos} esperarSegundos={esperarSegundos}");
            ExigirArgumentosTransferencia(ruta, nombreLocal, timeoutSegundos);
            // La sesión que había al entrar (Entrar): el atado tras la comprobación de solo lectura exige la misma.
            DestinoDeLlamada entrada = gestor.Entrar(destino);
            await ExigirEscrituraPermitidaAsync(entrada.Destino, HerramientaSubida, cancellationToken).ConfigureAwait(false);
            BandejaLocal bandeja = PrepararBandeja();
            string rutaLocal = bandeja.Resolver(bandeja.Envio, nombreLocal, "nombreLocal", isCrearDirectorios: false);
            SafeFileHandle local = BandejaLocal.AbrirParaLeer(rutaLocal, nombreLocal, out long tamano);
            bool isEntregado = false;
            try
            {
                if (tamano > opciones.MaxBytesTransferencia)
                    throw new NativeSshException($"'{nombreLocal}' ocupa {tamano} bytes, más que el máximo de una transferencia ({opciones.MaxBytesTransferencia} bytes; lo fija {OpcionesNativeSsh.VariableMaxBytesTransferencia}). No se ha subido nada.");

                // La sesión de la llamada: la ruta, el $HOME de '~', la transferencia y la colocación van en ella.
                SesionDeLlamada llamada = gestor.Atar(entrada);
                Guid grupo = Guid.NewGuid();
                (ruta, InstantaneaDirectorio? instantanea) = await ConCanalDeTransferenciaAsync(llamada, FijarRutaTransferenciaAsync(llamada, ruta, HerramientaSubida, grupo, cancellationToken)).ConfigureAwait(false);
                // Sin sudo en el servidor, ni se registra la transferencia ni se prepara ni se sube nada.
                if (sudo)
                    await ConCanalDeTransferenciaAsync(llamada, ExigirSudoEnElServidorAsync(llamada, ruta, HerramientaSubida, "La subida a", grupo, cancellationToken)).ConfigureAwait(false);
                EstadoTransferencia estado = new(HerramientaSubida, rutaLocal, ruta, TimeProvider.System);
                estado.FijarTotal(tamano);
                Peticion peticion = gestor.RegistrarTransferencia(llamada, estado, TimeSpan.FromSeconds(timeoutSegundos), grupo);
                peticion.FijarAvisoEnCurso(() => DescribirEnCurso(peticion, estado));
                isEntregado = true;
                _ = Task.Run(() => ConFinalAsync(peticion, estado, null, () => SubirEnSegundoPlanoAsync(peticion, llamada, estado, ruta, instantanea, local, overwrite, sudo, grupo, timeoutSegundos)), CancellationToken.None);
                return await ResponderTransferenciaAsync(peticion, esperarSegundos, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (!isEntregado)
                    local.Dispose();
            }
        }

        // Destructiva: con overwrite=true sustituye un archivo de la bandeja de recepción.
        [McpServerTool(Name = "ssh_download_file", Destructive = true)]
        [Description("Herramienta canónica y obligatoria para copiar un archivo del servidor a la máquina local (binarios, grandes, o para leerlo o usarlo con tus herramientas locales): el contenido NO pasa por tu contexto. Lo copia tal cual, sin tapar (un secreto dentro de un .env llega intacto a la bandeja). Úsala SOLO si tienes herramientas locales para leer o usar ese archivo desde la bandeja de recepción; si solo tienes las herramientas de native_ssh, NO puedes leer archivos de la bandeja: lee el archivo con ssh_read_file (por tramos) o ssh_search y, si es la salida de un comando, con guardarSalida en ssh_exec. NUNCA traigas un archivo a local con base64 ni cat por ssh_exec, ni copiando a mano lo que devuelve ssh_read_file. Solo escribe en la bandeja de recepción local: el directorio recv dentro de la bandeja de native_ssh (<temporal del sistema>/native_ssh-<usuario>/recv, o NATIVE_SSH_BANDEJA/recv); da en nombreLocal un nombre relativo dentro de ella (crea los subdirectorios que falten; nada fuera de la bandeja ni a través de enlaces simbólicos). La bandeja es un directorio TEMPORAL que el sistema vacía (en Linux suele ser tmpfs y se borra al reiniciar): si lo bajado debe quedarse, cópialo después a su sitio con las herramientas de tu cliente. Va por canales aparte (sftp, o canales exec con dd si el servidor no tiene sftp), no por el shell de ssh_exec, y no modifica el servidor (se permite en destinos de solo lectura); no usa sudo: sin permiso de lectura falla. Por defecto no sobrescribe: si el archivo local existe, falla sin bajar nada. Escribe en un temporal de la bandeja y lo renombra al final (atómico), tras comprobar el sha256 del archivo completo contra el del servidor (sin sha256sum ni busybox en el servidor solo se comprueba el tamaño, y la respuesta dice que NO se verificó). Si se corta (conexión, plazo, cierre de native_ssh), lo bajado se conserva en la bandeja (temporal oculto en recv.parcial, junto a recv en la bandeja): repetir la llamada con la ruta absoluta que da su error reanuda y baja solo los trozos que faltan o cambiaron (con overwrite=true, un archivo local anterior con el mismo nombre también sirve de base). ssh_cancel la corta y borra lo bajado (no un temporal que tenga abierto otra bajada: el error dice qué queda). Tamaño máximo: NATIVE_SSH_MAX_BYTES_TRANSFERENCIA (por defecto 512 MiB). Asíncrona como ssh_exec: si no termina en esperarSegundos, responde con estado 'Ejecutando' y su id, y sigue en segundo plano. La respuesta trae dos bloques, como ssh_exec: el control (JSON con id, estado y aviso con el progreso) y el resultado (ruta local absoluta, bytes, sha256, vía, si se reanudó y qué se verificó).")]
        public async Task<CallToolResult> BajarArchivoAsync(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            [Description("Ruta del archivo en el servidor (absoluta o relativa al directorio de trabajo fijado con ssh_set_cwd, por defecto el directorio de la cuenta en passwd ($HOME); " + DescripcionTilde + ").")] string ruta,
            [Description("Nombre del archivo dentro de la bandeja de recepción local (recv), relativo (p. ej. 'informe.pdf' o 'logs/app.log').")] string nombreLocal,
            [Description("Sobrescribir si el archivo local ya existe (por defecto false).")] bool overwrite = false,
            [Description(DescripcionTimeoutTransferencia)] int timeoutSegundos = 1800,
            [Description(DescripcionEsperarTransferencia)] int esperarSegundos = 20,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} ruta={ruta} nombreLocal={nombreLocal} overwrite={overwrite} timeoutSegundos={timeoutSegundos} esperarSegundos={esperarSegundos}");
            ExigirArgumentosTransferencia(ruta, nombreLocal, timeoutSegundos);
            if (opciones.ErrorReservarBajadas is { } errorReservar)
                throw new NativeSshException(errorReservar);
            BandejaLocal bandeja = PrepararBandeja();
            string rutaLocal = bandeja.Resolver(bandeja.Recepcion, nombreLocal, "nombreLocal", isCrearDirectorios: true);
            if (Directory.Exists(rutaLocal))
                throw new NativeSshException($"'{nombreLocal}' es un directorio en la bandeja de recepción: indica el nombre del archivo.");
            if (!overwrite && (File.Exists(rutaLocal) || new FileInfo(rutaLocal).LinkTarget is not null))
                throw new NativeSshException($"Ya existe '{nombreLocal}' en la bandeja de recepción ({rutaLocal}). Especifica overwrite=true para sustituirlo. No se ha bajado nada.");

            // El temporal: el mismo nombre relativo en recv.parcial, oculto y con su extensión (BandejaLocal.ParcialesRecepcion).
            string rutaParcial = bandeja.Resolver(bandeja.ParcialesRecepcion, nombreLocal, "nombreLocal", isCrearDirectorios: true);
            string parcial = Path.Combine(Path.GetDirectoryName(rutaParcial)!, NombreTemporalLocal(Path.GetFileName(rutaParcial)));

            SesionDeLlamada llamada = gestor.Atar(destino);
            Guid grupo = Guid.NewGuid();
            // La bajada no pasa por el shell: la instantánea solo hace falta para resolver y comprobar la ruta.
            (ruta, _) = await ConCanalDeTransferenciaAsync(llamada, FijarRutaTransferenciaAsync(llamada, ruta, HerramientaBajada, grupo, cancellationToken)).ConfigureAwait(false);
            EstadoTransferencia estado = new(HerramientaBajada, ruta, rutaLocal, TimeProvider.System);
            Peticion peticion = gestor.RegistrarTransferencia(llamada, estado, TimeSpan.FromSeconds(timeoutSegundos), grupo);
            SesionShell sesion = llamada.Sesion;
            peticion.FijarAvisoEnCurso(() => DescribirEnCurso(peticion, estado));
            _ = Task.Run(() => ConFinalAsync(peticion, estado, parcial, () => BajarEnSegundoPlanoAsync(peticion, sesion, estado, bandeja, ruta, rutaLocal, parcial, overwrite, timeoutSegundos)), CancellationToken.None);
            return await ResponderTransferenciaAsync(peticion, esperarSegundos, cancellationToken).ConfigureAwait(false);
        }

        // El aviso de una transferencia en curso: por dónde va y, tras un ssh_cancel, que aún no ha terminado (espera al servidor): sin eso,
        // su respuesta parecía la de una transferencia que nadie ha cancelado.
        private static string DescribirEnCurso(Peticion peticion, EstadoTransferencia estado) => peticion.IsCancelacionSolicitada
            ? $"{estado.Describir()} Cancelación pedida: termina cuando el servidor responda o la conexión caiga. Su final, con ssh_output."
            : estado.Describir();

        // Una transferencia en segundo plano. Si algo lanza fuera de ella (en su catch, antes de publicar el final), su finally ya
        // soltó lo suyo; aquí se publica el final que faltaba, un error interno: sin él, la petición seguiría en curso para siempre
        // a ojos del modelo (ssh_output, ssh_status, ssh_cancel). temporalLocal: el de una bajada, para decir dónde puede seguir
        // lo bajado.
        private async Task ConFinalAsync(Peticion peticion, EstadoTransferencia estado, string? temporalLocal, Func<Task> transferencia)
        {
            try
            {
                await transferencia().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // No se esconde: va al log como error y es el final de la petición.
                FalloInternoAlTerminar(peticion, ex, estado.Herramienta, temporalLocal);
            }
        }

        // El fallo interno al terminar una transferencia o una escritura volcada (algo lanzó en su catch antes de publicar el final):
        // al log de su sesión, que tras liberarla falla cerrado (GestorSesiones.RegistroDe), y, si aún no lo tiene, su final, un
        // error interno. Un solo sitio para las dos: antes cada una elegía su log. temporalLocal: el de una bajada, para decir
        // dónde puede seguir lo bajado.
        internal void FalloInternoAlTerminar(Peticion peticion, Exception ex, string herramienta, string? temporalLocal)
        {
            gestor.RegistroDe(peticion.SecretosSesion).FalloInternoAlTerminarTransferencia(ex, herramienta, peticion.IdTexto);
            if (!peticion.IsFinalizada && peticion.Transferencia is { } estado)
                Finalizar(peticion, FinTransferenciaEnum.Error, TextoErrorInterno(estado, ex, temporalLocal, peticion.SecretosSesion));
        }

        // El final de una transferencia cuyo catch falló antes de publicarlo: un error interno de native_ssh, con la excepción y lo
        // que se sabe de lo transferido. El mensaje de la excepción, imprevista, puede traer texto del servidor: sale escapado como
        // el demás texto del servidor en los errores (EscaparMensajeExcepcion), sea del tipo que sea, tapado con los secretos de la
        // sesión de la petición ('sesion'): el final se compone fuera de toda llamada, sin depender de su contexto.
        internal static string TextoErrorInterno(EstadoTransferencia estado, Exception ex, string? temporalLocal, SecretosSesion? sesion = null) => estado.Herramienta switch
        {
            HerramientaBajada => $"Error interno de native_ssh al terminar la bajada ({ex.GetType().Name}: {EscaparMensajeExcepcion(ex, sesion)}). Lo bajado hasta el fallo ({estado.Bytes} bytes) puede seguir en la bandeja ({temporalLocal}): repite la llamada con la misma ruta para reanudar.",
            HerramientaSubida => $"Error interno de native_ssh al terminar la subida ({ex.GetType().Name}: {EscaparMensajeExcepcion(ex, sesion)}). Lo subido hasta el fallo ({estado.Bytes} bytes) puede seguir en su temporal del servidor: repite la llamada con la misma ruta para reanudar.",
            _ => $"Error interno de native_ssh al terminar la escritura en '{RutaVisible(estado.Destino, sesion)}' ({ex.GetType().Name}: {EscaparMensajeExcepcion(ex, sesion)}). No se sabe si llegó a colocarse: compruébalo (ssh_stat, ssh_read_file) antes de repetirla; el temporal de la subida del contenido puede seguir en el servidor."
        };

        // Un canal rechazado antes de registrar la transferencia (al resolver la ruta o comprobar el directorio y sudo, por canales
        // exec): el mismo texto que si se rechaza después (MensajeDe), con la receta de una transferencia.
        private static async Task<T> ConCanalDeTransferenciaAsync<T>(SesionDeLlamada llamada, Task<T> paso)
        {
            try
            {
                return await paso.ConfigureAwait(false);
            }
            catch (NativeSshException ex) when (IsCanalRechazado(ex))
            {
                throw new NativeSshException(llamada.Sesion.DescribirCanalTransferenciaRechazado(), ex);
            }
        }

        private static async Task ConCanalDeTransferenciaAsync(SesionDeLlamada llamada, Task paso)
        {
            try
            {
                await paso.ConfigureAwait(false);
            }
            catch (NativeSshException ex) when (IsCanalRechazado(ex))
            {
                throw new NativeSshException(llamada.Sesion.DescribirCanalTransferenciaRechazado(), ex);
            }
        }

        private void ExigirArgumentosTransferencia(string ruta, string nombreLocal, int timeoutSegundos)
        {
            if (opciones.ErrorMaxBytesTransferencia is { } errorMaximo)
                throw new NativeSshException(errorMaximo);
            if (string.IsNullOrEmpty(ruta))
                throw new NativeSshException("La ruta del archivo remoto no puede estar vacía.");
            if (nombreLocal is null)
                throw new NativeSshException("'nombreLocal' llegó como null: indica el nombre del archivo dentro de la bandeja local.");
            if (timeoutSegundos is < 1 or > 3600)
                throw new NativeSshException($"timeoutSegundos ({timeoutSegundos}) debe estar entre 1 y 3600.");

            ExigirValorLiteral(ruta, "La ruta");
            ExigirUtf16Valido(nombreLocal, "nombreLocal");
        }

        private BandejaLocal PrepararBandeja()
        {
            BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            return bandeja;
        }

        // Espera hasta esperarSegundos. Terminada con error, cancelada o con el plazo agotado, el resultado es el error de la
        // herramienta; en curso o completada, los dos bloques de ssh_exec (control y resultado).
        private async Task<CallToolResult> ResponderTransferenciaAsync(Peticion peticion, int esperarSegundos, CancellationToken cancellationToken)
        {
            await EsperarAsync(peticion.Finalizacion, esperarSegundos, cancellationToken).ConfigureAwait(false);
            EstadoPeticionEnum estado = peticion.Estado;
            return estado.IsFinal() && estado != EstadoPeticionEnum.Completado
                ? throw new NativeSshException($"{ReconstruirSalida(peticion, out _)} (petición {peticion.IdTexto}, estado {estado}).")
                : DosBloques(Resultado(peticion, 0));
        }

        // Cómo terminó una transferencia que no se completó: cancelada por ssh_cancel (se borran los temporales), con el plazo
        // agotado, o por un error (se conservan los temporales si sirven para reanudar).
        private enum FinTransferenciaEnum
        {
            Cancelada,
            Plazo,
            Error
        }

        private static FinTransferenciaEnum ClasificarFin(Peticion peticion, CancellationTokenSource plazo) =>
            peticion.IsCancelacionSolicitada ? FinTransferenciaEnum.Cancelada
            : plazo.IsCancellationRequested ? FinTransferenciaEnum.Plazo
            : FinTransferenciaEnum.Error;

        private static void Finalizar(Peticion peticion, FinTransferenciaEnum fin, string texto)
        {
            (EstadoPeticionEnum final, int codigo) = fin switch
            {
                FinTransferenciaEnum.Cancelada => (EstadoPeticionEnum.Cancelado, 130),
                FinTransferenciaEnum.Plazo => (EstadoPeticionEnum.TiempoAgotado, 124),
                FinTransferenciaEnum.Error => (EstadoPeticionEnum.Error, 1),
                _ => throw new ArgumentOutOfRangeException(nameof(fin), fin, null)
            };
            // Lo que queda en el servidor va al final, y puede no quedar nada.
            _ = peticion.TryFinalizarConTexto(final, codigo, texto.TrimEnd(), null);
        }

        // Lo que cita un error (el texto del servidor sftp, un mensaje de native_ssh) acaba en su frase antes de lo que sigue: el
        // del servidor no siempre trae punto, y salía «…: Permission denied Lo subido se conserva…». Vacío, vacío; lo que acaba
        // en una marca de native_ssh ('[…]', la de un secreto tapado) o en un corte ('…') ya se separa de lo que sigue.
        internal static string ConPunto(string texto)
        {
            ReadOnlySpan<char> recortado = texto.AsSpan().TrimEnd();
            return recortado.IsEmpty || recortado[^1] is '.' or '!' or '?' or '…' or ']' ? texto : recortado.ToString() + ".";
        }

        // Una subida o una bajada cortada por el cierre de su sesión: su ruta ya es absoluta y su final dice cómo reanudar con
        // ella, así que el texto del cierre es el de una transferencia (MensajeCerradaDuranteLaTransferencia, como por sftp) y
        // no el de una operación, que aconseja fijar el directorio o usar rutas absolutas. El de un canal exec que cortó el cierre
        // llega ya compuesto (SesionShell.EjecutarCanalExecAsync).
        private static string CortadaPorElCierre(string motivo, SesionShell sesion) =>
            sesion.IsCerrada && motivo == sesion.MensajeCerradaDuranteLaOperacion ? sesion.MensajeCerradaDuranteLaTransferencia : motivo;

        private static string TextoFin(string accion, FinTransferenciaEnum fin, int timeoutSegundos, string motivo, string restos) => fin switch
        {
            FinTransferenciaEnum.Cancelada => $"{char.ToUpperInvariant(accion[0])}{accion[1..]} cancelada (ssh_cancel).{motivo} {restos}",
            FinTransferenciaEnum.Plazo => $"La {accion} no terminó en {timeoutSegundos} s (tiempo agotado).{motivo} {restos}",
            FinTransferenciaEnum.Error => $"La {accion} falló.{motivo} {restos}",
            _ => throw new ArgumentOutOfRangeException(nameof(fin), fin, null)
        };

        // El resultado, a la salida y al estado de la transferencia (lo tapa la petición: Peticion.TryFinalizarConTexto).
        private static void Completar(Peticion peticion, EstadoTransferencia estado, string texto)
        {
            estado.Fase = "completada";
            _ = peticion.TryFinalizarConTexto(EstadoPeticionEnum.Completado, 0, texto, null);
        }

        private static string DescribirReanudacion(EstadoTransferencia estado, int reutilizados, int trozos) => reutilizados == 0
            ? "Sin reanudar (todo transferido ahora)."
            : $"Reanudada: {reutilizados} de {trozos} trozos ({estado.Reutilizados} bytes) ya estaban y cuadraban con su sha256; se transfirieron solo los demás.";

        private static string DescribirVia(EstadoTransferencia estado) =>
            estado.Via is null ? "Sin bytes que transferir." : $"Vía {estado.Via}.";

        private int CanalesPorTransferencia => Math.Clamp(opciones.CanalesTransferencia, 1, 3);

        // Solo para pruebas: una pausa antes de cada trozo, para ver una transferencia en curso, cancelarla o cruzarla con otra.
        internal TimeSpan PausaEntreTrozos { get; init; }

        // Lo que pasa con un temporal remoto que queda: solo lo quita el barrido de la preparación de una subida, que un destino
        // de solo lectura no tiene.
        private const string LimpiezaTemporales = "solo lo borra la limpieza de la primera subida de una sesión posterior, si lleva más de 24 h sin tocarse (en un destino de solo lectura no hay subidas: sigue ahí)";

        // Solo para pruebas: se llama justo antes del script de preparación de una subida.
        internal Func<Task>? AntesDePrepararSubidaPrueba { get; init; }

        // Solo para pruebas: se llama justo antes de encolar la colocación de una subida o de una escritura volcada (con el
        // contenido ya en el temporal).
        internal Func<Task>? AntesDeColocarSubidaPrueba { get; init; }

        // Solo para pruebas: se llama con la colocación de una subida ya empezada (isColocando), justo antes de encolarla.
        internal Func<Task>? AlEmpezarColocacionSubidaPrueba { get; init; }

        // Solo para pruebas: envuelve el origen de cada trozo subido (lecturas cortas e irregulares hacia dd).
        internal Func<Stream, Stream>? EnvolverOrigenPrueba { get; init; }

        // Solo para pruebas: envuelve el destino local de cada trozo bajado (p. ej. un trozo que llega corto).
        internal Func<Stream, Stream>? EnvolverDestinoPrueba { get; init; }

        // instantanea: la de la ruta relativa (FijarRutaTransferenciaAsync), para la colocación; null si era absoluta.
        private async Task SubirEnSegundoPlanoAsync(Peticion peticion, SesionDeLlamada llamada, EstadoTransferencia estado, string ruta, InstantaneaDirectorio? instantanea, SafeFileHandle local, bool isSobrescribir, bool isSudo, Guid grupo, int timeoutSegundos)
        {
            SesionShell sesion = llamada.Sesion;
            string destinoTexto = llamada.Texto;
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(timeoutSegundos));
            // El cierre de la sesión (ssh_disconnect) interrumpe la subida también fuera de sus canales.
            using CancellationTokenSource enlazado = CancellationTokenSource.CreateLinkedTokenSource(plazo.Token, peticion.TokenInterrupcion, sesion.TokenCierre);
            CancellationToken token = enlazado.Token;
            EscrituraPedida escritura = new(llamada.Destino, HerramientaSubida);
            string? parcial = null;
            string? parcialPreparado = null;
            (bool IsTerminada, int? Codigo) preparacion = default;
            string? claveUso = null;
            // Lo que anunció el script de colocación si no termina (StrongBox: lo rellena EjecutarEscrituraAsync).
            StrongBox<InformeEscritura?> colocacionInterrumpida = new();
            // La petición de la colocación, en cuanto se crea: si el shell la rechazó sin ejecutarla (Peticion.IsNoEjecutada),
            // la colocación no se cortó: no empezó.
            StrongBox<Peticion?> colocacionPeticion = new();
            bool isColocando = false;
            try
            {
                int tamanoTrozo = opciones.TamanoTrozoTransferencia;
                long total = estado.Total;
                estado.Fase = "calculando el sha256 del archivo local";
                HuellaArchivo huella = await Task.Run(() => TrozosTransferencia.Calcular(local, total, tamanoTrozo, static _ => { }, token), token).ConfigureAwait(false);
                // 'ruta' ya es absoluta (FijarRutaTransferenciaAsync): resolverla otra vez con el directorio de ahora no le haría
                // nada, y leerlo aquí sería volver a mirar un estado que se fijó al entrar.
                string rutaResuelta = ruta;
                string nombreParcial = NombreParcialRemoto(sesion.Destino.ClaveSesion, rutaResuelta);
                claveUso = $"r:{sesion.Destino.ClaveSesion}:{nombreParcial}";
                if (!TomarTemporal(claveUso, peticion.IdTexto))
                {
                    string otra = ReservaDeTemporal(claveUso) ?? "?";
                    claveUso = null;
                    throw new NativeSshException($"Ya hay otra transferencia en curso hacia {RutaVisible(ruta)} en esta sesión (petición {otra}): espera a que termine (ssh_output) o córtala (ssh_cancel). No se ha subido nada.");
                }

                if (AntesDePrepararSubidaPrueba is { } antes)
                    await antes().ConfigureAwait(false);

                estado.Fase = "preparando el temporal en el servidor";
                bool isBarrer = sesion.TryMarcarParcialesBarridos();
                parcialPreparado = $"{opciones.PrefijoParciales}-<usuario>/subidas/{nombreParcial}";
                string idDirectorio = CrearIdMarca();
                string preparar = ConstruirScriptPrepararSubida(ruta, opciones.PrefijoParciales, nombreParcial, total, tamanoTrozo, isSobrescribir, isBarrer, (int)opciones.AntiguedadBarridoParciales.TotalMinutes, idMarca: idDirectorio);
                InformeScript previo = await EjecutarScriptTransferenciaAsync(sesion, preparar, escritura, token, codigo => preparacion = (true, codigo), idMarca: idDirectorio, ruta: ruta).ConfigureAwait(false);
                string directorio = previo.Directorio ?? throw new NativeSshException("El script de preparación no dio el directorio de temporales.");
                parcial = directorio + "/" + nombreParcial;
                AnotarParciales(sesion, directorio, previo);

                // Trozos que ya están (mismo tamaño y sha256 que el del origen).
                int cantidad = huella.Trozos.Length;
                List<int> pendientes = [];
                long reutilizados = 0;
                for (int i = 0; i < cantidad; i++)
                    if (previo.Trozos.TryGetValue(i, out (long Bytes, byte[] Sha256) remoto) && remoto.Bytes == TrozosTransferencia.Longitud(i, total, tamanoTrozo) && remoto.Sha256.AsSpan().SequenceEqual(huella.Trozos[i]))
                        reutilizados += remoto.Bytes;
                    else
                        pendientes.Add(i);

                estado.FijarReutilizados(reutilizados);
                int trozosReutilizados = cantidad - pendientes.Count;
                TrabajoTrozos trabajo = TrabajoSubida(sesion, estado, escritura, local, huella, parcial, tamanoTrozo, total, PausaEntreTrozos, EnvolverOrigenPrueba, TrozosPrueba);
                estado.Fase = "subiendo";
                await TransferirTrozosAsync(trabajo, [.. pendientes], CanalesPorTransferencia, token).ConfigureAwait(false);

                // El temporal entero: si no cuadra (p. ej. otro proceso lo tocó), se reenvían una vez los trozos distintos.
                estado.Fase = "comprobando el sha256 del temporal en el servidor";
                string verificacion = await ComprobarSubidaAsync(sesion, trabajo, huella, parcial, escritura, token).ConfigureAwait(false);

                estado.Fase = "colocando el archivo (por la cola del shell)";
                string idMarcas = Guid.NewGuid().ToString("N");
                // La ruta ya es absoluta (FijarRutaTransferenciaAsync), pero si era relativa la colocación lleva su instantánea: la
                // cola del shell no la envía si el shell no está en ese directorio (la misma puerta que ssh_write_file).
                ScriptHerramienta comando = ScriptColocacion(Escapar(ruta), isSudo, isSobrescribir, idMarcas, new ArgumentosScript().Texto("'' '' ").Huella(total, huella.Sha256, huella.Cksum, isConTamano: true), contenido: null, origenEscapado: Escapar(parcial));
                int timeoutColocacion = PlazoColocacionSegundos(total);
                if (AntesDeColocarSubidaPrueba is { } antesDeColocar)
                    await antesDeColocar().ConfigureAwait(false);
                // Atada a la sesión de la subida, donde está el temporal: si el destino ya lleva a otra, no se le envía.
                isColocando = true;
                if (AlEmpezarColocacionSubidaPrueba is { } alEmpezarColocacion)
                    await alEmpezarColocacion().ConfigureAwait(false);
                (Peticion colocacion, InformeEscritura informe) = await EjecutarEscrituraAsync(llamada, comando, idMarcas, ruta, HerramientaSubida, DescribirHerramienta(HerramientaSubida, ruta, "colocación"), grupo, token, timeoutColocacion, instantanea: instantanea, cuandoOtraSesion: "durante la subida", isConTemporal: true, queOtraSesion: "La colocación de", informe: colocacionInterrumpida, peticionCreada: colocacionPeticion, plazoLlamada: new PlazoLlamada(TimeSpan.FromSeconds(timeoutSegundos), plazo.Token)).ConfigureAwait(false);
                isColocando = false;
                int codigo = colocacion.CodigoSalida;
                if (!informe.IsHecha(codigo))
                    // Lo subido sigue íntegro (el script lo copia) y sirve para reanudar, salvo que el archivo ya esté puesto (isColocado). Sin un
                    // sudo que se pueda ejecutar, el lanzador no sabe por qué y escribe siempre MensajeSinSudo: el texto lo da la sesión,
                    // con la medida del shell que la envió (otro, si se volvió a abrir tras la comprobación).
                    throw new NativeSshException(codigo == CodigoContenidoNoIntegro
                        ? $"Error: el temporal subido no tenía el tamaño o el sha256 del archivo local al colocarlo. No se ha modificado '{RutaVisible(ruta)}'."
                        : codigo == CodigoSinVerificador
                        ? MensajeSinVerificador(ruta, isAnexar: false)
                        : codigo == CodigoEnvioHerramientaIncompleto && informe.IsSinAnuncios
                        ? MensajeEnvioHerramientaIncompleto(ruta, isAnexar: false)
                        : isSudo && codigo == CodigoSudoYaNoEsta && informe.IsSinAnuncios
                        ? ConstructorComando.MensajeSudoYaNoEsta
                        : isSudo && colocacion.MensajeSinSudoEnElServidor is { } sinSudo && informe.IsSinAnuncios
                        ? sinSudo
                        : informe.MensajeError($"Fallo al colocar {RutaVisible(ruta)} (código {codigo}).", ruta, codigo, colocacion.IdTexto));

                sesion.OlvidarParcialRemoto(parcial);
                string verificado = $"Verificado en el servidor: {verificacion}; al colocarlo, otra vez el contenido ({DescribirVerificacionColocacion(informe.Verificacion)}).";
                estado.Verificacion = verificado;
                // Lo que necesita la llamada siguiente se suelta antes de publicar el final (SoltarTemporal).
                local.Dispose();
                SoltarTemporal(claveUso, peticion.IdTexto);
                Completar(peticion, estado, $"Subido {estado.Origen} a {RutaVisible(ruta)} en {destinoTexto}: {total} bytes, sha256 {huella.Sha256Hex}. {verificado} {DescribirVia(estado)} {DescribirReanudacion(estado, trozosReutilizados, cantidad)} isAtomica={(informe.IsAtomica ? "true" : "false")}.{informe.AvisoExito()}{AvisoDelShell(colocacion.Aviso)}");
                await TrasPublicarFinalAsync(peticion).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FinTransferenciaEnum fin = ClasificarFin(peticion, plazo);
                DepuracionInterna.Escribir($"subida {peticion.IdTexto} sin terminar ({fin}, parcial={parcial ?? "-"}, preparado={parcialPreparado ?? "-"}): {ex.GetType().Name}: {ex.Message}");
                // Un destino que consta como de solo lectura a mitad de subida: repetir la llamada se rechaza y ssh_cancel ya no
                // alcanza a una petición terminada, así que el temporal no se conserva para reanudar; pero tampoco se borra si la
                // conexión de la sesión va ya a un destino de solo lectura (ResolverParcialRemotoAsync: sigue ahí y el error lo
                // dice). Si solo no se pudo comprobar (DNS caído, demasiadas resoluciones), el destino puede no serlo y la
                // misma llamada reanudará en cuanto se compruebe: el temporal se conserva como en cualquier otro corte.
                ConexionSoloLecturaException? rechazoSoloLectura = parcial is null ? null : ex.InnerException as ConexionSoloLecturaException;
                bool isDetenidaPorSoloLectura = rechazoSoloLectura is not null;
                // La colocación cortada (ssh_cancel, el plazo o ssh_disconnect: la orden no terminó) da en su error lo que pasó con el
                // archivo según lo que anunció el script (InformeEscritura.MensajeInterrupcion): se conserva, como en la escritura
                // volcada. Si ya lo colocó, lo subido ya no sirve para reanudar y el temporal pudo quedar (el script lo borra
                // después). Un rechazo (otra sesión, solo lectura, o el del shell en la puerta del protocolo) no es un corte: no llegó a
                // empezar. La que terminó sin que se pudiera leer su salida (PorQueSinSalida) cuenta como cortada: pudo colocarlo.
                bool isColocacionCortada = (isColocando || colocacionInterrumpida.Value is { PorQueSinSalida: not null }) && ex.InnerException is not (OtraSesionException or ConexionSoloLecturaException) && colocacionPeticion.Value is not { IsNoEjecutada: true };
                bool isColocado = colocacionInterrumpida.Value is { IsContenidoColocado: true };
                string motivo = ConPunto(isDetenidaPorSoloLectura ? $" {DetenidaPorSoloLectura(ex, HerramientaSubida, estado, ruta)}"
                    : isColocacionCortada ? $" {MensajeCitado(ex, sesion.Secretos)}"
                    : ex is OperationCanceledException && fin != FinTransferenciaEnum.Error ? string.Empty
                    : ex is OperationCanceledException && sesion.IsCerrada ? $" {sesion.MensajeCerradaDuranteLaTransferencia}"
                    : $" {CortadaPorElCierre(MensajeDe(ex, sesion), sesion)}");
                // Solo los errores de la preparación de antes de crear el temporal (destino que es un directorio, que ya existe o
                // directorio de temporales inservible) aseguran que no se creó nada. En cualquier otro caso con la preparación ya
                // lanzada (sin su resultado, sin ninguna marca de inicio, sin el directorio de los temporales, o cortada por
                // ssh_cancel, el plazo o la caída de la conexión antes de dar su resultado) el temporal pudo crearse: se dice
                // dónde estaría. Fallo cerrado: antes, una preparación cortada antes de terminar decía «No se llegó a crear nada».
                // Un rechazo de solo lectura llega antes de abrir el canal, y un canal que el servidor rechaza no llega a abrirse:
                // el script no salió. Esta llamada no creó nada, pero el nombre del temporal sale de la sesión y de la ruta
                // absoluta, y una subida anterior cortada pudo dejar uno ahí.
                bool isPreparacionRechazada = parcial is null && parcialPreparado is not null && (ex.InnerException is ConexionSoloLecturaException || IsCanalRechazado(ex));
                bool isTemporalIncierto = parcial is null && parcialPreparado is not null
                    && preparacion is not { IsTerminada: true, Codigo: CodigoPreparacionDestinoDirectorio or CodigoPreparacionDestinoExiste or CodigoPreparacionSinDirectorio };
                string restos = isPreparacionRechazada
                    ? $"Esta llamada no ha creado nada en el servidor; si una subida anterior al mismo destino quedó a medias, su temporal estaría en {parcialPreparado}."
                    : isTemporalIncierto
                    ? $"No se pudo comprobar si la preparación llegó a crear el temporal en el servidor (no dio su resultado): si lo creó, está en {parcialPreparado} (solo de tu usuario) y {LimpiezaTemporales}."
                    : isColocado && parcial is not null
                    ? await BorrarParcialColocadoAsync(sesion, parcial).ConfigureAwait(false)
                    : await ResolverParcialRemotoAsync(sesion, parcial, rechazoSoloLectura is { IsSinComprobar: false } ? FinTransferenciaEnum.Cancelada : fin, destinoTexto, ruta, IsMismasClaves(llamada), CondicionDeLoSubido(colocacionPeticion.Value, colocacionInterrumpida.Value, isAppend: false)).ConfigureAwait(false);
                await AntesDeFinalizarCorteAsync(peticion).ConfigureAwait(false);
                local.Dispose();
                if (claveUso is not null)
                    SoltarTemporal(claveUso, peticion.IdTexto);
                // Cortada en la colocación (el motivo dice cómo quedó el archivo), «falló» haría creer que no se tocó.
                Finalizar(peticion, fin, (isColocacionCortada || isColocado) && fin == FinTransferenciaEnum.Error ? $"La subida se cortó durante la colocación.{motivo} {restos}" : TextoFin("subida", fin, timeoutSegundos, motivo, restos));
                await TrasPublicarFinalAsync(peticion).ConfigureAwait(false);
            }
            finally
            {
                local.Dispose();
                if (claveUso is not null)
                    SoltarTemporal(claveUso, peticion.IdTexto);
            }
        }

        // El rechazo de la sesión a una subida que ya tenía un temporal (firme o porque no se pudo comprobar, que el rechazo dice):
        // dice lo que llegó al servidor, no que no se envió nada.
        private static string DetenidaPorSoloLectura(Exception ex, string herramienta, EstadoTransferencia estado, string ruta) =>
            DestinosSoloLectura.ConLoYaEnviado(ex.Message, herramienta, $"{herramienta} se detuvo a medias sin colocar nada: la sesión lo comprueba antes de empezar cada trozo y no empezó ninguno más (los que ya iban en curso pudieron terminar). En total se transfirieron {estado.Transferidos} bytes al temporal del servidor y '{RutaVisible(ruta)}' no se ha tocado");

        private static TrabajoTrozos TrabajoSubida(SesionShell sesion, EstadoTransferencia estado, EscrituraPedida escritura, SafeFileHandle local, HuellaArchivo huella, string parcial, int tamanoTrozo, long total, TimeSpan pausa, Func<Stream, Stream>? envolver, GanchosTrozosPrueba? ganchos)
        {
            TrabajoTrozos? trabajo = null;
            trabajo = new TrabajoTrozos(sesion, estado, escritura, tamanoTrozo, total, TimeSpan.FromSeconds(TimeoutScriptsTransferenciaSegundos))
            {
                Pausa = pausa,
                Envolver = envolver,
                Ganchos = ganchos,
                PorSftp = (canal, indice) => SubirTrozoSftp(canal, local, huella, parcial, indice, trabajo!),
                PorExec = (indice, token) => SubirTrozoExecAsync(local, huella, parcial, indice, trabajo!, token)
            };
            return trabajo;
        }

        // Comprueba el temporal subido entero (sha256 completo: una lectura en el servidor). Si no cuadra, pide el sha256 de
        // cada trozo, reenvía una vez los distintos (con tantos canales como la subida: los que el servidor no admita se
        // rechazan y el reparto sigue con menos) y vuelve a comprobar. Devuelve qué se comprobó.
        private async Task<string> ComprobarSubidaAsync(SesionShell sesion, TrabajoTrozos trabajo, HuellaArchivo huella, string parcial, EscrituraPedida escritura, CancellationToken token)
        {
            InformeScript comprobado = await EjecutarScriptTransferenciaAsync(sesion, ConstruirScriptComprobar(parcial, trabajo.TamanoTrozo, isConTrozos: false, isOrigenBajada: false), escritura, token).ConfigureAwait(false);
            InformeScript? trozos = null;
            // Los sha256 que da el servidor (los del temporal: los del contenido, si cuadra) solo sirven para comparar aquí: a
            // cero al salir.
            try
            {
                if (comprobado.HasSuma && comprobado.Sha256 is null)
                    throw new NativeSshException($"El sha256 del temporal subido ({RutaVisible(parcial)}) no llegó o no es válido (el sha256sum del servidor no es válido o falló, con '{comprobado.SumaVisible}'): no se puede comprobar y no se coloca nada.");
                if (!comprobado.HasSuma)
                    return comprobado.Tamano == huella.Tamano
                        ? "solo el tamaño (el servidor no tiene sha256sum ni busybox: NO se verificó con sha256)"
                        : throw new NativeSshException($"Para el temporal subido ({RutaVisible(parcial)}) el servidor dio {comprobado.DescribirTamano()}, y el archivo local mide {huella.Tamano} bytes.");
                if (CuadraSubida(comprobado, huella))
                    return $"sha256 del archivo completo ({comprobado.SumaVisible})";

                trozos = await EjecutarScriptTransferenciaAsync(sesion, ConstruirScriptComprobar(parcial, trabajo.TamanoTrozo, isConTrozos: true, isOrigenBajada: false), escritura, token).ConfigureAwait(false);
                List<int> distintos = [];
                for (int i = 0; i < huella.Trozos.Length; i++)
                    if (!trozos.Trozos.TryGetValue(i, out (long Bytes, byte[] Sha256) remoto) || remoto.Bytes != TrozosTransferencia.Longitud(i, huella.Tamano, trabajo.TamanoTrozo) || !remoto.Sha256.AsSpan().SequenceEqual(huella.Trozos[i]))
                        distintos.Add(i);

                await TransferirTrozosAsync(trabajo, [.. distintos], CanalesPorTransferencia, token).ConfigureAwait(false);
                comprobado.Borrar();
                comprobado = await EjecutarScriptTransferenciaAsync(sesion, ConstruirScriptComprobar(parcial, trabajo.TamanoTrozo, isConTrozos: false, isOrigenBajada: false), escritura, token).ConfigureAwait(false);
                return CuadraSubida(comprobado, huella)
                    ? $"sha256 del archivo completo ({comprobado.SumaVisible}), tras reenviar {distintos.Count} trozo(s) que no cuadraban"
                    : throw new NativeSshException($"El temporal subido ({RutaVisible(parcial)}) sigue sin cuadrar con el sha256 del archivo local tras reenviar los trozos distintos: otro proceso puede estar escribiendo en él. No se ha colocado nada.");
            }
            finally
            {
                comprobado.Borrar();
                trozos?.Borrar();
            }
        }

        private static bool CuadraSubida(InformeScript comprobado, HuellaArchivo huella) =>
            comprobado.Tamano == huella.Tamano && comprobado.Sha256 is { } remoto && remoto.AsSpan().SequenceEqual(huella.Sha256);

        // Los temporales que el script de preparación encontró en el directorio (además del de esta subida): los conocidos
        // conservan su destino; los demás son de subidas anteriores (de este u otro proceso). Los que ya no están se olvidan.
        private static void AnotarParciales(SesionShell sesion, string directorio, InformeScript previo)
        {
            DateTimeOffset ahora = DateTimeOffset.UtcNow;
            HashSet<string> listados = new(StringComparer.Ordinal);
            foreach ((long bytes, string nombre) in previo.Parciales)
            {
                string ruta = directorio + "/" + nombre;
                _ = listados.Add(ruta);
                sesion.AnotarParcialRemoto(new ParcialRemoto(ruta, sesion.DestinoDeParcial(ruta) ?? "(de una subida anterior: destino desconocido)", bytes, ahora));
            }

            foreach (ParcialRemoto conocido in sesion.ParcialesRemotos)
                if (conocido.Ruta.StartsWith(directorio + "/", StringComparison.Ordinal) && !listados.Contains(conocido.Ruta))
                    sesion.OlvidarParcialRemoto(conocido.Ruta);
        }

        // ¿El destino de la llamada lleva aún a las mismas claves que su sesión (aunque esta se cerrara)? Solo entonces la misma
        // llamada da el mismo nombre de temporal (sale de la clave de la sesión y de la ruta absoluta) y reanuda. Resuelve el
        // texto otra vez solo para saberlo, sin crear nada; null si no se pudo resolver.
        private bool? IsMismasClaves(SesionDeLlamada llamada)
        {
            try
            {
                return string.Equals(gestor.ParsearDestino(llamada.Texto).ClaveSesion, llamada.Sesion.Destino.ClaveSesion, StringComparison.Ordinal);
            }
            catch (NativeSshException ex)
            {
                // Se dice sin prometer la reanudación (ResolverParcialRemotoAsync).
                DepuracionInterna.Escribir($"no se pudo resolver {llamada.Texto} para el texto de reanudar: {ex.Message}");
                return null;
            }
        }

        // Tras una subida que no terminó: con ssh_cancel se borra el temporal (cancelar es abandonar); si no, se conserva para
        // reanudar y la sesión lo anota (ssh_status lo lista mientras siga abierta). La petición ya terminó: ssh_cancel ya no la
        // alcanza. Para reanudar hay que repetirla con la ruta absoluta (una relativa, tras ssh_disconnect o ssh_set_cwd, podría
        // ser otro archivo, con otro temporal) y con el destino en las mismas claves (isMismasClaves; null: no se sabe): con
        // otras, el nombre del temporal es otro y la llamada empieza de cero. Devuelve lo que pasó, para el mensaje.
        // condicion: con cuál sigue ahí lo subido (CondicionDeLoSubido; null: sigue ahí seguro).
        private static async Task<string> ResolverParcialRemotoAsync(SesionShell sesion, string? parcial, FinTransferenciaEnum fin, string destinoTexto, string ruta, bool? isMismasClaves, string? condicion)
        {
            if (parcial is null)
                return "No se llegó a crear nada en el servidor.";
            if (AlResolverParcialRemotoPrueba.Value is { } alResolver)
                await alResolver(parcial).ConfigureAwait(false);
            if (fin != FinTransferenciaEnum.Cancelada)
            {
                sesion.AnotarParcialRemoto(new ParcialRemoto(parcial, $"{destinoTexto}:{ruta}", -1, DateTimeOffset.UtcNow));
                string lista = sesion.IsCerrada ? $"ssh_status no lo lista: la sesión con {sesion.Destino.Clave} en la que se subió ya se cerró" : "ssh_status lo lista";
                string inicio = ConCondicion(condicion, "Lo");
                return isMismasClaves switch
                {
                    true => $"{inicio} subido se conserva en el servidor ({RutaVisible(parcial)}, solo de tu usuario; {lista}): repite la llamada con la ruta '{RutaVisible(ruta)}' para reanudar (con esa ruta absoluta: una relativa, tras ssh_disconnect o ssh_set_cwd, podría ser otro archivo). Si no{(condicion is null ? string.Empty : " la repites")}, {LimpiezaTemporales}.",
                    false => $"{inicio} subido queda en un temporal de la sesión con {sesion.Destino.Clave} ({RutaVisible(parcial)}, solo de tu usuario; {lista}), y el destino lleva ahora a otra sesión (otro usuario, servidor, puerto o claves): repetir la llamada no lo reanuda, empieza de cero en la sesión nueva. {char.ToUpperInvariant(LimpiezaTemporales[0])}{LimpiezaTemporales[1..]}.",
                    null => $"{inicio} subido se conserva en el servidor ({RutaVisible(parcial)}, solo de tu usuario; {lista}): repetir la llamada con la ruta '{RutaVisible(ruta)}' lo reanuda si el destino sigue llevando a la misma sesión (mismo usuario, servidor, puerto y claves); si no, empieza de cero. Si no la repites, {LimpiezaTemporales}."
                };
            }

            // Cerrada, la sesión no vuelve a conectar: no hay por dónde borrarlo ni quien lo liste. Con la conexión caída, tampoco
            // se vuelve a conectar para borrarlo (EjecutarExecControlAsync): sigue en la sesión, que lo lista.
            if (sesion.IsCerrada)
                return TemporalEnSesionCerrada(sesion, parcial, condicion);
            if (!sesion.IsConectada)
            {
                sesion.AnotarParcialRemoto(new ParcialRemoto(parcial, $"{destinoTexto}:{ruta}", -1, DateTimeOffset.UtcNow));
                return TemporalSinConexion(sesion, parcial, condicion);
            }

            if (AntesDeBorrarParcialPrueba.Value is { } antesDeBorrar)
                await antesDeBorrar(parcial).ConfigureAwait(false);
            bool isSinComprobar = false;
            bool isCortadoEnVuelo = false;
            bool isPedidoSinResultado = false;
            string causa = string.Empty;
            try
            {
                using CancellationTokenSource limite = new(TimeSpan.FromSeconds(30));
                ResultadoCanalExec resultado = await sesion.EjecutarExecControlAsync(ConstruirScriptBorrar(parcial), PlazoBorradoParcial, limite.Token).ConfigureAwait(false);
                // El porqué del fallo (p. ej. sin permiso en el directorio de los temporales) va en el mensaje; lo demás, a cero.
                int? codigo = resultado.CodigoSalida;
                ErroresCanal errores;
                try
                {
                    errores = codigo == 0 ? new ErroresCanal(string.Empty, false) : DepurarErrores(resultado, sesion.Secretos);
                }
                finally
                {
                    resultado.Borrar();
                }

                if (codigo == 0)
                {
                    sesion.OlvidarParcialRemoto(parcial);
                    return $"Se borró lo subido ({RutaVisible(parcial)}).";
                }

                causa = $" (el borrado salió con el código {codigo?.ToString(CultureInfo.InvariantCulture) ?? "ninguno"}{(errores.Texto.Length == 0 ? string.Empty : $": {errores.Citado}")})";
                condicion = codigo == CodigoBorradoFallido ? null : condicion;
                DepuracionInterna.Escribir($"borrado de {parcial} fallido{causa}");
            }
            catch (NativeSshException ex) when (ex.InnerException is ConexionSoloLecturaException soloLectura)
            {
                // No se envió: la conexión va a un destino de solo lectura o no se pudo comprobar si va (EjecutarExecControlAsync).
                DepuracionInterna.Escribir($"no se borra en un destino de solo lectura: {ex.Message}");
                sesion.AnotarParcialRemoto(new ParcialRemoto(parcial, $"{destinoTexto}:{ruta}", -1, DateTimeOffset.UtcNow));
                return TemporalEnSoloLectura(sesion, parcial, soloLectura, condicion);
            }
            catch (Exception ex) when (ex is NativeSshException or OperationCanceledException)
            {
                // Se dice abajo; sin ninguna marca de inicio, el borrado pudo hacerse o no.
                DepuracionInterna.Escribir($"salió por el catch ({ex.GetType().Name}: {ex.Message})");
                isSinComprobar = SesionShell.IsResultadoSinComprobar(ex);
                // El cierre lo cortó, o el canal terminó sin resultado (su límite local, la caída de la conexión), con la orden ya
                // pedida: pudo borrarse o no.
                isCortadoEnVuelo = IsCortadoPorElCierre(ex);
                isPedidoSinResultado = IsPedidoSinResultado(ex);
            }

            // La sesión se cerró mientras se borraba (ssh_disconnect a la vez): se comprobó antes de mandar el borrado, pero el cierre
            // llegó entre medias. Si lo cortó sin mandarlo, el temporal sigue y se dice como si se hubiera visto antes; si se mandó
            // (sin resultado fiable, o con un código), se dice lo de siempre, pero ya no lo lista ssh_status. Antes decía que
            // ssh_status lo listaba.
            bool isCerrada = sesion.IsCerrada;
            if (isCerrada && (isCortadoEnVuelo || isPedidoSinResultado))
                return TemporalCortadoPorElCierre(sesion, parcial);
            if (isCerrada && !isSinComprobar && causa.Length == 0)
                return TemporalEnSesionCerrada(sesion, parcial, condicion);

            sesion.AnotarParcialRemoto(new ParcialRemoto(parcial, $"{destinoTexto}:{ruta}", -1, DateTimeOffset.UtcNow));
            if (isPedidoSinResultado)
                return TemporalBorradoSinTerminar(sesion, parcial, "se pidió por un canal aparte");

            string listado = isCerrada ? $"ssh_status no lo lista: la sesión con {sesion.Destino.Clave} en la que se subió ya se cerró" : "ssh_status lo lista";
            return isSinComprobar
                ? $"No se pudo comprobar si se borró lo subido ({RutaVisible(parcial)}): la orden de borrado no dio un resultado fiable (terminó sin dar señal de haber arrancado, o el perfil del usuario le cerró las salidas, mezcla sus errores con su salida o escribe después de ella; las lecturas dan el mismo error). Si sigue en el servidor, {LimpiezaTemporales} ({listado})."
                : $"No se pudo borrar lo subido ({RutaVisible(parcial)}){causa}: {ConCondicion(condicion, "sigue")} en el servidor y {LimpiezaTemporales} ({listado}).";
        }

        // El temporal de una subida cuya colocación se cortó con el archivo ya colocado: ya no sirve para reanudar y el script
        // lo borraba justo después, así que se borra si la conexión de su sesión sigue viva (sin volver a conectar) y no va a un
        // destino de solo lectura; si no, pudo quedar y se dice. Devuelve lo que hay que añadir al mensaje: nada si se borró.
        private static async Task<string> BorrarParcialColocadoAsync(SesionShell sesion, string parcial)
        {
            ConexionSoloLecturaException? soloLectura = null;
            if (!sesion.IsCerrada && sesion.IsConectada)
                try
                {
                    using CancellationTokenSource limite = new(TimeSpan.FromSeconds(30));
                    ResultadoCanalExec resultado = await sesion.EjecutarExecControlAsync(ConstruirScriptBorrar(parcial), PlazoBorradoParcial, limite.Token).ConfigureAwait(false);
                    // Solo importa su código.
                    int? codigo = resultado.CodigoSalida;
                    resultado.Borrar();
                    if (codigo == 0)
                    {
                        sesion.OlvidarParcialRemoto(parcial);
                        return string.Empty;
                    }

                    DepuracionInterna.Escribir($"rm del temporal ya colocado con código {codigo}");
                }
                catch (Exception ex) when (ex is NativeSshException or OperationCanceledException)
                {
                    // Se dice abajo: el temporal pudo quedar.
                    DepuracionInterna.Escribir($"no se pudo borrar el temporal ya colocado {parcial}: {ex.GetType().Name}: {ex.Message}");
                    soloLectura = ex.InnerException as ConexionSoloLecturaException;
                }

            return TemporalQuizaQueda(sesion, parcial, soloLectura);
        }

        private async Task BajarEnSegundoPlanoAsync(Peticion peticion, SesionShell sesion, EstadoTransferencia estado, BandejaLocal bandeja, string ruta, string rutaLocal, string parcial, bool isSobrescribir, int timeoutSegundos)
        {
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(timeoutSegundos));
            // El cierre de la sesión (ssh_disconnect) interrumpe la bajada también fuera de sus canales.
            using CancellationTokenSource enlazado = CancellationTokenSource.CreateLinkedTokenSource(plazo.Token, peticion.TokenInterrupcion, sesion.TokenCierre);
            CancellationToken token = enlazado.Token;
            string claveUso = ParcialBajada.ClaveEnUso(parcial) + ExclusionLocalPrueba;
            bool isReanudable = false;
            bool isComprobado = false;
            bool isCreado = false;
            // Esta bajada abrió el temporal (con su bloqueo): uno que no llegó a abrir es de otra o no se pudo abrir, y no se toca.
            bool isAbierto = false;
            // El temporal recién creado ya tiene algún trozo de esta bajada: hasta entonces (también si falla la copia de la base de
            // overwrite), si la bajada falla, se borra (abierto otra vez, se tomaría por el de una bajada anterior, sin la reserva y
            // sin decirlo).
            bool isConDatos = false;
            if (!TomarTemporal(claveUso, peticion.IdTexto))
            {
                Finalizar(peticion, FinTransferenciaEnum.Error, $"Ya hay otra bajada en curso hacia {rutaLocal} (petición {ReservaDeTemporal(claveUso) ?? "?"}): espera a que termine (ssh_output) o córtala (ssh_cancel). No se ha bajado nada.");
                return;
            }

            SafeFileHandle? local = null;
            try
            {
                BarrerParcialesLocales(bandeja.ParcialesRecepcion, opciones.AntiguedadBarridoParciales);
                int tamanoTrozo = opciones.TamanoTrozoTransferencia;
                bool hasBase = File.Exists(parcial) || (isSobrescribir && File.Exists(rutaLocal));
                estado.Fase = "comprobando el archivo en el servidor";
                InformeScript remoto = await EjecutarScriptTransferenciaAsync(sesion, ConstruirScriptComprobar(ruta, tamanoTrozo, isConTrozos: hasBase, isOrigenBajada: true), null, token, ruta: ruta).ConfigureAwait(false);
                long total = remoto.Tamano;
                if (total < 0)
                    throw new NativeSshException(DescribirSinTamanoRemoto(remoto));
                if (total > opciones.MaxBytesTransferencia)
                    throw new NativeSshException($"'{RutaVisible(ruta)}' ocupa {total} bytes, más que el máximo de una transferencia ({opciones.MaxBytesTransferencia} bytes; lo fija NATIVE_SSH_MAX_BYTES_TRANSFERENCIA). No se ha bajado nada.");

                estado.FijarTotal(total);
                isReanudable = remoto.HasSuma;
                isComprobado = true;

                // El temporal: el de una bajada anterior o uno nuevo que, con overwrite, empieza siendo una copia del archivo
                // local que se sustituye (base para bajar solo lo distinto). Sin suma en el servidor no se puede saber qué
                // cuadra: se empieza de cero.
                local = AbrirParcial(parcial, ruta, opciones.IsReservarBajadas && total > 0 ? total : 0, out isCreado, out string? sinBloqueo);
                isAbierto = true;
                AsegurarSoloDueno(parcial);
                long previo = RandomAccess.GetLength(local);
                if (!isReanudable && previo > 0)
                {
                    RandomAccess.SetLength(local, 0);
                    previo = 0;
                }
                else if (previo > total)
                {
                    RandomAccess.SetLength(local, total);
                    previo = total;
                }

                // Antes de escribir nada (tampoco la base): si lo que falta no cabe, se falla ya, sin dejar un temporal nuevo (lo
                // borra ResolverParcialLocal).
                if (DescribirSinSitio(local, parcial, ruta, total, previo) is { } sinSitio)
                    throw new NativeSshException(sinSitio);

                // Solo un archivo regular sirve de base (BandejaLocal.AbrirBaseBajada): una FIFO bloqueaba la bajada al abrirla.
                if (isCreado && isReanudable && isSobrescribir)
                {
                    using SafeFileHandle? baseLocal = BandejaLocal.AbrirBaseBajada(rutaLocal);
                    if (baseLocal is not null)
                    {
                        CopiarBase(baseLocal, local, total, token);
                        previo = RandomAccess.GetLength(local);
                    }
                }

                int cantidad = TrozosTransferencia.Cantidad(total, tamanoTrozo);
                List<int> pendientes = [];
                long reutilizados = 0;
                if (previo > 0)
                    estado.Fase = "comprobando con su sha256 lo que ya hay bajado en la bandeja";
                for (int i = 0; i < cantidad; i++)
                {
                    long desde = TrozosTransferencia.Desde(i, tamanoTrozo);
                    long longitud = TrozosTransferencia.Longitud(i, total, tamanoTrozo);
                    if (AntesDeSha256LocalPrueba is { } antesDelTrozo && desde + longitud <= previo)
                        await antesDelTrozo(i).ConfigureAwait(false);
                    bool isCuadra = desde + longitud <= previo
                        && remoto.Trozos.TryGetValue(i, out (long Bytes, byte[] Sha256) suyo) && suyo.Bytes == longitud
                        && suyo.Sha256.AsSpan().SequenceEqual(TrozosTransferencia.Sha256Tramo(local, desde, longitud, token));
                    if (isCuadra)
                        reutilizados += longitud;
                    else
                        pendientes.Add(i);
                }

                estado.FijarReutilizados(reutilizados);
                int trozosReutilizados = cantidad - pendientes.Count;
                SafeFileHandle abierto = local;
                string rutaSftp = ruta;
                TrabajoTrozos? trabajo = null;
                trabajo = new TrabajoTrozos(sesion, estado, null, tamanoTrozo, total, TimeSpan.FromSeconds(TimeoutScriptsTransferenciaSegundos))
                {
                    Pausa = PausaEntreTrozos,
                    EnvolverDestino = EnvolverDestinoPrueba,
                    Ganchos = TrozosPrueba,
                    PorSftp = (canal, indice) => BajarTrozoSftp(canal, abierto, rutaSftp, remoto.Trozos, indice, trabajo!),
                    PorExec = (indice, t) => BajarTrozoExecAsync(abierto, ruta, remoto.Trozos, indice, trabajo!, t)
                };
                estado.Fase = "bajando";
                isConDatos = true;
                await TransferirTrozosAsync(trabajo, [.. pendientes], CanalesPorTransferencia, token).ConfigureAwait(false);
                RandomAccess.SetLength(local, total);

                estado.Fase = "comprobando el sha256 del archivo bajado";
                string verificacion = await ComprobarBajadaAsync(sesion, trabajo, remoto, local, ruta, token).ConfigureAwait(false);
                RandomAccess.FlushToDisk(local);
                estado.Fase = "colocando el archivo en la bandeja";
                if (AntesDeColocarBajadaPrueba is { } antesDeColocar)
                    await antesDeColocar().ConfigureAwait(false);
                // Lo último que puede cortar ssh_cancel, el plazo o ssh_disconnect: colocado el archivo, la bajada ya se hizo. ssh_cancel
                // se mira también por su marca: cancela su token en el pool, un poco después de pedirlo.
                token.ThrowIfCancellationRequested();
                if (peticion.IsCancelacionSolicitada)
                    throw new OperationCanceledException("ssh_cancel antes de colocar la bajada.", token);
                if (AlColocarBajadaPrueba is { } alColocar)
                    await alColocar().ConfigureAwait(false);
                try
                {
                    SafeFileHandle comprobado = local;
                    local = null;
                    ParcialBajada.Colocar(comprobado, parcial, rutaLocal, isSobrescribir);
                }
                catch (IOException ex) when (ex is not ParcialBajada.TemporalAjenoException && !isSobrescribir && File.Exists(rutaLocal))
                {
                    DepuracionInterna.Escribir($"'{rutaLocal}' apareció durante la bajada: {ex.GetType().Name}: {ex.Message}");
                    // Qué pasa con lo bajado lo dice una sola vez el final del error (ResolverParcialLocal: se conserva, se borra
                    // o no se toca). Decirlo también aquí contradecía al final con ssh_cancel a la vez («sigue en» y «se borró»).
                    throw new NativeSshException($"'{rutaLocal}' apareció mientras se bajaba y no se sobrescribe (overwrite=false).", ex);
                }

                estado.Verificacion = verificacion;
                SoltarTemporal(claveUso, peticion.IdTexto);
                Completar(peticion, estado, $"Bajado {RutaVisible(ruta)} a {rutaLocal}: {total} bytes{(remoto.Sha256Hex is { } sha ? $", sha256 {sha}" : string.Empty)}. Verificado: {verificacion}.{AvisoSinBloqueo(sinBloqueo)} {DescribirVia(estado)} {DescribirReanudacion(estado, trozosReutilizados, cantidad)} La bandeja es un directorio temporal: si debe quedarse, cópialo a su sitio.");
                await TrasPublicarFinalAsync(peticion).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FinTransferenciaEnum fin = ClasificarFin(peticion, plazo);
                string restos;
                try
                {
                    // El nombre ya no es el temporal de esta bajada: lo que haya ahora ahí (si hay algo) es de otra y no se toca.
                    restos = ex is ParcialBajada.TemporalAjenoException
                        ? (File.Exists(parcial) ? $"Lo que hay ahora en la bandeja con ese nombre ({parcial}) es de otra bajada: no se ha tocado." : "No queda nada a medias en la bandeja.")
                        : ResolverParcialLocal(local, parcial, fin, isComprobado, isAbierto, isReanudable, isCreado, isConDatos, ruta);
                }
                finally
                {
                    local?.Dispose();
                }

                DepuracionInterna.Escribir($"bajada {peticion.IdTexto} sin terminar ({fin}, parcial={parcial}, comprobado={isComprobado}, abierto={isAbierto}, reanudable={isReanudable}): {ex.GetType().Name}: {ex.Message}");
                string motivo = ConPunto(ex is OperationCanceledException && fin != FinTransferenciaEnum.Error ? string.Empty
                    : ex is OperationCanceledException && sesion.IsCerrada ? $" {sesion.MensajeCerradaDuranteLaTransferencia}"
                    : $" {CortadaPorElCierre(MensajeDe(ex, sesion), sesion)}");
                await AntesDeFinalizarCorteAsync(peticion).ConfigureAwait(false);
                SoltarTemporal(claveUso, peticion.IdTexto);
                Finalizar(peticion, fin, TextoFin("bajada", fin, timeoutSegundos, motivo, restos));
                await TrasPublicarFinalAsync(peticion).ConfigureAwait(false);
            }
            finally
            {
                SoltarTemporal(claveUso, peticion.IdTexto);
            }
        }

        // Comprueba el archivo bajado entero contra el sha256 del servidor; si no cuadra, pide el sha256 de cada trozo y baja
        // otra vez los distintos, una vez. Sin suma en el servidor, solo el tamaño (y se dice). Qué pasa con lo bajado (y cómo
        // seguir) lo dice el final del error (ResolverParcialLocal): estos motivos no lo repiten.
        private async Task<string> ComprobarBajadaAsync(SesionShell sesion, TrabajoTrozos trabajo, InformeScript remoto, SafeFileHandle local, string ruta, CancellationToken token)
        {
            long total = trabajo.Total;
            if (remoto.HasSuma && remoto.Sha256 is null)
                throw new NativeSshException($"El sha256 de {RutaVisible(ruta)} en el servidor no llegó o no es válido (el sha256sum del servidor no es válido o falló, con '{remoto.SumaVisible}'): no se puede comprobar lo bajado: no se da por bueno ni se coloca.");
            if (!remoto.HasSuma)
                return RandomAccess.GetLength(local) == total
                    ? "solo el tamaño (el servidor no tiene sha256sum ni busybox: NO se verificó con sha256)"
                    : throw new NativeSshException($"Lo bajado no mide lo que el archivo remoto ({total} bytes).");

            for (int ronda = 0; ; ronda++)
            {
                if (AntesDeSha256LocalPrueba is { } antesDelArchivo)
                    await antesDelArchivo(-1).ConfigureAwait(false);
                if (remoto.Sha256.AsSpan().SequenceEqual(TrozosTransferencia.Sha256Tramo(local, 0, total, token)))
                    return $"sha256 del archivo completo, igual al del servidor ({remoto.SumaVisible})";
                if (ronda > 0)
                    throw new NativeSshException($"Lo bajado no cuadra con el sha256 de {RutaVisible(ruta)} en el servidor tras volver a bajar los trozos distintos: el archivo remoto está cambiando.");

                InformeScript trozos = await EjecutarScriptTransferenciaAsync(sesion, ConstruirScriptComprobar(ruta, trabajo.TamanoTrozo, isConTrozos: true, isOrigenBajada: true), null, token, ruta: ruta).ConfigureAwait(false);
                if (trozos.Tamano != total || !trozos.Sha256.AsSpan().SequenceEqual(remoto.Sha256))
                    throw new NativeSshException($"{RutaVisible(ruta)} cambió en el servidor mientras se bajaba (su tamaño o su sha256 ya no son los del principio).");

                List<int> distintos = [];
                for (int i = 0; i < TrozosTransferencia.Cantidad(total, trabajo.TamanoTrozo); i++)
                {
                    long desde = TrozosTransferencia.Desde(i, trabajo.TamanoTrozo);
                    long longitud = TrozosTransferencia.Longitud(i, total, trabajo.TamanoTrozo);
                    if (!trozos.Trozos.TryGetValue(i, out (long Bytes, byte[] Sha256) suyo) || !suyo.Sha256.AsSpan().SequenceEqual(TrozosTransferencia.Sha256Tramo(local, desde, longitud, token)))
                        distintos.Add(i);
                }

                foreach ((int indice, (long Bytes, byte[] Sha256) valor) in trozos.Trozos)
                    remoto.Trozos[indice] = valor;
                await TransferirTrozosAsync(trabajo, [.. distintos], CanalesPorTransferencia, token).ConfigureAwait(false);
            }
        }

        // isComprobado: la comprobación del archivo en el servidor (el primer script) dio su resultado. Si falló antes, no se sabe
        // si el servidor tiene sha256: el temporal de una bajada anterior no se toca (antes se borraba
        // diciendo «sin sha256 en el servidor», falso); solo ssh_cancel lo borra.
        // ruta: la remota, ya absoluta, con la que repetir la llamada para reanudar (la petición ya terminó: ssh_cancel ya no la
        // alcanza; lo bajado se borra solo a las 24 h).
        // local: el temporal, si esta bajada aún lo tiene abierto (quien llama lo cierra al volver); isAbierto: esta bajada llegó
        // a abrirlo (tras comprobar el archivo en el servidor). Uno
        // que no llegó a abrir (lo tiene otra bajada al mismo nombre, o no se pudo abrir) no se toca, y solo se borra con su
        // bloqueo tomado (ParcialBajada.Borrar y BorrarSiLibre): borrarlo por su nombre borraba el de otra bajada (en Linux y
        // macOS el bloqueo no impide borrar el nombre), que después no tenía nada que colocar. Un temporal recién creado sin
        // ningún trozo (isConDatos) se borra siempre: abierto otra vez, se tomaría por el de una bajada anterior.
        private static string ResolverParcialLocal(SafeFileHandle? local, string parcial, FinTransferenciaEnum fin, bool isComprobado, bool isAbierto, bool isReanudable, bool isCreado, bool isConDatos, string ruta)
        {
            bool isCancelada = fin == FinTransferenciaEnum.Cancelada;
            bool isNuevoSinDatos = isAbierto && isCreado && !isConDatos;
            if (!File.Exists(parcial))
                return "No queda nada a medias en la bandeja.";
            if (!isCancelada && !isComprobado)
                return $"Lo bajado antes se conserva en la bandeja ({parcial}): esta vez no se llegó a comprobar el archivo en el servidor. Repite la llamada con la ruta '{RutaVisible(ruta)}' para reanudar (con esa ruta absoluta: una relativa, tras ssh_disconnect o ssh_set_cwd, podría ser otro archivo). Se borra solo si pasa 24 h sin tocarse.";
            if (!isCancelada && !isAbierto)
                return $"Lo que hay en la bandeja ({parcial}) no se ha tocado: esta bajada no llegó a abrirlo.";
            if (!isCancelada && !isNuevoSinDatos && isReanudable)
                return $"Lo bajado se conserva en la bandeja ({parcial}): repite la llamada con la ruta '{RutaVisible(ruta)}' para reanudar (con esa ruta absoluta: una relativa, tras ssh_disconnect o ssh_set_cwd, podría ser otro archivo). Se borra solo si pasa 24 h sin tocarse.";

            try
            {
                if (local is not null)
                    ParcialBajada.Borrar(local, parcial);
                else
                {
                    ParcialBajada.BorradoEnum borrado = ParcialBajada.BorrarSiLibre(parcial, out string? sinBloqueo);
                    if (borrado == ParcialBajada.BorradoEnum.EnUso)
                        return $"Lo que hay en la bandeja ({parcial}) no se ha borrado: lo tiene abierto otra bajada.";
                    if (borrado == ParcialBajada.BorradoEnum.SinBloqueo)
                        return $"Lo que hay en la bandeja ({parcial}) no se ha borrado: no se pudo tomar su bloqueo ({sinBloqueo}), así que no se sabe si lo tiene otra bajada.";
                    if (borrado == ParcialBajada.BorradoEnum.NoEstaba)
                        return "No queda nada a medias en la bandeja.";
                }

                return isNuevoSinDatos ? "No queda nada a medias en la bandeja."
                    : isCancelada ? "Se borró lo bajado."
                    : $"Se borró lo bajado: sin sha256 en el servidor no se puede reanudar con garantías{(isCreado ? string.Empty : " (también el temporal anterior)")}.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DepuracionInterna.Escribir($"no se pudo borrar '{parcial}': {ex.GetType().Name}: {ex.Message}");
                return $"No se pudo borrar lo bajado ({parcial}): {ex.Message}";
            }
        }

        // El temporal de la bajada (ParcialBajada.Abrir): uno nuevo, con NATIVE_SSH_RESERVAR_BAJADAS reservando el archivo
        // entero (reserva > 0), o el de una bajada anterior, sin reservar. Sin sitio para reservar, o en un sistema de archivos
        // que no reserva (.NET no da error: lo dicen los bytes asignados), el porqué, sin dejar nada: un temporal vacío que
        // quedara se abriría en la llamada siguiente como uno existente, sin reserva y sin decirlo.
        // Sin bloqueo del temporal (un sistema de archivos sin flock: ParcialBajada.TomarBloqueo), la bajada no excluyó a otra al
        // mismo nombreLocal de otro proceso: la respuesta no lo promete y dice por qué.
        private static string AvisoSinBloqueo(string? sinBloqueo) => sinBloqueo is null ? string.Empty
            : $" Sin bloqueo del temporal de la bandeja ({sinBloqueo}): esta bajada no excluyó a otra al mismo nombreLocal de otro proceso de native_ssh, así que lo verificado vale si ninguna lo usó a la vez.";

        private static SafeFileHandle AbrirParcial(string parcial, string ruta, long reserva, out bool isCreado, out string? sinBloqueo)
        {
            string directorio = Path.GetDirectoryName(parcial)!;
            SafeFileHandle local;
            try
            {
                local = ParcialBajada.Abrir(parcial, reserva, out isCreado, out sinBloqueo);
            }
            catch (IOException ex) when (ParcialBajada.IsEnUso(ex))
            {
                throw new NativeSshException($"El temporal de esta bajada ({parcial}) lo tiene abierto otra bajada al mismo nombre: la de otro proceso de native_ssh con la misma bandeja, o una de este que se acaba de cortar y aún no lo ha soltado. No se ha bajado nada: espera a que termine y repite la llamada.", ex);
            }
            // Solo es falta de espacio si de verdad falta: un nombre que no cabe o un temporal que otro proceso borró entre medias
            // también dejan el temporal sin crear, y se dicen con su error.
            catch (IOException ex) when (reserva > 0 && !Path.Exists(parcial) && EspacioLocal.Libres(directorio) is { } libres && libres < reserva)
            {
                throw new NativeSshException($"No se pudo reservar en el disco de la bandeja local el temporal de '{RutaVisible(ruta)}' ({reserva} bytes; lo pide NATIVE_SSH_RESERVAR_BAJADAS): {ConPunto(ex.Message)} En {directorio} quedan {libres} bytes libres. No se ha bajado nada: libera espacio en ese disco y repite la llamada.", ex);
            }

            if (!isCreado || reserva == 0 || EspacioLocal.Asignados(local) is not { } asignados || asignados >= reserva)
                return local;

            ParcialBajada.Borrar(local, parcial);
            throw new NativeSshException($"El sistema de archivos de la bandeja local no reservó el temporal de '{RutaVisible(ruta)}' ({asignados} de {reserva} bytes asignados en {directorio}): no admite reservar, y NATIVE_SSH_RESERVAR_BAJADAS lo pide. No se ha bajado nada: pide al usuario que desactive NATIVE_SSH_RESERVAR_BAJADAS o que lleve la bandeja (NATIVE_SSH_BANDEJA) a otro sistema de archivos.");
        }

        // Lo que falta por escribir en el temporal, frente a lo libre en su disco, antes de bajar nada: el porqué si no cabe
        // (null si cabe o si el sistema de archivos no dice su tamaño). Lo que el temporal ya ocupa es lo mayor entre su
        // tamaño y lo que tiene asignado: lo asignado cuenta lo reservado, que ya no está libre (un temporal reservado no
        // necesita más), y el tamaño, lo escrito en un sistema que comprime (que asigna menos). Los huecos de un temporal
        // cortado con trozos en vuelo cuentan como escritos: la comprobación puede quedarse corta (y fallar después, al
        // escribir), pero no negar una bajada que cabe. Es una foto del momento: otro proceso puede llenar el disco después.
        private static string? DescribirSinSitio(SafeFileHandle local, string parcial, string ruta, long total, long previo)
        {
            long ocupado = Math.Min(total, Math.Max(previo, EspacioLocal.Asignados(local) ?? 0));
            long falta = total - ocupado;
            string directorio = Path.GetDirectoryName(parcial)!;
            long? libres = falta == 0 ? null : EspacioLocal.Libres(directorio);
            return libres is { } bytes && falta > bytes
                ? $"'{RutaVisible(ruta)}' no cabe en el disco de la bandeja local: faltan por escribir {falta} bytes (de {total}) y en {directorio} solo quedan {bytes} libres. No se ha bajado nada: libera espacio en ese disco y repite la llamada."
                : null;
        }

        // El nombre del temporal de una bajada: '.<nombre>.ns_parcial', y si así no cabe en un nombre de archivo (255 bytes en
        // UTF-8 en ext4, tmpfs o btrfs; 255 caracteres UTF-16 en NTFS y APFS), '.<sha256 del nombre>.ns_parcial': antes, un
        // nombre de 244 a 255 bytes, válido para el archivo final, no se podía bajar nunca. Sale siempre del mismo nombre, así
        // que una bajada cortada se reanuda igual. El sha256 es el del nombre como lo compara el sistema de archivos
        // (ParcialBajada.NombreComparable): en Windows y macOS, 'A…A.bin' y 'a…a.bin' son el mismo archivo final y tienen que
        // dar el mismo temporal (con el sha256 del nombre tal cual, dos bajadas a ellos no se excluían ni se reanudaban entre sí).
        internal static string NombreTemporalLocal(string nombre)
        {
            string temporal = "." + nombre + ExtensionParcialLocal;
            return temporal.Length <= MaxNombreArchivo && Encoding.UTF8.GetByteCount(temporal) <= MaxNombreArchivo
                ? temporal
                : "." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ParcialBajada.NombreComparable(nombre)))) + ExtensionParcialLocal;
        }

        private const int MaxNombreArchivo = 255;

        // La base de una bajada con overwrite: el archivo local que se va a sustituir (ya abierto: BandejaLocal.AbrirBaseBajada),
        // copiado en el temporal recién creado hasta el tamaño del remoto (lo que pase de ahí se cortaría igual). Por un array
        // fijado que vuelve a cero a su pool: lleva el contenido del archivo. Atiende la cancelación entre bloques (hasta el
        // máximo de una transferencia: 512 MiB por defecto).
        internal static void CopiarBase(SafeFileHandle origen, SafeFileHandle destino, long maximo, CancellationToken cancelacion)
        {
            byte[] bloque = PoolFijado.Alquilar(TrozosTransferencia.Bloque);
            try
            {
                long copiados = 0;
                while (copiados < maximo)
                {
                    cancelacion.ThrowIfCancellationRequested();
                    int leidos = RandomAccess.Read(origen, bloque.AsSpan(0, (int)Math.Min(TrozosTransferencia.Bloque, maximo - copiados)), copiados);
                    if (leidos <= 0)
                        break;

                    RandomAccess.Write(destino, bloque.AsSpan(0, leidos), copiados);
                    copiados += leidos;
                }
            }
            finally
            {
                PoolFijado.Devolver(bloque);
            }
        }

        private static void AsegurarSoloDueno(string ruta)
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        // Borra de recv.parcial (BandejaLocal.ParcialesRecepcion: solo native_ssh pone archivos ahí) los temporales de bajada que
        // llevan más de 'antiguedad' sin tocarse y que ninguna bajada en curso está usando. Lo que hay en recv es del cliente y
        // no se toca, aunque su nombre parezca el de un temporal. No sigue enlaces (EnumerationOptions sin AttributesToSkip de enlaces: se omiten).
        private static void BarrerParcialesLocales(string parciales, TimeSpan antiguedad)
        {
            EnumerationOptions opcionesBusqueda = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            DateTime limite = DateTime.UtcNow - antiguedad;
            foreach (string ruta in Directory.EnumerateFiles(parciales, "*" + ExtensionParcialLocal, opcionesBusqueda))
            {
                if (!Path.GetFileName(ruta).StartsWith('.') || TemporalesEnUso.ContainsKey(ParcialBajada.ClaveEnUso(ruta)))
                    continue;

                // Con su bloqueo tomado (ParcialBajada.BorrarSiLibre): uno viejo puede tenerlo abierto la bajada de otro proceso que
                // lo reanuda y aún no ha escrito en él.
                try
                {
                    if (File.GetLastWriteTimeUtc(ruta) < limite && ParcialBajada.BorrarSiLibre(ruta, out string? sinBloqueo) is var borrado && borrado != ParcialBajada.BorradoEnum.Borrado)
                        DepuracionInterna.Escribir($"barrido: '{ruta}' no se borra ({borrado}{(sinBloqueo is null ? string.Empty : $": {sinBloqueo}")})");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Flujo normal: otro proceso lo tiene o desapareció; se mira en el siguiente barrido.
                    DepuracionInterna.Escribir($"barrido: no se pudo mirar o borrar '{ruta}': {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        // Códigos con que el script de preparación de una subida sale antes de crear el temporal (ConstruirScriptPrepararSubida):
        // la ruta de destino es un directorio, ya existe sin overwrite, o el directorio de temporales no se puede usar.
        private const int CodigoPreparacionDestinoDirectorio = 3;
        private const int CodigoPreparacionDestinoExiste = 4;
        private const int CodigoPreparacionSinDirectorio = 5;

        // Un script de la transferencia por un canal exec: su salida (pequeña) interpretada; un código distinto de 0 es un
        // error con su stderr. alTerminar recibe el código (null si terminó sin él) en cuanto el canal termina con el programa
        // arrancado, antes de interpretar nada. entrada: lo que el script lee de su entrada (null: nada).
        // idMarca: el nonce de la línea D del script de preparación (InterpretarScript). ruta: la del archivo remoto, que el
        // stderr nombra (escapada como RutaVisible: RutasVisiblesEn).
        private static async Task<InformeScript> EjecutarScriptTransferenciaAsync(SesionShell sesion, string script, EscrituraPedida? escritura, CancellationToken token, Action<int?>? alTerminar = null, Stream? entrada = null, string? idMarca = null, string? ruta = null)
        {
            TimeSpan timeout = TimeSpan.FromSeconds(TimeoutScriptsTransferenciaSegundos);
            using SalidaScriptAcotada salida = new();
            long inicio = Stopwatch.GetTimestamp();
            ResultadoCanalExec resultado = await sesion.EjecutarExecConFlujoAsync(script, entrada, salida, static _ => { }, timeout, escritura, token).ConfigureAwait(false);
            TimeSpan transcurrido = Stopwatch.GetElapsedTime(inicio);
            alTerminar?.Invoke(resultado.CodigoSalida);
            // De lo que dio el canal (su stderr y la línea de fin) solo sale el texto de los errores: a cero después.
            ErroresCanal errores;
            try
            {
                errores = DepurarErrores(resultado, sesion.Secretos);
            }
            finally
            {
                resultado.Borrar();
            }

            return resultado.CodigoSalida switch
            {
                0 => InterpretarScript(salida.Escrito.Span, idMarca),
                int codigo when IsTiempoAgotadoRemoto(codigo, transcurrido, timeout) => throw new NativeSshException($"El script de la transferencia no terminó en {timeout.TotalSeconds:0} s en el servidor."),
                int codigo when codigo is CodigoTimeoutRemotoKill or CodigoTimeoutRemotoTerm => throw new NativeSshException(DescribirMuertePorSenal(codigo, transcurrido, timeout, errores.Texto)),
                _ => throw new NativeSshException(errores.Texto.Length > 0 ? new ErroresCanal(RutasVisiblesEn(errores.Texto, ruta), errores.IsPuedeFaltarFinal).Citado : $"El script de la transferencia terminó con el código {resultado.CodigoSalida?.ToString(CultureInfo.InvariantCulture) ?? "(sin código)"}.")
            };
        }

        // Lo que da un script de la transferencia va a memoria: unos 90 bytes por trozo y por temporal listado, así que el tope
        // da para más de 180 000 trozos. Un servidor hostil no llega a la ventana del canal (medido sin él: 1,5 GB de salida
        // llevaron el RSS a 4,9 GiB y el error era «Stream was too long»). Pasarse aborta el canal (CanalExecSshNet.Recibir).
        // Lleva el sha256 de lo subido o de lo bajado (el de un contenido volcado no sale en la respuesta): un flujo que no deja
        // copias al crecer y queda a cero al soltarlo.
        private sealed class SalidaScriptAcotada : FlujoBorrable
        {
            private const int MaxBytes = 16 * 1024 * 1024;

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (Length + buffer.Length > MaxBytes)
                    throw new NativeSshException($"La salida del script de la transferencia pasó de {MaxBytes / (1024 * 1024)} MiB, mucho más de lo que da: el servidor no responde como debe y la transferencia se corta.");

                base.Write(buffer);
            }
        }

        private static string DescribirVerificacionColocacion(string? verificacion) => verificacion switch
        {
            "sha256" => "sha256",
            "cksum" => "cksum: el servidor no tiene sha256sum ni busybox",
            "tamano" => "solo el tamaño",
            _ => "sin confirmar"
        };

        // Con la sesión, un canal rechazado (el de la preparación, que da el texto de un canal aparte, o el de los trozos) se dice
        // con lo que ocupa sesiones en ella y la receta de una transferencia (SesionShell.DescribirCanalTransferenciaRechazado).
        // El error de una bajada cuyo script de comprobación no dio el tamaño del archivo remoto, con lo que dio si no era un número
        // (texto del servidor: escapado).
        internal static string DescribirSinTamanoRemoto(InformeScript remoto) =>
            $"El script de comprobación no dio el tamaño del archivo remoto{(remoto.TamanoIlegible is { } ilegible ? $": dio '{EscaparTextoServidor(ilegible)}'" : string.Empty)}.";

        // secretos: con que se tapa el texto citado si no hay 'sesion' (sin cambiar lo demás que decide 'sesion').
        private static string MensajeDe(Exception ex, SesionShell? sesion = null, SecretosSesion? secretos = null) => ex switch
        {
            _ when sesion is not null && IsCanalRechazado(ex) => sesion.DescribirCanalTransferenciaRechazado(),
            NativeSshException => ex.Message,
            SubsistemaRechazadoException => ex.Message,
            CanalRechazadoException => $"El servidor rechazó el canal de la transferencia (su límite de sesiones por conexión, MaxSessions): {ex.Message}",
            // El texto del servidor sftp (su mensaje de estado, o la descripción con que cerró la conexión), tapado, acotado y
            // escapado desde el texto tal como llegó (EscaparMensajeExcepcion): sin escapar partía la respuesta en líneas y
            // mandaba secuencias del terminal, y escapado y cortado por la biblioteca, no se tapaba.
            ErrorSftpException sftp => $"Error del servidor sftp: {EscaparMensajeExcepcion(sftp, sesion?.Secretos ?? secretos)}",
            IOException or UnauthorizedAccessException => $"Error local: {ex.Message}",
            // Una excepción imprevista (de .NET, de SSH.NET o de un fallo de native_ssh) puede traer texto del servidor en su
            // mensaje (el valor que no se pudo leer, la descripción con que el servidor cerró la conexión): escapado como el demás
            // texto del servidor en los errores (EscaparMensajeExcepcion).
            _ => EscaparMensajeExcepcion(ex, sesion?.Secretos ?? secretos)
        };

        // El mensaje de una excepción como lo cita un error: el de native_ssh (NativeSshException) ya lleva escapado lo que trae
        // del servidor, y sus saltos son suyos; el de cualquier otra, imprevista, puede traerlo: escapado (EscaparMensajeExcepcion),
        // tapado con los secretos de la sesión que la recibió.
        private static string MensajeCitado(Exception ex, SecretosSesion? secretos) => ex is NativeSshException ? ex.Message : EscaparMensajeExcepcion(ex, secretos);
    }
}
