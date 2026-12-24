using System.Diagnostics;
using System.Security.Cryptography;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;

namespace NativeSsh.Sesion.Shell
{
    public sealed partial class SesionShell
    {
        // Una escritura al shell que dura más que esto es una que el servidor no acepta (no lee de la conexión o tiene la
        // ventana del canal agotada): el comando en curso lo avisa (ssh_cancel, ssh_output, ssh_input).
        public static readonly TimeSpan UmbralAvisoEscrituraBloqueada = TimeSpan.FromSeconds(2);

        internal enum EscrituraEnum
        {
            Inicializacion,
            ReenvioInicializacion,
            Sincronizacion,
            CapturaPath,
            Rutas,
            Red,
            Comando,
            CtrlC,
            Recuperacion,
            // Lo tecleado con ssh_input (EnviarEntrada): no lo compone Componer y no es del protocolo.
            Tecleado
        }

        // Solo para pruebas: ve cada escritura al terminal del shell justo antes de hacerla (TryEnviarBajoCandado, el único
        // sitio que escribe en él), con quién la compuso (null: nadie lo anotó), en el comando de ssh_exec el texto del
        // cliente, que el shell evalúa tal cual y no es del protocolo, y la etiqueta de la petición en curso
        // (Peticion.EtiquetaPrueba). Lo usa el guardián de la gramática de las líneas en toda la suite; null fuera de las
        // pruebas.
        internal delegate void ObservadorEscrituraPty(EscrituraEnum? origen, ReadOnlySpan<byte> bytes, string? comandoCliente, object? etiqueta);

        internal static ObservadorEscrituraPty? ObservadorEscrituraPtyPrueba { get; set; }

        // Solo para pruebas (null fuera de ellas): los programas de las sesiones cuyas opciones no traen los suyos
        // (OpcionesNativeSsh.ProgramasPrueba), y la comprobación de las rutas medidas al abrir, que devuelve por qué el shell no
        // puede abrir (null: puede). Va justo tras medirlas (CapturarRutasAsync), antes de la red y de cualquier comando: una
        // prueba cuyo shell midiera el sudo real del anfitrión falla ahí, sin haber enviado nada que lo lance.
        internal static ProgramasPrueba? ProgramasPruebaPorDefecto { get; set; }

        internal static Func<OpcionesNativeSsh, RutasShell, string?>? ComprobacionRutasPrueba { get; set; }

        private ProgramasPrueba? Programas => _opciones.ProgramasPrueba ?? ProgramasPruebaPorDefecto;

        // Dónde se busca sudo al abrir y con qué se valida lo medido: la misma lista en los dos sitios (y en ssh_info).
        internal string[] CandidatasSudo => Programas is { IsServidorAjeno: false } programas ? programas.CandidatasSudo : RutasShell.CandidatasSudo;

        // El PATH de los procesos limpios (el lanzador de las herramientas y los de guardarSalida): el del login medido al
        // abrir (sin él, uno fijo con los directorios de sistema); en las pruebas que sustituyen un programa, el suyo.
        private string PathProcesosLimpios => Programas?.PathProcesos ?? _pathLogin ?? EntornoHerramienta.PathPorDefecto;

        // Espera acotada al candado de escritura del canal para quien no es el bucle de su escritura (la interrupción de
        // ssh_cancel): false si vence o si la sesión se está cerrando. Como en la entrada, quien lo retiene puede estar en un
        // envío que el servidor no acepta y que no termina hasta que lo acepte o se libere la conexión.
        // cancellationToken: el de la llamada que espera (ssh_reset_shell); cancelada, deja de esperar como al cerrarse la sesión.
        private bool TryTomarCandadoEscritura(ShellAbierto canal, CancellationToken cancellationToken = default)
        {
            long inicio = Stopwatch.GetTimestamp();
            while (!canal.CandadoEscritura.TryEnter(IntervaloCandadoEntrada))
                if (IsCerrando || cancellationToken.IsCancellationRequested || Stopwatch.GetElapsedTime(inicio) >= EsperaMaxCandadoEntrada)
                    return false;

            return true;
        }

