namespace NativeSsh.Buffers
{
    // Los almacenes de secretos de las sesiones abiertas que tienen alguno: SecretosSesion se anota al registrar un secreto y
    // se quita al liberarse (ssh_disconnect, el cierre del proceso). Los usa el log (ProveedorLogsTapado, que no sabe de qué
    // sesión viene cada línea y tapa con todos; LoggerSesionTapado; MensajeTextoLibre) y todo el texto del servidor que
    // native_ssh transforma antes de que llegue al log o a una respuesta (FiltroTapado.TaparCon y sus hermanos, los cortes de
    // TapadoSecretos), siempre dentro de ConLasAbiertas. La lista cambia pocas veces (el primer secreto de una sesión, su
    // cierre): se publica entera y se lee sin candado.
    // Una búsqueda del log y una liberación no se cruzan: la búsqueda toma la lista y busca en ella sin que ninguna de esas
    // sesiones se libere a mitad (ConLasAbiertas), y la liberación espera a las búsquedas en curso (Liberando). Antes una
    // sesión que se liberaba a mitad de la búsqueda la dejaba entera como la marca (ante la duda, tapado), también la línea de
    // otra sesión abierta sin nada de ella: se perdía su detalle (el fallo del cierre de una de varias sesiones). La que se
    // busca después ya no está en la lista: el log tapa los secretos de las sesiones abiertas.
    internal static class SecretosVivos
    {
        private static readonly Lock Candado = new();
        private static readonly List<SecretosSesion> Almacenes = [];
        private static SecretosSesion[] _instantanea = [];

        // Lectura: las búsquedas del log (también una dentro de otra, al componer el texto de una excepción); escritura, las
        // liberaciones.
        private static readonly ReaderWriterLockSlim Busquedas = new(LockRecursionPolicy.SupportsRecursion);

        internal static SecretosSesion[] Instantanea => Volatile.Read(ref _instantanea);

        // Si hay alguna sesión abierta con secretos visible en el ámbito actual (en producción CapturaAmbitoPrueba es null y
        // equivale sin asignar a Instantanea.Length > 0; en pruebas excluye las sesiones de otras pruebas en paralelo).
        internal static bool HasVivosEnAmbito(SecretosSesion[]? propias = null) =>
            Instantanea is { Length: > 0 } vivos && (CapturaAmbitoPrueba is null || DelAmbito(vivos, CapturaAmbitoPrueba, propias).Length > 0);

        // Solo para las pruebas (como Peticion.CapturaEtiquetaPrueba): el ámbito de la prueba en curso. Lo pone el marco de pruebas
        // al cargarse; nada de producción lo pone (ni una variable de entorno ni la configuración), y en producción es null: el
        // log tapa con los secretos de todas las sesiones abiertas, como siempre. En el proceso de pruebas corren a la vez muchas
        // pruebas, cada una con sus sesiones, y la lista es del proceso: el log de una se tapaba con los secretos de otra, su
        // búsqueda pasaba por los ganchos de prueba de los almacenes de otra (SecretosSesion.ConsultaPrueba) y lo que una prueba
        // no liberaba lo veían todas. Con un ámbito, cada búsqueda deja fuera solo los almacenes de otro ámbito: los que no
        // tienen ninguno (creados fuera de una prueba, o sin poder saber el suyo) y las búsquedas sin ámbito lo ven todo.
        // Frente a quién protege: frente a las pruebas que corren a la vez en el mismo proceso. Frente a quién no: no es una
        // protección de producción, donde no hay ámbitos y nada cambia.
        internal static Func<object?>? CapturaAmbitoPrueba { get; set; }

        // El ámbito de quien llama, o null (sin gancho, o si el gancho falla: ante la duda, sin ámbito, que lo ve todo).
        internal static object? CapturarAmbitoPrueba() => Capturar(CapturaAmbitoPrueba);

        private static object? Capturar(Func<object?>? captura)
        {
            if (captura is null)
                return null;
            try
            {
                return captura();
            }
            catch (Exception ex)
            {
                NativeSsh.Comun.DepuracionInterna.Escribir($"no se pudo saber el ámbito de la prueba: {ex.GetType().Name}: {ex.Message}");
                return null;
            }
        }

        // Las de 'vivos' que ve quien busca con 'captura' (el gancho de las pruebas): sin gancho, la misma lista, sin copiarla;
        // con él, sin las de otro ámbito (solo quita: las de su ámbito y las que no tienen ninguno se quedan). Quien busca sin
        // ámbito en su flujo (la cola de una sesión, los hilos de sus canales, que no lo heredan) usa el de la primera de 'propias'
        // que tenga uno: el texto que cita una sesión de una prueba se tapa con las abiertas de esa prueba, no con las de todas las
        // que corren a la vez (y no pasa por sus ganchos).
        internal static SecretosSesion[] DelAmbito(SecretosSesion[] vivos, Func<object?>? captura, SecretosSesion[]? propias = null)
        {
            if (captura is null)
                return vivos;
            object? ambito = Capturar(captura);
            if (ambito is null && propias is not null)
                foreach (SecretosSesion propia in propias)
                    if ((ambito = propia.AmbitoPrueba) is not null)
                        break;
            return ambito is null ? vivos : Array.FindAll(vivos, almacen => almacen.AmbitoPrueba is null || ReferenceEquals(almacen.AmbitoPrueba, ambito));
        }

