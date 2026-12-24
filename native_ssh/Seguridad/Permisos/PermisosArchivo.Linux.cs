using System.Diagnostics;
using System.Globalization;
using System.Text;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using NativeSsh.Comun;
using NativeSsh.Sistema;

// Este archivo solo se compila para su sistema (NativeSshSistema, Directory.Build.props).
#pragma warning disable CA1416

namespace NativeSsh.Seguridad.Permisos
{
    // Lo de Linux: los permisos del archivo al que lleva la ruta (statx siguiendo los enlaces, como el stat de OpenSSH).
    //
    // Excepción de WSL2 (SEC, punto 4): en un montaje del disco de Windows (9p de drvfs, o drvfs), lo que protege el archivo
    // frente a los demás usuarios de Windows son sus ACL, también con la opción 'metadata' (los permisos de Linux que guarda
    // valen dentro de WSL, pero no cambian la ACL: medido en la VM, una clave 0600 con lectura para Usuarios en la ACL). Ahí se
    // comprueba SIEMPRE la ACL y, con 'metadata', además los permisos de Linux (sin ella son ficticios: todo se ve 0777):
    // - se detecta por el sistema de archivos, no por la ruta: tiene que ser WSL ('microsoft' en /proc/version o la
    //   interoperabilidad de WSL) y el montaje del archivo (por su identificador de statx, en /proc/self/mountinfo) tiene
    //   que ser de Windows. Un /mnt/x normal en otro Linux no cuenta;
    // - las ACL se leen con 'wslpath -w' y Get-Acl de PowerShell por la interoperabilidad, comparando SID; lo leído
    //   (aceptada o rechazada) se guarda con la firma de statx del archivo (montaje, inodo, ctime, mtime y tamaño) y vale
    //   mientras no cambie: las conexiones siguientes no lo pagan y una ACL arreglada (o un archivo sustituido) se vuelve a
    //   mirar sin reiniciar. Refrescar lo olvida todo. Un error no se guarda;
    // - una clave que puede leer otro se rechaza, y también si la ACL no se puede comprobar (interoperabilidad desactivada,
    //   sin powershell.exe, PowerShell falla): fallo cerrado, con por qué y qué hacer. Del known_hosts, solo avisos;
    // - ssh_status dice, mientras se usen (una clave rechazada no), que la protección depende de las ACL de Windows, y del
    //   known_hosts, si no se han podido comprobar.
    // Lo que se mira del sistema (si es WSL, el montaje y la ACL) se puede sustituir para las pruebas (las propiedades init).
    public sealed partial class PermisosArchivo
    {
        private const int PermisosAjenos = 0x3F; // 0077
        private const int EscrituraAjena = 0x12; // 0022
        private const string Sistema = "S-1-5-18";
        private const string Administradores = "S-1-5-32-544";

        // Lo mismo que AclPropia.DerechosEscritura (FileSystemRights de Windows), en número.
        internal const int DerechosEscritura = 0x2 | 0x4 | 0x10 | 0x100 | 0x10000 | 0x40000 | 0x80000 | 0x40000000 | 0x10000000;

        private static readonly TimeSpan PlazoWslpath = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan PlazoPowerShell = TimeSpan.FromSeconds(30);

        private readonly Lock _candadoAcl = new();
        private readonly Dictionary<string, AclLeida> _acl = new(StringComparer.Ordinal);

        // Una ACL leída bien (aceptada o rechazada) y la firma que tenía el archivo antes de leerla.
        private readonly record struct AclLeida(InteropLinux.Firma Firma, AclWindows Acl, long Leida);

        // El usuario que ejecuta native_ssh (las pruebas ponen otro).
        internal uint UsuarioEfectivo { get; init; } = InteropLinux.UsuarioEfectivo();

        // Si la máquina es WSL (se mira una vez, al crearse).
        internal bool IsWsl { get; init; } = DetectarWsl();

        // El montaje en que está el archivo (null si no se sabe).
        internal Func<string, InfoMontaje?> LeerMontaje { get; init; } = LeerMontajeDelSistema;

        // La ACL de Windows del archivo (por la interoperabilidad de WSL), o por qué no se pudo leer.
        internal Func<string, CancellationToken, AclWindows> LeerAcl { get; init; } = LeerAclPorInterop;

