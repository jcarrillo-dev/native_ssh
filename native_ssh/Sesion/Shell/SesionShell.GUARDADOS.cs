using System.Globalization;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;

namespace NativeSsh.Sesion.Shell
{
    public sealed partial class SesionShell
    {
        // Plazo de la limpieza en el servidor; el local es algo mayor (MargenLimiteLocalExec) y acota también ssh_disconnect.
        private static readonly TimeSpan PlazoLimpiezaGuardados = TimeSpan.FromSeconds(2);

        // Plazo de la lectura de la vista previa (un canal exec corto, como el de ssh_read_file).
        private static readonly TimeSpan PlazoVistaPrevia = TimeSpan.FromSeconds(5);

        // guardarSalida, tras el comando (terminado o interrumpido): suelta lo que el filtro de marcas retenía.
        private void TerminarGuardado(Peticion peticion)
        {
            if (peticion.FiltroGuardado is not { } filtro)
                return;

            lock (_candadoProceso)
                filtro.Vaciar();
        }

        // Un archivo de guardarSalida creado en ese shell (FiltroMarcasGuardado.AlCrearArchivo): lo que dicen ssh_reset_shell y
        // ssh_disconnect que borran. Si ssh_reset_shell ya se había llevado el shell de la lista, vuelve a ella (el envoltorio
        // pudo crear el archivo después) y lo borra el cierre.
        private void ContarArchivoGuardado(Guid idShell)
        {
            lock (_candadoGuardados)
                _shellsConGuardado[idShell] = _shellsConGuardado.GetValueOrDefault(idShell) + 1;
        }

        // La vista previa de guardarSalida (las primeras líneas del archivo) se lee por un canal exec, fuera del terminal: nada
        // de lo que hay en el archivo viaja por el shell. Nunca si la petición tiene un secreto de ssh_input propio (uno de
        // menos de SecretosSesion.MinBytes, o uno que la sesión, ya cerrada, no pudo registrar: el archivo no pasa por el
        // enmascarado; los de la sesión se tapan al componer la vista), ni de otra ruta que la de este shell y esta petición.
        // Se compone aquí, una vez, con los secretos que la sesión tiene ahora (SalidaGuardada.ComponerVistaPrevia), y se guarda
        // solo el texto ya tapado: antes se guardaba una copia de lo leído, sin fijar ni poner a cero, que la petición retenía
        // hasta 30 min (también tras ssh_disconnect) y que cada respuesta volvía a copiar para componerla. Uno que se registre
        // después lo tapa la frontera (FiltroTapado) mientras la sesión siga abierta. Si no se puede leer, el aviso lo dice.
        // El mismo canal mira si queda sitio donde se guardó (SalidaGuardada.CodigoSinEspacio); con un secreto propio o cero
        // líneas, solo eso, sin leer nada del archivo.
        private async Task LeerVistaPreviaAsync(Peticion peticion, FiltroMarcasGuardado filtro, InformeGuardado informe, ShellAbierto canal)
        {
            if (informe.Lineas is not { } lineas || informe.Archivo is not { } archivo)
                return;

            bool isSoloEspacio = peticion.Salida.HasSecretos || lineas <= 0;
            if (!SalidaGuardada.IsRutaEsperada(archivo, _opciones.PrefijoGuardado, canal.IdGuardado, peticion.IdTexto))
            {
                filtro.FijarVistaPrevia(null, "la ruta que dio el shell no es la de este comando");
                return;
            }

            try
            {
                ResultadoCanalExec lectura = await EjecutarExecAsync(isSoloEspacio ? SalidaGuardada.ScriptEspacio(archivo) : SalidaGuardada.ScriptVistaPrevia(archivo), PlazoVistaPrevia, CancellationToken.None).ConfigureAwait(false);
                // Lo que dio el canal (el principio de la salida guardada), a cero después.
                try
                {
                    bool isSinEspacio = lectura.CodigoSalida is SalidaGuardada.CodigoSinEspacio or (SalidaGuardada.CodigoSinEspacio + SalidaGuardada.CodigoVistaPreviaCortada);
                    int? codigo = isSinEspacio ? lectura.CodigoSalida - SalidaGuardada.CodigoSinEspacio : lectura.CodigoSalida;
                    if (isSoloEspacio)
                        filtro.FijarVistaPrevia(null, null, isSinEspacio);
                    else if (codigo is 0 or SalidaGuardada.CodigoVistaPreviaCortada)
                    {
                        string vista = SalidaGuardada.ComponerVistaPrevia(lectura.Salida.Span[..Math.Min(lectura.Salida.Length, SalidaGuardada.MaxBytesVistaPrevia)], informe.Lineas, informe.IsSinSaltoFinal, codigo == SalidaGuardada.CodigoVistaPreviaCortada, peticion.SecretosSesion);
                        filtro.FijarVistaPrevia(vista, null, isSinEspacio);
                    }
                    else
                        filtro.FijarVistaPrevia(null, lectura.CodigoSalida == 3 ? "el archivo ya no estaba al leerla" : $"su lectura terminó con código {lectura.CodigoSalida?.ToString(CultureInfo.InvariantCulture) ?? "desconocido"}");
                }
                finally
                {
                    lectura.Borrar();
                }
            }
            catch (NativeSshException ex)
            {
                // La vista previa no se pudo leer: el resultado lo dice en su lugar (FijarVistaPrevia con el motivo).
                DepuracionInterna.Escribir($"vista previa de {archivo} sin leer: {ex.GetType().Name}: {ex.Message}");
                filtro.FijarVistaPrevia(null, ex.Message);
            }
        }