        // Toda escritura en un canal suelta su candado con esto: si el canal se abandonó mientras ella estaba dentro, el último
        // que lo suelta es quien lo cierra (CerrarSiAbandonado).
        private void SoltarCandadoEscritura(ShellAbierto canal)
        {
            canal.CandadoEscritura.Exit();
            CerrarSiAbandonado(canal);
        }

        private static string DescribirDuracionEscritura(ShellAbierto canal) => canal.SegundosEnEscritura is double segundos ? $" (lleva {segundos:0} s)" : "";

        // Aviso del comando en curso mientras el bucle está atascado en una escritura al shell (la suya o la de su entrada).
        // Una escritura atascada en un shell anterior no retiene al comando en curso: no se le atribuye.
        private string? DescribirEscrituraBloqueada(Peticion peticion) => ReferenceEquals(_peticionActual, peticion) ? AvisoEscrituraBloqueadaShellVigente : null;

        // Aviso de una escritura al shell que lleva más que UmbralAvisoEscrituraBloqueada sin que el servidor la acepte (null
        // si no la hay): la del shell vigente o, si no, la que sigue dentro de un shell anterior (cerrado o abandonado). Lo
        // muestra ssh_status en su sesión (escrituraBloqueada): la del shell anterior no la avisa ningún comando en curso.
        public string? AvisoEscrituraBloqueada => AvisoEscrituraBloqueadaShellVigente ?? AvisoEscrituraBloqueadaShellAnterior;

        // Solo se atribuye a una entrada de ssh_input la escritura que lo es (EscrituraPendiente: Tecleado; se anota antes de
        // entrar en _canalesEscribiendo y se borra después de salir, así que bajo _candadoProceso siempre está). La de
        // native_ssh (el comando, Ctrl+C, una recuperación) queda igual si el servidor cierra o abandona el shell sin leerla, y
        // antes también se decía de ssh_input.
        private string? AvisoEscrituraBloqueadaShellAnterior
        {
            get
            {
                double maximoEntrada = 0;
                double maximoPropia = 0;
                lock (_candadoProceso)
                    foreach (ShellAbierto canal in _canalesEscribiendo)
                    {
                        if (ReferenceEquals(canal, _canal) || canal.SegundosEnEscritura is not double segundos)
                            continue;
                        if (canal.EscrituraPendiente == EscrituraEnum.Tecleado)
                            maximoEntrada = Math.Max(maximoEntrada, segundos);
                        else
                            maximoPropia = Math.Max(maximoPropia, segundos);
                    }

                double umbral = UmbralAvisoEscrituraBloqueada.TotalSeconds;
                return maximoEntrada >= umbral
                    ? $"Una entrada de ssh_input enviada a un shell anterior de {Destino.Clave} (cerrado o abandonado) lleva {maximoEntrada:0} s sin que el servidor la acepte: esa llamada a ssh_input no vuelve hasta entonces y, si el shell está abandonado, sigue ocupando una sesión del servidor. Los comandos nuevos usan otro shell (si el servidor no lee de la conexión, también esperarán). ssh_disconnect cierra la conexión y la libera (la siguiente operación abrirá una conexión nueva)."
                    : maximoPropia >= umbral
                    ? $"Un envío de native_ssh a un shell anterior de {Destino.Clave} (cerrado o abandonado) lleva {maximoPropia:0} s sin que el servidor lo acepte: si el shell está abandonado, sigue ocupando una sesión del servidor hasta entonces. Los comandos nuevos usan otro shell (si el servidor no lee de la conexión, también esperarán). ssh_disconnect cierra la conexión y la libera (la siguiente operación abrirá una conexión nueva)."
                    : null;
            }
        }

