using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Utilidades
{
    // Puertos de las pruebas de integración. Cada ejecución (por ejemplo, otra copia del repositorio probándose en
    // paralelo) usa su bloque de mil puertos, fijado por NATIVE_SSH_PUERTO_PRUEBAS (X022, el del sshd de la colección
    // por defecto): los sshd que una prueba arranca por su cuenta escuchan en X400–X999. Nunca en el rango efímero del
    // núcleo, donde chocarían con el puerto de origen de cualquier conexión saliente de la máquina.
    public static class PuertosPruebas
    {
        public const int PuertoPruebasPorDefecto = 22022;

        // Los sshd de las colecciones con login lento, restringido y en español, si no se fijan con su variable, escuchan en
        // X222, X322 y X072 del bloque de la ejecución: fuera del rango manual y del X122 del HTTP de los humos y de las
        // pruebas a mano. El de español estuvo en X422, dentro del rango manual: chocaba con el puerto que Libre() daba a otra prueba.
        public const int DesplazamientoLento = 200;
        public const int DesplazamientoRestringido = 300;
        public const int DesplazamientoIdioma = 50;
        public const int DesplazamientoSftp = 150;

        // El de la colección aislada (las pruebas que necesitan el sshd propio cuando la de por defecto usa la cuenta de
        // pruebas): X272.
        public const int DesplazamientoAislado = 250;

        private const int InicioManuales = 400;
        private const int FinManuales = 999;
        private const int UltimoPuerto = 65535;
        private const int Intentos = 50;

        // El siguiente puerto del rango manual que dará Libre(); empieza al azar para que dos ejecuciones seguidas no empiecen
        // por los mismos puertos (el sshd de la anterior puede estar aún liberándolos).
        private static int _turno = Random.Shared.Next(FinManuales - InicioManuales + 1);

        // Para las pruebas del reintento (PuertoTomadoTests): se llama con cada puerto que da Libre() justo antes de darlo, y
        // puede ocuparlo, como otro que lo toma entre la sonda y la escucha. Si devuelve false, ese puerto ya no está libre (lo
        // tenía otro) y Libre() prueba el siguiente. Por flujo (AsyncLocal): no lo ven las demás pruebas.
        internal static readonly AsyncLocal<Func<int, bool>?> AlDarLibrePrueba = new();

        public static int PuertoPruebas => PuertoPruebasDe(Environment.GetEnvironmentVariable("NATIVE_SSH_PUERTO_PRUEBAS"));

        // El valor de NATIVE_SSH_PUERTO_PRUEBAS: sin definir (o vacía), el puerto por defecto; con un valor que no es un número
        // de puerto, un error que lo dice. Antes, int.TryParse lo cambiaba en silencio por 22022: una errata (o un espacio)
        // llevaba la ejecución al bloque por defecto, el que comparten las demás copias, y chocaba con ellas sin decir por qué.
        internal static int PuertoPruebasDe(string? valor)
        {
            if (string.IsNullOrEmpty(valor))
                return PuertoPruebasPorDefecto;

            long puerto;
            try
            {
                puerto = long.Parse(valor, NumberStyles.None, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                // Relanza con el valor: la variable está mal y la ejecución no puede elegir su bloque.
                NativeSsh.Comun.DepuracionInterna.Escribir($"NATIVE_SSH_PUERTO_PRUEBAS='{valor}': {ex.GetType().Name}: {ex.Message}");
                throw new InvalidOperationException($"NATIVE_SSH_PUERTO_PRUEBAS='{valor}' no es un número de puerto: defínela con el puerto del bloque (X0nn, p. ej. 22022) o déjala sin definir.", ex);
            }

            return puerto is > 0 and <= UltimoPuerto
                ? (int)puerto
                : throw new InvalidOperationException($"NATIVE_SSH_PUERTO_PRUEBAS='{valor}' no es un número de puerto (1–{UltimoPuerto}).");
        }

        // El puerto de un sshd de colección: el de su variable si está definida y no vacía (vacía equivale a no definida,
        // como en las variables del servidor); si no, NATIVE_SSH_PUERTO_PRUEBAS más su desplazamiento, para que dos
        // ejecuciones en paralelo con bloques distintos no se pisen.
        public static string PuertoColeccion(string variable, int desplazamiento) =>
            PuertoColeccion(Environment.GetEnvironmentVariable(variable), PuertoPruebas, desplazamiento);

        internal static string PuertoColeccion(string? valorVariable, int puertoPruebas, int desplazamiento)
        {
            if (valorVariable is { Length: > 0 })
                return valorVariable;

            ComprobarBloque(puertoPruebas);
            return (puertoPruebas + desplazamiento).ToString(CultureInfo.InvariantCulture);
        }

        public static (int Inicio, int Fin) RangoManual => RangoManualDe(PuertoPruebas);

        internal static (int Inicio, int Fin) RangoManualDe(int puertoPruebas)
        {
            ComprobarBloque(puertoPruebas);
            int bloque = puertoPruebas / 1000 * 1000;
            return (bloque + InicioManuales, bloque + FinManuales);
        }

        // El puerto de pruebas y sus derivados (X+50 español, X+100 HTTP de los humos, X+150 sftp, X+200 lento, X+250 aislado,
        // X+300 restringido) deben
        // quedar por debajo del rango manual X400–X999 de su bloque: si no, un sshd de colección y uno manual pueden caer en el
        // mismo puerto. Solo se cumple con las tres últimas cifras entre 000 y 099 (X0nn). Además, el bloque entero (hasta X999)
        // tiene que caber por debajo de 65536: con 65000 o más, el rango manual pasaría del último puerto.
        private static void ComprobarBloque(int puertoPruebas)
        {
            int finBloque = (puertoPruebas / 1000 * 1000) + FinManuales;
            if (finBloque > UltimoPuerto)
                throw new InvalidOperationException($"NATIVE_SSH_PUERTO_PRUEBAS={puertoPruebas} no es válido: el rango {InicioManuales}–{FinManuales} de su bloque de mil, del que se eligen los sshd manuales, llegaría a {finBloque} y el último puerto es {UltimoPuerto}. Usa un valor por debajo de 65000 con las tres últimas cifras entre 000 y 099 (convención X0nn, p. ej. 64022).");
            if ((puertoPruebas % 1000) + DesplazamientoRestringido < InicioManuales)
                return;
            throw new InvalidOperationException($"NATIVE_SSH_PUERTO_PRUEBAS={puertoPruebas} no es válido: sus puertos derivados (+{DesplazamientoIdioma} español, +100 HTTP, +{DesplazamientoSftp} sftp, +{DesplazamientoLento} lento, +{DesplazamientoAislado} aislado, +{DesplazamientoRestringido} restringido) caerían en el rango {InicioManuales}–{FinManuales} de su bloque de mil, del que se eligen los sshd manuales. Usa un valor con las tres últimas cifras entre 000 y 099 (convención X0nn, p. ej. {(puertoPruebas / 1000 * 1000) + 22}).");
        }

        // Un puerto del rango manual en el que ahora no escucha nadie, para lo que va a escuchar en él otro proceso (un sshd, el
        // binario por HTTP). Cada llamada toma el siguiente del rango, en turnos: la sonda suelta el puerto y quien lo pidió tarda
        // en escuchar (un sshd, lo que tarda en generar sus claves), y dos pruebas en paralelo que recibieran el mismo no lo
        // verían ocupado. Antes se elegía al azar y eso pasaba: un sshd ganaba el puerto y el modo HTTP de otra prueba no
        // arrancaba, con la prueba hablando con el sshd. Lo que va a escuchar la propia prueba usa Ocupar.
        [SupportedOSPlatform("linux")]
        public static int Libre()
        {
            (int inicio, int fin) = RangoManualComprobado();
            for (int i = 0; i < Intentos; i++)
            {
                int puerto = Siguiente(inicio, fin);
                if (IsLibre(puerto) && AlDarLibrePrueba.Value?.Invoke(puerto) != false)
                    return puerto;
            }

            throw new InvalidOperationException($"No hay un puerto libre en {inicio}–{fin} tras {Intentos} intentos.");
        }

        // Un puerto del rango manual con la escucha ya abierta en 'direccion' por la propia prueba (un servidor que no responde,
        // o un puerto ocupado a propósito). La escucha es la sonda: no se suelta el puerto entre comprobarlo y usarlo. Con la
        // sonda de Libre() y una escucha después había un hueco: un hijo que otro hilo de este proceso estuviera lanzando se
        // llevaba una copia del socket de la sonda (los descriptores pasan al hijo al crearlo y el cierre en el exec no actúa
        // hasta el exec), la sonda seguía escuchando tras cerrarla y la escucha de la prueba daba «address already in use».
        // Toma los puertos del mismo turno que Libre(). Quien lo pide lo cierra.
        [SupportedOSPlatform("linux")]
        public static TcpListener Ocupar(IPAddress direccion)
        {
            (int inicio, int fin) = RangoManualComprobado();
            for (int i = 0; i < Intentos; i++)
            {
                TcpListener escucha = new(direccion, Siguiente(inicio, fin));
                try
                {
                    escucha.Start();
                    return escucha;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
                {
                    // Flujo normal: el puerto está ocupado; se prueba con el siguiente del turno.
                    NativeSsh.Comun.DepuracionInterna.Escribir($"puerto {escucha.LocalEndpoint} ocupado al ocuparlo: {ex.Message}");
                    escucha.Dispose();
                }
            }

            throw new InvalidOperationException($"No hay un puerto libre en {inicio}–{fin} tras {Intentos} intentos.");
        }

        // Veces que se arranca en otro puerto lo que escucha en un puerto de Libre() cuando ese puerto ya estaba en uso.
        public const int IntentosPuertoTomado = 3;

        // Para lo que escucha en un puerto de Libre() un subproceso (un sshd): entre la sonda y su escucha pasa lo que tarda en
        // arrancar, y en ese rato otro puede tener el puerto (el hijo de otro hilo que aún conserva el socket de la sonda, una
        // escucha tardía de quien lo recibió en la vuelta anterior del turno u otro proceso con el mismo bloque). Solo ante eso
        // (isPuertoTomado: no pudo escuchar en ese puerto porque estaba en uso) se arranca en otro, hasta IntentosPuertoTomado
        // veces, y la traza lo dice (AnotarPuertoTomado); cualquier otro fallo sale tal cual.
        [SupportedOSPlatform("linux")]
        public static T EnPuertoLibre<T>(Func<int, T> arrancar, Func<Exception, int, bool> isPuertoTomado, string quien)
        {
            for (int intento = 1; ; intento++)
            {
                int puerto = Libre();
                try
                {
                    return arrancar(puerto);
                }
                catch (Exception ex) when (intento < IntentosPuertoTomado && isPuertoTomado(ex, puerto))
                {
                    // Flujo normal: el puerto ya estaba en uso al escuchar; se arranca en otro.
                    AnotarPuertoTomado(quien, puerto, intento);
                }
            }
        }

        // Deja en la traza que 'quien' no pudo escuchar en 'puerto' porque estaba en uso y que se arranca en otro, con lo que
        // hay ahora en ese puerto (ss): de dónde salió el choque.
        [SupportedOSPlatform("linux")]
        public static void AnotarPuertoTomado(string quien, int puerto, int intento)
        {
            string enElPuerto = BashLocal.Ejecutar($"ss -Htanp 'sport = :{puerto.ToString(CultureInfo.InvariantCulture)}'").Trim();
            NativeSsh.Comun.DepuracionInterna.Escribir($"{quien}: el puerto {puerto} estaba en uso al escuchar (intento {intento} de {IntentosPuertoTomado}); se arranca en otro. En ese puerto ahora: {(enElPuerto.Length == 0 ? "nada" : enElPuerto)}");
        }

        // El rango manual, comprobado: dentro de los puertos válidos y fuera del rango efímero del núcleo.
        [SupportedOSPlatform("linux")]
        private static (int Inicio, int Fin) RangoManualComprobado()
        {
            (int inicio, int fin) = RangoManual;
            (int inicioEfimero, int finEfimero) = RangoEfimero();
            return fin > IPEndPoint.MaxPort || (inicio <= finEfimero && fin >= inicioEfimero)
                ? throw new InvalidOperationException($"El rango de puertos manuales de las pruebas ({inicio}–{fin}, derivado de NATIVE_SSH_PUERTO_PRUEBAS={PuertoPruebas}) no es válido o se solapa con el rango efímero del sistema ({inicioEfimero}–{finEfimero}).")
                : (inicio, fin);
        }

        // El siguiente puerto del turno, compartido por Libre() y Ocupar().
        private static int Siguiente(int inicio, int fin) => inicio + (Interlocked.Increment(ref _turno) % (fin - inicio + 1));

        // Libre en las dos direcciones de loopback: el modo HTTP escucha en 127.0.0.1 y en [::1], y un proceso que solo ocupara
        // [::1] le impediría arrancar.
        [SupportedOSPlatform("linux")]
        internal static bool IsLibre(int puerto) => IsLibreEn(IPAddress.Loopback, puerto) && IsLibreEn(IPAddress.IPv6Loopback, puerto);

        [SupportedOSPlatform("linux")]
        private static bool IsLibreEn(IPAddress direccion, int puerto)
        {
            try
            {
                using TcpListener sonda = new(direccion, puerto);
                sonda.Start();
                return true;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                // Flujo normal: el puerto está ocupado; quien llama prueba con otro. Otro error (sin IPv6, sin permiso) no es
                // un puerto ocupado y sale tal cual.
                NativeSsh.Comun.DepuracionInterna.Escribir($"puerto {direccion}:{puerto} ocupado: {ex.Message}");
                return false;
            }
        }

        [SupportedOSPlatform("linux")]
        private static (int Inicio, int Fin) RangoEfimero()
        {
            string[] limites = File.ReadAllText("/proc/sys/net/ipv4/ip_local_port_range").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return (int.Parse(limites[0], CultureInfo.InvariantCulture), int.Parse(limites[1], CultureInfo.InvariantCulture));
        }
    }
}
