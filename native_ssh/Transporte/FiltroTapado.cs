using System.Buffers;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Salida;

namespace NativeSsh.Transporte
{
    // La frontera hacia el modelo de los secretos de ssh_input (SecretosSesion): antes de que salga la respuesta de una
    // herramienta, cada secreto de las sesiones que tocó la llamada (ContextoTapado, que anota GestorSesiones) se cambia por la
    // marca de TapadoSecretos en todos sus bloques de texto y en el mensaje de su error. Y aquí, en un solo sitio, se decide
    // el aviso de la marca: lo lleva toda respuesta cuyos bloques o cuyo mensaje de error llevan la marca, una vez, venga de
    // donde venga (tapada ahora, guardada ya tapada con la petición o la transferencia, o escrita por el servidor tal cual):
    // lo que importa es que el modelo la ve. Los textos de native_ssh que solo la nombran no la escriben (el aviso de
    // ssh_input con secreto=true la describe) o van en una herramienta sin el aviso (ssh_guide): antes, cada ssh_input con
    // secreto decía que su respuesta llevaba un secreto tapado, también sin ninguno. Nada viaja con los textos guardados para
    // decidirlo, y un trozo de la marca no cuenta: ningún recorte la parte (TapadoSecretos.CorteFueraDeMarca).
    // La salida de ssh_exec, la vista previa de guardarSalida, lo que lee ssh_read_file y el stderr de los canales ya llegan
    // tapados en bytes, sin que el secreto pase por un string; lo demás (lo que una herramienta interpreta antes de responder:
    // ssh_search, ssh_find, ssh_list_dir, ssh_stat, ssh_logs, ssh_info, y los errores que citan la salida de un script) se
    // tapa aquí, sobre su texto ya compuesto: el secreto llegó a estar en ese string. En el JSON de una respuesta
    // estructurada, el secreto va escapado y se reconoce por su forma escapada (SecretosSesion.Formas); lo que una
    // herramienta escapa, sanea o recorta a su manera se tapa antes (TaparAntesDeTransformar), también con los secretos de las
    // demás sesiones abiertas (TaparConLasAbiertas), que el log ya no reconocería transformados. Lo que el modelo escribe en
    // sus propios argumentos y la respuesta repite (una ruta, una orden) no se promete.
    public static class FiltroTapado
    {
        public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filtro(McpRequestHandler<CallToolRequestParams, CallToolResult> siguiente) =>
            async (contexto, token) =>
            {
                // Propio de esta llamada: las herramientas lo heredan en su flujo asíncrono y nada lo ve fuera de ella. Hasta que
                // su respuesta (o su error) está tapada, cuenta como en curso en las sesiones que anota: el cierre de una de ellas
                // la espera, con su tope, antes de liberar los secretos con que se tapa (GestorSesiones).
                ContextoTapado llamada = ContextoTapado.DeLaLlamada();
                ContextoTapado.Actual = llamada;
                try
                {
                    CallToolResult resultado;
                    try
                    {
                        resultado = await siguiente(contexto, token).ConfigureAwait(false);
                    }
                    catch (McpException ex) when (TaparMensaje(ex.Message, llamada) is { } tapado)
                    {
                        // El mensaje de un error es lo que el SDK devuelve al modelo: sale tapado, con el aviso. Sin la original
                        // dentro: el SDK registra la excepción entera, y la de dentro llevaba el mensaje en claro (si
                        // ssh_disconnect llegaba antes de que se registrara, el proveedor de logs ya no conocía el secreto y salía
                        // en el log).
                        DepuracionInterna.Escribir($"error tapado de {ex.GetType().Name}: {ex.StackTrace}");
                        throw new NativeSshException(tapado);
                    }
                    catch (NativeSshException ex) when (ex.InnerException is not null && (IsConSecretos(llamada) || SecretosVivos.HasVivosEnAmbito(llamada.Sesiones())))
                    {
                        // Un error de native_ssh lleva dentro, a veces, la excepción que lo causó con el texto entero del servidor
                        // (el de una conexión o un canal que fallan: su mensaje lo cita tapado, acotado y escapado). Sin la marca en el
                        // mensaje, el secreto pudo quedar solo en esa de dentro (más allá del corte), y el SDK registra el error
                        // entero cuando la llamada ya dejó de contar en su sesión: si el cierre la liberó entre medias, el proveedor de
                        // logs ya no lo conoce. Con una sesión con secretos en la llamada o abierta, el error sale sin la de dentro.
                        DepuracionInterna.Escribir($"error sin la excepción de dentro ({ex.InnerException.GetType().Name}): {ex.StackTrace}");
                        throw new NativeSshException(ex.Message);
                    }
                    catch (Exception ex) when (ex is not McpException && !IsCancelacionDelCliente(ex, token) && (IsConSecretos(llamada) || SecretosVivos.HasVivosEnAmbito(llamada.Sesiones())))
                    {
                        // Una excepción imprevista que no es de native_ssh (un fallo suyo o de una biblioteca: su mensaje, o el de una
                        // de dentro, puede citar texto del servidor, y el de una con texto libre del servidor se compone al leerse). El
                        // SDK la registra entera cuando la llamada ya dejó de contar en su sesión: si el cierre la liberó entre medias,
                        // el proveedor de logs ya no conoce el secreto. Con una sesión con secretos en la llamada o abierta, sale
                        // otra que tampoco es de MCP (al modelo le llega el mismo error genérico del SDK, sin el mensaje) con el texto
                        // entero de la original compuesto aquí y tapado con las sesiones de la llamada y todas las abiertas (con una
                        // ya liberada, como la marca), sin ella dentro. Antes salía la original. También una cancelación que no es la del cliente (la de un token interno: un
                        // plazo, el cierre de una sesión): para el SDK es un error como cualquier otro y la registra entera. La del
                        // cliente (el token de su petición, cancelado) sale la misma: el SDK la reconoce, no la registra ni responde.
                        DepuracionInterna.Escribir($"error imprevisto sin la excepción de dentro ({ex.GetType().Name}): {ex.StackTrace}");
                        // Viendo el secreto a través de un control o de una secuencia (isAntesDeTransformar): el log escapa la línea.
                        throw new InvalidOperationException(TaparConLasAbiertas(ex.ToString(), llamada.Sesiones(), isQuitado: null, QuitadoEnum.Ninguno, isAntesDeTransformar: true));
                    }

                    // El contexto puede faltar en una llamada directa (las pruebas): entonces no es ssh_guide.
                    return Tapar(resultado, llamada, isConAviso: contexto?.Params?.Name != HerramientasSsh.NombreGuia);
                }
                finally
                {
                    llamada.Terminar();
                }
            };

