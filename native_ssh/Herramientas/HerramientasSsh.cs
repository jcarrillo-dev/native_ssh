using System.Text;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Seguridad.Permisos;
using NativeSsh.Sesion;

namespace NativeSsh.Herramientas
{
    // permisos: los permisos locales de claves y known_hosts y sus avisos (ssh_status); por defecto, uno propio.
    [McpServerToolType]
    public sealed partial class HerramientasSsh(GestorSesiones gestor, OpcionesNativeSsh opciones, PermisosArchivo? permisos = null)
    {
        private readonly PermisosArchivo _permisos = permisos ?? new PermisosArchivo();

        public const int MaxSegundosEspera = 120;
        private const int MaxCaracteresComando = 120;

        // Timeouts de las herramientas de archivo y búsqueda. La herramienta espera el timeout completo
        // (más el margen del Ctrl+C) y, si la petición sigue sin terminar (p. ej. encolada tras otro comando), la cancela.
        private const int TimeoutLecturaSegundos = 60;
        private const int TimeoutEscrituraSegundos = 60;

        // El plazo de colocar por el shell lo que ya se subió (un contenido volcado de ssh_write_file o una subida): el de una
        // escritura más 1 s por cada 20 MiB (la copia de atributos y el renombrado, o la escritura en el sitio, recorren el
        // archivo), hasta 1 h.
        internal static int PlazoColocacionSegundos(long total) => (int)Math.Clamp(TimeoutEscrituraSegundos + (total / (20L * 1024 * 1024)), TimeoutEscrituraSegundos, 3600);
        private const int TimeoutBusquedaSegundos = 90;
        private const int TimeoutMetadatosSegundos = 30;
        private static readonly TimeSpan MargenEsperaHerramienta = TimeSpan.FromSeconds(2);
        private static readonly UTF8Encoding Utf8Estricto = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        // Solo para pruebas: sustituye el timeout de todas las herramientas de archivo y búsqueda.
        internal TimeSpan? TimeoutForzado { get; init; }

        // Solo para pruebas: el reloj del plazo con que EjecutarHerramientaAsync espera a su petición y del plazo de la escritura
        // de un contenido volcado (EscribirVolcadoAsync); por defecto, el del sistema. Con uno manual, la prueba decide cuándo
        // vencen (después de que pase lo que quiere que coincida con ellos), sin ventanas de tiempo.
        internal TimeProvider RelojPlazosPrueba { get; init; } = TimeProvider.System;

        // Códigos de 'timeout' en el servidor (ConstructorComandoExec): 124 al agotarse, 137 si hubo que matarlo con KILL.
        private const int CodigoTimeoutRemoto = 124;
        private const int CodigoTimeoutRemotoKill = 137;

        // El código con que acaba la orden cuando el 'timeout' de busybox la mata con TERM al vencer el plazo: hace exec de ella y
        // deja su código (128 + 15; medido en Alpine), no el 124 de GNU.
        private const int CodigoTimeoutRemotoTerm = 143;

        // El código de un canal exec es el de su plazo remoto: 124, o 137 solo si de verdad pasó el plazo ('timeout -k' manda
        // KILL tras él), o 143 también solo tras el plazo (el TERM del 'timeout' de busybox). Un 137 antes es otro SIGKILL (el OOM
        // killer, un 'kill -9') a un programa del script.
        private static bool IsTiempoAgotadoRemoto(int codigo, TimeSpan transcurrido, TimeSpan plazo)
        {
            DepuracionInterna.Escribir($"codigo={codigo} transcurrido={transcurrido} plazo={plazo}");
            return codigo == CodigoTimeoutRemoto || (codigo is CodigoTimeoutRemotoKill or CodigoTimeoutRemotoTerm && transcurrido >= plazo);
        }

        // El script murió por SIGKILL o SIGTERM antes del plazo (IsTiempoAgotadoRemoto): lo que escribió no se devuelve, y su
        // stderr tampoco: lleva el aviso de bash de esa muerte con el texto de la orden que murió, que es el de native_ssh
        // (medido con bash 5.2 y 5.3 en Debian 13 y Alpine 3.24: «ns: line 1: 306 Killed  timeout -k 2 "$2" bash --noprofile
        // --norc -c "$s" …», «Terminated  ( printf '%s\n' '__NS_LECTURA_…'; function sin_acceso () …», todo el script). Va
        // entero a la traza interna.
        private static string DescribirMuertePorSenal(int codigo, TimeSpan transcurrido, TimeSpan plazo, string errores)
        {
            DepuracionInterna.Escribir($"codigo={codigo} transcurrido={transcurrido} plazo={plazo} errores={errores}");
            string senal = codigo == CodigoTimeoutRemotoKill
                ? $"murió en el servidor por SIGKILL (código {CodigoTimeoutRemotoKill})"
                : $"terminó en el servidor por SIGTERM (código {CodigoTimeoutRemotoTerm})";
            string quien = codigo == CodigoTimeoutRemotoKill
                ? "lo mató otro: p. ej. el OOM killer o un 'kill -9'"
                : "lo paró otro: p. ej. un 'kill', la parada de un servicio o el apagado del servidor";
            return $"El proceso {senal} a los {transcurrido.TotalSeconds:0.#} s, antes de que venciera su plazo de {plazo.TotalSeconds:0.#} s ({quien}). No se devuelve lo que llegó a escribir.{(string.IsNullOrWhiteSpace(errores) ? string.Empty : " Su stderr tampoco: bash escribe en él el aviso de esa muerte, con el texto interno de la orden de native_ssh.")}";
        }
    }
}
