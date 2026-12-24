using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Unicode;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Seguridad.Bandeja;

namespace NativeSsh.Herramientas
{
    // ssh_logs con guardarLocal: la salida completa del cuerpo va por un flujo (EjecutarExecConFlujoAsync, sin el tope de 1 MiB
    // de las lecturas) a un archivo de la bandeja local, <bandeja>/logs/<id>.log, con un id aleatorio que nombra native_ssh
    // (el cliente no elige nada), creado sin pisar otro y solo del usuario (0600 en un directorio 0700; en Windows, la ACL de
    // la bandeja). Cero escrituras en el servidor. Cupo: MaxBytesLogLocal por archivo (lo que pase se descarta y se dice) y,
    // por sesión, MaxArchivosLogsLocales archivos o MaxBytesLogsLocales bytes. ssh_disconnect y el cierre de la sesión los
    // borran (SesionShell.LOGSLOCALES); cada guardado barre los de más de 24 h que ninguna sesión viva usa (restos de un
    // native_ssh que murió sin cerrar).
    // El log no se queda en la memoria del proceso: el archivo se escribe sin el búfer de FileStream, lo que se lee de él (la
    // vista previa y la línea de más) va a arrays fijados que vuelven a cero al pool, de la vista previa solo se pasa a texto
    // lo que va en la respuesta, y lo que el flujo guarda de las líneas en curso (TopeLogLocal) se pone a cero al acabar.
    // Antes quedaban copias de casi todo el log (medido con un log de pm2 de 600 líneas: 462 en UTF-8 y 600 en UTF-16), también
    // tras ssh_disconnect.
    public sealed partial class HerramientasSsh
    {
        internal const long MaxBytesLogLocal = 64L * 1024 * 1024;
        internal const int MaxArchivosLogsLocales = 20;
        internal const long MaxBytesLogsLocales = 256L * 1024 * 1024;
        private const int TimeoutLogsLocalSegundos = 300;
        private const int LineasVistaPreviaLogs = 10;
        private const int MaxCaracteresLineaVistaPrevia = 512;
        private static readonly TimeSpan AntiguedadBarridoLogs = TimeSpan.FromHours(24);

        // Solo para pruebas: se llama (y se espera) en tres puntos del guardado, con su nombre: «reservado» (el archivo ya tiene
        // su sitio en la sesión y aún no existe), «canal» (el canal exec terminó bien y el archivo sigue abierto) y «vista»
        // (justo antes de leer su vista previa), para colocar ahí lo que en producción solo coincide por una carrera (un
        // ssh_disconnect).
        internal Func<string, Task>? LogsLocalPrueba { get; init; }