        // El reloj de la caducidad de los errores guardados del known_hosts (las pruebas ponen el suyo).
        internal TimeProvider Reloj { get; init; } = TimeProvider.System;

        // Lo que se guarda un error de la ACL de un known_hosts (solo para su aviso; el de una clave no se guarda nunca): sin
        // interoperabilidad o con un PowerShell que no responde, cada conexión y cada ssh_status volvían a pagarlo.
        internal static readonly TimeSpan CaducidadErrorKnownHosts = TimeSpan.FromSeconds(60);

        private partial string? DescribirClaveAbiertaDelSistema(string ruta, CancellationToken token)
        {
            // El aviso de ssh_status de que está en el disco de Windows dura lo que dura su causa: si el archivo ya no existe o ya
            // no está ahí (lo que el propio aviso recomienda), se quita. Antes se quedaba para siempre.
            if (!InteropLinux.TryLeerEstadoRuta(ruta, out InteropLinux.Estado estado, out _, isSeguirEnlace: true))
            {
                OlvidarAvisosDelSistemaDe(ruta);
                return null;
            }

            InfoMontaje? montaje = MontajeWindows(ruta);
            string? motivo = (montaje is null || montaje.Value.HasMetadata) && (estado.Modo & PermisosAjenos) != 0 ? MotivoModoAbierto(ruta, estado.Modo) : null;
            if (montaje is not { } windows)
            {
                OlvidarAvisosDelSistemaDe(ruta);
                return motivo;
            }

            if (motivo is null)
            {
                AclWindows acl = AclGuardada(ruta, isKnownHosts: false, token);
                motivo = acl.Error is { } error
                    ? $"está en el disco de Windows ({DescribirMontaje(windows)}) y no se ha podido comprobar su ACL de Windows ({error}). native_ssh no usa una clave del disco de Windows sin saber quién más puede leerla (lo vuelve a intentar en cada conexión): díselo al usuario, que puede copiarla dentro de WSL (p. ej. a ~/.ssh) con chmod 600, o hacer que funcione la interoperabilidad de WSL con powershell.exe, con la que se lee la ACL."
                    : acl.BuscarAjeno(null) is { } ajeno
                    ? $"está en el disco de Windows ({DescribirMontaje(windows)}) y su ACL de Windows {AclWindows.Describir(ajeno)}: otros usuarios podrían leerla. native_ssh no la usa ni le cambia los permisos: díselo al usuario, que puede quitar ese permiso en Windows (p. ej. {OrdenIcacls(acl.RutaWindows!, acl.Usuario!, ajeno.Sid, ajeno.IsDueno)}, con el SID y no el nombre) o copiar la clave dentro de WSL con chmod 600."
                    : null;
            }

            // El aviso de ssh_status, solo de una clave que se usa.
            _ = Avisos.Poner("wsl " + ruta, motivo is null ? AvisoWsl($"la clave {ruta}", windows, null) : null);
            return motivo;
        }

        private partial string? DescribirKnownHostsAbiertoDelSistema(string ruta, CancellationToken token)
        {
            // Como el de una clave: el aviso del disco de Windows se quita si el archivo ya no está ahí.
            if (!InteropLinux.TryLeerEstadoRuta(ruta, out InteropLinux.Estado estado, out _, isSeguirEnlace: true))
            {
                OlvidarAvisosDelSistemaDe(ruta);
                return null;
            }

            // De Linux (fuera del disco de Windows o con 'metadata'): el dueño, que lo puede modificar aunque sea 0644, tiene que
            // ser el usuario o root (como pide OpenSSH a sus archivos), y nadie más puede tener permiso de escritura.
            InfoMontaje? montaje = MontajeWindows(ruta);
            bool isPermisosLinux = montaje is null || montaje.Value.HasMetadata;
            string? avisoLinux = isPermisosLinux && estado.Dueno != UsuarioEfectivo && estado.Dueno != 0
                ? AvisoKnownHosts(ruta, $"es del usuario con uid {estado.Dueno}, que no es el que ejecuta native_ssh ni root", "se corrige con un known_hosts propio (cópialo, y el nuevo con chmod 600)")
                : isPermisosLinux && (estado.Modo & EscrituraAjena) != 0
                ? AvisoKnownHosts(ruta, $"permisos {Octal(estado.Modo)}", "con chmod 600 se corrige")
                : null;
            if (montaje is not { } windows)
            {
                OlvidarAvisosDelSistemaDe(ruta);
                return avisoLinux;
            }

            AclWindows acl = AclGuardada(ruta, isKnownHosts: true, token);
            _ = Avisos.Poner("wsl " + ruta, AvisoWsl($"el known_hosts {ruta}", windows, acl.Error));
            return avisoLinux ?? (acl.Error is null && acl.BuscarAjeno(DerechosEscritura) is { } ajeno
                ? AvisoKnownHosts(ruta, $"está en el disco de Windows y su ACL {AclWindows.Describir(ajeno)}", $"se corrige quitando ese permiso en Windows (p. ej. {OrdenIcacls(acl.RutaWindows!, acl.Usuario!, ajeno.Sid, ajeno.IsDueno)})")
                : null);
        }

