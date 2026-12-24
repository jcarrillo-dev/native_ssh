using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Transporte;

namespace NativeSsh.Herramientas
{
    // ssh_write_file con un contenido grande, que el transporte ya volcó a un archivo efímero de la bandeja
    // (ContenidosEntrantes): se sube por la vía de ssh_upload_file y se coloca con el script de siempre, así que el resultado
    // y los errores de la colocación son los de ssh_write_file; los de la subida son propios. Si el servidor rechaza el canal
    // (MaxSessions 1), la subida va por el shell, por trozos (SubirPorElShellAsync).
    // - Subida: el sha256 del archivo, el script de preparación (directorio de temporales del servidor, sin mirar el destino),
    //   los trozos por sftp o por canales exec con dd (TransferirTrozosAsync), y la comprobación del temporal entero, que
    //   reenvía una vez los trozos que no cuadren. Con un solo trozo (hasta TamanoTrozoTransferencia, 8 MiB por defecto),
    //   el contenido va por la entrada del propio canal de preparación, que lo escribe y da su tamaño y su sha256: una ida y
    //   vuelta en lugar de tres (medido: de ~145 a ~75 ms con 64 KiB en el sshd local; el canal exec ~44 ms y la colocación ~29 ms).
    // - Colocación: por la cola del shell, con el script de ssh_write_file (ScriptColocacion, o el de anexado), que
    //   copia el temporal, comprueba su tamaño y su sha256, coloca con las garantías de siempre (candado, atributos, sudo,
    //   renombrado atómico o en el sitio con copia) y borra el temporal. Con ruta relativa, en el directorio de trabajo de
    //   cuando empezó la llamada aunque otra lo cambie durante la subida (InstantaneaDirectorio).
    // - Una sola sesión: la de la transferencia (RegistrarTransferencia). Por el shell, la preparación, cada trozo y la
    //   colocación van atados a ella (Peticion.SesionEsperada), con ruta relativa o absoluta: si se cierra o el destino pasa
    //   a otra, se rechazan sin crear ni conectar otra sesión ni enviarle nada (el temporal está en la suya). El temporal que
    //   no se coloca se borra solo en ella (GestorSesiones.EjecutarEnSesion) y, si ya está cerrada, queda y el error lo dice.
    // - Sin reanudación: el contenido llega entero en cada llamada. El temporal tiene un nombre propio de esta escritura y,
    //   si algo falla antes de colocarlo (o la colocación no termina bien), se borra; el archivo de la bandeja lo suelta el
    //   filtro (FiltroContenidos) al terminar la llamada.
    // - La subida es una petición del registro (ssh_status la muestra, ssh_cancel la corta, ssh_disconnect la interrumpe: su
    //   token lleva el del cierre de la sesión), con un plazo que crece con el tamaño (el de ssh_write_file, 60 s, más 1 s
    //   por MiB, hasta 3600 s).
    public sealed partial class HerramientasSsh
    {
        private const string HerramientaEscritura = "ssh_write_file";