        private async Task<string> GuardarLogsLocalAsync(SesionDeLlamada llamada, FuenteLogsEnum fuente, string nombre, int? lineas, DesdeLogs? desde, string? filtro, string presentacion, string estado, string aviso, string seleccion, string accesoJournal, string[] archivosPm2, EscrituraPedida? escritura, string? dockerSoloLectura, MarcasDockerGuardadas? marcas, DesdeLogs? hasta, bool isLineasPedidas, CancellationToken cancellationToken, string? home = null)
        {
            // Con journalctl -n (systemd sin filtro ni hasta) se cuentan entradas, no líneas (una entrada puede ocupar
            // varias y entre dos arranques va un «-- Boot … --»). Las cabeceras de pm2 llevan una marca de esta llamada.
            bool isPorEntradas = IsPorEntradas(fuente, lineas, filtro, hasta);
            string? marcaPm2 = fuente == FuenteLogsEnum.Pm2 ? MarcaCabeceraPm2() : null;
            SesionShell sesion = llamada.Sesion;
            BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.AsegurarLogs();
            BarrerLogsLocales(bandeja.Logs, AntiguedadBarridoLogs);
            string ruta = Path.Combine(bandeja.Logs, $"{Guid.NewGuid():N}.log");

            // Cupo duro: el sitio se reserva antes de escribir, bajo el candado de la sesión, y el archivo no
            // pasa de lo reservado; dos guardados a la vez no suman más que el cupo.
            long reservado = sesion.ReservarLogLocal(ruta, MaxBytesLogLocal, MaxArchivosLogsLocales, MaxBytesLogsLocales);
            if (reservado <= 0)
            {
                (int archivos, long bytes) = sesion.LogsLocales;
                throw new NativeSshException($"Cupo local de ssh_logs lleno en esta sesión: {archivos} archivos y {FormatearTamano(bytes)} (como mucho {MaxArchivosLogsLocales} archivos o {FormatearTamano(MaxBytesLogsLocales)}). ssh_disconnect los borra; o usa filtro y lineas sin guardarLocal. No se ha leído nada.");
            }

            if (LogsLocalPrueba is { } reservadoPrueba)
                await reservadoPrueba("reservado").ConfigureAwait(false);

            TimeSpan timeout = TimeoutForzado ?? TimeSpan.FromSeconds(TimeoutLogsLocalSegundos);
            ResultadoCanalExec? resultado = null;
            TopeLogLocal? flujo = null;
            long escritos;
            string vista;
            bool isCompleto = false;
            string erroresCuerpo = string.Empty;
            LineaDeMas deMas = LineaDeMas.Ninguna;
            bool isConMarca = false;
            int cabecerasPm2;
            try
            {
                // Sin el búfer de FileStream: se quedaba con lo último que pasó por él (hasta 4 KiB del log), sin poner a cero.
                FileStreamOptions opcionesArchivo = BandejaLocal.OpcionesArchivoNuevo(FileMode.CreateNew);
                opcionesArchivo.BufferSize = 0;
                using FileStream archivo = new(ruta, opcionesArchivo);
                flujo = new TopeLogLocal(archivo, reservado, archivosPm2, marcaPm2 ?? string.Empty, sesion.Secretos);
                long inicio = Stopwatch.GetTimestamp();
                gestor.ExigirVigente(llamada);
                resultado = await sesion.EjecutarExecConFlujoAsync(ConstruirCuerpoLogs(fuente, nombre, lineas + 1, desde, filtro, idMarca: null, dockerSoloLectura, marcas, hasta, marcaPm2, isConHome: true, home: home), null, flujo, static _ => { }, timeout, escritura, cancellationToken).ConfigureAwait(false);
                TimeSpan transcurrido = Stopwatch.GetElapsedTime(inicio);
                ErroresCanal errores = DepurarErrores(resultado, sesion.Secretos);
                int codigo = resultado.CodigoSalida switch
                {
                    null => throw new NativeSshException(resultado.SenalSalida is { Length: > 0 } senal ? $"La lectura del log terminó por la señal {CitarTextoCortoServidor(senal, sesion.Secretos)} sin código de salida." : "La lectura del log terminó sin código de salida (¿se cerró el canal?)."),
                    int valor when IsTiempoAgotadoRemoto(valor, transcurrido, timeout) => throw new NativeSshException($"La lectura del log no terminó en {timeout.TotalSeconds:0.#} s (tiempo agotado); se detuvo en el servidor. Pide menos líneas o usa filtro o desde."),
                    int valor when valor is CodigoTimeoutRemotoKill or CodigoTimeoutRemotoTerm => throw new NativeSshException(DescribirMuertePorSenal(valor, transcurrido, timeout, errores.Texto)),
                    int valor => valor
                };
                if (codigo != 0)
                    throw new NativeSshException(DescribirFalloCuerpoLogs(fuente, codigo, errores));

                if (LogsLocalPrueba is { } canalPrueba)
                    await canalPrueba("canal").ConfigureAwait(false);
                flujo.Cerrar();
                // Una secuencia UTF-8 a medias al final no es UTF-8 válido (con el archivo cortado, se cortó ahí: no se mira).
                if (!flujo.IsCortado)
                    flujo.Terminar();
                // Las cabeceras de pm2 que de verdad se guardaron (con el archivo cortado pueden faltar las últimas), contadas al
                // escribirlas: antes de borrar el flujo, que guarda la última línea.
                cabecerasPm2 = flujo.Cabeceras;
                archivo.Flush();
                // Se cierra ya (antes del final del bloque) para abrir la guardia sobre el archivo terminado.
                archivo.Dispose();
                // Con 'lineas' se pidió una de más por archivo (una entrada de más en systemd con -n); si llegó, había más:
                // se quita (la más antigua) y se dice. Con el archivo cortado no se mira (lo guardado es el principio, no las
                // últimas). Las marcas de las cabeceras de pm2 se quitan siempre.
                if ((lineas is not null && !flujo.IsCortado) || marcaPm2 is not null || isPorEntradas)
                    deMas = QuitarLineaDeMas(ruta, archivosPm2, flujo.IsCortado ? null : lineas, marcaPm2, isPorEntradas);
                // Las marcas de pm2 que se escribieron (BytesMarcas) son parte de lo que QuitarLineaDeMas quitó (deMas.Bytes).
                escritos = flujo.Escritos + flujo.BytesMarcas - deMas.Bytes;
                // La vista previa se lee antes de entregar el archivo a la sesión: hasta entonces es solo de este guardado y el
                // cierre de la sesión (ssh_disconnect) no lo borra; después, la respuesta ya no vuelve a abrirlo. Si la sesión
                // se cerró mientras tanto, no se entrega: el error lo dice y el 'finally' lo borra.
                if (LogsLocalPrueba is { } vistaPrueba)
                    await vistaPrueba("vista").ConfigureAwait(false);
                vista = VistaPreviaLogLocal(ruta, escritos, sesion.Secretos);
                // El archivo no va en la respuesta: si guarda la marca (un secreto de la sesión tapado al escribirlo, o la que ya
                // traía el log), la respuesta lo dice con la marca y la frontera le pone su aviso (FiltroTapado). Se mira el
                // archivo terminado, sin la línea de más que se quitó; lo que enseña la vista previa no basta.
                isConMarca = IsConMarcaArchivo(ruta, escritos);
                if (!sesion.CompletarLogLocal(ruta, escritos, GuardiaArchivo.AbrirGuardia(ruta)))
                    throw new NativeSshException(sesion.MensajeCerradaDuranteLaOperacion);
                isCompleto = true;
                aviso = string.Join(' ', aviso, AvisoErroresLogs(errores)).Trim();
                erroresCuerpo = errores.Texto;
            }
            finally
            {
                // Lo que el canal y el flujo tienen del log, a cero (si el canal sigue vivo tras una cancelación, el flujo lo
                // suelta la escritura en curso: TopeLogLocal.Borrar).
                resultado?.Borrar();
                flujo?.Borrar();
                if (!isCompleto)
                {
                    BorrarLogLocal(ruta);
                    sesion.QuitarLogLocal(ruta);
                }
            }

            StringBuilder texto = new(4096);
            _ = texto.Append(presentacion).Append('\n');
            if (estado.Length > 0)
                _ = texto.Append(estado).Append('\n');
            if (aviso.Length > 0)
                _ = texto.Append("Aviso: ").Append(aviso).Append('\n');
            long lineasGuardadas = flujo.Lineas - deMas.Lineas;
            // Sin ninguna entrada y con el journal ilegible para el usuario, se dice en lugar de la selección (el archivo queda,
            // con lo que dio journalctl).
            string? causa = fuente == FuenteLogsEnum.Systemd && lineasGuardadas <= 1 ? CausaJournalIlegible(accesoJournal, erroresCuerpo, vista) : null;
            _ = causa is not null
                ? texto.Append(LineaJournalIlegible(nombre, causa)).Append('\n')
                : texto.Append(CultureInfo.InvariantCulture, $"--- {seleccion}: guardadas en un archivo LOCAL de la máquina donde corre native_ssh (NO del servidor) ---\n");
            _ = texto.Append(CultureInfo.InvariantCulture, $"archivo local: {ruta}\n");
            _ = texto.Append(CultureInfo.InvariantCulture, $"{(cabecerasPm2 > 0 ? $"{lineasGuardadas - cabecerasPm2} líneas del log (y {cabecerasPm2} cabeceras de archivo)" : deMas.Entradas is { } entradas ? $"{entradas} entradas del journal ({lineasGuardadas} líneas)" : $"{lineasGuardadas} líneas")}, {escritos} bytes{(flujo.IsCortado ? DescribirCorteLogLocal(flujo.Recibidos, flujo.Escritos, flujo.Lineas, reservado) : string.Empty)}{DescribirLineaDeMas(deMas, lineas, isLineasPedidas)}{(flujo.IsUtf8Valido ? string.Empty : "; no es UTF-8 válido")}{(flujo.HasNul ? "; trae bytes NUL (datos binarios)" : string.Empty)}{(isConMarca ? $"; lleva la marca {TapadoSecretos.Marca}" : string.Empty)}.\n");
            _ = texto.Append("Léelo con las herramientas locales de tu cliente; NUNCA pases esa ruta a ssh_read_file ni a ssh_search (leen del servidor). Si no tienes herramientas locales, repite sin guardarLocal con filtro y lineas. ssh_disconnect lo borra.\n");
            _ = texto.Append(vista.Length == 0 ? "[vacío]" : $"[vista previa: las últimas líneas]\n{vista}");
            return texto.ToString();
        }

