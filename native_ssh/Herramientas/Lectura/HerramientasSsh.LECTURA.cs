using System.ComponentModel;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        // Script de ssh_read_file: la marca con el nonce de la petición (MarcaLectura, la primera línea, antes de cualquier
        // comprobación: si el script se ejecuta, siempre está), cabecera '[Líneas X-Y de Total]' y el contenido tal cual. inicio < 0 = las últimas -inicio
        // líneas (tail -n); si no, de 'inicio' a 'fin' con head y tail, que no tocan los bytes: el sed de busybox añadía un
        // salto final que el archivo no tiene. pipefail: un fallo de head (p. ej. de lectura) no queda tapado
        // por el código de tail.
        internal static string ConstruirComandoLectura(string ruta, int inicio, int fin, string idMarca)
        {
            string rutaEscapada = Escapar(ruta);
            string operando = Escapar(RutaOperando(ruta));
            // wc -l no cuenta una última línea sin '\n': se suma para que la cabecera cuadre con lo que imprimen head y tail. El último
            // byte se cuenta con wc y no se mira en $(…), que descarta los NUL: un log cortado por un apagón acaba en ceros, y su última
            // línea no entraba en el total ni en las páginas. Sin mirar antes el tamaño: un archivo de /proc dice que ocupa 0 bytes.
            string lectura = inicio < 0
                ? PlantillaBash.Crear($$"""
                    ultimas={{-(long)inicio}}
                    inicio_efectivo=$(( total - ultimas + 1 ))
                    [ "$inicio_efectivo" -lt 1 ] && inicio_efectivo=1
                    if [ "$total" -eq 0 ]; then
                      echo "[Líneas 0-0 de 0]"
                    else
                      echo "[Líneas $inicio_efectivo-$total de $total]"
                    fi
                    tail -n {{-(long)inicio}} -- {{operando}}
                    """)
                : PlantillaBash.Crear($$"""
                    if [ "$total" -eq 0 ]; then
                      echo "[Líneas 0-0 de 0]"
                    else
                      fin_efectivo=$(( total < {{fin}} ? total : {{fin}} ))
                      echo "[Líneas {{inicio}}-$fin_efectivo de $total]"
                    fi
                    set -o pipefail
                    head -n {{fin}} -- {{operando}} | tail -n +{{inicio}}
                    """);
            return PlantillaBash.Crear($$"""
                (
                printf '%s\n' '{{PrefijoMarcaLectura}}{{idMarca}}__'
                {{DefinicionSinAcceso}}
                if [ ! -e {{rutaEscapada}} ]; then
                  sin_acceso {{rutaEscapada}} || printf 'Error: el archivo no existe: %s\n' {{rutaEscapada}} >&2
                  exit 1
                fi
                if [ -d {{rutaEscapada}} ]; then
                  printf 'Error: la ruta es un directorio: %s\n' {{rutaEscapada}} >&2
                  exit 1
                fi
                # Una FIFO sin escritor bloquearía hasta el plazo y un dispositivo no es el contenido de un archivo. Los de
                # /proc y /sys sí son archivos regulares (de tamaño 0) y se leen.
                if [ ! -f {{rutaEscapada}} ]; then
                  printf 'Error: %s no es un archivo regular (es una FIFO, un socket o un dispositivo): no se lee.\n' {{rutaEscapada}} >&2
                  exit 1
                fi
                if [ ! -r {{rutaEscapada}} ]; then
                  printf 'Error: sin permiso de lectura: %s\n' {{rutaEscapada}} >&2
                  exit 1
                fi
                total=$(wc -l < {{rutaEscapada}}) || exit 1
                [ "$(tail -c 1 -- {{operando}} | tr -d '\n' | wc -c)" -eq 0 ] || total=$(( total + 1 ))
                {{lectura}}
                )
                """);
        }

        [McpServerTool(Name = "ssh_read_file", ReadOnly = true, Idempotent = true)]
        [Description("Va por un canal exec propio, no por el shell de ssh_exec: no espera a sus comandos y funciona aunque el login de ese shell falle, salvo que ~/.bashrc, que bash ejecuta también en los comandos sin terminal, los termine, les cierre o mezcle las salidas o escriba en su salida mientras corren o después de ellos (entonces da un error que lo dice) o se quede esperando en ellos (un 'read', un 'sleep': entonces se agota su plazo). Herramienta canónica y obligatoria para leer archivos: sustituye a cat, head, tail -n y sed -n (NUNCA los uses por ssh_exec para leer un archivo). Excepción: de un archivo con secretos (.env, credenciales) del que solo necesitas nombres o recuentos, sácalos con ssh_exec filtrando en el servidor: ssh_read_file devolvería los valores. Lee un archivo del servidor remoto con soporte para rangos de líneas (1-indexed; sin lineaFin, 800 líneas) o sus últimas N líneas (lineaInicio = -N, como 'tail -n N'). Devuelve el contenido en texto plano con saltos de línea reales (TextContent), sin envoltorios JSON, precedido de la cabecera '[Líneas X-Y de Total]'. El contenido llega tal cual, sin pasar por un terminal (conserva los \\r de CRLF y las secuencias de escape). Si no es UTF-8 válido, los bytes inválidos se sustituyen por U+FFFD y se añade al final la línea '[aviso: contenido no UTF-8; bytes inválidos sustituidos por U+FFFD]'. Si la salida supera el máximo por petición (1 MiB, fijo) devuelve un error en lugar de contenido parcial: lee un rango menor. Distingue en el error si el archivo no existe, si algún directorio de la ruta no se puede atravesar (y cuál) o si no hay permiso de lectura. Si la ruta no es un archivo regular (FIFO, socket o dispositivo) devuelve un error al momento; los archivos de /proc y /sys sí se leen.")]
        public async Task<string> LeerArchivoAsync(
            [Description("usuario@servidor[:puerto], o un alias de ~/.ssh/config. Usa el mismo destino que en ssh_exec: un alias con otro IdentityFile es otra sesión, con su propio directorio de trabajo.")] string destino,
            [Description("Ruta del archivo en el servidor remoto (absoluta o relativa al directorio de trabajo fijado con ssh_set_cwd, por defecto el directorio de la cuenta en passwd ($HOME); " + DescripcionTilde + ").")] string ruta,
            [Description("Línea inicial (1-indexed, por defecto 1). Un valor negativo -N lee las últimas N líneas (como 'tail -n N') y no admite lineaFin.")] int lineaInicio = 1,
            [Description("Línea final (1-indexed, opcional). Si no se especifica, lee hasta 800 líneas. No se puede combinar con lineaInicio negativo.")] int? lineaFin = null,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino} ruta={ruta} lineaInicio={lineaInicio} lineaFin={lineaFin}");
            if (string.IsNullOrEmpty(ruta))
                throw new NativeSshException("La ruta del archivo no puede estar vacía.");

            ExigirValorLiteral(ruta, "La ruta");
            bool isDesdeElFinal = lineaInicio < 0;
            if (isDesdeElFinal && lineaFin is not null)
                throw new NativeSshException($"lineaFin no se puede combinar con un lineaInicio negativo ({lineaInicio} = últimas {-(long)lineaInicio} líneas). Omite lineaFin o usa un rango positivo.");

            int inicio = Math.Max(1, lineaInicio);
            int fin = lineaFin ?? (inicio + 799);
            if (!isDesdeElFinal && fin < inicio)
                throw new NativeSshException($"La línea final ({fin}) no puede ser menor que la línea inicial ({inicio}).");

            SesionDeLlamada llamada = gestor.Atar(destino);
            ruta = await ExpandirTildeAsync(llamada, ruta, cancellationToken).ConfigureAwait(false);

            string idMarca = CrearIdMarca();
            string comando = ConstruirComandoLectura(ruta, isDesdeElFinal ? lineaInicio : inicio, fin, idMarca);
            SalidaLectura resultado = await EjecutarLecturaAsync(llamada, comando, TimeoutLecturaSegundos, "Lee un rango de líneas menor (lineaInicio/lineaFin).", ruta, MarcaLectura.Inicio($"{PrefijoMarcaLectura}{idMarca}__\n"), cancellationToken, isTaparSalida: true).ConfigureAwait(false);
            if (resultado.Codigo != 0)
                throw new NativeSshException(resultado.Error("El comando de lectura falló"));

            // Nunca se sustituyen bytes en silencio: si el archivo no es UTF-8, se dice al final.
            string texto = resultado.Salida;
            return resultado.IsUtf8Valido
                ? texto
                : texto.EndsWith('\n') ? texto + AvisoContenidoNoUtf8 : $"{texto}\n{AvisoContenidoNoUtf8}";
        }

        private const string PrefijoMarcaLectura = "__NS_LECTURA_";

        internal const string AvisoContenidoNoUtf8 = "[aviso: contenido no UTF-8; bytes inválidos sustituidos por U+FFFD]";
    }
}