        // Quien llama ya esperó a los ssh_set_cwd en curso (EsperarCambiosDirectorioAsync), tomó la instantánea del directorio
        // de la sesión de la llamada justo después (null: la ruta que pidió el modelo era absoluta) y resolvió con ella 'ruta' a
        // absoluta: la colocación va a ese archivo, y la comprobación del directorio de antes de subir nada y las peticiones
        // por el shell miran ese directorio, no el que haya cuando lleguen.
        // La escritura de un contenido volcado (EscribirVolcadoAsync), cuya petición es del registro: si algo lanza en su catch antes
        // de publicar el final, se publica aquí, como error interno (como ConFinalAsync en una transferencia), y la llamada falla
        // igual. El filtro mira la petición antes de los finally de dentro; el final se publica después.
        private async Task<ResultadoEscritura> EscribirVolcadoConFinalAsync(SesionDeLlamada llamada, string ruta, InstantaneaDirectorio? instantanea, ContenidoVolcado volcado, bool isOverwrite, bool isAppend, bool isSudo, CancellationToken cancellationToken)
        {
            StrongBox<Peticion?> registrada = new();
            try
            {
                return await EscribirVolcadoAsync(llamada, ruta, instantanea, volcado, isOverwrite, isAppend, isSudo, registrada, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (registrada.Value is { IsFinalizada: false, Transferencia: not null })
            {
                FalloInternoAlTerminar(registrada.Value, ex, HerramientaEscritura, temporalLocal: null);
                throw;
            }
        }

        // registrada: la petición, en cuanto está en el registro (EscribirVolcadoConFinalAsync).
        private async Task<ResultadoEscritura> EscribirVolcadoAsync(SesionDeLlamada llamada, string ruta, InstantaneaDirectorio? instantanea, ContenidoVolcado volcado, bool isOverwrite, bool isAppend, bool isSudo, StrongBox<Peticion?> registrada, CancellationToken cancellationToken)
        {
            DepuracionInterna.Escribir($"destino={llamada.Texto} ruta={ruta} bytes={volcado.Longitud} overwrite={isOverwrite} append={isAppend} sudo={isSudo}");
            long total = volcado.Longitud;
            SafeFileHandle local = volcado.Archivo;
            int timeoutSegundos = TimeoutForzado is { } forzado ? (int)Math.Ceiling(forzado.TotalSeconds) : (int)Math.Clamp(TimeoutEscrituraSegundos + (total / (1024 * 1024)), TimeoutEscrituraSegundos, 3600);
            Guid grupo = Guid.NewGuid();
            // Sin sudo en el servidor, no se prepara ni se sube nada: ni por canales ni por el shell.
            if (isSudo)
                await ExigirSudoEnElServidorAsync(llamada, ruta, HerramientaEscritura, "La escritura en", grupo, cancellationToken).ConfigureAwait(false);
            // Con ruta relativa y el directorio de trabajo perdido, no se sube nada (la colocación no se podría hacer). Si el
            // servidor no admite otro canal (MaxSessions 1), lo comprueba la preparación por el shell, que lo exige.
            try
            {
                await ExigirDirectorioDeTrabajoAsync(llamada, instantanea, HerramientaEscritura, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsCanalRechazado(ex))
            {
                DepuracionInterna.Escribir($"sin canal para comprobar el directorio de trabajo (lo comprueba la preparación por el shell): {ex.Message}");
            }

            EstadoTransferencia estado = new(HerramientaEscritura, "(contenido de la llamada)", ruta, TimeProvider.System);
            estado.FijarTotal(total);
            Peticion peticion = gestor.RegistrarTransferencia(llamada, estado, TimeSpan.FromSeconds(timeoutSegundos), grupo);
            registrada.Value = peticion;
            SesionShell sesion = llamada.Sesion;
            peticion.FijarAvisoEnCurso(() => DescribirEnCurso(peticion, estado));
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(timeoutSegundos), RelojPlazosPrueba);
            using CancellationTokenSource enlazado = CancellationTokenSource.CreateLinkedTokenSource(plazo.Token, peticion.TokenInterrupcion, cancellationToken, sesion.TokenCierre);
            CancellationToken token = enlazado.Token;
            // Si el plazo corta una petición por el shell (la colocación, una orden de la subida por el shell), termina en
            // TiempoAgotado, no en Cancelado (EjecutarEscrituraAsync).
            PlazoLlamada plazoLlamada = new(TimeSpan.FromSeconds(timeoutSegundos), plazo.Token);
            EscrituraPedida escritura = new(llamada.Destino, HerramientaEscritura);
            string? parcial = null;
            string? nombreParcial = null;
            string? anterior = null;
            bool isColocando = false;
            bool isPorElShell = false;
            // Lo que anunció el script de colocación si no termina (StrongBox: lo rellena EjecutarEscrituraAsync).
            StrongBox<InformeEscritura?> colocacionInterrumpida = new();
            StrongBox<Peticion?> colocacionPeticion = new();
            // La preparación: por canales, su código si terminó; por el shell, su petición (si llegó a enviarse). Una preparación
            // que no se envió, o que terminó antes de crear nada, no deja temporal que buscar por su nombre.
            int? codigoPreparacion = null;
            StrongBox<Peticion?> preparacionPorElShell = new();
            // El sha256 del contenido (y los de sus trozos) no sale en la respuesta: a cero al acabar, termine como termine.
            HuellaArchivo? huellaCalculada = null;
            try
            {
                int tamanoTrozo = opciones.TamanoTrozoTransferencia;
                estado.Fase = "calculando el sha256 del contenido";
                HuellaArchivo huella = huellaCalculada = await Task.Run(() => TrozosTransferencia.Calcular(local, total, tamanoTrozo, static _ => { }, token), token).ConfigureAwait(false);
                estado.Fase = "contando los saltos de línea del contenido";
                ContadorSaltos saltos = await Task.Run(() => ContarSaltosArchivo(local, total, token), token).ConfigureAwait(false);
                nombreParcial = Guid.NewGuid().ToString("N") + ".parcial";
                try
                {
                    bool isDirecto = total <= tamanoTrozo;
                    string idDirectorio = CrearIdMarca();
                    estado.Fase = isDirecto ? "subiendo (un solo canal exec: preparar, escribir y comprobar)" : "preparando el temporal en el servidor";
                    string preparar = ConstruirScriptPrepararSubida(ruta, opciones.PrefijoParciales, nombreParcial, total, tamanoTrozo, isSobrescribir: true, sesion.TryMarcarParcialesBarridos(), (int)opciones.AntiguedadBarridoParciales.TotalMinutes, isComprobarDestino: false, isEscribirEntrada: isDirecto, idMarca: idDirectorio);
                    InformeScript previo;
                    if (isDirecto)
                    {
                        // Un solo trozo: el contenido va por la entrada del mismo canal que prepara el temporal, que da su tamaño y su
                        // sha256 (medido: ahorra dos idas y vueltas, el canal sftp y el script de comprobación, ~70 ms).
                        using FlujoTramoLocal origen = new(local, 0, total, estado.Sumar);
                        previo = await EjecutarScriptTransferenciaAsync(sesion, preparar, escritura, token, codigo => codigoPreparacion = codigo, entrada: origen, idMarca: idDirectorio, ruta: ruta).ConfigureAwait(false);
                        if (origen.Leidos != total)
                            throw new NativeSshException($"El canal no consumió el contenido entero ({origen.Leidos} de {total} bytes).");
                    }
                    else
                        previo = await EjecutarScriptTransferenciaAsync(sesion, preparar, escritura, token, codigo => codigoPreparacion = codigo, idMarca: idDirectorio, ruta: ruta).ConfigureAwait(false);

                    string directorio = previo.Directorio ?? throw new NativeSshException("El script de preparación no dio el directorio de temporales.");
                    parcial = directorio + "/" + nombreParcial;
                    AnotarParciales(sesion, directorio, previo);
                    sesion.AnotarParcialRemoto(new ParcialRemoto(parcial, TemporalEnCurso, -1, DateTimeOffset.UtcNow));
                    if (isDirecto)
                    {
                        ComprobarSubidaDirecta(previo, huella, parcial);
                        previo.Borrar();
                    }
                    else
                    {
                        int[] pendientes = new int[huella.Trozos.Length];
                        for (int i = 0; i < pendientes.Length; i++)
                            pendientes[i] = i;
                        TrabajoTrozos trabajo = TrabajoSubida(sesion, estado, escritura, local, huella, parcial, tamanoTrozo, total, PausaEntreTrozos, EnvolverOrigenPrueba, TrozosPrueba);
                        estado.Fase = "subiendo";
                        await TransferirTrozosAsync(trabajo, pendientes, CanalesPorTransferencia, token).ConfigureAwait(false);
                        estado.Fase = "comprobando el sha256 del temporal en el servidor";
                        _ = await ComprobarSubidaAsync(sesion, trabajo, huella, parcial, escritura, token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (IsCanalRechazado(ex) && !token.IsCancellationRequested)
                {
                    // El servidor no admite otro canal (MaxSessions 1: el shell ocupa la única sesión). La escritura sigue por el
                    // shell, como antes del volcado, leyendo el archivo efímero por trozos; sin borrar nada por un canal que no hay
                    // (lo que dejara el intento lo borra la subida por el shell).
                    DepuracionInterna.Escribir($"canal rechazado, sigue por el shell: {ex.Message}");
                    anterior = parcial;
                    parcial = null;
                    isPorElShell = true;
                    nombreParcial = Guid.NewGuid().ToString("N") + ".parcial";
                    estado.Fase = "subiendo por el shell (el servidor no admite otro canal)";
                    parcial = await SubirPorElShellAsync(llamada, ruta, instantanea, local, total, nombreParcial, anterior, grupo, estado, preparacionPorElShell, plazoLlamada, creado =>
                    {
                        // La preparación por el shell ya borró lo que dejara el intento por canales.
                        if (anterior is not null)
                            sesion.OlvidarParcialRemoto(anterior);
                        anterior = null;
                        parcial = creado;
                        sesion.AnotarParcialRemoto(new ParcialRemoto(creado, TemporalEnCurso, -1, DateTimeOffset.UtcNow));
                    }, token).ConfigureAwait(false);
                }

                estado.Fase = "colocando el archivo (por la cola del shell)";
                string idMarcas = Guid.NewGuid().ToString("N");
                ScriptHerramienta colocar = isAppend
                    ? ScriptAnexado(Escapar(ruta), idMarcas, new ArgumentosScript().Huella(total, huella.Sha256, huella.Cksum, isConTamano: true), isSudo, contenido: null, origenEscapado: Escapar(parcial))
                    : ScriptColocacion(Escapar(ruta), isSudo, isOverwrite, idMarcas, new ArgumentosScript().Texto("'' '' ").Huella(total, huella.Sha256, huella.Cksum, isConTamano: true), contenido: null, origenEscapado: Escapar(parcial), isContarSaltosPrevios: isOverwrite);
                int timeoutColocacion = PlazoColocacionSegundos(total);
                if (AntesDeColocarSubidaPrueba is { } antesDeColocar)
                    await antesDeColocar().ConfigureAwait(false);
                isColocando = true;
                (Peticion colocacion, InformeEscritura informe) = await EjecutarEscrituraAsync(llamada, colocar, idMarcas, ruta, HerramientaEscritura, DescribirHerramienta(HerramientaEscritura, ruta), grupo, token, timeoutColocacion, instantanea: instantanea, cuandoOtraSesion: "mientras se subía el contenido", isConTemporal: true, informe: colocacionInterrumpida, peticionCreada: colocacionPeticion, plazoLlamada: plazoLlamada, isUltimoPaso: true).ConfigureAwait(false);
                // Por canales, el contenido no pasa por el shell (el script lo copia del temporal ya comprobado): si no cuadra al
                // colocarlo, el temporal cambió en el servidor entre la comprobación y la colocación. Por el shell, el mensaje de
                // siempre (algo del shell de la sesión alteró lo que se le pasó).
                if (colocacion.CodigoSalida == CodigoContenidoNoIntegro && !isPorElShell)
                    throw new NativeSshException($"Error: el temporal subido no tenía el tamaño o el sha256 del contenido al colocarlo (otro proceso pudo cambiarlo en el servidor entre la comprobación y la colocación). {(isAppend ? $"No se ha anexado nada a '{RutaVisible(ruta)}'." : $"No se ha modificado '{RutaVisible(ruta)}'.")} Vuelve a intentarlo.");
                ResultadoEscritura resultado = ResultadoDeEscritura(colocacion, informe, ruta, total, saltos, isAppend, isSudo);
                // Colocado: el script ya borró el temporal.
                sesion.OlvidarParcialRemoto(parcial);
                parcial = null;
                Completar(peticion, estado, resultado.Mensaje);
                return resultado;
            }
            catch (Exception ex)
            {
                // Sin ssh_cancel ni el plazo, la cancelación por el token de quien llama es una cancelación, no un error: el
                // error lo dice y el registro (ssh_status) lo guarda igual, con Finalizar.
                FinTransferenciaEnum fin = ClasificarFin(peticion, plazo);
                if (fin == FinTransferenciaEnum.Error && ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    fin = FinTransferenciaEnum.Cancelada;
                DepuracionInterna.Escribir($"escritura de un contenido volcado sin terminar ({fin}, colocando={isColocando}): {ex.GetType().Name}: {ex.Message}");
                // Un rechazo de solo lectura llega antes de enviar la orden: sin temporal conocido, la preparación no salió y no hay
                // nada que buscar por su nombre.
                bool isRechazoSoloLectura = ex.InnerException is ConexionSoloLecturaException;
                // Una orden rechazada porque la sesión de la llamada se cerró o cambió: su error ya dice que no se hizo, por qué
                // y que el archivo no se ha modificado.
                bool isOtraSesion = ex.InnerException is OtraSesionException;
                // Antes de colocar, una cancelación sin ssh_cancel, sin el plazo y sin el token de quien llama es la del cierre
                // de la sesión (ssh_disconnect): se dice esa causa (la colocación da la suya, con lo que pasó con el archivo).
                bool isCortadaPorElCierre = !isColocando && ex is OperationCanceledException && fin == FinTransferenciaEnum.Error && sesion.IsCerrada && !cancellationToken.IsCancellationRequested;
                // Ese cierre fue el descarte de una sesión que no llegó a conectarse (un ssh_disconnect): el error es el de la sesión
                // descartada (su motivo, SesionShell.MensajeCerradaDuranteLaOperacion), solo, sin el «Error al escribir… mientras se
                // subía» de una subida que nunca empezó.
                bool isDescartada = isCortadaPorElCierre && sesion.IsDescartadaPorDisconnect;
                // Por su nombre solo se busca un temporal que la preparación pudo crear: no si no llegó a enviarse (rechazada por solo
                // lectura o por otra sesión, o cancelada en la cola del shell), si el shell la rechazó sin ejecutarla
                // (Peticion.IsNoEjecutada) ni si terminó con un código de antes de crear nada.
                bool isPreparacionSinTemporal = isPorElShell
                    ? preparacionPorElShell.Value is not { IsComandoEnviado: true } or { IsNoEjecutada: true } or { IsFinalizada: true, CodigoSalida: CodigoPreparacionDestinoDirectorio or CodigoPreparacionDestinoExiste or CodigoPreparacionSinDirectorio }
                    : codigoPreparacion is CodigoPreparacionDestinoDirectorio or CodigoPreparacionDestinoExiste or CodigoPreparacionSinDirectorio;
                string? porNombre = nombreParcial is null || (parcial is null && (isRechazoSoloLectura || isPreparacionSinTemporal)) ? null : PorNombre(opciones.PrefijoParciales, nombreParcial);
                bool hasTemporal = parcial is not null || anterior is not null;
                // Con el archivo ya colocado, el script borraba el temporal justo después: si no se puede borrar, pudo quedar o no.
                bool isColocado = isColocando && colocacionInterrumpida.Value is { IsContenidoColocado: true };
                string? condicion = CondicionDeLoSubido(colocacionPeticion.Value, colocacionInterrumpida.Value, isAppend);
                string restos = isPorElShell
                    ? await BorrarParcialPorElShellAsync(llamada, ruta, parcial, porNombre, grupo, isColocado, condicion).ConfigureAwait(false)
                    : await BorrarParcialEscrituraAsync(sesion, parcial, porNombre, isColocado, condicion).ConfigureAwait(false);
                if (anterior is not null)
                    restos = $"{await BorrarAnteriorAsync(llamada, ruta, anterior, grupo).ConfigureAwait(false)} {restos}".TrimEnd();
                // Con el contenido ya en el servidor, un rechazo por solo lectura dice lo que llegó, como el de una subida (no hay
                // reanudación: aquí el temporal se intenta borrar también si solo no se pudo comprobar, aunque no se borra si la
                // conexión va a un destino de solo lectura o no se puede comprobar si va).
                bool isDetenidaPorSoloLectura = hasTemporal && isRechazoSoloLectura;
                string motivo = isCortadaPorElCierre ? sesion.MensajeCerradaDuranteLaOperacion : isDetenidaPorSoloLectura ? DetenidaPorSoloLectura(ex, HerramientaEscritura, estado, ruta) : MensajeCitado(ex, sesion.Secretos);
                // El rechazo de solo lectura de la escritura por el shell ya dice que el archivo no se ha modificado: no se repite.
                string causa = ConPunto(isPorElShell || isDetenidaPorSoloLectura || isCortadaPorElCierre ? motivo : MensajeDe(ex, secretos: sesion.Secretos));
                string sinModificar = causa.Contains($"'{RutaVisible(ruta)}' no se ha modificado", StringComparison.Ordinal) ? string.Empty : $" No se ha modificado '{RutaVisible(ruta)}'.";
                // La colocación ya da su error de ssh_write_file (lo que pasó con el archivo); antes de colocar, no se tocó.
                // Si ya ocurrió un fallo real (ex no es OperationCanceledException) aunque coincida con ssh_cancel o el plazo,
                // se conserva la causa junto con el estado interrumpido.
                string mensaje = (isColocando || isOtraSesion || isDescartada
                    ? $"{motivo} {restos}"
                    : (ex is OperationCanceledException && !isCortadaPorElCierre) || fin != FinTransferenciaEnum.Error
                    ? $"La escritura en '{RutaVisible(ruta)}' no terminó (estado: {EstadoDe(fin)}; petición {peticion.IdTexto}) mientras se subía el contenido al servidor, antes de colocarlo: no se ha modificado '{RutaVisible(ruta)}'.{(ex is OperationCanceledException ? string.Empty : $" {causa}")} {restos}"
                    : isPorElShell
                    ? $"Error al escribir en '{RutaVisible(ruta)}': el servidor no admitió otro canal (por ejemplo, MaxSessions 1 o todos ocupados) y la subida del contenido por el shell también falló: {causa}{sinModificar} {restos}"
                    : $"Error al escribir en '{RutaVisible(ruta)}' mientras se subía el contenido al servidor, antes de colocarlo: {causa}{sinModificar} {restos}").TrimEnd();
                await AntesDeFinalizarCorteAsync(peticion).ConfigureAwait(false);
                Finalizar(peticion, fin, mensaje);
                if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(mensaje, ex, cancellationToken);
                throw new NativeSshException(mensaje, ex);
            }
            finally
            {
                huellaCalculada?.Borrar();
            }
        }

        // Contenido de cada orden de la subida por el shell: su base64 (~683 KiB) viaja en las líneas de datos del lanzador, como
        // el de una escritura pequeña, en bytes que se ponen a cero (ScriptHerramienta.Crear); nunca en un string.
        private const int TrozoPorElShell = 512 * 1024;

        // Lo que ssh_status dice del temporal de una escritura de un contenido volcado: mientras se sube y se coloca, y si no
        // se pudo borrar tras un fallo.
        private const string TemporalEnCurso = "(temporal de un ssh_write_file en curso)";
        private const string TemporalSinTerminar = "(temporal de un ssh_write_file que no terminó)";

        // Solo para pruebas: se llama antes de cada orden de trozo de la subida por el shell, con la ruta del temporal y el
        // desplazamiento del trozo (p. ej. para cambiar el temporal y que la orden falle o se quede esperando).
        internal Func<string, long, Task>? AntesDeOrdenPorElShellPrueba { get; init; }

        // Solo para pruebas: se llama justo antes de tomar la instantánea del directorio de una escritura volcada, con la
        // transferencia ya registrada en la sesión de la llamada (p. ej. para que la configuración de ssh lleve el destino a otra).
        internal Func<Task>? AntesDeInstantaneaVolcadoPrueba { get; init; }

        // Solo para pruebas: el plazo de cada orden de la subida por el shell (por defecto, el de ssh_write_file).
        internal TimeSpan? PlazoOrdenPorElShellPrueba { get; init; }

        // Si la excepción (o alguna interna) es un canal que el servidor rechazó (MaxSessions).
        private static bool IsCanalRechazado(Exception? ex)
        {
            for (; ex is not null; ex = ex.InnerException)
                if (ex is CanalRechazadoException)
                    return true;
            return false;
        }

        // Subida por el shell (sin canales aparte): el script de preparación (sin barrer) y, por trozos de TrozoPorElShell
        // leídos del archivo efímero, su base64 anexado al temporal. Cada orden va por la cola del shell como una petición
        // interna de la escritura (ssh_status), con la comprobación de solo lectura de siempre. Lo que dejara el intento por
        // canales ('anterior') se borra en la misma orden de preparación. La colocación comprueba después el tamaño y el
        // sha256 del temporal. Devuelve la ruta del temporal; alCrear la recibe en cuanto la preparación la da, antes de subir
        // nada (así, un fallo a mitad dice dónde quedó y ssh_status lo lista). Todas las órdenes van atadas a la sesión de la
        // llamada, la de la transferencia: si el destino ya lleva a otra, se rechazan sin enviarlas (EjecutarPorElShellAsync).
        // preparacion: recibe la petición de la preparación en cuanto se crea. Hasta que la preparación no da el temporal, lo
        // único subido es lo que dejara el intento por canales ('anterior'): sin él, un rechazo por otra sesión no habla de
        // ningún temporal.
        private async Task<string> SubirPorElShellAsync(SesionDeLlamada llamada, string ruta, InstantaneaDirectorio? instantanea, SafeFileHandle local, long total, string nombreParcial, string? anterior, Guid grupo, EstadoTransferencia estado, StrongBox<Peticion?> preparacion, PlazoLlamada plazoLlamada, Action<string> alCrear, CancellationToken token)
        {
            DepuracionInterna.Escribir($"ruta={ruta} bytes={total} anterior={anterior ?? "-"}");
            string idDirectorio = CrearIdMarca();
            string preparar = ConstruirScriptPrepararSubida(ruta, opciones.PrefijoParciales, nombreParcial, total, opciones.TamanoTrozoTransferencia, isSobrescribir: true, isBarrer: false, (int)opciones.AntiguedadBarridoParciales.TotalMinutes, isComprobarDestino: false, idMarca: idDirectorio);
            if (anterior is not null)
                preparar = $"command rm -f -- {Escapar(anterior)}\n{preparar}";
            // La preparación solo usa rutas absolutas (el directorio de temporales), pero con una ruta relativa (con instantánea)
            // exige el directorio de trabajo de la llamada: si ya no existe, la colocación no se podría hacer y no se sube nada.
            string salida = await EjecutarPorElShellAsync(llamada, ruta, EnvolverEnBash(preparar, isSudo: false, string.Empty), grupo, "la preparación", token, isConTemporal: anterior is not null, peticionCreada: preparacion, instantanea: instantanea, plazoLlamada: plazoLlamada, isConSalida: true).ConfigureAwait(false);
            long ordenes = (total + TrozoPorElShell - 1) / TrozoPorElShell;
            string parcial = (InterpretarScript(salida, idDirectorio).Directorio ?? throw new NativeSshException($"El script de preparación no dio el directorio de temporales: {InformeEscritura.AcotarSalidaDelScript(salida.Trim())}")) + "/" + nombreParcial;
            alCrear(parcial);
            byte[] trozo = PoolFijado.Alquilar(TrozoPorElShell);
            try
            {
                for (long desde = 0; desde < total; desde += TrozoPorElShell)
                {
                    int longitud = (int)Math.Min(TrozoPorElShell, total - desde);
                    int leidos = 0;
                    while (leidos < longitud)
                    {
                        int n = RandomAccess.Read(local, trozo.AsSpan(leidos, longitud - leidos), desde + leidos);
                        leidos += n > 0 ? n : throw new NativeSshException($"El archivo efímero del contenido terminó antes de tiempo ({desde + leidos} de {total} bytes).");
                    }

                    if (AntesDeOrdenPorElShellPrueba is { } antes)
                        await antes(parcial, desde).ConfigureAwait(false);
                    ScriptHerramienta anexar = EnvolverEnBash("command base64 -d >> \"$1\" || exit 1", isSudo: false, Escapar(parcial), trozo.AsSpan(0, longitud));
                    string orden = $"la orden {((desde / TrozoPorElShell) + 1).ToString(CultureInfo.InvariantCulture)} de {ordenes.ToString(CultureInfo.InvariantCulture)}";
                    _ = await EjecutarPorElShellAsync(llamada, ruta, anexar, grupo, orden, token, plazoLlamada: plazoLlamada).ConfigureAwait(false);
                    estado.Sumar(longitud);
                }
            }
            finally
            {
                PoolFijado.Devolver(trozo);
            }

            return parcial;
        }

        // Una orden de la subida por el shell; su salida si termina con 0, o un error con lo que escribió.
        // que: qué orden es ('la preparación', 'la orden 2 de 4', 'el borrado del temporal'), para su error si no termina: el
        // suyo, no el de la colocación del archivo, que no ha empezado. Va atada a la sesión de la llamada (la de la
        // transferencia): si el destino ya lleva a otra, se rechaza sin enviarla, con el error de otra sesión
        // (OtraSesionException dentro); con isEnEsaSesion, en ella aunque el destino lleve a otra, mientras siga abierta (el
        // borrado de su temporal).
        // isConTemporal: ya hay algo subido a la sesión (el error de otra sesión lo dice: MensajeSesionDeLaSubida); peticionCreada:
        // recibe la petición en cuanto se crea. Sin instantánea (por defecto): la orden va sobre el temporal (ruta absoluta) y no
        // depende del directorio de trabajo, aunque el modelo pidiera una ruta relativa (el borrado del temporal se hace aunque
        // ese directorio ya no exista); con ella, la de la llamada, exige ese directorio (la preparación). isConSalida: quien llama usa su
        // salida; si native_ssh la descartó antes de leerla, es un error, como si la orden falló (su salida es el porqué).
        private async Task<string> EjecutarPorElShellAsync(SesionDeLlamada llamada, string ruta, ScriptHerramienta script, Guid grupo, string que, CancellationToken token, bool isEnEsaSesion = false, bool isConTemporal = true, StrongBox<Peticion?>? peticionCreada = null, InstantaneaDirectorio? instantanea = null, PlazoLlamada? plazoLlamada = null, bool isConSalida = false)
        {
            int? plazo = PlazoOrdenPorElShellPrueba is { } forzado ? (int)Math.Ceiling(forzado.TotalSeconds) : null;
            (Peticion orden, _) = await EjecutarEscrituraAsync(llamada, script, Guid.NewGuid().ToString("N"), ruta, HerramientaEscritura, DescribirHerramienta(HerramientaEscritura, ruta, "subida por el shell"), grupo, token, plazo, (peticion, estado) => $"{char.ToUpperInvariant(que[0])}{que[1..]} de la subida por el shell no terminó (estado: {estado}; petición {peticion.IdTexto}).", cuandoOtraSesion: "mientras se subía el contenido", isConTemporal: isConTemporal, isEnEsaSesion: isEnEsaSesion, peticionCreada: peticionCreada, instantanea: instantanea, plazoLlamada: plazoLlamada).ConfigureAwait(false);
            string salida = ReconstruirSalida(orden, out SalidaLeidaEnum leida);
            if (leida == SalidaLeidaEnum.Descartada && (isConSalida || orden.CodigoSalida != 0) && orden.CodigoSalida != CodigoEnvioHerramientaIncompleto)
                throw new NativeSshException($"{char.ToUpperInvariant(que[0])}{que[1..]} de la subida por el shell terminó con el código {orden.CodigoSalida}, pero {PorQueSinSalida(llamada.Sesion)}.");
            // El 79 del lanzador (no le llegó entero el envío: no hizo nada) se dice como en las demás herramientas; lo que no se
            // hizo con el archivo lo añade quien llama. La salida, acotada (AcotarSalidaDelScript).
            return orden.CodigoSalida == 0
                ? salida
                : orden.CodigoSalida == CodigoEnvioHerramientaIncompleto
                ? throw new NativeSshException(MensajeEnvioHerramientaIncompleto(string.Empty))
                : throw new NativeSshException($"La orden de la subida por el shell terminó con el código {orden.CodigoSalida}: {InformeEscritura.AcotarSalidaDelScript(salida.Trim())}");
        }

        // El temporal de una subida por el shell que no se colocó, fuera, también por el shell (no hay otro canal) y solo en la
        // sesión en que se subió, aunque el destino ya lleve a otra, por el shell que ya tiene abierto en su conexión viva: con
        // la sesión cerrada, la conexión caída o el shell perdido no se envía nada (ni se abre otra sesión ni se vuelve a
        // conectar ni se abre otro shell: Peticion.IsSinReabrir) y el temporal queda; tampoco si la conexión del shell va a un
        // destino de solo lectura (la petición lleva la herramienta de escritura: la sesión lo comprueba antes de enviarla).
        // Devuelve lo que hay que añadir al mensaje: nada si se borró; si no, dónde quedó.
        // isQuizaBorrado: la colocación se cortó con el archivo ya colocado (SinBorrar). condicion: CondicionDeLoSubido.
        private async Task<string> BorrarParcialPorElShellAsync(SesionDeLlamada llamada, string ruta, string? parcial, string? porNombre, Guid grupo, bool isQuizaBorrado = false, string? condicion = null) =>
            (await BorrarParcialPorElShellConEstadoAsync(llamada, ruta, parcial, porNombre, grupo, isQuizaBorrado, condicion).ConfigureAwait(false)).Restos;

        // Lo mismo, y si el borrado se envió y no terminó con su código (IsEnviadoSinTerminar: pudo borrarse o no).
        private async Task<(string Restos, bool IsEnviadoSinTerminar)> BorrarParcialPorElShellConEstadoAsync(SesionDeLlamada llamada, string ruta, string? parcial, string? porNombre, Guid grupo, bool isQuizaBorrado = false, string? condicion = null)
        {
            if (parcial is null && porNombre is null)
                return (string.Empty, false);

            SesionShell sesion = llamada.Sesion;
            ConexionSoloLecturaException? soloLectura = null;
            bool isEnviadoSinTerminar = false;
            if (!sesion.IsCerrada && sesion.IsConectada)
            {
                StrongBox<Peticion?> borrado = new();
                try
                {
                    using CancellationTokenSource limite = new(TimeSpan.FromSeconds(30));
                    _ = await EjecutarPorElShellAsync(llamada, ruta, EnvolverEnBash(parcial is null ? porNombre! : ConstruirScriptBorrar(parcial), isSudo: false, string.Empty), grupo, "el borrado del temporal", limite.Token, isEnEsaSesion: true, peticionCreada: borrado).ConfigureAwait(false);
                    if (parcial is not null)
                        sesion.OlvidarParcialRemoto(parcial);
                    return (string.Empty, false);
                }
                catch (Exception ex)
                {
                    // Flujo normal en un camino de error: lo que no se pudo borrar se dice abajo (dónde quedó), sin tapar el error original.
                    DepuracionInterna.Escribir($"no se pudo borrar por el shell el temporal {parcial ?? "(por su nombre)"}: {ex.GetType().Name}: {ex.Message}");
                    soloLectura = ex.InnerException as ConexionSoloLecturaException;
                    // El rm ya enviado al shell que no terminó con su código (lo cortó el cierre de la sesión, un ssh_reset_shell, la
                    // caída de la conexión o su plazo) pudo ejecutarse antes del corte, o no; uno que terminó con su código, o que la
                    // puerta del protocolo rechazó sin ejecutarlo (IsNoEjecutada), no se ejecutó o falló. Antes se daba siempre por
                    // no hecho: «Sigue en ese servidor» de un temporal que ya no estaba.
                    isEnviadoSinTerminar = borrado.Value is { IsEnvioIniciado: true, IsNoEjecutada: false } enviado && enviado.Estado != EstadoPeticionEnum.Completado;
                    condicion = borrado.Value is { Estado: EstadoPeticionEnum.Completado, CodigoSalida: CodigoBorradoFallido } ? null : condicion;
                }
            }

            return (parcial is null
                ? SinComprobarSiQuedo(sesion, soloLectura)
                : isEnviadoSinTerminar && !isQuizaBorrado
                ? BorradoSinTerminar(sesion, parcial, "se envió al shell")
                : SinBorrar(sesion, parcial, isQuizaBorrado, soloLectura, condicion), isEnviadoSinTerminar);
        }

        // Con qué condición sigue en el servidor lo subido que no se borró. El script de la colocación lo borra en cuanto coloca el
        // archivo (o anexa el contenido): si esa orden llegó al shell y se cortó sin que volviera su anuncio final (se lo llevó el
        // Ctrl+C, cayó la conexión, se cerró el shell o, al anexar, no lo hay), no se sabe si lo hizo. null, sigue ahí seguro: el
        // script anunció cómo terminó, salió con un error suyo (y se leyó lo que anunció) o no se ejecutó.
        private static string? CondicionDeLoSubido(Peticion? colocacion, InformeEscritura? informe, bool isAppend) =>
            colocacion is null or { IsNoEjecutada: true } || (colocacion is { Estado: EstadoPeticionEnum.Completado, CodigoSalida: not 0 } && informe is not { PorQueSinSalida: not null }) || informe is { IsFinalRecibido: true } || IsInterrumpidaSinEnviar(colocacion) || IsNoEnviadaAlShell(colocacion) ? null
            : isAppend ? "el contenido no llegó a anexarse entero"
            : "el archivo no llegó a colocarse";

        // 'frase', lo que se dice de lo subido que sigue en el servidor, con esa condición delante (null: sin ella).
        private static string ConCondicion(string? condicion, string frase) => condicion is null
            ? frase
            : $"{(char.IsUpper(frase[0]) ? "Si" : "si")} {condicion}, {char.ToLowerInvariant(frase[0])}{frase[1..]}";

        // El temporal 'parcial' de una sesión ya cerrada, que no se borra (no se abre otra sesión ni se vuelve a conectar).
        private static string TemporalEnSesionCerrada(SesionShell sesion, string parcial, string? condicion) =>
            $"No se pudo borrar lo subido ({RutaVisible(parcial)}): la sesión con {sesion.Destino.Clave} en la que se subió ya se cerró y native_ssh no abre otra para borrarlo. {ConCondicion(condicion, "Sigue")} en ese servidor (solo de tu usuario), ssh_status no lo lista y {LimpiezaTemporales}.";

        // El temporal 'parcial' cuyo borrado por un canal cortó el cierre de su sesión con la apertura ya pedida
        // (CanalCortadoPorElCierreException): pudo borrarse o no, y ya no hay sesión que lo liste.
        private static string TemporalCortadoPorElCierre(SesionShell sesion, string parcial) =>
            $"No se pudo comprobar si se borró lo subido ({RutaVisible(parcial)}): la sesión con {sesion.Destino.Clave} se cerró con el borrado ya en marcha. Si sigue en el servidor, {LimpiezaTemporales} (ssh_status no lo lista: la sesión con {sesion.Destino.Clave} en la que se subió ya se cerró).";

        private static bool IsCortadoPorElCierre(Exception ex) => ex is NativeSshException { InnerException: CanalCortadoPorElCierreException };

        // El canal del borrado terminó sin resultado con la orden ya pedida (venció su límite local o cayó la conexión): pudo
        // borrarse o no.
        private static bool IsPedidoSinResultado(Exception ex) => ex is NativeSshException { IsOrdenPedidaSinResultado: true };

        // El temporal 'parcial' cuyo borrado se mandó ('como': «se envió al shell», «se pidió por un canal aparte») y no terminó con
        // su resultado: pudo borrarse o no. Con la sesión cerrada, lo de TemporalCortadoPorElCierre; abierta, quien llama lo anota
        // (ssh_status lo lista).
        private static string TemporalBorradoSinTerminar(SesionShell sesion, string parcial, string como) => sesion.IsCerrada
            ? TemporalCortadoPorElCierre(sesion, parcial)
            : $"No se pudo comprobar si se borró lo subido ({RutaVisible(parcial)}): el borrado {como} y no terminó{(sesion.IsConectada ? string.Empty : $", y la conexión de la sesión con {sesion.Destino.Clave} cayó")}. Si sigue en el servidor, es solo de tu usuario, ssh_status lo lista y {LimpiezaTemporales}.";

        // TemporalBorradoSinTerminar de una escritura: con la sesión abierta, la sesión lo anota.
        private static string BorradoSinTerminar(SesionShell sesion, string parcial, string como)
        {
            if (!sesion.IsCerrada)
                sesion.AnotarParcialRemoto(new ParcialRemoto(parcial, TemporalSinTerminar, -1, DateTimeOffset.UtcNow));
            return TemporalBorradoSinTerminar(sesion, parcial, como);
        }

        // El temporal 'parcial' de una colocación que se cortó con el archivo ya colocado y que no se pudo borrar: el script lo
        // borra justo después de colocar, así que pudo quedar o no. Con la sesión abierta, ssh_status lo lista. soloLectura: no
        // se borró porque la conexión de la sesión va a un destino de solo lectura (o no se pudo comprobar si va).
        private static string TemporalQuizaQueda(SesionShell sesion, string parcial, ConexionSoloLecturaException? soloLectura = null)
        {
            bool isCerrada = sesion.IsCerrada;
            if (!isCerrada)
                sesion.AnotarParcialRemoto(new ParcialRemoto(parcial, TemporalSinTerminar, -1, DateTimeOffset.UtcNow));
            string porQue = isCerrada ? $", y la sesión con {sesion.Destino.Clave} en la que se subió ya se cerró"
                : soloLectura is not null ? $", y {NoSeBorraEnSoloLectura(sesion, soloLectura)}"
                : sesion.IsConectada ? string.Empty
                : $", y la conexión de la sesión con {sesion.Destino.Clave} cayó";
            return $"El temporal de la subida ({RutaVisible(parcial)}) pudo quedar en el servidor: la colocación se cortó con el archivo ya colocado, antes o después de borrarlo{porQue}. Si quedó, es solo de tu usuario, ssh_status {(isCerrada ? "no lo lista" : "lo lista")} y {LimpiezaTemporales}.";
        }

        // Por qué no se borra lo que native_ssh dejó en el servidor cuando la conexión de la sesión va a un destino de solo
        // lectura, o no se pudo comprobar si va (SesionShell.ExigirConexionParaBorrarAsync, o la sesión antes de enviar por el
        // shell): esa conexión pudo rehacerla otra herramienta a una dirección protegida, o ssh_set_readonly proteger la suya.
        private static string NoSeBorraEnSoloLectura(SesionShell sesion, ConexionSoloLecturaException soloLectura) => soloLectura.IsSinComprobar
            ? $"no se pudo comprobar si la conexión de la sesión con {sesion.Destino.Clave} va a un destino de solo lectura y native_ssh no borra nada sin comprobarlo"
            : $"la conexión de la sesión con {sesion.Destino.Clave} va a un destino de solo lectura y native_ssh no borra nada en él";

        // El temporal 'parcial' que no se borra por eso: sigue en el servidor en que se subió y la sesión lo anota.
        private static string TemporalEnSoloLectura(SesionShell sesion, string parcial, ConexionSoloLecturaException soloLectura, string? condicion) =>
            $"No se ha borrado lo subido ({RutaVisible(parcial)}): {NoSeBorraEnSoloLectura(sesion, soloLectura)}. {ConCondicion(condicion, "Sigue")} en el servidor en que se subió (solo de tu usuario), ssh_status lo lista y {LimpiezaTemporales}.";

        // El temporal que la preparación pudo crear sin decir dónde, que no se pudo borrar por su nombre.
        private static string SinComprobarSiQuedo(SesionShell sesion, ConexionSoloLecturaException? soloLectura) => soloLectura is null
            ? $"No se pudo comprobar si quedó el temporal de la subida: si quedó, está en /var/tmp/native_ssh-<tu usuario>/subidas, es solo de tu usuario y {LimpiezaTemporales}."
            : $"No se pudo comprobar si quedó el temporal de la subida ({NoSeBorraEnSoloLectura(sesion, soloLectura)}): si quedó, está en /var/tmp/native_ssh-<tu usuario>/subidas, es solo de tu usuario y {LimpiezaTemporales}.";

        // El temporal 'parcial' de una sesión abierta cuya conexión cayó: no se borra (no se vuelve a conectar para eso).
        private static string TemporalSinConexion(SesionShell sesion, string parcial, string? condicion) =>
            $"No se pudo borrar lo subido ({RutaVisible(parcial)}): la conexión de la sesión con {sesion.Destino.Clave} en la que se subió cayó y native_ssh no vuelve a conectar para borrarlo. {ConCondicion(condicion, "Sigue")} en ese servidor (solo de tu usuario), ssh_status lo lista y {LimpiezaTemporales}.";

        // Lo que se dice del temporal 'parcial' que no se pudo borrar. Con la sesión abierta, sigue en ella y ssh_status lo lista
        // (también si su conexión cayó, que se dice); cerrada, ya no hay sesión que lo anote ni que lo borre: se dice en qué
        // servidor queda.
        // isQuizaBorrado: la colocación se cortó con el archivo ya colocado; el temporal pudo quedar o no (TemporalQuizaQueda).
        // soloLectura: no se borró porque la conexión de la sesión va a un destino de solo lectura (o no se pudo comprobar si va).
        // condicion: con cuál sigue ahí (CondicionDeLoSubido).
        private static string SinBorrar(SesionShell sesion, string parcial, bool isQuizaBorrado = false, ConexionSoloLecturaException? soloLectura = null, string? condicion = null)
        {
            if (isQuizaBorrado)
                return TemporalQuizaQueda(sesion, parcial, soloLectura);
            if (sesion.IsCerrada)
                return TemporalEnSesionCerrada(sesion, parcial, condicion);
            sesion.AnotarParcialRemoto(new ParcialRemoto(parcial, TemporalSinTerminar, -1, DateTimeOffset.UtcNow));
            return soloLectura is not null ? TemporalEnSoloLectura(sesion, parcial, soloLectura, condicion)
                : sesion.IsConectada
                ? $"No se pudo borrar lo subido ({RutaVisible(parcial)}): {ConCondicion(condicion, "sigue")} en el servidor (solo de tu usuario), ssh_status lo lista y {LimpiezaTemporales}."
                : TemporalSinConexion(sesion, parcial, condicion);
        }

        // El temporal del intento por canales cuando la preparación por el shell no llegó a borrarlo: primero por el shell y, si
        // no se pudo, por un canal de control (quizá ya haya sitio para él). Ninguno de los dos borra si la conexión va a un
        // destino de solo lectura o no se puede comprobar si va.
        private async Task<string> BorrarAnteriorAsync(SesionDeLlamada llamada, string ruta, string anterior, Guid grupo)
        {
            SesionShell sesion = llamada.Sesion;
            (string restos, bool isEnviadoSinTerminar) = await BorrarParcialPorElShellConEstadoAsync(llamada, ruta, anterior, null, grupo).ConfigureAwait(false);
            if (restos.Length > 0)
            {
                restos = await BorrarParcialEscrituraAsync(sesion, anterior, null).ConfigureAwait(false);
                // El borrado por el shell, ya enviado, pudo hacerlo: si el canal tampoco lo borra (con la sesión ya cerrada, ni lo
                // intenta), no se puede decir que sigue en el servidor.
                if (restos.Length > 0 && isEnviadoSinTerminar)
                    restos = BorradoSinTerminar(sesion, anterior, "se envió al shell");
            }

            return restos.Length > 0 ? restos : $"Se borró lo subido ({RutaVisible(anterior)}).";
        }

        // El temporal escrito por el canal de preparación (un solo trozo): su tamaño y su sha256 (si el servidor tiene suma)
        // deben ser los del contenido; si no, no se coloca (no se reenvía: el contenido llega entero en cada llamada).
        private static void ComprobarSubidaDirecta(InformeScript informe, HuellaArchivo huella, string parcial)
        {
            if (informe.Tamano != huella.Tamano)
                throw new NativeSshException($"Para el temporal subido ({RutaVisible(parcial)}) el servidor dio {informe.DescribirTamano()}, y el contenido mide {huella.Tamano} bytes: no llegó entero. No se ha colocado nada.");
            if (informe.HasSuma && !informe.Sha256.AsSpan().SequenceEqual(huella.Sha256))
                throw new NativeSshException($"El sha256 del temporal subido ({RutaVisible(parcial)}) no es el del contenido ('{informe.Sha256Hex ?? informe.SumaVisible}'): no llegó íntegro. No se ha colocado nada.");
        }

        private static string EstadoDe(FinTransferenciaEnum fin) => fin switch
        {
            FinTransferenciaEnum.Cancelada => nameof(EstadoPeticionEnum.Cancelado),
            FinTransferenciaEnum.Plazo => nameof(EstadoPeticionEnum.TiempoAgotado),
            FinTransferenciaEnum.Error => nameof(EstadoPeticionEnum.Error),
            _ => throw new ArgumentOutOfRangeException(nameof(fin), fin, null)
        };

        // El temporal de una escritura que no se colocó, fuera (no hay reanudación: el contenido llega entero en cada llamada).
        // Devuelve lo que hay que añadir al mensaje: nada si se borró; si no, dónde quedó.
        // porNombre: el script que lo borra por su nombre, para cuando el script de preparación pudo crearlo sin llegar a
        // decir dónde (cortado mientras se ejecutaba): el nombre es propio de esta escritura.
        private static async Task<string> BorrarParcialEscrituraAsync(SesionShell sesion, string? parcial, string? porNombre, bool isQuizaBorrado = false, string? condicion = null)
        {
            if (parcial is null && porNombre is null)
                return string.Empty;

            // Cerrada o con la conexión caída, no se vuelve a conectar (EjecutarExecControlAsync): no hay por dónde borrarlo. Con la
            // conexión a un destino de solo lectura (o sin poder comprobarlo), el canal de control no envía nada.
            ConexionSoloLecturaException? soloLectura = null;
            bool isCortadoEnVuelo = false;
            bool isPedidoSinResultado = false;
            if (!sesion.IsCerrada && sesion.IsConectada)
                try
                {
                    using CancellationTokenSource limite = new(TimeSpan.FromSeconds(30));
                    ResultadoCanalExec resultado = await sesion.EjecutarExecControlAsync(parcial is null ? porNombre! : ConstruirScriptBorrar(parcial), PlazoBorradoParcial, limite.Token).ConfigureAwait(false);
                    // Solo importa su código.
                    int? codigo = resultado.CodigoSalida;
                    resultado.Borrar();
                    if (codigo == 0)
                    {
                        // Como en el camino por el shell, el mensaje no habla del temporal si ya no está.
                        if (parcial is not null)
                            sesion.OlvidarParcialRemoto(parcial);
                        return string.Empty;
                    }

                    condicion = codigo == CodigoBorradoFallido ? null : condicion;
                    DepuracionInterna.Escribir($"rm del temporal con código {codigo}");
                }
                catch (Exception ex)
                {
                    // En un camino de error (p. ej. con la conexión caída, que puede lanzar excepciones de SSH.NET): cualquier fallo
                    // del borrado se dice en el mensaje, sin perder el error original ni dejar la petición sin finalizar.
                    DepuracionInterna.Escribir($"no se pudo borrar el temporal {parcial ?? "(por su nombre)"}: {ex.GetType().Name}: {ex.Message}");
                    soloLectura = ex.InnerException as ConexionSoloLecturaException;
                    isCortadoEnVuelo = IsCortadoPorElCierre(ex);
                    isPedidoSinResultado = IsPedidoSinResultado(ex);
                }

            return parcial is null
                ? soloLectura is null
                    ? $"No se pudo comprobar si el servidor llegó a crear el temporal de la subida: si quedó, está en /var/tmp/native_ssh-<tu usuario>/subidas, es solo de tu usuario y {LimpiezaTemporales}."
                    : $"No se pudo comprobar si el servidor llegó a crear el temporal de la subida ({NoSeBorraEnSoloLectura(sesion, soloLectura)}): si quedó, está en /var/tmp/native_ssh-<tu usuario>/subidas, es solo de tu usuario y {LimpiezaTemporales}."
                : isCortadoEnVuelo && !isQuizaBorrado && sesion.IsCerrada
                ? TemporalCortadoPorElCierre(sesion, parcial)
                : isPedidoSinResultado && !isQuizaBorrado
                ? BorradoSinTerminar(sesion, parcial, "se pidió por un canal aparte")
                : SinBorrar(sesion, parcial, isQuizaBorrado, soloLectura, condicion);
        }

        // Borra el temporal 'nombre' del directorio de temporales del usuario (<prefijo>-<usuario>/subidas), si existe.
        private static string PorNombre(string prefijo, string nombre) => PlantillaBash.Crear($$"""
            u=$(command id -un 2>/dev/null) || exit 1
            case $u in ''|*/*|.|..) exit 1 ;; esac
            command rm -f -- {{Escapar(prefijo)}}-"$u"/subidas/{{Escapar(nombre)}} || exit 1
            """);
    }
}
