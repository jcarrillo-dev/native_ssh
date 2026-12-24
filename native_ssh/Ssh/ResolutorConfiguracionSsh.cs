using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using NativeSsh.Sistema;

namespace NativeSsh.Ssh
{
    // CI4: el destino se resuelve con la configuración de ssh del usuario mediante 'ssh -G' (la misma lógica de Host, Match e
    // Include que ssh, sin reimplementarla): alias, HostName, User, Port e IdentityFile. Se ejecuta en cada resolución (unos
    // milisegundos: un cambio de ~/.ssh/config vale desde la llamada siguiente, como en ssh), también para IPs y nombres
    // reales, porque 'Host *' y Match se les aplican igual.
    // Decisiones:
    // - Lo explícito del destino manda: usuario@ se pasa con -l y :puerto con -p (así Match user y %r lo ven, como en ssh).
    // - El destino lo escribe el cliente: servidor y usuario solo admiten [A-Za-z0-9._-] (y ':' el servidor, por IPv6, y '@' el
    //   usuario, como en ssh: una cuenta de dominio, 'ana@corp.example', que va entera con -l), sin empezar por '-', y el
    //   servidor va tras '--'. Sin esto, «ssh://u@h:p» (ssh -G entiende URIs) o «-oX=y» cambiarían la resolución. El usuario
    //   con '@' tampoco las abre: va en su propio argumento de -l, no en el destino que ssh lee como URI.
    // - known_hosts y el limitador no cambian: se usan con el HostName y el Port resueltos (los de la conexión real).
    //   StrictHostKeyChecking, UserKnownHostsFile y HostKeyAlias de la configuración se ignoran: siempre known_hosts estricto
    //   en NATIVE_SSH_DIRECTORIO_SSH, buscado por el HostName real.
    // - ProxyJump y ProxyCommand no se admiten: un destino que los usa se rechaza (conectar directamente al HostName se
    //   saltaría el salto que pide la configuración y podría llegar a otra máquina).
    // - IdentityFile: NATIVE_SSH_IDENTIDADES, si está definida, manda (se ignoran los IdentityFile). Si no, los IdentityFile
    //   de la configuración sustituyen a las claves por defecto; si la configuración no pone ninguno, ssh -G lista sus
    //   claves por defecto (~/.ssh/id_*), que se reconocen comparándolas con las de 'ssh -G -F none' (una vez) y se dejan
    //   en las de native_ssh (las de NATIVE_SSH_DIRECTORIO_SSH). ssh -G no expande las rutas: aquí se expanden '~' inicial,
    //   %d, %u, %h, %r, %p, %n, %% y ${VAR}; cualquier otro token, '~usuario', una variable sin definir o una ruta relativa
    //   (relativa al directorio de trabajo de native_ssh, que no es el del usuario) es un error del destino, como en ssh. En
    //   Windows, si el ssh que la lee es el de MSYS (Git for Windows), una ruta de unidad '/c/…' se lee como 'C:\…'.
    // - Plazo (TimeoutConfiguracionSsh, 5 s): un 'Match exec' o una búsqueda DNS de CanonicalizeHostname que se cuelga no
    //   bloquea la llamada: se mata ssh (y lo que lanzó) y el destino da un error que lo dice. En Windows, lo que lanzó se
    //   alcanza por el job object en que entra ssh al arrancar (AgruparDelSistema), no por el árbol de procesos.
    // - En Linux, ssh se lanza con 'setsid' (si existe) en su propio grupo de procesos: un 'Match exec' que deja algo en
    //   segundo plano con la salida de ssh abierta no retiene la lectura (ssh ya terminó con toda su salida: se mata el
    //   grupo y el destino se resuelve), ni queda huérfano al vencer el plazo. Si lo que deja escribe en la salida de ssh
    //   después de que ssh termine, lo escrito se lee como de ssh; un hostname, user o port repetido (ssh escribe cada uno
    //   una vez) no se toma por bueno: el destino da un error. Una línea añadida de otra opción (identityfile) no se detecta.
    // - Sin el programa ssh (ProgramaSsh): si native_ssh no lo ha visto nunca, el destino se usa tal cual, con un aviso en el log, una
    //   sola vez; si ya lo había visto, error. Se busca en cada llamada. Una entrada de solo lectura no se da nunca por buena sin él.
    // - ssh hereda el entorno sin las variables secretas (VariablesSecretas: NATIVE_SSH_PASSWORD, NATIVE_SSH_PASSPHRASE,
    //   NATIVE_SSH_TOKEN_HTTP; un Match exec las vería), y ${VAR} en un IdentityFile las trata como no definidas.
    // - La entrada de ssh es una tubería que se cierra nada más arrancar (fin de fichero, como /dev/null o NUL): nunca la
    //   heredada, que es el canal MCP de native_ssh en modo stdio. Process de .NET no permite darle NUL sin redirigirla.
    // - Un archivo de configuración que existe y ssh no puede leer (ExigirConfiguracionLegible): ssh se lo salta sin avisar. Un destino
    //   va adonde iría con ssh; una entrada de solo lectura da un error, porque puede ser un alias que lleva a otra máquina.
    // - Lo que cambia por sistema va en ResolutorConfiguracionSsh.<Sistema>.cs, compilado solo para el suyo (NativeSshSistema
    //   en Directory.Build.props): Linux y Windows, los archivos que lee ssh sin -F y si se pueden leer; y Windows, el registro de
    //   ssh a un fichero con -E, y -T, y ssh buscado solo en PATH, nunca en el directorio actual.
    public sealed partial class ResolutorConfiguracionSsh(OpcionesNativeSsh opciones, ILogger<ResolutorConfiguracionSsh> logger) : IResolutorDestino
    {
        private const int MaxCaracteresError = 400;
        private static readonly TimeSpan EsperaLectura = TimeSpan.FromMilliseconds(500);
        private static readonly Lazy<string?> ProgramaSetsid = new(() => OperatingSystem.IsLinux() ? BuscarPrograma("setsid") : null);

