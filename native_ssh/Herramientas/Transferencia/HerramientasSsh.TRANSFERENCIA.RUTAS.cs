using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    // La ruta remota de ssh_upload_file y ssh_download_file (integración de S y T en la v2.5): como en las demás herramientas,
    // '~' y '~/…' son el $HOME del usuario remoto y una ruta relativa espera a los ssh_set_cwd del destino que empezaron antes.
    // Además se fija absoluta antes de responder: la transferencia sigue en segundo plano y un ssh_set_cwd posterior no la
    // espera (su barrera espera solo a que la llamada responda), así que una ruta relativa la resolvían contra el directorio
    // nuevo la colocación de la subida (por la cola del shell) y los canales exec de la vía de reserva.
    public sealed partial class HerramientasSsh
    {
        // En la sesión de la llamada: su $HOME y su directorio. Si se cierra o el destino pasa a otra mientras espera a un
        // ssh_set_cwd, lo dice RegistrarTransferencia, que la sigue. herramienta: HerramientaSubida o HerramientaBajada.
        // Devuelve también la instantánea con que se resolvió una ruta relativa (null si ya era absoluta): la colocación de la
        // subida la lleva a la cola del shell, que comprueba con ella dónde está el shell, como ssh_write_file (antes iba sin
        // ella y, con el shell en otro directorio y 'cd' desactivado, colocaba igual: medido en Debian y CentOS).
        private async Task<(string Ruta, InstantaneaDirectorio? Instantanea)> FijarRutaTransferenciaAsync(SesionDeLlamada llamada, string ruta, string herramienta, Guid grupo, CancellationToken cancellationToken)
        {
            ruta = herramienta == HerramientaBajada
                ? await ExpandirTildeAsync(llamada, ruta, cancellationToken).ConfigureAwait(false)
                : await ExpandirTildeAsync(llamada, ruta, cancellationToken, herramienta, "La subida a", grupo).ConfigureAwait(false);
            _ = await EsperarCambiosDirectorioAsync(llamada, ruta, TimeoutForzado ?? TimeSpan.FromSeconds(TimeoutEscrituraSegundos), cancellationToken).ConfigureAwait(false);
            if (IsIndependienteDelDirectorio(ruta))
                return (ruta, null);

            // El directorio de ahora, el de la instantánea tomada justo tras la espera, sin ninguna otra en medio: es el que se
            // comprueba y contra el que se resuelve la ruta. Antes se comprobaba con un canal exec y se leía el directorio
            // después, y un ssh_set_cwd durante ese canal hacía comprobar uno y transferir en otro (medido).
            InstantaneaDirectorio instantanea = llamada.Sesion.TomarInstantaneaDirectorio();
            if (instantanea.Directorio is { } directorio)
            {
                // Relativa a un directorio que ya no existe: falla aquí, antes de registrar la transferencia ni mover nada.
                await ExigirDirectorioDeTrabajoAsync(llamada, instantanea, herramienta == HerramientaBajada ? null : herramienta, cancellationToken).ConfigureAwait(false);
                return (ResolverRutaRemota(ruta, directorio), instantanea);
            }

            // Sin ssh_set_cwd, relativa al directorio de partida de la conexión, como todo lo demás: la subida lo toma del shell,
            // que abre si aún no lo hay (la colocación va por él); la bajada, de un canal exec, sin abrir el shell (también en
            // solo lectura). Antes la bajada abría el shell y, en solo lectura, expandía '~/' con el $HOME de su canal. Después,
            // con el directorio ya medido, se comprueba que sigue existiendo, también antes de mover nada.
            string partida = herramienta == HerramientaBajada
                ? await DirectorioDeLasRelativasSinShellAsync(llamada, ruta, cancellationToken).ConfigureAwait(false)
                : await DirectorioDeLasRelativasAsync(llamada, ruta, herramienta, "La subida a", grupo, cancellationToken).ConfigureAwait(false);
            await ExigirDirectorioDeTrabajoAsync(llamada, instantanea, herramienta == HerramientaBajada ? null : herramienta, cancellationToken).ConfigureAwait(false);
            return (ResolverRutaRemota(ruta, partida), instantanea);
        }
    }
}
