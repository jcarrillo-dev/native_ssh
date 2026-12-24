using NativeSsh.Seguridad;
using NativeSsh.Seguridad.Bandeja;

namespace NativeSsh.Configuracion
{
    public sealed record OpcionesNativeSsh
    {
        public string UsuarioPorDefecto { get; init; } = Environment.UserName;
        public string DirectorioSsh { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        public string[] RutasIdentidad { get; init; } = [];

        // Los known_hosts que se leen: known_hosts y known_hosts2 de DirectorioSsh.
        public string[] RutasKnownHosts => [Path.Combine(DirectorioSsh, "known_hosts"), Path.Combine(DirectorioSsh, "known_hosts2")];

        // NATIVE_SSH_IDENTIDADES definida: sus claves mandan sobre los IdentityFile de la configuración de ssh.
        public bool IsRutasIdentidadExplicitas { get; init; }

        // Configuración de ssh con la que se resuelven los destinos (ssh -G, ResolutorConfiguracionSsh). null: no se usa (el
        // destino se toma tal cual; lo que hacen las pruebas y NATIVE_SSH_CONFIG_SSH=none); "": la de ssh por defecto
        // (~/.ssh/config y /etc/ssh/ssh_config); otra: ese fichero (ssh -F, que no lee /etc/ssh/ssh_config).
        public string? ConfiguracionSsh { get; init; }
        public string BinarioSsh { get; init; } = "ssh";
        public TimeSpan TimeoutConfiguracionSsh { get; init; } = TimeSpan.FromSeconds(5);
        public string? Contrasena { get; init; }
        public string? Passphrase { get; init; }
        public string? FicheroPassphrase { get; init; }
        public int MaxBytesSalidaPorPeticion { get; init; } = 1024 * 1024;
        public int MaxBytesPorRespuesta { get; init; } = 64 * 1024;
        public int MaxPeticionesRetenidas { get; init; } = 64;
        public TimeSpan RetencionPeticionesFinalizadas { get; init; } = TimeSpan.FromMinutes(30);
        public TimeSpan IntervaloKeepAlive { get; init; } = TimeSpan.FromSeconds(30);
        public TimeSpan TimeoutConexion { get; init; } = TimeSpan.FromSeconds(15);
        public TimeSpan TimeoutInicializacionShell { get; init; } = TimeSpan.FromSeconds(15);
        // Lo que se espera, desde que se interrumpe un comando, a que el shell vuelva a su prompt antes de cerrar su canal
        // (SesionShell.InterrumpirAsync): 5 s, por el pam_faildelay de CentOS Stream 10 y RHEL 10, que retiene de 1 a 3 s a un 'sudo'
        // interrumpido mientras pide la contraseña. Con el shell ya en su prompt, hasta 1,5 s más para su respuesta.
        public TimeSpan EsperaTrasCtrlC { get; init; } = TimeSpan.FromSeconds(5);
        public int MaxConexionesPorVentana { get; init; } = 4;

        // guardarSalida (SalidaGuardada): el directorio base en el servidor es este prefijo + '-<usuario>'. Fijo en producción
        // (no hay variable de entorno); las pruebas lo cambian para no compartir el /tmp/native_ssh-<usuario> de la máquina.
        public string PrefijoGuardado { get; init; } = "/tmp/native_ssh";

        // guardarSalida: como mucho tantos shells de una sesión (el actual y los que se reabrieron solos tras un plazo, una
        // cancelación o una caída) con salidas guardadas sin borrar; por encima, un guardarSalida en un shell nuevo no se
        // ejecuta hasta ssh_reset_shell o ssh_disconnect (SesionShell). Fijo en producción; las pruebas lo bajan.
        public int MaxShellsConGuardado { get; init; } = 64;

        public TimeSpan VentanaConexiones { get; init; } = TimeSpan.FromSeconds(30);

        // ssh_upload_file y ssh_download_file. La bandeja local: la ruta de NATIVE_SSH_BANDEJA (null: la de por
        // defecto, en el directorio temporal del sistema; BandejaLocal).
        public string? RutaBandeja { get; init; }

        // Tamaño máximo de un archivo transferido (NATIVE_SSH_MAX_BYTES_TRANSFERENCIA, en bytes, con K, M o G opcionales en
        // potencias de 1024). Si la variable no se entiende, ErrorMaxBytesTransferencia lo dice y las transferencias fallan
        // con ese mensaje (el resto de native_ssh funciona).
        public long MaxBytesTransferencia { get; init; } = 512L * 1024 * 1024;
        public string? ErrorMaxBytesTransferencia { get; init; }

        // NATIVE_SSH_RESERVAR_BAJADAS (false por defecto): el temporal nuevo de cada bajada se crea reservando el tamaño entero
        // del archivo, para que no se quede sin sitio a medias; el de una bajada anterior se abre sin reservar
        // (HerramientasSsh.AbrirParcial). Si la variable no se entiende, ErrorReservarBajadas lo dice y las bajadas fallan con
        // ese mensaje (el resto de native_ssh funciona, como con NATIVE_SSH_MAX_BYTES_TRANSFERENCIA).
        public bool IsReservarBajadas { get; init; }
        public string? ErrorReservarBajadas { get; init; }

        // Trozo de verificación y reanudación (múltiplo de 64 KiB) y canales simultáneos por transferencia (1 a 3, dentro del
        // cupo de canales de la sesión): 8 MiB y 3, por las mediciones (docs/hoja-de-ruta.md, «Líneas de optimización pendientes»). Fijos en
        // producción; las pruebas y las mediciones los cambian.
        public int TamanoTrozoTransferencia { get; init; } = 8 * 1024 * 1024;
        public int CanalesTransferencia { get; init; } = 3;

        // Directorio de los temporales de subida en el servidor: este prefijo + '-<usuario>/subidas' (en disco: /var/tmp no
        // suele ser tmpfs). Fijo en producción; las pruebas lo cambian.
        public string PrefijoParciales { get; init; } = "/var/tmp/native_ssh";

        // Los temporales (remotos al subir, locales al bajar) que llevan más que esto sin tocarse se borran (barrido).
        public TimeSpan AntiguedadBarridoParciales { get; init; } = TimeSpan.FromHours(24);

        // Destinos en modo solo lectura (DestinosSoloLectura, NATIVE_SSH_SOLO_LECTURA).
        public DestinosSoloLectura SoloLectura { get; init; } = DestinosSoloLectura.Ninguno;

        // Destinos que el cliente marcó de solo lectura con ssh_set_readonly durante la vida del proceso:
        // solo crece y nada lo vacía salvo reiniciar native_ssh. Uno por opciones (las copias con 'with' lo comparten).
        public DestinosSoloLectura SoloLecturaEnSesion { get; init; } = DestinosSoloLectura.VaciaEnSesion();

        // Las entradas de NATIVE_SSH_SOLO_LECTURA cuando NATIVE_SSH_SOLO_LECTURA_ACTIVO=false: no se aplican, pero ssh_status lo
        // dice para que no se olvide volver a activarlo. null si está activo o no hay lista.
        public string[]? SoloLecturaDesactivada { get; init; }

        // Solo para las pruebas (interno: no lo fija ni el entorno ni la configuración): dónde buscan sudo las sesiones y el
        // PATH de sus procesos limpios (ProgramasPrueba). null: lo de producción, o SesionShell.ProgramasPruebaPorDefecto.
        internal NativeSsh.Protocolo.Comando.ProgramasPrueba? ProgramasPrueba { get; init; }

        // Solo para las pruebas (interno, como ProgramasPrueba): se llama desde SesionShell.EnviarEntrada con la petición, antes de
        // esperar el candado de escritura del canal (false) y otra vez con la admisión ya decidida (true), para colocar ahí lo que
        // en producción solo coincide por una carrera (un ssh_set_readonly, un ssh_reset_shell o la marca de inicio).
        internal Action<NativeSsh.Sesion.Peticion, bool>? EntradaPrueba { get; init; }

        // Solo para las pruebas (interno, como EntradaPrueba): se llama desde GestorSesiones.ReiniciarShellConLimpieza tras tomar la
        // sesión del destino y soltar el candado, antes de aplicar el reinicio, para colocar ahí lo que en producción solo coincide
        // por una carrera (un ssh_disconnect u otra llamada que abre la sesión).
        internal Action? ReinicioPrueba { get; init; }

        // Solo para las pruebas (interno, como ReinicioPrueba): se llama desde GestorSesiones.ReiniciarShellConLimpieza con el
        // reinicio ya aplicado a la sesión que tomó y antes de comprobar que sigue siendo la del destino, para colocar ahí lo que
        // en producción solo coincide por una carrera (un ssh_disconnect que la cierra cuando el reset ya borró sus guardados o
        // vació su cola).
        internal Action? TrasAplicarReinicioPrueba { get; init; }

        // Solo para las pruebas (interno, como EntradaPrueba): se llama desde GestorSesiones.DesconectarConLimpiezaAsync tras sacar
        // las sesiones del gestor y soltar el candado, antes de lanzar su cierre: la ventana en que una sesión ya no es la del
        // destino y aún no está cerrada, que en producción solo coincide por una carrera.
        internal Action? TrasRetirarSesionesPrueba { get; init; }

        // Solo para las pruebas (interno, como EntradaPrueba): se llama al componer la respuesta de una petición (ssh_exec,
        // ssh_output, ssh_input, ssh_cancel) justo después de leer su estado, para colocar ahí lo que en producción solo coincide
        // por una carrera (la petición termina mientras se compone la respuesta).
        internal Action<NativeSsh.Sesion.Peticion>? EstadoLeidoPrueba { get; init; }

        // Solo para las pruebas (interno, como EntradaPrueba): las ventanas del envío de un comando al shell frente a
        // ssh_reset_shell, que en producción solo coinciden por una carrera. Los tres se llaman en el bucle de la sesión con el
        // candado de escritura del canal tomado: con el envío recién decidido (el canal comprobado y el comando leído) y antes
        // de componerlo (TrasDecidirEnvio), con el envío ya compuesto y antes de escribirlo (AntesDeEnviarComando) y justo antes
        // de cada escritura en el terminal, con su origen y la petición en curso (AntesDeEscribirEnElShell).
        internal Action<NativeSsh.Sesion.Peticion>? TrasDecidirEnvioPrueba { get; init; }

        internal Action<NativeSsh.Sesion.Peticion>? AntesDeEnviarComandoPrueba { get; init; }

        internal Action<NativeSsh.Sesion.Shell.SesionShell.EscrituraEnum?, NativeSsh.Sesion.Peticion?>? AntesDeEscribirEnElShellPrueba { get; init; }

        // Solo para las pruebas: ssh_reset_shell se pone a esperar a que termine una escritura en curso en el shell que cierra.
        internal Action? ResetEsperandoEscrituraPrueba { get; init; }

        // Solo para las pruebas: lo que espera ssh_reset_shell antes de despertar al bucle de la petición que terminó (como un
        // grupo de hilos cargado, que retrasa esa cancelación).
        internal Func<Task>? AntesDeInterrumpirTrasResetPrueba { get; init; }

        // Solo para las pruebas: lo que espera el bucle con una petición recién tomada de la cola (ya es la petición en curso) y
        // antes de ejecutarla, con el shell ya abierto o no: la ventana entre tomarla y decidir su envío, que en producción solo
        // coincide con un ssh_reset_shell por una carrera.
        internal Func<NativeSsh.Sesion.Peticion, Task>? TrasTomarPeticionPrueba { get; init; }

        // Solo para las pruebas: lo que espera la apertura del shell que acaba de fallar por su cuenta (SesionShell
        // ObtenerCanalShellAsync), antes de soltar su error: la ventana en que un ssh_disconnect cierra la sesión con ese fallo ya
        // en la mano, que en producción solo coincide por una carrera (si el cierre llega antes, gana su cancelación).
        internal Func<Task>? TrasFallarAperturaShellPrueba { get; init; }

        // Solo para pruebas: en el bucle de la cola de una sesión, tras leer todo lo que había en el canal y antes de esperar lo
        // siguiente (SesionShell.BucleComandosAsync): la ventana en que una orden que entra en el canal justo antes del cierre la
        // termina el vaciado del bucle, no el propio bucle; en producción solo coincide por una carrera.
        internal Func<Task>? TrasVaciarColaPrueba { get; init; }

        // Solo para pruebas: el reloj del plazo de conexión (TimeoutConexion) de SesionShell.ConectarAsync; por defecto, el del
        // sistema. Con uno manual, la prueba lo hace vencer en el instante que quiere (dentro de la conexión, con la cancelación de
        // fuera en el mismo disparo), sin ventanas de tiempo.
        internal TimeProvider RelojPlazoConexionPrueba { get; init; } = TimeProvider.System;

        // Solo para las pruebas: lo que espera el bucle con el marcador final de un comando con guardarSalida ya recibido, antes
        // de leer su vista previa.
        internal Func<NativeSsh.Sesion.Peticion, Task>? AntesDeVistaPreviaPrueba { get; init; }

        // Solo para las pruebas (interno, como ReinicioPrueba): se llama desde GestorSesiones con una petición recién ligada a los
        // secretos de su sesión y antes de registrarla, para colocar ahí lo que en producción solo coincide por una carrera (que
        // ssh_disconnect selle y libere esa sesión entre las dos cosas).
        internal Action<NativeSsh.Sesion.Peticion>? AntesDeRegistrarPeticionPrueba { get; init; }

        // Solo para las pruebas (interno, como ReinicioPrueba): se llama desde GestorSesiones.DesconectarConLimpiezaAsync cuando,
        // cerrada la sesión, va a esperar a las transferencias que cortó el cierre, para colocar ahí lo que en producción solo
        // coincide por una carrera (que una de ellas tarde en publicar su final).
        internal Func<Task>? AntesDeEsperarTransferenciasCortadasPrueba { get; init; }

        // Si hay algún destino de solo lectura, configurado o activado en esta sesión.
        public bool HasSoloLectura => !SoloLectura.IsVacio || !SoloLecturaEnSesion.IsVacio;

        /// Variables: NATIVE_SSH_DIRECTORIO_SSH, NATIVE_SSH_IDENTIDADES (separadas como el PATH: ':' en Linux y macOS, ';' en Windows), NATIVE_SSH_PASSWORD,
        /// NATIVE_SSH_PASSPHRASE y NATIVE_SSH_PASSPHRASE_FICHERO (la passphrase de las claves cifradas: FabricaConexionSsh),
        /// NATIVE_SSH_CONFIG_SSH (ruta o 'none') y NATIVE_SSH_SOLO_LECTURA (si no se entiende, native_ssh no arranca). Sin
        /// NATIVE_SSH_CONFIG_SSH: con NATIVE_SSH_DIRECTORIO_SSH, el fichero 'config' de ese directorio si existe al arrancar
        /// (si no, ninguno: nunca el ~/.ssh/config real cuando se ha pedido otro directorio); sin ninguna de las dos, la
        /// configuración de ssh por defecto.
        public static OpcionesNativeSsh DesdeEntorno()
        {
            if (!DestinosSoloLectura.TryParsear(Environment.GetEnvironmentVariable(DestinosSoloLectura.Variable), out DestinosSoloLectura soloLectura, out string? errorSoloLectura))
                throw new InvalidOperationException(errorSoloLectura);

            if (!DestinosSoloLectura.TryParsearActivo(Environment.GetEnvironmentVariable(DestinosSoloLectura.VariableActivo), out bool isActivo, out string? errorActivo))
                throw new InvalidOperationException(errorActivo);

            OpcionesNativeSsh porDefecto = new();
            (long maxBytes, string? errorMaxBytes) = MaxBytesDesde(Environment.GetEnvironmentVariable(VariableMaxBytesTransferencia), porDefecto.MaxBytesTransferencia);
            (bool isReservarBajadas, string? errorReservarBajadas) = ReservarBajadasDesde(Environment.GetEnvironmentVariable(VariableReservarBajadas));
            string? directorioEntorno = Environment.GetEnvironmentVariable("NATIVE_SSH_DIRECTORIO_SSH") is { Length: > 0 } d ? d : null;
            string directorio = directorioEntorno ?? porDefecto.DirectorioSsh;
            string? identidades = Environment.GetEnvironmentVariable("NATIVE_SSH_IDENTIDADES");
            bool hasIdentidades = identidades is { Length: > 0 };
            string[] rutas = hasIdentidades
                ? identidades!.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [Path.Combine(directorio, "id_ed25519"), Path.Combine(directorio, "id_ecdsa"), Path.Combine(directorio, "id_rsa")];

            return porDefecto with
            {
                DirectorioSsh = directorio,
                RutasIdentidad = rutas,
                IsRutasIdentidadExplicitas = hasIdentidades,
                ConfiguracionSsh = ElegirConfiguracionSsh(Environment.GetEnvironmentVariable("NATIVE_SSH_CONFIG_SSH"), directorioEntorno),
                Contrasena = Environment.GetEnvironmentVariable(VariablesSecretas.Contrasena),
                Passphrase = Environment.GetEnvironmentVariable(VariablesSecretas.Passphrase),
                FicheroPassphrase = Environment.GetEnvironmentVariable("NATIVE_SSH_PASSPHRASE_FICHERO"),
                SoloLectura = isActivo ? soloLectura : DestinosSoloLectura.Ninguno,
                SoloLecturaDesactivada = isActivo || soloLectura.IsVacio ? null : soloLectura.Entradas.ToArray(),
                RutaBandeja = Environment.GetEnvironmentVariable(BandejaLocal.Variable) is { Length: > 0 } bandeja ? bandeja : null,
                MaxBytesTransferencia = maxBytes,
                ErrorMaxBytesTransferencia = errorMaxBytes,
                IsReservarBajadas = isReservarBajadas,
                ErrorReservarBajadas = errorReservarBajadas
            };
        }

        public const string VariableMaxBytesTransferencia = "NATIVE_SSH_MAX_BYTES_TRANSFERENCIA";

        public const string VariableReservarBajadas = "NATIVE_SSH_RESERVAR_BAJADAS";

        // NATIVE_SSH_RESERVAR_BAJADAS con la forma de NATIVE_SSH_SOLO_LECTURA_ACTIVO: true o false, sin distinguir mayúsculas ni
        // los blancos de los extremos; vacía o sin definir, false. Sin entenderse, false y el error que darán las bajadas.
        internal static (bool IsReservar, string? Error) ReservarBajadasDesde(string? valor)
        {
            string texto = (valor ?? string.Empty).Trim();
            bool isReservar = texto.Equals("true", StringComparison.OrdinalIgnoreCase);
            return isReservar || texto.Length == 0 || texto.Equals("false", StringComparison.OrdinalIgnoreCase)
                ? (isReservar, null)
                : (false, $"{VariableReservarBajadas}='{valor}' no es válido (true o false; vacía o sin definir, false). No se baja nada hasta corregirla y reiniciar native_ssh.");
        }

        // El máximo de una transferencia según NATIVE_SSH_MAX_BYTES_TRANSFERENCIA: sin definir o vacía, el de por defecto; sin
        // entenderse, el de por defecto y el error que darán las transferencias.
        internal static (long Bytes, string? Error) MaxBytesDesde(string? valor, long porDefecto) =>
            !TryParsearBytes(valor, out long bytes)
                ? (porDefecto, $"{VariableMaxBytesTransferencia}='{valor}' no es un tamaño válido (un entero positivo de bytes, con K, M o G opcionales: p. ej. 2G). No se transfiere nada hasta corregirla y reiniciar native_ssh.")
                : (bytes > 0 ? bytes : porDefecto, null);

        // Sin definir o vacía: true con bytes = 0, que quiere decir «el valor por defecto» (DesdeEntorno conserva el suyo). Un entero
        // positivo con K, M o G (mayúsculas o minúsculas) opcionales, en potencias de 1024.
        internal static bool TryParsearBytes(string? valor, out long bytes)
        {
            bytes = 0;
            if (string.IsNullOrEmpty(valor))
                return true;

            ReadOnlySpan<char> texto = valor.AsSpan().Trim();
            long multiplo = 1;
            char sufijo = texto.Length > 0 ? char.ToUpperInvariant(texto[^1]) : '\0';
            if (sufijo is 'K' or 'M' or 'G')
            {
                multiplo = sufijo switch { 'K' => 1024L, 'M' => 1024L * 1024, _ => 1024L * 1024 * 1024 };
                texto = texto[..^1];
            }

            if (!long.TryParse(texto, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long numero) || numero <= 0 || numero > long.MaxValue / multiplo)
                return false;

            bytes = numero * multiplo;
            return true;
        }

        internal static string? ElegirConfiguracionSsh(string? configuracion, string? directorioEntorno)
        {
            if (configuracion is { Length: > 0 })
                return string.Equals(configuracion, "none", StringComparison.Ordinal) ? null : configuracion;
            if (directorioEntorno is null)
                return "";

            // Path.Exists: también lo que no se puede leer (un enlace roto, un directorio), que no es lo mismo que no tener configuración.
            string enDirectorio = Path.Combine(directorioEntorno, "config");
            return Path.Exists(enDirectorio) ? enDirectorio : null;
        }
    }
}