        private readonly Lock _candado = new();
        private string[]? _identidadesPorDefecto;
        // Si el programa ssh estaba al arrancar, o se encontró después (ProgramaSsh).
        private volatile bool _isProgramaVisto = BuscarPrograma(opciones.BinarioSsh) is not null;
        private bool _isAvisado;

        // Solo para las pruebas (interno, null en producción y sin nada que lo active): los archivos que se miran sin -F, en lugar de
        // los del usuario que las ejecuta.
        internal string[]? ArchivosPorDefectoPrueba { get; init; }

        // Repetida: una opción de valor único (hostname, user, port) que salió más de una vez (ssh -G las escribe una sola vez).
        private sealed record ConfiguracionLeida(string? Servidor, string? Usuario, string? Puerto, string[] Identidades, string? Salto, string? Repetida);

        public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito)
        {
            DepuracionInterna.Escribir($"destino={destino.Clave} isUsuarioExplicito={isUsuarioExplicito} isPuertoExplicito={isPuertoExplicito} configuracion={opciones.ConfiguracionSsh ?? "(ninguna)"} isProgramaVisto={_isProgramaVisto}");
            if (opciones.ConfiguracionSsh is not { } configuracion)
                return destino;

            string servidor = destino.Servidor;
            if (!IsTextoValido(servidor, isServidor: true) || (isUsuarioExplicito && !IsTextoValido(destino.Usuario, isServidor: false)))
                throw new NativeSshException($"Destino '{(isUsuarioExplicito ? $"{destino.Usuario}@" : "")}{servidor}' no válido para leerlo con la configuración de ssh: el servidor solo admite letras de la a a la z (mayúsculas o minúsculas), números, '.', '_', '-' y ':' (sin empezar por '-'), y el usuario lo mismo con '@' en lugar de ':'. Para un usuario con otros caracteres, ponlo en el User de un alias de la configuración de ssh y usa el alias como destino.");

            if (ProgramaSsh(servidor) is not { } programa)
                return destino;

            ConfiguracionLeida leida = LeerConfiguracion(programa, configuracion, isUsuarioExplicito ? destino.Usuario : null, servidor, isPuertoExplicito ? destino.Puerto : null);
            if (leida.Repetida is not null)
                throw new NativeSshException($"'ssh -G' escribió '{leida.Repetida}' más de una vez al leer la configuración de ssh de '{servidor}' (ssh escribe cada opción una sola vez: ¿un Match exec que deja en segundo plano algo que escribe en su salida?): no se ha conectado. Revisa la configuración de ssh o usa NATIVE_SSH_CONFIG_SSH=none para no usarla.");
            if (leida.Salto is not null)
                throw new NativeSshException($"La configuración de ssh de '{servidor}' usa {leida.Salto}, que native_ssh no admite: no se conecta directamente para no saltarse el salto que pide. Usa una entrada de la configuración sin ProxyJump ni ProxyCommand, o el destino real si se llega a él sin salto.");

            // Sin esconder el dato: un puerto que no es un número de 1 a 65535 (también uno que desborda int) es el error de
            // abajo, con el valor crudo que dio ssh -G.
            bool isPuertoValido = int.TryParse(leida.Puerto, NumberStyles.None, CultureInfo.InvariantCulture, out int puerto) && puerto is > 0 and <= 65535;
            if (leida.Servidor is not { Length: > 0 } real || leida.Usuario is not { Length: > 0 } usuario || !isPuertoValido)
                throw new NativeSshException($"'ssh -G' no devolvió el servidor, el usuario y el puerto de '{servidor}' (hostname '{leida.Servidor}', user '{leida.Usuario}', port '{leida.Puerto}'). Revisa la configuración de ssh o usa NATIVE_SSH_CONFIG_SSH=none para no usarla.");

            string[]? identidades = null;
            if (!opciones.IsRutasIdentidadExplicitas && !IsListaPorDefecto(programa, leida.Identidades, servidor))
                identidades = Expandir(leida.Identidades, servidor, real, usuario, puerto, IsSshDeMsys());

            string? alias = string.Equals(servidor, real, StringComparison.OrdinalIgnoreCase) ? null : servidor;
            DestinoSsh resuelto = DestinoSsh.Resuelto(usuario, real, puerto, identidades, alias);
            logger.DestinoResuelto(servidor, resuelto.Clave, identidades is null ? "claves de native_ssh" : string.Join(", ", identidades));
            return resuelto;
        }