        // La cancelación de la llamada por el cliente: una cancelación con el token de su petición ya cancelado.
        private static bool IsCancelacionDelCliente(Exception ex, CancellationToken token) => ex is OperationCanceledException && token.IsCancellationRequested;

        // Si alguna sesión de la llamada tuvo un secreto (también ya liberada).
        private static bool IsConSecretos(ContextoTapado llamada)
        {
            foreach (SecretosSesion sesion in llamada.Sesiones())
                if (sesion.HasRegistrado)
                    return true;

            return false;
        }

        // El mensaje de error con los secretos tapados (las sesiones de la llamada y todas las sesiones abiertas, viendo a través
        // de controles y secuencias) y, si lleva la marca, el aviso; o null si sale igual.
        private static string? TaparMensaje(string mensaje, ContextoTapado llamada)
        {
            string tapado = TaparConLasAbiertas(mensaje, llamada.Sesiones(), isQuitado: null, QuitadoEnum.Ninguno, isAntesDeTransformar: true);
            return TapadoSecretos.IsConMarca(tapado) ? $"{tapado} {TapadoSecretos.Aviso}" : null;
        }

        private static CallToolResult Tapar(CallToolResult resultado, ContextoTapado llamada, bool isConAviso)
        {
            SecretosSesion[] sesiones = llamada.Sesiones();
            List<ContentBlock>? cambiados = null;
            // Se mira en lo ya tapado y antes de poner el aviso, que también la nombra.
            bool isConMarca = false;
            for (int i = 0; i < resultado.Content.Count; i++)
            {
                if (resultado.Content[i] is not TextContentBlock bloque)
                    continue;

                string texto = TaparTexto(bloque.Text, sesiones, out int tapados);
                isConMarca |= TapadoSecretos.IsConMarca(texto);
                if (tapados == 0)
                    continue;

                cambiados ??= Copia(resultado.Content);
                cambiados[i] = new TextContentBlock { Text = texto, Annotations = bloque.Annotations, Meta = bloque.Meta };
            }

            if (isConMarca && isConAviso)
            {
                cambiados ??= Copia(resultado.Content);
                Avisar(cambiados);
            }

            if (cambiados is not null)
                resultado.Content = cambiados;
            return resultado;
        }