        // Solo el bucle (al enviar el comando).
        private void AnotarShellConGuardado(ShellAbierto canal)
        {
            if (canal.IsGuardadoAnotado)
                return;

            canal.IsGuardadoAnotado = true;
            lock (_candadoGuardados)
            {
                _ = _shellsConGuardado.TryAdd(canal.IdGuardado, 0);
                _ = _marcasBorradoGuardado.TryAdd(canal.IdGuardado, canal.BorradoGuardado);
            }
        }

        // Tope de la lista (OpcionesNativeSsh.MaxShellsConGuardado): un shell que aún no está en ella no entra si ya está llena,
        // y su guardarSalida no se ejecuta (SalidaGuardada.EnvolverSinCupoShells). Así ni la lista ni lo guardado en el servidor
        // crecen sin límite con un shell que se reabre solo una y otra vez, y no se borra nada que los avisos dan por
        // conservado: ssh_reset_shell y ssh_disconnect vacían la lista. Solo el bucle.
        private bool IsSinCupoShells(ShellAbierto canal)
        {
            if (canal.IsGuardadoAnotado)
                return false;

            lock (_candadoGuardados)
                return _shellsConGuardado.Count >= _opciones.MaxShellsConGuardado && !_shellsConGuardado.ContainsKey(canal.IdGuardado);
        }

        private void DevolverShellsConGuardado(KeyValuePair<Guid, int>[] shells)
        {
            lock (_candadoGuardados)
                foreach ((Guid id, int archivos) in shells)
                    _shellsConGuardado[id] = _shellsConGuardado.GetValueOrDefault(id) + archivos;
        }

        private static Guid[] Ids(KeyValuePair<Guid, int>[] shells)
        {
            Guid[] ids = new Guid[shells.Length];
            for (int i = 0; i < shells.Length; i++)
                ids[i] = shells[i].Key;
            return ids;
        }

        private static int Sumar(KeyValuePair<Guid, int>[] shells)
        {
            int total = 0;
            foreach ((Guid _, int archivos) in shells)
                total += archivos;
            return total;
        }