        // Aviso de una escritura atascada en el shell vigente: lo muestra el comando en curso (ssh_cancel, ssh_output, ssh_input).
        private string? AvisoEscrituraBloqueadaShellVigente =>
            SegundosEnEscritura is double segundos && segundos >= UmbralAvisoEscrituraBloqueada.TotalSeconds
                ? $"El shell de {Destino.Clave} lleva {segundos:0} s intentando enviar datos que el servidor no acepta (no lee de la conexión, la red no responde o el canal tiene agotada su ventana): mientras tanto ssh_cancel no puede interrumpir el comando (si lo atascado es una entrada de ssh_input, lo da por cancelado sin interrumpir el proceso y abandona ese shell) y ssh_input no envía nada. ssh_disconnect cierra la conexión y lo libera (el comando termina como cancelado y la siguiente operación abrirá una conexión nueva)."
                : null;

        private void IniciarBomba(ShellAbierto canal)
        {
            Thread hilo = new(Bombear) { IsBackground = true, Name = "native-ssh-bomba" };
            // Sin el contexto de quien abre el shell (UnsafeStart no lo hereda): el hilo lee para todas las peticiones; el de
            // la traza lo fija Procesar con el de la petición en curso.
            hilo.UnsafeStart(canal);
        }

        // Hilo dedicado: ICanalShell.Leer es bloqueante. Un bloque fijado por canal (PoolFijado: el recolector no lo mueve
        // mientras tiene lo leído), reutilizado; vuelve al pool entero a cero. Lo leído se pone a cero también tras procesarlo:
        // el bloque vive lo que el shell, y lo último que llegaba (p. ej. el archivo en base64 de la lectura de
        // ssh_replace_file_content) se quedaba en él hasta que otra lectura lo pisara.
        private void Bombear(object? estado)
        {
            ShellAbierto canal = (ShellAbierto)estado!;
            byte[] bloque = PoolFijado.Alquilar(TamanoBloqueLectura);
            try
            {
                while (true)
                {
                    int leidos = canal.Canal.Leer(bloque.AsSpan(0, TamanoBloqueLectura));
                    if (leidos <= 0)
                        break;

                    if (!TryProcesar(canal, bloque.AsSpan(0, leidos)))
                        break;
                    CryptographicOperations.ZeroMemory(bloque.AsSpan(0, leidos));
                }
            }
            catch (Exception ex)
            {
                // Flujo normal al caer el canal o la conexión: la lectura termina y el finally lo da por cerrado (queda en el log).
                DepuracionInterna.Escribir($"lectura del shell terminada con error: {ex.GetType().Name}: {ex.Message}");
                _logger.LecturaTerminadaConError(ex, Destino.Clave);
            }
            finally
            {
                PoolFijado.Devolver(bloque);
                CerrarCanal(canal);
            }
        }

        // Procesar con su propio fallo: una excepción al procesar lo leído es un fallo de native_ssh, no la caída del canal ni
        // un cierre desde el servidor (antes iba por el mismo camino, y el comando terminaba con esa causa, falsa). La petición
        // en curso termina como shell perdido con la causa verdadera y el canal se cierra (lo que el escáner llevaba ya no es
        // fiable); el comando siguiente abre otro shell. Nada sale del hilo: una excepción sin tratar en él tumbaría el proceso.
        private bool TryProcesar(ShellAbierto canal, ReadOnlySpan<byte> datos)
        {
            try
            {
                Procesar(canal, datos);
                return true;
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"fallo interno al procesar la salida del shell: {ex.GetType().Name}: {ex.Message}");
                _logger.FalloInternoAlProcesarShell(ex, Destino.Clave);
                Peticion? actual;
                lock (_candadoProceso)
                    actual = ReferenceEquals(_canal, canal) && _peticionActual is { } peticion && ReferenceEquals(peticion.Salida, _salidaActual) ? peticion : null;
                string aviso = $"native_ssh dejó de leer la salida del shell de {Destino.Clave} por un fallo interno suyo ({ex.GetType().Name}), no por el comando, el servidor ni la conexión: cerró el canal del shell, así que puede que el comando no llegara a terminar. El siguiente comando abrirá un shell nuevo y las variables exportadas se perderán.";
                _ = actual?.TryFinalizar(EstadoPeticionEnum.ShellPerdido, -1, actual.IsHerramienta ? aviso : $"{aviso} {RecibeElFinDeLaEntrada}");
                return false;
            }
        }

