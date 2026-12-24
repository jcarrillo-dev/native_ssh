using System.Diagnostics;
using System.Text;
using NativeSsh.Buffers;
using NativeSsh.Comun;

namespace NativeSsh.Sesion.Shell
{
    public sealed partial class SesionShell
    {
        // Una vez observado el cierre del canal del shell (CerrarCanal) no se escribe nada más en él: el comando que estaba
        // en curso rechaza su entrada con un mensaje propio hasta que el bucle lo da por perdido. Cuando el servidor cierra
        // el canal (exit), el hilo de mensajes de SSH.NET contesta con nuestro CLOSE antes de que aquí se observe nada
        // (ShellStream no avisa del EOF del servidor y su evento Closed llega cuando nuestro CLOSE ya salió): una escritura
        // que coincide con ese cierre la para SSH.NET, que no envía datos después del CLOSE y la hace fallar (externo/SSH.NET,
        // "Do not send channel data after SSH_MSG_CHANNEL_CLOSE"; en 2026.0.0 podía salir y OpenSSH cortaba la conexión con
        // "data packet referred to nonexistent channel"). El rechazo de aquí da un mensaje claro en lugar de ese fallo.
        //
        // La espera al candado de escritura del canal está acotada y atiende el token y el cierre de la sesión: el bucle lo
        // retiene mientras escribe el comando, y esa escritura no termina mientras el servidor no acepte los datos. El canal
        // se elige antes de tomar su candado y se vuelve a comprobar con él tomado: mientras tanto pudo cerrarse o abandonarse
        // (AbandonarCanal), y en un canal que ya no es el vigente no se escribe nada.
        //
        // Tras enviarlo (o fallar), los bytes se borran del búfer de escritura del canal, sea o no un secreto (se reutiliza y,
        // si no, los conservaría hasta que otra escritura los pisara).
        // El texto como caracteres (las pruebas y quien no lo tenga ya en UTF-8): se codifica en un búfer del pool que vuelve
        // a cero y sigue por la ruta de bytes.
        public bool EnviarEntrada(Peticion peticion, ReadOnlySpan<char> texto, bool isEnviarEnter, CancellationToken cancellationToken = default)
        {
            using BufferAlquilado utf8 = new(Encoding.UTF8.GetByteCount(texto));
            int escritos = Encoding.UTF8.GetBytes(texto, utf8.Span);
            return EnviarEntrada(peticion, utf8.Span[..escritos], isEnviarEnter, cancellationToken);
        }

        // utf8: el texto ya en UTF-8 (ssh_input con secreto=true lo recibe así, sin string: FiltroSecretos).
        public bool EnviarEntrada(Peticion peticion, ReadOnlySpan<byte> utf8, bool isEnviarEnter, CancellationToken cancellationToken = default) =>
            EnviarEntrada(peticion, utf8, isEnviarEnter, generacionSoloLectura: null, cancellationToken) == EntradaEnum.Enviada;

