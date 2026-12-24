using NativeSsh.Buffers;
using NativeSsh.Comun;

namespace NativeSsh.Sesion
{
    // Progreso de una transferencia de ssh_upload_file o ssh_download_file (Peticion.Transferencia), para ssh_status y para
    // el aviso de su respuesta mientras sigue en curso. Lo escriben los canales de la transferencia (Sumar) y lo lee quien
    // pregunta, en otros hilos: los contadores son atómicos y las muestras de velocidad van bajo candado.
    // - Bytes: los que ya están en su sitio (Reutilizados, de un temporal anterior que cuadraba, más los transferidos ahora).
    // - Velocidad media: transferidos ahora entre el tiempo desde que empezaron a moverse bytes; reciente: la de los últimos
    //   VentanaReciente; tiempo restante: lo que falta a la velocidad reciente (o a la media si aún no hay reciente).
    public sealed class EstadoTransferencia(string herramienta, string origen, string destino, TimeProvider reloj)
    {
        private static readonly TimeSpan VentanaReciente = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan IntervaloMuestras = TimeSpan.FromMilliseconds(250);
        private const int MaxMuestras = 64;

        private readonly Lock _candado = new();
        private readonly Queue<(long Momento, long Bytes)> _muestras = new();
        private long _transferidos;
        private long _reutilizados;
        private long _total = -1;
        private long _inicioMovimiento;
        private long _ultimaMuestra;

        public string Herramienta { get; } = herramienta;

        // La ruta remota (el destino de una subida o de una escritura, el origen de una bajada) la resolvió el servidor (su
        // $HOME, el pwd -P del directorio de trabajo): al cerrar la sesión se tapa con sus secretos (Tapar).
        public string Origen => Volatile.Read(ref _origen);

        public string Destino => Volatile.Read(ref _destino);

        private string _origen = origen;
        private string _destino = destino;
        public bool IsSubida => !string.Equals(Herramienta, "ssh_download_file", StringComparison.Ordinal);

        public long Total => Volatile.Read(ref _total);
        public long Transferidos => Volatile.Read(ref _transferidos);
        public long Reutilizados => Volatile.Read(ref _reutilizados);
        public long Bytes => Math.Min(Math.Max(Total, 0), Reutilizados + Transferidos);

        // sftp o exec (la vía de reserva), cuando se sabe.
        public string? Via { get; set; }

        // Lo que está haciendo (calculando sha256, preparando, transfiriendo, comprobando, colocando...).
        public string Fase { get; set; } = "preparando";

        // Al terminar: qué se comprobó (sha256 completo, o por qué no) y el mensaje final; este, con los secretos de la sesión
        // ya tapados (Peticion.TryFinalizarConTexto). La verificación la fija la transferencia fuera del candado de su petición
        // (cita la línea H de su script, del servidor): si llega después del sello (una transferencia rezagada), se tapa como lo
        // sellado, con los secretos de la sesión o, ya liberados, como la marca. Antes se guardaba en claro tras el sello, y
        // ssh_status la daba junto al texto del rezagado que dice que no se cita nada del servidor.
        public string? Verificacion
        {
            get
            {
                lock (_candadoSello)
                    return _verificacion;
            }
            set
            {
                lock (_candadoSello)
                    _verificacion = _taparTrasSello is { } tapar ? tapar(value) : value;
            }
        }

        public string? Resultado { get; private set; }

        private readonly Lock _candadoSello = new();
        private string? _verificacion;
        private Func<string?, string?>? _taparTrasSello;

        public void FijarResultado(string resultado) => Resultado = resultado;

        // Al cerrar su sesión (Peticion.Sellar): las rutas, la verificación y el resultado, tapados con sus secretos ('tapar'); y
        // la verificación que llegue después, también (Verificacion). El resultado de después lo compone la petición
        // (TryFinalizarConTexto, bajo su candado).
        public void Tapar(Func<string?, string?> tapar)
        {
            Volatile.Write(ref _origen, tapar(Volatile.Read(ref _origen))!);
            Volatile.Write(ref _destino, tapar(Volatile.Read(ref _destino))!);
            lock (_candadoSello)
            {
                _verificacion = tapar(_verificacion);
                _taparTrasSello = tapar;
            }

            Resultado = tapar(Resultado);
        }

