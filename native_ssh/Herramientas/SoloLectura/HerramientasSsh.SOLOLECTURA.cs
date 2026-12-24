using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        // Punto 8 de la v2.5: el cliente marca un destino como de solo lectura durante la vida del proceso. Herramienta propia
        // (no un parámetro de otra: la regla de no fusionar herramientas, y porque solo restringe y no tiene vuelta atrás),
        // sin parámetro para quitarlo: una inyección de prompt no puede aflojarlo. Se marca el servidor entero (el alias y
        // su HostName, sin usuario ni puerto: cambiar de usuario o de puerto no lo esquiva), con el mismo mecanismo y los
        // mismos rechazos que NATIVE_SSH_SOLO_LECTURA. El HostName es el que da la configuración de ssh al destino pedido, con
        // su usuario y su puerto, y queda fijado al activarlo: el alias no se vuelve a leer sin ellos en cada comprobación
        // (antes, con un 'Match user' o 'port', un alias sin usuario que no resolvía rechazaba las escrituras a
        // todos los destinos, o llevaba a otro HostName). Un alias con ProxyJump o ProxyCommand vale, como en la lista.
        [ModelContextProtocol.Server.McpServerTool(Name = "ssh_set_readonly", Idempotent = true)]
        [System.ComponentModel.Description("Marca un destino como de solo lectura hasta que native_ssh se reinicie (su nombre debe resolverse al activarlo: si no, se rechaza sin marcar nada): desde ese momento ssh_exec (ENTERO: también journalctl, pm2 logs y cualquier orden que solo lea), ssh_input, ssh_write_file, ssh_replace_file_content y ssh_upload_file se rechazan para ese servidor sin enviar nada, con cualquier usuario y puerto (y por su alias, su HostName y sus direcciones, como el modo solo lectura que configura el usuario); siguen ssh_read_file, ssh_search, ssh_find, ssh_list_dir, ssh_stat, ssh_set_cwd, ssh_download_file y ssh_logs (los logs de systemd, pm2 y docker se leen con ssh_logs; podman no, ni un docker que sea podman o del que no se pueda comprobar que no lo es, porque podman escribe al consultarlo). Si el encargo es solo de lectura en producción, actívalo antes de empezar y espera su respuesta antes de lanzar nada a ese destino: por stdio, lo que llega detrás en el mismo turno y cambia con el modo espera a que responda y, si no marca nada, falla sin enviar nada, pero lo que el cliente manda cuando ssh_set_readonly ya terminó cuenta como posterior aunque sea del mismo turno y se envía aunque no marcara nada; por HTTP no se ordena con las llamadas del mismo turno. Solo restringe: NO se puede desactivar desde aquí (no hay ninguna herramienta ni parámetro para quitarlo), solo reiniciando native_ssh, y eso lo decide el usuario. '*' marca todos los destinos. ssh_status lo muestra en 'soloLecturaEnSesion' (origen: activado en esta sesión), aparte de 'soloLectura' (origen: configurado).")]
        public async Task<ResultadoAccion> ActivarSoloLectura(
            [System.ComponentModel.Description("usuario@servidor[:puerto], un alias de ~/.ssh/config o '*' (todos). Se protege el servidor entero, con cualquier usuario y puerto. Su nombre debe resolverse al activarlo; si no, se rechaza sin añadir nada.")] string destino,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino}");
            if (string.IsNullOrWhiteSpace(destino))
                throw new NativeSshException("'destino' está vacío: no se ha marcado nada. Pasa el destino (o '*' para todos).");

            string[] entradas;
            string servidor = "*";
            if (destino.Trim() == "*")
                entradas = ["*"];
            else
            {
                string? alias;
                try
                {
                    (servidor, alias) = gestor.ResolverParaSoloLectura(destino);
                }
                catch (NativeSshException ex)
                {
                    // Un destino mal escrito o un alias que ssh -G no puede leer: como los demás rechazos,
                    // dice que no se marcó nada.
                    throw new NativeSshException($"{ConPunto(ex.Message)} No se ha marcado nada.", ex);
                }

                entradas = alias is not null ? [alias, servidor] : [servidor];
            }

            // Todas se validan antes de añadir ninguna: la sintaxis y que el nombre (el HostName) se resuelva ya.
            foreach (string entrada in entradas)
                if (!DestinosSoloLectura.TryParsearEntradaValida(entrada))
                    throw new NativeSshException($"'{entrada}' no vale como destino de solo lectura: usa '[usuario@]servidor[:puerto]', un alias de la configuración de ssh o '*'. No se ha marcado nada.");

            if (entradas is not ["*"] && await opciones.SoloLecturaEnSesion.ValidarNombreAsync(entradas[^1], cancellationToken).ConfigureAwait(false) is { } noResuelto)
                throw new NativeSshException($"No se ha marcado nada: {noResuelto}. Una entrada que no se resuelve rechazaría las escrituras y ssh_set_cwd a todos los destinos durante la sesión; comprueba el destino (¿una errata?) y vuelve a llamar.");

            foreach (string entrada in entradas)
                if (!opciones.SoloLecturaEnSesion.TryAnadir(entrada, out string? error, entradas is ["*"] ? null : servidor))
                    throw new NativeSshException($"{error} No se ha marcado nada.");

            string que = entradas is ["*"] ? "todos los destinos" : $"{string.Join(", ", entradas)} (cualquier usuario y puerto)";
            return new ResultadoAccion(destino, true, $"Modo solo lectura activado en esta sesión para {que}. Desde ahora ssh_exec (entero: también journalctl, pm2 logs y cualquier orden que solo lea), ssh_input, ssh_write_file, ssh_replace_file_content y ssh_upload_file se rechazan para ese servidor sin enviar nada; siguen ssh_read_file, ssh_search, ssh_find, ssh_list_dir, ssh_stat, ssh_set_cwd, ssh_download_file y ssh_logs (salvo podman, o un docker que sea podman o del que no se pueda comprobar que no lo es). No se puede desactivar desde aquí: solo reiniciando native_ssh, y eso lo decide el usuario. ssh_status lo muestra en 'soloLecturaEnSesion'.");
        }
    }
}