        // Las últimas LineasVistaPreviaLogs líneas (del último trozo del archivo), cada una cortada a MaxCaracteresLineaVistaPrevia.
        // El trozo va a un array fijado que vuelve a cero al pool, y solo se pasa a texto lo que se enseña: de cada línea, lo que
        // cabe en MaxCaracteresLineaVistaPrevia caracteres (con uno de más, para saber si sigue). Antes se pasaba a string el
        // trozo entero, y otra vez al recortarlo y al partirlo en líneas, aunque solo se enseñen las últimas.
        // Los secretos de ssh_input de la sesión ('secretos') se tapan en los bytes de cada línea antes de cortarla, también uno
        // que cruce el corte, y el corte no deja un trozo de ninguno (antes se cortaba primero, y el filtro de las respuestas no
        // reconocía el trozo que quedaba a la vista), ni parte una marca ni un par sustituto.
        private static string VistaPreviaLogLocal(string ruta, long tamano, SecretosSesion? secretos)
        {
            if (tamano == 0)
                return string.Empty;

            int leer = (int)Math.Min(tamano, 64 * 1024);
            byte[] bytes = PoolFijado.Alquilar(leer);
            try
            {
                using (SafeFileHandle archivo = File.OpenHandle(ruta, FileMode.Open, FileAccess.Read, FileShare.Read))
                    LeerEntero(archivo, bytes.AsSpan(0, leer), tamano - leer);

                ReadOnlySpan<byte> leido = bytes.AsSpan(0, leer);
                // Sin salto al final, la última línea puede estar cortada (el tope de guardarLocal corta en bytes, y un secreto
                // que llegó con ssh_input después de escribir el archivo no se tapó al escribirlo): lo que al final puede ser el
                // principio de un secreto de la sesión no se enseña (TapadoSecretos.CorteSinTrozo con el final por llegar), y la
                // línea lleva « […]». Un secreto no lleva saltos: el corte cae siempre en la última línea.
                bool isSinFinal = false;
                if (secretos is { HasRegistrado: true } && leido[^1] != (byte)'\n')
                {
                    if (TapadoSecretos.CorteSinTrozo(leido, leido.Length, isFinalIncompleto: true, secretos, out int fin, out _) == EstadoSecretosEnum.Liberados)
                        return TapadoSecretos.Marca;
                    isSinFinal = fin < leido.Length;
                    leido = leido[..fin];
                }

                ReadOnlySpan<byte> trozo = isSinFinal ? leido : leido.TrimEnd((byte)'\n');
                int lineas = trozo.Count((byte)'\n') + 1;
                // Los últimos 64 KiB son un trozo de una sola línea: se enseña su final, marcado.
                if (leer < tamano && lineas == 1)
                    return $"[…]{FinalDeLinea(trozo, secretos)}{(isSinFinal ? " […]" : string.Empty)}\n";

                ReadOnlySpan<byte> resto = trozo;
                for (int i = Math.Max(leer < tamano ? 1 : 0, lineas - LineasVistaPreviaLogs); i > 0; i--)
                    resto = resto[(resto.IndexOf((byte)'\n') + 1)..];
                StringBuilder vista = new();
                while (true)
                {
                    int salto = resto.IndexOf((byte)'\n');
                    string linea = PrincipioDeLinea(salto < 0 ? resto : resto[..salto], secretos);
                    _ = vista.Append(linea);
                    if (salto < 0)
                        return vista.Append(isSinFinal && !linea.EndsWith(" […]", StringComparison.Ordinal) ? " […]" : string.Empty).Append('\n').ToString();
                    _ = vista.Append('\n');
                    resto = resto[(salto + 1)..];
                }
            }
            finally
            {
                PoolFijado.Devolver(bytes);
            }
        }

        // Bytes que dan con seguridad más de MaxCaracteresLineaVistaPrevia caracteres: cada carácter ocupa como mucho 4 bytes (y
        // una secuencia no válida da un U+FFFD por cada 3 bytes como mucho).
        private const int MaxBytesTextoLineaVistaPrevia = 4 * (MaxCaracteresLineaVistaPrevia + 1);

        // El principio de una línea como texto, cortado a MaxCaracteresLineaVistaPrevia caracteres con ' […]' si sigue: se pasa a
        // texto hasta un poco más de lo que se enseña (lo que quede cortado al final de lo pasado cae detrás del corte). Con
        // secretos (uno que llegó con ssh_input después de escribir el archivo), las apariciones se buscan en la línea entera y
        // el corte en bytes cae fuera de ellas, detrás de la que cruza (sale entera, como la marca); cada aparición más larga que
        // la marca da para más bytes, porque al taparla el texto encoge. Antes el corte en bytes partía una aparición, y con las
        // marcas de delante encogiendo el texto el trozo quedaba dentro de los 512 caracteres.
        private static string PrincipioDeLinea(ReadOnlySpan<byte> linea, SecretosSesion? secretos)
        {
            int corte = Math.Min(linea.Length, MaxBytesTextoLineaVistaPrevia);
            string texto;
            if (secretos is { HasRegistrado: true })
            {
                if (TapadoSecretos.Tramos(linea, secretos, out List<(int Inicio, int Fin)> tramos) == EstadoSecretosEnum.Liberados)
                    return TapadoSecretos.Marca;
                foreach ((int inicio, int fin) in tramos)
                    if (inicio < corte)
                        corte = Math.Min(linea.Length, corte + Math.Max(0, fin - inicio - TapadoSecretos.MarcaUtf8.Length));
                corte = TapadoSecretos.FueraDeAparicion(tramos, corte, isAlFinal: true);
                while (tramos.Count > 0 && tramos[^1].Inicio >= corte)
                    tramos.RemoveAt(tramos.Count - 1);
                StringBuilder tapado = new(corte);
                _ = TapadoSecretos.Anadir(tapado, linea[..corte], tramos);
                texto = tapado.ToString();
            }
            else
                texto = Encoding.UTF8.GetString(linea[..corte]);

            bool isSigue = corte < linea.Length;
            if (texto.Length <= MaxCaracteresLineaVistaPrevia)
                return isSigue ? texto + " […]" : texto;

            int caracteres = MaxCaracteresLineaVistaPrevia;
            if (char.IsHighSurrogate(texto[caracteres - 1]))
                caracteres--;
            caracteres = TapadoSecretos.CorteDelTexto(texto, caracteres, isAlFinal: false);
            return texto[..caracteres] + " […]";
        }

        // Los últimos MaxCaracteresLineaVistaPrevia caracteres de una línea, sin pasarla entera a texto: desde el principio de una
        // secuencia UTF-8 (sin los bytes de continuación de una que empezó antes). Con secretos, las apariciones se buscan en la
        // línea entera y el principio en bytes cae fuera de ellas, delante de la que cruza (sale entera), dejando sitio para lo
        // que encogen las de más de la marca (como PrincipioDeLinea): antes el principio en bytes partía una aparición y quedaba
        // a la vista su final.
        private static string FinalDeLinea(ReadOnlySpan<byte> linea, SecretosSesion? secretos)
        {
            int desde = Math.Max(0, linea.Length - MaxBytesTextoLineaVistaPrevia);
            string texto;
            if (secretos is { HasRegistrado: true })
            {
                if (TapadoSecretos.Tramos(linea, secretos, out List<(int Inicio, int Fin)> tramos) == EstadoSecretosEnum.Liberados)
                    return TapadoSecretos.Marca;
                for (int i = tramos.Count - 1; i >= 0; i--)
                    if (tramos[i].Fin > desde)
                        desde = Math.Max(0, desde - Math.Max(0, tramos[i].Fin - tramos[i].Inicio - TapadoSecretos.MarcaUtf8.Length));
                desde = TapadoSecretos.FueraDeAparicion(tramos, desde, isAlFinal: false);
                if (!IsInicioDeAparicion(tramos, desde))
                    desde = SinContinuaciones(linea, desde);
                List<(int Inicio, int Fin)> detras = [];
                foreach ((int inicio, int fin) in tramos)
                    if (inicio >= desde)
                        detras.Add((inicio - desde, fin - desde));
                StringBuilder tapado = new(linea.Length - desde);
                _ = TapadoSecretos.Anadir(tapado, linea[desde..], detras);
                texto = tapado.ToString();
            }
            else
                texto = Encoding.UTF8.GetString(linea[SinContinuaciones(linea, desde)..]);

            if (texto.Length <= MaxCaracteresLineaVistaPrevia)
                return texto;

            int inicioTexto = texto.Length - MaxCaracteresLineaVistaPrevia;
            if (char.IsLowSurrogate(texto[inicioTexto]))
                inicioTexto++;
            inicioTexto = TapadoSecretos.CorteDelTexto(texto, inicioTexto, isAlFinal: true);
            return texto[inicioTexto..];
        }