        // Las lecturas de la salida y de los errores de un proceso de TryEjecutar que se dejan sin esperar (al cortarlo o al salir la
        // cancelación): si fallan después (el proceso ya se liberó), su fallo se observa.
        private static void ObservarLecturas(Task<string> lectura, Task<string> errores, string programa)
        {
            TareasAbandonadas.Observar(lectura, $"la lectura de la salida de {programa}", null);
            TareasAbandonadas.Observar(errores, $"la lectura de los errores de {programa}", null);
        }

        partial void OlvidarAvisosDelSistemaDe(string ruta) => _ = Avisos.Poner("wsl " + ruta, null);

        partial void RefrescarDelSistema()
        {
            lock (_candadoAcl)
                _acl.Clear();
        }

        // El montaje, si el archivo está en el disco de Windows (con 'metadata' o sin ella) y la máquina es WSL; si no, null.
        private InfoMontaje? MontajeWindows(string ruta) =>
            IsWsl && LeerMontaje(ruta) is { IsWindows: true } montaje ? montaje : null;

        private static string DescribirMontaje(InfoMontaje montaje) => montaje.HasMetadata
            ? $"WSL2, montaje {montaje.Tipo} con la opción metadata: los permisos de Linux valen dentro de WSL, pero desde Windows cuenta la ACL"
            : $"WSL2, montaje {montaje.Tipo} sin la opción metadata: los permisos de Linux no se aplican";

        // La ACL guardada si el archivo no ha cambiado (misma firma de statx); si no, se lee. Se guarda una ACL leída bien,
        // aceptada o rechazada, y con la firma tomada ANTES de leerla: si el archivo cambia mientras tanto, la siguiente vez ya
        // no coincide. Una lectura cancelada no es un error y no se guarda (sale la cancelación: TryEjecutar). Un error (un fallo
        // pasajero de PowerShell, sin interoperabilidad, o el plazo de PowerShell vencido) se guarda solo
        // para el aviso de un known_hosts y CaducidadErrorKnownHosts; para una clave, nunca (la siguiente conexión lo vuelve a
        // intentar). Sin firma (un núcleo sin STATX_MNT_ID), no se guarda.
        private AclWindows AclGuardada(string ruta, bool isKnownHosts, CancellationToken token)
        {
            bool hasFirma = InteropLinux.TryLeerFirma(ruta, out InteropLinux.Firma firma);
            if (hasFirma)
                lock (_candadoAcl)
                    if (_acl.TryGetValue(ruta, out AclLeida guardada) && guardada.Firma == firma
                        && (guardada.Acl.Error is null || (isKnownHosts && Reloj.GetElapsedTime(guardada.Leida) < CaducidadErrorKnownHosts)))
                        return guardada.Acl;

            // Fuera del candado: PowerShell tarda (un segundo o más). Dos a la vez la leen dos veces; se queda la última.
            AclWindows leida = LeerAcl(ruta, token);
            lock (_candadoAcl)
                if (hasFirma && (leida.Error is null || isKnownHosts))
                    _acl[ruta] = new AclLeida(firma, leida, Reloj.GetTimestamp());
                else
                    _ = _acl.Remove(ruta);

            return leida;
        }