        // El aviso de la marca, una vez. En una respuesta de dos bloques (HerramientasSsh.DosBloques), en el aviso de su
        // control: es la primera línea, y un bloque al final puede quedar detrás de 64 KiB de salida que el cliente vuelca a un
        // archivo. Si no lo es, o si el tapado dejó el control sin poder leerse, en un bloque aparte, al final.
        private static void Avisar(List<ContentBlock> bloques)
        {
            if (bloques is [TextContentBlock control, TextContentBlock] && HerramientasSsh.ConAvisoEnElControl(control.Text, TapadoSecretos.Aviso) is { } conAviso)
                bloques[0] = new TextContentBlock { Text = conAviso, Annotations = control.Annotations, Meta = control.Meta };
            else
                bloques.Add(new TextContentBlock { Text = $"[{TapadoSecretos.Aviso}]" });
        }

        // Los bloques de la respuesta, en una lista propia que se puede cambiar (la del SDK no se toca hasta tenerlo todo).
        private static List<ContentBlock> Copia(IList<ContentBlock> bloques)
        {
            List<ContentBlock> copia = new(bloques.Count + 1);
            foreach (ContentBlock bloque in bloques)
                copia.Add(bloque);
            return copia;
        }

        // Texto del servidor que una herramienta va a transformar antes de responder (escaparlo, sanearlo, recortarlo): con los
        // secretos de las sesiones de la llamada ya tapados, porque transformado la frontera no lo reconocería (un nombre
        // escapado en un listado, un valor sin «» y recortado a 200 caracteres), y con los de todas las demás sesiones abiertas
        // (TaparConLasAbiertas). Fuera de una llamada y sin sesiones abiertas, tal cual. 'quitado': la limpieza que acaba de
        // quitar caracteres del texto (se busca también la forma de cada secreto sin ellos). El secreto se busca también a través
        // de lo que cambia el escape (los controles y los separadores de línea y de párrafo: CaracteresQuitados) y de las
        // secuencias de escape que lleve en medio (isAntesDeTransformar, TaparYQuitar), sin quitarlos del texto: escapado
        // después, un secreto partido por un color, por un ESC suelto o por un separador salía con eso a la vista («\u001B[0m»)
        // entre sus dos trozos, que nada reconocía.
        internal static string TaparAntesDeTransformar(string texto, QuitadoEnum quitado = QuitadoEnum.Ninguno) =>
            TaparConLasAbiertas(texto, ContextoTapado.Actual?.Sesiones() ?? [], isQuitado: null, quitado, isAntesDeTransformar: true);

        // Como TaparAntesDeTransformar y, fuera de las marcas, sin lo que quita 'isQuitado' (lo que hace una limpieza que cita el
        // texto: HerramientasSsh.Sanear). Ver TaparYQuitar.
        internal static string TaparQuitando(string texto, Func<Rune, bool> isQuitado, QuitadoEnum quitado) =>
            TaparConLasAbiertas(texto, ContextoTapado.Actual?.Sesiones() ?? [], isQuitado, quitado);

        // Como TaparAntesDeTransformar, y además con los secretos de 'sesion' (la del texto que se cita: la de su petición o la
        // del shell que lo escribió), también fuera de una llamada (el bucle de la cola, un hilo propio) o si la llamada no la
        // anotó. Con 'sesion' ya liberada, el texto sale entero como la marca (falla cerrado: ya no se puede buscar en ella);
        // lo que la sesión guardaba se selló con sus secretos al cerrarla, y quien lo cita no pasa la sesión
        // (Peticion.DescripcionParaCitar). Antes una sesión liberada no buscaba y el texto que se componía después del cierre
        // (el error de una excepción, la línea de un servidor sin bash, el stderr de find) salía en claro.
        internal static string TaparCon(string texto, SecretosSesion? sesion, QuitadoEnum quitado = QuitadoEnum.Ninguno) =>
            TaparConLasAbiertas(texto, ConLaSesion(sesion), isQuitado: null, quitado, isAntesDeTransformar: true);

        // Como TaparCon y, fuera de las marcas, sin lo que quita 'isQuitado' (RespuestaSinBash.Limpiar). Ver TaparYQuitar.
        internal static string TaparConQuitando(string texto, SecretosSesion? sesion, Func<Rune, bool> isQuitado, QuitadoEnum quitado) =>
            TaparConLasAbiertas(texto, ConLaSesion(sesion), isQuitado, quitado);

