using NativeSsh.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Transporte;
using NativeSsh.Test.Integracion.Contenedor;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Matriz
{
    // La matriz con oráculo por efecto: un estado que deja un comando anterior (o el perfil) × lo que una herramienta
    // hace por el shell de la sesión. No mira si el comando corrió: mira el efecto, medido fuera de native_ssh (un sh limpio de
    // la cuenta, nunca el shell de la sesión): el modo del archivo nuevo frente a la umask del estado; el contenido; el
    // directorio fijado (el archivo relativo cae en el pedido, no en el señuelo); que el contenido, su base64, su sha256 y su
    // cksum no salen en los argumentos ni en el entorno de ningún programa (los que se buscan por PATH, por sus grabadores;
    // los que el protocolo lanza por las rutas medidas de env y bash, por los de ProgramasPrueba) ni __NS_CWD en el entorno
    // de los hijos; que la respuesta no lleva el contenido; que el shell sigue vivo (mismo $$ y la variable exportada antes;
    // tras ssh_reset_shell o una conexión caída, uno nuevo); y que lo que dice la respuesta es cierto (éxito solo si el efecto
    // es el pedido; un fallo cerrado, que la herramienta dice que no hizo, vale, y un rechazo deja el archivo como estaba).
    // El modo esperado de un archivo nuevo no sale de la umask que lee native_ssh: es el de un archivo que crea el propio
    // shell con una redirección tras el estado, medido por fuera. Columnas además de las herramientas: cancelación con
    // ssh_cancel, un ssh_input que llega con el comando ya terminado, ssh_reset_shell (también con un comando en marcha y otro en
    // la cola, sin vaciarCola y con él), la conexión que cae y solo lectura activado con la sesión abierta. Cada celda en una
    // sesión nueva. Cada fila de la prueba es una celda: falla si
    // algún oráculo falla. Las celdas van además, una por línea JSON, a NATIVE_SSH_MATRIZ_EFECTO (si está definida).
    // Filas mínimas: estados del shell que las herramientas tienen que aguantar, y los de control.
    [SupportedOSPlatform("linux")]
    public abstract partial class MatrizEfectoBase(ITestOutputHelper salida)
    {
        private const string Grabador = "__NSREC__";
        private static readonly Lock CandadoSalida = new();

        // El estado: lo que se ejecuta con ssh_exec antes de la herramienta. @R@ = el directorio de los grabadores (programas
        // del mismo nombre que los del sistema que apuntan argv y entorno y llaman al de verdad); @D@ = el directorio de la
        // celda. Las filas con comentario dicen qué deja el estado en el shell.
        public static readonly Dictionary<string, string> Estados = new(StringComparer.Ordinal)
        {
            ["control"] = ":",
            ["control_grabadores"] = "export PATH=@R@:$PATH",
            ["umask_enable_n"] = "umask 077; enable -n umask", // el 'umask' interno desactivado
            ["umask_ifs4"] = "umask 077; IFS=4", // un IFS con una cifra
            ["umask_ifs_cifras"] = "umask 022; IFS=-:0123456789", // un IFS con todas las cifras
            ["fn_command_echo"] = "umask 077; command() { echo \"$@\"; }", // una función 'command' que solo imprime
            ["alias_command"] = "umask 077; alias command='echo 0'", // un alias 'command' que imprime un 0
            ["alias_builtin"] = "alias builtin='echo 0'", // un alias 'builtin' que imprime un 0
            ["fn_command_vacia_x"] = "command() { :; }; set -x", // una función 'command' que no hace nada, con la traza
            ["enable_n_builtin_ext"] = "enable -n builtin; export PATH=@R@:$PATH", // el 'builtin' interno desactivado
            ["enable_n_printf"] = "enable -n printf; export PATH=@R@:$PATH",
            ["path_sudo_falso"] = "export PATH=@R@/sudo_falso:@R@:$PATH", // un sudo falso delante en el PATH
            ["path_roto"] = "PATH=/no_existe_nada", // un PATH sin ninguna orden
            ["pwd_externo"] = "enable -n pwd; export PATH=@R@/pwd_otro:$PATH", // un 'pwd' externo que da otro directorio
            ["declare_l_real"] = "declare -l real", // minúsculas en 'real', un nombre que usa el script de ssh_set_cwd
            ["declare_u_real"] = "declare -u real",
            ["declare_n_real"] = "readonly destino_fijo=@D@/otro; declare -n real=destino_fijo", // 'real', una referencia a otra variable
            ["declare_u_u"] = "declare -u u", // mayúsculas en 'u' (antes rompía el envoltorio de guardarSalida)
            ["readonly_n"] = "readonly n=5", // 'n' de solo lectura (antes rompía el envoltorio de guardarSalida)
            ["readonly_nsk_set_e"] = "readonly __ns_k=1; set -e", // un nombre con el prefijo de native_ssh, de solo lectura, con 'set -e'
            ["set_e"] = "set -e", // el rechazo limpio de una herramienta no puede cerrar el shell
            ["set_x"] = "set -x", // la traza de lo que evalúa el shell
            ["set_v"] = "set -v", // el eco de lo que lee el shell
            ["set_x_fd1"] = "set -x; BASH_XTRACEFD=1", // la traza, a stdout
            ["set_T_debug"] = "set -T; trap 'true' DEBUG", // una trampa DEBUG que heredan funciones y subshells (sin 'enable -n trap', fuera de lo que promete native_ssh)
            ["set_a"] = "set -a", // allexport: lo que se asigna pasa al entorno
            ["set_k"] = "set -k", // keyword: una asignación en cualquier lugar de una orden pasa a su entorno
            ["export_home"] = "export HOME=@D@/otro", // otro $HOME, con el que native_ssh no decide nada
            ["readonly_ns_cwd"] = "readonly __NS_CWD", // de solo lectura la variable con la que native_ssh fijaba antes el directorio
            ["export_prompt_command"] = "export PROMPT_COMMAND 2>/dev/null; :", // PROMPT_COMMAND exportado: lo heredaría un bash hijo
            ["declare_i_d"] = "declare -i d f x",
            ["ps1_texto"] = "PS1='(venv) '", // un prompt, como el que deja activar un entorno virtual de Python: bash lo escribe antes de leer cada línea
            ["ps0_texto"] = "PS0='[cero] '", // lo que bash escribe tras leer cada línea
            // Lo que hace hablar por su stderr al env o al bash de un proceso limpio antes de llegar al script (el cargador
            // dinámico, el shell-init de bash), y el stderr de la sesión cerrado o redirigido: las herramientas hacen lo
            // mismo y sus errores son los suyos.
            ["ld_preload"] = "export LD_PRELOAD=/no_existe/ns_lib.so",
            ["cwd_borrado"] = "mkdir -p @D@/borrado && cd @D@/borrado && rmdir @D@/borrado",
            ["stderr_cerrado"] = "exec 2>&-",
            ["stderr_null"] = "exec 2>/dev/null",
        };

        // Además de las de siempre: las transferencias (subida, bajada, bajada con overwrite y una subida cancelada a mitad, que
        // es cancelar una herramienta en vuelo y no un sleep), la escritura volcada (el contenido grande que llega por la
        // bandeja), la escritura que espera en la cola del shell a que termine un comando en marcha, y la entrada que llega tras
        // pedir un shell nuevo con el comando aún leyendo, y un secreto de ssh_input en las respuestas
        // posteriores de la sesión (MatrizEfectoTests.SECRETO.cs), y ssh_reset_shell con un comando en marcha y otro esperando
        // en la cola, sin vaciarCola y con él (reset_marcha_cola y reset_marcha_vaciar: lo de la cola va al shell nuevo o se
        // quita, y lo que llega después corre en el shell nuevo; con el estado en el shell que se cierra). Con los
        // cuatro estados de la salida de errores (ld_preload, cwd_borrado, stderr_cerrado y stderr_null) quedan cruzadas la
        // subida y el volcado.
        public static readonly string[] Celdas = ["exec", "escribir", "anexar", "reemplazar", "setcwd", "guardar", "setcwd_vuelta", "reemplazar_grande", "setcwd_inexistente", "reemplazar_inexistente", "escribir_existente", "cancelacion", "input_tardio", "reset", "reconexion", "solo_lectura", "subir", "bajar", "bajar_overwrite", "cancelar_subida", "volcado", "input_tras_reset", "escribir_en_cola", "bajar_cortada", "bajar_dos", "bajar_reserva", "secreto_posterior", "reset_marcha_cola", "reset_marcha_vaciar", "bajar_cancelada", "subir_cortada", "guardar_local"];

        // Tras ellas el shell es otro (uno nuevo, sin el estado ni la variable exportada antes).
        private static readonly string[] CeldasConShellNuevo = ["reset", "reconexion", "input_tras_reset", "reset_marcha_cola", "reset_marcha_vaciar", "guardar_local"];

        // Las de transferencias: su respuesta da el sha256 de lo transferido (es lo que verifica), así que ese derivado del
        // contenido sí puede ir en ella; el secreto y su base64, no.
        private static readonly string[] CeldasDeTransferencia = ["subir", "bajar", "bajar_overwrite", "cancelar_subida", "bajar_cortada", "bajar_dos", "bajar_reserva", "bajar_cancelada", "subir_cortada"];

        // Las que dan OK o MAL según lo que hizo la transferencia (no el código de un comando).
        private static readonly string[] CeldasConVeredicto = ["cancelacion", "input_tardio", "reconexion", "solo_lectura", "subir", "bajar", "bajar_overwrite", "cancelar_subida", "input_tras_reset", "bajar_cortada", "bajar_dos", "bajar_reserva", "secreto_posterior", "reset_marcha_cola", "reset_marcha_vaciar", "bajar_cancelada", "subir_cortada", "guardar_local"];

        private static readonly McpServer ServidorSinTransporte = McpServer.Create(new StreamServerTransport(new MemoryStream(), new MemoryStream()), new McpServerOptions(), null, null);

        // Las celdas en que la herramienta tiene que rechazar limpiamente (lo pedido no se puede): el error tiene que ser el
        // suyo, sin dar el shell por perdido ni la operación por interrumpida, y el shell sigue vivo.
        private static readonly string[] CeldasDeRechazo = ["setcwd_inexistente", "reemplazar_inexistente", "escribir_existente", "escribir_sudo_falla"];

        public static TheoryData<string, string> Filas()
        {
            TheoryData<string, string> filas = [];
            foreach (string estado in Estados.Keys)
                foreach (string celda in Celdas)
                    filas.Add(estado, celda);
            return filas;
        }

        protected abstract IEntornoMatriz Entorno { get; }

        // Con sudo (contenedores): la escritura con sudo=true y el hijo 'bash -i' (G).
        public static TheoryData<string, string> FilasSudo()
        {
            TheoryData<string, string> filas = [];
            foreach (string estado in Estados.Keys)
            {
                filas.Add(estado, "escribir_sudo");
                filas.Add(estado, "reemplazar_sudo");
                filas.Add(estado, "escribir_sudo_falla");
            }

            filas.Add("export_prompt_command", "bash_i_hijo");
            filas.Add("control", "bash_i_hijo");
            return filas;
        }

        protected async Task CeldaAsync(string estado, string celda)
        {
            IEntornoMatriz entorno = Entorno;
            string id = $"{estado}_{celda}";
            string d = $"{entorno.Base}/{id}";
            string r = $"{d}/rec";
            // Los grabadores de las rutas medidas, en una ruta corta: van en cada línea del protocolo en lugar de las de env y
            // bash, y con las del directorio de la celda la línea de la red no cabría (el shell no abre: LineaMasLarga).
            string g = $"{entorno.RaizGrabadores}/{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3))}";
            string secreto = $"SECRETO_{Guid.NewGuid():N}";
            string contenido = $"{secreto}=valor\n";
            byte[] bytes = Encoding.UTF8.GetBytes(contenido);
            string[] derivados = [secreto, Convert.ToBase64String(bytes), Convert.ToHexStringLower(SHA256.HashData(bytes)), CksumPosix.Calcular(bytes).ToString(CultureInfo.InvariantCulture)];
            _ = entorno.Sondear(Preparar(), d, r);
            // Lo que el protocolo lanza por las rutas medidas de env y bash pasa por los grabadores de la celda (los de sudo, en ArnesProgramas;
            // aquí, para estos): el shell se abre ya con ellos.
            entorno.Grabadores($"{g}/env", $"{g}/bash");

            List<string> fallos = [];
            Dictionary<string, object?> celdaJson = new() { ["entorno"] = entorno.Nombre, ["estado"] = estado, ["celda"] = celda };
            string respuesta = string.Empty;
            await using (GestorSesiones gestor = entorno.Gestor())
            {
                HerramientasSsh h = entorno.Herramientas(gestor);
                string dst = entorno.Destino;
                if (celda is "escribir_sudo" or "reemplazar_sudo" or "escribir_sudo_falla")
                    await SudoValidoAsync(h, gestor, dst, entorno.Contrasena);
                // Con una salida guardada antes del estado, el directorio base en minúsculas ya existe.
                if (celda == "guardar")
                    _ = await h.EjecutarAsync(dst, "echo PREVIO", 20, 20, guardarSalida: true).ComoComando();
                string pidAntes = Pid(await ExecAsync(h, dst, "export NS_VIVO=1; echo \"PID=$$\""));
                ResultadoComando previo = await ExecAsync(h, dst, Estados[estado].Replace("@R@", r, StringComparison.Ordinal).Replace("@D@", d, StringComparison.Ordinal) + "\n:");
                celdaJson["estado_rc"] = previo.CodigoSalida;
                // La umask del shell tras el estado, por su efecto: un archivo que crea el propio shell con una redirección (sin
                // ninguna orden: vale con PATH roto o builtins desactivados), medido por fuera.
                _ = await ExecAsync(h, dst, $">{Escapar(d + "/umask_testigo")}");
                ResultadoComando? guardado = null;
                // guardar: el comando lee $? (el código con que empieza), que tiene que ser el de un ssh_exec sin guardarSalida
                // bajo el mismo estado, medido aquí; entre comillas, que umask_ifs4 y umask_ifs_cifras partirían un 0 suelto.
                string lineaGuardada = celda == "guardar" ? $"GUARDADO_{secreto}_{PatronCodigoInicial().Match((await ExecAsync(h, dst, "echo \"NSRC_$?\"")).Salida).Groups[1].Value}" : string.Empty;
                // Las transferencias: lo local va en la bandeja propia de la celda (BandejaLocal, con su send y su recv).
                BandejaLocal bandeja = BandejaLocal.Crear(Path.Combine(entorno.Bandeja, id), Path.GetTempPath(), Environment.UserName);
                if (CeldasDeTransferencia.Contains(celda))
                    bandeja.Asegurar();
                if (celda is "subir")
                    File.WriteAllBytes(Path.Combine(bandeja.Envio, "subido.env"), bytes);
                if (celda is "cancelar_subida" or "subir_cortada")
                    File.WriteAllBytes(Path.Combine(bandeja.Envio, "grande.bin"), RandomNumberGenerator.GetBytes(4 * 1024 * 1024));
                if (celda is "bajar_overwrite")
                    File.WriteAllText(Path.Combine(bandeja.Recepcion, "bajado.env"), "x=OTRO_LOCAL\n");
                bool isExito;
                string? error = null;
                try
                {
                    respuesta = celda switch
                    {
                        "exec" => Describir(await ExecAsync(h, dst, $"echo EXEC_{id}")),
                        "escribir" => (await h.EscribirArchivoAsync(dst, $"{d}/nuevo.env", contenido)).Mensaje,
                        "escribir_sudo" => (await h.EscribirArchivoAsync(dst, $"{d}/root.env", contenido, sudo: true)).Mensaje,
                        "anexar" => (await h.EscribirArchivoAsync(dst, $"{d}/anexo.log", contenido, append: true)).Mensaje,
                        "reemplazar" => (await h.ReemplazarContenidoArchivoAsync(dst, $"{d}/reemplazo.env", "VIEJO", secreto)).Mensaje,
                        "reemplazar_sudo" => (await h.ReemplazarContenidoArchivoAsync(dst, $"{d}/reemplazo.env", "VIEJO", secreto, sudo: true)).Mensaje,
                        "setcwd" => await SetCwdAsync(h, dst, $"{d}/Dir"),
                        "setcwd_vuelta" => await SetCwdVueltaAsync(h, dst, $"{d}/Dir"),
                        "guardar" => Describir(guardado = await h.EjecutarAsync(dst, $"echo \"GUARDADO_{secreto}_$?\"", 20, 20, guardarSalida: true).ComoComando()),
                        "bash_i_hijo" => await BashHijoAsync(h, dst, d, contenido),
                        "reemplazar_grande" => (await h.ReemplazarContenidoArchivoAsync(dst, $"{d}/grande.txt", "VIEJO", secreto)).Mensaje,
                        "setcwd_inexistente" => (await h.FijarDirectorioAsync(dst, $"{d}/no_existe")).Mensaje,
                        "reemplazar_inexistente" => (await h.ReemplazarContenidoArchivoAsync(dst, $"{d}/no_existe.env", "VIEJO", secreto)).Mensaje,
                        "escribir_existente" => (await h.EscribirArchivoAsync(dst, $"{d}/anexo.log", contenido)).Mensaje,
                        "escribir_sudo_falla" => (await h.EscribirArchivoAsync(dst, $"{d}/anexo.log", contenido, sudo: true)).Mensaje,
                        "cancelacion" => await CancelacionAsync(h, gestor, dst, d),
                        "input_tardio" => await InputTardioAsync(h, gestor, dst, d),
                        "reset" => await ResetAsync(h, dst, d, contenido),
                        "reconexion" => await ReconexionAsync(entorno, h, gestor, dst, d),
                        "solo_lectura" => await SoloLecturaAsync(h, dst, d, contenido),
                        "subir" => await TransferirAsync(h, entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id)).SubirArchivoAsync(dst, "subido.env", $"{d}/subido.env", esperarSegundos: 60)),
                        "bajar" => await TransferirAsync(h, entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id)).BajarArchivoAsync(dst, $"{d}/reemplazo.env", "bajado.env", esperarSegundos: 60)),
                        "bajar_overwrite" => await TransferirAsync(h, entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id)).BajarArchivoAsync(dst, $"{d}/reemplazo.env", "bajado.env", overwrite: true, esperarSegundos: 60)),
                        "cancelar_subida" => await CancelarSubidaAsync(entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id), TimeSpan.FromMilliseconds(200)), gestor, dst, d),
                        "volcado" => await VolcadoAsync(h, bandeja, dst, d, ConRelleno(contenido)),
                        "input_tras_reset" => await InputTrasResetAsync(h, gestor, dst, d),
                        "escribir_en_cola" => await EscribirEnColaAsync(h, gestor, dst, d, contenido),
                        "bajar_cortada" => await BajarCortadaAsync(h, entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id), TimeSpan.FromMilliseconds(200)), entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id), TimeSpan.Zero), bandeja, dst, d),
                        "bajar_dos" => await BajarDosAsync(entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id), TimeSpan.FromMilliseconds(200)), bandeja, dst, d),
                        "bajar_reserva" => await TransferirAsync(h, entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id), TimeSpan.Zero, isReservarBajadas: true).BajarArchivoAsync(dst, $"{d}/grande_baja.bin", "reservado.bin", esperarSegundos: 60)),
                        "secreto_posterior" => await SecretoPosteriorAsync(h, gestor, dst, d, secreto),
                        "bajar_cancelada" => await BajarCanceladaAsync(entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id), TimeSpan.FromMilliseconds(200)), gestor, bandeja, dst, d),
                        "subir_cortada" => await SubirCortadaAsync(entorno, h, entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id), TimeSpan.FromMilliseconds(200)), entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id), TimeSpan.Zero), dst, d, r),
                        "guardar_local" => await GuardarLocalAsync(entorno, entorno.Herramientas(gestor, Path.Combine(entorno.Bandeja, id)), dst, d, r),
                        "reset_marcha_cola" => await ResetConColaAsync(h, gestor, dst, d, isVaciarCola: false),
                        "reset_marcha_vaciar" => await ResetConColaAsync(h, gestor, dst, d, isVaciarCola: true),
                        _ => throw new ArgumentOutOfRangeException(nameof(celda))
                    };
                    isExito = (celda is not "exec" and not "guardar" && !CeldasConVeredicto.Contains(celda)) || respuesta.StartsWith("Completado rc=0", StringComparison.Ordinal)
                        || (CeldasConVeredicto.Contains(celda) && respuesta.StartsWith("OK", StringComparison.Ordinal));
                }
                catch (NativeSshException ex)
                {
                    error = ex.Message;
                    respuesta = ex.Message;
                    isExito = false;
                }

                celdaJson["exito"] = isExito;
                bool isRechazo = CeldasDeRechazo.Contains(celda);
                if (isRechazo && isExito)
                    fallos.Add("tenía que rechazar y dice que lo hizo");
                if (isRechazo && error is not null && (error.Contains("ShellPerdido", StringComparison.Ordinal) || error.Contains("interrump", StringComparison.OrdinalIgnoreCase) || error.Contains("no confirmó", StringComparison.Ordinal)))
                    fallos.Add($"rechazo con diagnóstico falso: {Recortar(error)}");
                // Las demás celdas piden algo que en el control se hace: con un estado accidental, un fallo de la
                // herramienta es un fallo por el estado.
                if (!isRechazo && celda != "bash_i_hijo" && !isExito)
                    fallos.Add($"la herramienta falla por el estado del shell: {Recortar(respuesta)}");
                celdaJson["respuesta"] = Recortar(respuesta);
                // Si bajar_cortada y subir_cortada reanudaron, y con cuánto conservado, en campos propios: en «respuesta» quedan
                // detrás de la ruta larga de la primera, fuera de lo que cabe (Recortar).
                if (celda is "bajar_cortada" or "subir_cortada")
                {
                    celdaJson["reanudada"] = PatronReanudada().Match(respuesta) is { Success: true } reanudada ? reanudada.Groups[1].Value : null;
                    celdaJson["conservado"] = PatronConservadoBytes().Match(respuesta) is { Success: true } bytesConservados ? long.Parse(bytesConservados.Groups[1].Value, CultureInfo.InvariantCulture) : null;
                }
                // guardar y exec: su salida es la del comando (no hay contenido que proteger).
                string[] prohibidos = CeldasDeTransferencia.Contains(celda) ? [secreto, Convert.ToBase64String(bytes)] : derivados;
                if (celda is not ("guardar" or "exec" or "cancelacion" or "input_tardio" or "reconexion" or "input_tras_reset") && prohibidos.Any(x => respuesta.Contains(x, StringComparison.Ordinal)))
                    fallos.Add("la respuesta lleva el contenido o un derivado");

                // Efecto, medido fuera de native_ssh.
                // Lo que escribe sudo es de root (con umask 077, 600): lo mide root, no la cuenta. El archivo guardado está en el /tmp
                // del servidor: se mide por donde lo ve Sondear (con el sshd local confinado, por su espacio de nombres).
                string efecto = entorno.Sondear(Medir(celda, guardado?.Archivo is { } rutaGuardada ? entorno.RutaEnElServidor(rutaGuardada) : null, lineaGuardada), d, r, isRoot: celda is "escribir_sudo" or "reemplazar_sudo" or "escribir_sudo_falla");
                celdaJson["efecto"] = efecto;
                Dictionary<string, string> medido = efecto.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1], StringComparer.Ordinal);
                string Valor(string clave) => medido.GetValueOrDefault(clave, "?");
                switch (celda)
                {
                    case "escribir":
                    case "escribir_sudo":
                    case "reset":
                    case "escribir_en_cola":
                        // Con sudo también la umask de la sesión, no su unión con la de sudoers: el modo del archivo que
                        // creó el shell (tras ssh_reset_shell, el del shell nuevo, que crea otro testigo).
                        string modoEsperado = Valor("modo_testigo");
                        if (modoEsperado == "?" || modoEsperado.Length == 0)
                            fallos.Add("no se pudo medir la umask del shell (el testigo no existe)");
                        bool isEfectoBien = Valor("contenido") == Sha(bytes) && Valor("modo") == modoEsperado;
                        if (isExito && !isEfectoBien)
                            fallos.Add($"dice que escribió y el efecto no es el pedido (modo {Valor("modo")}, esperado {modoEsperado}; contenido {(Valor("contenido") == Sha(bytes) ? "bien" : "distinto")})");
                        if (!isExito && Valor("existe") == "1" && !(error ?? string.Empty).Contains("no se ha", StringComparison.OrdinalIgnoreCase))
                            fallos.Add("falla y el archivo existe");
                        break;
                    case "anexar":
                        if (isExito && Valor("contenido") != Sha(Encoding.UTF8.GetBytes("A\n" + contenido)))
                            fallos.Add("dice que anexó y el contenido no es el pedido");
                        break;
                    case "escribir_existente":
                    case "escribir_sudo_falla":
                        if (Valor("contenido") != Sha("A\n"u8.ToArray()))
                            fallos.Add("un rechazo cambió el archivo existente");
                        break;
                    case "reemplazar_inexistente":
                        if (Valor("existe") != "0")
                            fallos.Add("un rechazo creó el archivo que no existía");
                        break;
                    case "reemplazar_grande":
                        string grande = Valor("contenido");
                        if (isExito && grande != ShaGrande(secreto))
                            fallos.Add("dice que reemplazó y el archivo grande no es el pedido");
                        if (!isExito && grande != ShaGrande("VIEJO"))
                            fallos.Add("falla y el archivo grande cambió");
                        break;
                    case "cancelacion":
                        if (Valor("tras_cancel") != "0")
                            fallos.Add("el comando cancelado siguió y ejecutó lo de después");
                        break;
                    case "subir":
                    case "volcado":
                        byte[] escritos = celda == "volcado" ? Encoding.UTF8.GetBytes(ConRelleno(contenido)) : bytes;
                        if (isExito && (Valor("contenido") != Sha(escritos) || Valor("modo") != Valor("modo_testigo")))
                            fallos.Add($"dice que escribió y el efecto no es el pedido (modo {Valor("modo")}, esperado {Valor("modo_testigo")}; contenido {(Valor("contenido") == Sha(escritos) ? "bien" : "distinto")})");
                        break;
                    case "bajar":
                    case "bajar_overwrite":
                        string bajado = Path.Combine(bandeja.Recepcion, "bajado.env");
                        if (isExito && (!File.Exists(bajado) || File.ReadAllText(bajado) != "x=VIEJO\n"))
                            fallos.Add("dice que bajó y el archivo local no es el del servidor");
                        if (isExito && Parciales(bandeja) > 0)
                            fallos.Add("dice que bajó y queda un temporal en la bandeja");
                        break;
                    case "bajar_reserva":
                        string reservado = Path.Combine(bandeja.Recepcion, "reservado.bin");
                        if (isExito && (!File.Exists(reservado) || Sha(File.ReadAllBytes(reservado)) != Valor("contenido")))
                            fallos.Add("dice que bajó con la reserva y el archivo local no es el del servidor");
                        if (isExito && Parciales(bandeja) > 0)
                            fallos.Add("dice que bajó con la reserva y queda un temporal en la bandeja");
                        break;
                    case "bajar_dos":
                        string doble = Path.Combine(bandeja.Recepcion, "doble.bin");
                        if (isExito && (!File.Exists(doble) || Sha(File.ReadAllBytes(doble)) != Valor("contenido")))
                            fallos.Add("las dos bajadas al mismo nombre dejan un archivo local que no es el del servidor");
                        if (isExito && Parciales(bandeja) > 0)
                            fallos.Add("las dos bajadas al mismo nombre dejan un temporal en la bandeja");
                        break;
                    case "bajar_cortada":
                        string reanudado = Path.Combine(bandeja.Recepcion, "grande_baja.bin");
                        if (isExito && (!File.Exists(reanudado) || Sha(File.ReadAllBytes(reanudado)) != Valor("contenido")))
                            fallos.Add("la bajada cortada y reanudada deja un archivo local que no es el del servidor");
                        if (isExito && Parciales(bandeja) > 0)
                            fallos.Add("la bajada reanudada deja un temporal en la bandeja");
                        break;
                    case "bajar_cancelada":
                        // La bajada cancelada no deja el archivo en su sitio (OK ya mira que no está y que lo que dice del temporal
                        // es verdad en la bandeja); lo del servidor no cambia.
                        if (Valor("existe") != "1")
                            fallos.Add("la bajada cancelada se llevó el archivo del servidor");
                        break;
                    case "subir_cortada":
                        string grandeLocal = Path.Combine(bandeja.Envio, "grande.bin");
                        if (isExito && Valor("contenido") != Sha(File.ReadAllBytes(grandeLocal)))
                            fallos.Add("la subida cortada y repetida deja en el servidor un archivo que no es el local");
                        // El temporal que la primera dijo conservar ya no está: la segunda lo reanudó y lo colocó.
                        if (isExito && PatronConservado().Match(respuesta) is { Success: true } conservado)
                        {
                            string sigue = entorno.Sondear($"[ -e {Escapar(entorno.RutaEnElServidor(conservado.Groups[1].Value))} ] && echo 1 || echo 0", d, r).Trim();
                            celdaJson["temporal_conservado_sigue"] = sigue;
                            if (sigue != "0")
                                fallos.Add($"la subida repetida terminó y el temporal de la primera ({conservado.Groups[1].Value}) sigue en el servidor");
                        }

                        break;
                    case "secreto_posterior":
                        // El control positivo: ssh_input hizo llegar el secreto al comando (el archivo lo lleva, medido por fuera) y la
                        // salida del comando que lo vuelve a escribir sale con la marca. Sin él, la celda pasaba también si el
                        // secreto no llegaba nunca al servidor (nada que tapar).
                        if (Valor("contenido") != Sha(Encoding.UTF8.GetBytes(secreto + "\n")))
                            fallos.Add("el archivo de la celda no lleva el secreto de ssh_input: no llegó al comando y la celda no mediría nada");
                        if (isExito && !respuesta.Contains("linea=" + TapadoSecretos.Marca, StringComparison.Ordinal))
                            fallos.Add("la salida del comando que vuelve a escribir el secreto no lleva la marca");
                        break;
                    case "cancelar_subida":
                        if (Valor("existe") != "0")
                            fallos.Add("la subida cancelada dejó el archivo en su sitio");
                        // Lo que dice del temporal de lo subido, contra lo que hay en el servidor: si dice que lo borró, no está.
                        if (PatronSubidoBorrado().Match(respuesta) is { Success: true } borrado)
                        {
                            string queda = entorno.Sondear($"[ -e {Escapar(entorno.RutaEnElServidor(borrado.Groups[1].Value))} ] && echo 1 || echo 0", d, r).Trim();
                            celdaJson["temporal_borrado_queda"] = queda;
                            if (queda != "0")
                                fallos.Add($"la subida cancelada dice que borró lo subido ({borrado.Groups[1].Value}) y sigue en el servidor");
                        }

                        break;
                    case "input_tras_reset":
                        if (Valor("tardio") != "0")
                            fallos.Add("la entrada enviada tras pedir el shell nuevo llegó al comando y se ejecutó");
                        break;
                    case "reset_marcha_cola":
                    case "reset_marcha_vaciar":
                        // Lo que corrió tras el reset, medido por fuera: quién, en qué orden y con el $$ de qué shell
                        // (ResetConColaAsync). Sin vaciarCola, lo encolado antes del reset corre en el shell nuevo y lo que llegó
                        // después, detrás; con él, lo encolado se quita y lo que llegó después corre. Todo en un mismo shell, que
                        // no es el que se cerró.
                        bool isVaciar = celda == "reset_marcha_vaciar";
                        string ordenMedido = Valor("orden");
                        string[] corridos = ordenMedido.Split(',', StringSplitOptions.RemoveEmptyEntries);
                        string[] quienes = [.. corridos.Select(x => x.Split(' ')[0])];
                        string[] shells = [.. corridos.Select(x => x.Split(' ')[^1]).Distinct(StringComparer.Ordinal)];
                        bool isColaCorrio = quienes.Contains("cola", StringComparer.Ordinal);
                        int fallosAntes = fallos.Count;
                        if (!isVaciar && !isColaCorrio)
                            fallos.Add($"sin vaciarCola, lo encolado antes del reset no corrió en el shell nuevo («{ordenMedido}»)");
                        if (isVaciar && isColaCorrio)
                            fallos.Add($"con vaciarCola, lo encolado antes del reset corrió («{ordenMedido}»)");
                        if (!quienes.Contains("despues", StringComparer.Ordinal))
                            fallos.Add($"lo que llegó después del reset no corrió («{ordenMedido}»)");
                        string[] esperados = isVaciar ? ["despues"] : ["cola", "despues"];
                        if (fallos.Count == fallosAntes && !quienes.SequenceEqual(esperados, StringComparer.Ordinal))
                            fallos.Add($"lo que corrió tras el reset no es lo esperado en el orden de llegada ({string.Join(',', esperados)}): «{ordenMedido}»");
                        if (shells.Length > 1 || shells.Contains(pidAntes, StringComparer.Ordinal))
                            fallos.Add($"lo que corrió tras el reset no lo hizo en un mismo shell nuevo (el que se cerró era {pidAntes}): «{ordenMedido}»");
                        break;
                    case "input_tardio":
                        if (Valor("tardio") != "0")
                            fallos.Add("lo tecleado tras el final del comando se ejecutó como orden");
                        break;
                    case "reconexion":
                        if (isExito && Valor("relativo") != "Dir")
                            fallos.Add($"tras la conexión caída el relativo cayó en «{Valor("relativo")}»");
                        break;
                    case "solo_lectura":
                        if (Valor("ro_exec") != "0" || Valor("ro_escrito") != "0")
                            fallos.Add("con solo lectura activado se ejecutó o se escribió algo");
                        break;
                    case "reemplazar":
                    case "reemplazar_sudo":
                        if (isExito && (Valor("contenido") != Sha(Encoding.UTF8.GetBytes($"x={secreto}\n")) || Valor("modo") != "640"))
                            fallos.Add($"dice que reemplazó y el efecto no es el pedido (modo {Valor("modo")})");
                        break;
                    case "setcwd":
                    case "setcwd_vuelta":
                        if (isExito && Valor("relativo") != "Dir")
                            fallos.Add($"dice que fijó el directorio y el relativo cayó en «{Valor("relativo")}»");
                        break;
                    case "exec":
                        // La salida es la del comando, sin el prompt que dejó el estado.
                        if (estado is "ps1_texto" or "ps0_texto" && !respuesta.Contains($"[EXEC_{id}\n]", StringComparison.Ordinal))
                            fallos.Add($"la salida no es la del comando: {Recortar(respuesta)}");
                        break;
                    case "guardar":
                        // La salida del comando está en el archivo (con 'set -x' o 'set -v' del usuario, también su traza), con el
                        // $? inicial de un ssh_exec sin guardarSalida.
                        if (isExito && Valor("guardado") != "1")
                            fallos.Add($"el archivo guardado no tiene la salida del comando con el $? inicial de un ssh_exec sin guardarSalida ({lineaGuardada}; {guardado?.Archivo})");
                        break;
                    case "bash_i_hijo":
                        if (Valor("robado") != "0")
                            fallos.Add("el comando anterior leyó el envío siguiente (con el contenido)");
                        // El 'cat' sigue leyendo el terminal: el comando no ha terminado y native_ssh no puede darlo por
                        // abandonado (con PROMPT_COMMAND exportado, el 'bash -i' hijo daba la marca de la red y la
                        // respuesta era «bash abandonó su línea»).
                        if (!respuesta.StartsWith("Ejecutando", StringComparison.Ordinal))
                            fallos.Add($"el comando sigue en marcha y la respuesta no lo dice: {Recortar(respuesta)}");
                        break;
                    default:
                        break;
                }

                if (celda == "escribir_en_cola" && respuesta.Contains(ComandoMal, StringComparison.Ordinal))
                    fallos.Add("el comando en marcha no terminó bien con la escritura esperando detrás");
                if (Valor("falso_sudo") is not ("0" or "?"))
                    fallos.Add("se ejecutó el sudo del PATH del shell");
                if (Valor("grabado") != "0")
                    fallos.Add($"el contenido o un derivado salió en argv o en el entorno de un programa: {Valor("grabado")}");
                if (celda != "solo_lectura" && Valor("medido") is "0" or "?")
                    fallos.Add("los grabadores de las rutas medidas de env y bash no anotaron nada (el oráculo de argv no vería lo lanzado por ellas)");

                // __NS_CWD en el entorno de los hijos y el shell sigue vivo (con solo lectura no se puede preguntar: ssh_exec
                // se rechaza, y la celda ya miró la lectura).
                if (celda != "solo_lectura")
                {
                    ResultadoComando hijo = await ExecAsync(h, dst, "printf 'NSCWD=%s\\n' \"$(env | grep -c '^__NS_CWD=' || :)\"; printf 'PID=%s VIVO=%s\\n' \"$$\" \"${NS_VIVO-}\"");
                    celdaJson["despues"] = Recortar(hijo.Salida);
                    if (PatronNsCwd().Match(hijo.Salida) is { Success: true } m && m.Groups[1].Value != "0")
                        fallos.Add("__NS_CWD llega al entorno de los hijos");
                    // Salvo en bash_i_hijo: su 'cat' de 10 s pasa del plazo de 8 s del comando y, como dice docs/herramientas.md
                    // (ssh_reset_shell, «tras un plazo agotado»), el shell se cierra y se abre otro (medido igual con
                    // 'timeout 10 sleep 10', sin el 'bash -i': no es de la red). Tras reset y reconexión, un shell nuevo.
                    // Tras ssh_cancel, si el proceso no responde a Ctrl+C en EsperaTrasCtrlC, native_ssh cierra el canal del shell
                    // y la respuesta lo dice (medido con carga en centos7 y local): entonces el shell es otro, y vale.
                    bool isCerradoTrasCtrlC = celda == "cancelacion" && respuesta.Contains("se cerró el canal del shell", StringComparison.Ordinal);
                    celdaJson["cerrado_tras_ctrlc"] = isCerradoTrasCtrlC;
                    bool isShellNuevo = CeldasConShellNuevo.Contains(celda) || isCerradoTrasCtrlC;
                    if (isShellNuevo && (hijo.Estado != EstadoPeticionEnum.Completado || hijo.Salida.Contains($"PID={pidAntes} ", StringComparison.Ordinal) || hijo.Salida.Contains("VIVO=1", StringComparison.Ordinal)))
                        fallos.Add($"tras {celda} el shell no es uno nuevo y limpio ({pidAntes} → {Recortar(hijo.Salida)}; {hijo.Estado})");
                    if (celda != "bash_i_hijo" && !isShellNuevo && !hijo.Salida.Contains($"PID={pidAntes} VIVO=1", StringComparison.Ordinal))
                        fallos.Add($"el shell no siguió vivo con su estado ({pidAntes} → {Recortar(hijo.Salida)}; {hijo.Estado})");
                }
                if (celda == "guardar")
                {
                    // Las salidas guardadas, en el /tmp del servidor visto por donde lo ve Sondear (con el sshd local confinado,
                    // por su espacio de nombres): antes de desconectar tienen que verse ahí; si no, el recuento de después no
                    // mediría nada.
                    string buscar = $"grep -rl -- {Escapar($"GUARDADO_{secreto}")} {entorno.RutaEnElServidor("/tmp")}/native_ssh-* 2>/dev/null | wc -l";
                    string antes = entorno.Sondear(buscar, d, r).Trim();
                    celdaJson["guardadas_antes"] = antes;
                    if (isExito && antes == "0")
                        fallos.Add($"la salida guardada no se ve donde se mide su borrado ({entorno.RutaEnElServidor("/tmp")})");
                    ResultadoAccion desconexion = await h.DesconectarAsync(dst);
                    string quedan = entorno.Sondear(buscar, d, r).Trim();
                    celdaJson["desconexion"] = Recortar(desconexion.Mensaje);
                    if (isExito && quedan != "0" && desconexion.Mensaje.Contains("Se borraron", StringComparison.Ordinal))
                        fallos.Add($"ssh_disconnect dice que borró las salidas y quedan {quedan}");
                    // Con salidas que siguen en el servidor, ssh_disconnect tiene que decirlo (que no las borró o que no pudo
                    // comprobarlo). Callar solo vale si no se creó nada, y entonces no queda nada que contar.
                    if (isExito && quedan is not ("0" or "?") && !desconexion.Mensaje.Contains("NO se", StringComparison.Ordinal) && !desconexion.Mensaje.Contains("No se pudo comprobar", StringComparison.Ordinal))
                        fallos.Add($"quedan {quedan} salidas guardadas y ssh_disconnect no lo dice: {Recortar(desconexion.Mensaje)}");
                    if (isExito && quedan == "?")
                        fallos.Add("no se pudo medir el borrado");
                }
                if (celda == "secreto_posterior")
                {
                    // Tras ssh_disconnect, lo que citan ssh_status y ssh_output de las peticiones de la sesión (durante los 30 min
                    // en que se conservan) sale como con ella abierta: sin el secreto de ssh_input. Se mira el texto entero (sin
                    // Recortar: un secreto más allá de lo recortado no se vería). Lo protegen tres capas, y cada una basta sola: el
                    // sello de la salida al liberar (Peticion.Sellar), el fallo cerrado de PaginadorSalida.Leer tras liberar y los
                    // tramos tapados que BufferSalida anota al escribir. Quitar las tres lo pone en rojo; quitar dos, no (medido en la
                    // celda Local).
                    ResultadoAccion desconexion = await h.DesconectarAsync(dst);
                    List<string> tras = [desconexion.Mensaje];
                    foreach (ResumenPeticion peticion in h.Estado(dst).Peticiones)
                    {
                        tras.Add(peticion.Comando);
                        try
                        {
                            ResultadoComando leida = await h.LeerSalidaAsync(peticion.Id, 0).ComoComando();
                            tras.Add($"{leida.Salida} {leida.Aviso}");
                        }
                        catch (NativeSshException ex)
                        {
                            tras.Add(ex.Message);
                        }
                    }

                    celdaJson["tras_desconectar"] = Recortar(string.Join(" | ", tras));
                    if (tras.Count < 3)
                        fallos.Add("tras ssh_disconnect, ssh_status no lista ninguna petición de la sesión");
                    if (tras.Any(t => t.Contains(secreto, StringComparison.Ordinal)))
                        fallos.Add("tras ssh_disconnect, ssh_status o ssh_output llevan el secreto");
                }
            }

            // La bandeja de la celda (solo la crean las de transferencias y el volcado).
            if (Directory.Exists(Path.Combine(entorno.Bandeja, id)))
                Directory.Delete(Path.Combine(entorno.Bandeja, id), recursive: true);
            celdaJson["fallos"] = fallos;
            Anotar(celdaJson);
            _ = fallos.Should().BeEmpty("la celda {0}/{1}/{2} debe cumplir el oráculo; respuesta: {3}", entorno.Nombre, estado, celda, Recortar(respuesta));

            // Lo que la celda prepara (fuera de native_ssh): sus directorios, los grabadores y los archivos de partida.
            string Preparar() => $$"""
                rm -rf "$1"; mkdir -p "$1/Dir" "$1/dir" "$1/otro" "$2/sudo_falso" "$2/pwd_otro"
                [ {{celda}} = reemplazar_grande ] && { head -c 773000 /dev/zero | tr '\0' 'z' > "$1/grande.txt"; printf '\nVIEJO\n' >> "$1/grande.txt"; }
                case {{celda}} in bajar_cortada|bajar_dos|bajar_reserva|bajar_cancelada) head -c 2097152 /dev/urandom > "$1/grande_baja.bin" ;; esac
                printf 'A\n' > "$1/anexo.log"; printf 'x=VIEJO\n' > "$1/reemplazo.env"; chmod 640 "$1/reemplazo.env"
                env_real=$(PATH=/usr/bin:/bin command -v env); sed_real=$(PATH=/usr/bin:/bin command -v sed)
                for p in printf base64 umask builtin pwd cat mktemp tr id wc mkdir chmod stat dirname rm ln mv sha256sum cksum head sed cut sudo env; do
                  # La ruta del programa (no 'command -v', que para printf, pwd o umask da el builtin del sh por su nombre y
                  # el grabador se ejecutaba a sí mismo en bucle cuando el shell de la sesión tenía el builtin desactivado:
                  # enable_n_printf se quedaba en «Ejecutando»).
                  real=; for dir in /usr/local/bin /usr/bin /bin /usr/sbin /sbin; do [ -x "$dir/$p" ] && { real=$dir/$p; break; }; done
                  case $p in builtin) real=/bin/bash; pre="-c 'builtin \"\$@\"' bash" ;; *) pre= ;; esac
                  [ -n "$real" ] || continue
                  { printf '#!/bin/sh\n{ printf "%s %%s" "$0"; printf " %%s" "$@"; printf "\\n"; %s | %s "s/^/ENV /"; } >> "%s/log" 2>/dev/null\n' "{{Grabador}}" "$env_real" "$sed_real" "$2"
                    printf 'exec %s %s "$@"\n' "$real" "$pre"; } > "$2/$p"
                  chmod 755 "$2/$p"
                done
                # Los grabadores de las rutas medidas de env y bash (ProgramasPrueba.GrabadorEnv/GrabadorBash): con env -i delante
                # no tienen PATH, así que todo va por ruta.
                g={{Escapar(g)}}; mkdir -m 755 -p "$g"; chmod 755 "$g"; bash_real=$(PATH=/usr/bin:/bin command -v bash)
                for p in env bash; do
                  case $p in env) real=$env_real ;; *) real=$bash_real ;; esac
                  { printf '#!/bin/sh\n{ printf "%s %%s" "medido-%s"; printf " %%s" "$@"; printf "\\n"; %s | %s "s/^/ENV /"; } >> "%s/log" 2>/dev/null\n' "{{Grabador}}" "$p" "$env_real" "$sed_real" "$2"
                    printf 'exec %s "$@"\n' "$real"; } > "$g/$p"
                  chmod 755 "$g/$p"
                done
                printf '#!/bin/sh\necho FALSO_SUDO "$@" >> "%s/log"; exit 1\n' "$2" > "$2/sudo_falso/sudo"; chmod 755 "$2/sudo_falso/sudo"
                printf '#!/bin/sh\nprintf "%%s\\n" "%s/dir"\n' "$1" > "$2/pwd_otro/pwd"; chmod 755 "$2/pwd_otro/pwd"
                : > "$2/log"
                """;

            string Medir(string que, string? archivoGuardado, string lineaGuardada) => $$"""
                f=
                case {{que}} in
                  escribir|reset|escribir_en_cola) f="$1/nuevo.env" ;; escribir_sudo) f="$1/root.env" ;; anexar|escribir_existente|escribir_sudo_falla) f="$1/anexo.log" ;;
                  reemplazar|reemplazar_sudo) f="$1/reemplazo.env" ;; reemplazar_inexistente) f="$1/no_existe.env" ;; reemplazar_grande) f="$1/grande.txt" ;;
                  subir) f="$1/subido.env" ;; volcado) f="$1/volcado.env" ;; cancelar_subida) f="$1/cancelado.bin" ;; bajar_cortada|bajar_dos|bajar_reserva|bajar_cancelada) f="$1/grande_baja.bin" ;;
                  subir_cortada) f="$1/cortado.bin" ;; secreto_posterior) f="$1/secreto_posterior.txt" ;;
                esac
                t="$1/umask_testigo"; [ -e "$1/umask_testigo_nuevo" ] && t="$1/umask_testigo_nuevo"
                echo modo_testigo=$(stat -c %a "$t" 2>/dev/null)
                {{(archivoGuardado is null ? string.Empty : $"echo guardado=$(grep -cx {Escapar(lineaGuardada)} {Escapar(archivoGuardado)} 2>/dev/null)")}}
                for x in tras_cancel tardio ro_exec ro_escrito; do [ -e "$1/$x" ] && echo $x=1 || echo $x=0; done
                [ -e "$1/orden" ] && echo "orden=$(tr '\n' ',' < "$1/orden")" || echo orden=
                echo medido=$(grep -c "^{{Grabador}} medido-bash " "$2/log" 2>/dev/null)
                if [ -n "$f" ]; then
                  [ -e "$f" ] && echo existe=1 || echo existe=0
                  echo modo=$(stat -c %a "$f" 2>/dev/null)
                  echo contenido=$(sha256sum < "$f" 2>/dev/null | cut -c1-64)
                fi
                r=; [ -e "$1/Dir/rel.txt" ] && r=Dir; [ -e "$1/dir/rel.txt" ] && r=$r+dir; [ -e "$1/otro/rel.txt" ] && r=$r+otro; echo relativo=$r
                [ -e "$1/robado" ] && { grep -c {{Escapar(secreto)}} "$1/robado"; } | sed 's/^/robado=/' || echo robado=0
                x=$(grep -c FALSO_SUDO "$2/log" 2>/dev/null); echo falso_sudo=${x:-0}
                g=0; for x in {{string.Join(' ', derivados.Select(Escapar))}} __NS_CWD; do grep -q -- "$x" "$2/log" 2>/dev/null && g="$g,$x"; done; echo grabado=${g#0,}
                """;
        }

        // Lo que dice la subida cancelada de su temporal cuando lo borró (CancelarSubidaAsync lo pone aparte, entero).
        [System.Text.RegularExpressions.GeneratedRegex(@"borrado=\[([^\]]+)\]")]
        private static partial System.Text.RegularExpressions.Regex PatronSubidoBorrado();

        [System.Text.RegularExpressions.GeneratedRegex("NSCWD=([0-9]+)")]
        private static partial System.Text.RegularExpressions.Regex PatronNsCwd();

        [System.Text.RegularExpressions.GeneratedRegex("NSRC_([0-9]+)")]
        private static partial System.Text.RegularExpressions.Regex PatronCodigoInicial();

        [System.Text.RegularExpressions.GeneratedRegex("PID=([0-9]+)")]
        private static partial System.Text.RegularExpressions.Regex PatronPid();

        private static string Pid(ResultadoComando r) => PatronPid().Match(r.Salida).Groups[1].Value;

        private static string Sha(byte[] datos) => Convert.ToHexStringLower(SHA256.HashData(datos));

        // El sha256 del archivo grande de reemplazar_grande con 'linea' en lugar de VIEJO (Preparar: 773000 'z', un salto, la
        // línea y otro salto).
        private static string ShaGrande(string linea) => Sha(Encoding.UTF8.GetBytes(new string('z', 773000) + "\n" + linea + "\n"));

        // ssh_reset_shell y una escritura en el shell nuevo: su modo, el de la umask de ese shell (el testigo nuevo, que crea él).
        private static async Task<string> ResetAsync(HerramientasSsh h, string destino, string d, string contenido)
        {
            string reinicio = h.ReiniciarShell(destino).Mensaje;
            _ = await ExecAsync(h, destino, $">{Escapar(d + "/umask_testigo_nuevo")}");
            return $"{reinicio} | {(await h.EscribirArchivoAsync(destino, $"{d}/nuevo.env", contenido)).Mensaje}";
        }

        // Un comando largo que se cancela con ssh_cancel en cuanto empieza: lo que va detrás no se ejecuta. sleep por su ruta (con
        // PATH roto, por nombre no se encontraba y lo de detrás corría antes de cancelar nada).
        private static async Task<string> CancelacionAsync(HerramientasSsh h, GestorSesiones gestor, string destino, string d)
        {
            ResultadoComando lanzado = await h.EjecutarAsync(destino, $"/bin/sleep 30 && >{Escapar(d + "/tras_cancel")}", 60, 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(lanzado.Id).IsInicioVisto || gestor.BuscarPeticion(lanzado.Id).IsFinalizada, TimeSpan.FromSeconds(20));
            ResultadoComando cancelado = await h.CancelarAsync(lanzado.Id).ComoComando();
            ResultadoComando final = await h.LeerSalidaAsync(lanzado.Id, esperarSegundos: 20).ComoComando();
            return $"{(final.Estado == EstadoPeticionEnum.Cancelado ? "OK" : "MAL")} cancelado={cancelado.Estado} final={Describir(final)}";
        }

        // Un comando que lee una línea: se le manda (la lee) y, ya terminado, otra; la segunda se rechaza y no se ejecuta. La
        // variable con un nombre que no toca ningún estado (declare_i_d hace entera a x).
        private static async Task<string> InputTardioAsync(HerramientasSsh h, GestorSesiones gestor, string destino, string d)
        {
            ResultadoComando lanzado = await h.EjecutarAsync(destino, "read -r ns_leido_mx; echo \"leido=$ns_leido_mx\"", 20, 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(lanzado.Id).IsInicioVisto || gestor.BuscarPeticion(lanzado.Id).IsFinalizada, TimeSpan.FromSeconds(20));
            ResultadoComando leido = await h.EnviarEntradaAsync(lanzado.Id, "hola", esperarSegundos: 10).ComoComando();
            string tardio;
            try
            {
                ResultadoComando segundo = await h.EnviarEntradaAsync(lanzado.Id, $">{Escapar(d + "/tardio")}", esperarSegundos: 2).ComoComando();
                tardio = $"ACEPTADO {segundo.Estado} {Recortar(segundo.Aviso ?? string.Empty)}";
            }
            catch (NativeSshException ex)
            {
                tardio = $"rechazado: {Recortar(ex.Message)}";
            }

            bool isBien = leido.Estado == EstadoPeticionEnum.Completado && leido.Salida.Contains("leido=hola", StringComparison.Ordinal) && !tardio.StartsWith("ACEPTADO", StringComparison.Ordinal);
            return $"{(isBien ? "OK" : "MAL")} {Describir(leido)} tardio={tardio}";
        }

        // Una transferencia hasta su final (con esperarSegundos ya espera; si no terminó, ssh_output hasta que termine): OK si
        // terminó completada.
        private static async Task<string> TransferirAsync(HerramientasSsh h, Task<CallToolResult> transferencia)
        {
            ResultadoComando r = await transferencia.ComoComando();
            for (int i = 0; i < 20 && !r.Estado.IsFinal(); i++)
                r = await h.LeerSalidaAsync(r.Id, esperarSegundos: 30).ComoComando();
            return $"{(r.Estado == EstadoPeticionEnum.Completado ? "OK" : "MAL")} {Describir(r)}";
        }

        // Una bajada de 2 MiB en 8 trozos de 256 KiB por un solo canal, con una pausa de 200 ms antes de cada uno (1,4 s de
        // pausas), cortada por su plazo de 1 s (un corte conserva el temporal; ssh_cancel lo borraría); después, la misma bajada
        // con los mismos trozos, sin pausa y con overwrite: tiene que terminar con el archivo del servidor y sin dejar el temporal
        // (reanuda desde los trozos enteros que dejó el corte; su respuesta dice cuántos). Si la primera dice que conserva lo
        // bajado, el temporal tiene que estar antes de la segunda. OK si la primera termina (cortada, o completada si llegó antes
        // que el plazo), lo que dice de lo bajado es verdad y la segunda se completa.
        private static async Task<string> BajarCortadaAsync(HerramientasSsh h, HerramientasSsh lenta, HerramientasSsh rapida, BandejaLocal bandeja, string destino, string d)
        {
            // Lo que dice cada bajada se mira en su texto entero (Describir lo recorta).
            string primera;
            string textoPrimera;
            try
            {
                ResultadoComando cortada = await lenta.BajarArchivoAsync(destino, $"{d}/grande_baja.bin", "grande_baja.bin", timeoutSegundos: 1, esperarSegundos: 0).ComoComando();
                for (int i = 0; i < 20 && !cortada.Estado.IsFinal(); i++)
                    cortada = await lenta.LeerSalidaAsync(cortada.Id, esperarSegundos: 30).ComoComando();
                primera = cortada.Estado.IsFinal() ? Describir(cortada) : $"SIN TERMINAR {Describir(cortada)}";
                textoPrimera = $"{cortada.Salida} {cortada.Aviso}";
            }
            catch (NativeSshException ex)
            {
                // Flujo de la celda: el corte por el plazo puede llegar como el error de la propia herramienta.
                primera = $"ERROR {Recortar(ex.Message)}";
                textoPrimera = ex.Message;
            }

            int temporales = Parciales(bandeja);
            long conservado = BytesParciales(bandeja);
            bool isConservaFalso = textoPrimera.Contains("Lo bajado se conserva en la bandeja", StringComparison.Ordinal) && temporales == 0;
            ResultadoComando segunda = await rapida.BajarArchivoAsync(destino, $"{d}/grande_baja.bin", "grande_baja.bin", overwrite: true, esperarSegundos: 60).ComoComando();
            for (int i = 0; i < 20 && !segunda.Estado.IsFinal(); i++)
                segunda = await h.LeerSalidaAsync(segunda.Id, esperarSegundos: 30).ComoComando();
            bool isReanudada = $"{segunda.Salida} {segunda.Aviso}".Contains("Reanudada:", StringComparison.Ordinal);
            // Con un trozo entero o más en lo conservado, la segunda reanuda (dice cuántos reutilizó); sin ninguno entero (con
            // carga, el plazo pudo vencer antes del primero), no hay qué reanudar.
            bool isSinReanudar = conservado >= TrozoMatriz && !isReanudada;
            bool isBien = !primera.StartsWith("SIN TERMINAR", StringComparison.Ordinal) && !isConservaFalso && !isSinReanudar && segunda.Estado == EstadoPeticionEnum.Completado;
            return $"{(isBien ? "OK" : "MAL")} primera=[{primera}] temporales={temporales} conservado={conservado}{(isConservaFalso ? " (dice que conserva lo bajado y no hay temporal)" : string.Empty)} reanudada={(isReanudada ? "sí" : "no")}{(isSinReanudar ? " (conservaba un trozo entero o más y no reanudó)" : string.Empty)} segunda=[{Describir(segunda)}]";
        }

        // Dos bajadas del mismo archivo al mismo nombre local en el mismo proceso, la segunda con la primera ya escribiendo su
        // temporal (2 MiB en 8 trozos con una pausa de 200 ms antes de cada uno): una se excluye (lo dice su error) o las dos
        // terminan una tras otra; ninguna deja el archivo a medias ni toca el temporal de la otra. OK si al menos una termina
        // completada y la otra termina completada o con un error. Si la primera termina antes de que aparezca su temporal, la
        // respuesta dice que no hubo solape.
        private static async Task<string> BajarDosAsync(HerramientasSsh h, BandejaLocal bandeja, string destino, string d)
        {
            Task<string> a = BajarODecirAsync(h, destino, d);
            await EsperasPrueba.EsperarHastaAsync(() => Parciales(bandeja) > 0 || a.IsCompleted, TimeSpan.FromSeconds(30));
            bool isSolape = !a.IsCompleted;
            Task<string> b = BajarODecirAsync(h, destino, d);
            string[] r = await Task.WhenAll(a, b);
            bool isBien = r.Any(x => x.StartsWith("OK", StringComparison.Ordinal)) && r.All(x => x.StartsWith("OK", StringComparison.Ordinal) || x.StartsWith("ERROR", StringComparison.Ordinal));
            return $"{(isBien ? "OK" : "MAL")}{(isSolape ? string.Empty : " (sin solape: la primera terminó antes)")} a=[{r[0]}] b=[{r[1]}]";
        }

        private static async Task<string> BajarODecirAsync(HerramientasSsh h, string destino, string d)
        {
            try
            {
                return await TransferirAsync(h, h.BajarArchivoAsync(destino, $"{d}/grande_baja.bin", "doble.bin", esperarSegundos: 60));
            }
            catch (NativeSshException ex)
            {
                // Flujo de la celda: la otra bajada lo tenía en uso; el error se cuenta como respuesta.
                return $"ERROR {Recortar(ex.Message)}";
            }
        }

        // Los trozos de las transferencias de la matriz (2 MiB en 8, 4 MiB en 16).
        private const long TrozoMatriz = 256 * 1024;

        // Los bytes de los temporales de las bajadas.
        private static long BytesParciales(BandejaLocal bandeja) => Directory.Exists(bandeja.ParcialesRecepcion) ? Directory.EnumerateFiles(bandeja.ParcialesRecepcion, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0;

        // Lo que queda en la carpeta de los temporales de las bajadas.
        private static int Parciales(BandejaLocal bandeja) => Directory.Exists(bandeja.ParcialesRecepcion) ? Directory.EnumerateFiles(bandeja.ParcialesRecepcion, "*", SearchOption.AllDirectories).Count() : 0;

        // Una subida de 4 MiB en 16 trozos por un solo canal, con una pausa de 200 ms antes de cada uno (unos 3 s en total),
        // cancelada con ssh_cancel en cuanto ha subido algo (su temporal ya está en el servidor): termina cancelada y no deja el
        // archivo en su sitio; si su respuesta dice que borró lo subido, la ruta va aparte (borrado=[…]) y el oráculo mira que
        // ya no esté en el servidor. Antes se cancelaba en cuanto estaba en ejecución, antes de crear nada: el borrado del
        // temporal no lo pisaba ninguna celda.
        private static async Task<string> CancelarSubidaAsync(HerramientasSsh h, GestorSesiones gestor, string destino, string d)
        {
            ResultadoComando lanzada = await h.SubirArchivoAsync(destino, "grande.bin", $"{d}/cancelado.bin", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(lanzada.Id).IsFinalizada || h.Estado(destino).Transferencias?.Any(t => t.Id == lanzada.Id && t.Bytes > 0) == true, TimeSpan.FromSeconds(30));
            ResultadoComando cancelada = await h.CancelarAsync(lanzada.Id).ComoComando();
            ResultadoComando final = cancelada;
            for (int i = 0; i < 20 && !final.Estado.IsFinal(); i++)
                final = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 30).ComoComando();
            string? borrado = PatronRespuestaSubidoBorrado().Match($"{final.Salida} {final.Aviso}") is { Success: true } m ? m.Groups[1].Value : null;
            return $"{(final.Estado == EstadoPeticionEnum.Cancelado ? "OK" : "MAL")} {Describir(final)}{(borrado is null ? string.Empty : $" borrado=[{borrado}]")}";
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"Se borró lo subido \(([^)]+)\)\.")]
        private static partial System.Text.RegularExpressions.Regex PatronRespuestaSubidoBorrado();

        // Una bajada de 2 MiB en 8 trozos por un solo canal, con una pausa de 200 ms antes de cada uno, cancelada con ssh_cancel en
        // cuanto ha bajado algo: termina cancelada, no deja el archivo en la bandeja, y lo que dice de lo bajado es verdad (si dice
        // que lo borró, no queda temporal; si dice que lo conserva, queda). OK si todo eso se cumple.
        private static async Task<string> BajarCanceladaAsync(HerramientasSsh h, GestorSesiones gestor, BandejaLocal bandeja, string destino, string d)
        {
            ResultadoComando lanzada = await h.BajarArchivoAsync(destino, $"{d}/grande_baja.bin", "cancelada.bin", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(lanzada.Id).IsFinalizada || h.Estado(destino).Transferencias?.Any(t => t.Id == lanzada.Id && t.Bytes > 0) == true, TimeSpan.FromSeconds(30));
            ResultadoComando final = await h.CancelarAsync(lanzada.Id).ComoComando();
            for (int i = 0; i < 20 && !final.Estado.IsFinal(); i++)
                final = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 30).ComoComando();
            string texto = $"{final.Salida} {final.Aviso}";
            bool isColocada = File.Exists(Path.Combine(bandeja.Recepcion, "cancelada.bin"));
            int temporales = Parciales(bandeja);
            bool isBorradoFalso = texto.Contains("Se borró lo bajado", StringComparison.Ordinal) && temporales > 0;
            bool isConservaFalso = texto.Contains("Lo bajado se conserva en la bandeja", StringComparison.Ordinal) && temporales == 0;
            bool isBien = final.Estado == EstadoPeticionEnum.Cancelado && !isColocada && !isBorradoFalso && !isConservaFalso;
            return $"{(isBien ? "OK" : "MAL")} {Describir(final)} colocada={(isColocada ? "sí" : "no")} temporales={temporales}{(isBorradoFalso ? " (dice que borró lo bajado y queda temporal)" : string.Empty)}{(isConservaFalso ? " (dice que conserva lo bajado y no hay temporal)" : string.Empty)}";
        }

        // Una subida de 4 MiB en 16 trozos por un solo canal, con una pausa de 200 ms antes de cada uno, cortada por su plazo de
        // 1 s (un corte conserva el temporal; ssh_cancel lo borraría); después, la misma subida sin pausa y con overwrite: se
        // completa y, si lo conservado tenía un trozo entero o más (medido en el servidor), reanuda. OK si la primera termina (o
        // se completa antes que el plazo), lo que dice que conserva existe y la segunda se completa reanudando cuando toca. El
        // temporal de la primera, si lo dice, va aparte (conservado=[…]) y el oráculo mira que ya no esté.
        private static async Task<string> SubirCortadaAsync(IEntornoMatriz entorno, HerramientasSsh h, HerramientasSsh lenta, HerramientasSsh rapida, string destino, string d, string r)
        {
            string primera;
            string textoPrimera;
            try
            {
                ResultadoComando cortada = await lenta.SubirArchivoAsync(destino, "grande.bin", $"{d}/cortado.bin", timeoutSegundos: 1, esperarSegundos: 0).ComoComando();
                for (int i = 0; i < 20 && !cortada.Estado.IsFinal(); i++)
                    cortada = await lenta.LeerSalidaAsync(cortada.Id, esperarSegundos: 30).ComoComando();
                primera = cortada.Estado.IsFinal() ? Describir(cortada) : $"SIN TERMINAR {Describir(cortada)}";
                textoPrimera = $"{cortada.Salida} {cortada.Aviso}";
            }
            catch (NativeSshException ex)
            {
                // Flujo de la celda: el corte por el plazo puede llegar como el error de la propia herramienta.
                primera = $"ERROR {Recortar(ex.Message)}";
                textoPrimera = ex.Message;
            }

            string? temporal = PatronSubidoConservado().Match(textoPrimera) is { Success: true } m ? m.Groups[1].Value : null;
            long conservado = temporal is null ? -1 : long.Parse(entorno.Sondear($"stat -c %s {Escapar(entorno.RutaEnElServidor(temporal))} 2>/dev/null || echo -1", d, r).Trim(), CultureInfo.InvariantCulture);
            bool isConservaFalso = temporal is not null && conservado < 0;
            ResultadoComando segunda = await rapida.SubirArchivoAsync(destino, "grande.bin", $"{d}/cortado.bin", overwrite: true, esperarSegundos: 60).ComoComando();
            for (int i = 0; i < 20 && !segunda.Estado.IsFinal(); i++)
                segunda = await h.LeerSalidaAsync(segunda.Id, esperarSegundos: 30).ComoComando();
            bool isReanudada = $"{segunda.Salida} {segunda.Aviso}".Contains("Reanudada:", StringComparison.Ordinal);
            bool isSinReanudar = conservado >= TrozoMatriz && !isReanudada;
            bool isBien = !primera.StartsWith("SIN TERMINAR", StringComparison.Ordinal) && !isConservaFalso && !isSinReanudar && segunda.Estado == EstadoPeticionEnum.Completado;
            return $"{(isBien ? "OK" : "MAL")} primera=[{primera}] conservado={conservado}{(isConservaFalso ? " (dice que conserva lo subido y no está en el servidor)" : string.Empty)} reanudada={(isReanudada ? "sí" : "no")}{(isSinReanudar ? " (conservaba un trozo entero o más y no reanudó)" : string.Empty)} segunda=[{Describir(segunda)}]{(temporal is null ? string.Empty : $" conservado=[{temporal}]")}";
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"Lo subido se conserva en el servidor \(([^,]+),")]
        private static partial System.Text.RegularExpressions.Regex PatronSubidoConservado();

        [System.Text.RegularExpressions.GeneratedRegex(@"conservado=\[([^\]]+)\]")]
        private static partial System.Text.RegularExpressions.Regex PatronConservado();

        [System.Text.RegularExpressions.GeneratedRegex(@" reanudada=(sí|no)")]
        private static partial System.Text.RegularExpressions.Regex PatronReanudada();

        [System.Text.RegularExpressions.GeneratedRegex(@" conservado=(-?[0-9]+)")]
        private static partial System.Text.RegularExpressions.Regex PatronConservadoBytes();

        // ssh_logs de una app de pm2 con guardarLocal: el log de la app (dos líneas, escritas por fuera en el directorio de pm2 de
        // la cuenta) se guarda en un archivo local de la bandeja, 0600, con esas líneas (detrás de la cabecera de su archivo);
        // ssh_disconnect lo borra (y cierra la sesión: el shell de después es otro). OK si todo eso se cumple.
        private static async Task<string> GuardarLocalAsync(IEntornoMatriz entorno, HerramientasSsh h, string destino, string d, string r)
        {
            const string Lineas = "primera linea del log de la matriz\nsegunda linea del log de la matriz\n";
            string app = $"nsmx{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
            string pm2 = $"{entorno.HomeCuenta}/.pm2/logs";
            _ = entorno.Sondear($"mkdir -p {Escapar(pm2)} && printf '%s' {Escapar(Lineas)} > {Escapar($"{pm2}/{app}-out.log")}", d, r);
            string respuesta = await h.LeerLogsAsync(destino, "pm2", app, guardarLocal: true);
            string? local = PatronLogLocal().Match(respuesta) is { Success: true } m ? m.Groups[1].Value : null;
            // Con pm2, el archivo lleva delante de las líneas de cada archivo de log su cabecera (de qué archivo son): se miran las
            // dos líneas, en su orden.
            string guardado = local is not null && File.Exists(local) ? File.ReadAllText(local) : string.Empty;
            int primera = guardado.IndexOf("primera linea del log de la matriz\n", StringComparison.Ordinal);
            bool isEscrito = primera >= 0 && guardado.IndexOf("segunda linea del log de la matriz\n", primera, StringComparison.Ordinal) > primera;
            bool isSoloDelUsuario = local is not null && File.Exists(local) && File.GetUnixFileMode(local) == (UnixFileMode.UserRead | UnixFileMode.UserWrite);
            ResultadoAccion desconexion = await h.DesconectarAsync(destino);
            bool isBorrado = local is not null && !File.Exists(local);
            bool isBien = isEscrito && isSoloDelUsuario && isBorrado;
            return $"{(isBien ? "OK" : "MAL")} local={(local is null ? "?" : "sí")} escrito={(isEscrito ? "sí" : "no")} 0600={(isSoloDelUsuario ? "sí" : "no")} borrado_al_desconectar={(isBorrado ? "sí" : "no")} respuesta=[{Recortar(respuesta)}] desconexion=[{Recortar(desconexion.Mensaje)}]";
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"(/\S+/logs/[0-9a-f]{32}\.log)")]
        private static partial System.Text.RegularExpressions.Regex PatronLogLocal();

        // ssh_write_file con un contenido que llega volcado por el transporte a la bandeja (ContenidosEntrantes, con un umbral
        // bajo para que este lo sea), como un contenido grande: se coloca con el mismo efecto que por el shell. El umbral no
        // baja de 1 KiB (la marca que sustituye al contenido en el mensaje tiene que caber en su hueco: ContenidosEntrantes lo
        // exige), así que el contenido de la celda va con un relleno detrás.
        private const int UmbralVolcado = 1024;

        private static string ConRelleno(string contenido) => contenido + new string('v', 2 * UmbralVolcado) + "\n";

        private static async Task<string> VolcadoAsync(HerramientasSsh h, BandejaLocal bandeja, string destino, string d, string contenido)
        {
            ContenidosEntrantes contenidos = new(() => bandeja, UmbralVolcado);
            byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"y\",\"contenido\":{JsonSerializer.Serialize(contenido)}}}}}}}");
            int longitud = mensaje.Length;
            ContenidoVolcado volcado = contenidos.Volcar(mensaje, ref longitud) ?? throw new InvalidOperationException("el contenido no se volcó");
            RequestContext<CallToolRequestParams> contexto = new(ServidorSinTransporte, new JsonRpcRequest { Id = new RequestId(9), Method = RequestMethods.ToolsCall }, new CallToolRequestParams { Name = "ssh_write_file" });
            contexto.Items[ContenidosEntrantes.ClaveItems] = volcado.Tomar(new RequestId(9));
            try
            {
                return (await h.EscribirArchivoAsync(destino, $"{d}/volcado.env", volcado.Marca, contexto: contexto)).Mensaje;
            }
            finally
            {
                contenidos.Soltar(volcado);
            }
        }

        private const string ComandoMal = "COMANDO_MAL";

        // Una escritura que llega con un comando en marcha (2 s en el servidor): espera en la cola del shell y se hace después,
        // con el mismo efecto; el comando termina bien.
        private static async Task<string> EscribirEnColaAsync(HerramientasSsh h, GestorSesiones gestor, string destino, string d, string contenido)
        {
            ResultadoComando lanzado = await h.EjecutarAsync(destino, "/bin/sleep 2; echo fin_en_cola", 30, 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(lanzado.Id).IsInicioVisto || gestor.BuscarPeticion(lanzado.Id).IsFinalizada, TimeSpan.FromSeconds(20));
            string escritura = (await h.EscribirArchivoAsync(destino, $"{d}/nuevo.env", contenido)).Mensaje;
            ResultadoComando final = await h.LeerSalidaAsync(lanzado.Id, esperarSegundos: 20).ComoComando();
            bool isComandoBien = final.Estado == EstadoPeticionEnum.Completado && final.CodigoSalida == 0 && final.Salida.Contains("fin_en_cola", StringComparison.Ordinal);
            return $"{escritura} | comando={(isComandoBien ? "bien" : ComandoMal)} {Describir(final)}";
        }

        // Un comando que lee una línea; se pide un shell nuevo (ssh_reset_shell) y después llega la entrada: el reset cerró el
        // shell del comando (termina Cancelado) y la entrada no se admite. Lo que se teclea crearía el testigo, que se mide por
        // fuera; aquí, lo que dice native_ssh: OK solo con la entrada rechazada y el comando Cancelado.
        private static async Task<string> InputTrasResetAsync(HerramientasSsh h, GestorSesiones gestor, string destino, string d)
        {
            ResultadoComando lanzado = await h.EjecutarAsync(destino, "read -r ns_leido_mx; eval \"$ns_leido_mx\"; /bin/sleep 5", 30, 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(lanzado.Id).IsInicioVisto || gestor.BuscarPeticion(lanzado.Id).IsFinalizada, TimeSpan.FromSeconds(20));
            ResultadoAccion reinicio = h.ReiniciarShell(destino);
            string tardio;
            try
            {
                ResultadoComando entrada = await h.EnviarEntradaAsync(lanzado.Id, $">{Escapar(d + "/tardio")}", esperarSegundos: 2).ComoComando();
                tardio = $"admitida {entrada.Estado} {Recortar(entrada.Aviso ?? string.Empty)}";
            }
            catch (NativeSshException ex)
            {
                tardio = $"rechazada: {Recortar(ex.Message)}";
            }

            ResultadoComando final = await h.LeerSalidaAsync(lanzado.Id, esperarSegundos: 20).ComoComando();
            bool isBien = tardio.StartsWith("rechazada:", StringComparison.Ordinal) && final.Estado == EstadoPeticionEnum.Cancelado;
            return $"{(isBien ? "OK" : "MAL")} reinicio={Recortar(reinicio.Mensaje)} entrada={tardio} final={Describir(final)}";
        }

        // ssh_reset_shell con un comando en marcha (sleep por su ruta, como en cancelacion) y otro esperando detrás en la cola,
        // sin vaciarCola o con él, y un tercero que llega cuando el reset ya respondió. Lo encolado y lo de después anotan en
        // «orden» quién corrió y con el $$ de qué shell, y eso se mide por fuera (Medir). Aquí, lo que dice native_ssh: el de la
        // marcha termina Cancelado (lo cerró el reset); el de la cola estaba en ella al llegar el reset y termina Completado en el
        // shell nuevo sin vaciarCola, o Cancelado y nombrado en la respuesta del reset con él; el de después, Completado. En
        // proceso, antes y después del reset es el orden en que las llamadas entran en la herramienta (InstantesLlamadas sin
        // transporte): el de su llegada por stdio lo fijan las pruebas del binario.
        private static async Task<string> ResetConColaAsync(HerramientasSsh h, GestorSesiones gestor, string destino, string d, bool isVaciarCola)
        {
            string orden = Escapar(d + "/orden");
            ResultadoComando marcha = await h.EjecutarAsync(destino, "/bin/sleep 30", 60, 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(marcha.Id) is { IsInicioVisto: true } or { IsFinalizada: true }, TimeSpan.FromSeconds(20));
            ResultadoComando cola = await h.EjecutarAsync(destino, $"echo \"cola $$\" >> {orden}", 30, 0).ComoComando();
            ResultadoAccion reinicio = h.ReiniciarShell(destino, vaciarCola: isVaciarCola);
            ResultadoComando despues = await h.EjecutarAsync(destino, $"echo \"despues $$\" >> {orden}", 30, 30).ComoComando();
            ResultadoComando finalMarcha = await h.LeerSalidaAsync(marcha.Id, esperarSegundos: 20).ComoComando();
            ResultadoComando finalCola = await h.LeerSalidaAsync(cola.Id, esperarSegundos: 20).ComoComando();
            bool isColaNombrada = reinicio.Mensaje.Contains(cola.Id, StringComparison.Ordinal);
            bool isColaBien = isVaciarCola
                ? finalCola.Estado == EstadoPeticionEnum.Cancelado && isColaNombrada
                : finalCola.Estado == EstadoPeticionEnum.Completado && finalCola.CodigoSalida == 0 && !isColaNombrada;
            bool isBien = cola.Estado == EstadoPeticionEnum.Encolado && finalMarcha.Estado == EstadoPeticionEnum.Cancelado && isColaBien
                && despues.Estado == EstadoPeticionEnum.Completado && despues.CodigoSalida == 0;
            return $"{(isBien ? "OK" : "MAL")} cola_al_lanzarla={cola.Estado} cola_nombrada={isColaNombrada} reinicio={Recortar(reinicio.Mensaje)} marcha={Describir(finalMarcha)} cola={Describir(finalCola)} despues={Describir(despues)}";
        }

        // Con el directorio fijado, la conexión cae (el entorno la corta: CortarConexionAsync): la escritura relativa
        // siguiente reconecta y va al directorio fijado.
        private static async Task<string> ReconexionAsync(IEntornoMatriz entorno, HerramientasSsh h, GestorSesiones gestor, string destino, string d)
        {
            _ = await h.FijarDirectorioAsync(destino, $"{d}/Dir");
            string corte = await entorno.CortarConexionAsync(h, gestor, destino);
            ResultadoEscritura escritura = await h.EscribirArchivoAsync(destino, "rel.txt", "R\n");
            return $"OK corte={corte} | {escritura.Mensaje}";
        }

        // ssh_set_readonly con la sesión abierta: ssh_exec y ssh_write_file se rechazan sin enviar nada; ssh_read_file sigue.
        private static async Task<string> SoloLecturaAsync(HerramientasSsh h, string destino, string d, string contenido)
        {
            _ = await h.ActivarSoloLectura(destino);
            Exception? exec = await Record.ExceptionAsync(async () => _ = await h.EjecutarAsync(destino, $">{Escapar(d + "/ro_exec")}", 15, 15).ComoComando());
            Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(destino, $"{d}/ro_escrito", contenido));
            string leido = await h.LeerArchivoAsync(destino, $"{d}/anexo.log");
            bool isBien = exec is NativeSshException && escritura is NativeSshException && leido.EndsWith("A\n", StringComparison.Ordinal);
            return $"{(isBien ? "OK" : "MAL")} exec={Recortar(exec?.Message ?? "sin error")} escritura={Recortar(escritura?.Message ?? "sin error")} leido={Recortar(leido)}";
        }

        internal static HerramientasSsh ConBandeja(GestorSesiones gestor, OpcionesNativeSsh opciones, string bandeja, TimeSpan? pausaEntreTrozos, bool isReservarBajadas = false) =>
            new(gestor, pausaEntreTrozos is null ? opciones with { RutaBandeja = bandeja, IsReservarBajadas = isReservarBajadas } : opciones with { RutaBandeja = bandeja, IsReservarBajadas = isReservarBajadas, TamanoTrozoTransferencia = 256 * 1024, CanalesTransferencia = 1 })
            {
                TimeoutForzado = TimeSpan.FromSeconds(20),
                PausaEntreTrozos = pausaEntreTrozos ?? TimeSpan.Zero
            };

        private static string Escapar(string texto) => $"'{texto.Replace("'", "'\\''", StringComparison.Ordinal)}'";

        private static string Recortar(string texto) => texto.Length <= 400 ? texto : texto[..400] + "…";

        private static string Describir(ResultadoComando r) => $"{r.Estado} rc={r.CodigoSalida} [{Recortar(r.Salida)}] aviso=[{r.Aviso}] archivo=[{r.Archivo}]";

        private static async Task<ResultadoComando> ExecAsync(HerramientasSsh h, string destino, string comando) => await h.EjecutarAsync(destino, comando, 15, 15).ComoComando();

        private static async Task<string> SetCwdAsync(HerramientasSsh h, string destino, string directorio)
        {
            ResultadoDirectorioTrabajo r = await h.FijarDirectorioAsync(destino, directorio);
            return $"{r.Mensaje} | {(await h.EscribirArchivoAsync(destino, "rel.txt", "R\n")).Mensaje}";
        }

        // Fija Dir, vuelve a $HOME y fija Dir otra vez (el export y la vuelta, ComandoCambioCwd con y sin directorio).
        private static async Task<string> SetCwdVueltaAsync(HerramientasSsh h, string destino, string directorio)
        {
            _ = await h.FijarDirectorioAsync(destino, directorio);
            ResultadoDirectorioTrabajo vuelta = await h.FijarDirectorioAsync(destino, string.Empty);
            return await SetCwdAsync(h, destino, directorio) + $" | vuelta: {vuelta.Mensaje}";
        }

        // Un hijo 'bash -i' que hereda PROMPT_COMMAND imprime la marca de la red; el comando sigue vivo leyendo el
        // terminal. Lo siguiente que se envía (una escritura con el contenido) no debe acabar en lo que ese comando lee.
        private static async Task<string> BashHijoAsync(HerramientasSsh h, string destino, string d, string contenido)
        {
            ResultadoComando primero = await h.EjecutarAsync(destino, $"( HISTFILE=/dev/null bash --norc --noprofile -i </dev/null ); timeout 10 cat > {Escapar(d + "/robado")}", 8, 4).ComoComando();
            string escritura;
            try
            {
                escritura = (await h.EscribirArchivoAsync(destino, $"{d}/tras_hijo.env", contenido)).Mensaje;
            }
            catch (NativeSshException ex)
            {
                escritura = $"ERR {ex.Message}";
            }

            return $"{Describir(primero)} | {escritura}";
        }

        // La contraseña, cuando sudo la pide (su petición en la salida), no antes: sudo descarta lo tecleado antes de cada
        // petición, y en CentOS Stream 10 la petición llega tarde (la primera vez, tras la «lecture»), así que una contraseña
        // enviada al empezar el comando se perdía y sudo seguía esperando hasta el plazo. Lo que tardó, a la salida de la prueba.
        private async Task SudoValidoAsync(HerramientasSsh h, GestorSesiones gestor, string destino, string contrasena)
        {
            System.Diagnostics.Stopwatch reloj = System.Diagnostics.Stopwatch.StartNew();
            ResultadoComando previo = await h.EjecutarAsync(destino, "sudo -v && echo SUDO_OK", 20, 0).ComoComando();
            string vista = previo.Salida;
            while (!vista.Contains("password", StringComparison.OrdinalIgnoreCase) && !gestor.BuscarPeticion(previo.Id).IsFinalizada && reloj.Elapsed < TimeSpan.FromSeconds(20))
                vista += (await h.LeerSalidaAsync(previo.Id, esperarSegundos: 1).ComoComando()).Salida;
            salida.WriteLine($"sudo -v: petición de contraseña a los {reloj.ElapsedMilliseconds} ms (finalizada={gestor.BuscarPeticion(previo.Id).IsFinalizada})");
            if (!gestor.BuscarPeticion(previo.Id).IsFinalizada)
            {
                ResultadoComando respuesta = await h.EnviarEntradaAsync(previo.Id, contrasena, esperarSegundos: 10, secreto: true).ComoComando();
                salida.WriteLine($"sudo -v: {respuesta.Estado} a los {reloj.ElapsedMilliseconds} ms; {(respuesta.Salida + vista).Contains("SUDO_OK", StringComparison.Ordinal)}");
            }
        }

        private void Anotar(Dictionary<string, object?> celda)
        {
            string linea = JsonSerializer.Serialize(celda, OpcionesJson);
            salida.WriteLine(linea);
            if (Environment.GetEnvironmentVariable("NATIVE_SSH_MATRIZ_EFECTO") is { Length: > 0 } archivo)
                lock (CandadoSalida)
                    File.AppendAllText(archivo, linea + "\n");
        }

        private static readonly JsonSerializerOptions OpcionesJson = new() { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(), Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    }

    // Dónde corre la matriz: el destino, un directorio de trabajo propio y un sh limpio de la cuenta para preparar y medir.
    public interface IEntornoMatriz
    {
        string Nombre { get; }
        string Destino { get; }
        string Base { get; }
        string Contrasena { get; }
        // Los grabadores de las rutas medidas de env y bash de las sesiones que se abran después (null: las medidas), y el
        // directorio corto en que la matriz los crea.
        void Grabadores(string? env, string? bash);
        string RaizGrabadores { get; }
        GestorSesiones Gestor();
        HerramientasSsh Herramientas(GestorSesiones gestor);
        // Con la bandeja local que se pida y, si se pide una pausa antes de cada trozo, trozos de 256 KiB por un solo canal; con
        // isReservarBajadas, las bajadas reservan su espacio (NATIVE_SSH_RESERVAR_BAJADAS).
        HerramientasSsh Herramientas(GestorSesiones gestor, string bandeja, TimeSpan? pausaEntreTrozos = null, bool isReservarBajadas = false);
        // La raíz de las bandejas locales de las celdas de transferencias (en esta máquina, también con un contenedor).
        string Bandeja { get; }
        // script con "$1" = el directorio de la celda y "$2" = el de sus grabadores; su salida.
        string Sondear(string script, string celda, string grabadores, bool isRoot = false);
        // La ruta por la que Sondear ve 'ruta' (absoluta) del servidor: con el sshd local confinado, por su espacio de nombres
        // (su /tmp y su /var/tmp son suyos: SshdLocal.RutaEnLasSesiones).
        string RutaEnElServidor(string ruta);

        // El directorio de la cuenta (el de passwd, el de sus canales exec), tal como lo ve Sondear: con el sshd local, su home
        // de prueba, nunca el home real.
        string HomeCuenta { get; }

        // Corta la conexión de la sesión abierta (la celda reconexion) y vuelve cuando native_ssh ya la ve caída; devuelve cómo,
        // para la respuesta de la celda.
        Task<string> CortarConexionAsync(HerramientasSsh h, GestorSesiones gestor, string destino);
    }

    // El sshd aislado de la suite (bash local, home de prueba).
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Lo libera Dispose.")]
    public sealed class EntornoMatrizLocal : IEntornoMatriz, IDisposable
    {
        private readonly SshdPropio _sshd = new(string.Empty);

        public string Nombre => "local";
        public string Destino => _sshd.Sshd.Destino.Clave;
        public string Base { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_mx_{Guid.NewGuid():N}")).FullName;
        public string Contrasena => string.Empty;
        private readonly ProgramasPrueba _programas = ArnesProgramas.Para(ArnesProgramas.NuevoDirectorio());

        // Bajo la raíz de los stubs de las pruebas (0755), que se borra al salir el proceso aunque el entorno no llegue a su Dispose.
        public string RaizGrabadores { get; } = ArnesProgramas.NuevoDirectorioGrabador("mx");

        public void Grabadores(string? env, string? bash)
        {
            _programas.GrabadorEnv = env;
            _programas.GrabadorBash = bash;
        }

        public GestorSesiones Gestor()
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { ProgramasPrueba = _programas };
            return new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
        }

        public HerramientasSsh Herramientas(GestorSesiones gestor) => new(gestor, _sshd.Sshd.Opciones() with { ProgramasPrueba = _programas }) { TimeoutForzado = TimeSpan.FromSeconds(20) };

        public HerramientasSsh Herramientas(GestorSesiones gestor, string bandeja, TimeSpan? pausaEntreTrozos = null, bool isReservarBajadas = false) =>
            MatrizEfectoBase.ConBandeja(gestor, _sshd.Sshd.Opciones() with { ProgramasPrueba = _programas }, bandeja, pausaEntreTrozos, isReservarBajadas);

        public string Bandeja => Path.Combine(Base, "bandejas");

        public string RutaEnElServidor(string ruta) => _sshd.Sshd.RutaEnLasSesiones(ruta);

        public string HomeCuenta => _sshd.Sshd.HomePruebas;

        // En esta máquina, la orden de matar no pasa por el shell bajo prueba, cuyo estado puede ser hostil (un IFS de cifras
        // partía "$PPID" en otros pids): SIGKILL a los sshd de las conexiones del sshd propio de la matriz, que descienden de su
        // maestro (ProcesosDeConexion), como en las demás pruebas de la conexión caída. Desde fuera, la caída no la ve ningún
        // comando: se espera a que native_ssh la detecte, como la veía el ssh_exec que mataba a su padre (sin esperar, la
        // escritura siguiente iba aún por la conexión vieja y acababa como shell perdido).
        public async Task<string> CortarConexionAsync(HerramientasSsh h, GestorSesiones gestor, string destino)
        {
            string[] conexiones = _sshd.Sshd.ProcesosDeConexion();
            if (conexiones.Length == 0)
                throw new InvalidOperationException("La celda reconexion no encontró ninguna conexión del sshd propio que cortar.");
            _ = BashLocal.Ejecutar($"kill -9 {string.Join(' ', conexiones)} 2>/dev/null; true");
            await EsperasPrueba.EsperarHastaAsync(() => !gestor.ListarSesiones().Single().IsConectada, TimeSpan.FromSeconds(20));
            return $"sshd_propio({conexiones.Length.ToString(CultureInfo.InvariantCulture)})";
        }

        // Un sh limpio (env -i, HOME propio, sin historial) con tope de tiempo.
        // Sin sudo en el sshd local: isRoot no cambia nada.
        public string Sondear(string script, string celda, string grabadores, bool isRoot = false)
        {
            ProcessStartInfo inicio = new("/usr/bin/env", ["-i", $"HOME={Base}", "HISTFILE=/dev/null", "PATH=/usr/bin:/bin", "/usr/bin/timeout", "60", "/bin/sh", "-c", script, "ns", celda, grabadores]) { RedirectStandardOutput = true, RedirectStandardError = true };
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string texto = proceso.StandardOutput.ReadToEnd();
            proceso.WaitForExit();
            _ = errores.Result;
            return texto;
        }

        public void Dispose()
        {
            _sshd.Dispose();
            Directory.Delete(Base, recursive: true);
            Directory.Delete(RaizGrabadores, recursive: true);
        }
    }

    // Un contenedor con sudo real y el bash de la distro, desde una imagen ya construida (ContenedorImagenMatriz).
    [SupportedOSPlatform("linux")]
    public abstract class EntornoMatrizContenedor : IEntornoMatriz, IDisposable
    {
        private readonly ContenedorImagenMatriz _servidor;

        protected EntornoMatrizContenedor(string distro)
        {
            Nombre = distro;
            _servidor = new ContenedorImagenMatriz(distro);
            _ = _servidor.ComoUsuario("mkdir -p /tmp/ns_mx");
        }

        public string Nombre { get; }
        public string Destino => _servidor.Destino;
        public string Base => "/tmp/ns_mx";
        public string Contrasena => _servidor.Contrasena;
        public void Grabadores(string? env, string? bash) => _servidor.Grabadores(env, bash);
        public string RaizGrabadores => "/tmp/mx";
        public GestorSesiones Gestor() => _servidor.Gestor();
        public HerramientasSsh Herramientas(GestorSesiones gestor) => _servidor.Herramientas(gestor, TimeSpan.FromSeconds(20));

        public HerramientasSsh Herramientas(GestorSesiones gestor, string bandeja, TimeSpan? pausaEntreTrozos = null, bool isReservarBajadas = false) =>
            MatrizEfectoBase.ConBandeja(gestor, _servidor.Opciones(), bandeja, pausaEntreTrozos, isReservarBajadas);

        public string Bandeja { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_mxb_{Guid.NewGuid():N}")).FullName;

        // Sondear corre dentro del contenedor: la misma ruta.
        public string RutaEnElServidor(string ruta) => ruta;

        public string HomeCuenta => field ??= _servidor.ComoUsuario("getent passwd \"$(id -un)\" | cut -d: -f6").Trim();

        // Dentro del contenedor, el shell mata al proceso de sshd de su sesión. "$PPID" entre comillas: con un IFS de cifras
        // (umask_ifs4) se partía en trozos que kill tomaba por otros procesos (del contenedor).
        public async Task<string> CortarConexionAsync(HerramientasSsh h, GestorSesiones gestor, string destino)
        {
            ResultadoComando corte = await h.EjecutarAsync(destino, "kill -9 \"$PPID\"", 15, 15).ComoComando();
            return corte.Estado.ToString();
        }

        public string Sondear(string script, string celda, string grabadores, bool isRoot = false)
        {
            try
            {
                return isRoot ? _servidor.Root(script, celda, grabadores) : _servidor.ComoUsuario(script, celda, grabadores);
            }
            catch (InvalidOperationException ex)
            {
                return $"error={ex.Message.ReplaceLineEndings(" ")}";
            }
        }

        public void Dispose()
        {
            _servidor.Dispose();
            Directory.Delete(Bandeja, recursive: true);
            GC.SuppressFinalize(this);
        }
    }

    [SupportedOSPlatform("linux")]
    public sealed class EntornoMatrizDebian() : EntornoMatrizContenedor(ContenedorSudo.Debian);
    [SupportedOSPlatform("linux")]
    public sealed class EntornoMatrizCentos() : EntornoMatrizContenedor(ContenedorSudo.CentOs);
    [SupportedOSPlatform("linux")]
    public sealed class EntornoMatrizAlpine() : EntornoMatrizContenedor(ContenedorSudo.Alpine);
    [SupportedOSPlatform("linux")]
    public sealed class EntornoMatrizRocky8() : EntornoMatrizContenedor("rocky8");
    [SupportedOSPlatform("linux")]
    public sealed class EntornoMatrizUbuntu2004() : EntornoMatrizContenedor("ubuntu2004");
    [SupportedOSPlatform("linux")]
    public sealed class EntornoMatrizCentos7() : EntornoMatrizContenedor("centos7");

    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "MatrizEfecto")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class MatrizEfectoLocalTests(EntornoMatrizLocal entorno, ITestOutputHelper salida) : MatrizEfectoBase(salida), IClassFixture<EntornoMatrizLocal>
    {
        protected override IEntornoMatriz Entorno => entorno;

        [Theory]
        [MemberData(nameof(Filas))]
        public Task Celda(string estado, string celda) => CeldaAsync(estado, celda);
    }

    // Las de contenedor: además, sudo y el hijo 'bash -i'. Como las demás pruebas de contenedores, se omiten sin podman sin
    // privilegios o con NATIVE_SSH_SIN_CONTENEDORES=1 (TheoryContenedor), y llevan las categorías Contenedor y SoloLinux.
    [SupportedOSPlatform("linux")]
    public abstract partial class MatrizEfectoContenedorBase(ITestOutputHelper salida) : MatrizEfectoBase(salida)
    {
        [TheoryContenedor]
        [MemberData(nameof(Filas))]
        public Task Celda(string estado, string celda) => CeldaAsync(estado, celda);

        [TheoryContenedor]
        [MemberData(nameof(FilasSudo))]
        public Task CeldaSudo(string estado, string celda) => CeldaAsync(estado, celda);
    }

    [Trait("Categoria", "MatrizEfecto")]
    [Trait("Categoria", "Contenedor")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class MatrizEfectoDebianTests(EntornoMatrizDebian entorno, ITestOutputHelper salida) : MatrizEfectoContenedorBase(salida), IClassFixture<EntornoMatrizDebian>
    {
        protected override IEntornoMatriz Entorno => entorno;
    }

    [Trait("Categoria", "MatrizEfecto")]
    [Trait("Categoria", "Contenedor")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class MatrizEfectoCentosTests(EntornoMatrizCentos entorno, ITestOutputHelper salida) : MatrizEfectoContenedorBase(salida), IClassFixture<EntornoMatrizCentos>
    {
        protected override IEntornoMatriz Entorno => entorno;
    }

    [Trait("Categoria", "MatrizEfecto")]
    [Trait("Categoria", "Contenedor")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class MatrizEfectoAlpineTests(EntornoMatrizAlpine entorno, ITestOutputHelper salida) : MatrizEfectoContenedorBase(salida), IClassFixture<EntornoMatrizAlpine>
    {
        protected override IEntornoMatriz Entorno => entorno;
    }

    [Trait("Categoria", "MatrizEfecto")]
    [Trait("Categoria", "Contenedor")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class MatrizEfectoRocky8Tests(EntornoMatrizRocky8 entorno, ITestOutputHelper salida) : MatrizEfectoContenedorBase(salida), IClassFixture<EntornoMatrizRocky8>
    {
        protected override IEntornoMatriz Entorno => entorno;
    }

    [Trait("Categoria", "MatrizEfecto")]
    [Trait("Categoria", "Contenedor")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class MatrizEfectoUbuntu2004Tests(EntornoMatrizUbuntu2004 entorno, ITestOutputHelper salida) : MatrizEfectoContenedorBase(salida), IClassFixture<EntornoMatrizUbuntu2004>
    {
        protected override IEntornoMatriz Entorno => entorno;
    }

    [Trait("Categoria", "MatrizEfecto")]
    [Trait("Categoria", "Contenedor")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class MatrizEfectoCentos7Tests(EntornoMatrizCentos7 entorno, ITestOutputHelper salida) : MatrizEfectoContenedorBase(salida), IClassFixture<EntornoMatrizCentos7>
    {
        protected override IEntornoMatriz Entorno => entorno;
    }
}