        // 'desde' sin los bytes de continuación de una secuencia UTF-8 que empezó antes (como mucho 3), si no es el principio.
        private static int SinContinuaciones(ReadOnlySpan<byte> linea, int desde)
        {
            for (int i = 0; i < 3 && desde > 0 && desde < linea.Length && (linea[desde] & 0xC0) == 0x80; i++)
                desde++;
            return desde;
        }

        private static bool IsInicioDeAparicion(List<(int Inicio, int Fin)> tramos, int posicion)
        {
            foreach ((int inicio, int _) in tramos)
                if (inicio == posicion)
                    return true;
            return false;
        }

        // Si los 'tamano' bytes del archivo local llevan la marca de un secreto tapado.
        private static bool IsConMarcaArchivo(string ruta, long tamano)
        {
            using SafeFileHandle archivo = File.OpenHandle(ruta, FileMode.Open, FileAccess.Read, FileShare.Read);
            return TapadoSecretos.IsConMarca(archivo, tamano);
        }

        // Lee 'destino' entero desde 'posicion' (RandomAccess puede devolver menos de lo pedido).
        private static void LeerEntero(SafeFileHandle archivo, Span<byte> destino, long posicion)
        {
            while (!destino.IsEmpty)
            {
                int leidos = RandomAccess.Read(archivo, destino, posicion);
                if (leidos <= 0)
                    throw new IOException("El archivo local del log se acortó mientras se leía.");
                destino = destino[leidos..];
                posicion += leidos;
            }
        }

        // El archivo local quedó cortado: cuánto llegó y cuánto se guardó, dónde se cortó (se guarda el principio: las
        // líneas más antiguas de la selección; faltan las más recientes), por qué (el máximo de un archivo o lo que quedaba del
        // cupo de la sesión) y cómo obtener el resto.
        internal static string DescribirCorteLogLocal(long recibidos, long escritos, long lineas, long reservado)
        {
            string motivo = reservado < MaxBytesLogLocal
                ? $"es lo que quedaba del cupo de guardarLocal de la sesión ({FormatearTamano(MaxBytesLogsLocales)}; ssh_disconnect lo libera)"
                : $"es el máximo de un archivo de guardarLocal ({FormatearTamano(MaxBytesLogLocal)})";
            return $"; CORTADO: llegaron {recibidos.ToString(CultureInfo.InvariantCulture)} bytes y solo se guardaron los primeros {escritos.ToString(CultureInfo.InvariantCulture)} (hasta la línea {lineas.ToString(CultureInfo.InvariantCulture)} del archivo): son las más antiguas de la selección y faltan las más recientes, porque {motivo}. Para el resto, acota con desde y hasta, usa filtro o pide las últimas 'lineas'";
        }

        // Lo que se quitó del archivo local por la línea de más: las secciones donde llegó (los archivos de pm2 por su nombre;
        // "" para la salida entera de las otras fuentes), los bytes quitados (también los de las marcas de las cabeceras de pm2)
        // y las líneas quitadas. Entradas: con journalctl -n (IsPorEntradas), las entradas que quedan; si no, null.
        internal readonly record struct LineaDeMas(string[] Secciones, long Bytes, int Lineas, long? Entradas = null)
        {
            public static readonly LineaDeMas Ninguna = new([], 0, 0);

            // Las líneas quitadas por haber más de las pedidas (no las marcas de pm2, que no son líneas).
            public bool IsTruncado => Secciones.Length > 0;
        }

        // systemd sin filtro ni hasta va con journalctl -n, que cuenta entradas (filtro y hasta van por tail, que cuenta
        // líneas).
        internal static bool IsPorEntradas(FuenteLogsEnum fuente, int? lineas, string? filtro, DesdeLogs? hasta) =>
            fuente == FuenteLogsEnum.Systemd && lineas is not null && filtro is null && hasta is null;

        // La marca de las cabeceras de pm2 de una llamada (ConstruirCuerpoLogs): un id aleatorio que ninguna línea del log puede
        // traer por casualidad.
        internal static string MarcaCabeceraPm2() => $" ns{Guid.NewGuid():N}";

        // Cada entrada de journalctl -o short-iso empieza por su fecha (2026-11-05T…); sus líneas de continuación van con
        // espacios delante, y los marcadores («-- Boot … --», «-- No entries --») empiezan por «-- ».
        internal static bool IsInicioEntrada(ReadOnlySpan<byte> linea) =>
            linea.Length > 10 && char.IsAsciiDigit((char)linea[0]) && char.IsAsciiDigit((char)linea[1]) && char.IsAsciiDigit((char)linea[2]) && char.IsAsciiDigit((char)linea[3])
                && linea[4] == '-' && char.IsAsciiDigit((char)linea[5]) && char.IsAsciiDigit((char)linea[6]) && linea[7] == '-' && char.IsAsciiDigit((char)linea[8]) && char.IsAsciiDigit((char)linea[9]) && linea[10] == 'T';