        // Como TaparCon, sin las demás sesiones abiertas: lo que se cita tal cual de una petición, sin transformarlo
        // (Peticion.Citar: su comando y la vista previa de guardarSalida). Es texto que se da como lo devolvió el servidor a su
        // sesión, como su salida, y se tapa con los mismos secretos que ella; no va al log de otra forma que tal cual, y ahí lo
        // tapa el proveedor con las abiertas. Lo que se cita para un JSON (Peticion.CitarEnJson), que escapa los controles, va
        // por TaparCon: con las abiertas y a través de los controles y de las secuencias.
        internal static string TaparSinTransformar(string texto, SecretosSesion? sesion) =>
            TaparYQuitar(texto, ConLaSesion(sesion), isQuitado: null, QuitadoEnum.Ninguno, out _);

        // Solo con los secretos de las sesiones abiertas, sin los de la llamada: para lo que se compone después de que la sesión
        // del texto liberara los suyos (lo sellado ya lleva su marca), desde un flujo cuyo contexto aún la anota. Con ella, el
        // texto entero saldría como la marca (ya no se puede buscar en ella), también lo que dio el modelo.
        internal static string TaparSoloConLasAbiertas(string texto) =>
            TaparConLasAbiertas(texto, [], isQuitado: null, QuitadoEnum.Ninguno, isAntesDeTransformar: true);

        // Lo que se sella al cerrar una sesión (Peticion.Sellar): con sus secretos y con los de las sesiones que siguen abiertas en
        // ese momento, en una sola búsqueda sobre el original, sin los de la llamada (quien cierra no es quien lo compuso). Sellado
        // solo con los de la suya, un secreto de otra abierta que llevaba dentro uno de esta quedaba «[marca]-resto», y lo que se
        // tapara después con las abiertas ya no lo reconocía. Con la sesión ya liberada (la segunda pasada del cierre, o una petición
        // que se registró a la vez que él), el texto entero sale como la marca, como siempre.
        internal static string TaparAlSellar(string texto, SecretosSesion? sesion) =>
            TaparConLasAbiertas(texto, sesion is { HasRegistrado: true } ? [sesion] : [], isQuitado: null, QuitadoEnum.Ninguno, isAntesDeTransformar: true);

        // Lo que tapan las cuatro de arriba: 'texto' con los secretos de 'propias' (las de la llamada y la del texto) y los de todas
        // las sesiones abiertas, en una sola búsqueda sobre el original (TaparYQuitar) y sin que ninguna se libere a mitad
        // (SecretosVivos.ConLasAbiertas). El log tapa con las abiertas, pero sobre el texto ya transformado: un secreto de otra
        // sesión abierta que el servidor repitiera, escapado (una comilla y un separador de línea), saneado (sin sus «»), limpiado
        // (sin su U+2028), recortado o partido por la marca de uno de 'propias' que lleva dentro, ya no casaba con ninguna de sus
        // formas y salía en el error y en el log, entero o en parte. Tapar en la respuesta de una sesión el secreto de otra es
        // tapar de más (el lado seguro). Lo que no se transforma (la salida de ssh_exec, lo que lee ssh_read_file) se tapa solo
        // con los de su sesión, en bytes, y no pasa por aquí. Frente a quién no protege: un secreto que otra sesión registra
        // después de que este texto se tapara (lo que llegó antes de enviarlo); si cruza un corte, el corte lo mide otra vez
        // (TapadoSecretos.CorteDelTexto). Sin sesiones abiertas, sin candado.
        private static string TaparConLasAbiertas(string texto, SecretosSesion[] propias, Func<Rune, bool>? isQuitado, QuitadoEnum quitado, bool isAntesDeTransformar = false) =>
            texto.Length == 0 || SecretosVivos.Instantanea.Length == 0
                ? TaparYQuitar(texto, propias, isQuitado, quitado, out _, isAntesDeTransformar)
                : SecretosVivos.ConLasAbiertas((Texto: texto, Propias: propias, IsQuitado: isQuitado, Quitado: quitado, IsAntesDeTransformar: isAntesDeTransformar), static (vivos, e) => TaparYQuitar(e.Texto, SecretosVivos.Unir(e.Propias, vivos), e.IsQuitado, e.Quitado, out _, e.IsAntesDeTransformar), propias);

