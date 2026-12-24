using System.Diagnostics;

namespace NativeSsh.Sesion.Shell
{
    // Lo que la sesión sabe del servidor para ssh_info sin preguntarle: lo guardado por ssh_info (Info), la huella de la clave
    // de host y la versión y los algoritmos de la conexión vigente, lo que tardó la última inicialización del shell y los
    // canales que el servidor rechazó (su MaxSessions observado).
    public sealed partial class SesionShell
    {
        private long _ticksUltimaInicializacion = -1;
        private int _canalesRechazados;
        private int _canalesAlPrimerRechazo = -1;

        public InfoGuardada? Info
        {
            get => Volatile.Read(ref field);
            set => Volatile.Write(ref field, value);
        }

        // Lo último que se comprobó de las marcas del docker del servidor (ssh_logs y ssh_info).
        public MarcasDockerGuardadas? MarcasDocker
        {
            get => Volatile.Read(ref field);
            set => Volatile.Write(ref field, value);
        }

        // De la conexión vigente, si está conectada (null si no).
        public string? HuellaHost => _conexion is { IsConectada: true } conexion ? conexion.HuellaHost : null;

        public string? DescripcionSsh => _conexion is { IsConectada: true } conexion ? conexion.DescripcionSsh : null;

        // Lo que tardó la última apertura e inicialización del shell que terminó bien (login incluido); null si aún no hubo.
        public TimeSpan? DuracionUltimaInicializacion
        {
            get
            {
                long ticks = Interlocked.Read(ref _ticksUltimaInicializacion);
                return ticks < 0 ? null : TimeSpan.FromTicks(ticks);
            }
        }

        // Canales (exec, sftp o el del shell) que el servidor rechazó con la conexión intacta, y cuántos tenía abiertos native_ssh
        // al primero (con el shell): el MaxSessions que se observó.
        public int CanalesRechazados => Volatile.Read(ref _canalesRechazados);

        public int? CanalesAlPrimerRechazo => Volatile.Read(ref _canalesAlPrimerRechazo) is var abiertos and >= 0 ? abiertos : null;

        private void AnotarInicializacion(long inicio) => Interlocked.Exchange(ref _ticksUltimaInicializacion, Stopwatch.GetElapsedTime(inicio).Ticks);

        // La conexión en la que el servidor rechazó un canal exec con el shell de ssh_exec como única sesión ocupada
        // (IsSoloElShellOcupando: MaxSessions 1, observado), tras el rechazo del servidor (no el del cupo propio). Basta el exec:
        // las lecturas van por él, y una transferencia abre siempre uno antes que los de sftp (su preparación o su comprobación),
        // así que con el shell como única sesión el rechazo llega ahí.
        private IConexionSsh? _conexionConUnaSesion;

        // Para ssh_status: mientras esa conexión sea la vigente y el shell siga abierto (antes del primer rechazo no se sabe;
        // una conexión nueva, tras ssh_disconnect, tampoco). Las herramientas lo siguen intentando: un canal rechazado cuesta
        // poco y, si el shell se cerró, la plaza está libre.
        public string? AvisoUnaSesionPorConexion =>
            Volatile.Read(ref _conexionConUnaSesion) is { IsConectada: true } conexion && ReferenceEquals(conexion, _conexion) && IsShellActivo
                ? "El servidor solo admite una sesión por conexión (observado: rechazó otra con solo el shell abierto) y la ocupa el shell persistente: las lecturas y las transferencias, que necesitan otra, se rechazan mientras siga abierto (ssh_reset_shell lo cierra y conserva la conexión y el directorio de ssh_set_cwd)."
                : null;

        private void AnotarSiSoloElShell(int lecturasPropias, IConexionSsh? conexion)
        {
            if (conexion is not null && IsSoloElShellOcupando(lecturasPropias))
                Volatile.Write(ref _conexionConUnaSesion, conexion);
        }

        private void AnotarCanalRechazado()
        {
            int abiertos = Volatile.Read(ref _canalesExecActivos) + (IsShellActivo ? 1 : 0);
            _ = Interlocked.CompareExchange(ref _canalesAlPrimerRechazo, abiertos, -1);
            _ = Interlocked.Increment(ref _canalesRechazados);
        }
    }
}
