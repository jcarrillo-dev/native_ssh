using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Herramientas
{
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed partial class HerramientasSshTests : IAsyncLifetime
    {
        private readonly FabricaFalsa _fabrica = new(Guion);
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;
        private readonly OpcionesNativeSsh _opciones;

        public HerramientasSshTests()
        {
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", MaxBytesPorRespuesta = 16, EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
            _opciones = opciones;
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        private static RespuestaFalsa Guion(string comando) =>
            comando.Contains("perdido_mudo") ? new(string.Empty, 0, ComportamientoFalsoEnum.Salir) :
            comando.Contains("colgado_") ? new("parcial\n", 0, ComportamientoFalsoEnum.Colgado) :
            comando.Contains("fallo_sin_stderr.txt") ? new("CONTENIDO_DEL_ARCHIVO\n", 3) :
            comando.Contains("sigkill.txt") ? new("[Líneas 1-1 de 9]\nlinea 1\n", 137, IsSinMarcaLectura: true) :
            comando.Contains("sigterm.txt") ? new("[Líneas 1-1 de 9]\nlinea 1\n", 143, IsSinMarcaLectura: true) :
            comando.Contains("sigterm_aviso.txt") ? new("[Líneas 1-1 de 9]\nlinea 1\nash: line 1: 4242 Terminated  timeout -k 2 \"$2\" bash -c \"$s\"\n", 143, IsSinMarcaLectura: true) :
            comando.Contains("crlf.txt") ? new("[Líneas 1-2 de 2]\nuno\r\ndos\r\n", 0) :
            comando.Contains("latin1_lectura.txt") ? new("", 0, ComportamientoFalsoEnum.Normal, [.. "[Líneas 1-1 de 1]\na"u8, 0xF1, .. "o\n"u8]) :
            comando.Contains("enorme") ? SimularSalidaEnorme(comando) :
            comando.Contains("error.txt") ? new("Error: el archivo no existe: error.txt\n", 1) :
            comando.Contains("incompleto.txt") ? new("Error: el archivo no existe: incompleto.txt\n", 1, IsSinFinErrores: true) :
            comando.Contains("| tail -n +") ? SimularLectura(comando) :
            comando.Contains("base64 -d") ? SimularEscritura(comando) :
            comando.Contains("__NS_MOTOR_") ? SimularBusqueda(comando) :
            comando.Contains("-o -type d -print0") || comando.Contains("-o -print0 2>&8") ? SimularListDir(comando) :
            comando.Contains("-print0 -prune") ? SimularFind(comando) :
            comando.Contains("find -L . -maxdepth") ? SimularFind(comando) :
            comando.Contains("stat -c") ? SimularStat(comando) :
            comando.Contains("pwd -P") ? SimularValidacionCwd(comando) :
            comando == ConexionFalsa.ComandoFijacion ? new(string.Empty, 0) :
            comando.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal) ? SimularLecturaBase64(comando) :
            comando switch
            {
                "colgado" => new("empezando\n", 0, ComportamientoFalsoEnum.Colgado),
                "sin_inicio" => new(string.Empty, 0, ComportamientoFalsoEnum.ColgadoSinInicio),
                "ignora_ctrlc" => new("empezando\n", 0, ComportamientoFalsoEnum.IgnoraCtrlC),
                "pregunta" => new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada),
                "largo" => new(string.Concat(Enumerable.Range(0, 10).Select(i => $"linea {i}\n"))),
                _ => new($"eco:{comando}\n", 2)
            };

        private static RespuestaFalsa SimularLecturaBase64(string comando) =>
            ContenidoEnSuNombre(comando) is { } propio ? EnmarcarBase64(comando, propio) :
            comando.Contains("archivo_latin1.txt", StringComparison.Ordinal) ? EnmarcarBase64(comando, [.. "caf"u8, 0xE9, .. "\nlinea 2\n"u8]) :
            comando.Contains("archivo_binario.bin", StringComparison.Ordinal) ? EnmarcarBase64(comando, [.. "linea 1\n"u8, 0x00, 0x01, .. "\n"u8]) :
            comando.Contains("archivo_bom.txt", StringComparison.Ordinal) ? EnmarcarBase64(comando, [0xEF, 0xBB, 0xBF, .. "linea 1\nlinea 2\n"u8]) :
            comando.Contains("archivo_windows.txt", StringComparison.Ordinal) ? EnmarcarBase64(comando, Encoding.UTF8.GetBytes(ContenidoCrlf)) :
            comando.Contains("archivo_mixto.txt", StringComparison.Ordinal) ? EnmarcarBase64(comando, Encoding.UTF8.GetBytes(ContenidoMixto)) :
            comando.Contains("archivo_crlf_cr.txt", StringComparison.Ordinal) ? EnmarcarBase64(comando, Encoding.UTF8.GetBytes("uno\r\ndos\rmas\r\ntres\r\n")) :
            comando.Contains("archivo_cr_antes.txt", StringComparison.Ordinal) ? EnmarcarBase64(comando, Encoding.UTF8.GetBytes(ContenidoCrAntesDeCrlf)) :
            comando.Contains("archivo_sin_saltos.txt", StringComparison.Ordinal) ? EnmarcarBase64(comando, Encoding.UTF8.GetBytes("uno dos")) :
            comando.Contains("archivo_lf_cr.txt", StringComparison.Ordinal) ? EnmarcarBase64(comando, Encoding.UTF8.GetBytes(ContenidoLfConCr)) :
            comando.Contains("archivo_separadores.txt", StringComparison.Ordinal) ? EnmarcarBase64(comando, Encoding.UTF8.GetBytes(ContenidoConSeparadores)) :
            comando.Contains("archivo_inexistente.txt", StringComparison.Ordinal)
                ? new("Error: el archivo no existe: archivo_inexistente.txt\n", 1)
                : comando.Contains("es_directorio/", StringComparison.Ordinal)
                    ? new("Error: la ruta es un directorio: es_directorio/\n", 1)
                    : comando.Contains("archivo_multiples.txt", StringComparison.Ordinal)
                        ? EnmarcarBase64(comando, Encoding.UTF8.GetBytes("linea 1\nrepetido\nrepetido\nlinea 4\n"))
                        : EnmarcarBase64(comando, Encoding.UTF8.GetBytes("linea 1\nlinea 2\nlinea 3\nlinea 4\nlinea 5\n"));

        private const string ContenidoCrlf = "uno\r\ndos\r\ntres\r\n";
        private const string ContenidoMixto = "a\nb\nc\r\nd\ne\n";
        private const string ContenidoCrAntesDeCrlf = "x\r\r\ny\nz\r\r\n";
        private const string ContenidoLfConCr = "a\rb\nc\n";
        private const string ContenidoConSeparadores = "uno\fdos\u0085tres\u2028cuatro\u2029cinco\rseis\nsiete\n";
        private const string SeparadoresExoticos = "\f\u0085\u2028\u2029\r";

        // Responde como el script real: el base64 entre los marcadores con el id de la petición y el tamaño del archivo.
        private static RespuestaFalsa EnmarcarBase64(string comando, byte[] bytes)
        {
            int posicion = comando.IndexOf("INICIO ", StringComparison.Ordinal) + "INICIO ".Length;
            string id = comando[posicion..(posicion + 32)];
            return new($"__NS_B64_INICIO_{id}__\n{Convert.ToBase64String(bytes)}\n__NS_B64_FIN_{id}__ {bytes.Length}\n", 0);
        }

        // Más de 16 KiB por encima de MaxBytesSalidaPorPeticion de las pruebas de descarte: el principio se pierde.
        private const int BytesSalidaEnorme = 64 * 1024;
        private const int MaxBytesSalidaPequena = 20_000;

        private static RespuestaFalsa SimularSalidaEnorme(string comando)
        {
            string texto = string.Concat(Enumerable.Range(0, BytesSalidaEnorme / 32).Select(i => $"linea {i:D6} xxxxxxxxxxxxxxxxxx\n"));
            return comando.Contains("base64", StringComparison.Ordinal) && !comando.Contains("base64 -d", StringComparison.Ordinal)
                ? new(Convert.ToBase64String(Encoding.UTF8.GetBytes(texto), Base64FormattingOptions.InsertLineBreaks).Replace("\r\n", "\n", StringComparison.Ordinal) + "\n", 0)
                : new(texto, 0);
        }

        private static (FabricaFalsa Fabrica, GestorSesiones Gestor, HerramientasSsh Herramientas) CrearConSalidaPequena()
        {
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", MaxBytesSalidaPorPeticion = MaxBytesSalidaPequena, EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
            FabricaFalsa fabrica = new(Guion, tamanoTrozo: 4096);
            GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return (fabrica, gestor, new HerramientasSsh(gestor, opciones));
        }

        private static RespuestaFalsa SimularValidacionCwd(string comando) =>
            comando.Contains("ruta_esc_secreto")
                ? new($"Error: la ruta no existe: /casa_\u001b{SecretoTrasEsc}/ruta_esc_secreto\n", 1)
                : comando.Contains("ruta_inexistente")
                    ? new("Error: la ruta no existe: ruta_inexistente\n", 1)
                    : comando.Contains("es_archivo.txt")
                        ? new("Error: la ruta no es un directorio: es_archivo.txt\n", 1)
                        : comando.Contains("/var/www/proyecto")
                            ? MarcarDirectorio(comando, "/var/www/proyecto")
                            : MarcarDirectorio(comando, "/tmp/trabajo");

        // Responde como el script real: la ruta resuelta en base64 tras el marcador con el id de la petición.
        private static RespuestaFalsa MarcarDirectorio(string comando, string directorio)
        {
            const string Formato = "__NS_CWD_%s__ %s\\n' ";
            int posicion = comando.IndexOf(Formato, StringComparison.Ordinal) + Formato.Length;
            string id = comando[posicion..(posicion + 32)];
            return new($"__NS_CWD_{id}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes(directorio))}\n", 0);
        }

        // Un stderr de 1500 caracteres (el aviso lo acota a 1000) y otro cuyo carácter 1000 es la primera mitad de un emoji
        // (un par sustituto): el corte no debe partirlo.
        private static readonly string ErrorLargo = "grep: " + string.Concat(Enumerable.Range(0, 1494).Select(i => (char)('a' + (i % 26))));
        private static readonly string ErrorConEmojiEnElCorte = "grep: " + new string('e', 993) + "\U0001F600" + "cola";

        // El script elige el motor en el servidor y lo anuncia en la primera línea; el falso simula 'grep -P'.
        private static RespuestaFalsa SimularBusqueda(string comando)
        {
            // Recorrido con find sin grep de GNU: sale con 0 aunque no haya coincidencias.
            if (comando.Contains("'vacio_con_find'"))
                return new("__NS_MOTOR:grep -E\n", 0);

            if (!comando.Contains("-\"$sintaxis\" -e"))
                return new("grep: error falta flag -e\n", 2);

            if (comando.Contains("ruta_inexistente"))
                return new("Error: la ruta de búsqueda no existe: ruta_inexistente\n", 1);

            const string Motor = "__NS_MOTOR:grep -P\n";
            if (comando.Contains("error_fatal"))
                return new(Motor + "grep: error de sintaxis en expresión regular\n", 2);

            if (comando.Contains("sin_coincidencias"))
                return new(Motor, 1);

            if (comando.Contains("parcial_sin_error"))
                return new(Motor + "archivo.txt\u00001:coincidencia encontrada\n", 2);

            if (comando.Contains("vacio_codigo_dos"))
                return new(Motor, 2);

            if (comando.Contains("parcial_con_error"))
                return new(Motor + "archivo.txt\u00001:coincidencia encontrada\ngrep: sub/x.txt: Input/output error\n", 2);

            if (comando.Contains("parcial_error_largo"))
                return new(Motor + "archivo.txt\u00001:coincidencia encontrada\n" + ErrorLargo + "\n", 2);

            if (comando.Contains("parcial_error_emoji"))
                return new(Motor + "archivo.txt\u00001:coincidencia encontrada\n" + ErrorConEmojiEnElCorte + "\n", 2);

            // Sin la línea de fin de stderr (IsSinFinErrores): a lo que escribió el motor pudo faltarle el final.
            if (comando.Contains("incompleto_con_error"))
                return new(Motor + "archivo.txt\u00001:coincidencia encontrada\ngrep: sub/x.txt: Input/output error\n", 2, IsSinFinErrores: true);

            if (comando.Contains("incompleto_error_largo"))
                return new(Motor + "archivo.txt\u00001:coincidencia encontrada\n" + ErrorLargo + "\n", 2, IsSinFinErrores: true);

            if (comando.Contains("incompleto_codigo_cero"))
                return new(Motor + "archivo.txt\u00001:coincidencia encontrada\ngrep: aviso: stray \\ before d\n", 0, IsSinFinErrores: true);

            if (comando.Contains("incompleto_sin_resultados"))
                return new(Motor + "grep: sub/x.txt: Input/output error\n", 2, IsSinFinErrores: true);

            // Un stderr entero que termina en « […]» (lo escribió el servidor): no es la marca de native_ssh.
            if (comando.Contains("marca_del_servidor"))
                return new(Motor + "archivo.txt\u00001:coincidencia encontrada\ngrep: sub/x.txt: Input/output error […]\n", 2);

            // El corte de head con el aviso de la tubería rota: entero, es el corte del límite; incompleto, no se puede afirmar.
            // El código 1 en el tope sin nada en stderr (incompleto), y con otro error que no es la tubería rota (incompleto).
            if (comando.Contains("vacio_codigo_uno_incompleta"))
                return new(Motor + string.Concat(Enumerable.Range(1, 6).Select(i => $"t{i}.txt\u0000{i}:valor {i}\n")), 1, IsSinFinErrores: true);

            if (comando.Contains("otro_error_codigo_uno_incompleta"))
                return new(Motor + string.Concat(Enumerable.Range(1, 6).Select(i => $"t{i}.txt\u0000{i}:valor {i}\n")) + "grep: sub/x.txt: Input/output error\n", 1, IsSinFinErrores: true);

            if (comando.Contains("tuberia_rota_codigo_uno_incompleta"))
                return new(Motor + string.Concat(Enumerable.Range(1, 6).Select(i => $"t{i}.txt\u0000{i}:valor {i}\n")) + "grep: write error: Broken pipe\n", 1, IsSinFinErrores: true);

            if (comando.Contains("tuberia_rota_entera") || comando.Contains("tuberia_rota_incompleta"))
                return new(Motor + string.Concat(Enumerable.Range(1, 6).Select(i => $"t{i}.txt\u0000{i}:valor {i}\n")) + "grep: write error: Broken pipe\n", 2, IsSinFinErrores: comando.Contains("tuberia_rota_incompleta"));

            if (comando.Contains("parcial_limite"))
                return new(Motor + "a.txt\u00001:uno\nb.txt\u00002:dos\nc.txt\u00003:tres\ngrep: sub/x.txt: Input/output error\n", 2);

            if (comando.Contains("'extremos'"))
                return new(Motor + LineasConBlancos + "\n", 0);

            if (comando.Contains("muchas_coincidencias"))
            {
                string muchas = string.Concat(Enumerable.Range(1, 5).Select(i => $"archivo.txt\u0000{i}:coincidencia {i}\n"));
                return new(Motor + muchas, 0);
            }

            return new(Motor + "archivo.txt\u00001:coincidencia encontrada\n", 0);
        }

        // Los listados de ssh_list_dir y ssh_find llegan del servidor como nombres terminados en NUL.
        private static RespuestaFalsa Nombres(params string[] nombres) => new(string.Concat(nombres.Select(nombre => nombre + "\0")), 0);

        // Nombres con caracteres de control, con comillas dobles y con una barra invertida (como una unidad de systemd).
        private static readonly string[] NombresConControl = ["a\nb.txt", "\"citado\".txt", "medio\"comilla.txt", "dev-disk-by\\x2duuid.swap", "tab\there", "\u0085nel\u007f", "barra\\ y\r"];

        private static RespuestaFalsa SimularListDir(string comando) =>
            comando.Contains("ruta_inexistente") ? new("Error: la ruta de exploración no existe: 'ruta_inexistente'\n", 1) :
            comando.Contains("'extremos'") ? Nombres(NombresConBlancos.Split('\n')) :
            comando.Contains("'control'") ? Nombres(NombresConControl) :
            comando.Contains("es_archivo.txt") ? new("Error: la ruta no es un directorio: 'es_archivo.txt'\n", 1) :
            comando.Contains("vacio") ? new("", 0) :
            comando.Contains("marcadores") && comando.Contains("-name .git") ? (comando.Contains("-o -print0 2>&8")
                ? Nombres(".git", "node_modules", "Program.cs", "README.md", "src", "src/models", "src/views")
                : Nombres(".git", "node_modules", "src", "src/models", "src/views")) :
            comando.Contains("-o -print0 2>&8") ? Nombres("Program.cs", "README.md", "src", "src/models", "src/views") :
            Nombres("src", "src/models", "src/views");

        private static RespuestaFalsa SimularFind(string comando) =>
            comando.Contains("ruta_inexistente") ? new("Error: la ruta de búsqueda no existe: 'ruta_inexistente'\n", 1) :
            comando.Contains("'extremos'") ? Nombres(NombresConBlancos.Split('\n')) :
            comando.Contains("'control'") ? Nombres(NombresConControl) :
            comando.Contains("sin_coincidencias") ? new("", 0) :
            comando.Contains("-name '.git'") ? Nombres(".git") :
            comando.Contains("-name 'node_modules'") ? Nombres("node_modules") :
            comando.Contains("-name '__pycache__'") ? Nombres("__pycache__") :
            comando.Contains("-name '.venv'") ? Nombres(".venv") :
            comando.Contains("-name '*.cs'") ? Nombres("Program.cs", "Herramientas/HerramientasSsh.cs") :
            Nombres("app.service", "nginx.conf");

        private static RespuestaFalsa SimularStat(string comando) =>
            MetadatosFalsos.Responder(comando, ruta =>
                ruta.Contains("no_existe.txt", StringComparison.Ordinal)
                    ? ("NO_EXISTE\n", 0)
                    : ruta.Contains("fichero_invalido", StringComparison.Ordinal)
                        ? ("error en stat\n", 1)
                        : ruta.Contains("sin_stat", StringComparison.Ordinal)
                        ? ("archivo regular|", 0)
                        : ruta.Contains("tamano_ilegible", StringComparison.Ordinal)
                        ? ("archivo regular|12x|644|2026-10-05 01:00:00|ana:devs:\n", 0)
                        : ruta.Contains("enlace.txt", StringComparison.Ordinal)
                            ? ("enlace simbólico|12|777|2026-10-05 01:00:00|ana:devs:\n{DESTINO}/etc/real.conf\n", 0)
                        : ruta.Contains("nombres_con_barra", StringComparison.Ordinal)
                            ? ("enlace simbólico|12|777|Dec 11 00:02:54 2026|an|a x:de|vs|:\n{DESTINO}/etc/x|y:z\n", 0)
                        : ruta.Contains("dueno_ambiguo", StringComparison.Ordinal)
                            ? ("archivo regular|12|644|2026-10-05 01:00:00|a:b:c:\n", 0)
                        : ruta.Contains("grupo_cortado", StringComparison.Ordinal)
                            ? ("archivo regular|12|644|2026-10-05 01:00:00|ana:de\nvs:\n", 0)
                        : ruta.Contains("sin_terminador", StringComparison.Ordinal)
                            ? ("archivo regular|12|644|2026-10-05 01:00:00|ana:devs\n", 0)
                        : ruta.Contains("enlace_sin_destino", StringComparison.Ordinal)
                            ? ("enlace simbólico|12|777|2026-10-05 01:00:00|ana:devs:\n", 0)
                        : ruta.Contains("destino_sin_enlace", StringComparison.Ordinal)
                            ? ("archivo regular|12|644|2026-10-05 01:00:00|ana:devs:\n{DESTINO}/etc/x\n", 0)
                        : ruta.Contains("readlink_fallido", StringComparison.Ordinal)
                            ? ("enlace simbólico|12|777|2026-10-05 01:00:00|ana:devs:\n{SINDESTINO}readlink: /srv/x: No such file or directory\n", 0)
                        : ruta.Contains("marca_sin_destino", StringComparison.Ordinal)
                            ? ("enlace simbólico|12|777|2026-10-05 01:00:00|ana:devs:\n{DESTINO}", 0)
                        : ruta.Contains("grupo_con_destino", StringComparison.Ordinal)
                            ? ("archivo regular|12|644|2026-10-05 01:00:00|ana:root:\nENLACE:/etc/shadow:\n", 0)
                        : ruta.Contains("dueno_con_salto", StringComparison.Ordinal)
                            ? ("archivo regular|12|644|2026-10-05 01:00:00|root:root:\nY:grupo:\n", 0)
                        : ruta.Contains("enlace_con_grupo_falso", StringComparison.Ordinal)
                            ? ("enlace simbólico|12|777|2026-10-05 01:00:00|ana:g:\nENLACE:/falso:\nENLACE:f.txt\n", 0)
                        : ruta.Contains("linea_sin_salto", StringComparison.Ordinal)
                            ? ("archivo regular|12|644|2026-10-05 01:00:00|ana:devs:", 0)
                            : ("archivo regular|2048|644|2026-10-05 01:00:00|ana:devs:\n", 0));

        // Responde como el script real: los anuncios de InformeEscritura con el id de la petición ('marca=<id>' en el script).
        private static RespuestaFalsa SimularEscritura(string comando)
        {
            const string Asignacion = "\nmarca=";
            int posicion = comando.IndexOf(Asignacion, StringComparison.Ordinal) + Asignacion.Length;
            string marca = $"__NS_W_{comando[posicion..(posicion + 32)]}__ ";
            return comando.Contains("no_atomico.txt") ? new($"{marca}fase escribiendo\n{marca}fase escrito\n{marca}limpio escrito - - - - 22\n", 0) :
                comando.Contains("salida_desbordada.txt") ? new($"{marca}fase escribiendo\n{new string('r', BytesSalidaEnorme)}\nError: algo falló\n{marca}limpio restaurado - - - - 25\n", 1) :
                comando.Contains("ya_existe.txt") && comando.Contains("el archivo ya existe")
                    ? new("Error: el archivo ya existe: ya_existe.txt. Especifica overwrite=true para sobrescribirlo o append=true para anexar.\n", 1)
                    : comando.Contains("base64 -d >> ", StringComparison.Ordinal)
                        ? new($"{marca}fase anexando\n{marca}fase anexado\n", 0)
                        : comando.Contains("previo_", StringComparison.Ordinal)
                            ? new($"{marca}saltos_previos {SaltosPreviosSimulados(comando)}\n{marca}fase colocando\n{marca}fase colocado\n{marca}limpio colocado - - - - 23\n", 0)
                            : new($"{marca}fase colocando\n{marca}fase colocado\n{marca}limpio colocado - - - - 23\n", 0);
        }

        // 'previo_<crlf>_<lf>.txt' simula un archivo que tenía esos saltos (el anuncio del script); 'previo_sinleer.txt', uno
        // que no se pudo leer, y 'previo_raro.txt', un recuento que no es un número.
        private static string SaltosPreviosSimulados(string comando)
        {
            int inicio = comando.IndexOf("previo_", StringComparison.Ordinal) + "previo_".Length;
            string nombre = comando[inicio..comando.IndexOf(".txt", inicio, StringComparison.Ordinal)];
            return nombre switch
            {
                "sinleer" => "-",
                "raro" => "x 3",
                _ => nombre.Replace('_', ' ')
            };
        }

        private static RespuestaFalsa SimularLectura(string comando)
        {
            int idxCabecera = comando.LastIndexOf("echo \"[Líneas ", StringComparison.Ordinal);
            if (idxCabecera >= 0)
            {
                int finCabecera = comando.IndexOf(']', idxCabecera);
                if (finCabecera > idxCabecera)
                {
                    const int total = 10;
                    int fin = total;
                    int idxFin = comando.IndexOf("total < ", StringComparison.Ordinal);
                    if (idxFin >= 0)
                    {
                        int idxEspacio = comando.IndexOf(' ', idxFin + 8);
                        if (idxEspacio > idxFin && int.TryParse(comando[(idxFin + 8)..idxEspacio], out int parsedFin))
                            fin = parsedFin;
                    }

                    int finEfectivo = Math.Min(total, fin);
                    string cabecera = comando[(idxCabecera + 6)..(finCabecera + 1)]
                        .Replace("$total", total.ToString(CultureInfo.InvariantCulture))
                        .Replace("$fin_efectivo", finEfectivo.ToString(CultureInfo.InvariantCulture));
                    return new($"{cabecera}\nlinea 1\nlinea 2\nlinea 3\n", 0);
                }
            }

            return new("linea 1\nlinea 2\nlinea 3\n", 0);
        }

        // IAsyncLifetime (no IAsyncDisposable): es lo que xUnit v2 invoca al terminar cada prueba.
        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => _gestor.DisposeAsync().AsTask();

        private const string IdMarcas = "0123456789abcdef0123456789abcdef";

        private const string NombresConBlancos = " uno\n\u2028dos\ntres \u2029";

        // Como las da el motor: la ruta termina en NUL.
        private const string LineasConBlancos = " /a.txt\u00001:  sangría\nb.txt\u00002:fin \u2029 \r";
    }
}