        // El trozo [inicio, inicio + longitud) de 'texto' (un campo que se cita de un texto del servidor que se parte antes de
        // taparlo: por el '=' de una línea, el '|' de stat, el ':' del PATH), con los secretos de la llamada, los de 'sesion' y los
        // de todas las abiertas buscados en el texto entero: lo de una aparición que cae dentro del trozo sale como la marca, aunque
        // empiece o acabe fuera. Partido antes de tapar, un secreto que cruzaba el separador dejaba su trozo, que nada reconocía.
        // Con una sesión cerrada a mitad, el trozo sale como la marca. 'quitado': lo que se le va a hacer al trozo, porque un
        // secreto partido se busca a través de lo que eso cambia: escaparlo (AlLimpiar: los mismos caracteres, CaracteresQuitados)
        // o sanearlo (AlSanear).
        internal static string TaparTrozo(string texto, int inicio, int longitud, SecretosSesion? sesion, QuitadoEnum quitado = QuitadoEnum.AlLimpiar)
        {
            SecretosSesion[] propias = ConLaSesion(sesion);
            return SecretosVivos.Instantanea.Length == 0
                ? Trozo(texto, inicio, longitud, propias, quitado)
                : SecretosVivos.ConLasAbiertas((Texto: texto, Inicio: inicio, Longitud: longitud, Propias: propias, Quitado: quitado), static (vivos, e) => Trozo(e.Texto, e.Inicio, e.Longitud, SecretosVivos.Unir(e.Propias, vivos), e.Quitado), propias);
        }

        private static string Trozo(string texto, int inicio, int longitud, SecretosSesion[] sesiones, QuitadoEnum quitado)
        {
            bool isConSecretos = false;
            foreach (SecretosSesion sesion in sesiones)
                isConSecretos |= sesion.HasRegistrado;
            if (longitud == 0 || !isConSecretos)
                return texto.Substring(inicio, longitud);

            int longitudUtf8 = Encoding.UTF8.GetByteCount(texto);
            byte[] utf8 = PoolFijado.Alquilar(longitudUtf8);
            List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)> variantes = [];
            try
            {
                ReadOnlySpan<byte> bytes = utf8.AsSpan(0, Encoding.UTF8.GetBytes(texto, utf8));
                int desde = Encoding.UTF8.GetByteCount(texto.AsSpan(0, inicio));
                int hasta = desde + Encoding.UTF8.GetByteCount(texto.AsSpan(inicio, longitud));
                if (quitado == QuitadoEnum.AlSanear)
                    _ = TapadoSecretos.AnadirVariantes(variantes, bytes, CaracteresQuitados.IsQuitadoAlSanear, quitado, longitudUtf8);
                else if (texto.AsSpan().ContainsAny(CaracteresQuitados.QuitadosAlLimpiar))
                    _ = TapadoSecretos.AnadirVariantes(variantes, bytes, CaracteresQuitados.IsQuitadoAlLimpiar, quitado, longitudUtf8);
                List<(int Inicio, int Fin)> union = [];
                foreach (SecretosSesion sesion in sesiones)
                {
                    if (!sesion.HasRegistrado)
                        continue;
                    if (TapadoSecretos.Tramos(bytes, sesion, out List<(int Inicio, int Fin)> suyos) == EstadoSecretosEnum.Liberados)
                        return TapadoSecretos.Marca;
                    union.AddRange(suyos);
                    foreach ((byte[] limpio, int[] origen, int limpios, QuitadoEnum forma) in variantes)
                    {
                        if (TapadoSecretos.Tramos(limpio.AsSpan(0, limpios), sesion, out List<(int Inicio, int Fin)> enLoLimpio, forma) == EstadoSecretosEnum.Liberados)
                            return TapadoSecretos.Marca;
                        foreach ((int principio, int fin) in enLoLimpio)
                            union.Add((origen[principio], origen[fin - 1] + 1));
                    }
                }

                StringBuilder trozo = new(longitud);
                int hecho = desde;
                foreach ((int principio, int fin) in TapadoSecretos.Juntar(union))
                {
                    if (fin <= desde || principio >= hasta)
                        continue;
                    _ = trozo.Append(Encoding.UTF8.GetString(bytes[hecho..Math.Max(hecho, principio)])).Append(TapadoSecretos.Marca);
                    hecho = Math.Min(fin, hasta);
                }

                return trozo.Append(Encoding.UTF8.GetString(bytes[hecho..hasta])).ToString();
            }
            finally
            {
                PoolFijado.Devolver(utf8);
                TapadoSecretos.DevolverVariantes(variantes);
            }
        }