        // Todo lo que decide si la entrada se envía se mira con el candado de escritura ya tomado y bajo el candado del proceso,
        // en un solo sitio: la espera al candado puede durar (EsperaMaxCandadoEntrada) y lo que quien llama comprobó antes pudo
        // cambiar mientras tanto.
        // - La petición sigue en ejecución, sin interrupción en curso ni cancelación pedida (ssh_cancel, ssh_reset_shell y el
        //   plazo la piden desde fuera del bucle, que tarda en atenderla: hasta entonces seguía admitiendo entrada, y la leía
        //   el comando que se había pedido cancelar).
        // - Es la que ocupa el canal vigente y consta su marca de inicio.
        // - El conjunto de solo lectura activado en la sesión es el que quien llama comprobó (generacionSoloLectura; null: no
        //   comprobó nada): si ssh_set_readonly añadió una entrada durante la espera, no se envía y quien llama vuelve a
        //   comprobar (la comprobación puede resolver nombres y no cabe bajo un candado).
        public EntradaEnum EnviarEntrada(Peticion peticion, ReadOnlySpan<byte> utf8, bool isEnviarEnter, object? generacionSoloLectura, CancellationToken cancellationToken = default)
        {
            if (peticion.Estado != EstadoPeticionEnum.Ejecutando)
                return EntradaEnum.NoAdmitida;

            ShellAbierto? canal;
            lock (_candadoProceso)
                canal = _canal;

            if (canal is null)
                return IsCanalCerradoDurante(peticion) ? throw new NativeSshException(DescribirCanalCerradoParaEntrada(peticion), new EntradaNoEnviadaException()) : EntradaEnum.NoAdmitida;

            _opciones.EntradaPrueba?.Invoke(peticion, false);
            TomarCandadoEscrituraEntrada(canal, peticion, cancellationToken);
            try
            {
                IConexionSsh? conexion;
                bool isCanalCerrado;
                bool isAdmiteEntrada;
                bool isSoloLecturaCambiado;
                lock (_candadoProceso)
                {
                    // Durante una interrupción (Ctrl+C o el cierre del canal que la sigue) no se admite entrada, y tampoco desde
                    // que se pide.
                    bool isAdmisible = IsAdmisibleBajoCandado(peticion);
                    isCanalCerrado = isAdmisible && ReferenceEquals(_salidaConCanalCerrado, peticion.Salida);
                    // La puerta: solo tras la marca de inicio del comando (EscanerMarcador.IsInicioVisto), cuando consta que el shell
                    // de la sesión lo está ejecutando; antes, lo tecleado podría llegar a una línea del protocolo o al prompt.
                    isAdmiteEntrada = isAdmisible && ReferenceEquals(_canal, canal) && ReferenceEquals(_salidaActual, peticion.Salida) && _escaner.IsInicioVisto && _escaner.CodigoInicio == 0;
                    isSoloLecturaCambiado = generacionSoloLectura is not null && !ReferenceEquals(generacionSoloLectura, _opciones.SoloLecturaEnSesion.Generacion);
                    conexion = _conexionDelCanal;
                }

                _opciones.EntradaPrueba?.Invoke(peticion, true);
                if (isCanalCerrado)
                    throw new NativeSshException(DescribirCanalCerradoParaEntrada(peticion), new EntradaNoEnviadaException());

                if (!isAdmiteEntrada)
                    return EntradaEnum.NoAdmitida;

                if (isSoloLecturaCambiado)
                    return EntradaEnum.SoloLecturaCambiado;

                EscritorBorrable escritor = canal.Escritor;
                escritor.ResetWrittenCount();
                canal.EscrituraPendiente = EscrituraEnum.Tecleado;
                Span<byte> destino = escritor.GetSpan(utf8.Length + 1);
                utf8.CopyTo(destino);
                int escritos = utf8.Length;
                if (isEnviarEnter)
                    destino[escritos++] = (byte)'\n';
                escritor.Advance(escritos);
                // TryEnviarBajoCandado deja el búfer de escritura a cero al terminar, también si falla.
                return TryEnviarBajoCandado(canal) ? EntradaEnum.Enviada : throw new NativeSshException(DescribirEntradaFallida(peticion, conexion));
            }
            finally
            {
                SoltarCandadoEscritura(canal);
            }
        }

        private bool IsCanalCerradoDurante(Peticion peticion)
        {
            lock (_candadoProceso)
                return IsAdmisibleBajoCandado(peticion) && ReferenceEquals(_salidaConCanalCerrado, peticion.Salida);
        }

        private bool IsAdmisibleBajoCandado(Peticion peticion) =>
            peticion.Estado == EstadoPeticionEnum.Ejecutando && !_isInterrumpiendo && !peticion.IsCancelacionSolicitada;

