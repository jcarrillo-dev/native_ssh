using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    public abstract partial class TransferenciaIntegracionTests
    {
        // ssh_cancel y ssh_disconnect de una subida justo antes de colocarla: cancelada con su sesión ya cerrada, el temporal no
        // se borra (no se abre otra sesión ni se vuelve a conectar) y el error dice dónde queda y que ssh_status no lo lista. El
        // gancho espera a que la sesión salga del gestor y esté cerrada: sale un momento antes de cerrarse, y en ese hueco el
        // borrado aún se manda (es el otro texto, el de ColocacionInterrumpidaTests). No espera a que ssh_disconnect responda: este
        // espera a que la subida publique su final (hasta su tope) antes de liberar los secretos de la sesión, y con el gancho
        // esperando su respuesta la subida no podía acabar hasta pasado el tope, como una que acaba tras el cierre.
        [Fact]
        public async Task Subida_CanceladaConLaSesionCerradaAntesDeColocar_DiceQueElTemporalQuedaSinPrometerSshStatus()
        {
            // Arrange
            _ = EnEnvio("cortada.bin", Aleatorio(2 * Trozo));
            HerramientasSsh? h = null;
            Task<ResultadoAccion>? desconexion = null;
            h = new HerramientasSsh(_gestor, Opciones with { CanalesTransferencia = 1 })
            {
                AntesDeColocarSubidaPrueba = async () =>
                {
                    SesionShell sesion = _gestor.ListarSesiones().Single();
                    string id = h!.Estado().Transferencias!.Single().Id;
                    _ = _gestor.BuscarPeticion(id).SolicitarCancelacion();
                    desconexion = h.DesconectarAsync(Destino);
                    await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada && _gestor.ListarSesiones().Length == 0, EsperasPrueba.LimiteShell);
                }
            };

            // Act
            ResultadoComando r = await h.SubirArchivoAsync(Destino, "cortada.bin", Remoto("cortada.bin"), esperarSegundos: 0).ComoComando();
            ResultadoComando final = await EsperarFinAsync(h, r.Id).WaitAsync(TimeSpan.FromSeconds(90));
            _ = await desconexion!;

            // Assert
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado, final.Salida);
            _ = final.Salida.Should().Contain("ya se cerró y native_ssh no abre otra para borrarlo").And.Contain("ssh_status no lo lista").And.NotContain("ssh_status lo lista");
            _ = _gestor.ListarSesiones().Should().BeEmpty();
            _ = Directory.GetFiles(DirectorioParciales, "*.parcial").Should().ContainSingle("el temporal queda en el servidor");
            _ = File.Exists(Remoto("cortada.bin")).Should().BeFalse();
        }

        // La misma subida cancelada, pero la sesión se cierra (ssh_disconnect) cuando ya se comprobó que seguía abierta y justo
        // antes de mandar el borrado del temporal: el borrado no se hace por el cierre, y el error lo dice como si se hubiera visto
        // antes (ya se cerró, no se abre otra para borrarlo, ssh_status no lo lista). Antes decía «ssh_status lo lista».
        [Fact]
        public async Task Subida_CanceladaYLaSesionSeCierraAlBorrarElTemporal_DiceQueElTemporalQuedaSinPrometerSshStatus()
        {
            // Arrange
            _ = EnEnvio("cortada_al_borrar.bin", Aleatorio(2 * Trozo));
            HerramientasSsh? h = null;
            Task<ResultadoAccion>? desconexion = null;
            h = new HerramientasSsh(_gestor, Opciones with { CanalesTransferencia = 1 })
            {
                AntesDeColocarSubidaPrueba = () =>
                {
                    string id = h!.Estado().Transferencias!.Single().Id;
                    _ = _gestor.BuscarPeticion(id).SolicitarCancelacion();
                    return Task.CompletedTask;
                }
            };
            HerramientasSsh.AntesDeBorrarParcialPrueba.Value = async _ =>
            {
                SesionShell sesion = _gestor.ListarSesiones().Single();
                desconexion = h.DesconectarAsync(Destino);
                await EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada, EsperasPrueba.LimiteShell);
            };

            // Act
            ResultadoComando final;
            try
            {
                ResultadoComando r = await h.SubirArchivoAsync(Destino, "cortada_al_borrar.bin", Remoto("cortada_al_borrar.bin"), esperarSegundos: 0).ComoComando();
                final = await EsperarFinAsync(h, r.Id).WaitAsync(TimeSpan.FromSeconds(90));
            }
            finally
            {
                HerramientasSsh.AntesDeBorrarParcialPrueba.Value = null;
            }

            _ = await desconexion!;

            // Assert
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado, final.Salida);
            _ = final.Salida.Should().Contain("ya se cerró y native_ssh no abre otra para borrarlo").And.Contain("ssh_status no lo lista").And.NotContain("ssh_status lo lista");
            _ = Directory.GetFiles(DirectorioParciales, "*.parcial").Should().ContainSingle("el temporal queda en el servidor");
            _ = File.Exists(Remoto("cortada_al_borrar.bin")).Should().BeFalse();
        }
    }
}
