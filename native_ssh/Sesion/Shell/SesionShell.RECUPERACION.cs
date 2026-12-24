using System.Diagnostics;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Sesion.Shell
{
    public sealed partial class SesionShell
    {
        private const string DetalleCtrlCEnviado = "se envió Ctrl+C al proceso.";

        // El Ctrl+C no se manda hasta que pasa PausaTrasInicio desde la marca de inicio de la orden. Mientras bash la arranca, sale mal
        // de dos maneras (medido con las líneas del protocolo en bash 4.2 a 5.3, cancelando de 0 a 40 ms después del envío):
        // - si cae mientras bash lee la línea del envío, lo que ya tenía en su búfer se junta con lo siguiente que se le escribe: un
        //   error de sintaxis o una comilla abierta, y el shell no vuelve;
        // - si cae justo al lanzar un programa, antes de su exec, bash abandona la línea y vuelve al prompt, pero el programa sigue vivo
        //   y lee del mismo terminal que la red: la línea de recuperación contestaba a su pregunta.
        // Con la marca, la línea ya está leída, y tras la pausa el primer programa ya está en marcha (20 ms bastan con el servidor libre;
        // con él cargado, 50 dejaban pasar algún caso). Queda la segunda si el Ctrl+C cae justo cuando un script lanza otro. La marca se
        // espera como mucho ParteDelInicio de EsperaTrasCtrlC (2 s de los 5 de serie): si no llega, el Ctrl+C se manda igual.
        private static readonly TimeSpan PausaTrasInicio = TimeSpan.FromMilliseconds(100);
        private const double ParteDelInicio = 0.4;

        // Lo menos que pasa entre el Ctrl+C y la línea de recuperación, aunque ya conste que la orden no lee el terminal. Un Ctrl+C justo al
        // lanzar la cola de la orden devuelve el shell a su prompt y deja la cola viva, huérfana y aún sin empezar: escrita en ese momento,
        // la línea la leía solo la red, la cancelación se daba por buena y la cola, al empezar, se comía parte de la orden siguiente, que
        // no llegaba a correr. Pasado este tiempo ya lee, y sale con uno de los centinelas de la línea.
        private static readonly TimeSpan PausaTrasCtrlC = TimeSpan.FromMilliseconds(300);

        // Lo que se espera a la respuesta de la línea de recuperación antes de su único reenvío, y lo menos que se espera después: con el
        // shell ya leyendo el terminal, aparte de EsperaTrasCtrlC. Con el cierre sin confirmar, la cancelación entera tarda 7,75 s como mucho
        // (EsperaColgar), y 7,95 si el shell vuelve a su prompt justo al vencer y no contesta (MinEsperaColgar).
        private static readonly TimeSpan EsperaAntesDelReenvio = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan MinEsperaTrasReenvio = TimeSpan.FromMilliseconds(1000);

        // Lo que puede tardar TryColgarAsync. Un canal exec tarda décimas, pero en un servidor sin CPU libre pasa del segundo, y cerrar
        // antes de que llegue el SIGHUP es lo que deja seguir a la lista (con 750 ms, en Rocky 8, 1 de cada 14 veces). Caben también los
        // 0,5 s que el guion espera a que el shell muera. Con un servidor que no responde, la cancelación entera (EsperaTrasCtrlC,
        // esto y el cierre sin confirmar) cabe en lo que espera ssh_cancel.
        // Es lo que queda hasta EsperaTrasCtrlC más esto: menos, si el shell volvió con el plazo casi agotado y después no contestó.
        private static readonly TimeSpan EsperaColgar = TimeSpan.FromMilliseconds(1750);
        private static readonly TimeSpan MinEsperaColgar = TimeSpan.FromMilliseconds(250);

        // Lo que se espera, como mucho, a saber si otro proceso lee el terminal (QuienLeeAsync), desde que el shell vuelve a su prompt.
        // Con el servidor libre y cerca cabe en PausaTrasCtrlC; con él cargado un canal exec tarda décimas, alguna vez más de un segundo, y con
        // él lejos, dos idas y vueltas. Si vence, no se sabe, y se escribe: con un segundo, un servidor cargado dejaba pasar a alguno que iba a
        // leer. Si el shell vuelve con EsperaTrasCtrlC casi agotada, lo menos: cerrar el canal después sigue cabiendo en lo que espera
        // ssh_cancel.
        private static readonly TimeSpan EsperaOtroLector = TimeSpan.FromMilliseconds(3000);
        private static readonly TimeSpan MinEsperaOtroLector = TimeSpan.FromMilliseconds(200);

        // Lo que se sigue mirando si hay alguien. A quien lee, por otro canal, lo que falta de EsperaTrasCtrlC menos MargenOtroLector, que es para que la
        // respuesta llegue antes de que venza. A un programa de la orden que está vivo y no lee, primero IntervaloOtroLector, para no contar a lo que está
        // acabando, y después EsperaPuedeLeer.
        private static readonly TimeSpan IntervaloOtroLector = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan MargenOtroLector = TimeSpan.FromMilliseconds(1000);
        private static readonly TimeSpan EsperaPuedeLeer = TimeSpan.FromMilliseconds(1500);

        // Un proceso es de la orden si arrancó después de su marca de inicio; con esto de más, por lo que tarda cada marca en llegar.
        private static readonly TimeSpan MargenArranqueOrden = TimeSpan.FromSeconds(1);

        // Por qué no se sabe quién lee el terminal, para el aviso.
        private const string NoRespondio = "el servidor no respondió a tiempo";
        private const string NoAdmitioOtroCanal = "el servidor no admitió otro canal";
        private const string NoLoDijo = "el servidor no dijo en qué espera cada proceso";
        private const string NoSeEjecuto = "la comprobación no se pudo ejecutar";
        private const string VolvioTarde = "el shell volvió a su prompt sin tiempo para mirarlo";

        // Se miró, y no se vio leer a nadie; pero queda quien puede: no es que no se pudiera comprobar.
        private const string SigueEnMarcha = "Sigue en marcha algo lanzado con la orden que puede leer del terminal";

        // Cuando el terminal se cierra sin más: el shell acabó, cayó la conexión o el canal dejó de valer.
        private const string RecibeElFinDeLaEntrada = "Si un programa de la orden seguía preguntando algo, recibe el fin de la entrada: compruébalo antes de seguir.";

        // Quién lee el terminal con el shell ya en su prompt: otro, o nadie más, que se sepa. SinSaber: por qué no se puede asegurar, también si
        // queda vivo uno de la orden: puede tardar en volver a preguntar, esperar con 'select' o leer sin que se le vea (el de otro usuario).
        private readonly record struct LectorDelTerminal(bool IsOtro, string? SinSaber);

        // Devuelve qué se hizo con el proceso (para el estado final) y el aviso sobre el shell; null si la orden acabó, o bash abandonó
        // su línea, antes de mandarle el Ctrl+C: su resultado está en 'espera'. Solo afirma que se envió Ctrl+C, que el shell no volvió a
        // su prompt o que la conexión sigue abierta cuando es cierto.
        private async Task<(string Detalle, string? Aviso)?> InterrumpirAsync(ShellAbierto canal, Peticion peticion, TaskCompletionSource<int> espera)
        {
            DepuracionInterna.Escribir($"destino={Destino.Clave} peticion={peticion.IdTexto} estado={peticion.Estado} isSinPerfil={canal.IsSinPerfil} isInicioVisto={peticion.IsInicioVisto}");
            long desde = Stopwatch.GetTimestamp();
            lock (_candadoProceso)
                _isInterrumpiendo = true;
            await EsperarElInicioAsync(peticion, espera.Task).ConfigureAwait(false);
            TaskCompletionSource<int> recuperacion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource terminalLibre = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Guid idRecuperacion = Guid.NewGuid();
            IConexionSsh? conexion;
            bool isEnviado;

            // La escritura en curso puede ser la de una entrada atascada (ssh_input con el envío TCP lleno o la ventana del
            // canal agotada): no se espera sin límite. Sin el candado no se escribe Ctrl+C ni se cierra el canal, porque
            // cerrarlo con esa escritura dentro de SSH.NET podría sacar datos tras el CLOSE y OpenSSH cortaría la conexión: se
            // abandona (el siguiente comando no puede escribir en la entrada del proceso que sigue vivo).
            if (!TryTomarCandadoEscritura(canal))
            {
                _logger.InterrupcionSinCandadoEscritura(Destino.Clave);
                string duracion = DescribirDuracionEscritura(canal);
                if (!AbandonarCanal(canal))
                    return ("no se envió Ctrl+C porque el canal del shell ya estaba cerrado.", "El siguiente comando abrirá un shell nuevo.");

                return ($"no se envió Ctrl+C: el shell sigue enviando datos{duracion} que el servidor no acepta (no lee de la conexión, la red no responde o el canal tiene agotada su ventana), así que el proceso sigue en ejecución en el servidor.",
                    "Ese shell queda abandonado: no se le enviará nada más (ni comandos ni otra entrada), aunque la entrada pendiente aún puede llegar al proceso, y se cerrará en cuanto el servidor acepte esos datos (al cerrarse su terminal, el proceso normalmente termina por SIGHUP); hasta entonces ocupa una sesión en el servidor y una de las plazas de canales aparte. El siguiente comando abrirá un shell nuevo sobre la misma conexión: las variables exportadas y el resto del estado del shell (funciones, alias, opciones) se perderán; el directorio fijado con ssh_set_cwd se conserva. Si el servidor no lee de la conexión, el shell nuevo tampoco podrá abrirse hasta que lea. ssh_disconnect cierra la conexión y lo libera todo (la siguiente operación abrirá una conexión nueva).");
            }

            try
            {
                bool isCanalVigente;
                bool isAcabada;
                lock (_candadoProceso)
                {
                    isCanalVigente = ReferenceEquals(_canal, canal);
                    // Procesar deja de esperar el resultado bajo este candado, al recibirlo.
                    isAcabada = isCanalVigente && !ReferenceEquals(_esperaMarcador, espera);
                    conexion = _conexionDelCanal;
                    if (isCanalVigente && !isAcabada)
                    {
                        // No con canal.UltimaCola: ya es el id de este envío, no el de la cola anterior cuyo recuento, como
                        // la marca de inicio de este envío, puede llegar todavía si el Ctrl+C se adelantó a ellos.
                        _escaner.ReiniciarTrasInterrupcion(idRecuperacion, peticion.Id);
                        _salidaActual = peticion.Salida;
                        _esperaMarcador = recuperacion;
                        _esperaTerminalLibre = terminalLibre;
                        // Lo que el Ctrl+C haga escribir detrás (el salto de bash) no suelta en claro lo retenido como principio
                        // de un secreto (BufferSalida.MarcarInterrupcion).
                        peticion.Salida.MarcarInterrupcion();
                    }
                }

                if (isAcabada)
                    return null;
                if (!isCanalVigente)
                    return ("no se envió Ctrl+C porque el canal del shell ya estaba cerrado.", "El siguiente comando abrirá un shell nuevo.");

                Componer(canal, EscrituraEnum.CtrlC, idRecuperacion, null);
                isEnviado = TryEnviarBajoCandado(canal);
            }
            finally
            {
                SoltarCandadoEscritura(canal);
            }

            long enviado = Stopwatch.GetTimestamp();
            // Tras el Ctrl+C no se escribe nada en el terminal hasta que consta que la orden interrumpida ya no lo lee: que acabó y lo lee
            // su cola, o que bash abandonó su línea y lo lee la red del prompt (EscanerMarcador.IsTerminalLibre). Si lo interrumpido
            // atrapa el Ctrl+C y acaba bien, el shell sigue con el resto de la orden, y la línea de recuperación, que empezaba por un
            // salto, contestaba a un '¿Borrar? [S/n]' que viniera detrás; un 'sudo' que termina se la tragaba, o la tomaba por
            // contraseñas si estaba pidiendo la suya (intentos gastados; con pam_faillock, la cuenta bloqueada). Mientras tanto la
            // entrada sigue rechazada (_isInterrumpiendo). Si no llega a constar, el canal se cierra sin haber tecleado nada: un
            // programa que ignora el Ctrl+C (o con el terminal en modo raw, donde es un byte más de su entrada), un shell interactivo
            // anidado o una pregunta que espera respuesta, que desde aquí no se distinguen. Y sin un segundo Ctrl+C: hay programas que
            // lo toman por «sal ya, aunque se pierdan datos».
            // La línea comprueba además que la ejecuta el shell de la sesión (IdentidadShell): si la leyera otro, su marcador llega con
            // MarcadorFin.CodigoShellAnidado y el canal se cierra en lugar de dar la cancelación por buena.
            // Que el shell haya vuelto a su prompt tampoco dice que no quede un programa de la orden: bash 4.4 y 5.0 no esperan al de un '$( )',
            // y ninguno al de un '< <( )' ni al de '&'. Si atrapa el Ctrl+C y vuelve a preguntar, leería él la línea y, si pregunta otra vez, el
            // principio de la orden siguiente, que no llegaría a empezar. Se mira mientras pasa la pausa (QuienLeeAsync), y si sigue ahí
            // al vencer el plazo se cierra el canal igual, sin haber escrito.
            bool isTerminalLibre = false;
            LectorDelTerminal lector = default;
            bool isRecuperacionEnviada = false;
            if (isEnviado)
            {
                isTerminalLibre = await TryEsperarAsync(Task.WhenAny(terminalLibre.Task, recuperacion.Task), _opciones.EsperaTrasCtrlC - Stopwatch.GetElapsedTime(desde)).ConfigureAwait(false);
                if (isTerminalLibre)
                {
                    Task<LectorDelTerminal> mirada = QuienLeeAsync(canal, peticion, recuperacion.Task, desde);
                    await Task.WhenAll(mirada, PausarAsync(recuperacion.Task, PausaTrasCtrlC - Stopwatch.GetElapsedTime(enviado))).ConfigureAwait(false);
                    lector = await mirada.ConfigureAwait(false);
                }

                isRecuperacionEnviada = isTerminalLibre && !lector.IsOtro && (recuperacion.Task.IsCompleted || TryEscribirRecuperacion(canal, idRecuperacion));
            }

            int? codigo = null;
            if (isRecuperacionEnviada)
            {
                if (!await TryEsperarAsync(recuperacion.Task, EsperaAntesDelReenvio).ConfigureAwait(false))
                {
                    // La cola viva junto a la red (PausaTrasCtrlC): las dos se reparten la línea, y puede que no llegue entera a ninguna
                    // (medido en Alpine: 1 de unas 530 cancelaciones hechas al acabar la orden). Con la orden acabada no queda ningún
                    // programa suyo que pueda leer el reenvío, y ya solo hay un lector. Si se ejecutan las dos líneas, el marcador de la
                    // segunda se descarta con _idRecuperacionReenviada.
                    bool isOrdenAcabada;
                    lock (_candadoProceso)
                        isOrdenAcabada = _escaner.IsFinInterrumpidoVisto;
                    if (isOrdenAcabada && TryEscribirRecuperacion(canal, idRecuperacion))
                        lock (_candadoProceso)
                            _idRecuperacionReenviada = idRecuperacion;
                    TimeSpan resto = _opciones.EsperaTrasCtrlC - Stopwatch.GetElapsedTime(desde);
                    _ = await TryEsperarAsync(recuperacion.Task, resto > MinEsperaTrasReenvio ? resto : MinEsperaTrasReenvio).ConfigureAwait(false);
                }

                codigo = recuperacion.Task.IsCompletedSuccessfully ? await recuperacion.Task.ConfigureAwait(false) : null;
            }
            else if (!isTerminalLibre)
                lock (_candadoProceso)
                    codigo = _escaner.IsFinDeOtroShell ? MarcadorFin.CodigoShellAnidado : null;

            // La recuperación, o la cola de la orden, la ejecutó otro shell que leía del mismo terminal: uno interactivo anidado que abrió
            // el comando (sudo -i, su -, ssh a otra máquina, bash -i) o uno que sustituyó al de la sesión con exec. Si se diera la
            // cancelación por buena, los comandos siguientes se ejecutarían dentro de él (quizá como root o en otra máquina): se cierra
            // el canal.
            if (codigo == MarcadorFin.CodigoShellAnidado)
            {
                _logger.ShellAnidadoDetectado(Destino.Clave);
                string cierre = DescribirCierreTrasShellAjeno(TryCerrarCanal(canal));
                return ("se envió Ctrl+C, pero no lo recibió el shell de la sesión sino otro que sigue vivo en su terminal: un shell interactivo anidado que el comando había abierto (p. ej. sudo -i, su -, ssh a otra máquina o bash -i) o uno que sustituyó al de la sesión con exec (exec bash, exec sh, exec su…).",
                    $"Para que los comandos siguientes no se ejecuten dentro de ese shell (quizá como otro usuario o en otra máquina) {cierre}. {DescribirShellNuevoTrasCierre(conexion)}");
            }

            // Se escribió sin poder asegurar que no leyera otro: si era un programa de la orden, pudo tomar la línea por una respuesta.
            string? sinSaber = !isRecuperacionEnviada ? null : lector.SinSaber switch
            {
                null => null,
                SigueEnMarcha => $"{SigueEnMarcha}: si estaba preguntando algo, puede haber leído una línea de native_ssh. Compruébalo antes de seguir.",
                string porQue => $"No se pudo comprobar si algún programa de la orden seguía leyendo del terminal ({porQue}): si la orden estaba preguntando algo, puede haber leído una línea de native_ssh. Compruébalo antes de seguir."
            };
            if (codigo is int final)
                return final != CodigoCanalCerrado
                    ? (DetalleCtrlCEnviado, sinSaber)
                    : (DetalleCtrlCEnviado, conexion is { IsConectada: true }
                        ? $"El shell se cerró al interrumpir; el siguiente comando abrirá uno nuevo y las variables exportadas se perderán. {RecibeElFinDeLaEntrada}"
                        : $"El shell se cerró al interrumpir porque se perdió la conexión SSH; el siguiente comando reconectará y abrirá uno nuevo, y las variables exportadas se perderán. {RecibeElFinDeLaEntrada}");

            // El shell no volvió a su prompt, o volvió y no contestó, o no se le escribió porque otro lee su terminal: se cierra su canal, con el SIGHUP
            // por delante. También si no contestó: la línea pudo leerla un programa que no se vio, y sin la señal leería después el fin de la entrada.
            bool isOcupado = isEnviado && (!isTerminalLibre || lector.IsOtro || isRecuperacionEnviada);
            int? colgado = isOcupado ? await TryColgarAsync(canal, desde).ConfigureAwait(false) : null;
            bool isNadaSigue = colgado == 0;
            CierreCanalEnum cierreCanal = TryCerrarCanal(canal);
            bool isConectada = conexion is { IsConectada: true };
            // Con el SIGHUP, el canal pudo cerrarse solo antes, también si la respuesta no llegó a tiempo: lo cerró native_ssh igual, y con el
            // shell muerto no sigue nada. Si el guion contestó otra cosa, manda lo que vio: puede haber muerto solo el líder del terminal.
            if (isConectada && isOcupado && cierreCanal == CierreCanalEnum.YaCerrado)
            {
                isNadaSigue = colgado is null or 0;
                cierreCanal = CierreCanalEnum.Confirmado;
            }

            string siguiente = isConectada
                ? "El siguiente comando abrirá un shell nuevo sobre la misma conexión y las variables exportadas se perderán."
                : "El siguiente comando reconectará y abrirá un shell nuevo, y las variables exportadas se perderán.";
            if (!isEnviado)
                return ("no se pudo enviar Ctrl+C al proceso.", isConectada
                    ? $"El canal del shell ya no admitía escrituras: se cerró. {siguiente} {RecibeElFinDeLaEntrada}"
                    : $"El canal del shell ya no admitía escrituras porque se perdió la conexión SSH: se cerró. {siguiente} {RecibeElFinDeLaEntrada}");

            if (isTerminalLibre && !isOcupado)
                return (DetalleCtrlCEnviado, isConectada
                    ? $"El canal del shell dejó de admitir escrituras antes de la línea que lo devuelve a un estado conocido: se cerró. {siguiente} {RecibeElFinDeLaEntrada}"
                    : $"Se perdió la conexión SSH antes de enviar la línea que devuelve el shell a un estado conocido: se cerró el canal del shell. {siguiente} {RecibeElFinDeLaEntrada}");

            // Como con ssh_reset_shell, que no manda el SIGHUP por delante (TryColgarAsync).
            if (isOcupado && !isNadaSigue)
                siguiente = $"El programa, o parte de lo que va detrás de una orden que espera algo del terminal (un read, o un programa que lo lee), puede seguir en marcha: compruébalo con ps. {siguiente}";
            // La línea se escribió y nadie contestó: se la pudo quedar uno que no se vio.
            if (isRecuperacionEnviada)
                siguiente = $"{siguiente} {sinSaber ?? "Esa línea puede haberla leído un programa lanzado con la orden: si estaba preguntando algo, compruébalo antes de seguir."}";

            // Que la conexión sigue abierta solo se afirma si el servidor confirmó el cierre del canal: congelado (o con un
            // bash que no muere al perder el terminal) no lo confirma, y entonces no se sabe si responde.
            string causa = lector.IsOtro
                ? "El shell volvió a su prompt tras el Ctrl+C, pero un programa de la orden, o uno en segundo plano, seguía leyendo del terminal (native_ssh no le ha escrito nada, pero al cerrarse el terminal recibe el fin de la entrada: si estaba preguntando algo, compruébalo antes de seguir)"
                : isTerminalLibre
                ? "El shell volvió a su prompt tras el Ctrl+C, pero no contestó a la línea que lo devuelve a un estado conocido"
                : $"El shell no volvió a su prompt en {_opciones.EsperaTrasCtrlC.TotalSeconds:0.#} s. Puede que el programa ignore el Ctrl+C, que sea un shell interactivo anidado (sudo -i, su -, ssh a otra máquina, bash -i) o uno que sustituyó al de la sesión con exec, o que la orden siguiera y espere una respuesta (native_ssh no ha contestado a nada, pero al cerrarse el terminal ese programa recibe el fin de la entrada: si estaba preguntando algo, compruébalo antes de seguir)";
            if (!isConectada)
                return (DetalleCtrlCEnviado, $"{causa}. Se perdió la conexión SSH y se cerró el canal del shell. {siguiente}");

            return (DetalleCtrlCEnviado, cierreCanal switch
            {
                CierreCanalEnum.Confirmado => $"{causa}: se cerró el canal del shell (la conexión TCP sigue abierta). {siguiente}",
                CierreCanalEnum.YaCerrado => $"{causa}. El canal del shell ya se había cerrado (desde el servidor o al perderse la conexión). {siguiente}",
                CierreCanalEnum.SinConfirmar => $"{causa}: se cerró el canal del shell, pero el servidor no confirmó el cierre en {EsperaCierreCanalShell.TotalSeconds:0.#} s (puede que no responda, o que el proceso siga vivo sin terminal). {siguiente} Si las operaciones siguientes tampoco responden, ssh_disconnect cierra la conexión.",
                _ => throw new ArgumentOutOfRangeException(nameof(canal), cierreCanal, null)
            });
        }

        // Hasta que se puede mandar el Ctrl+C (PausaTrasInicio desde que llegó la marca de inicio) o la orden acaba sola ('fin', que
        // también termina si se cierra el canal: ssh_reset_shell). Con la sesión cerrándose, lanza.
        private async Task EsperarElInicioAsync(Peticion peticion, Task fin)
        {
            await PausarAsync(Task.WhenAny(fin, peticion.InicioVisto), _opciones.EsperaTrasCtrlC * ParteDelInicio).ConfigureAwait(false);
            if (peticion.IsInicioVisto)
                await PausarAsync(fin, PausaTrasInicio - Stopwatch.GetElapsedTime(await peticion.InicioVisto.ConfigureAwait(false))).ConfigureAwait(false);
        }

        // Deja pasar 'pausa', si queda, salvo que 'fin' termine antes. Con la sesión cerrándose, lanza.
        private async Task PausarAsync(Task fin, TimeSpan pausa)
        {
            if (pausa > TimeSpan.Zero)
                _ = await Task.WhenAny(fin, Task.Delay(pausa, _cierre.Token)).ConfigureAwait(false);
            _cierre.Token.ThrowIfCancellationRequested();
        }

        // false si vence la espera. Con la sesión cerrándose, lanza.
        private async Task<bool> TryEsperarAsync(Task tarea, TimeSpan espera)
        {
            try
            {
                await tarea.WaitAsync(espera > TimeSpan.Zero ? espera : TimeSpan.Zero, _cierre.Token).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException ex)
            {
                // Flujo normal: venció la espera; quien llama lo trata como sin respuesta.
                DepuracionInterna.Escribir($"sin respuesta del shell en {espera}: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // Antes de cerrar el canal de un shell que no volvió a su prompt, SIGHUP a su bash y a lo que tenga en primer plano, por un canal
        // exec (ConstructorComando.ScriptColgar, que dice cuándo mata a ese bash). Al cerrarse el terminal, el núcleo hace fallar el 'read' que
        // esperaba y después manda el SIGHUP, solo al líder de la sesión: mientras tanto bash seguía con lo de detrás (el 'rm' de un '¿Borrar?
        // [S/n]'). Medido en bash 4.2 a 5.3 con el servidor cargado: entre 1 y 8 de cada 100 veces, y casi siempre si bash no es el líder; con
        // la señal delante, ninguna. Devuelve el código del guion, o null si no se supo (el servidor no admite otro canal, MaxSessions 1, o no
        // responde). El canal se cierra igual, y salvo con 0 el aviso dice lo que puede pasar.
        private async Task<int?> TryColgarAsync(ShellAbierto canal, long desde)
        {
            TimeSpan espera = _opciones.EsperaTrasCtrlC + EsperaColgar - Stopwatch.GetElapsedTime(desde);
            using CancellationTokenSource limite = CancellationTokenSource.CreateLinkedTokenSource(_cierre.Token);
            limite.CancelAfter(espera > EsperaColgar ? EsperaColgar : espera > MinEsperaColgar ? espera : MinEsperaColgar);
            try
            {
                ResultadoCanalExec resultado = await EjecutarExecDeInterrupcionAsync(ConstructorComando.ScriptColgar(canal.Identidad!.Value), EsperaColgar, limite.Token).ConfigureAwait(false);
                resultado.Borrar();
                return resultado.CodigoSalida;
            }
            catch (Exception ex) when (ex is OperationCanceledException or NativeSshException)
            {
                _cierre.Token.ThrowIfCancellationRequested();
                DepuracionInterna.Escribir($"no se supo si llegó el SIGHUP de antes de cerrar el canal: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        // Quién lee el terminal con el shell ya en su prompt (ConstructorComando.ScriptOtroLector): otro, si sigue ahí al vencer EsperaTrasCtrlC. Si no
        // se puede saber, nadie más y por qué: el servidor no admite otro canal (MaxSessions 1), no responde a tiempo o no deja mirar (sin /proc). Si
        // 'fin' termina, el canal se cerró, y da igual.
        private async Task<LectorDelTerminal> QuienLeeAsync(ShellAbierto canal, Peticion peticion, Task fin, long desde)
        {
            if (fin.IsCompleted)
                return default;

            // Sin su marca de inicio no se sabe cuándo empezó: cuenta como suyo todo lo que haya.
            TimeSpan deLaOrden = peticion.IsInicioVisto ? Stopwatch.GetElapsedTime(await peticion.InicioVisto.ConfigureAwait(false)) + MargenArranqueOrden : TimeSpan.MaxValue;
            TimeSpan resto = _opciones.EsperaTrasCtrlC - Stopwatch.GetElapsedTime(desde);
            TimeSpan tope = resto > EsperaOtroLector ? EsperaOtroLector : resto > MinEsperaOtroLector ? resto : MinEsperaOtroLector;
            (int? codigo, string? sinSaber) = await MirarQuienLeeAsync(canal, TimeSpan.Zero, IntervaloOtroLector, deLaOrden, tope, fin).ConfigureAwait(false);
            // Mientras solo se sabe que alguien puede leer, la mirada contesta en cuanto le ve hacerlo; ya visto, otra dice si sigue al final. La última
            // decide. Si no lo sabe o no responde (el servidor cargado puede cortarla), vale lo que ya se vio: es otro solo si se le vio leer.
            for (bool isUltima = false; !isUltima && codigo is ConstructorComando.CodigoOtroLector or ConstructorComando.CodigoPuedeLeer;)
            {
                bool isVisto = codigo == ConstructorComando.CodigoOtroLector;
                resto = _opciones.EsperaTrasCtrlC - Stopwatch.GetElapsedTime(desde) - MargenOtroLector;
                (int? siguiente, sinSaber) = resto > TimeSpan.Zero
                    ? await MirarQuienLeeAsync(canal, isVisto ? resto : TimeSpan.Zero, resto < EsperaPuedeLeer ? resto : EsperaPuedeLeer, deLaOrden, resto + MargenOtroLector, fin).ConfigureAwait(false)
                    : (null, VolvioTarde);
                isUltima = isVisto || siguiente != ConstructorComando.CodigoOtroLector;
                codigo = siguiente ?? codigo;
            }

            return fin.IsCompleted ? default
                : codigo == ConstructorComando.CodigoOtroLector ? new LectorDelTerminal(IsOtro: true, SinSaber: null)
                : new LectorDelTerminal(IsOtro: false, sinSaber);
        }

        // El código de ScriptOtroLector (0, CodigoOtroLector o CodigoPuedeLeer; null si no se sabe) y por qué no se puede asegurar que no lea otro. Con
        // la sesión cerrándose, lanza.
        private async Task<(int? Codigo, string? SinSaber)> MirarQuienLeeAsync(ShellAbierto canal, TimeSpan hasta, TimeSpan dudas, TimeSpan deLaOrden, TimeSpan tope, Task fin)
        {
            static int Centesimas(TimeSpan tiempo) => (int)Math.Min(tiempo.TotalMilliseconds / 10, int.MaxValue);
            int rechazados = CanalesRechazados;
            using CancellationTokenSource limite = new(tope);
            try
            {
                Task<ResultadoCanalExec> mirada = EjecutarExecDeInterrupcionAsync(ConstructorComando.ScriptOtroLector(canal.Identidad!.Value, Centesimas(hasta), Centesimas(dudas), Centesimas(deLaOrden)), tope, limite.Token);
                if (await Task.WhenAny(mirada, fin).ConfigureAwait(false) != mirada)
                    await limite.CancelAsync().ConfigureAwait(false);
                ResultadoCanalExec resultado = await mirada.ConfigureAwait(false);
                resultado.Borrar();
                return resultado.CodigoSalida switch
                {
                    0 or ConstructorComando.CodigoOtroLector => (resultado.CodigoSalida, null),
                    ConstructorComando.CodigoPuedeLeer => (resultado.CodigoSalida, SigueEnMarcha),
                    // Los de 'timeout' al cortar el script en el servidor: 124, 137 si hubo que matarlo y 143 el de busybox.
                    124 or 137 or 143 => (null, NoRespondio),
                    _ => (null, NoLoDijo)
                };
            }
            catch (Exception ex) when (ex is OperationCanceledException or NativeSshException)
            {
                _cierre.Token.ThrowIfCancellationRequested();
                DepuracionInterna.Escribir($"no se sabe si otro proceso lee el terminal: {ex.GetType().Name}: {ex.Message}");
                // Rechazado el canal de más, se espera a que acabe una lectura (EjecutarExecDeInterrupcionAsync), y vence esa espera.
                return (null, CanalesRechazados != rechazados ? NoAdmitioOtroCanal : ex is OperationCanceledException ? NoRespondio : NoSeEjecuto);
            }
        }

        // La línea de recuperación tras Ctrl+C, solo si el canal sigue siendo el vigente. La espera al candado es acotada,
        // aunque solo lo puede retener una entrada que llegó antes de la interrupción y que ya no escribe.
        private bool TryEscribirRecuperacion(ShellAbierto canal, Guid idRecuperacion)
        {
            if (!TryTomarCandadoEscritura(canal))
                return false;

            try
            {
                lock (_candadoProceso)
                    if (!ReferenceEquals(_canal, canal))
                        return false;

                Componer(canal, EscrituraEnum.Recuperacion, idRecuperacion, null);
                return TryEnviarBajoCandado(canal);
            }
            finally
            {
                SoltarCandadoEscritura(canal);
            }
        }

        // Interrumpida por el plazo de la herramienta que la lanzó (Peticion.PlazoVencido): TiempoAgotado con ese plazo, como con
        // el suyo; solo una cancelación (ssh_cancel, ssh_reset_shell, ssh_disconnect, el token de quien la lanzó) es Cancelado.
        private static void FinalizarInterrumpida(Peticion peticion, bool isTiempoAgotado, string detalle, string? aviso) =>
            _ = peticion.PlazoVencido is { } plazo
                ? peticion.TryFinalizar(EstadoPeticionEnum.TiempoAgotado, 130, Unir($"Tiempo agotado ({plazo.TotalSeconds:0.#} s): {detalle}", aviso))
                : peticion.IsCancelacionSolicitada || !isTiempoAgotado
                ? peticion.TryFinalizar(EstadoPeticionEnum.Cancelado, 130, Unir($"Cancelado: {detalle}", aviso))
                : peticion.TryFinalizar(EstadoPeticionEnum.TiempoAgotado, 130, Unir($"Tiempo agotado ({peticion.Timeout.TotalSeconds:0.#} s): {detalle}", aviso));
    }
}