        // que: «la clave <ruta>» o «el known_hosts <ruta>».
        private static string AvisoWsl(string que, InfoMontaje montaje, string? error) =>
            $"Máquina WSL2: {que} está en el disco de Windows ({DescribirMontaje(montaje)}): la protección depende de las ACL de Windows{(error is null ? string.Empty : $", y no se han podido comprobar ({error}): native_ssh lo sigue usando sin verificar")}.";

        internal static bool DetectarWsl()
        {
            try
            {
                return File.ReadAllText("/proc/version").Contains("microsoft", StringComparison.OrdinalIgnoreCase)
                    || File.Exists("/proc/sys/fs/binfmt_misc/WSLInterop") || File.Exists("/proc/sys/fs/binfmt_misc/WSLInterop-late");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Flujo normal: sin /proc/version legible, Linux sin WSL.
                DepuracionInterna.Escribir($"no se pudo leer /proc/version; no es WSL: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        internal static InfoMontaje? LeerMontajeDelSistema(string ruta)
        {
            try
            {
                return InteropLinux.TryLeerIdMontaje(ruta, out ulong id) ? InterpretarMountinfo(File.ReadAllText("/proc/self/mountinfo"), id) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Flujo normal: sin /proc/self/mountinfo no se sabe el montaje y se trata como uno de Linux.
                DepuracionInterna.Escribir($"no se pudo leer el montaje de {ruta}; no es del disco de Windows: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        // La línea del montaje 'id' de /proc/self/mountinfo: «id padre mayor:menor raíz punto opciones [opcionales…] - tipo
        // origen superopciones». De Windows: tipo drvfs, o 9p con aname=drvfs (WSL2). 'metadata' puede ir en las opciones o en
        // las superopciones, separada por ',' o, dentro del aname de 9p, por ';'.
        internal static InfoMontaje? InterpretarMountinfo(string mountinfo, ulong id)
        {
            string prefijo = id.ToString(CultureInfo.InvariantCulture) + " ";
            foreach (string linea in mountinfo.Split('\n'))
            {
                if (!linea.StartsWith(prefijo, StringComparison.Ordinal))
                    continue;

                int separador = linea.IndexOf(" - ", StringComparison.Ordinal);
                if (separador < 0)
                    return null;

                string[] antes = linea[..separador].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string[] despues = linea[(separador + 3)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (antes.Length < 6 || despues.Length < 1)
                    return null;

                string tipo = despues[0];
                string superopciones = despues.Length > 2 ? despues[2] : string.Empty;
                bool isWindows = tipo == "drvfs" || (tipo == "9p" && HasOpcion(superopciones, "aname=drvfs"));
                bool hasMetadata = HasOpcion(antes[5], "metadata") || HasOpcion(superopciones, "metadata");
                return new InfoMontaje(tipo, isWindows, hasMetadata);
            }

            return null;
        }

        private static bool HasOpcion(string opciones, string opcion)
        {
            foreach (string trozo in opciones.Split([',', ';']))
                if (trozo == opcion)
                    return true;
            return false;
        }

        // wslpath -w y PowerShell: el SID del usuario de Windows, el del dueño y cada entrada (permitir o denegar, SID y
        // derechos), una por línea y en ASCII. De la salida de wslpath solo se quita el salto final (un nombre puede acabar en
        // espacio).
        private static AclWindows LeerAclPorInterop(string ruta, CancellationToken token)
        {
            if (!TryEjecutar("wslpath", ArgumentosWslpath(ruta), PlazoWslpath, token, out string salidaWslpath, out string? errorWslpath))
                return AclWindows.ConError($"wslpath: {errorWslpath}");

            string rutaWindows = salidaWslpath.TrimEnd('\n', '\r');
            string codificado = Convert.ToBase64String(Encoding.Unicode.GetBytes(ScriptAcl(rutaWindows)));
            return TryEjecutar("powershell.exe", ["-NoProfile", "-NonInteractive", "-EncodedCommand", codificado], PlazoPowerShell, token, out string salida, out string? error, isCitarErrores: false)
                ? AclWindows.Interpretar(salida, rutaWindows)
                : AclWindows.ConError($"PowerShell (powershell.exe por la interoperabilidad de WSL): {error}");
        }

        // La ruta absoluta (empieza por '/') y detrás de '--' (medido en WSL2: wslpath lo admite, y con él '-x' es una ruta):
        // nunca se puede tomar por una opción.
        internal static string[] ArgumentosWslpath(string ruta) => ["-w", "--", Path.GetFullPath(ruta)];

        // El script de PowerShell (va entero en -EncodedCommand: no pasa por ningún shell ni por la línea de órdenes de
        // Windows). La ruta NUNCA va como texto dentro de él: PowerShell cierra un literal entre comillas simples también con
        // las comillas tipográficas (‘ ’ ‚ ‛), que no se doblaban, y un nombre de archivo con ellas inyectaba órdenes (medido en
        // la VM con «x’ $(mkdir nsinyectado) ’.key»). Va en Base64 de UTF-16LE, cuyo alfabeto ([A-Za-z0-9+/=]) no puede
        // cerrar el literal, y PowerShell la decodifica: la cadena es la misma, unidad a unidad, que dio wslpath. Una variable
        // de entorno no sirve: de WSL a powershell.exe no pasa salvo que vaya en WSLENV.
        internal static string ScriptAcl(string rutaWindows) =>
            "$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';"
            + "$p=[System.Text.Encoding]::Unicode.GetString([System.Convert]::FromBase64String('" + Convert.ToBase64String(Encoding.Unicode.GetBytes(rutaWindows)) + "'));"
            + "$a=Get-Acl -LiteralPath $p;"
            + "'U '+[System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value;"
            + "'O '+$a.GetOwner([System.Security.Principal.SecurityIdentifier]).Value;"
            + "foreach($r in $a.GetAccessRules($true,$true,[System.Security.Principal.SecurityIdentifier])){'R '+[int]$r.AccessControlType+' '+$r.IdentityReference.Value+' '+[int]$r.FileSystemRights}";

        // isCitarErrores: el error lleva el principio de stderr (wslpath); el de PowerShell no, que es CLIXML ilegible (va a la
        // traza interna).
        // Sin shell, sin las variables secretas, con plazo y atendiendo al token (la conexión o la llamada que lo espera): al
        // vencer o cancelarse, se mata con sus hijos. Cancelado, sale la cancelación y no un error: el de un known_hosts se
        // guardaba (CaducidadErrorKnownHosts) y avisaba un minuto de que su ACL no se pudo comprobar, y el de una clave la
        // descartaba, en una conexión o una llamada que solo se había cancelado.
        // Solo para las pruebas (interno, nulo en producción y sin nada que lo active): el proceso de TryEjecutar ya salió y aún
        // no se ha mirado su código, con sus argumentos (para que cada prueba reconozca el suyo).
        internal static event Action<string[]>? OnProcesoTerminadoPruebaEvent;

        internal static bool TryEjecutar(string programa, string[] argumentos, TimeSpan plazo, CancellationToken token, out string salida, out string? error, bool isCitarErrores = true)
        {
            token.ThrowIfCancellationRequested();
            salida = string.Empty;
            ProcessStartInfo inicio = new(programa, argumentos)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            VariablesSecretas.QuitarDe(inicio.Environment);
            try
            {
                using Process proceso = Process.Start(inicio)!;
                proceso.StandardInput.Close();
                Task<string> lectura = proceso.StandardOutput.ReadToEndAsync(CancellationToken.None);
                Task<string> errores = proceso.StandardError.ReadToEndAsync(CancellationToken.None);
                using CancellationTokenSource limite = CancellationTokenSource.CreateLinkedTokenSource(token);
                limite.CancelAfter(plazo);
                try
                {
                    proceso.WaitForExitAsync(limite.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException ex)
                {
                    proceso.Kill(entireProcessTree: true);
                    ObservarLecturas(lectura, errores, programa);
                    if (token.IsCancellationRequested)
                    {
                        DepuracionInterna.Escribir($"{programa}: se canceló la espera (la conexión o la llamada que lo esperaba terminó)");
                        throw new OperationCanceledException($"Se canceló la espera de {programa}.", ex, token);
                    }

                    error = $"no respondió en {plazo.TotalSeconds:0} s";
                    DepuracionInterna.Escribir($"{programa}: {error}");
                    return false;
                }

                OnProcesoTerminadoPruebaEvent?.Invoke(argumentos);
                // Salió con un error cuando quien lo esperaba ya se había cancelado (la salida y la cancelación a la vez): sale la
                // cancelación, no un error de la ACL, como si la espera se hubiera cortado (el de un known_hosts se guardaba un
                // minuto y el de una clave la descartaba).
                if (proceso.ExitCode != 0 && token.IsCancellationRequested)
                {
                    DepuracionInterna.Escribir($"{programa} terminó con el código {proceso.ExitCode} y la espera ya se había cancelado");
                    ObservarLecturas(lectura, errores, programa);
                    throw new OperationCanceledException($"Se canceló la espera de {programa}.", token);
                }

                salida = lectura.GetAwaiter().GetResult();
                string mensaje = errores.GetAwaiter().GetResult().Trim();
                if (proceso.ExitCode != 0)
                    DepuracionInterna.Escribir($"{programa} terminó con el código {proceso.ExitCode}; stderr: {mensaje}");
                error = proceso.ExitCode == 0 ? null : $"terminó con el código {proceso.ExitCode}{(isCitarErrores && mensaje.Length > 0 ? $": {(mensaje.Length > 200 ? mensaje[..CorteUtf16.SinPartirPar(mensaje, 200)] : mensaje)}" : string.Empty)}";
                return proceso.ExitCode == 0;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // El error lo devuelve a quien llama, que lo dice.
                DepuracionInterna.Escribir($"{programa} no se pudo ejecutar: {ex.GetType().Name}: {ex.Message}");
                error = $"no se pudo ejecutar ({ex.Message})";
                return false;
            }
        }

        // Tipo del montaje, si es del disco de Windows (drvfs) y si tiene 'metadata'.
        internal readonly record struct InfoMontaje(string Tipo, bool IsWindows, bool HasMetadata);

        internal readonly record struct ReglaAclWindows(bool IsPermitir, string Sid, int Derechos);

        // La ACL de Windows de un archivo: el SID del usuario de Windows que la leyó, el del dueño y sus entradas; o Error.
        internal sealed record AclWindows(string? Usuario, string? Dueno, ReglaAclWindows[] Reglas, string? RutaWindows, string? Error)
        {
            public static AclWindows ConError(string error) => new(null, null, [], null, error);

            // Las líneas «U sid», «O sid» y «R tipo sid derechos» (tipo 0 permitir, 1 denegar). Sin U u O, un error. Una regla
            // que no se entiende (otro número de campos, un tipo que no es 0 ni 1, o unos derechos que no son un entero de 32
            // bits, como los escribe PowerShell con [int]) también: saltarla perdería un acceso ajeno y la clave se usaría
            // (fallo abierto). Cualquier otra línea (otro primer campo, también 'r', con tabuladores, un espacio duro o un BOM, o
            // una «U»/«O» con otro número de campos, o una «U»/«O» repetida) también es un error: el script solo escribe esas
            // tres, una «U» y una «O», y una regla escrita de otra forma no se puede saltar. Formato exacto: líneas con LF o CRLF
            // (solo se quita ese '\r') y campos separados por un espacio; un blanco de más en los extremos (también de Unicode)
            // es un error. Las líneas vacías se saltan. Un SID es exactamente como lo da SecurityIdentifier.Value (IsSid).
            public static AclWindows Interpretar(string salida, string rutaWindows)
            {
                DepuracionInterna.Escribir($"ACL de {rutaWindows}: '{salida}'");
                string? usuario = null;
                string? dueno = null;
                using PooledListRef<ReglaAclWindows> reglas = new();
                foreach (string entrada in salida.Split('\n'))
                {
                    string linea = entrada.EndsWith('\r') ? entrada[..^1] : entrada;
                    if (linea.Length == 0)
                        continue;

                    string[] campos = linea.Split(' ');
                    // Una sola de cada: quedarse con la última dejaría decidir el usuario o el dueño a una línea inesperada.
                    if (campos is ["U", var sidUsuario] && IsSid(sidUsuario))
                    {
                        if (usuario is not null)
                            return ConError($"PowerShell devolvió el usuario más de una vez: «{linea}»");
                        usuario = sidUsuario;
                    }
                    else if (campos is ["O", var sidDueno] && IsSid(sidDueno))
                    {
                        if (dueno is not null)
                            return ConError($"PowerShell devolvió el dueño más de una vez: «{linea}»");
                        dueno = sidDueno;
                    }
                    else if (campos is ["R", ..])
                    {
                        // Una regla que no se entiende no se salta: podría dar permisos a otro y no se miraría (fallo abierto).
                        if (campos is not ["R", "0" or "1", var sid, var derechos] || !IsSid(sid) || LeerDerechos(derechos) is not { } valor)
                            return ConError($"PowerShell devolvió una regla de la ACL que no se entiende: «{linea}»");
                        reglas.Add(new ReglaAclWindows(campos[1] == "0", sid, valor));
                    }
                    else
                        return ConError($"PowerShell devolvió una línea que no es de la ACL (se esperaba «U sid», «O sid» o «R tipo sid derechos»): «{linea}»");
                }

                return usuario is null || dueno is null
                    ? ConError("PowerShell no devolvió el usuario y el dueño")
                    : new AclWindows(usuario, dueno, reglas.Span.ToArray(), rutaWindows, null);
            }

            // 'S-1-' y números de cifras ASCII separados por un '-', sin ceros a la izquierda (SecurityIdentifier.Value): un
            // blanco, un '\r', un '05' o cualquier otra cosa pegada al SID no lo es. Una autoridad de 2^32 o más, que Value
            // escribe en hexadecimal ('0x…'), tampoco: no la emite ningún SID de Windows y, si apareciera, la ACL se rechaza.
            private static bool IsSid(string texto)
            {
                if (!texto.StartsWith("S-1-", StringComparison.Ordinal))
                    return false;

                int cifras = 0;
                bool isCeroDelante = false;
                foreach (char c in texto.AsSpan(4))
                    if (char.IsAsciiDigit(c))
                    {
                        if (isCeroDelante)
                            return false;
                        isCeroDelante = cifras == 0 && c == '0';
                        cifras++;
                    }
                    else if (c == '-' && cifras > 0)
                    {
                        cifras = 0;
                        isCeroDelante = false;
                    }
                    else
                        return false;
                return cifras > 0;
            }

            // Los derechos de una regla tal como los da '[int]' de PowerShell (con signo: GENERIC_READ es -2147483648), sin TryParse:
            // solo un '-' opcional y cifras, leídos como long; null si no es eso o no cabe en int.
            private static int? LeerDerechos(string texto)
            {
                ReadOnlySpan<char> cifras = texto.StartsWith('-') ? texto.AsSpan(1) : texto;
                if (cifras.Length is 0 or > 10)
                {
                    DepuracionInterna.Escribir($"derechos sin cifras o con más de 10: '{texto}'");
                    return null;
                }
                foreach (char c in cifras)
                    if (!char.IsAsciiDigit(c))
                    {
                        DepuracionInterna.Escribir($"derechos que no son un entero: '{texto}'");
                        return null;
                    }
                long valor = long.Parse(texto, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                return valor is < int.MinValue or > int.MaxValue ? null : (int)valor;
            }

            // null si solo tienen acceso el usuario, SYSTEM y Administradores (y el dueño es uno de ellos); si no, qué sobra.
            // derechos: solo cuentan las entradas con alguno de ellos (null: cualquiera).
            public string? DescribirAjeno(int? derechos) => BuscarAjeno(derechos) is { } ajeno ? Describir(ajeno) : null;

            // Lo primero que sobra: el dueño o una entrada que da permisos (con alguno de 'derechos') a otro SID.
            public (string Sid, bool IsDueno)? BuscarAjeno(int? derechos)
            {
                if (!IsPropio(Dueno))
                    return (Dueno ?? "?", true);

                foreach (ReglaAclWindows regla in Reglas)
                    if (regla.IsPermitir && !IsPropio(regla.Sid) && (derechos is not { } mascara || (regla.Derechos & mascara) != 0))
                        return (regla.Sid, false);

                return null;
            }

            public static string Describir((string Sid, bool IsDueno) ajeno) => ajeno.IsDueno
                ? $"es de {ajeno.Sid}, que no es el usuario, SYSTEM ni Administradores"
                : $"da permisos a {ajeno.Sid}, que no es el usuario, SYSTEM ni Administradores";

            // OWNER RIGHTS (S-1-3-4) es el dueño, que DescribirAjeno ya ha comprobado que es uno de los tres.
            private bool IsPropio(string? sid) => sid == Usuario || sid == Sistema || sid == Administradores || sid == "S-1-3-4";
        }
    }
}
