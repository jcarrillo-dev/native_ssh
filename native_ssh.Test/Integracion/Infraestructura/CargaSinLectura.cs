using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Utilidades.Procesos;
using Renci.SshNet;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Cuánto escribir al shell de una conexión con el sshd local congelado (SIGSTOP a sus sshd-session) para que la escritura
    // quede de verdad bloqueada, y cuánto acepta el sistema sin bloquearla. Desde que SSH.NET deja que el núcleo ajuste los
    // búferes del socket (sshnet/SSH.NET#1821), lo que cabe depende de la máquina: con el tamaño fijo de antes (2 × 68 KiB en
    // ConnectAsync) se bloqueaba a partir de unos 200 KiB, y ahora 1 MiB entra entero en los búferes.
    //
    // Con el servidor congelado nadie lee y el servidor no amplía la ventana del canal, así que el camino acepta, como mucho,
    // lo menor de dos cosas (no su suma: la ventana no guarda datos, solo deja enviarlos):
    // - La ventana que le queda al canal del shell: SSH.NET no envía datos del canal más allá de ella (Channel.SendData). Se
    //   lee viva de SSH.NET (Channel.RemoteWindowSize, que no publica: por reflexión, del ShellStream del canal del shell de
    //   la sesión). Con OpenSSH es como mucho CHAN_SES_WINDOW_DEFAULT = 64 × CHAN_SES_PACKET_DEFAULT (32 KiB) = 2 MiB: abre
    //   la sesión con ventana 0, se la da al arrancar el shell (channels.h:224-225, session.c:2223 y channel_set_fds en
    //   channels.c:1354, V_10_6_P2) y la repone en cuanto lo consumido pasa de 3 paquetes (channel_check_window). Con el
    //   shell recién abierto quedan unos 2 085 000 bytes.
    // - Lo que cabe en TCP sin que el servidor lea: el búfer de envío del socket del cliente, que el núcleo no hace crecer
    //   por encima del máximo de tcp_wmem, más el de recepción del sshd, que no pasa del máximo de tcp_rmem. Son memoria del
    //   núcleo (cabeceras incluidas), así que acotan por arriba los datos. Los dos sockets están en el espacio de red de este
    //   proceso: el sshd local corre en esta máquina. No vale contra un contenedor: su sshd tiene otro espacio de red y, con
    //   podman sin privilegios, el reenvío del puerto lo hace un proceso del anfitrión que lee la conexión.
    //
    // QueBloquea = min(ventana, máx. tcp_wmem + máx. tcp_rmem) + 1 MiB. El margen cubre que el núcleo puede pasarse del búfer
    // de envío en un skb (64 KiB en loopback) y un ajuste de la ventana que llegue después de leerla (de lo consumido, poco
    // más de 3 paquetes); drenar ese MiB de más cuando el servidor vuelve a leer cuesta poco en loopback. Con tcp_wmem y
    // tcp_rmem de hasta 4 y 32 MiB (la máquina de desarrollo) sale unos 3 MiB: frena la ventana (medido: ventana a 0 y la cola
    // del socket por debajo de su búfer).
    // QueEntra = min(ventana, búfer de envío actual del socket) / 2:
    // - la ventana leída es lo que queda; con el servidor congelado solo puede crecer, por un ajuste que ya viniera;
    // - el búfer de envío del socket (skmem tb de ss) es lo que el núcleo deja encolar sin bloquear, y solo crece
    //   (tcp_sndbuf_expand) salvo con presión de memoria de TCP; cuenta memoria, no datos;
    // - la mitad deja sitio a lo que crece la carga por el camino (el comando de ssh_exec y el contenido de ssh_write_file
    //   viajan en base64 dentro de su script: 976 KiB de ssh_exec ocupan 1,29 MiB de la ventana) y a lo que la prueba escribe
    //   después (Ctrl+C, el cierre del canal). El búfer de recepción del sshd no se cuenta (la cota es aún más baja).
    // En loopback sale 1 MiB (el núcleo da al socket un búfer de envío de 2,5 MiB al conectar, por el MSS de 64 KiB): por
    // encima de lo que bloqueaba con el búfer fijo, que es el caso que cambió. Quien usa QueEntra comprueba su premisa
    // observándola (EsperarEscrituraAceptadaAsync).
    // CanalesExecQueLlenanElCamino: para bloquear el envío del socket en vez de la ventana (Socket.Send, con el candado de
    // escritura de la sesión de SSH.NET tomado), lo escrito por todos los canales a la vez tiene que pasar de lo que cabe en
    // TCP antes de que se agote la ventana de alguno. Con el sshd local la ventana de un solo canal (2 MiB) no llega: el
    // camino TCP con el servidor sin leer ronda los 2,7 MB en loopback. Así que se llenan a la vez el shell y varios canales
    // exec, cada uno con su ventana:
    // - lo que cabe en TCP, por arriba: el búfer de envío del cliente, que el núcleo puede hacer crecer hasta el máximo de
    //   tcp_wmem mientras el servidor aún acepta datos, más el de recepción del sshd, que no crece mientras su proceso no lee
    //   (el núcleo solo lo amplía al leer, tcp_rcv_space_adjust) y se mide ahora (skmem rb de ss). El máximo de tcp_rmem no
    //   sirve aquí: con 32 MiB pediría más canales de los que admite la sesión, y no se alcanza con el servidor congelado;
    // - la ventana de cada canal: la que le queda ahora al shell, que es la menor (OpenSSH da a todos los canales de sesión la
    //   misma, CHAN_SES_WINDOW_DEFAULT, y uno exec recién abierto aún no ha gastado nada);
    // - el margen de QueBloquea.
    // Canales = ⌈(máx. tcp_wmem + rb del sshd + 1 MiB − ventana del shell) / ventana del shell⌉, como mínimo 1. Con 4 MiB de
    // tcp_wmem y 128 KiB de rb sale 2. Quien la usa comprueba su premisa observándola (EsperarEnvioBloqueadoAsync).
    // Las tres se calculan con el shell de la sesión abierto y parado (sin escrituras en curso). Si no se puede leer alguno de
    // los límites, la prueba falla diciendo cuál y por qué (sin ellos no puede comprobar su premisa).
    [SupportedOSPlatform("linux")]
    public static partial class CargaSinLectura
    {
        private const int Margen = 1024 * 1024;
        private const string RutaWmem = "/proc/sys/net/ipv4/tcp_wmem";
        private const string RutaRmem = "/proc/sys/net/ipv4/tcp_rmem";

        // Bytes que hay que escribir al shell de la sesión para que, con el servidor congelado, la escritura se quede bloqueada.
        public static int QueBloquea(SesionShell sesion)
        {
            long tcp = Maximo(RutaWmem) + Maximo(RutaRmem);
            return checked((int)(Math.Min(Ventana(sesion), tcp) + Margen));
        }

        // Bytes que el sistema acepta sin bloquear la escritura al shell de la sesión con el servidor congelado (su conexión
        // tiene que estar establecida: su búfer de envío es el que se mide).
        public static int QueEntra(SesionShell sesion)
        {
            long envio = MemoriaSocketDe(sesion.Destino.Puerto, isDelServidor: false).Bufer;
            return checked((int)(Math.Min(Ventana(sesion), envio) / 2));
        }

        // Canales exec que hay que llenar a la vez que el shell de la sesión, con el servidor congelado, para que se bloquee el
        // envío del socket antes que la ventana de algún canal.
        public static int CanalesExecQueLlenanElCamino(SesionShell sesion)
        {
            long ventana = Ventana(sesion);
            if (ventana <= 0)
                throw new InvalidOperationException("La ventana del canal del shell está a 0 antes de escribir: no se sabe cuánto admite cada canal.");

            long tcp = Maximo(RutaWmem) + MemoriaSocketDe(sesion.Destino.Puerto, isDelServidor: true).Recepcion;
            long faltan = tcp + Margen - ventana;
            return faltan <= 0 ? 1 : checked((int)((faltan + ventana - 1) / ventana));
        }

        // Muestras seguidas que tienen que cumplir la premisa del envío bloqueado en el socket, y su intervalo: decide el número
        // de muestras, no el tiempo (el plazo total es el de quien llama).
        public const int MuestrasEnvioBloqueado = 10;
        private static readonly TimeSpan IntervaloMuestra = TimeSpan.FromMilliseconds(20);

        // Espera a que la escritura al shell de la sesión lleve el umbral del aviso de escritura bloqueada sin terminar con el
        // envío bloqueado en el socket, y comprueba esa premisa observándola (IsEnvioBloqueadoEnElSocket): MuestrasEnvioBloqueado
        // muestras seguidas de ss con la cola de envío del socket de native_ssh y la de recepción del sshd quietas, la escritura
        // al shell sin terminar y ventana en algún canal. Todos los canales de la prueba tienen datos por enviar, así que el que
        // tiene ventana no la está esperando: su envío espera al socket, o al candado de escritura de la sesión de SSH.NET que
        // retiene el envío que espera al socket. Antes se pedía que la cola llegara a su búfer (skmem w ≥ tb). Con el núcleo
        // 7.3.6 se queda en 3,3–3,4 MB de un búfer de 4 MB con el envío ya parado (medido: 12 de 12 pasadas aisladas):
        // el envío de .NET por un socket que ya usó operaciones asíncronas no espera dentro de send(), sino a que epoll diga que
        // se puede escribir, y el núcleo no lo dice hasta que queda libre un tercio del búfer (sk_stream_is_writeable; leído,
        // no medido). Devuelve lo medido; si no llega a ese estado en 'limite', falla con «Premisa no cumplida» y lo último que
        // midió.
        public static async Task<string> EsperarEnvioBloqueadoAsync(SesionShell sesion, TimeSpan limite)
        {
            DateTime tope = DateTime.UtcNow + limite;
            string medida = "la escritura al shell no llegó al umbral del aviso";
            List<MuestraEnvio> muestras = [];
            while (true)
            {
                if (sesion.SegundosEnEscritura is double segundos && segundos >= SesionShell.UmbralAvisoEscrituraBloqueada.TotalSeconds)
                {
                    MemoriaSocket cliente = MemoriaSocketDe(sesion.Destino.Puerto, isDelServidor: false);
                    MemoriaSocket servidor = MemoriaSocketDe(sesion.Destino.Puerto, isDelServidor: true);
                    VentanaCanal[] ventanas = VentanasDeLaConexion(sesion);
                    muestras.Add(new MuestraEnvio(cliente.Cola, servidor.Recibido, segundos, ventanas.Any(v => v.Ventana > 0)));
                    medida = $"escritura al shell de {segundos:0.0} s; cola de envío del socket (w) {cliente.Cola} de un búfer (tb) de {cliente.Bufer}; recibido sin leer por el sshd (r) {servidor.Recibido}; ventana que le queda a cada canal: {string.Join(", ", ventanas.Select(v => $"{(v.IsShell ? "shell" : "exec")} {v.Ventana}"))}; muestras seguidas que cumplen: {MuestrasQueCumplen(muestras)} de {MuestrasEnvioBloqueado}";
                    if (IsEnvioBloqueadoEnElSocket(muestras, MuestrasEnvioBloqueado))
                        return medida;
                }

                if (DateTime.UtcNow > tope)
                    throw new TimeoutException($"Premisa no cumplida: en {limite.TotalSeconds:0} s el envío no quedó bloqueado en el socket con ventana en algún canal ({medida}).");
                await Task.Delay(IntervaloMuestra);
            }
        }

        // Una muestra del envío: la cola de envío del socket de native_ssh (w de ss), lo recibido sin leer en el socket del sshd
        // (r), lo que lleva la escritura al shell y si a algún canal de la conexión le queda ventana SSH.
        public readonly record struct MuestraEnvio(long ColaEnvio, long RecibidoServidor, double SegundosEnEscritura, bool HasVentana);

        // El envío está bloqueado en el socket si en las últimas 'muestras' seguidas, a la vez: la cola de envío no cambia (si
        // baja, el servidor está leyendo; si sube, el núcleo aún acepta datos), lo recibido por el sshd tampoco (su proceso está
        // parado), la escritura al shell sigue sin terminar (sus segundos crecen) y a algún canal le queda ventana (si no, el
        // bloqueo es el del control de flujo de SSH, que es otro caso).
        public static bool IsEnvioBloqueadoEnElSocket(IReadOnlyList<MuestraEnvio> ultimas, int muestras) => MuestrasQueCumplen(ultimas) >= muestras;

        // Cuántas de las últimas muestras seguidas cumplen la premisa (la primera de una racha solo tiene que tener ventana).
        private static int MuestrasQueCumplen(IReadOnlyList<MuestraEnvio> ultimas)
        {
            int racha = 0;
            for (int i = ultimas.Count - 1; i >= 0; i--)
            {
                MuestraEnvio m = ultimas[i];
                if (!m.HasVentana)
                    break;

                racha++;
                if (i == 0)
                    break;

                MuestraEnvio previa = ultimas[i - 1];
                if (m.ColaEnvio != previa.ColaEnvio || m.RecibidoServidor != previa.RecibidoServidor || m.SegundosEnEscritura <= previa.SegundosEnEscritura || !previa.HasVentana)
                    break;
            }

            return racha;
        }

        // La ventana que le queda ahora a cada canal abierto de la conexión de la sesión, el del shell y los exec. Los canales de
        // SSH.NET se suscriben a los avisos de su sesión (Channel: session.ChannelWindowAdjustReceived += OnChannelWindowAdjust)
        // y se borran al liberarse, así que los destinatarios de ese evento son los canales vivos. SSH.NET no los publica: por
        // reflexión, la conexión de la sesión (SesionShell._conexion), su SshClient, la sesión de SSH.NET (BaseClient.Session)
        // y el campo del evento.
        public static VentanaCanal[] VentanasDeLaConexion(SesionShell sesion)
        {
            const BindingFlags Privado = BindingFlags.NonPublic | BindingFlags.Instance;
            object conexion = typeof(SesionShell).GetField("_conexion", Privado)?.GetValue(sesion) ?? throw SinVentana("la sesión no tiene conexión (SesionShell._conexion)");
            FieldInfo[] clientes = [.. conexion.GetType().GetFields(Privado).Where(f => f.FieldType == typeof(SshClient))];
            object cliente = (clientes.Length == 1 ? clientes[0].GetValue(conexion) : null) ?? throw SinVentana($"{conexion.GetType().Name} no guarda un único SshClient (tiene {clientes.Length})");
            object sesionSshNet = typeof(BaseClient).GetProperty("Session", Privado)?.GetValue(cliente) ?? throw SinVentana("el SshClient no tiene sesión (BaseClient.Session)");
            FieldInfo evento = sesionSshNet.GetType().GetField("ChannelWindowAdjustReceived", Privado) ?? throw SinVentana($"{sesionSshNet.GetType().Name} no guarda el evento ChannelWindowAdjustReceived en un campo");
            Delegate[] suscritos = (evento.GetValue(sesionSshNet) as Delegate)?.GetInvocationList() ?? [];
            object shell = CanalSshNetDelShell(sesion);
            VentanaCanal[] ventanas = new VentanaCanal[suscritos.Length];
            for (int i = 0; i < suscritos.Length; i++)
            {
                object canal = suscritos[i].Target ?? throw SinVentana("un suscriptor de ChannelWindowAdjustReceived no es un canal (método estático)");
                ventanas[i] = new VentanaCanal(ReferenceEquals(canal, shell), VentanaDe(canal));
            }

            return ventanas;
        }

        public readonly record struct VentanaCanal(bool IsShell, long Ventana);

        // Espera a que termine una escritura que el sistema tiene que aceptar (isTerminada) y comprueba esa premisa
        // observándola: si mientras tanto SegundosEnEscritura llega al umbral del aviso de escritura bloqueada, o la escritura
        // no termina, falla con «Premisa no cumplida»; así la prueba no pasa en silencio en el otro estado.
        public static async Task EsperarEscrituraAceptadaAsync(SesionShell sesion, Func<bool> isTerminada, TimeSpan limite)
        {
            DateTime tope = DateTime.UtcNow + limite;
            double maximo = 0;
            while (!isTerminada())
            {
                if (sesion.SegundosEnEscritura is double segundos && segundos > maximo)
                    maximo = segundos;
                if (maximo >= SesionShell.UmbralAvisoEscrituraBloqueada.TotalSeconds)
                    throw new InvalidOperationException($"Premisa no cumplida: la escritura lleva {maximo:0.0} s sin que el sistema la acepte (umbral del aviso: {SesionShell.UmbralAvisoEscrituraBloqueada.TotalSeconds:0} s); la carga no cabe en los búferes de esta máquina.");
                if (DateTime.UtcNow > tope)
                    throw new TimeoutException($"Premisa no cumplida: la escritura no terminó en {limite.TotalSeconds:0} s (la más larga observada llevaba {maximo:0.0} s).");
                await Task.Delay(10);
            }
        }

        // El tercer campo (el máximo) de tcp_wmem o tcp_rmem.
        private static long Maximo(string ruta)
        {
            string texto;
            try
            {
                texto = File.ReadAllText(ruta);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"No se pudo leer {ruta} ({ex.GetType().Name}: {ex.Message}): sin el máximo de los búferes TCP no se sabe cuánto escribir para que la escritura quede bloqueada.", ex);
            }

            string[] campos = texto.Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (campos.Length != 3)
                throw new InvalidOperationException($"{ruta} no tiene los tres valores de siempre (mínimo, inicial y máximo): '{texto.Trim()}'.");

            long maximo;
            try
            {
                maximo = long.Parse(campos[2], NumberStyles.None, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw new InvalidOperationException($"El máximo de {ruta} no es un número de bytes: '{texto.Trim()}'.", ex);
            }

            return maximo > 0 ? maximo : throw new InvalidOperationException($"El máximo de {ruta} no es positivo: '{texto.Trim()}'.");
        }

        // La ventana que le queda ahora al canal del shell de la sesión (Channel.RemoteWindowSize de SSH.NET): lo que SSH.NET
        // puede enviar sin que el servidor la amplíe. SSH.NET no la publica: se sigue por reflexión el canal del shell de la
        // sesión (ShellAbierto.Canal), su ShellStream y el canal de SSH.NET que hay dentro.
        public static long Ventana(SesionShell sesion) => VentanaDe(CanalSshNetDelShell(sesion));

        // El canal de SSH.NET del shell de la sesión: el de su ShellStream.
        private static object CanalSshNetDelShell(SesionShell sesion)
        {
            const BindingFlags Privado = BindingFlags.NonPublic | BindingFlags.Instance;
            object canal = typeof(SesionShell).GetField("_canal", Privado)?.GetValue(sesion) ?? throw SinVentana("la sesión no tiene el canal del shell abierto (SesionShell._canal)");
            object adaptador = canal.GetType().GetProperty("Canal")?.GetValue(canal) ?? throw SinVentana("el canal del shell no tiene su ICanalShell (ShellAbierto.Canal)");
            FieldInfo[] flujos = [.. adaptador.GetType().GetFields(Privado).Where(f => f.FieldType == typeof(ShellStream))];
            object flujo = (flujos.Length == 1 ? flujos[0].GetValue(adaptador) : null) ?? throw SinVentana($"{adaptador.GetType().Name} no guarda un único ShellStream (tiene {flujos.Length})");
            return typeof(ShellStream).GetField("_channel", Privado)?.GetValue(flujo) ?? throw SinVentana("el ShellStream no tiene su canal (ShellStream._channel)");
        }

        // Channel.RemoteWindowSize de un canal de SSH.NET.
        private static long VentanaDe(object canalSshNet)
        {
            PropertyInfo propiedad = canalSshNet.GetType().GetProperty("RemoteWindowSize", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) ?? throw SinVentana($"{canalSshNet.GetType().Name} no tiene RemoteWindowSize");
            try
            {
                return propiedad.GetValue(canalSshNet) is uint ventana ? ventana : throw SinVentana($"{canalSshNet.GetType().Name}.RemoteWindowSize no es un uint");
            }
            catch (TargetInvocationException ex)
            {
                throw SinVentana($"{canalSshNet.GetType().Name}.RemoteWindowSize falló ({ex.InnerException?.GetType().Name}: {ex.InnerException?.Message})", ex);
            }
        }

        private static InvalidOperationException SinVentana(string causa, Exception? interna = null) =>
            new($"No se pudo leer de SSH.NET la ventana que le queda a un canal: {causa}. Sin ella no se sabe cuánto acepta el camino sin que el servidor lea.", interna);

        // La memoria (skmem de ss) del único socket establecido de la conexión de la prueba con el sshd: el del cliente (hacia
        // el puerto del sshd) o el del sshd (desde ese puerto). Bufer es el búfer de envío (tb), Cola lo encolado para enviar
        // (w), Recepcion el búfer de recepción (rb) y Recibido lo recibido que el proceso aún no ha leído (r).
        private static MemoriaSocket MemoriaSocketDe(int puerto, bool isDelServidor)
        {
            string extremo = isDelServidor ? "sport" : "dport";
            string orden = $"ss -Htmn state established '( {extremo} = :{puerto.ToString(CultureInfo.InvariantCulture)} )'";
            string salida = BashLocal.Ejecutar(orden);
            MatchCollection encontrados = ExpresionMemoriaSocket().Matches(salida);
            if (encontrados.Count != 1)
                throw new InvalidOperationException($"Se esperaba un socket establecido {(isDelServidor ? "desde" : "hacia")} el puerto {puerto} con su memoria (skmem), y hay {encontrados.Count}: sin ella no se sabe cuánto acepta el sistema sin bloquear. {orden}:\n{salida}");

            GroupCollection grupos = encontrados[0].Groups;
            return new MemoriaSocket(Numero(grupos["rb"].ValueSpan), Numero(grupos["tb"].ValueSpan), Numero(grupos["w"].ValueSpan), Numero(grupos["r"].ValueSpan));
        }

        private static long Numero(ReadOnlySpan<char> texto) => long.Parse(texto, NumberStyles.None, CultureInfo.InvariantCulture);

        private readonly record struct MemoriaSocket(long Recepcion, long Bufer, long Cola, long Recibido);

        [GeneratedRegex(@"skmem:\(r(?<r>[0-9]+),rb(?<rb>[0-9]+),t[0-9]+,tb(?<tb>[0-9]+),f[0-9]+,w(?<w>[0-9]+),")]
        private static partial Regex ExpresionMemoriaSocket();
    }
}