        private string DescribirCanalCerradoParaEntrada(Peticion peticion) =>
            $"El canal del shell se cerró (exit, cierre desde el servidor o conexión perdida) mientras se ejecutaba el comando {peticion.IdTexto} en {Destino.Clave}: la entrada no se envió. El comando terminará como shell perdido y el siguiente abrirá un shell nuevo.";

        // La escritura de la entrada falló a mitad o al empezar: no se sabe cuánto llegó (SSH.NET no lo dice). El comando pudo
        // terminar mientras tanto (p. ej. como shell perdido, o cancelado sin Ctrl+C): entonces se dice cómo terminó.
        private string DescribirEntradaFallida(Peticion peticion, IConexionSsh? conexion)
        {
            string parcial = "puede que parte de la entrada llegara al proceso y el resto no";
            string? terminado = DescribirFinal(peticion);
            return IsCerrando
                ? $"La sesión con {Destino.Clave} se cerró (ssh_disconnect) mientras se enviaba la entrada al comando {peticion.IdTexto}: {parcial}. {terminado ?? "El comando termina como cancelado"} y la siguiente operación abrirá una conexión nueva."
                : conexion is { IsConectada: true }
                ? $"El canal del shell de {Destino.Clave} dejó de admitir escrituras mientras se enviaba la entrada al comando {peticion.IdTexto}: {parcial}. {terminado ?? "El comando terminará como shell perdido"} y el siguiente abrirá un shell nuevo."
                : $"Se perdió la conexión SSH con {Destino.Clave} mientras se enviaba la entrada al comando {peticion.IdTexto}: {parcial}. {terminado ?? "El comando terminará como shell perdido"} y el siguiente reconectará y abrirá un shell nuevo.";
        }

        private static string? DescribirFinal(Peticion peticion) => peticion.Estado switch
        {
            EstadoPeticionEnum.Completado => "El comando ya había terminado (completado)",
            EstadoPeticionEnum.Cancelado => "El comando ya había terminado como cancelado",
            EstadoPeticionEnum.TiempoAgotado => "El comando ya había terminado por tiempo agotado",
            EstadoPeticionEnum.ShellPerdido => "El comando ya había terminado como shell perdido",
            EstadoPeticionEnum.Error => "El comando ya había terminado con error",
            EstadoPeticionEnum.Encolado or EstadoPeticionEnum.Ejecutando => null,
            _ => null
        };

        private void TomarCandadoEscrituraEntrada(ShellAbierto canal, Peticion peticion, CancellationToken cancellationToken)
        {
            long inicio = Stopwatch.GetTimestamp();
            while (!canal.CandadoEscritura.TryEnter(IntervaloCandadoEntrada))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsCerrando)
                    throw new NativeSshException($"La sesión con {Destino.Clave} se cerró (ssh_disconnect) mientras la entrada para el comando {peticion.IdTexto} esperaba turno: la entrada no se envió.", new EntradaNoEnviadaException());

                if (Stopwatch.GetElapsedTime(inicio) >= EsperaMaxCandadoEntrada)
                    throw new NativeSshException($"La entrada no se envió al comando {peticion.IdTexto}: el shell de {Destino.Clave} sigue enviando datos anteriores{DescribirDuracionEscritura(canal)} que el servidor no acepta (no lee de la conexión, la red no responde o el canal tiene agotada su ventana). Reintenta en unos segundos; si el servidor no se recupera, ssh_disconnect cierra la conexión y lo libera (la siguiente operación abrirá una conexión nueva).", new EntradaNoEnviadaException());
            }
        }
    }

    // Causa (InnerException) de la NativeSshException de una entrada que se rechazó sin escribir nada en el canal (el canal se
    // había cerrado, la sesión se cerraba o la espera de turno venció): quien la envió sabe que no puede tener eco y suelta ya
    // la copia de su secreto (HerramientasSsh.EnviarEntradaAsync). Un fallo a mitad de la escritura no la lleva: pudo llegar
    // una parte (DescribirEntradaFallida).
    public sealed class EntradaNoEnviadaException() : Exception("La entrada no se envió.");
}