        // Con guardarSalida, lo que deja pasar el escáner va antes por el filtro de las marcas de esa petición
        // (FiltroMarcasGuardado): ninguna llega al búfer. Al encontrarse el marcador de fin, lo que el filtro retenía se suelta.
        private void Procesar(ShellAbierto canal, ReadOnlySpan<byte> datos)
        {
            TaskCompletionSource<int>? completada;
            int codigo = 0;
            ContextoDepuracionInterna.Restaurar(_peticionActual?.ContextoTraza ?? default);
            lock (_candadoProceso)
            {
                canal.AnotarInicializacion(datos);
                FiltroMarcasGuardado? filtro = _filtroActual is { } f && ReferenceEquals(f.Salida, _salidaActual) ? f : null;
                bool isVigente = ReferenceEquals(_canal, canal);
                bool isCompleta = isVigente && _escaner.Procesar(datos, (IDestinoSalida?)filtro ?? _salidaActual, out codigo);
                // La marca de inicio del comando en curso (la puerta de ssh_input): desde ella consta que el shell lo ejecuta.
                if (isVigente && _escaner.IsInicioVisto && _peticionActual is { } actual && ReferenceEquals(actual.Salida, _salidaActual))
                {
                    if (_escaner.CodigoInicio == 0)
                        actual.MarcarInicioVisto();
                    else
                        actual.MarcarInicioRechazado();
                }

                if (isVigente && _escaner.IsTerminalLibre)
                    _ = _esperaTerminalLibre?.TrySetResult();
                if (!isCompleta)
                    return;

                // El marcador final del envío en curso de la petición del bucle (su comando, o la recuperación tras Ctrl+C): el
                // bucle ya tiene con qué terminarla, y ssh_reset_shell, que decide bajo este mismo candado, no la termina desde
                // fuera (Peticion.IsFinRecibido).
                if (_peticionActual is { } conFin && ReferenceEquals(conFin.Salida, _salidaActual))
                    conFin.MarcarFinRecibido();
                filtro?.Vaciar();
                completada = _esperaMarcador;
                _esperaMarcador = null;
                _salidaActual = null;
            }

            _ = (completada?.TrySetResult(codigo));
        }

        private bool TryEscribir(ShellAbierto canal, EscrituraEnum tipo, Guid id)
        {
            canal.CandadoEscritura.Enter();
            try
            {
                Componer(canal, tipo, id, null);
                return TryEnviarBajoCandado(canal);
            }
            finally
            {
                SoltarCandadoEscritura(canal);
            }
        }

