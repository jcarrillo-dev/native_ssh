using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        [McpServerTool(Name = "ssh_set_cwd", Destructive = true)]
        [Description("Va por el shell persistente de ssh_exec, en su cola (en un destino de solo lectura, por un canal aparte: el shell no se abre; si no se pudo comprobar si lo es, se rechaza sin cambiar nada, como las escrituras). Herramienta canónica y obligatoria para anclar el directorio de trabajo persistente al inicio de la inspección de un repositorio. Valida en remoto que la ruta exista, sea un directorio y se pueda entrar en él, y posiciona automáticamente todos los comandos siguientes (ssh_exec y las rutas relativas de las demás herramientas) sin necesidad de encadenar 'cd dir &&'. Un 'cd' dentro de ssh_exec solo dura ese comando y no cambia el directorio de las demás herramientas: cámbialo SIEMPRE con ssh_set_cwd. Se mantiene aunque el shell se recree (ssh_reset_shell, shell perdido) hasta ssh_disconnect. Si cambia la configuración de ssh del alias y pasa a llevar a otro servidor, usuario, puerto o claves, la llamada siguiente va a otra sesión, con otro directorio ($HOME si es nueva) y sin las variables del shell, y no lo avisa: vuelve a fijarlo. Para volver a $HOME pasa ruta \"\" (vacía): ruta es obligatoria y sin un texto no se cambia nada. Llamadas del mismo turno: por stdio y con el mismo texto de destino se atienden en el orden en que llegan, sea cual sea su tamaño (lo que depende del directorio y llegó antes usa el directorio anterior; lo que llegó después, el nuevo, y si no se fija, falla sin enviar nada, salvo si entre los dos cortó un ssh_disconnect con el mismo texto de destino: entonces va a la conexión nueva, en $HOME); lo que el cliente manda cuando ssh_set_cwd ya terminó cuenta como posterior aunque sea del mismo turno, y usa el directorio que haya. Por HTTP o con otro texto de destino para la misma sesión ese orden no se garantiza: espera la respuesta de ssh_set_cwd antes de lanzar lo que dependa de él.")]
        public async Task<ResultadoDirectorioTrabajo> FijarDirectorioAsync(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            [Description("Ruta remota a establecer como directorio de trabajo persistente (absoluta, o relativa al directorio de trabajo actual); " + DescripcionTilde + ". Obligatoria: para restablecer a $HOME (~), pásala vacía (\"\").")] string ruta,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} ruta={ruta}");
            // La sesión que había al entrar (Entrar), antes de esperar a los ssh_set_cwd anteriores y a la comprobación de solo
            // lectura: el atado de después exige la misma (si ssh_disconnect la cierra o el destino pasa a otra conexión en
            // medio, no se crea ni se toca otra).
            DestinoDeLlamada entrada = gestor.Entrar(destino);
            // Lo que había al entrar, para decir qué quedó si falla: la sesión y su directorio de entonces (null: no había
            // ninguna, o estaba en $HOME). Antes se leían tras esperar a los ssh_set_cwd anteriores, y con un ssh_disconnect y
            // otra sesión abierta en medio el error decía «sigue siendo $HOME» de la nueva en lugar de que la de antes se cerró.
            SesionShell? sesionInicial = entrada.Existente;
            string? guardado = sesionInicial?.DirectorioTrabajo;
            DestinoSsh resuelto = entrada.Destino;
            string clave = resuelto.Clave;
            string claveSesion = resuelto.ClaveSesion;
            // El SDK enlaza un null tal cual (ValidadorArgumentos.IsDelTipo): un null no restablece el directorio, hay que
            // pedirlo con "".
            if (ruta is null)
                throw new NativeSshException("'ruta' llegó como null: no se ha cambiado el directorio de trabajo. Para restablecerlo a $HOME (~) a propósito, pasa ruta: \"\".");

            // Se registra antes de esperar nada: lo que dependa del directorio y llegue después espera a este cambio; este
            // espera a los ssh_set_cwd anteriores, porque una ruta relativa parte del directorio que dejen.
            using CambioDirectorio cambio = gestor.CambiosDirectorio.Iniciar(claveSesion, entrada.InstanteAlEntrar, entrada.InstanteLectura, entrada.Texto);
            ResultadoDirectorioTrabajo resultado;
            try
            {
                resultado = await FijarTrasRegistrarAsync(cambio, entrada, sesionInicial, guardado, clave, claveSesion, ruta, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Flujo normal: el cliente canceló la llamada; el SDK no le responde, y lo que esperaba a este cambio lo dice.
                cambio.MarcarCanceladoPorElCliente();
                throw;
            }
            catch (NativeSshException ex) when (ex.InnerException is OtraSesionException || gestor.HasCerradoDesde(entrada) || entrada.Existente is { IsCerrada: true })
            {
                // La sesión de la llamada dejó de ser la del destino antes de fijarlo (la cortó o cerró ssh_disconnect, o el destino
                // lleva ahora a otra conexión): lo que esperaba a este cambio da esa causa, no la del directorio anterior. Se mira
                // también por el estado de las sesiones al salir, porque no todos los errores con la sesión cerrada en medio llevan
                // OtraSesionException (la fijación en native_ssh tras cerrarse, la orden cortada por el cierre).
                cambio.MarcarSinSesion();
                throw;
            }

            // Lo que esperaba a este cambio solo sigue si se fijó (HerramientasSsh.EsperarCambiosDirectorioAsync).
            cambio.MarcarFijado();
            return resultado;
        }

        // El cuerpo de ssh_set_cwd con el cambio ya registrado: el resultado si fijó el directorio; si no, lanza (sin la marca del
        // cambio, lo que dependía de él no se envía).
        private async Task<ResultadoDirectorioTrabajo> FijarTrasRegistrarAsync(CambioDirectorio cambio, DestinoDeLlamada entrada, SesionShell? sesionInicial, string? guardado, string clave, string claveSesion, string ruta, CancellationToken cancellationToken)
        {
            DestinoSsh resuelto = entrada.Destino;
            await cambio.Anteriores.WaitAsync(cancellationToken).ConfigureAwait(false);
            TrasEsperarAnterioresSetCwdPrueba?.Invoke(ruta);
            // El directorio del que parte esta llamada es el que dejaron los ssh_set_cwd anteriores, a los que acaba de esperar:
            // se vuelve a leer de la misma sesión de la entrada (no de la que haya ahora). Antes se quedaba el de antes de la
            // espera y, si esta fallaba, decía que otra llamada había cambiado el directorio «mientras tanto». Sin sesión al
            // entrar, de la que creó uno de esos ssh_set_cwd, si no se cerró ninguna desde la entrada (la que haya entonces es la
            // misma con la que se atará esta llamada); antes se tomaba null ($HOME) y el error decía «Mientras tanto otra llamada
            // cambió el directorio» del que había dejado el anterior.
            guardado = (sesionInicial ?? (gestor.HasCerradoDesde(entrada) ? null : SesionDe(claveSesion)))?.DirectorioTrabajo;
            // Una ruta relativa parte del directorio que deja el ssh_set_cwd anterior: si ese no se fijó, se resolvería contra el de
            // antes (lo mismo que con lo que espera a un ssh_set_cwd: EsperarCambiosDirectorioAsync). '' y '~' no parten de él.
            // Salvo si, por stdio, entre aquel y este cortó un ssh_disconnect de su texto: la ruta parte entonces del $HOME de la
            // conexión nueva (ILlegadaLlamada.IsCortadoDesde).
            bool isRelativa = ruta.Length > 0 && !IsConTilde(ruta) && !IsIndependienteDelDirectorio(ruta);
            // Igual si el anterior de este mismo destino fue en otra sesión, se fijara o no (la configuración de ssh cambió entre los dos):
            // la relativa se resolvería contra el directorio de la nueva.
            if (isRelativa && cambio.AnteriorEnOtraSesion is { } enOtra && !IsCortadoTras(enOtra))
                throw new NativeSshException($"No se ha fijado el directorio de trabajo: {DestinoYaEnOtraSesion(entrada.Texto)}, y {QueUsariaElAnterior(ruta, isInfo: false, isSinSesion: true)}. Mira con ssh_info a dónde lleva ahora y pasa la ruta absoluta. {ConsecuenciaCwd(clave, sesionInicial, guardado, claveSesion: claveSesion, entrada: entrada)}");
            if (isRelativa && cambio.Anterior is { IsFijado: false } anterior && !IsCortadoTras(anterior))
            {
                // La causa, la del ssh_set_cwd anterior (su rastro), el mismo con que se acaba de decidir, como en lo demás que lo
                // esperaba (MensajeSetCwdNoFijado). Antes solo daba la del reset: del cancelado por el cliente o de la sesión cerrada
                // no decía nada, y en este último caso afirmaba que se resolvería contra el directorio anterior, que no había.
                string porque = anterior.IsParadoPorElReset ? "lo paró ssh_reset_shell con vaciarCola=true, y "
                    : anterior.IsCanceladoPorElCliente ? "el cliente lo canceló, sin respuesta, y "
                    : anterior.IsSinSesion ? $"{SesionDelSetCwdPerdida}, y "
                    : string.Empty;
                throw new NativeSshException($"No se ha fijado el directorio de trabajo: el ssh_set_cwd del que dependía no se completó: {porque}{QueUsariaElAnterior(ruta, isInfo: false, anterior.IsSinSesion)}. Repítela cuando ese esté fijado, o pásala absoluta. {ConsecuenciaCwd(clave, sesionInicial, guardado, claveSesion: claveSesion, entrada: entrada)}");
            }
            // En un destino de solo lectura no se abre el shell persistente (su login, con el perfil y un terminal). Si no
            // se pudo comprobar si lo es, se rechaza sin cambiar nada, como las escrituras: ir sin shell
            // dejaría el shell ya abierto de un destino escribible en el directorio anterior, y abrirlo podría ser hacerlo en
            // uno de solo lectura. Las peticiones del shell llevan herramientaEscritura: la sesión comprueba la dirección de la
            // conexión antes de abrir el shell y antes de enviarlas; si es de solo lectura, se sigue sin shell.
            if (opciones.HasSoloLectura && await DestinosSoloLectura.RechazoAsync(opciones, resuelto, gestor.ExtremoDe(resuelto), "ssh_set_cwd", ComprobacionEnum.Herramienta, cancellationToken).ConfigureAwait(false) is { } rechazo)
                return rechazo.IsSinComprobar
                    ? throw new NativeSshException($"{rechazo.Mensaje} {ConsecuenciaCwd(clave, sesionInicial, guardado, claveSesion: claveSesion, entrada: entrada)}")
                    : await FijarDirectorioSinShellAsync(entrada, null, ruta, clave, claveSesion, guardado, cancellationToken).ConfigureAwait(false);

            // La sesión de la llamada, la única resolución que la crea: la validación, la fijación y el directorio que deja
            // van en ella (si se cierra o el destino pasa a otra en medio, no siguen en otra).
            SesionDeLlamada llamada = gestor.Atar(entrada);

            // Si ssh_reset_shell con vaciarCola=true paró una de sus órdenes, queda en el rastro de este cambio: lo que lo esperaba
            // da esa causa, la de este ssh_set_cwd (EsperarCambiosDirectorioAsync, y un ssh_set_cwd relativo detrás).
            Peticion Vista(Peticion peticion)
            {
                if (peticion.IsParadaPorVaciarCola)
                    cambio.MarcarParadoPorElReset();
                return peticion;
            }

            // El directorio de partida de una relativa y el de la vuelta a $HOME: el de native_ssh (el fijado, que dejaron los
            // ssh_set_cwd anteriores, o el $HOME que capturó el shell al abrirse), nunca el del shell. Si aún no hay shell, se abre
            // antes (DirectorioDeLasRelativasAsync); en un destino de solo lectura se sigue sin shell, como con la validación.
            // Antes de abrir nada (sin directorio fijado, una relativa abre el shell para saber su $HOME).
            if (ruta.Length > 0)
                ExigirValorLiteral(ruta, "La ruta");
            Guid grupo = Guid.NewGuid();
            string? partida = llamada.Sesion.DirectorioTrabajo;
            string? home = null;
            // Con '~' también: lo mide el shell, que es el que va a validar y fijar el directorio (antes se medía por un canal
            // exec y, con un perfil de login que cambiaba HOME, la validación y el export iban al directorio de la cuenta aunque
            // el shell no tuviera directorio de partida).
            if (ruta.Length == 0 || IsConTilde(ruta) || (partida is null && !IsIndependienteDelDirectorio(ruta)))
            {
                if (llamada.Sesion.HomeDeLaConexion is null)
                {
                    if (AntesDeAbrirShellParaElHomePrueba is { } antesDeAbrir)
                        await antesDeAbrir().ConfigureAwait(false);
                    // Si vence el plazo o se cancela, el error dice cómo quedó el directorio (antes: «No se ha hecho nada con
                    // '$HOME (~)'»).
                    Peticion apertura = Vista(await AbrirShellParaElHomeAsync(llamada, "ssh_set_cwd", ruta.Length == 0 ? DirectorioHome : ruta, grupo, cancellationToken, p => ConsecuenciaCwd(clave, llamada.Sesion, guardado, p, claveSesion: claveSesion)).ConfigureAwait(false));
                    if (apertura.IsRechazadaSoloLectura)
                        return await TrasRechazoDeLaSesionAsync(apertura, entrada, llamada, ruta, clave, claveSesion, guardado, cancellationToken).ConfigureAwait(false);
                    // La sesión de la llamada se cerró o el destino ya lleva a otra: no se envió nada (como en
                    // DirectorioDeLasRelativasAsync).
                    if (apertura.IsRechazadaOtraSesion)
                        throw SetCwdSinSesion(apertura, llamada, ruta, clave, guardado, claveSesion);
                    ExigirCompletada(apertura, _ => ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion), isConSalida: false);
                }

                CapturaHome? capturado = llamada.Sesion.HomeDeLaConexion;
                home = capturado?.Directorio ?? throw new NativeSshException($"{(ruta.Length == 0 ? "No se ha restablecido el directorio de trabajo" : IsConTilde(ruta) ? $"No se ha fijado el directorio de trabajo: '{ruta}' empieza por '~', el directorio de la cuenta" : $"No se ha fijado el directorio de trabajo: '{ruta}' es una ruta relativa")}: {SesionShell.DescribirSinHome(capturado)}.{SesionShell.RecuperacionSinHome(capturado)} {ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion)}");
                // La validación, la fijación y la vuelta a $HOME solo van a un shell que tenga este directorio de partida.
                llamada.HomeExigido = home;
            }

            if (AntesDeLaOrdenSetCwdPrueba is { } antesDeLaOrden)
                await antesDeLaOrden().ConfigureAwait(false);

            if (ruta.Length == 0)
            {
                // La vuelta a $HOME: una petición sin programa ('(( 1 ))') cuyo directorio esperado es el de partida de la
                // conexión (una instantánea sin directorio): E entra en él y V comprueba que el shell está en él (. -ef) antes de
                // dar su marca de inicio. Con la marca y el código 0, C# pasa a $HOME; sin ella, el error es el de V (993-995: el
                // shell no pudo entrar) y no se cambia nada. En el shell no queda nada que deshacer: E entra antes de cada comando
                // en el directorio de native_ssh; antes, la vuelta vaciaba __NS_CWD en el shell y la comprobaba.
                Peticion peticionReset = Vista(await EjecutarHerramientaAsync(llamada, ComandoFijacion, "ssh_set_cwd", DescribirHerramienta("ssh_set_cwd", DirectorioHome), grupo, TimeoutMetadatosSegundos, p => ConsecuenciaCwd(clave, llamada.Sesion, guardado, p, claveSesion: claveSesion), cancellationToken, herramientaEscritura: "ssh_set_cwd", instantanea: new InstantaneaDirectorio(llamada.Sesion, 0, null), isUltimoPaso: true).ConfigureAwait(false));
                if (peticionReset.IsRechazadaSoloLectura)
                    return await TrasRechazoDeLaSesionAsync(peticionReset, entrada, llamada, ruta, clave, claveSesion, guardado, cancellationToken).ConfigureAwait(false);
                if (peticionReset.IsRechazadaOtraSesion)
                    throw SetCwdSinSesion(peticionReset, llamada, ruta, clave, guardado, claveSesion);
                ExigirFijacion(peticionReset, p => ConsecuenciaCwd(clave, llamada.Sesion, guardado, p, claveSesion: claveSesion), home);

                FijarEnLaSesion(llamada, null, clave, guardado, claveSesion);
                return new ResultadoDirectorioTrabajo(clave, null, $"Directorio de trabajo persistente restablecido a $HOME (~).{AvisoDelShell(peticionReset.Aviso)}");
            }

            ruta = await ExpandirTildeAsync(llamada, ruta, cancellationToken).ConfigureAwait(false);
            // Relativa: absoluta en C#, contra el directorio de native_ssh. La validación ya no parte del directorio en que esté
            // el shell (con un nombre terminado en salto de línea, la sustitución de órdenes lo perdía; con CDPATH o un 'cd'
            // anterior, el 'cd' iba a otro sitio y la validación acusaba a un 'cd' desactivado: medido).
            if (!IsIndependienteDelDirectorio(ruta))
                ruta = ResolverRutaRemota(ruta, partida ?? home);
            string idMarca = Guid.NewGuid().ToString("N");
            // El directorio resuelto vuelve por el PTY, donde LimpiarAnsi quitaría el '\r' de un CRLF (y los ESC y BEL) y Trim
            // los blancos finales (NEL, LS, PS...): viaja en base64 en una línea marcada con un id aleatorio por petición.
            ScriptHerramienta validacion = EnvolverEnBash(ScriptValidacionDirectorio(ruta, idMarca), isSudo: false, string.Empty);

            // La validación va en un subshell: falle como falle, no cambia nada. La ruta ya es absoluta: no depende del directorio
            // actual, así que se valida aunque ese ya no exista (es la salida de ese estado).
            Peticion peticionValidacion = Vista(await EjecutarHerramientaAsync(llamada, validacion.Script, "ssh_set_cwd", DescribirHerramienta("ssh_set_cwd", ruta, "validación"), grupo, TimeoutMetadatosSegundos, p => ConsecuenciaCwd(clave, llamada.Sesion, guardado, p, claveSesion: claveSesion), cancellationToken, herramientaEscritura: "ssh_set_cwd", isDirectorioLibre: true, script: validacion).ConfigureAwait(false));
            if (peticionValidacion.IsRechazadaSoloLectura)
                return await TrasRechazoDeLaSesionAsync(peticionValidacion, entrada, llamada, ruta, clave, claveSesion, guardado, cancellationToken).ConfigureAwait(false);
            if (peticionValidacion.IsRechazadaOtraSesion)
                throw SetCwdSinSesion(peticionValidacion, llamada, ruta, clave, guardado, claveSesion);
            ExigirCompletada(peticionValidacion, p => ConsecuenciaCwd(clave, llamada.Sesion, guardado, p, claveSesion: claveSesion));

            // El lanzador sale con 79 sin ejecutar nada si no le llegó entero el envío: se dice así, como en las escrituras. La
            // salida de un rechazo va acotada (con 'set -x' lleva la traza del protocolo: AcotarSalidaDelScript).
            int codigoValidacion = peticionValidacion.CodigoSalida;
            if (codigoValidacion == CodigoEnvioHerramientaIncompleto)
                throw new NativeSshException(MensajeEnvioHerramientaIncompleto(ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion)));

            string salidaValidacion = ReconstruirSalida(peticionValidacion, out SalidaLeidaEnum leida);
            if (leida == SalidaLeidaEnum.Descartada)
                throw new NativeSshException($"No se ha fijado el directorio de trabajo: la validación terminó con el código {codigoValidacion}, pero {PorQueSinSalida(llamada.Sesion)}. {ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion)}");

            if (codigoValidacion != 0)
            {
                string salidaError = salidaValidacion.Trim();
                string porDefecto = $"Error al validar el directorio (código {codigoValidacion}).";
                string error = string.IsNullOrWhiteSpace(salidaError) ? porDefecto
                    : salidaError.Length <= InformeEscritura.MaxCaracteresSalidaEnError ? EscaparTextoServidor(salidaError)
                    : $"{porDefecto} {InformeEscritura.AcotarSalidaDelScript(salidaError)}";
                // La ruta citada no acaba en punto: sin él se pegaba a la frase siguiente (ConPunto, como en las transferencias).
                throw new NativeSshException($"{ConPunto(error)} {ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion)}");
            }

            string pwdReal = ExtraerDirectorioMarcado(salidaValidacion, idMarca, llamada.Sesion.Secretos);
            if (Encoding.UTF8.GetByteCount(pwdReal) > SesionShell.MaxBytesDirectorioTrabajo)
                throw new NativeSshException($"La ruta del directorio de trabajo supera {SesionShell.MaxBytesDirectorioTrabajo} bytes. {ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion)}");
            if (RechazoDirectorioFisico(pwdReal, clave, llamada.Sesion, guardado, claveSesion) is { } rechazoControl)
                throw new NativeSshException(rechazoControl);

            if (AntesDeEncolarFijacionPrueba is { } antesDeFijar)
                await antesDeFijar().ConfigureAwait(false);

            // La fijación, en la sesión que validó (la de la llamada): si ya no es la del destino, se rechaza sin enviarla. Como
            // la vuelta a $HOME: una petición sin programa con el directorio resuelto como esperado; C# lo fija solo si V dio su
            // marca y el código es 0.
            Peticion peticionFijacion = Vista(await EjecutarHerramientaAsync(llamada, ComandoFijacion, "ssh_set_cwd", DescribirHerramienta("ssh_set_cwd", ruta, "fijación"), grupo, TimeoutMetadatosSegundos, p => ConsecuenciaCwd(clave, llamada.Sesion, guardado, p, claveSesion: claveSesion), cancellationToken, herramientaEscritura: "ssh_set_cwd", instantanea: new InstantaneaDirectorio(llamada.Sesion, 0, pwdReal), isUltimoPaso: true).ConfigureAwait(false));
            if (peticionFijacion.IsRechazadaSoloLectura)
                return await TrasRechazoDeLaSesionAsync(peticionFijacion, entrada, llamada, ruta, clave, claveSesion, guardado, cancellationToken).ConfigureAwait(false);
            if (peticionFijacion.IsRechazadaOtraSesion)
                throw new NativeSshException($"No se ha fijado el directorio de trabajo: la sesión dejó de ser la del destino después de validarlo y la fijación no se envió (la validación no cambia nada). {ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion)}", new OtraSesionException());
            ExigirFijacion(peticionFijacion, p => ConsecuenciaCwd(clave, llamada.Sesion, guardado, p, claveSesion: claveSesion));

            // Fuente de verdad en C# (la reciben los canales exec y E la usa en cada comando), fijada solo cuando el shell ha
            // entrado en él: si la petición no llegó o no terminó, todo sigue en el anterior y el error lo dice.
            FijarEnLaSesion(llamada, pwdReal, clave, guardado, claveSesion);
            // El campo lleva el directorio tapado como el mensaje (DirectorioVisible): admite un tabulador o un salto en su nombre
            // (RechazoDirectorioFisico), que el JSON escapa, y la respuesta ya no reconocería un secreto partido por ellos.
            return new ResultadoDirectorioTrabajo(clave, NativeSsh.Transporte.FiltroTapado.TaparCon(pwdReal, llamada.Sesion.Secretos), Unir(peticionValidacion.Aviso, peticionFijacion.Aviso) is { } avisoShell ? $"Directorio de trabajo persistente fijado a: {DirectorioVisible(pwdReal, llamada.Sesion.Secretos)}. {avisoShell}" : $"Directorio de trabajo persistente fijado a: {DirectorioVisible(pwdReal, llamada.Sesion.Secretos)}");
        }

        // Una orden de ssh_set_cwd que no se envió porque la sesión de la llamada ya no es la del destino
        // (Peticion.IsRechazadaOtraSesion): si se rechazó porque no llegó a conectarse y la descartó un ssh_disconnect
        // (Peticion.IsTerminadaPorDescarte, decidido al rechazarla), su propio texto, como el del corte; si no, se cerró o cambió,
        // no se envió nada y se dice qué queda del directorio. Antes solo la apertura del shell lo miraba: la vuelta a $HOME y la
        // validación daban el texto genérico de lo no enviado, con causas que no pasaron (que no se pudo abrir la conexión, el
        // inicio de sesión o la inicialización).
        private NativeSshException SetCwdSinSesion(Peticion peticion, SesionDeLlamada llamada, string ruta, string clave, string? guardado, string claveSesion) =>
            new(IsNoEnviadaPorDescarte(peticion)
                ? SesionShell.MensajeDescartadaSinConectar(clave)
                : $"{(ruta.Length == 0 ? "No se ha restablecido el directorio de trabajo" : "No se ha fijado el directorio de trabajo")}: no se ha enviado nada. {ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion)}", new OtraSesionException());

        // Lo que evalúa el shell para fijar el directorio: nada (lo que importa es que E entre en el esperado y V lo compruebe).
        private const string ComandoFijacion = "(( 1 ))";

        // La fijación terminó con la marca de inicio de V y el código 0: el shell entró en el directorio. Si V la rechazó (el
        // shell no pudo entrar), el error propio de ssh_set_cwd (MensajeFijacionRechazada); si no, el de la petición y lo que
        // queda.
        private void ExigirFijacion(Peticion peticion, Func<Peticion, string> consecuencia, string? home = null)
        {
            if (peticion.CodigoRechazoDirectorio is { } codigo)
                throw new NativeSshException(MensajeFijacionRechazada(codigo, peticion.DirectorioAlEncolar, home, consecuencia(peticion)));
            ExigirCompletada(peticion, consecuencia);
            if (peticion.CodigoSalida != 0)
                throw new NativeSshException($"El shell no confirmó que entró en el directorio (código {peticion.CodigoSalida}). {consecuencia(peticion)}");
        }

        // El error de ssh_set_cwd cuando la comprobación de la entrada (V) no da su marca: el shell no entró en el directorio
        // pedido ('directorio'; null, la vuelta a $HOME: el de partida, 'home'), así que no se ha cambiado nada. Antes era el
        // error de un comando («El comando NO se ejecutó», «nada que dependa del directorio de trabajo se ejecutará en este
        // shell»): falso aquí, porque el shell sigue en el directorio anterior y el comando siguiente se ejecuta en él (medido
        // con 'enable -n cd', SetCwdCdDesactivadoTests). 'queda': lo que dice ConsecuenciaCwd del directorio que sigue.
        internal static string MensajeFijacionRechazada(int codigo, string? directorio, string? home, string queda)
        {
            string pedido = directorio is null ? (home is null ? "$HOME" : $"$HOME («{Sanear(home)}»)") : DirectorioVisible(directorio);
            string causa = codigo switch
            {
                MarcadorFin.CodigoDirectorioInexistente => $"{pedido} ya no existe en el servidor, o no se puede llegar hasta él (falta el permiso de paso en un directorio de encima): cambió después de validarlo.",
                MarcadorFin.CodigoDirectorioSinPaso => $"{pedido} existe, pero el shell no puede entrar en él (no es un directorio, o falta el permiso de paso): cambió después de validarlo.",
                _ => $"el shell no quedó en {pedido} aunque existe y se puede atravesar. No se sabe por qué; p. ej. un comando anterior desactivó o sustituyó 'cd' ('enable -n cd', con un 'cd' externo como el /usr/bin/cd de la familia Red Hat).",
            };
            string siguiente = queda.StartsWith("El directorio de trabajo sigue siendo", StringComparison.Ordinal) ? " Los comandos siguientes se ejecutan en él." : string.Empty;
            string remedio = codigo == MarcadorFin.CodigoFueraDelDirectorio ? " Para cambiarlo, usa ssh_reset_shell (abre un shell nuevo y cierra el anterior con lo que dejó) y repite ssh_set_cwd." : string.Empty;
            return $"No se ha cambiado el directorio de trabajo: {causa} {queda}{siguiente}{remedio}";
        }

        // Valida 'ruta' (que existe, que es un directorio y que se puede entrar) en un subshell, sin cambiar nada, e imprime el
        // directorio resuelto (pwd -P) en base64 en una línea marcada con 'idMarca' (ExtraerDirectorioMarcado). Tras el 'cd' se
        // comprueba que el directorio físico del subshell es 'ruta' ('[[ . -ef ]]'), sin fiarse de su código: con 'cd'
        // desactivado y uno externo (el /usr/bin/cd de la familia Red Hat sale con 0 sin moverlo), 'pwd -P' daba el directorio
        // en que seguía el shell y ssh_set_cwd respondía «fijado» con ese a la petición de otro (medido con sshd real). El 'cd'
        // se resuelve igual que las comprobaciones, que miran el sistema de archivos: físico ('cd -P', así 'enlace/..' es el
        // padre del destino del enlace, no el directorio del enlace) y sin CDPATH (con él, una relativa entraba en otro
        // directorio); y una relativa se hace absoluta antes de entrar con el directorio actual sin perder sus saltos de línea
        // finales (una sustitución de órdenes los quitaba). Antes, con cualquiera de las tres, un shell sano fallaba acusando a
        // un 'cd' desactivado y mandaba a ssh_reset_shell (medido). Por el shell la ruta ya llega absoluta (la resuelve C#);
        // relativa solo en un destino de solo lectura, donde va por un canal exec que empieza en el
        // directorio de native_ssh. Con '[[ ]]', una palabra reservada: ni 'enable -n' ni una función la cambian.
        private static string ScriptValidacionDirectorio(string ruta, string idMarca) =>
            PlantillaBash.Crear($$"""
                {{DefinicionSinAcceso}}
                ruta={{Escapar(ruta)}}
                if [[ ! -e $ruta ]]; then
                  sin_acceso "$ruta" || command printf 'Error: la ruta no existe: %s\n' "$ruta" >&2
                  command exit 1
                fi
                if [[ ! -d $ruta ]]; then
                  command printf 'Error: la ruta no es un directorio: %s\n' "$ruta" >&2
                  command exit 1
                fi
                if [[ ! -x $ruta ]]; then
                  command printf 'Error: sin permiso para entrar en el directorio: %s\n' "$ruta" >&2
                  command exit 1
                fi
                objetivo=$ruta
                if [[ ${ruta#/} == "$ruta" ]]; then
                  {{SustitucionLiteral("actual", "command pwd -P")}}
                  objetivo=$actual/$ruta
                fi
                CDPATH= command cd -P -- "$objetivo" >/dev/null 2>&1
                if [[ ! . -ef $objetivo ]]; then
                  command printf '{{MensajeNoEntro}}\n' "$ruta" >&2
                  command exit 1
                fi
                {{SustitucionLiteral("real", "command pwd -P")}}
                command printf '{{PrefijoMarcaDirectorio}}%s__ %s\n' {{idMarca}} "$(command printf '%s' "$real" | command base64 | command tr -d '\n')"
                """);

        // La validación no quedó en el directorio aunque existe, es un directorio y tiene permiso de paso: corre en un proceso
        // limpio (por el lanzador, o por el canal de un destino de solo lectura), donde nada de un comando anterior
        // cambia 'cd'; antes, por el shell, el texto culpaba a un 'cd' desactivado y mandaba a ssh_reset_shell.
        private const string MensajeNoEntro = "Error: no se pudo entrar en el directorio: %s (existe, es un directorio y tiene permiso de paso). No se ha cambiado nada: repite ssh_set_cwd.";

        private const string DirectorioHome = "$HOME (~)";

        // Solo para pruebas: corre en FijarEnLaSesion entre la comprobación de que la sesión de la llamada sigue siendo la del
        // destino y la fijación (p. ej. para cerrarla en ese momento).
        internal Action? TrasComprobarSesionSetCwdPrueba { get; init; }

        // Solo para pruebas: corre en ssh_set_cwd ya atado a su sesión y con el directorio de partida medido si hacía falta, antes
        // de la orden de la ruta (la vuelta a $HOME o la validación), p. ej. para cerrar la sesión en ese momento, con o sin
        // conexión.
        internal Func<Task>? AntesDeLaOrdenSetCwdPrueba { get; init; }

        // Solo para pruebas: corre entre la validación de ssh_set_cwd y la fijación, antes de encolarla (p. ej. para que llegue
        // ahí un ssh_reset_shell).
        internal Func<Task>? AntesDeEncolarFijacionPrueba { get; init; }

        // Solo para pruebas: corre justo antes de que ssh_set_cwd abra el shell para saber el directorio de partida (p. ej.
        // para cerrar la sesión de la llamada en ese momento).
        internal Func<Task>? AntesDeAbrirShellParaElHomePrueba { get; set; }

        // Solo para pruebas: corre en ssh_set_cwd (con su ruta) ya terminada la espera a los ssh_set_cwd anteriores y antes de
        // decidir con el último y componer su error: la ventana en que un ssh_reset_shell puede llegar entre las dos cosas.
        internal Action<string>? TrasEsperarAnterioresSetCwdPrueba { get; set; }

        // Fija el directorio en la sesión de la llamada, la que lo validó y en cuyo shell entró la fijación. Si esa sesión ya no
        // es la del destino (ssh_disconnect la cerró o la configuración de ssh lo lleva a otra conexión), el cambio no vale
        // para el destino: error que lo dice, y no se fija en ninguna (en el shell no queda nada que deshacer: E entra en el
        // directorio de native_ssh antes de cada comando).
        // Se vuelve a mirar después de fijarlo: un ssh_disconnect (o un cambio de la configuración de ssh) entre la comprobación y
        // la fijación dejaba el directorio en una sesión ya cerrada (o que ya no es la del destino) y la respuesta decía que se
        // había fijado. Si lo que cambió es la configuración de ssh (la sesión sigue abierta), el error dice en qué directorio
        // quedó la sesión vieja.
        private void FijarEnLaSesion(SesionDeLlamada llamada, string? directorio, string clave, string? guardado, string claveSesion)
        {
            if (gestor.IsVigente(llamada))
            {
                TrasComprobarSesionSetCwdPrueba?.Invoke();
                llamada.Sesion.FijarDirectorio(directorio);
                if (gestor.IsVigente(llamada))
                    return;

                // La sesión de la llamada sigue abierta, pero el destino ya lleva a otra: se fijó en ella, que ya no es la suya;
                // el error lo dice (no que siga en su directorio).
                if (!llamada.Sesion.IsCerrada)
                    throw new NativeSshException($"No se ha fijado el directorio de trabajo para el destino: el destino lleva ahora a otra conexión (la configuración de ssh cambió durante la llamada), que sigue en su propio directorio de trabajo; la sesión con {llamada.Sesion.Destino.Clave}, que ya no es la de este destino, quedó en {(directorio is null ? DirectorioHome : $"'{RutaVisible(directorio, llamada.Sesion.Secretos)}'")}: repite ssh_set_cwd para fijarlo en la nueva.");
            }

            throw new NativeSshException(llamada.Sesion.IsCerrada
                ? $"No se ha fijado el directorio de trabajo. {ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion)}"
                : $"No se ha fijado el directorio de trabajo: el destino lleva ahora a otra conexión (la configuración de ssh cambió durante la llamada), que sigue en su propio directorio de trabajo, y la sesión con {llamada.Sesion.Destino.Clave} sigue en el suyo: repite ssh_set_cwd para fijarlo en la nueva.");
        }

        // Sesión del destino ahora, por DestinoSsh.ClaveSesion (null = no hay: nunca se abrió o ssh_disconnect la cerró). Solo
        // ella se anota en la llamada (GestorSesiones.SesionConClave).
        private SesionShell? SesionDe(string claveSesion) => gestor.SesionConClave(claveSesion);

        // Qué quedó del directorio de trabajo tras un fallo de ssh_set_cwd, calculado después del fallo y no antes:
        // ssh_disconnect a mitad saca la sesión con su directorio y la próxima conexión empieza en $HOME,
        // y otra llamada puede haberlo cambiado entre medias. 'guardado' es el directorio de C# al empezar (null = $HOME) y
        // 'sesionEsperada', la sesión que había (null si aún no había ninguna). Si nada de eso pasó, C# no ha cambiado: el
        // directorio solo se fija cuando la fijación termina bien (FijarEnLaSesion), y en el shell no queda nada que deshacer
        // (E entra en el de native_ssh antes de cada comando). Antes distinguía un shell que podía haber pasado ya al
        // nuevo o sin confirmar su variable (__NS_CWD), que ya no existen.
        // 'clave' es lo que se muestra (usuario@servidor:puerto); 'claveSesion', la de la sesión si difiere (IdentityFile).
        // entrada: lo que anotó la llamada al entrar (GestorSesiones.Entrar), cuando aún no está atada (sesionEsperada puede ser
        // null): sin sesión entonces ni ahora, «se cerró» solo si ssh_disconnect cerró alguna en medio (antes se decía siempre,
        // también cuando nunca la hubo); sin sesión entonces y con una ahora, si se cerró alguna en medio, la de ahora es otra.
        internal string ConsecuenciaCwd(string clave, SesionShell? sesionEsperada, string? guardado, Peticion? peticion = null, string? claveSesion = null, DestinoDeLlamada? entrada = null)
        {
            SesionShell? sesion = SesionDe(claveSesion ?? clave);
            bool isCerradaSinSesionAlEntrar = sesionEsperada is null && entrada is not null && gestor.HasCerradoDesde(entrada);
            if (sesion is null)
                return sesionEsperada is null && entrada is not null && !isCerradaSinSesionAlEntrar
                    ? $"El directorio de trabajo sigue siendo {DirectorioHome}."
                    : $"La sesión con {clave} se cerró mientras tanto (ssh_disconnect) y con ella se olvidó el directorio de trabajo: la próxima herramienta abrirá una conexión nueva en {DirectorioHome}.";

            string? actual = sesion.DirectorioTrabajo;
            string actualVisible = actual is null ? DirectorioHome : DirectorioVisible(actual);
            if ((sesionEsperada is not null && !ReferenceEquals(sesion, sesionEsperada)) || isCerradaSinSesionAlEntrar)
                return $"La sesión con {clave} se cerró mientras tanto (ssh_disconnect) y ya se abrió otra: el directorio de trabajo es {actualVisible}, el de esa sesión nueva.";
            if (actual != guardado)
                return $"Mientras tanto otra llamada cambió el directorio de trabajo: ahora es {actualVisible}.";

            string anterior = guardado is null ? DirectorioHome : DirectorioVisible(guardado);
            // Sin enviar, haya empezado o no (TiempoEjecucion cero: en la cola, o esperando su turno para entrar en ella, o parada
            // al intentarlo), lo mismo: no se ejecutó nada y el directorio no cambió, que es lo que le importa al modelo. Antes
            // decía «seguía en la cola», también de la que nunca entró en ella, y después «(no llegó a entrar en el shell)».
            return peticion is not null && IsInterrumpidaSinEnviar(peticion)
                ? $"El comando no llegó a enviarse al shell: el directorio de trabajo sigue siendo {anterior}."
                : $"El directorio de trabajo sigue siendo {anterior}.";
        }

        private const string PrefijoMarcaDirectorio = "__NS_CWD_";

        // Directorio que resolvió la validación de ssh_set_cwd: el base64 de la única línea "__NS_CWD_<id>__ <base64>" de la
        // salida (nada ajeno puede imitar el id). Debe ser una ruta absoluta en UTF-8 válido: si no, no se fija nada.
        // El directorio físico lo da el servidor ('pwd -P' tras 'cd -P'): un enlace simbólico puede resolver a un directorio con
        // un nombre que lleve caracteres de control (p. ej. un ESC de una secuencia de terminal). Un directorio así no se fija
        // (fallo cerrado): llegaría sin sanear a la respuesta y a los errores que lo nombran y podría mover el cursor del
        // terminal del modelo. Los saltos de línea y los separadores (\t \n \v \f \r, NEL) sí se admiten: son nombres de
        // directorio válidos que el protocolo ya trata (base64 de vuelta y LimpiarAnsi; SeparadoresDeLinea). null si es
        // aceptable; si no, el mensaje de rechazo (con la consecuencia: el directorio no cambió).
        private string? RechazoDirectorioFisico(string pwdReal, string clave, SesionShell? sesion, string? guardado, string claveSesion)
        {
            foreach (char c in pwdReal)
                if (char.IsControl(c) && c is not ('\t' or '\n' or '\v' or '\f' or '\r' or '\u0085'))
                    return $"El directorio al que apunta la ruta tiene en su nombre un carácter de control (código {(int)c}), p. ej. un ESC de una secuencia de terminal por un enlace simbólico a un directorio con un nombre así; native_ssh no lo fija como directorio de trabajo. Pasa una ruta sin caracteres de control. {ConsecuenciaCwd(clave, sesion, guardado, claveSesion: claveSesion)}";

            return null;
        }

        // El directorio que resolvió la validación (en base64 en su salida, que ningún tapado reconoce): si no es absoluto, el error
        // lo cita tapado con los secretos de la sesión que lo validó ('secretos'), acotado y escapado.
        internal static string ExtraerDirectorioMarcado(string salida, string idMarca, SecretosSesion? secretos = null)
        {
            string marca = $"{PrefijoMarcaDirectorio}{idMarca}__ ";
            string? base64 = null;
            int marcas = 0;
            foreach (string linea in salida.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
                if (linea.StartsWith(marca, StringComparison.Ordinal))
                {
                    marcas++;
                    base64 = linea[marca.Length..];
                }

            const string SinCambios = "No se ha cambiado el directorio de trabajo.";
            if (marcas != 1 || base64 is null)
                throw new NativeSshException($"La validación del directorio no devolvió su ruta resuelta (marcas: {marcas}); ¿se mezcló otra salida del terminal? {SinCambios}");

            string directorio;
            try
            {
                directorio = Utf8Estricto.GetString(Convert.FromBase64String(base64));
            }
            catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
            {
                DepuracionInterna.Escribir($"ruta resuelta ilegible (base64 '{base64}'): {ex.GetType().Name}: {ex.Message}");
                throw new NativeSshException($"La ruta resuelta del directorio no es base64 de un texto UTF-8 válido (los nombres que no son UTF-8 no se pueden fijar). {SinCambios}");
            }

            return directorio.StartsWith('/')
                ? directorio
                : throw new NativeSshException($"La ruta resuelta del directorio no es absoluta: '{CitarTextoCortoServidor(directorio, secretos)}'. {SinCambios}");
        }
    }
}