        // El cuerpo pidió 'lineas' + 1 por sección (cada archivo de pm2 tras su cabecera '==> «nombre» <==' con la marca de
        // la llamada; en las otras fuentes, la salida entera). Una sección con lineas + 1 líneas tenía más de las pedidas: se
        // quita su primera línea (la más antigua). Con isPorEntradas (journalctl -n) se cuentan entradas: con lineas + 1, se
        // quita la primera entrada entera, con sus líneas de continuación y el marcador que la separe de la siguiente.
        // lineas null: no se quita nada por eso (todas, o el archivo quedó cortado). marcaPm2: la marca
        // que llevan las cabeceras de pm2 (solo es cabecera la línea con ella), que se quita siempre. Reescribe el
        // archivo local (como mucho MaxBytesLogLocal, en memoria) solo si quita algo. No toca el servidor.
        // El archivo va entero a un array fijado que vuelve a cero al pool (antes, File.ReadAllBytes lo dejaba en un array suelto),
        // y se reescribe en su sitio con el mismo descriptor.
        internal static LineaDeMas QuitarLineaDeMas(string ruta, string[] archivosPm2, int? lineas, string? marcaPm2 = null, bool isPorEntradas = false)
        {
            using SafeFileHandle archivo = File.OpenHandle(ruta, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            // Como mucho MaxBytesLogLocal (cabe en un int): lo que guarda TopeLogLocal.
            int largo = checked((int)RandomAccess.GetLength(archivo));
            byte[] contenido = PoolFijado.Alquilar(largo);
            try
            {
                LeerEntero(archivo, contenido.AsSpan(0, largo), 0);
                return QuitarLineaDeMas(archivo, contenido, largo, archivosPm2, lineas, marcaPm2, isPorEntradas);
            }
            finally
            {
                PoolFijado.Devolver(contenido);
            }
        }

        private static LineaDeMas QuitarLineaDeMas(SafeFileHandle archivo, byte[] contenido, int largo, string[] archivosPm2, int? lineas, string? marcaPm2, bool isPorEntradas)
        {
            byte[] marca = Encoding.UTF8.GetBytes(marcaPm2 ?? string.Empty);
            byte[][] cabeceras = Array.ConvertAll(archivosPm2, nombre => Encoding.UTF8.GetBytes($"==> «{nombre}» <=={marcaPm2}"));
            List<(int Inicio, int Largo, int Lineas)> quitar = [];
            List<string> secciones = [];
            string seccion = string.Empty;
            int inicioPrimera = -1;
            int finPrimera = 0;
            int cuenta = 0;
            long entradas = 0;
            int posicion = 0;
            void CerrarSeccion()
            {
                if (lineas is { } n && cuenta == n + 1 && inicioPrimera >= 0)
                {
                    quitar.Add((inicioPrimera, finPrimera - inicioPrimera, isPorEntradas ? ContarSaltos(contenido.AsSpan(inicioPrimera, finPrimera - inicioPrimera)) : 1));
                    secciones.Add(seccion);
                    if (isPorEntradas)
                        entradas--;
                }
            }

            while (posicion < largo)
            {
                int salto = Array.IndexOf(contenido, (byte)'\n', posicion, largo - posicion);
                int finLinea = salto < 0 ? largo : salto;
                int siguiente = salto < 0 ? largo : salto + 1;
                ReadOnlySpan<byte> linea = contenido.AsSpan(posicion, finLinea - posicion);
                int cabecera = marca.Length == 0 ? -1 : IndiceCabecera(cabeceras, linea);
                if (cabecera >= 0)
                {
                    CerrarSeccion();
                    quitar.Add((finLinea - marca.Length, marca.Length, 0));
                    seccion = archivosPm2[cabecera];
                    (cuenta, inicioPrimera) = (0, -1);
                }
                else if (!isPorEntradas)
                {
                    if (cuenta == 0)
                        (inicioPrimera, finPrimera) = (posicion, siguiente);
                    cuenta++;
                }
                else if (IsInicioEntrada(linea))
                {
                    // La primera entrada llega hasta donde empieza la segunda (sus continuaciones y un «-- Boot … --»).
                    if (cuenta == 0)
                        inicioPrimera = posicion;
                    else if (cuenta == 1)
                        finPrimera = posicion;
                    cuenta++;
                    entradas++;
                }

                posicion = siguiente;
            }

            if (isPorEntradas && cuenta == 1)
                finPrimera = largo;
            CerrarSeccion();
            quitar.Sort(static (x, y) => x.Inicio.CompareTo(y.Inicio));
            long? entradasQuedan = isPorEntradas ? entradas : null;
            if (quitar.Count == 0)
                return new LineaDeMas([], 0, 0, entradasQuedan);

            long bytes = 0;
            int lineasQuitadas = 0;
            long escritos = 0;
            int desde = 0;
            foreach ((int inicio, int largoQuitado, int quitadas) in quitar)
            {
                RandomAccess.Write(archivo, contenido.AsSpan(desde, inicio - desde), escritos);
                escritos += inicio - desde;
                desde = inicio + largoQuitado;
                bytes += largoQuitado;
                lineasQuitadas += quitadas;
            }

            RandomAccess.Write(archivo, contenido.AsSpan(desde, largo - desde), escritos);
            escritos += largo - desde;
            RandomAccess.SetLength(archivo, escritos);
            return new LineaDeMas([.. secciones], bytes, lineasQuitadas, entradasQuedan);
        }

        private static int ContarSaltos(ReadOnlySpan<byte> bytes) => bytes.Count((byte)'\n');

        private static int IndiceCabecera(byte[][] cabeceras, ReadOnlySpan<byte> linea)
        {
            for (int i = 0; i < cabeceras.Length; i++)
                if (linea.SequenceEqual(cabeceras[i]))
                    return i;
            return -1;
        }

        // Lo que dice la respuesta si había más líneas que las pedidas (o que el tope de 100000 sin acotador: entonces
        // no las pidió el modelo y no se dice «pedidas»).
        private static string DescribirLineaDeMas(LineaDeMas deMas, int? lineas, bool isLineasPedidas)
        {
            if (!deMas.IsTruncado || lineas is not { } pedidas)
                return string.Empty;

            string n = pedidas.ToString(CultureInfo.InvariantCulture);
            bool isEntera = deMas.Secciones is [""];
            string donde = isEntera ? string.Empty : $" en {string.Join(", ", Array.ConvertAll(deMas.Secciones, static s => $"«{s}»"))}";
            string unidad = deMas.Entradas is null ? "líneas" : "entradas";
            string habia = isLineasPedidas ? $"más {unidad} que las {n} pedidas" : $"más de {n} {unidad}";
            return $"; TRUNCADO: había {habia}{donde} y se guardaron {(isEntera ? "las" : "sus")} últimas {n}; para revisar más a fondo, repite con desde y hasta o con filtro";
        }

        private static void BorrarLogLocal(string ruta)
        {
            try
            {
                File.Delete(ruta);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Lo quitará el barrido de 24 h; se registra para no perderlo.
                DepuracionInterna.Escribir($"no se pudo borrar el log local {ruta}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        // Borra de la bandeja de logs los '<id>.log' (solo esos nombres: 32 hexadecimales) que llevan más de 'antiguedad' sin
        // tocarse y que nadie tiene en uso: ni una sesión de este proceso ni otro native_ssh del mismo usuario (que comparte la
        // bandeja por defecto). Lo segundo, con el bloqueo propio de GuardiaArchivo: la guardia de una sesión viva tiene uno
        // compartido y el barrido solo borra si consigue el exclusivo; ante cualquier error, no borra. No sigue enlaces.
        private static void BarrerLogsLocales(string directorio, TimeSpan antiguedad)
        {
            EnumerationOptions opcionesBusqueda = new() { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
            DateTime limite = DateTime.UtcNow - antiguedad;
            foreach (string ruta in Directory.EnumerateFiles(directorio, "*.log", opcionesBusqueda))
            {
                if (!IsNombreLogLocal(Path.GetFileName(ruta)) || SesionShell.IsLogLocalEnUso(ruta))
                    continue;

                try
                {
                    if (File.GetLastWriteTimeUtc(ruta) < limite)
                        _ = GuardiaArchivo.BorrarSiLibre(ruta);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Flujo normal: desapareció entre listarlo y mirarlo; se mira en el siguiente barrido.
                    DepuracionInterna.Escribir($"barrido de logs: no se pudo mirar '{ruta}': {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        // '<32 hexadecimales en minúsculas>.log', el nombre que da native_ssh.
        internal static bool IsNombreLogLocal(string nombre)
        {
            if (nombre.Length != 36 || !nombre.EndsWith(".log", StringComparison.Ordinal))
                return false;
            foreach (char c in nombre.AsSpan(0, 32))
                if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                    return false;
            return true;
        }

        // El flujo hacia el archivo local: escribe hasta 'tope' bytes y descarta el resto (IsCortado), y cuenta las líneas, si
        // lo guardado es UTF-8 válido (por trozos, con el estado del decodificador entre ellos) y las líneas que son exactamente
        // la cabecera '==> «nombre» <==' de uno de los archivos de pm2 (sin releer el archivo después).
        // marcaPm2: la que lleva cada cabecera tras '<==' (MarcaCabeceraPm2; vacía, sin marca). La marca no cuenta para el tope
        // ni en Escritos ni en Recibidos (QuitarLineaDeMas la quita del archivo): tras el texto de una cabecera ya escrito
        // entero, lo que sigue se retiene mientras coincide con la marca y su salto; si es ella, la marca se escribe sin contar
        // y el salto cuenta; si no, se escribe como cualquier dato. Así el corte nunca deja una marca a medias.
        // Lo que guarda de las líneas en curso, de lo retenido y de una secuencia UTF-8 partida entre dos escrituras va en arrays
        // fijados que Borrar pone a cero y devuelve al pool; con el lector del canal aún escribiendo (una cancelación), los suelta
        // él al acabar su escritura (TurnoEscritura). UTF-8 se comprueba sin pasar a UTF-16: antes el decodificador dejaba en un
        // char[] el último trozo del log como texto.
        // secretos: los de ssh_input de la sesión. El archivo es lo que devolvió el servidor y el modelo lo lee: cada aparición
        // se cambia por la marca en bytes antes de guardar, y lo que al final de una escritura puede ser el principio de uno se
        // retiene hasta la siguiente o hasta Cerrar, como en la salida de los comandos (BufferSalida), para que un secreto partido
        // entre dos lecturas del canal no llegue entero al archivo. Si la sesión se cierra mientras tanto, se guarda la marca y
        // nada más (el archivo se borra con ella).
        internal sealed class TopeLogLocal(Stream destino, long tope, string[] archivosPm2, string marcaPm2 = "", SecretosSesion? secretos = null) : Stream
        {
            private readonly TurnoEscritura _turno = new();
            private readonly byte[][] _cabeceras = Array.ConvertAll(archivosPm2, nombre => Encoding.UTF8.GetBytes($"==> «{nombre}» <=={marcaPm2}"));
            // El texto de cada cabecera sin la marca; sin marca no se retiene nada.
            private readonly byte[][] _visibles = marcaPm2.Length == 0 ? [] : Array.ConvertAll(archivosPm2, nombre => Encoding.UTF8.GetBytes($"==> «{nombre}» <=="));
            private readonly byte[] _marcaYSalto = Encoding.UTF8.GetBytes(marcaPm2 + "\n");
            private byte[] _retenidos = PoolFijado.Alquilar(Encoding.UTF8.GetByteCount(marcaPm2) + 1);
            // Una secuencia UTF-8 que el final de una escritura dejó a medias (como mucho 3 bytes, y el que la completa).
            private byte[] _pendientes = PoolFijado.Alquilar(4);
            private int _largoPendientes;
            private int _largoRetenidos;
            private bool _isRetiendo;
            // La marca retenida va al archivo: el texto de su cabecera se escribió entero (el tope no lo cortó).
            private bool _isMarcaEscribible;
            // Ya se descartó algo por el tope (desde entonces se descarta todo lo que cuenta).
            private bool _isDescartado;
            // La línea en curso de lo recibido (no de lo escrito), solo mientras quepa en el texto de cabecera más largo: con
            // ella se reconocen las cabeceras también después del corte, para no contar sus marcas en Recibidos.
            private byte[]? _lineaRecibida;
            private int _largoRecibida;
            private bool _isRecibidaLarga;
            private long _saltos;
            // La línea en curso, solo mientras quepa en la cabecera más larga: una más larga no puede ser una cabecera.
            private byte[]? _linea;
            private int _largoLinea;
            private bool _isLineaLarga;
            private int _cabecerasCompletas;
            // Lo retenido por si era el principio de un secreto de la sesión (aún no escrito).
            private byte[] _colaSecreto = [];
            private int _largoColaSecreto;
            // Los bytes originales del final de la última marca escrita, si es lo último que se escribió (lo retenido empieza
            // justo detrás): una aparición que empiece en ellos y siga en lo que llega es la misma marca. Como mucho los de la
            // forma más larga menos uno (una aparición que cruce no empieza antes).
            private byte[] _ventana = [];
            private int _largoVentana;
            private bool _isSesionCerrada;
            // El tope cayó a mitad de una marca (EscribirMarca): ya no se guarda nada.
            private bool _isLleno;

            // Sin las marcas de las cabeceras de pm2 (BytesMarcas): lo que queda en el archivo cuando se quitan.
            public long Escritos { get; private set; }
            public long Recibidos { get; private set; }
            public long BytesMarcas { get; private set; }
            private byte _ultimo = (byte)'\n';

            // Como la cabecera de ssh_read_file: una última línea sin salto final también cuenta.
            public long Lineas => _saltos + (_ultimo == (byte)'\n' ? 0 : 1);
            public bool IsCortado => Recibidos > Escritos;
            public bool IsUtf8Valido { get; private set; } = true;
            public bool HasNul { get; private set; }

            // Como Lineas: una última línea sin salto final que sea una cabecera también cuenta.
            public int Cabeceras => _cabecerasCompletas + (IsLineaCabecera() ? 1 : 0);

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => Escritos + BytesMarcas;

            public override long Position
            {
                get => Escritos + BytesMarcas;
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                _turno.Entrar(this);
                try
                {
                    if (secretos is { HasRegistrado: true } sesion)
                        TaparYEscribir(buffer, sesion);
                    else
                        Escribir(buffer);
                }
                finally
                {
                    if (_turno.Salir())
                        Devolver();
                }
            }

            // Lo que guarda del log, a cero y de vuelta al pool. Con una escritura en curso en otro hilo, lo hace esa escritura al
            // acabar. Llamarlo otra vez no hace nada.
            public void Borrar()
            {
                if (_turno.Soltar())
                    Devolver();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                    Borrar();

                base.Dispose(disposing);
            }

            private void Devolver()
            {
                PoolFijado.Devolver(_retenidos);
                PoolFijado.Devolver(_pendientes);
                if (_lineaRecibida is not null)
                    PoolFijado.Devolver(_lineaRecibida);
                if (_linea is not null)
                    PoolFijado.Devolver(_linea);
                if (_colaSecreto.Length > 0)
                    PoolFijado.Devolver(_colaSecreto);
                if (_ventana.Length > 0)
                    PoolFijado.Devolver(_ventana);
                _colaSecreto = [];
                _largoColaSecreto = 0;
                _ventana = [];
                _largoVentana = 0;
                _retenidos = [];
                _pendientes = [];
                _lineaRecibida = null;
                _linea = null;
                _largoPendientes = 0;
            }

            // Cada escritura del canal se tapa con lo retenido de la anterior y con la ventana de la última marca, en bytes, con
            // el corte sin trozo (TapadoSecretos.CorteSinTrozo, con el final por llegar): se escribe hasta él y se retiene lo de
            // detrás, que puede ser el principio de un secreto. Si ese principio empieza dentro de una aparición, la aparición se
            // escribe (la marca) y se retiene lo de detrás; si la siguiente escritura la alarga (dos secretos solapados, 'hunter2'
            // y 'hunter2-prod-2024', o uno que se solapa consigo mismo), la aparición empieza en la ventana y es la misma marca: no
            // se escribe otra ni lo que la completa. Antes lo retenido no llegaba a la última aparición entera y quedaba en el
            // archivo '[marca]-prod-2024'. Lo retenido no crece sin tope: es el principio de un secreto, o nada si lo de detrás
            // de una marca se queda en la ventana. isFin (Cerrar): el log terminó y no llega nada más; lo retenido se tapa como lo
            // demás (puede llevar una aparición entera) y se escribe entero.
            private void TaparYEscribir(ReadOnlySpan<byte> buffer, SecretosSesion sesion, bool isFin = false)
            {
                if (_isSesionCerrada)
                    return;

                int largo = _largoVentana + _largoColaSecreto + buffer.Length;
                byte[] datos = PoolFijado.Alquilar(largo);
                try
                {
                    _ventana.AsSpan(0, _largoVentana).CopyTo(datos);
                    _colaSecreto.AsSpan(0, _largoColaSecreto).CopyTo(datos.AsSpan(_largoVentana));
                    buffer.CopyTo(datos.AsSpan(_largoVentana + _largoColaSecreto));
                    ReadOnlySpan<byte> todo = datos.AsSpan(0, largo);
                    if (TapadoSecretos.CorteSinTrozo(todo, largo, isFinalIncompleto: !isFin, sesion, out int hasta, out List<(int Inicio, int Fin)> tramos) == EstadoSecretosEnum.Liberados)
                    {
                        _isSesionCerrada = true;
                        GuardarColaSecreto([]);
                        GuardarVentana([]);
                        EscribirMarca();
                        return;
                    }

                    // Lo de la ventana ya está escrito: es la marca anterior.
                    int desde = _largoVentana;
                    bool isTrasMarca = _largoVentana > 0;
                    int inicioMarca = 0;
                    foreach ((int inicio, int fin) in tramos)
                    {
                        if (isTrasMarca && inicio <= desde)
                        {
                            desde = Math.Max(desde, fin);
                            continue;
                        }

                        Escribir(todo[desde..inicio]);
                        EscribirMarca();
                        desde = fin;
                        isTrasMarca = true;
                        inicioMarca = inicio;
                    }

                    if (hasta > desde)
                    {
                        Escribir(todo[desde..hasta]);
                        desde = hasta;
                        isTrasMarca = false;
                    }

                    GuardarColaSecreto(todo[desde..]);
                    GuardarVentana(isTrasMarca ? todo[Math.Max(inicioMarca, desde - Math.Max(0, sesion.MaxBytes - 1))..desde] : []);
                }
                finally
                {
                    PoolFijado.Devolver(datos);
                }
            }

            private void GuardarVentana(ReadOnlySpan<byte> ventana)
            {
                CryptographicOperations.ZeroMemory(_ventana.AsSpan(0, _largoVentana));
                if (ventana.Length > _ventana.Length)
                {
                    if (_ventana.Length > 0)
                        PoolFijado.Devolver(_ventana);
                    _ventana = PoolFijado.Alquilar(ventana.Length);
                }

                ventana.CopyTo(_ventana);
                _largoVentana = ventana.Length;
            }

            // La marca en lugar de una aparición, entera o nada: con el tope a mitad de ella (lo retenido de una cabecera a medias
            // va antes), el archivo acaba antes de la marca y no se guarda nada más (_isLleno). Un trozo de la marca no lleva el
            // aviso de la respuesta y pasa el rechazo de las escrituras. Lo que llegó cuenta igual.
            private void EscribirMarca()
            {
                if (Escritos + _largoRetenidos + TapadoSecretos.MarcaUtf8.Length <= tope)
                {
                    Escribir(TapadoSecretos.MarcaUtf8);
                    return;
                }

                _isLleno = true;
                _isDescartado = true;
                Recibidos += TapadoSecretos.MarcaUtf8.Length;
            }

            private void GuardarColaSecreto(ReadOnlySpan<byte> cola)
            {
                CryptographicOperations.ZeroMemory(_colaSecreto.AsSpan(0, _largoColaSecreto));
                if (cola.Length > _colaSecreto.Length)
                {
                    if (_colaSecreto.Length > 0)
                        PoolFijado.Devolver(_colaSecreto);
                    _colaSecreto = PoolFijado.Alquilar(cola.Length);
                }

                cola.CopyTo(_colaSecreto);
                _largoColaSecreto = cola.Length;
            }

            private void Escribir(ReadOnlySpan<byte> buffer)
            {
                Recibidos += buffer.Length;
                while (!buffer.IsEmpty)
                {
                    if (_isRetiendo)
                    {
                        int cabe = Math.Min(buffer.Length, _marcaYSalto.Length - _largoRetenidos);
                        int comunes = buffer[..cabe].CommonPrefixLength(_marcaYSalto.AsSpan(_largoRetenidos));
                        buffer[..comunes].CopyTo(_retenidos.AsSpan(_largoRetenidos));
                        _largoRetenidos += comunes;
                        buffer = buffer[comunes..];
                        if (comunes < cabe)
                        {
                            // No es la marca: lo retenido y el byte distinto, como datos (la línea ya no es el texto de una
                            // cabecera, así que no se vuelve a retener).
                            SoltarRetenidos();
                            Guardar(buffer[..1]);
                            buffer = buffer[1..];
                        }
                        else if (_largoRetenidos == _marcaYSalto.Length)
                        {
                            // Una cabecera: su marca no cuenta (ni en lo recibido) y su salto sí.
                            _isRetiendo = false;
                            _largoRetenidos = 0;
                            Recibidos -= _marcaYSalto.Length - 1;
                            _isRecibidaLarga = true;
                            if (_isMarcaEscribible)
                                GuardarMarca(_marcaYSalto.AsSpan(0, _marcaYSalto.Length - 1));
                            Guardar(_marcaYSalto.AsSpan(_marcaYSalto.Length - 1));
                        }

                        continue;
                    }

                    int hasta = FinTextoCabecera(buffer);
                    if (hasta < 0)
                    {
                        // La línea en curso no es el texto de una cabecera: hasta su salto (la siguiente puede serlo).
                        int salto = _visibles.Length == 0 ? -1 : buffer.IndexOf((byte)'\n');
                        if (salto < 0)
                        {
                            Guardar(buffer);
                            return;
                        }

                        Guardar(buffer[..(salto + 1)]);
                        buffer = buffer[(salto + 1)..];
                        continue;
                    }

                    Guardar(buffer[..hasta]);
                    buffer = buffer[hasta..];
                    _isRetiendo = true;
                    // Solo si el texto de la cabecera quedó escrito entero (el tope pudo cortarlo).
                    _isMarcaEscribible = !_isDescartado;
                }
            }

            // Lo retenido al terminar el flujo no fue una marca entera seguida de su salto, ni el principio de un secreto que
            // se completara: datos (lo retenido por un secreto, tapado como lo demás: puede llevar una aparición entera).
            public void Cerrar()
            {
                if (_largoColaSecreto > 0 && secretos is { } sesion)
                    TaparYEscribir([], sesion, isFin: true);
                GuardarColaSecreto([]);
                GuardarVentana([]);

                if (!_isRetiendo)
                    return;

                _isRetiendo = false;
                SoltarRetenidos();
            }

            private void SoltarRetenidos()
            {
                _isRetiendo = false;
                int largo = _largoRetenidos;
                _largoRetenidos = 0;
                Guardar(_retenidos.AsSpan(0, largo));
            }

            // Cuántos bytes de 'bytes' faltan para que la línea en curso sea exactamente el texto de una cabecera (0 si ya lo
            // es), sin pasar del salto de línea; -1 si no lo va a ser.
            private int FinTextoCabecera(ReadOnlySpan<byte> bytes)
            {
                if (_visibles.Length == 0 || _isRecibidaLarga)
                    return -1;

                int salto = bytes.IndexOf((byte)'\n');
                ReadOnlySpan<byte> resto = salto < 0 ? bytes : bytes[..salto];
                ReadOnlySpan<byte> linea = _lineaRecibida is null ? [] : _lineaRecibida.AsSpan(0, _largoRecibida);
                foreach (byte[] visible in _visibles)
                {
                    int falta = visible.Length - linea.Length;
                    if (falta >= 0 && falta <= resto.Length && visible.AsSpan().StartsWith(linea) && resto[..falta].SequenceEqual(visible.AsSpan(linea.Length)))
                        return falta;
                }

                return -1;
            }

            // Datos: cuentan para el tope; lo que no cabe se descarta.
            private void Guardar(ReadOnlySpan<byte> bytes)
            {
                if (_visibles.Length > 0)
                    SeguirLineaRecibida(bytes);
                int caben = _isLleno ? 0 : (int)Math.Min(bytes.Length, tope - Escritos);
                if (caben < bytes.Length)
                    _isDescartado = true;
                if (caben <= 0)
                    return;

                Anotar(bytes[..caben]);
                Escritos += caben;
            }

            private void SeguirLineaRecibida(ReadOnlySpan<byte> bytes)
            {
                if (_lineaRecibida is null)
                {
                    int largo = 0;
                    foreach (byte[] visible in _visibles)
                        largo = Math.Max(largo, visible.Length);
                    _lineaRecibida = PoolFijado.Alquilar(largo);
                }

                while (!bytes.IsEmpty)
                {
                    int salto = bytes.IndexOf((byte)'\n');
                    ReadOnlySpan<byte> trozo = salto < 0 ? bytes : bytes[..salto];
                    if (!_isRecibidaLarga && _largoRecibida + trozo.Length <= _lineaRecibida.Length)
                    {
                        trozo.CopyTo(_lineaRecibida.AsSpan(_largoRecibida));
                        _largoRecibida += trozo.Length;
                    }
                    else
                        _isRecibidaLarga = true;
                    if (salto < 0)
                        return;

                    _largoRecibida = 0;
                    _isRecibidaLarga = false;
                    bytes = bytes[(salto + 1)..];
                }
            }

            // La marca de una cabecera de pm2: va al archivo (como su línea, para que QuitarLineaDeMas la reconozca) sin contar.
            private void GuardarMarca(ReadOnlySpan<byte> marca)
            {
                Anotar(marca);
                BytesMarcas += marca.Length;
            }

            private void Anotar(ReadOnlySpan<byte> guardado)
            {
                if (guardado.IsEmpty)
                    return;

                destino.Write(guardado);
                _saltos += guardado.Count((byte)'\n');
                _ultimo = guardado[^1];
                HasNul |= guardado.Contains((byte)0);
                if (IsUtf8Valido)
                    Comprobar(guardado);
                if (_cabeceras.Length > 0)
                    ContarCabeceras(guardado);
            }

            private void ContarCabeceras(ReadOnlySpan<byte> bytes)
            {
                if (_linea is null)
                {
                    int largo = 0;
                    foreach (byte[] cabecera in _cabeceras)
                        largo = Math.Max(largo, cabecera.Length);
                    _linea = PoolFijado.Alquilar(largo);
                }

                while (!bytes.IsEmpty)
                {
                    int salto = bytes.IndexOf((byte)'\n');
                    ReadOnlySpan<byte> trozo = salto < 0 ? bytes : bytes[..salto];
                    if (!_isLineaLarga && _largoLinea + trozo.Length <= _linea.Length)
                    {
                        trozo.CopyTo(_linea.AsSpan(_largoLinea));
                        _largoLinea += trozo.Length;
                    }
                    else
                        _isLineaLarga = true;
                    if (salto < 0)
                        return;

                    if (IsLineaCabecera())
                        _cabecerasCompletas++;
                    _largoLinea = 0;
                    _isLineaLarga = false;
                    bytes = bytes[(salto + 1)..];
                }
            }

            private bool IsLineaCabecera()
            {
                if (_linea is null || _isLineaLarga)
                    return false;

                ReadOnlySpan<byte> linea = _linea.AsSpan(0, _largoLinea);
                foreach (byte[] cabecera in _cabeceras)
                    if (linea.SequenceEqual(cabecera))
                        return true;
                return false;
            }

            // Al terminar, una secuencia que quedó a medias es UTF-8 inválido (el log se guarda tal cual y la respuesta lo dice).
            public void Terminar()
            {
                if (_largoPendientes == 0)
                    return;

                CryptographicOperations.ZeroMemory(_pendientes);
                _largoPendientes = 0;
                IsUtf8Valido = false;
            }

            // Por trozos: la secuencia que el final de uno deje a medias se completa con el principio del siguiente. Un log que no
            // es UTF-8 se guarda tal cual; la respuesta lo dice.
            private void Comprobar(ReadOnlySpan<byte> bytes)
            {
                while (_largoPendientes > 0 && !bytes.IsEmpty)
                {
                    _pendientes[_largoPendientes++] = bytes[0];
                    bytes = bytes[1..];
                    OperationStatus estado = Rune.DecodeFromUtf8(_pendientes.AsSpan(0, _largoPendientes), out _, out int usados);
                    if (estado == OperationStatus.NeedMoreData && _largoPendientes < 4)
                        continue;

                    bool isEntera = estado == OperationStatus.Done && usados == _largoPendientes;
                    CryptographicOperations.ZeroMemory(_pendientes);
                    _largoPendientes = 0;
                    if (!isEntera)
                    {
                        IsUtf8Valido = false;
                        return;
                    }
                }

                int corte = InicioDelFinalIncompleto(bytes);
                if (!Utf8.IsValid(bytes[..corte]))
                {
                    IsUtf8Valido = false;
                    return;
                }

                bytes[corte..].CopyTo(_pendientes);
                _largoPendientes = bytes.Length - corte;
            }

            // Dónde empieza una secuencia del final que aún podría completarse (le faltan bytes): mira los 3 últimos bytes; sin
            // ninguna así, la longitud entera.
            private static int InicioDelFinalIncompleto(ReadOnlySpan<byte> bytes)
            {
                for (int i = bytes.Length - 1; i >= 0 && i >= bytes.Length - 3; i--)
                    if ((bytes[i] & 0xC0) != 0x80)
                        return Rune.DecodeFromUtf8(bytes[i..], out _, out _) == OperationStatus.NeedMoreData ? i : bytes.Length;
                return bytes.Length;
            }

            public override void Flush() => destino.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