        // Requiere el candado de escritura del canal. Tras la captura (la red, los comandos y la recuperación), con la identidad
        // y las rutas del canal ya leídas (si faltan, el canal no llegó a abrirse y esas líneas no se escriben).
        // comandoCliente: en un comando de ssh_exec, el texto del cliente (solo para ObservadorEscrituraPtyPrueba).
        private void Componer(ShellAbierto canal, EscrituraEnum tipo, Guid id, string? comando, string? directorioEsperado = null, string? comandoCliente = null, bool isHerramienta = false, ScriptHerramienta? herramienta = null, EntornoHerramienta? entorno = null)
        {
            EscritorBorrable escritor = canal.Escritor;
            escritor.ResetWrittenCount();
            canal.EscrituraPendiente = tipo;
            canal.ComandoClientePendiente = comandoCliente;
            switch (tipo)
            {
                case EscrituraEnum.Inicializacion:
                    ConstructorComando.EscribirInicializacion(id, escritor);
                    break;
                case EscrituraEnum.ReenvioInicializacion:
                    ConstructorComando.EscribirReenvioInicializacion(id, canal.Centinela, escritor);
                    break;
                case EscrituraEnum.Sincronizacion:
                    ConstructorComando.EscribirSincronizacion(id, canal.Centinela, escritor);
                    break;
                case EscrituraEnum.CapturaPath:
                    ConstructorComando.EscribirCapturaPath(id, canal.Testigo, canal.Centinela, escritor, Destino.Usuario);
                    break;
                case EscrituraEnum.Rutas:
                    ConstructorComando.EscribirRutas(id, canal.Centinela, escritor, CandidatasSudo);
                    break;
                case EscrituraEnum.Red:
                    canal.TextoRed = ConstructorComando.TextoRed(canal.Centinela, canal.IdRed, canal.Identidad!.Value, canal.Rutas!);
                    ConstructorComando.EscribirRed(id, canal.Centinela, escritor, canal.Identidad!.Value, canal.Rutas!, canal.TextoRed);
                    break;
                case EscrituraEnum.Comando:
                    ConstructorComando.EscribirComando(comando!, id, canal.Centinela, escritor, canal.Identidad!.Value, canal.Rutas!, directorioEsperado, herramienta, entorno, isHerramienta);
                    canal.UltimaCola = id;
                    break;
                case EscrituraEnum.CtrlC:
                    ConstructorComando.EscribirCtrlC(escritor);
                    break;
                case EscrituraEnum.Recuperacion:
                    ConstructorComando.EscribirRecuperacion(id, canal.Centinela, escritor, canal.Identidad!.Value, canal.Rutas!);
                    canal.UltimaCola = id;
                    break;
                // Lo tecleado no lo compone Componer (SesionShell.EnviarEntrada).
                case EscrituraEnum.Tecleado:
                default:
                    throw new ArgumentOutOfRangeException(nameof(tipo), tipo, null);
            }
        }

        // Requiere el candado de escritura del canal. Al terminar (también si falla), el búfer de escritura queda a cero: lleva
        // el comando o lo tecleado en claro, y ShellStream ya lo ha copiado (política de búferes: datos en claro, a cero al
        // soltarlos).
        private bool TryEnviarBajoCandado(ShellAbierto canal)
        {
            canal.MarcarInicioEscritura();
            lock (_candadoProceso)
                _canalesEscribiendo.Add(canal);
            try
            {
                ObservadorEscrituraPtyPrueba?.Invoke(canal.EscrituraPendiente, canal.Escritor.WrittenSpan, canal.ComandoClientePendiente, _peticionActual?.EtiquetaPrueba);
                _opciones.AntesDeEscribirEnElShellPrueba?.Invoke(canal.EscrituraPendiente, _peticionActual);
                canal.Canal.Escribir(canal.Escritor.WrittenSpan);
                return true;
            }
            catch (Exception ex)
            {
                // Quien llama ve false y lo dice (comando no enviado, canal cerrado o conexión perdida); el log guarda la causa.
                DepuracionInterna.Escribir($"escritura en el shell fallida ({canal.Escritor.WrittenCount} bytes): {ex.GetType().Name}: {ex.Message}");
                _logger.EscrituraFallida(ex, Destino.Clave);
                return false;
            }
            finally
            {
                canal.Escritor.Clear();
                lock (_candadoProceso)
                    _ = _canalesEscribiendo.Remove(canal);
                // Después de salir de _canalesEscribiendo: AvisoEscrituraBloqueadaShellAnterior lo lee de los que están dentro.
                canal.EscrituraPendiente = null;
                canal.ComandoClientePendiente = null;
                canal.MarcarFinEscritura();
            }
        }
    }
}
