using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Exec;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Transporte;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        [McpServerTool(Name = "ssh_input", Destructive = true)]
        [Description("Envía texto a la entrada estándar del comando en ejecución (respuesta a una pregunta, contraseña de sudo, 'y/n'...). Devuelve la salida desde donde acabó la respuesta de este comando leída en orden que más lejos llegó (la producida desde el envío y, delante, lo que esa respuesta no llegó a dar; tras un salto de ssh_output con desdeByte, desde antes del salto, y lo que dio el salto se vuelve a dar). Para contraseñas, tokens y cualquier otro secreto usa SIEMPRE secreto=true. Envía la entrada SOLO cuando el comando la esté pidiendo (mira su salida con ssh_output) y UNA línea por llamada. Lo que el comando no lea (líneas de más, Ctrl+D, o texto enviado antes de que lo pida o cuando ya no lee) NUNCA se ejecuta como orden (salvo que un comando anterior haya saboteado el shell a propósito: una trampa DEBUG; 'exit' y 'kill' sustituidos en un shell que ya no puede lanzar programas; una función con la ruta de un programa del protocolo; una biblioteca en LD_PRELOAD; un proceso de fondo que imprime la marca de la red, que además hace dar por abandonado un comando vivo: ssh_guide(servidor-hostil)): se DESCARTA entero y la siguiente respuesta de este shell (ssh_output, ssh_cancel, el SIGUIENTE ssh_exec o el error de una herramienta de archivo) dice exactamente cuántas líneas se descartaron, salvo si el shell se cierra, el comando se interrumpe (ssh_cancel o el plazo: el Ctrl+C vacía lo pendiente sin contarlo) o el propio programa vacía la entrada del terminal (sudo lo hace al leer la contraseña). Esa entrada se pierde: si el comando la necesitaba, vuelve a lanzarlo y envíala cuando la pida. NUNCA envíes Ctrl+C ('\\u0003'), Ctrl+\\ ('\\u001c') ni Ctrl+Z ('\\u001a'): se rechazan sin enviar nada; para interrumpir el comando usa SIEMPRE ssh_cancel.")]
        public async Task<CallToolResult> EnviarEntradaAsync(
            [Description("Id del comando en ejecución.")] string id,
            [Description("Texto a enviar. Obligatorio: para un Enter a secas, \"\" con enter=true.")] string texto,
            [Description("Añadir un salto de línea al final.")] bool enter = true,
            [Description("Cuánto esperar a que termine después de enviar. Entre 0 y 120.")] int esperarSegundos = 2,
            [Description("Pon true SIEMPRE que el texto sea una contraseña, un token o cualquier otro secreto: native_ssh no lo escribe en sus logs y, si el servidor lo devuelve (el eco del terminal, la salida de un comando, un archivo, un listado, un log), lo sustituye en la respuesta por la marca [native_ssh: secreto oculto] y la respuesta lo avisa: con 4 bytes o más, en lo que devuelva este destino después de enviarlo y hasta ssh_disconnect (ssh_reset_shell no lo olvida); lo que devolvió antes de enviarlo no está cubierto y puede salir en claro, entero o en parte; con menos, solo en la salida de este comando. No cubre lo que escribas tú en otros argumentos (una ruta, una orden). NUNCA escribas esa marca en un archivo: ssh_write_file y ssh_replace_file_content la rechazan. Un eco transformado (p. ej. un programa que lo reescribe o lo recodifica) no se oculta. Si el programa intercala colores o movimientos ANSI o BEL dentro del secreto, la salida del comando los quita y casi siempre lo oculta igual (no con una secuencia a medias dentro o justo delante, ni con más de 4 KiB en medio si la página empieza dentro de él: ssh_guide(secretos)), pero un archivo o un log los dan tal cual y entonces no se reconoce: no le pidas a un programa que muestre un secreto. Con secreto=true el texto debe ser UNA sola línea de caracteres imprimibles, SIN NINGÚN carácter de control (ni '\\n' o '\\r' en medio, ni tabulador, Escape, Ctrl+C, Ctrl+D...): si no, se rechaza sin enviar nada.")] bool secreto = false,
            RequestContext<CallToolRequestParams>? contexto = null,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"id={id} texto={ParametroTraza.Acotar(texto)} enter={enter} esperarSegundos={esperarSegundos} secreto={secreto}");
            // Con secreto=true, el texto llega apartado por FiltroSecretos (bytes UTF-8 en un array fijado que el filtro pone a
            // cero al terminar la llamada) y 'texto' vale "": nunca hay un string con el secreto. Fallo cerrado de coherencia:
            // un apartado sin secreto=true, o secreto=true con 'texto' en blanco y sin apartado (el texto se perdió por el
            // camino), es un error que no envía nada; nunca se envía "" como secreto.
            // Reclamarlo antes de leer nada de él: desde aquí, otra petición con el mismo id ya no lo anula (SecretosEntrantes).
            SecretoApartado? apartado = FiltroSecretos.Obtener(contexto?.Items);
            if (apartado?.Reclamar() is { } rechazoApartado)
                throw new NativeSshException(rechazoApartado);
            if (apartado is not null && !secreto)
                throw new NativeSshException(MensajeApartadoSinSecreto);
            if (secreto && apartado is null && string.IsNullOrEmpty(texto))
                throw new NativeSshException(FiltroSecretos.MensajeSinApartar);

            bool isSecreto = secreto;
            Peticion peticion = gestor.BuscarPeticion(id);
            if (peticion.Transferencia is { } transferencia)
                throw new NativeSshException($"La petición {peticion.IdTexto} es una transferencia de {transferencia.Herramienta} y no tiene entrada: no se ha enviado nada. Si su colocación con sudo=true espera la contraseña, envíasela a la petición interna de la colocación (ssh_status la muestra como «[{transferencia.Herramienta}] … (colocación)»).");
            // El SDK enlaza un null tal cual (ValidadorArgumentos.IsDelTipo) y enviar "nada" con enter=true es un Enter a secas,
            // que acepta el valor por defecto de una pregunta como «[S/n]»: un null no responde nada, hay que pedirlo con "".
            // Antes que nada más (con secreto=true, el texto se codifica para registrarlo).
            if (apartado is null && texto is null)
                throw new NativeSshException("'texto' llegó como null: no se ha enviado nada y el comando sigue esperando. Para enviar un Enter a secas (p. ej. aceptar el valor por defecto de una pregunta), pasa texto: \"\" con enter: true.");

            // Sin apartado (secreto=false, o una llamada directa), el texto se codifica en un búfer fijado del pool que vuelve
            // a cero en el finally: desde aquí todo va por bytes.
            byte[]? alquilado = apartado is null ? PoolFijado.Alquilar(Encoding.UTF8.GetByteCount(texto)) : null;
            try
            {
                int longitud = alquilado is null ? 0 : Encoding.UTF8.GetBytes(texto, alquilado);
                return await EnviarEntradaBytesAsync(peticion, alquilado, longitud, apartado, enter, esperarSegundos, isSecreto, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                if (alquilado is not null)
                    PoolFijado.Devolver(alquilado);
            }
        }

        // utf8: alquilado[..longitud] o, si es null, los bytes del apartado (que solo se leen aquí, antes de que el filtro los
        // borre al terminar la llamada).
        private async Task<CallToolResult> EnviarEntradaBytesAsync(Peticion peticion, byte[]? alquilado, int longitud, SecretoApartado? apartado, bool isEnter, int esperarSegundos, bool isSecreto, CancellationToken cancellationToken)
        {
            // Un secreto con caracteres de control: lo que el comando no lea se descarta sin ejecutarse
            // (la cola del protocolo: ConstructorComando.Cola), pero un programa que lee línea a línea podría tomar una segunda línea como otra
            // respuesta y mostrarla o registrarla fuera del enmascarado, y un control que el terminal interpreta (Ctrl+C, Ctrl+U,
            // Ctrl+V...) cambia lo que llega, que ya no es el texto registrado. Se rechaza antes de registrarlo y de enviar nada.
            if (isSecreto && IsSecretoNoAdmitido(BytesEntrada(alquilado, longitud, apartado), isEnter))
                throw new NativeSshException(MensajeSecretoNoAdmitido);

            if (DescribirEntradaNoAdmitida(BytesEntrada(alquilado, longitud, apartado), isEnter) is { } rechazo)
                throw new NativeSshException(rechazo);

            // El conjunto de solo lectura de la sesión se anota antes de comprobarlo: la sesión no envía si al ir a escribir,
            // con el candado de escritura ya tomado, es otro (ssh_set_readonly respondió durante la espera), y entonces se
            // comprueba de nuevo, abajo.
            object generacionSoloLectura = opciones.SoloLecturaEnSesion.Generacion;
            await ExigirEscrituraPermitidaAsync(peticion.Destino, "ssh_input", cancellationToken).ConfigureAwait(false);
            // El secreto se registra antes de enviarlo: su eco llega después. Si la sesión no acepta la entrada (devuelve
            // false: no se escribió nada), no puede haber eco y la copia se quita y se pone a cero en el acto; antes vivía hasta
            // que el comando terminaba (uno encolado que no llega a empezar la dejaba en memoria). Lo mismo si el envío lanza
            // sin haber escrito nada (EntradaNoEnviadaException dentro, o la llamada cancelada mientras esperaba turno): antes
            // el de la sesión se quedaba hasta ssh_disconnect. Si lanza a mitad de la escritura, pudo llegar una parte
            // (SesionShell.DescribirEntradaFallida) y tener eco: el registro se queda y se pone a cero al cerrar la salida, que
            // es lo que ocurre al caer el canal. Nada de este método ni de la sesión pone el texto en un mensaje de error.
            // Con enter=false, el '\n' o '\r' final que admite IsSecretoNoAdmitido es el salto, no parte del secreto: se
            // registra sin él (con él, el eco del programa, que no lo lleva o lleva otro salto, salía en claro).
            // Uno de SecretosSesion.MinBytes o más se registra en la sesión: se tapa en toda respuesta posterior de la sesión
            // (también en la salida de este comando, si es de ssh_exec) hasta ssh_disconnect. Antes solo en la de esta petición,
            // y una variable con él salía en claro en la traza de set -x de la orden siguiente. Uno más corto, y el de la
            // salida de una herramienta (que native_ssh interpreta: ahí no se tapa la de la sesión), se registra además en
            // esta salida, como antes: se tapa en ella y se olvida al terminar.
            RegistroSecreto? registro = null;
            object? registroSesion = null;
            if (isSecreto)
            {
                ReadOnlySpan<byte> utf8 = BytesEntrada(alquilado, longitud, apartado);
                ReadOnlySpan<byte> secretoSinSalto = !isEnter && utf8.Length > 0 && utf8[^1] is (byte)'\n' or (byte)'\r' ? utf8[..^1] : utf8;
                registroSesion = peticion.SecretosSesion?.Registrar(secretoSinSalto);
                if (registroSesion is null || peticion.Salida.SecretosDeSesion is null)
                    registro = peticion.Salida.RegistrarSecreto(secretoSinSalto);
            }

            // Se mira antes de enviar y otra vez tras el rechazo: si el shell se activa justo entre los dos, la entrada se
            // rechazó igualmente porque todavía se estaba abriendo. Las señales del comando enviado y de su marca de inicio se
            // leen antes de intentarlo: solo pasan de false a true, así que un rechazo con una de ellas aún sin marcar es de un
            // comando que todavía no se había enviado o cuyo inicio no constaba (leídas después, una marca que llegara justo
            // tras el rechazo cambiaba el texto por causas que no eran).
            bool isComandoEnviado = peticion.IsComandoEnviado;
            bool isInicioVisto = peticion.IsInicioVisto;
            ShellEntradaEnum antes = ObservarShell(peticion);
            EntradaEnum envio;
            while ((envio = EnviarSinEco(peticion, alquilado, longitud, apartado, isEnter, generacionSoloLectura, registro, registroSesion, cancellationToken)) == EntradaEnum.SoloLecturaCambiado)
            {
                generacionSoloLectura = opciones.SoloLecturaEnSesion.Generacion;
                try
                {
                    await ExigirEscrituraPermitidaAsync(peticion.Destino, "ssh_input", cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when ((registro is not null || registroSesion is not null) && ex is NativeSshException or OperationCanceledException)
                {
                    // Rechazada (o cancelada) sin haber escrito nada: no puede haber eco, y la copia del secreto se quita ya.
                    QuitarRegistros(peticion, registro, registroSesion);
                    throw;
                }
            }

            if (envio == EntradaEnum.NoAdmitida)
            {
                QuitarRegistros(peticion, registro, registroSesion);

                ShellEntradaEnum despues = ObservarShell(peticion);
                throw new NativeSshException(MensajeEntradaNoEnviada(peticion, antes == ShellEntradaEnum.Inactivo ? antes : despues, isComandoEnviado, isInicioVisto));
            }

            await EsperarAsync(peticion.Finalizacion, esperarSegundos, cancellationToken).ConfigureAwait(false);
            // A una petición interna (p. ej. la contraseña que pide sudo en una escritura con sudo=true) la entrada se le envía,
            // pero la respuesta no lleva su salida (MensajePeticionInterna).
            if (peticion.Herramienta is { } herramienta)
            {
                EstadoPeticionEnum estado = peticion.Estado;
                opciones.EstadoLeidoPrueba?.Invoke(peticion);
                return new CallToolResult { Content = [new TextContentBlock { Text = MensajePeticionInterna(peticion, herramienta, $"entrada enviada{(isSecreto ? " como secreto" : string.Empty)} (estado: {estado}), pero su salida no se muestra", estado) }] };
            }

            // Desde lo que aún no dio ninguna respuesta, no desde el envío (Peticion.SiguienteSinDar).
            ResultadoComando resultado = Resultado(peticion, peticion.SiguienteSinDar);
            return DosBloques(isSecreto ? resultado with { Aviso = resultado.Aviso is null ? AvisoEntradaSecreta : $"{resultado.Aviso} {AvisoEntradaSecreta}" } : resultado);
        }

        // El envío a la sesión; si lanza sin haber escrito nada, las copias del secreto salen antes de relanzar.
        private EntradaEnum EnviarSinEco(Peticion peticion, byte[]? alquilado, int longitud, SecretoApartado? apartado, bool isEnter, object generacionSoloLectura, RegistroSecreto? registro, object? registroSesion, CancellationToken cancellationToken)
        {
            try
            {
                return gestor.EnviarEntrada(peticion, BytesEntrada(alquilado, longitud, apartado), isEnter, generacionSoloLectura, cancellationToken);
            }
            catch (Exception ex) when ((registro is not null || registroSesion is not null) && (ex is OperationCanceledException || ex.InnerException is EntradaNoEnviadaException))
            {
                QuitarRegistros(peticion, registro, registroSesion);
                throw;
            }
        }

        // La entrada no se envió: sus copias del secreto, fuera (la de la sesión, solo si nadie más lo había registrado).
        private static void QuitarRegistros(Peticion peticion, RegistroSecreto? registro, object? registroSesion)
        {
            if (registro is not null)
                peticion.Salida.QuitarSecreto(registro);
            if (registroSesion is not null)
                peticion.SecretosSesion?.Quitar(registroSesion);
        }

        private static ReadOnlySpan<byte> BytesEntrada(byte[]? alquilado, int longitud, SecretoApartado? apartado) =>
            alquilado is not null ? alquilado.AsSpan(0, longitud) : apartado!.Bytes;

        internal const string MensajeSecretoNoAdmitido = "No se envió la entrada: con secreto=true el texto debe ser UNA sola línea de caracteres imprimibles, sin ningún carácter de control (0x00-0x1F, 0x7F y U+0080-U+009F: saltos de línea '\\n' o '\\r' en medio, tabulador, Escape, Ctrl+C, Ctrl+D, Ctrl+U, Ctrl+V, NEL...). El salto final lo añade enter=true (con enter=false se admite un '\\n' o un '\\r' al final). Envía cada línea en su propia llamada a ssh_input, cuando el comando la pida, y los caracteres de control sin secreto=true.";

        // Con secreto=true, cualquier carácter de control: los C0 y DEL (saltos de línea, Ctrl+D (VEOF), Ctrl+C, Ctrl+U,
        // Ctrl+V, NUL...) y los C1 (U+0080-U+009F, como NEL o el CSI de 8 bits), que también son de control y antes pasaban.
        // Con enter=false se admite un '\n' o un '\r' al final (el salto que no añade la herramienta). Sobre los bytes UTF-8:
        // los C0 y DEL son un solo byte, y los bytes de un carácter de varios bytes son todos 0x80 o más, así que ningún
        // carácter que no sea ASCII se confunde con ellos; un C1 es 0xC2 seguido de 0x80-0x9F, y ese par solo es el principio
        // de un carácter (un byte de continuación nunca es 0xC2).
        internal static bool IsSecretoNoAdmitido(ReadOnlySpan<byte> utf8, bool isEnter)
        {
            if (!isEnter && !utf8.IsEmpty && utf8[^1] is (byte)'\n' or (byte)'\r')
                utf8 = utf8[..^1];
            if (utf8.IndexOfAnyInRange((byte)0x00, (byte)0x1f) >= 0 || utf8.Contains((byte)0x7f))
                return true;

            ReadOnlySpan<byte> resto = utf8;
            for (int i; (i = resto.IndexOf((byte)0xc2)) >= 0 && i + 1 < resto.Length; resto = resto[(i + 1)..])
                if (resto[i + 1] is >= 0x80 and <= 0x9f)
                    return true;
            return false;
        }

        internal const string MensajeSenalDelTerminal = "No se envió la entrada: lleva Ctrl+C ('\\u0003'), Ctrl+\\ ('\\u001c') o Ctrl+Z ('\\u001a'), y ssh_input NUNCA los envía: el terminal los convierte en señales y vacía lo pendiente, lo que puede abortar la línea con que el shell de ssh_exec espera el final del comando o borrar el comando antes de que el shell lo lea, y entonces lo que se enviara después se ejecutaría como orden (Ctrl+Z, además, dejaría el proceso detenido: no hay control de trabajos). Para interrumpir el comando usa ssh_cancel.";

        internal const string MensajeLnextFinal = "No se envió la entrada: termina en Ctrl+V ('\\u0016', VLNEXT) con enter=false, y el terminal tomaría como un carácter literal lo siguiente que le llegue, también el Ctrl+C con que ssh_cancel interrumpe el comando. Pon el Ctrl+V junto al carácter que debe acompañar, en la misma llamada.";

        // Lo que ssh_input no envía nunca, aunque no sea un secreto (null si se admite; el mensaje nunca lleva el texto):
        // - Ctrl+C (VINTR), Ctrl+\ (VQUIT) y Ctrl+Z (VSUSP), en cualquier sitio. Medido: el comando
        //   va dentro de un 'eval' en la misma línea que su cola, y Ctrl+C aborta la línea entera, cola incluida, así que lo
        //   tecleado después lo ejecutaba bash como orden (y un secreto detrás salía sin enmascarar en el error de bash). Una
        //   trampa 'trap : INT' mantiene viva la línea, pero entonces ni Ctrl+C ni ssh_cancel paran un bucle del propio bash; un
        //   manejador que imprime el marcador y se manda SIGINT a sí mismo ('kill -INT $$') no aborta lo que hay dentro del
        //   'eval' (bash pierde la señal recibida durante una trampa) y ssh_cancel dejaba de parar los bucles. Además, los tres
        //   vacían la entrada pendiente del terminal: enviados justo después de ssh_exec, antes de que bash lea el envío
        //   entero, lo borran y lo tecleado después se ejecuta como orden (medido con Ctrl+C). Con Ctrl+Z, sin control de
        //   trabajos, el proceso queda además detenido. Ctrl+\ por sí solo no aborta la línea (bash ignora SIGQUIT; medido),
        //   pero comparte la carrera del vaciado. La interrupción la hace ssh_cancel (Ctrl+C y una línea de recuperación
        //   aparte, SesionShell.InterrumpirAsync). Coste: ssh_input no puede interrumpir un intérprete interactivo (python,
        //   psql) sin terminar el comando.
        // - Ctrl+V (VLNEXT) como último carácter enviado (enter=false): el terminal tomaría literal lo siguiente que llegue, y
        //   si es el Ctrl+C de ssh_cancel, no lo convertiría en señal.
        // Sobre los bytes UTF-8, como IsSecretoNoAdmitido: los cuatro controles son un solo byte.
        internal static string? DescribirEntradaNoAdmitida(ReadOnlySpan<byte> utf8, bool isEnter) =>
            utf8.IndexOfAny((byte)0x03, (byte)0x1c, (byte)0x1a) >= 0 ? MensajeSenalDelTerminal
            : !isEnter && !utf8.IsEmpty && utf8[^1] == 0x16 ? MensajeLnextFinal
            : null;

        internal const string MensajeApartadoSinSecreto = "No se envió la entrada: el texto llegó apartado como secreto, pero la llamada no trae secreto=true. Repite la llamada con secreto=true.";

        internal const string AvisoEntradaSecreta = "Entrada enviada como secreto: no se ha escrito en los logs, y sus apariciones en las respuestas de este destino (el eco del terminal, la traza de set -x de otra orden, un archivo que lo lleve) salen tapadas con la marca de secreto oculto hasta ssh_disconnect (con menos de 4 bytes, solo en la salida de este comando).";

        // Lo que la sesión del destino deja ver de su shell respecto a una petición en ejecución (ver ShellEntradaEnum). Si el
        // comando ya se envió al shell lo dice la petición (Peticion.IsComandoEnviado).
        private ShellEntradaEnum ObservarShell(Peticion peticion)
        {
            if (gestor.SesionConClave(peticion.Destino.ClaveSesion) is not { } sesion)
                return ShellEntradaEnum.Indeterminado;

            bool isConElComando = ReferenceEquals(sesion.PeticionActual, peticion) && peticion.TiempoEjecucion < peticion.Timeout;
            return !sesion.IsShellActivo
                ? ShellEntradaEnum.Inactivo
                : !isConElComando
                    ? ShellEntradaEnum.Indeterminado
                    : sesion.IsShellInicializado ? ShellEntradaEnum.InicializadoConElComando : ShellEntradaEnum.ActivoConElComando;
        }

        // Por qué no se envió la entrada, con lo que la petición y su sesión dejan ver tras el rechazo (sin afirmar que el
        // comando no admite entrada: un comando en ejecución casi siempre la admite). La sesión rechaza la entrada si la
        // petición no está en ejecución, mientras su shell se abre o se inicializa (la petición ya está en ejecución, pero
        // el comando aún no se ha enviado al shell), durante una interrupción (Ctrl+C o el cierre del canal que la sigue), si
        // ya no es la que ocupa el shell o si no hay sesión. Un fallo de la escritura en el canal no es un rechazo: la sesión
        // lanza su propio error (pudo llegar una parte). Desde fuera se distinguen el estado, si se pidió cancelarla, si el
        // comando ya se había enviado al shell (isComandoEnviado, leída antes de intentarlo) y lo que se ve del shell
        // (ShellEntradaEnum): sin el comando enviado, el shell se está abriendo o inicializando (o, ya inicializado, el envío
        // del comando que acaba de empezar está en curso); con él enviado, su canal se cerró después o se está interrumpiendo
        // o cerrando (lo que queda se enumera).
        // isInicioVisto: si constaba la marca de inicio antes de intentarlo.
        internal static string MensajeEntradaNoEnviada(Peticion peticion, ShellEntradaEnum shell, bool isComandoEnviado, bool isInicioVisto) => peticion.Estado switch
        {
            EstadoPeticionEnum.Encolado => $"No se envió la entrada: el comando {peticion.IdTexto} sigue encolado, esperando su turno en el shell de {peticion.Destino.Clave}. Envíala cuando esté en ejecución (ssh_status).",
            EstadoPeticionEnum.Ejecutando when peticion.IsCancelacionSolicitada => $"No se envió la entrada: el comando {peticion.IdTexto} se está cancelando (Ctrl+C enviado o cierre del canal del shell en curso, por ssh_cancel o ssh_reset_shell) y mientras tanto el shell no admite entrada.",
            EstadoPeticionEnum.Ejecutando when peticion.IsInicioRechazado => $"No se envió la entrada: el shell de {peticion.Destino.Clave} respondió que no va a ejecutar el comando {peticion.IdTexto} (no llegó a empezar: termina enseguida con la causa) y ya no admitirá entrada. No reintentes: mira cómo terminó con ssh_output.",
            EstadoPeticionEnum.Ejecutando when shell == ShellEntradaEnum.Inactivo && !isComandoEnviado => $"No se envió la entrada al comando {peticion.IdTexto}, que sigue en ejecución: el shell de {peticion.Destino.Clave} todavía se está abriendo (conexión, inicio de sesión o inicialización del shell) y el comando aún no se le ha enviado. {ReintentoTrasApertura}",
            EstadoPeticionEnum.Ejecutando when shell == ShellEntradaEnum.Inactivo => $"No se envió la entrada al comando {peticion.IdTexto}, que sigue en ejecución: el canal del shell de {peticion.Destino.Clave} se acaba de cerrar o se perdió la conexión después de enviarle el comando: el comando terminará como shell perdido y el siguiente abrirá un shell nuevo.",
            EstadoPeticionEnum.Ejecutando when shell == ShellEntradaEnum.InicializadoConElComando && !isComandoEnviado => $"No se envió la entrada al comando {peticion.IdTexto}, que sigue en ejecución: el shell de {peticion.Destino.Clave} ya está abierto e inicializado, pero el comando acaba de empezar y todavía no se le ha enviado. Reintenta en un momento; si sigue fallando, comprueba su estado con ssh_output o ssh_status.",
            EstadoPeticionEnum.Ejecutando when shell == ShellEntradaEnum.ActivoConElComando && !isComandoEnviado => $"No se envió la entrada al comando {peticion.IdTexto}, que sigue en ejecución: el shell de {peticion.Destino.Clave} tiene el canal abierto, pero aún se está inicializando (primer comando del destino, tras ssh_reset_shell o con un inicio de sesión lento) y el comando todavía no se le ha enviado. {ReintentoTrasApertura}",
            EstadoPeticionEnum.Ejecutando when !isComandoEnviado => $"No se envió la entrada al comando {peticion.IdTexto}, que sigue en ejecución: el comando todavía no se le ha enviado al shell de {peticion.Destino.Clave} (acaba de empezar, o se está interrumpiendo por su timeout o cerrando la sesión antes de enviarlo). Reintenta en un momento; si sigue fallando, comprueba su estado con ssh_output o ssh_status.",
            EstadoPeticionEnum.Ejecutando when !isInicioVisto => $"No se envió la entrada al comando {peticion.IdTexto}, que sigue en ejecución: ya se envió al shell de {peticion.Destino.Clave}, pero el shell aún no ha confirmado que lo empezó, y native_ssh solo envía entrada a un comando que consta que está en marcha (antes, lo enviado podría llegar al protocolo o al prompt). Reintenta en un momento; si sigue fallando, comprueba su estado con ssh_output o ssh_status.",
            EstadoPeticionEnum.Ejecutando => $"No se envió la entrada al comando {peticion.IdTexto}, que sigue en ejecución: el shell no la admitió en este momento (se está interrumpiendo por su timeout, la sesión se está cerrando con ssh_disconnect o ya no es el comando que ocupa el shell). Comprueba su estado con ssh_output o ssh_status antes de reintentar.",
            EstadoPeticionEnum.Completado or EstadoPeticionEnum.Cancelado or EstadoPeticionEnum.TiempoAgotado or EstadoPeticionEnum.ShellPerdido or EstadoPeticionEnum.Error => $"No se envió la entrada: el comando {peticion.IdTexto} ya terminó (estado {peticion.Estado}).",
            _ => $"No se envió la entrada: el comando {peticion.IdTexto} está en un estado desconocido ({peticion.Estado})."
        };

        private const string ReintentoTrasApertura = "Reintenta en unos segundos (ssh_status muestra isShellActivo=true en cuanto el canal está abierto, aunque la inicialización puede tardar algo más); si sigue fallando, comprueba su estado con ssh_output o ssh_status.";
    }
}