        // Borra los directorios de esos shells por un canal exec (sin tocar el shell). Sin conexión no reconecta solo para esto:
        // los devuelve a la lista y se borrarán en la ocasión siguiente (otro ssh_reset_shell o el cierre). Si el borrado no se
        // completa (excepción, código distinto de 0 o sin respuesta), vuelven a la lista los shells cuyo directorio sigue (o
        // todos, si no se sabe cuáles) y el ssh_reset_shell siguiente lo dice (AnotarBorradoFallido); así cuentan también para
        // el tope (IsSinCupoShells) y ssh_disconnect los vuelve a intentar y dice cuántos quedan. Nunca lanza: un fallo se anota
        // en el log y lo que nunca se llegue a borrar lo barre el envoltorio a las 24 h. Si la conexión va a un destino de solo
        // lectura (o no se puede comprobar si va), el canal de control no envía nada: vuelven a la lista y el ssh_reset_shell
        // siguiente dice por qué.
        private async Task BorrarGuardadosAsync(KeyValuePair<Guid, int>[] shells)
        {
            if (shells.Length == 0)
                return;

            if (IsCerrando || _conexion is not { IsConectada: true })
            {
                DevolverShellsConGuardado(shells);
                AnotarBorradoFallido(null);
                return;
            }

            try
            {
                ResultadoCanalExec resultado = await EjecutarExecControlAsync(SalidaGuardada.ScriptLimpieza(Ids(shells), _opciones.PrefijoGuardado), PlazoLimpiezaGuardados, CancellationToken.None).ConfigureAwait(false);
                int? codigo = resultado.CodigoSalida;
                RecuentoLimpieza? recuento;
                try
                {
                    recuento = SalidaGuardada.LeerRecuentoLimpieza(resultado.Salida.Span);
                }
                finally
                {
                    resultado.Borrar();
                }

                // Sin ningún archivo creado en esos shells y sin el directorio base, no queda nada que borrar ni que revisar (con
                // ssh_disconnect en el mismo turno, el comando se cortó antes de crearlo): no es un borrado fallido. Antes lo era, y
                // el ssh_reset_shell siguiente decía que el borrado anterior no se completó.
                if (codigo == 0 || (codigo == SalidaGuardada.CodigoLimpiezaSinBase && Sumar(shells) == 0))
                    return;

                bool isParcialConocido = codigo == SalidaGuardada.CodigoLimpiezaParcial && recuento is not null;
                DevolverShellsConGuardado(isParcialConocido ? Siguen(shells, recuento!.ShellsQueSiguen) : shells);
                AnotarBorradoFallido(isParcialConocido ? recuento!.Quedan : null);
                _logger.LimpiezaGuardadosIncompleta(Destino.Clave, shells.Length, codigo);
            }
            catch (NativeSshException ex) when (ex.InnerException is ConexionSoloLecturaException)
            {
                // No se envió nada: se intentará otra vez en la ocasión siguiente, que lo volverá a comprobar.
                DepuracionInterna.Escribir($"no se borran en un destino de solo lectura: {ex.Message}");
                DevolverShellsConGuardado(shells);
                AnotarBorradoFallido(null, isSoloLectura: true);
            }
            catch (Exception ex)
            {
                // P. ej. el servidor rechazó el canal (MaxSessions) o la sesión se está cerrando: se reintenta en la ocasión
                // siguiente (ssh_reset_shell, cierre). Sin ninguna marca de inicio, el borrado pudo hacerse o no: se reintenta
                // igual (borrar lo ya borrado no falla) y el aviso dice que no se pudo comprobar.
                DepuracionInterna.Escribir($"salió por el catch ({ex.GetType().Name}: {ex.Message})");
                _logger.LimpiezaGuardadosFallida(ex, Destino.Clave, shells.Length);
                DevolverShellsConGuardado(shells);
                AnotarBorradoFallido(null, isSinComprobar: IsResultadoSinComprobar(ex));
            }
        }

        // Los shells de la lista cuyo directorio sigue en el servidor, con los archivos que se crearon en cada uno.
        private static KeyValuePair<Guid, int>[] Siguen(KeyValuePair<Guid, int>[] shells, Guid[] siguen)
        {
            using PooledListRef<KeyValuePair<Guid, int>> quedan = new();
            foreach (KeyValuePair<Guid, int> shell in shells)
                if (Array.IndexOf(siguen, shell.Key) >= 0)
                    quedan.Add(shell);
            return quedan.Span.ToArray();
        }

        // Varios borrados fallidos antes del ssh_reset_shell siguiente se suman; si de alguno no se sabe cuántos quedaron, el
        // total tampoco se sabe. isSinComprobar: el canal no dio ninguna marca de inicio y no se sabe si borró algo; si todos
        // los fallidos fueron así, el aviso lo dice en lugar de dar el borrado por no hecho. isSoloLectura: no se envió porque la
        // conexión va a un destino de solo lectura (o no se pudo comprobar si va); basta uno para que el aviso lo diga.
        private void AnotarBorradoFallido(int? sinBorrar, bool isSinComprobar = false, bool isSoloLectura = false)
        {
            lock (_candadoGuardados)
            {
                _isBorradoAnteriorSoloLectura |= isSoloLectura;
                _isBorradoAnteriorSinComprobar = (_isBorradoAnteriorSinComprobar || !_isBorradoAnteriorFallido) && isSinComprobar;
                _archivosSinBorrarAnterior = _isBorradoAnteriorFallido ? _archivosSinBorrarAnterior + sinBorrar : sinBorrar;
                _isBorradoAnteriorFallido = true;
            }
        }