        // Para NATIVE_SSH_SOLO_LECTURA: el HostName al que lleva la entrada (como ssh, con su usuario y su puerto si los lleva),
        // o null si la configuración no la cambia o no se usa configuración. Una entrada que no se puede pasar a ssh (caracteres
        // que un destino tampoco admite con la configuración activa) no es ningún alias: null. ProxyJump y ProxyCommand no
        // importan aquí (es la máquina a la que lleva el alias aunque no se conecte a ella). Lanza NativeSshException si ssh -G
        // falla o no da el HostName, si se salta un archivo de su configuración que no puede leer (ExigirConfiguracionLegible) y si no
        // está el programa ssh, aunque no se haya visto nunca: puede ser un alias que lleva a otra máquina, y comparada tal cual esa
        // máquina quedaba sin proteger (si el alias existía también en el DNS, sin ningún error).
        public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto)
        {
            DepuracionInterna.Escribir($"usuario={usuario ?? "-"} servidor={servidor} puerto={puerto?.ToString(CultureInfo.InvariantCulture) ?? "-"}");
            bool isTextoValido = IsTextoValido(servidor, isServidor: true) && (usuario is null || IsTextoValido(usuario, isServidor: false));
            if (opciones.ConfiguracionSsh is not { } configuracion || !isTextoValido)
                return null;

            string programa = ProgramaSsh(servidor) ?? throw new NativeSshException($"No está el programa '{opciones.BinarioSsh}': no se puede saber si '{servidor}' es un alias de la configuración de ssh ni a qué servidor lleva (para el modo solo lectura). Instala el cliente de OpenSSH o, si no usas la configuración de ssh, NATIVE_SSH_CONFIG_SSH=none. Mientras tanto, ssh_set_readonly con '*' marca todos los destinos sin necesitarlo.");
            string[] archivos = configuracion.Length > 0 ? [configuracion] : ArchivosPorDefectoPrueba ?? ArchivosPorDefecto();
            string[] antes = Array.ConvertAll(archivos, VersionDe);
            ConfiguracionLeida leida = LeerConfiguracion(programa, configuracion, usuario, servidor, puerto);
            ExigirConfiguracionLegible(archivos, antes, servidor);
            return leida.Repetida is not null || leida.Servidor is not { Length: > 0 } real
                ? throw new NativeSshException($"'ssh -G' no devolvió un único HostName de '{servidor}' (para el modo solo lectura).")
                : string.Equals(servidor, real, StringComparison.OrdinalIgnoreCase) ? null : real;
        }

        // ssh no avisa si no puede abrir uno de los archivos que lee sin -F (sin permiso, un enlace roto), ni si es un directorio, tampoco
        // con -F: sigue sin él y sale con 0. Una entrada de solo lectura que era un alias se comparaba entonces con su propio nombre, y si
        // ese nombre estaba también en el DNS, las escrituras a su HostName pasaban sin ningún error. Que un archivo no exista es lo
        // normal. 'antes': la versión de cada archivo antes de 'ssh -G' (VersionDe). Si es otra, no se sabe qué leyó ssh: el archivo a medio
        // guardar o el instante en que no estaba, y lo que ssh_set_readonly lee queda fijado hasta reiniciar. Se mira antes que el motivo,
        // que es para lo que sigue igual al repetir. Lo que no se ve: un Include que falta, que ssh también se salta, y un archivo que se
        // queda a medias (DestinosSoloLectura.ConLosHostNameAnteriores).
        private static void ExigirConfiguracionLegible(string[] archivos, string[] antes, string servidor)
        {
            for (int i = 0; i < archivos.Length; i++)
            {
                string archivo = archivos[i];
                if (VersionDe(archivo) != antes[i])
                    throw new NativeSshException($"'{archivo}' {DestinosSoloLectura.HaCambiado}: no se puede saber si '{servidor}' es un alias de la configuración de ssh ni a qué servidor lleva (para el modo solo lectura). Repite la llamada. {DestinosSoloLectura.SiVuelveAPasar}")
                    {
                        ConfiguracionIlegible = $"'{archivo}' {DestinosSoloLectura.HaCambiado}"
                    };

                if (MotivoIlegible(archivo) is { } motivo)
                    throw new NativeSshException($"'{archivo}' {motivo}: ssh se lo salta sin avisar, y no se puede saber si '{servidor}' es un alias de la configuración de ssh ni a qué servidor lleva (para el modo solo lectura). Hay que arreglar ese archivo o, si no se usa la configuración de ssh, poner NATIVE_SSH_CONFIG_SSH=none.")
                    {
                        ConfiguracionIlegible = $"'{archivo}' {motivo}, y ssh se lo salta sin avisar"
                    };
            }
        }

        // Un texto que cambia si el archivo cambia, aparece o desaparece: solo sirve para compararlo con otro del mismo archivo.
        internal static string VersionDe(string archivo)
        {
            string version = string.Empty;
            VersionDelSistema(archivo, ref version);
            return version;
        }

        // Por qué ssh no puede leer ese archivo, que está: detrás de su nombre en el error. null si puede, o si no está.
        internal static string? MotivoIlegible(string archivo)
        {
            string? motivo = null;
            MotivoIlegibleDelSistema(archivo, ref motivo);
            return motivo;
        }

        // Los archivos que lee ssh sin -F.
        internal static string[] ArchivosPorDefecto()
        {
            string[] archivos = [];
            ArchivosPorDefectoDelSistema(ref archivos);
            return archivos;
        }

        // La ruta del programa ssh, buscada en cada llamada (uno instalado después vale sin reiniciar), o null si no está y native_ssh no
        // lo ha visto nunca: con un aviso en el log, una sola vez. Si ya lo había visto, que falte ahora no quiere decir que no haya
        // configuración, sino que en este momento no se puede leer (una actualización de OpenSSH que borra el archivo antes de poner el
        // nuevo): error sin conectar, y la llamada siguiente vuelve a mirar. Antes, con que faltara en una sola lectura, se daba por no
        // instalado hasta reiniciar: los alias iban tal cual al DNS y una entrada de solo lectura que era un alias dejaba de proteger a
        // su HostName. Solo se decide aquí: lo que viene detrás lee la configuración o lanza.
        private string? ProgramaSsh(string servidor)
        {
            string? programa = BuscarPrograma(opciones.BinarioSsh);
            if (programa is not null)
                _isProgramaVisto = true;
            else if (_isProgramaVisto)
                throw new NativeSshException($"El programa '{opciones.BinarioSsh}' ya no está (¿se está actualizando OpenSSH?): no se puede leer la configuración de ssh de '{servidor}' y no se ha hecho nada. Repite la llamada. Si sigue igual, hay que volver a instalar el cliente de OpenSSH o usar NATIVE_SSH_CONFIG_SSH=none para no usar su configuración.");
            else if (!Interlocked.Exchange(ref _isAvisado, true))
                logger.SshNoEncontrado(opciones.BinarioSsh);
            return programa;
        }

        // ssh -G [-F configuración] [-l usuario] [-p puerto] -- servidor.
        private ConfiguracionLeida LeerConfiguracion(string programa, string configuracion, string? usuario, string servidor, int? puerto)
        {
            using PooledListRef<string> argumentos = new();
            argumentos.Add("-G");
            if (configuracion.Length > 0)
            {
                argumentos.Add("-F");
                argumentos.Add(configuracion);
            }

            if (usuario is not null)
            {
                argumentos.Add("-l");
                argumentos.Add(usuario);
            }

            if (puerto is { } conPuerto)
            {
                argumentos.Add("-p");
                argumentos.Add(conPuerto.ToString(CultureInfo.InvariantCulture));
            }

            argumentos.Add("--");
            argumentos.Add(servidor);
            return Leer(Ejecutar(programa, argumentos.Span, servidor));
        }

        // Letras y números ASCII, '.', '_', '-' (y ':' en el servidor, '@' en el usuario), sin empezar por '-'. Ninguno es
        // especial para sh: el usuario llega también al %r de un 'Match exec' de la configuración.
        private static bool IsTextoValido(string texto, bool isServidor)
        {
            if (texto.Length == 0 || texto[0] == '-')
                return false;

            foreach (char c in texto)
                if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' || (isServidor ? c == ':' : c == '@')))
                    return false;

            return true;
        }

        private static ConfiguracionLeida Leer(string salida)
        {
            DepuracionInterna.Escribir($"salida de ssh -G={salida}");
            string? servidor = null;
            string? usuario = null;
            string? puerto = null;
            string? salto = null;
            string? repetida = null;
            using PooledListRef<string> identidades = new();
            foreach (string linea in salida.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int espacio = linea.IndexOf(' ', StringComparison.Ordinal);
                // Flujo normal: ssh -G escribe «opción valor»; una línea sin valor no es ninguna de las que se leen (la salida
                // entera queda en la traza, arriba).
                if (espacio <= 0)
                    continue;

                string valor = linea[(espacio + 1)..];
                bool isNinguno = string.Equals(valor, "none", StringComparison.OrdinalIgnoreCase);
                switch (linea[..espacio])
                {
                    case "hostname":
                        repetida ??= servidor is null ? null : "hostname";
                        servidor = valor;
                        break;
                    case "user":
                        repetida ??= usuario is null ? null : "user";
                        usuario = valor;
                        break;
                    case "port":
                        repetida ??= puerto is null ? null : "port";
                        puerto = valor;
                        break;
                    case "identityfile":
                        identidades.Add(valor);
                        break;
                    case "proxyjump" when !isNinguno:
                        salto = "ProxyJump";
                        break;
                    case "proxycommand" when !isNinguno:
                        salto ??= "ProxyCommand";
                        break;
                    default:
                        break;
                }
            }

            return new ConfiguracionLeida(servidor, usuario, puerto, identidades.Span.ToArray(), salto, repetida);
        }

        // Las claves por defecto de ssh (las que lista sin ningún IdentityFile), leídas una vez con 'ssh -G -F none'.
        private bool IsListaPorDefecto(string programa, string[] identidades, string servidor)
        {
            string[] porDefecto;
            lock (_candado)
                porDefecto = _identidadesPorDefecto ??= Leer(Ejecutar(programa, ["-G", "-F", "none", "--", servidor], servidor)).Identidades;

            if (identidades.Length != porDefecto.Length)
                return false;

            for (int i = 0; i < identidades.Length; i++)
                if (!string.Equals(identidades[i], porDefecto[i], StringComparison.Ordinal))
                    return false;

            return true;
        }

        // Si el ssh que lee la configuración es de MSYS: sus rutas de unidad ('/c/…') se leen como 'C:\…' (RutaDelSistema).
        internal bool IsSshDeMsys()
        {
            bool isDeMsys = false;
            SshDeMsysDelSistema(opciones.BinarioSsh, ref isDeMsys);
            return isDeMsys;
        }

        // Sin repetidas, en su orden. Se guardan en el destino (DestinoSsh.Identidades): array del tamaño justo.
        private static string[] Expandir(string[] identidades, string alias, string servidor, string usuario, int puerto, bool isSshDeMsys)
        {
            string casa = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            using PooledListRef<string> rutas = new();
            foreach (string identidad in identidades)
            {
                if (!TryExpandir(identidad, casa, alias, servidor, usuario, puerto, isSshDeMsys, out string? ruta, out string? motivo))
                    throw new NativeSshException($"El IdentityFile '{identidad}' de la configuración de ssh de '{alias}' {motivo}. Corrígelo, o define NATIVE_SSH_IDENTIDADES (manda sobre los IdentityFile).");

                if (rutas.IndexOf(ruta) < 0)
                    rutas.Add(ruta);
            }

            return rutas.Span.ToArray();
        }

        internal static bool TryExpandir(string identidad, string casa, string alias, string servidor, string usuario, int puerto, bool isSshDeMsys, [NotNullWhen(true)] out string? ruta, [NotNullWhen(false)] out string? motivo)
        {
            ruta = null;
            StringBuilder texto = new(identidad.Length + casa.Length);
            int i = 0;
            bool isConTilde = identidad.StartsWith('~');
            if (isConTilde && identidad.Length > 1 && identidad[1] != '/')
            {
                motivo = "usa '~usuario', que native_ssh no expande (solo '~' para tu directorio personal)";
                return false;
            }

            if (isConTilde)
            {
                _ = texto.Append(casa);
                i = 1;
            }

            for (; i < identidad.Length; i++)
            {
                char c = identidad[i];
                bool isVariable = c == '$' && i + 1 < identidad.Length && identidad[i + 1] == '{';
                if (c != '%' && !isVariable)
                {
                    _ = texto.Append(c);
                    continue;
                }

                if (isVariable)
                {
                    int cierre = identidad.IndexOf('}', i + 2);
                    string? nombre = cierre < 0 ? null : identidad[(i + 2)..cierre];
                    // Las variables secretas de native_ssh cuentan como no definidas: ssh no las tiene y su valor no debe salir.
                    bool hasNombre = nombre is { Length: > 0 };
                    bool isSecreta = hasNombre && VariablesSecretas.IsSecreta(nombre!);
                    string? valor = hasNombre && !isSecreta ? Environment.GetEnvironmentVariable(nombre!) : null;
                    if (valor is null)
                    {
                        string aclaracion = isSecreta ? " para la configuración de ssh (es un secreto de native_ssh: ssh tampoco la recibe)" : "";
                        motivo = hasNombre ? $"usa la variable de entorno ${{{nombre}}}, que no está definida{aclaracion}" : "tiene un '${' sin cerrar";
                        return false;
                    }

                    _ = texto.Append(valor);
                    i = cierre;
                    continue;
                }

                char token = i + 1 < identidad.Length ? identidad[++i] : '\0';
                string? sustituto = token switch
                {
                    '%' => "%",
                    'd' => casa,
                    'u' => Environment.UserName,
                    'h' => servidor,
                    'r' => usuario,
                    'p' => puerto.ToString(CultureInfo.InvariantCulture),
                    'n' => alias,
                    _ => null
                };
                if (sustituto is null)
                {
                    motivo = token == '\0' ? "termina en un '%' suelto" : $"usa '%{token}', que native_ssh no expande (admite %d, %u, %h, %r, %p, %n, %%, '~' y ${{VARIABLE}})";
                    return false;
                }

                _ = texto.Append(sustituto);
            }

            string expandida = texto.ToString();
            RutaDelSistema(ref expandida, isSshDeMsys);
            if (!Path.IsPathRooted(expandida))
            {
                motivo = $"es una ruta relativa ('{expandida}'): usa una absoluta o que empiece por '~/'";
                return false;
            }

            ruta = expandida;
            motivo = null;
            return true;
        }

        // Lo propio del sistema para el que se compila (sin fichero de ese sistema, nada): las opciones de ssh, delante de las
        // demás, y el fichero adonde ssh escribe sus mensajes en lugar de su salida de errores (registro; null si no hay); los
        // mensajes de ese fichero, detrás de los de la salida de errores; y borrar el fichero.
        static partial void AnadirOpcionesDelSistema(scoped ref PooledListRef<string> argumentos, ref string? registro);

        static partial void LeerRegistroDelSistema(string? registro, ref string errores);

        static partial void BorrarRegistroDelSistema(string? registro);

        // Los archivos que lee ssh sin -F, y por qué no puede leer uno (MotivoIlegible).
        static partial void ArchivosPorDefectoDelSistema(ref string[] archivos);

        static partial void MotivoIlegibleDelSistema(string archivo, ref string? motivo);

        // Sin él (en los demás sistemas), siempre la misma: no se compara nada.
        static partial void VersionDelSistema(string archivo, ref string version);

        // El nombre del programa como lo busca el sistema (en Windows, con .exe si no lleva extensión, como CreateProcess).
        static partial void NombreDelSistema(ref string programa);

        // Una entrada de PATH donde buscar el programa, o null para saltarla.
        static partial void DirectorioDePathDelSistema(ref string? directorio);

        // Lo que lance ssh, en un grupo del sistema que Matar puede matar entero aunque el padre de algo ya no exista (en
        // Windows, un job object); null si no hay. error: el del sistema si se intentó y no se pudo (0 si no).
        static partial void AgruparDelSistema(Process proceso, ref SafeHandle? grupo, ref int error);

        static partial void MatarGrupoDelSistema(SafeHandle? grupo);

        // El grupo del sistema de 'proceso' (null si no hay); si se intentó crear o asignar y no se pudo, queda en el registro
        // (EventId 68) con el error del sistema.
        internal static SafeHandle? Agrupar(Process proceso, string servidor, ILogger logger)
        {
            SafeHandle? grupo = null;
            int error = 0;
            AgruparDelSistema(proceso, ref grupo, ref error);
            if (error != 0)
                logger.GrupoSshNoAsignado(servidor, error);
            return grupo;
        }

        // Si el ssh que lee la configuración es de MSYS (en Windows, el de Git for Windows).
        static partial void SshDeMsysDelSistema(string binario, ref bool isDeMsys);

        // Un IdentityFile ya expandido, como ruta del sistema (en Windows, con el ssh de MSYS, '/c/…' como 'C:\…').
        static partial void RutaDelSistema(ref string ruta, bool isSshDeMsys);

        // La salida de 'programa' (ProgramaSsh). Lanza si no se puede ejecutar, falla o no termina.
        // Las opciones del sistema van delante de 'argumentos', en una lista rentada con try/finally: AnadirOpcionesDelSistema
        // la recibe por ref, y una variable de un 'using' no se puede pasar así.
        private string Ejecutar(string programa, ReadOnlySpan<string> argumentos, string servidor)
        {
            string? registro = null;
            PooledListRef<string> completos = new();
            try
            {
                AnadirOpcionesDelSistema(ref completos, ref registro);
                completos.AddRange(argumentos);
                return Ejecutar(programa, completos.Span, servidor, registro);
            }
            finally
            {
                completos.Dispose();
                BorrarRegistroDelSistema(registro);
            }
        }

        // programa: su ruta, ya buscada; en Windows, CreateProcess buscaría un nombre sin ruta también en el directorio actual.
        private string Ejecutar(string programa, ReadOnlySpan<string> argumentos, string servidor, string? registro)
        {
            string? setsid = ProgramaSetsid.Value;
            bool isGrupoPropio = setsid is not null;
            // ProcessStartInfo pide un IEnumerable<string>: un array de tamaño justo (con setsid, el programa delante).
            string[] argumentosProceso = isGrupoPropio ? [programa, .. argumentos] : argumentos.ToArray();
            ProcessStartInfo inicio = new(setsid ?? programa, argumentosProceso)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            VariablesSecretas.QuitarDe(inicio.Environment);

            Process? proceso;
            try
            {
                proceso = Process.Start(inicio);
            }
            catch (Win32Exception ex)
            {
                DepuracionInterna.Escribir($"no se pudo lanzar '{programa}': {ex.GetType().Name}: {ex.Message}");
                throw new NativeSshException($"No se pudo ejecutar '{opciones.BinarioSsh}' para leer la configuración de ssh de '{servidor}': {ex.Message}", ex);
            }

            using Process ejecucion = proceso ?? throw new NativeSshException($"No se pudo ejecutar '{opciones.BinarioSsh}' para leer la configuración de ssh de '{servidor}'.");
            using SafeHandle? grupoDelSistema = Agrupar(ejecucion, servidor, logger);
            ejecucion.StandardInput.Close();
            Task<string> lectura = Leer(ejecucion.StandardOutput);
            Task<string> errores = Leer(ejecucion.StandardError);
            bool isTerminado = ejecucion.WaitForExit(opciones.TimeoutConfiguracionSsh);
            if (!isTerminado)
                Matar(ejecucion, isGrupoPropio, grupoDelSistema);

            // Un proceso que lanzó ssh (Match exec) puede seguir con la salida abierta: la espera de la lectura tiene plazo, y
            // al vencer se mata su grupo, que cierra la salida (lo que ssh escribió antes de terminar ya está en ella).
            bool isLeido = Task.WaitAll([lectura, errores], EsperaLectura);
            if (!isLeido)
            {
                // Con ssh ya terminado, su pid solo sigue reservado mientras su grupo tenga algún miembro: si ya existe
                // otro proceso con ese pid, el grupo quedó vacío y el número es de otro, al que no se toca.
                Matar(ejecucion, isGrupoPropio && (!isTerminado || !Directory.Exists($"/proc/{ejecucion.Id}")), grupoDelSistema);
                isLeido = Task.WaitAll([lectura, errores], EsperaLectura);
            }

            // Las lecturas que algo retiene se dejan sin esperar (su hilo sigue hasta que lo suelte): si fallan después, con el
            // proceso ya liberado, su fallo se observa (TareasAbandonadas, EventId 17). Antes se dejaban sin más.
            if (!isLeido)
            {
                TareasAbandonadas.Observar(lectura, $"la lectura de la salida de {opciones.BinarioSsh} -G", logger);
                TareasAbandonadas.Observar(errores, $"la lectura de los errores de {opciones.BinarioSsh} -G", logger);
            }

            if (!isTerminado)
                throw new NativeSshException($"'ssh -G' no terminó en {opciones.TimeoutConfiguracionSsh.TotalSeconds:0.#} s al leer la configuración de ssh de '{servidor}' (¿un Match exec o una búsqueda DNS de CanonicalizeHostname que no responde?): no se ha conectado. Revisa la configuración de ssh o usa NATIVE_SSH_CONFIG_SSH=none para no usarla.");
            if (!isLeido)
                throw new NativeSshException($"'ssh -G' terminó al leer la configuración de ssh de '{servidor}', pero algo que lanzó (¿un Match exec que deja un proceso en segundo plano?) mantiene abierta su salida y no se pudo leer entera: no se ha conectado. Revisa la configuración de ssh o usa NATIVE_SSH_CONFIG_SSH=none para no usarla.");

            if (ejecucion.ExitCode != 0)
            {
                string error = errores.Result;
                LeerRegistroDelSistema(registro, ref error);
                error = error.Trim();
                throw new NativeSshException($"'ssh -G' no pudo leer la configuración de ssh de '{servidor}' (código {ejecucion.ExitCode}): {(error.Length > MaxCaracteresError ? error[..CorteUtf16.SinPartirPar(error, MaxCaracteresError)] + "…" : error)}");
            }

            return lectura.Result;
        }

        // Cada salida se lee en un hilo propio, no en el grupo de hilos: quien llama espera bloqueado (WaitForExit y WaitAll),
        // y con ReadToEndAsync la lectura dependía de que el grupo le diera turno. En Windows las tuberías de Process son
        // síncronas y cada lectura es un trabajo del grupo; en una suite cargada, la de un ssh ya terminado no se hacía hasta
        // que el hilo que esperaba (del grupo) dejaba de esperar, y la resolución fallaba con «no se pudo leer entera» aunque
        // nada retuviera la salida. Con el grupo ocupado pasa lo mismo en Linux. Si algo que lanzó ssh retiene la salida más
        // allá de Matar, el hilo sigue bloqueado hasta que la cierre (antes, en Windows, era un hilo del grupo).
        private static Task<string> Leer(StreamReader lector) =>
            Task.Factory.StartNew(lector.ReadToEnd, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        // Como execvp: una ruta (con un separador de directorios) se usa tal cual; si no, el primer fichero ejecutable con ese
        // nombre en PATH. Lo propio del sistema (en Windows, la extensión .exe y las entradas de PATH que no son absolutas) en
        // NombreDelSistema y DirectorioDePathDelSistema.
        private static string? BuscarPrograma(string programa)
        {
            NombreDelSistema(ref programa);
            if (programa.Contains(Path.DirectorySeparatorChar) || programa.Contains(Path.AltDirectorySeparatorChar))
                return IsEjecutable(programa) ? programa : null;

            foreach (string entrada in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string? directorio = entrada;
                DirectorioDePathDelSistema(ref directorio);
                if (directorio is null)
                    continue;

                string ruta = Path.Combine(directorio, programa);
                if (IsEjecutable(ruta))
                    return ruta;
            }

            return null;
        }

        private static bool IsEjecutable(string ruta)
        {
            const UnixFileMode Ejecucion = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            try
            {
                return File.Exists(ruta) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(ruta) & Ejecucion) != 0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Flujo normal: un candidato de PATH que no se puede mirar no es ejecutable para nosotros; se sigue buscando.
                DepuracionInterna.Escribir($"no se pudo mirar '{ruta}': {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        // isGrupoPropio: ssh se lanzó con setsid y es el líder de su grupo (su pid es el del grupo): se mata el grupo entero,
        // también lo que ya quedó huérfano al terminar ssh. Después, el árbol (lo que siga colgando de ssh si salió del grupo).
        private static void Matar(Process proceso, bool isGrupoPropio, SafeHandle? grupoDelSistema)
        {
            if (isGrupoPropio && OperatingSystem.IsLinux())
                _ = InteropLinux.MatarGrupo(proceso.Id);

            MatarGrupoDelSistema(grupoDelSistema);

            try
            {
                proceso.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                // Flujo normal: ya había terminado.
                DepuracionInterna.Escribir($"ssh -G ya había terminado al matarlo: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