        // Las sesiones de la llamada y, si no está entre ellas y tuvo algún secreto (también ya liberada), 'sesion'.
        private static SecretosSesion[] ConLaSesion(SecretosSesion? sesion)
        {
            SecretosSesion[] deLaLlamada = ContextoTapado.Actual?.Sesiones() ?? [];
            return sesion is not { HasRegistrado: true } || Array.IndexOf(deLaLlamada, sesion) >= 0 ? deLaLlamada : [.. deLaLlamada, sesion];
        }

        // 'texto' con los secretos de 'sesiones' tapados: se busca sobre su UTF-8 (en un búfer fijado que vuelve a cero), sin
        // copias del secreto en UTF-16, los de todas las sesiones sobre el texto original, y se tapa la unión (una sola marca
        // donde se solapan): buscando los de una sesión sobre lo ya tapado con los de otra, un secreto que llevaba dentro el de
        // la otra (una contraseña y su variante, cada una en su sesión) dejaba su resto en claro. Si no hay ninguno, el mismo
        // string. isAntesDeTransformar: quien lo pide lo va a escapar o acotar (el log, el texto de un error de sftp), y el secreto
        // se busca también a través de lo que cambia el escape y de las secuencias (TaparYQuitar).
        internal static string TaparTexto(string texto, SecretosSesion[] sesiones, out int tapados, QuitadoEnum quitado = QuitadoEnum.Ninguno, bool isAntesDeTransformar = false) =>
            TaparYQuitar(texto, sesiones, isQuitado: null, quitado, out tapados, isAntesDeTransformar);