        // Al cerrar la sesión, con el shell ya cerrado y antes de liberar la conexión: espera (acotado) los borrados de
        // ssh_reset_shell que sigan en curso y borra por la conexión que haya (si sigue viva), sin el cupo de canales aparte ni el
        // estado de cierre, acotado para no alargar ssh_disconnect con un servidor que no responde. El script cuenta en el
        // servidor las salidas que hay antes de borrarlas y las que quedan si algún borrado falla: es lo que dice
        // ssh_disconnect (el recuento de la lista son los creados; alguno pudo borrarse antes, p. ej. con 'rm' para liberar
        // cupo).
        private async Task BorrarGuardadosAlCerrarAsync()
        {
            KeyValuePair<Guid, int>[] shells = await TomarShellsTrasLosBorradosAsync().ConfigureAwait(false);
            int creados = Sumar(shells);
            LimpiezaAlCerrar = new LimpiezaGuardados(creados, null, false);
            if (shells.Length == 0)
                return;

            IConexionSsh? conexion = _conexion;
            if (conexion is not { IsConectada: true })
            {
                LimpiezaAlCerrar = new LimpiezaGuardados(creados, null, true);
                return;
            }

            string nonce = ConstructorComandoExec.CrearNonce();
            string comando = ConstructorComandoExec.Construir(SalidaGuardada.ScriptLimpieza(Ids(shells), _opciones.PrefijoGuardado), null, PlazoLimpiezaGuardados, nonce, _pathLogin, isConEntrada: false);
            using CancellationTokenSource limite = new(PlazoLimpiezaGuardados + MargenLimiteLocalExec);
            // La orden del borrado se pidió y su canal terminó sin resultado (venció el límite local o cayó la conexión): pudo
            // ejecutarse o no, y ssh_disconnect no puede decir que no se borraron. Uno que el servidor rechazó no se ejecutó.
            bool isPedidaSinResultado = false;
            try
            {
                // Como el canal de control: la conexión que haya pudo rehacerla otra herramienta a un destino de solo lectura.
                await ExigirConexionParaBorrarAsync(conexion, limite.Token).ConfigureAwait(false);
                // Sin pasar por EjecutarCanalExecAsync (sin cupo ni estado de cierre), pero con su misma comprobación: sin
                // ninguna marca de inicio no se sabe si se borró algo (el perfil pudo terminar el shell de login antes o
                // cerrarle las dos salidas), y ssh_disconnect dice que no se pudo comprobar.
                // Sus arrays apuntados antes de mirar nada (ConBuferes, como EjecutarCanalExecAsync) y a cero en cuanto se ha leído el
                // recuento; si el plazo vence antes de que termine el canal, cuando termine.
                Task<ResultadoCanalExec> ejecucion = conexion.EjecutarExecAsync(comando, MaxBytesCapturaPath, static () => { }, limite.Token);
                ResultadoCanalExec recibido;
                try
                {
                    recibido = (await ejecucion.WaitAsync(limite.Token).ConfigureAwait(false)).ConBuferes();
                }
                catch (Exception ex)
                {
                    isPedidaSinResultado = ex is not (CanalRechazadoException or PeticionExecRechazadaException);
                    _ = ejecucion.ContinueWith(static terminada => terminada.Result.Borrar(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    // Si se dejó de esperar (venció el límite) y falla después (la conexión se libera al salir de aquí), su fallo
                    // se observa; antes solo se miraba si terminaba bien.
                    if (!ejecucion.IsCompleted)
                        TareasAbandonadas.Observar(ejecucion, "el borrado de las salidas de guardarSalida al cerrar la sesión", _logger);
                    throw;
                }

                int? codigo;
                RecuentoLimpieza? recuento;
                try
                {
                    ResultadoCanalExec resultado = ExigirProgramaArrancado(recibido, nonce, comando.Length, isErroresEnTraza: true);
                    codigo = resultado.CodigoSalida;
                    recuento = SalidaGuardada.LeerRecuentoLimpieza(resultado.Salida.Span);
                }
                finally
                {
                    recibido.Borrar();
                }

                // Sin el directorio base: si no se creó nada, no queda nada (Contados 0, y ssh_disconnect no dice nada); si se creó algo,
                // alguien lo movió o lo borró y no se puede comprobar. Antes contaba siempre como «sin comprobar»: con ssh_disconnect en
                // el mismo turno que un guardarSalida cortado antes de crear nada, ssh_disconnect pedía revisar un directorio que no
                // existía (medido con el binario: 4 de 30 turnos).
                bool isSinBase = codigo == SalidaGuardada.CodigoLimpiezaSinBase;
                bool isSinComprobar = codigo == SalidaGuardada.CodigoLimpiezaSinComprobar || (isSinBase && creados > 0);
                bool isFallida = codigo != 0 && !isSinComprobar && !isSinBase;
                bool isParcial = codigo == SalidaGuardada.CodigoLimpiezaParcial;
                LimpiezaAlCerrar = new LimpiezaGuardados(creados, isSinComprobar ? null : recuento?.Contados, isFallida)
                {
                    Quedan = isParcial ? recuento?.Quedan : null,
                    Otros = isParcial ? recuento?.Otros : null,
                    IsSinComprobar = isSinComprobar
                };
            }
            catch (NativeSshException ex) when (ex.InnerException is ConexionSoloLecturaException soloLectura)
            {
                DepuracionInterna.Escribir($"no se borran en un destino de solo lectura: {ex.Message}");
                LimpiezaAlCerrar = new LimpiezaGuardados(creados, null, true) { IsEnSoloLectura = true, IsSoloLecturaSinComprobar = soloLectura.IsSinComprobar };
            }
            catch (Exception ex)
            {
                DepuracionInterna.Escribir($"salió por el catch ({ex.GetType().Name}: {ex.Message})");
                _logger.LimpiezaGuardadosFallida(ex, Destino.Clave, shells.Length);
                LimpiezaAlCerrar = new LimpiezaGuardados(creados, null, true) { IsSinMarcaInicio = IsResultadoSinComprobar(ex), IsPedidaSinResultado = isPedidaSinResultado };
            }
        }

        // Espera (acotado) los borrados de ssh_reset_shell en curso y saca de la lista todos los shells anotados (con sus
        // archivos) cuando no queda ninguno por esperar, bajo el mismo candado en que un ssh_reset_shell vacía la lista y
        // registra su borrado: un reset que llegue mientras tanto (ya con la sesión cerrándose: su borrado devuelve los shells
        // enseguida) también se espera.
        private async Task<KeyValuePair<Guid, int>[]> TomarShellsTrasLosBorradosAsync()
        {
            Task tope = Task.Delay(PlazoLimpiezaGuardados + MargenLimiteLocalExec);
            Task enCurso;
            lock (_candadoGuardados)
                enCurso = _borradosEnCurso;
            while (true)
            {
                _ = await Task.WhenAny(enCurso, tope).ConfigureAwait(false);
                lock (_candadoGuardados)
                {
                    bool isSinOtroBorrado = ReferenceEquals(enCurso, _borradosEnCurso) || _borradosEnCurso.IsCompleted;
                    if (isSinOtroBorrado || tope.IsCompleted)
                        return VaciarShellsConGuardado();

                    enCurso = _borradosEnCurso;
                }
            }
        }

        // Bajo _candadoGuardados: los shells con salidas guardadas y sus archivos, y la lista vacía. Con un bucle y no
        // [.. _shellsConGuardado], que con un Dictionary se compila a Enumerable.ToArray. Es lo que borran ssh_reset_shell y el
        // cierre de la sesión: cada shell queda marcado como mandado borrar (MarcaBorradoGuardado).
        private KeyValuePair<Guid, int>[] VaciarShellsConGuardado()
        {
            KeyValuePair<Guid, int>[] shells = new KeyValuePair<Guid, int>[_shellsConGuardado.Count];
            int i = 0;
            foreach (KeyValuePair<Guid, int> shell in _shellsConGuardado)
            {
                shells[i++] = shell;
                if (_marcasBorradoGuardado.TryGetValue(shell.Key, out MarcaBorradoGuardado? marca))
                    marca.Pedir();
            }

            _shellsConGuardado.Clear();
            _marcasBorradoGuardado.Clear();
            return shells;
        }

        // Las marcas de los shells de la lista (_shellsConGuardado), bajo el mismo candado: como mucho MaxShellsConGuardado.
        private readonly Dictionary<Guid, MarcaBorradoGuardado> _marcasBorradoGuardado = [];

        // Si ssh_reset_shell o el cierre de la sesión ya mandaron borrar los archivos de guardarSalida de un shell (si el borrado
        // falló, lo dicen el siguiente ssh_reset_shell o ssh_disconnect). La consultan las peticiones que se enviaron a ese shell
        // (Peticion.IsBorradoGuardadoPedido), y vive lo que ellas.
        private sealed class MarcaBorradoGuardado
        {
            private volatile bool _isPedido;

            public bool IsPedido => _isPedido;

            public void Pedir() => _isPedido = true;
        }

        // Tras cerrar la sesión, lo que se sabe del borrado de las salidas de guardarSalida (lo que dice ssh_disconnect): los
        // archivos que se crearon en los shells cuyo borrado se intentó, los que había en el servidor al borrarlos y los que
        // quedan (null si no se sabe: sin conexión, o la limpieza no llegó a contarlos), si la limpieza falló (sin conexión,
        // error o algún directorio que no se pudo borrar) y si no se pudo comprobar nada (el base no estaba o no era propio).
        public LimpiezaGuardados LimpiezaAlCerrar { get; private set; } = new(0, null, false);
    }
}
