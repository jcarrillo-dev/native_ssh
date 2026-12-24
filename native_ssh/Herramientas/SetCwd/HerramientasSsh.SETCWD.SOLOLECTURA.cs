using System.Text;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        // ssh_set_cwd en un destino de solo lectura (configurado o activado con ssh_set_readonly; si no se pudo
        // comprobar, se rechaza sin cambiar nada) no pasa por el shell persistente: abrirlo es un login con el perfil del usuario y un
        // terminal, que deja rastro en el servidor. La ruta se valida igual (que existe, que es un directorio y que se puede
        // entrar, en un subshell que no cambia nada) por un canal exec, y el directorio se fija solo en native_ssh, que es la
        // fuente de verdad: los canales exec lo reciben en cada llamada y un shell nuevo lo fijaría al abrirse (en solo
        // lectura no se abre). La validación no espera a los ssh_set_cwd en curso ('/'): este ya esperó a los anteriores, y
        // una ruta relativa parte del directorio que dejaron. Si el shell ya estaba abierto (de cuando el destino era
        // escribible), queda en el directorio anterior: lo que ya esperaba en su cola se rechaza sin enviarse (o corre allí, si
        // lo marcado no es el nombre ni el alias y la conexión va a una dirección que no está en solo lectura) y lo que se
        // encole después (ya permitido) lleva antes el de native_ssh (SesionShell.FijarDirectorio) hasta que conste que el
        // shell lo ejecutó, así que no divergen al escribir.
        // llamada: la de la llamada si ya la tenía (la sesión rechazó el shell por el modo solo lectura); null, se ata aquí.
        // entrada: lo que la llamada anotó al entrar (GestorSesiones.Entrar); sin llamada, el atado exige con ella la sesión que
        // había entonces.
        private async Task<ResultadoDirectorioTrabajo> FijarDirectorioSinShellAsync(DestinoDeLlamada entrada, SesionDeLlamada? llamada, string ruta, string clave, string claveSesion, string? guardado, CancellationToken cancellationToken)
        {
            if (ruta.Length == 0)
            {
                // Sin sesión no hay nada que restablecer y no se crea ninguna. Con la que había al entrar, solo si sigue siendo la
                // del destino (FijarEnLaSesion, y AtarSiExiste si aún no estaba atada), y solo si la conexión tiene directorio de
                // partida, el mismo que usará todo lo relativo (como por el shell): si no, se queda el directorio que había.
                // Antes respondía «restablecido a $HOME» sin mirarlo y lo relativo siguiente fallaba.
                if ((llamada ?? gestor.AtarSiExiste(entrada)) is { } deLaLlamada)
                {
                    CapturaHome casa = await gestor.HomeDeLaConexionAsync(deLaLlamada, TimeoutForzado ?? TimeSpan.FromSeconds(TimeoutMetadatosSegundos), cancellationToken).ConfigureAwait(false);
                    if (casa.Directorio is null)
                        throw new NativeSshException($"No se ha restablecido el directorio de trabajo: {SesionShell.DescribirSinHome(casa)}.{SesionShell.RecuperacionSinHome(casa)} {ConsecuenciaCwd(clave, deLaLlamada.Sesion, guardado, claveSesion: claveSesion)}");
                    FijarEnLaSesion(deLaLlamada, null, clave, guardado, claveSesion);
                }

                return new ResultadoDirectorioTrabajo(clave, null, "Directorio de trabajo persistente restablecido a $HOME (~).");
            }

            ExigirValorLiteral(ruta, "La ruta");
            llamada ??= gestor.Atar(entrada);
            ruta = await ExpandirTildeAsync(llamada, ruta, cancellationToken).ConfigureAwait(false);
            // Relativa: absoluta en C#, contra el directorio fijado o, sin él, contra el de partida de la conexión (el mismo de
            // todo lo demás, medido por un canal exec si aún no lo está); el canal solo valida una ruta absoluta.
            if (!IsIndependienteDelDirectorio(ruta))
                ruta = ResolverRutaRemota(ruta, llamada.Sesion.DirectorioTrabajo ?? await DirectorioDeLasRelativasSinShellAsync(llamada, ruta, cancellationToken).ConfigureAwait(false));
            string idMarca = Guid.NewGuid().ToString("N");
            SalidaLectura validacion = await EjecutarLecturaAsync(llamada, ScriptValidacionDirectorio(ruta, idMarca), TimeoutMetadatosSegundos, string.Empty, "/", null, cancellationToken).ConfigureAwait(false);
            if (validacion.Codigo != 0)
                throw new NativeSshException($"{ConPunto(validacion.Error("Error al validar el directorio"))} {ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion)}");

            string pwdReal = ExtraerDirectorioMarcado(validacion.Salida, idMarca, llamada.Sesion.Secretos);
            if (Encoding.UTF8.GetByteCount(pwdReal) > SesionShell.MaxBytesDirectorioTrabajo)
                throw new NativeSshException($"La ruta del directorio de trabajo supera {SesionShell.MaxBytesDirectorioTrabajo} bytes. {ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion)}");
            if (RechazoDirectorioFisico(pwdReal, clave, llamada.Sesion, guardado, claveSesion) is { } rechazoControl)
                throw new NativeSshException(rechazoControl);

            FijarEnLaSesion(llamada, pwdReal, clave, guardado, claveSesion);
            // El campo, tapado como el mensaje (HerramientasSsh.SETCWD.cs, el final de FijarDirectorioAsync).
            return new ResultadoDirectorioTrabajo(clave, NativeSsh.Transporte.FiltroTapado.TaparCon(pwdReal, llamada.Sesion.Secretos), $"Directorio de trabajo persistente fijado a: {DirectorioVisible(pwdReal, llamada.Sesion.Secretos)}");
        }

        // La sesión rechazó una petición de ssh_set_cwd por el modo solo lectura al comprobar la dirección de su conexión,
        // antes de abrir el shell o de enviársela: nada llegó al shell. Si es de solo lectura, se sigue sin shell; si no se pudo
        // comprobar, se rechaza sin cambiar nada, como al comprobarlo por el nombre.
        private async Task<ResultadoDirectorioTrabajo> TrasRechazoDeLaSesionAsync(Peticion rechazada, DestinoDeLlamada entrada, SesionDeLlamada llamada, string ruta, string clave, string claveSesion, string? guardado, CancellationToken cancellationToken)
        {
            DepuracionInterna.Escribir($"petición {rechazada.IdTexto} rechazada por la sesión (sinComprobar={rechazada.IsRechazoSinComprobar}): {rechazada.Aviso}");
            return rechazada.IsRechazoSinComprobar
                ? throw new NativeSshException($"{rechazada.Aviso} {ConsecuenciaCwd(clave, llamada.Sesion, guardado, claveSesion: claveSesion)}")
                : await FijarDirectorioSinShellAsync(entrada, llamada, ruta, clave, claveSesion, guardado, cancellationToken).ConfigureAwait(false);
        }
    }
}
