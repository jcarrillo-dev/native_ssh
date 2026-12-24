using NativeSsh.Comun;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    // Lo que depende del directorio de trabajo espera a los ssh_set_cwd del mismo destino que empezaron antes
    // (CambiosDirectorioPendientes). Sin esto, ssh_set_cwd y una herramienta lanzados en el mismo turno usaban el directorio
    // anterior (medido: 20 de 20 lecturas relativas; también ssh_exec y ssh_write_file, cuyo comando entraba en la cola del
    // shell entre la validación y el export de ssh_set_cwd).
    public sealed partial class HerramientasSsh
    {
        // Una ruta que no depende del directorio de trabajo: absoluta (también '~' ya expandida). null = depende siempre
        // (ssh_exec, cuyos comandos empiezan en ese directorio).
        private static bool IsIndependienteDelDirectorio(string? ruta) => ruta is not null && ruta.StartsWith('/');

        // Solo para pruebas: en EsperarCambiosDirectorioAsync, ya terminada la espera a los ssh_set_cwd en curso y antes de
        // decidir con el último y componer su error: la ventana en que otra llamada (un ssh_reset_shell) puede llegar entre las
        // dos cosas, que en producción solo coinciden por una carrera.
        internal Action? TrasEsperarCambiosDirectorioPrueba { get; set; }

        // Espera, como mucho 'plazo', a los ssh_set_cwd en curso de la sesión del destino si 'ruta' depende del directorio
        // de trabajo; si no terminan, error sin enviar nada. Devuelve lo que esperó. El error dice qué usaría el directorio
        // anterior y qué hacer según quién espera: con una ruta relativa, que una absoluta no espera; sin ruta, ssh_exec (su
        // comando espera siempre: no hay ruta que lo libre) o ssh_info (isInfo: no tiene comando ni ruta). Antes el de las
        // dos sin ruta decía «el comando empezaría… o usa una ruta absoluta», que en ssh_info no tenía sentido y en ssh_exec
        // no servía.
        // Si el último ssh_set_cwd seguía en curso cuando llegó la llamada y no llegó a fijarse (falló, se canceló o lo cortó
        // ssh_reset_shell), también error sin enviar nada: lo que lo esperaba correría en el directorio anterior (un 'rm -rf *'
        // tras un 'ssh_set_cwd' a un directorio mal escrito borraba allí). Cuenta cuándo llegó la llamada (instante,
        // InstantesLlamadas), no si aquí queda algo pendiente: por stdio el transporte la retuvo hasta que ese ssh_set_cwd
        // respondió. Lo que llega cuando ese ssh_set_cwd ya terminó no depende de él y usa el directorio que haya (el que dice
        // su respuesta). La causa que da el error es la de ese ssh_set_cwd (su rastro: lo paró ssh_reset_shell con vaciarCola=true
        // o lo canceló el cliente), el mismo con que se decide; antes la del reset salía de otra lectura (SesionShell.VaciadaEn:
        // algún reset posterior a la llamada), y la daba también si ese ssh_set_cwd había fallado por su cuenta antes del reset.
        // texto: el destino tal como lo pidió la llamada. Si el último ssh_set_cwd de ese texto seguía en curso cuando llegó y fue en
        // otra sesión (la configuración de ssh cambió entre los dos), también error sin enviar nada, se fijara allí o no: la de la
        // llamada no está en el directorio que pedía (CambiosDirectorioPendientes.EnOtraSesion).
        private async Task<TimeSpan> EsperarCambiosDirectorioAsync(DestinoSsh destino, string texto, string? ruta, TimeSpan plazo, long instante, long lectura, CancellationToken cancellationToken, bool isInfo = false)
        {
            if (IsIndependienteDelDirectorio(ruta))
                return TimeSpan.Zero;

            (Task pendientes, RastroCambio? ultimo) = gestor.CambiosDirectorio.PendientesConUltimo(destino.ClaveSesion);
            TimeSpan esperado = TimeSpan.Zero;
            if (!pendientes.IsCompleted)
            {
                long inicio = Environment.TickCount64;
                gestor.CambiosDirectorio.AnotarEspera(1);
                try
                {
                    await pendientes.WaitAsync(plazo, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    DepuracionInterna.Escribir($"ssh_set_cwd de {destino.Clave} en curso tras {plazo}: {ex.GetType().Name}: {ex.Message}");
                    throw new NativeSshException(MensajeSetCwdEnCurso(destino.Clave, ruta, plazo, isInfo));
                }
                finally
                {
                    gestor.CambiosDirectorio.AnotarEspera(-1);
                }

                esperado = TimeSpan.FromMilliseconds(Environment.TickCount64 - inicio);
            }

            TrasEsperarCambiosDirectorioPrueba?.Invoke();
            DepuracionInterna.Escribir($"último ssh_set_cwd de {destino.Clave}: {(ultimo is null ? "ninguno" : $"llegada={ultimo.Llegada} fin={ultimo.Fin} fijado={ultimo.IsFijado}")}; esta llamada: instante={instante} lectura={lectura}");
            return gestor.CambiosDirectorio.EnOtraSesion(texto, destino.ClaveSesion, instante, lectura) is { } enOtra && !IsCortadoTras(enOtra)
                ? throw new NativeSshException(MensajeSetCwdEnOtraSesion(texto, ruta, isInfo))
                : ultimo is { IsFijado: false } && ultimo.IsEnCursoAl(instante, lectura) && !IsCortadoTras(ultimo)
                ? throw new NativeSshException(MensajeSetCwdNoFijado(destino.Clave, ruta, isInfo, ultimo.IsParadoPorElReset, ultimo.IsCanceladoPorElCliente, ultimo.IsSinSesion))
                : esperado;
        }

        // ¿Cortó, por stdio, un ssh_disconnect de su mismo texto entre ese ssh_set_cwd y la llamada en curso? Tras el corte, el directorio
        // es el $HOME de la conexión nueva, no el anterior (ILlegadaLlamada.IsCortadoDesde): la llamada ya no depende de él.
        private static bool IsCortadoTras(RastroCambio rastro) => InstantesLlamadas.Llegada?.IsCortadoDesde(rastro.Llegada, rastro.Texto) == true;

        // La de quien ya está atado a su sesión: la misma espera, con el instante de la llamada.
        private Task<TimeSpan> EsperarCambiosDirectorioAsync(SesionDeLlamada llamada, string? ruta, TimeSpan plazo, CancellationToken cancellationToken) =>
            EsperarCambiosDirectorioAsync(llamada.Destino, llamada.Texto, ruta, plazo, llamada.InstanteAlEntrar, llamada.InstanteLectura, cancellationToken);

        // Lo que usaría el directorio anterior si no se esperara: el comando de ssh_exec, una ruta relativa o ssh_info. Con la sesión
        // de ese ssh_set_cwd perdida (isSinSesion: ya no es la del destino), no había directorio anterior en ella: lo que no haría
        // es usar el que pedía.
        private static string QueUsariaElAnterior(string? ruta, bool isInfo, bool isSinSesion = false) =>
            isSinSesion
                ? isInfo ? "ssh_info no daría el directorio que pedía ni sondearía en él"
                    : ruta is null ? "el comando no empezaría en el directorio que pedía"
                    : $"la ruta relativa '{RutaVisible(ruta)}' no se resolvería contra el directorio que pedía"
                : isInfo ? "ssh_info daría el directorio de trabajo anterior y sondearía en él"
                : ruta is null ? "el comando empezaría en el directorio de trabajo anterior"
                : $"la ruta relativa '{RutaVisible(ruta)}' se resolvería contra el directorio de trabajo anterior";

        // La causa de un ssh_set_cwd cuya sesión dejó de ser la del destino antes de fijarlo (RastroCambio.IsSinSesion).
        private const string SesionDelSetCwdPerdida = "su sesión dejó de ser la del destino antes de fijarlo (la cortó o cerró ssh_disconnect, o el destino lleva ahora a otra conexión)";

        // Lo que se dice de un destino que, entre un ssh_set_cwd suyo y lo que dependía de él, pasó a llevar a otra sesión. Sin
        // usuario@servidor:puerto: si solo cambiaron las claves (un IdentityFile más en su alias), es el mismo en las dos.
        private static string DestinoYaEnOtraSesion(string texto) =>
            $"'{RutaVisible(texto)}' ya no lleva a la sesión del ssh_set_cwd del que dependía esta llamada (su configuración de ssh cambió entre los dos: otro servidor, usuario, puerto o claves)";

        // El ssh_set_cwd del que dependía la llamada fue en otra sesión, se fijara o no (EsperarCambiosDirectorioAsync).
        internal static string MensajeSetCwdEnOtraSesion(string texto, string? ruta, bool isInfo) =>
            $"No se ha enviado nada: {DestinoYaEnOtraSesion(texto)}, y {QueUsariaElAnterior(ruta, isInfo, isSinSesion: true)}. {(isInfo ? "Repite la llamada para ver a dónde lleva ahora" : $"Mira con ssh_info a dónde lleva ahora, fija el directorio con ssh_set_cwd y repite la llamada{(ruta is null ? string.Empty : ", o usa una ruta absoluta")}")}.";

        internal static string MensajeSetCwdEnCurso(string clave, string? ruta, TimeSpan plazo, bool isInfo) =>
            $"Hay un ssh_set_cwd de {clave} que sigue en curso tras {plazo.TotalSeconds:0} s: {QueUsariaElAnterior(ruta, isInfo)}. No se ha enviado nada: espera a que ssh_set_cwd responda (ssh_status lo muestra) y repite la llamada{(ruta is null ? string.Empty : ", o usa una ruta absoluta")}.";

        // El ssh_set_cwd al que esperaba la llamada terminó sin fijar el directorio (EsperarCambiosDirectorioAsync).
        // isParadaPorReset: lo paró un ssh_reset_shell con vaciarCola=true (RastroCambio.IsParadoPorElReset).
        // isCanceladoPorElCliente: el cliente canceló su llamada (notifications/cancelled), y el SDK no responde a lo cancelado:
        // el texto no puede remitir a su respuesta (RastroCambio.IsCanceladoPorElCliente, o la llegada que canceló su filtro).
        // isSinSesion: su sesión dejó de ser la del destino antes de fijarlo (RastroCambio.IsSinSesion).
        // Sin ninguna de las tres, remite a su respuesta con un «si llegó»: el cliente pudo cancelarla justo cuando fallaba por otra
        // causa (se perdió su shell), y entonces la herramienta da esa causa, no la cancelación, pero nadie le responde.
        internal static string MensajeSetCwdNoFijado(string clave, string? ruta, bool isInfo, bool isParadaPorReset, bool isCanceladoPorElCliente = false, bool isSinSesion = false)
        {
            string absoluta = ruta is null ? string.Empty : ", o usa una ruta absoluta";
            return isSinSesion && !isParadaPorReset && !isCanceladoPorElCliente
                ? $"No se ha enviado nada: el ssh_set_cwd de {clave} del que dependía no se completó: {SesionDelSetCwdPerdida}, y {QueUsariaElAnterior(ruta, isInfo, isSinSesion: true)}. Fija el directorio con ssh_set_cwd y repite la llamada{absoluta}."
                : isParadaPorReset
                ? $"No se ha enviado nada: el ssh_set_cwd de {clave} del que dependía no se completó: lo paró ssh_reset_shell con vaciarCola=true, y {QueUsariaElAnterior(ruta, isInfo)}. Fija el directorio con ssh_set_cwd y repite la llamada{absoluta}."
                : isCanceladoPorElCliente
                ? $"No se ha enviado nada: el ssh_set_cwd de {clave} del que dependía no se completó: el cliente lo canceló, sin respuesta, y {QueUsariaElAnterior(ruta, isInfo)}. Fija el directorio con ssh_set_cwd y repite la llamada{absoluta}."
                : $"No se ha enviado nada: el ssh_set_cwd de {clave} del que dependía no se completó: {QueUsariaElAnterior(ruta, isInfo)}. Fija el directorio con ssh_set_cwd (su respuesta, si llegó, dice por qué no se completó) y repite la llamada{absoluta}.";
        }

        // Por stdio, una llamada que llegó antes que esta no se pudo leer y no llegó a su herramienta (el SDK la rechazó): podía
        // ser un ssh_set_cwd de este destino, y lo que depende del directorio falla cerrado (LlegadasPeticiones.SinFijar).
        internal static string MensajeLlegadaIlegible(string clave, string? ruta, bool isInfo) =>
            $"No se ha enviado nada: una llamada lanzada antes que esta no se pudo leer y podía ser un ssh_set_cwd de {clave} que no se fijó; si lo era, {QueUsariaElAnterior(ruta, isInfo)}. Repite la llamada{(ruta is null ? string.Empty : ", o usa una ruta absoluta")}.";

        // La ruta de una escritura, un reemplazo, una colocación, un volcado o una transferencia, siempre absoluta:
        // una relativa se resuelve en C# contra el directorio de la instantánea de la llamada (la tomada justo tras
        // esperar a los ssh_set_cwd en curso) o, sin directorio fijado, contra el $HOME que capturó el shell al abrirse
        // (DirectorioDeLasRelativasAsync). El script recibe la absoluta, así que dónde esté el shell, o lo que crea que es su
        // $HOME o su __NS_CWD, no decide qué archivo se toca: antes la resolvía el 'cd' del shell, y sin directorio fijado
        // quedaba relativa a lo que el shell tuviera por $HOME, que un comando puede cambiar ('export HOME=…') o que puede no
        // existir (con un 'cd' anterior, la escritura caía en ese otro directorio: medido con sshd real). instantanea null:
        // la ruta ya era absoluta. herramientaEscritura y que: para abrir el shell si aún no lo hay (con la comprobación de
        // solo lectura de las escrituras) y para el error si se rechaza.
        private async Task<string> RutaAbsolutaAsync(SesionDeLlamada llamada, string ruta, InstantaneaDirectorio? instantanea, string herramientaEscritura, string que, Guid grupo, CancellationToken cancellationToken)
        {
            if (IsIndependienteDelDirectorio(ruta) || instantanea is null)
                return ruta;

            string directorio = instantanea.Directorio ?? await DirectorioDeLasRelativasAsync(llamada, ruta, herramientaEscritura, que, grupo, cancellationToken).ConfigureAwait(false);
            return ResolverRutaRemota(ruta, directorio);
        }

        // El directorio de las rutas relativas sin ssh_set_cwd: el de partida de la conexión (SesionShell.HomeDeLaConexion), el
        // mismo para todas las herramientas. Si aún no se ha medido en la conexión vigente, lo mide la apertura del shell (por la
        // cola, como cualquier otra orden, sin canal exec: vale con MaxSessions 1), que estas escrituras van a usar igual. Sin
        // directorio de partida, error sin hacer nada. que: «La escritura en», «La subida a»…, para el error de un rechazo.
        // El directorio queda en la llamada (SesionDeLlamada.HomeExigido): sus peticiones del shell solo se envían a un shell
        // que lo tenga (otro shell que lo mida después, sin él o con otro, no las ejecuta).
        private async Task<string> DirectorioDeLasRelativasAsync(SesionDeLlamada llamada, string ruta, string herramientaEscritura, string que, Guid grupo, CancellationToken cancellationToken)
        {
            CapturaHome? home = await HomePorElShellAsync(llamada, ruta, herramientaEscritura, que, grupo, cancellationToken).ConfigureAwait(false);
            string directorio = home?.Directorio ?? throw new NativeSshException(MensajeRelativaSinHome(ruta, home));
            llamada.HomeExigido = directorio;
            return directorio;
        }

        // El directorio de partida de la conexión para una herramienta que va por el shell: el ya medido o, si aún no, el que
        // mide el shell al abrirse (por la cola, sin canal exec: vale con MaxSessions 1 y la apertura comprueba antes si la
        // conexión es de solo lectura). null si ni así se midió.
        private async Task<CapturaHome?> HomePorElShellAsync(SesionDeLlamada llamada, string ruta, string herramientaEscritura, string que, Guid grupo, CancellationToken cancellationToken)
        {
            if (llamada.Sesion.HomeDeLaConexion is { } medido)
                return medido;

            if (AntesDeAbrirShellParaElHomePrueba is { } antesDeAbrir)
                await antesDeAbrir().ConfigureAwait(false);
            await AbrirShellDeLaLlamadaAsync(llamada, ruta, herramientaEscritura, que, grupo, cancellationToken).ConfigureAwait(false);
            return llamada.Sesion.HomeDeLaConexion;
        }

        // Abre el shell de la sesión de la llamada sin enviarle nada (AbrirShellParaElHomeAsync), con los errores de una
        // apertura rechazada (destino de solo lectura, la sesión descartada, otra sesión) o que no terminó: no se ha hecho nada
        // con la ruta. 'ruta' puede no ser absoluta (se abre para resolverla): con otra sesión, el error pide repetir la llamada
        // sin dar una ruta con que repetirla (MensajeOtraSesionSinTemporal la exige absoluta: es la que hay que usar).
        private async Task AbrirShellDeLaLlamadaAsync(SesionDeLlamada llamada, string ruta, string herramientaEscritura, string que, Guid grupo, CancellationToken cancellationToken)
        {
            Peticion apertura = await AbrirShellParaElHomeAsync(llamada, herramientaEscritura, ruta, grupo, cancellationToken).ConfigureAwait(false);
            if (apertura.IsRechazadaSoloLectura)
                throw new NativeSshException($"{que} '{RutaVisible(ruta)}' no se hizo y '{RutaVisible(ruta)}' no se ha modificado. {apertura.Aviso}", new ConexionSoloLecturaException(apertura.IsRechazoSinComprobar));
            if (IsNoEnviadaPorDescarte(apertura))
                throw ErrorDescartada(apertura);
            if (apertura.IsRechazadaOtraSesion)
                throw new NativeSshException(IsIndependienteDelDirectorio(ruta) ? MensajeOtraSesionSinTemporal(que, ruta, llamada.Sesion.Destino.Clave, "al empezar la llamada") : MensajeOtraSesionSinResolver(que, ruta, llamada.Sesion.Destino.Clave), new OtraSesionException());
            ExigirCompletada(apertura, _ => $"No se ha hecho nada con '{RutaVisible(ruta)}'.", isConSalida: false);
        }

        // Como MensajeOtraSesionSinTemporal, con 'ruta' aún sin resolver (relativa, o con '~'): la sesión se cerró o cambió antes
        // de medir su $HOME, así que no hay ruta absoluta que dar para repetirla. Antes se citaba la relativa como si lo fuera.
        internal static string MensajeOtraSesionSinResolver(string que, string ruta, string clave) =>
            $"{que} '{RutaVisible(ruta)}' no se hizo y '{RutaVisible(ruta)}' no se ha modificado: la sesión con {clave} se cerró o cambió al empezar la llamada (ssh_disconnect, o el destino lleva ahora a otra conexión), antes de medir el $HOME con que resolver la ruta, y la llamada no sigue en otra sesión, así que no se ha enviado nada a ninguna otra. Repite la llamada, pero {SesionShell.AvisoSesionNueva}.";

        // sudo=true en lo que sube antes de colocar (ssh_upload_file y la escritura de un contenido volcado): sin sudo en el
        // servidor, error sin preparar el temporal ni mandar nada. Lo dice la ruta de sudo que midió el shell al abrirse
        // (RutasShell.Sudo, la misma con que el lanzador decide); si aún no está abierto, se abre, sin enviarle nada (la
        // colocación lo necesita de todos modos). Antes se subía todo y fallaba la colocación: el temporal quedaba en el
        // servidor y el error proponía repetir la llamada para reanudar, que volvería a fallar igual. Si el shell se vuelve a
        // abrir entre esto y la colocación, el lanzador sigue sin ejecutar nada sin sudo.
        private async Task ExigirSudoEnElServidorAsync(SesionDeLlamada llamada, string ruta, string herramientaEscritura, string que, Guid grupo, CancellationToken cancellationToken)
        {
            if (llamada.Sesion.RutasMedidas is null)
                await AbrirShellDeLaLlamadaAsync(llamada, ruta, herramientaEscritura, que, grupo, cancellationToken).ConfigureAwait(false);
            if (llamada.Sesion.RutasMedidas is { Sudo.Length: 0 } rutas)
                throw new NativeSshException(ConstructorComando.MensajeSinSudoPara(rutas));
        }

        // El directorio de las rutas relativas sin ssh_set_cwd para lo que no pasa por el shell (la bajada): el mismo de partida
        // de la conexión, medido por un canal exec si aún no lo está, sin abrir el shell (su descripción promete canales aparte).
        private async Task<string> DirectorioDeLasRelativasSinShellAsync(SesionDeLlamada llamada, string ruta, CancellationToken cancellationToken)
        {
            CapturaHome home = await gestor.HomeDeLaConexionAsync(llamada, TimeoutForzado ?? TimeSpan.FromSeconds(TimeoutMetadatosSegundos), cancellationToken).ConfigureAwait(false);
            return home.Directorio ?? throw new NativeSshException(MensajeRelativaSinHome(ruta, home));
        }

        // La petición que solo abre el shell (y con él la captura del $HOME), sin enviarle nada (Peticion.IsSoloApertura). En el
        // grupo de la llamada (ssh_status la muestra como parte de ella). consecuencia: lo que dice el error si vence el plazo o
        // se cancela (ssh_set_cwd da cómo quedó el directorio); por defecto, que no se ha hecho nada con la ruta.
        private async Task<Peticion> AbrirShellParaElHomeAsync(SesionDeLlamada llamada, string herramientaEscritura, string ruta, Guid grupo, CancellationToken cancellationToken, Func<Peticion, string>? consecuencia = null) =>
            await EjecutarHerramientaAsync(llamada, "command true", herramientaEscritura, DescribirHerramienta(herramientaEscritura, ruta, "apertura del shell"), grupo, TimeoutMetadatosSegundos, consecuencia ?? (_ => $"No se ha hecho nada con '{RutaVisible(ruta)}'."), cancellationToken, herramientaEscritura: herramientaEscritura, isDirectorioLibre: true, isSoloApertura: true).ConfigureAwait(false);

        // Una ruta relativa sin ssh_set_cwd en una conexión que no tiene directorio de partida (SesionShell.DescribirSinHome).
        internal static string MensajeRelativaSinHome(string ruta, CapturaHome? home) =>
            $"No se ha hecho nada con '{RutaVisible(ruta)}': es una ruta relativa, no hay directorio de trabajo fijado con ssh_set_cwd y {SesionShell.DescribirSinHome(home)}, así que native_ssh no sabe a qué directorio se refiere. Pasa la ruta absoluta, o fija antes un directorio con ssh_set_cwd (con una ruta absoluta).{SesionShell.RecuperacionSinHome(home)}";

        // Antes de mover un solo byte con una ruta relativa (ssh_upload_file, ssh_download_file y la subida del contenido de un
        // ssh_write_file grande): si el directorio de trabajo ya no existe o no se puede atravesar, error (el del directorio
        // perdido) sin crear ni registrar nada. Esas rutas se resuelven en C# contra el directorio, y ni sus canales ni la
        // preparación de la subida entran en él: sin esto, la subida mandaba el archivo entero y fallaba al colocarlo, y la
        // bajada decía que el archivo no existía. Un canal exec que no hace nada, en el directorio (isDirectorioExigido).
        // El directorio es el de la instantánea de la llamada (null: la ruta pedida era absoluta), el mismo con que se resuelve
        // la ruta: antes se volvía a esperar a los ssh_set_cwd y el canal entraba en el que hubiera al abrirse, así que un
        // ssh_set_cwd en medio hacía comprobar uno y transferir en otro (medido). Sin ssh_set_cwd (instantánea sin
        // directorio), el de partida de la conexión, que el canal exigido toma de SesionShell.HomeDeLaConexion: antes no se
        // comprobaba, y con ese directorio borrado la subida mandaba el archivo entero y la bajada decía que el archivo no
        // existía (medido en Debian y CentOS).
        // herramientaEscritura: la que escribe (la subida, la escritura volcada; null en la bajada, que vale en solo lectura): el
        // canal, y el que mida antes el directorio de partida, comprueban antes de abrirse si la conexión es de solo lectura
        // (antes se abrían sin comprobarlo).
        private async Task ExigirDirectorioDeTrabajoAsync(SesionDeLlamada llamada, InstantaneaDirectorio? instantanea, string? herramientaEscritura, CancellationToken cancellationToken)
        {
            if (instantanea is null)
                return;

            _ = await EjecutarLecturaAsync(llamada, "command true", TimeoutMetadatosSegundos, string.Empty, rutaPedida: ".", marca: null, cancellationToken, herramientaEscritura is null ? null : new EscrituraPedida(llamada.Destino, herramientaEscritura), isDirectorioExigido: true, instantanea: instantanea).ConfigureAwait(false);
        }
    }
}