        // 'texto' con los secretos de 'sesiones' tapados y, fuera de las marcas, sin lo que quita 'isQuitado' (null: nada). Las
        // dos búsquedas, en el texto y en lo que queda al quitarle eso (con el mapa de origen: un secreto que el servidor
        // escribió partido por algo de eso se recompone; si él mismo lo lleva, lo que se recompone es su forma 'quitado'), se
        // hacen sobre el original y se tapa la unión. Si se tapaba, se quitaba y se volvía a buscar, el corto de dos secretos
        // relacionados, ya cambiado por la marca, partía al largo, que no se reconocía y dejaba su resto. Con una sesión que se
        // cerró a mitad (Liberados), todo es una marca, como en TapadoSecretos.ATexto. Sin nada que tapar ni quitar, el mismo
        // string. Lo de en medio va a arrays del pool fijado, que vuelven a cero.
        // Si 'isQuitado' quita el ESC (las dos limpiezas que citan texto del servidor quitan los controles), lo que se quita es
        // la secuencia de escape entera que empieza en él (CSI, OSC, juego de caracteres o de dos bytes, con la gramática de la
        // salida de los comandos: ConversorTexto.SaltarEscape), no solo el ESC: un secreto que el servidor escribió con un color
        // o un título en medio se recompone, como en la salida de los comandos. Quitando solo el ESC quedaba el resto de la
        // secuencia («[0m») entre sus dos trozos, que salían en claro. Lo que una secuencia a medias se comería de un secreto
        // que la sigue ('\e(' + su primera letra) no lo deja en claro: ese secreto se encuentra en el texto sin quitar, y lo que
        // se escribe va por tramos entre las marcas, así que una secuencia sin terminar no entra en ninguna.
        // Sin 'isQuitado' y con isAntesDeTransformar (el texto se va a escapar, sanear o acotar), se busca igual a través de lo que
        // cambia el escape, los controles y los separadores (de un ESC, solo él o la secuencia entera), con las mismas variantes,
        // pero lo escrito no pierde nada: solo cambia por la marca lo que tapa. Un texto sin nada de eso (también con tildes o
        // «») no paga esas búsquedas. Lo que se da tal cual (TaparSinTransformar, la frontera de las respuestas) no busca así.
        private static string TaparYQuitar(string texto, SecretosSesion[] sesiones, Func<Rune, bool>? isQuitado, QuitadoEnum quitado, out int tapados, bool isAntesDeTransformar = false)
        {
            tapados = 0;
            bool isConSecretos = false;
            foreach (SecretosSesion sesion in sesiones)
                isConSecretos |= sesion.HasRegistrado;
            if (texto.Length == 0 || (!isConSecretos && isQuitado is null))
                return texto;

            int longitud = Encoding.UTF8.GetByteCount(texto);
            byte[] utf8 = PoolFijado.Alquilar(longitud);
            List<(byte[] Limpio, int[] Origen, int Limpios, QuitadoEnum Forma)> variantes = [];
            try
            {
                ReadOnlySpan<byte> bytes = utf8.AsSpan(0, Encoding.UTF8.GetBytes(texto, utf8));
                bool isAlgoQuitado = false;
                if (isQuitado is not null)
                    isAlgoQuitado = TapadoSecretos.AnadirVariantes(variantes, bytes, isQuitado, quitado, longitud);
                else if (isAntesDeTransformar && texto.AsSpan().ContainsAny(CaracteresQuitados.QuitadosAlLimpiar))
                    _ = TapadoSecretos.AnadirVariantes(variantes, bytes, CaracteresQuitados.IsQuitadoAlLimpiar, QuitadoEnum.AlLimpiar, longitud);

                List<(int Inicio, int Fin)> union = [];
                foreach (SecretosSesion sesion in sesiones)
                {
                    if (!sesion.HasRegistrado)
                        continue;

                    if (TapadoSecretos.Tramos(bytes, sesion, out List<(int Inicio, int Fin)> enElTexto, isQuitado is null ? quitado : QuitadoEnum.Ninguno) == EstadoSecretosEnum.Liberados)
                    {
                        tapados = 1;
                        return TapadoSecretos.Marca;
                    }

                    union.AddRange(enElTexto);
                    foreach ((byte[] limpio, int[] origen, int limpios, QuitadoEnum forma) in variantes)
                    {
                        if (TapadoSecretos.Tramos(limpio.AsSpan(0, limpios), sesion, out List<(int Inicio, int Fin)> enLoLimpio, forma) == EstadoSecretosEnum.Liberados)
                        {
                            tapados = 1;
                            return TapadoSecretos.Marca;
                        }

                        foreach ((int inicio, int fin) in enLoLimpio)
                            union.Add((origen[inicio], origen[fin - 1] + 1));
                    }
                }

                if (union.Count == 0 && !isAlgoQuitado)
                    return texto;

                List<(int Inicio, int Fin)> tramos = TapadoSecretos.Juntar(union);
                StringBuilder resultado = new(texto.Length);
                int hecho = 0;
                foreach ((int inicio, int fin) in tramos)
                {
                    AnadirSin(resultado, bytes[hecho..inicio], isQuitado);
                    _ = resultado.Append(TapadoSecretos.Marca);
                    hecho = fin;
                }

                AnadirSin(resultado, bytes[hecho..], isQuitado);
                tapados = tramos.Count;
                return resultado.ToString();
            }
            finally
            {
                PoolFijado.Devolver(utf8);
                TapadoSecretos.DevolverVariantes(variantes);
            }
        }

        // 'bytes' (UTF-8) en 'texto', sin lo que quita 'isQuitado' (null: nada) ni la secuencia de escape entera de un ESC que
        // quite. 'bytes' es un tramo entre marcas: una secuencia sin terminar acaba en su final.
        private static void AnadirSin(StringBuilder texto, ReadOnlySpan<byte> bytes, Func<Rune, bool>? isQuitado)
        {
            if (isQuitado is null)
            {
                _ = texto.Append(Encoding.UTF8.GetString(bytes));
                return;
            }

            Span<char> unidades = stackalloc char[2];
            for (int i = 0; i < bytes.Length;)
            {
                OperationStatus estado = Rune.DecodeFromUtf8(bytes[i..], out Rune runa, out int leidos);
                if (estado == OperationStatus.Done && IsInicioSecuencia(runa, isQuitado))
                {
                    i = ConversorTexto.SaltarEscape(bytes, i);
                    continue;
                }

                if (estado != OperationStatus.Done || !isQuitado(runa))
                    _ = texto.Append(unidades[..runa.EncodeToUtf16(unidades)]);
                i += leidos;
            }
        }

        // Si en 'runa' empieza una secuencia de escape que la limpieza quita entera: el ESC, si 'isQuitado' quita los controles.
        private static bool IsInicioSecuencia(Rune runa, Func<Rune, bool> isQuitado) => runa.Value == 0x1B && isQuitado(runa);
    }
}