        // Solo para pruebas: cuántas liberaciones de cada ámbito de prueba van a esperar o esperan a que terminen las búsquedas
        // del log en curso (Liberando). Sin el gancho (producción) no se anota nada.
        private static readonly Dictionary<object, int> LiberacionesEsperandoPrueba = new(ReferenceEqualityComparer.Instance);

        // Solo para pruebas: si una liberación (SecretosSesion.Liberar) del ámbito de quien pregunta está esperando a que
        // terminen las búsquedas del log en curso; sin ámbito, la de cualquiera. Antes contaba la de cualquier prueba: la de otra
        // que terminaba a la vez (y liberaba lo suyo al cerrar su ámbito) se tomaba por la propia, y quien esperaba a la suya
        // seguía antes de tiempo. Límite: la propia cuenta desde justo antes de ponerse a esperar; si en ese hueco espera la de
        // otra prueba, se da por puesta un instante antes.
        internal static bool HayLiberacionEsperandoPrueba
        {
            get
            {
                if (Busquedas.WaitingWriteCount == 0)
                    return false;
                object? ambito = CapturarAmbitoPrueba();
                if (ambito is null)
                    return true;
                lock (Candado)
                    return LiberacionesEsperandoPrueba.ContainsKey(ambito);
            }
        }

        // Anota (o quita, con 'cuantas' negativo) liberaciones de 'ambito' que esperan (HayLiberacionEsperandoPrueba).
        private static void AnotarLiberacionEsperandoPrueba(object? ambito, int cuantas)
        {
            if (ambito is null)
                return;
            lock (Candado)
            {
                int quedan = LiberacionesEsperandoPrueba.GetValueOrDefault(ambito) + cuantas;
                if (quedan > 0)
                    LiberacionesEsperandoPrueba[ambito] = quedan;
                else
                    _ = LiberacionesEsperandoPrueba.Remove(ambito);
            }
        }

        // 'buscar' con la lista de las abiertas, sin que ninguna se libere mientras tanto. Nada de lo que corre dentro escribe en
        // el log ni libera nada (lo que escribe va después, fuera).
        internal static TResultado ConLasAbiertas<TEstado, TResultado>(TEstado estado, Func<SecretosSesion[], TEstado, TResultado> buscar) =>
            ConLasAbiertas(estado, buscar, propias: null);

        // Lo mismo para tapar un texto de 'propias' (las sesiones de la llamada y la del texto): solo cambia, en las pruebas, el
        // ámbito de quien busca sin uno en su flujo (DelAmbito).
        internal static TResultado ConLasAbiertas<TEstado, TResultado>(TEstado estado, Func<SecretosSesion[], TEstado, TResultado> buscar, SecretosSesion[]? propias)
        {
            Busquedas.EnterReadLock();
            try
            {
                return buscar(DelAmbito(Instantanea, CapturaAmbitoPrueba, propias), estado);
            }
            finally
            {
                Busquedas.ExitReadLock();
            }
        }

        // 'propias' (las de una llamada y la del texto, que pueden estar ya liberadas) y, detrás, las de 'vivos' que no estén ya
        // entre ellas: las sesiones con que se tapa un texto del servidor antes de transformarlo.
        internal static SecretosSesion[] Unir(SecretosSesion[] propias, SecretosSesion[] vivos)
        {
            if (propias.Length == 0)
                return vivos;

            List<SecretosSesion> todas = new(propias.Length + vivos.Length);
            todas.AddRange(propias);
            foreach (SecretosSesion vivo in vivos)
                if (Array.IndexOf(propias, vivo) < 0)
                    todas.Add(vivo);
            return [.. todas];
        }

        // La liberación de una sesión, cuando no hay ninguna búsqueda del log en curso (las nuevas esperan a que acabe). Desde
        // dentro de una búsqueda (solo un gancho de pruebas lo hace) no puede esperarse a sí misma: libera sin esperar, como antes.
        internal static void Liberando<TEstado>(TEstado estado, Action<TEstado> liberar)
        {
            if (Busquedas.IsReadLockHeld)
            {
                liberar(estado);
                return;
            }

            object? ambito = CapturarAmbitoPrueba();
            AnotarLiberacionEsperandoPrueba(ambito, 1);
            try
            {
                Busquedas.EnterWriteLock();
            }
            finally
            {
                AnotarLiberacionEsperandoPrueba(ambito, -1);
            }

            try
            {
                liberar(estado);
            }
            finally
            {
                Busquedas.ExitWriteLock();
            }
        }

        internal static void Anotar(SecretosSesion almacen)
        {
            lock (Candado)
            {
                if (Almacenes.Contains(almacen))
                    return;
                Almacenes.Add(almacen);
                Volatile.Write(ref _instantanea, [.. Almacenes]);
            }
        }

        internal static void Quitar(SecretosSesion almacen)
        {
            lock (Candado)
                if (Almacenes.Remove(almacen))
                    Volatile.Write(ref _instantanea, [.. Almacenes]);
        }
    }
}