        // El final de una transferencia que lo publicó después de que ssh_disconnect cerrara su sesión y liberara sus secretos
        // (no lo hizo en su espera: lo dice su respuesta): lo que citaba del servidor (su motivo, su temporal) ya no se puede
        // tapar y no se cita. Sí cómo terminó, que lo clasifica native_ssh ('estado'), y su ruta remota, como se tapó al cerrar
        // (Tapar): la que dio el modelo sale tal cual. Una subida o una bajada cortada conserva lo transferido y se reanuda
        // repitiéndola con esa ruta (como dice ssh_disconnect); la cancelada con ssh_cancel lo borró, y una escritura no se
        // reanuda. Dónde quedó el temporal no lo dice ssh_status: lista los de las sesiones abiertas, y esta ya se cerró.
        // La ruta se escapa tapándola antes con los secretos de las sesiones que siguen abiertas (TaparSoloConLasAbiertas: la suya
        // ya los liberó, y con ella la ruta entera saldría como la marca): el sello solo la tapó con los de la suya, y escapado, un
        // secreto de otra con una comilla y un separador de línea ya no casaba con ninguna de sus formas.
        public string TextoTrasCierre(EstadoPeticionEnum estado)
        {
            string ruta = EscapeControles.Escapar(NativeSsh.Transporte.FiltroTapado.TaparSoloConLasAbiertas(IsSubida ? Destino : Origen));
            bool isEscritura = Herramienta is not ("ssh_download_file" or "ssh_upload_file");
            string que = Herramienta switch
            {
                "ssh_download_file" => "La bajada",
                "ssh_upload_file" => "La subida",
                _ => "La escritura"
            };
            string repetir = isEscritura ? $" Repite la llamada con la ruta '{ruta}'." : $" Repite la llamada con la ruta '{ruta}' para reanudar.";
            (string como, string siguiente) = estado switch
            {
                EstadoPeticionEnum.Completado => ("se completó", $" Su ruta en el servidor: '{ruta}'."),
                EstadoPeticionEnum.Cancelado => ("se canceló (ssh_cancel)", $" Si la necesitas, repite la llamada con la ruta '{ruta}'."),
                EstadoPeticionEnum.TiempoAgotado => ("agotó su plazo", repetir),
                EstadoPeticionEnum.Error or EstadoPeticionEnum.ShellPerdido => ("falló", repetir),
                EstadoPeticionEnum.Encolado or EstadoPeticionEnum.Ejecutando or _ => throw new ArgumentOutOfRangeException(nameof(estado), estado, "El final de una transferencia lleva un estado final.")
            };
            return $"{que} {como} después de que ssh_disconnect cerrara su sesión: lo que el servidor devolvió ya no se puede tapar y no se cita ({TapadoSecretos.Marca}).{siguiente}";
        }

        public void FijarTotal(long total) => Volatile.Write(ref _total, total);

        public void FijarReutilizados(long bytes) => Volatile.Write(ref _reutilizados, bytes);

        // Se descuentan los bytes de un trozo que hay que repetir (no cuadró su sha256).
        public void Descontar(long bytes) => _ = Interlocked.Add(ref _transferidos, -bytes);

        public void Sumar(int bytes)
        {
            long transferidos = Interlocked.Add(ref _transferidos, bytes);
            long ahora = reloj.GetTimestamp();
            if (Volatile.Read(ref _inicioMovimiento) == 0)
                _ = Interlocked.CompareExchange(ref _inicioMovimiento, ahora, 0);
            if (reloj.GetElapsedTime(Volatile.Read(ref _ultimaMuestra), ahora) < IntervaloMuestras)
                return;

            lock (_candado)
            {
                Volatile.Write(ref _ultimaMuestra, ahora);
                _muestras.Enqueue((ahora, transferidos));
                while (_muestras.Count > MaxMuestras)
                    _ = _muestras.Dequeue();
            }
        }

        public double? Porcentaje => Total switch
        {
            < 0 => null,
            0 => 100,
            long total => Math.Round(100.0 * Bytes / total, 1)
        };

        public double? BytesPorSegundoMedia
        {
            get
            {
                long inicio = Volatile.Read(ref _inicioMovimiento);
                if (inicio == 0)
                    return null;

                double segundos = reloj.GetElapsedTime(inicio).TotalSeconds;
                return segundos <= 0 ? null : Math.Round(Transferidos / segundos);
            }
        }

        public double? BytesPorSegundoReciente
        {
            get
            {
                long ahora = reloj.GetTimestamp();
                long transferidos = Transferidos;
                lock (_candado)
                    foreach ((long momento, long bytes) in _muestras)
                    {
                        TimeSpan antiguedad = reloj.GetElapsedTime(momento, ahora);
                        if (antiguedad > VentanaReciente)
                            continue;

                        return antiguedad.TotalSeconds < 0.2 ? null : Math.Round((transferidos - bytes) / antiguedad.TotalSeconds);
                    }

                return null;
            }
        }

        public double? SegundosRestantes
        {
            get
            {
                long total = Total;
                if (total < 0)
                    return null;

                double? velocidad = BytesPorSegundoReciente ?? BytesPorSegundoMedia;
                return velocidad is > 0 ? Math.Round((total - Bytes) / velocidad.Value, 1) : null;
            }
        }

        // Una línea para el aviso de la respuesta mientras sigue en curso.
        public string Describir()
        {
            long total = Total;
            string cuanto = total < 0 ? "" : $" {FormatearBytes(Bytes)} de {FormatearBytes(total)} ({Porcentaje:0.#} %)";
            string velocidad = BytesPorSegundoReciente is { } reciente ? $", {FormatearBytes((long)reciente)}/s" : "";
            string restante = SegundosRestantes is { } segundos ? $", quedan unos {Math.Ceiling(segundos):0} s" : "";
            string via = Via is null ? "" : $"; vía {Via}";
            return $"{Fase}:{cuanto}{velocidad}{restante}{via}.";
        }

        public static string FormatearBytes(long bytes) => bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:0.#} KiB",
            < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MiB",
            _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GiB"
        };
    }
}
