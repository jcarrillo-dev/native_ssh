using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    public abstract partial class TransferenciaIntegracionTests
    {
        // ssh_disconnect a mitad de una transferencia con ruta relativa: el error da la ruta absoluta con que repetirla (tras el
        // ssh_disconnect la relativa sería otro archivo, en $HOME) y no remite a ssh_cancel, que ya no alcanza a la petición
        // terminada. Al subir, dice además que ssh_status no lista el temporal (su sesión se cerró).
        [Theory]
        [InlineData("subida")]
        [InlineData("bajada")]
        public async Task RutaRelativa_DisconnectEntreTrozos_ElErrorDaLaRutaAbsolutaConQueRepetirla(string direccion)
        {
            // Arrange
            byte[] datos = Aleatorio(4 * Trozo);
            if (direccion == "subida")
                _ = EnEnvio("rel.bin", datos);
            else
                await File.WriteAllBytesAsync(Remoto("rel.bin"), datos);
            HerramientasSsh h = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromHours(1));
            _ = (await h.FijarDirectorioAsync(Destino, Path.Combine(Directorio, "remoto"))).Directorio.Should().NotBeNull();
            string absoluta = Remoto(direccion == "subida" ? "rel_subido.bin" : "rel.bin");
            ResultadoComando r = direccion == "subida"
                ? await h.SubirArchivoAsync(Destino, "rel.bin", "rel_subido.bin", esperarSegundos: 0).ComoComando()
                : await h.BajarArchivoAsync(Destino, "rel.bin", "rel.bin", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == r.Id) is { Fase: "subiendo" or "bajando", Via: not null }, TimeSpan.FromSeconds(30));

            // Act
            _ = (await h.DesconectarAsync(Destino)).IsHecho.Should().BeTrue();
            await _gestor.BuscarPeticion(r.Id).Finalizacion.WaitAsync(TimeSpan.FromSeconds(60));
            ResultadoComando fin = await h.LeerSalidaAsync(r.Id, 0, 1).ComoComando();

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Error, fin.Salida);
            _ = fin.Salida.Should().Contain($"repite la llamada con la ruta '{absoluta}' para reanudar").And.NotContain("ssh_cancel").And.NotContain("misma llamada")
                .And.Contain($"La sesión con {Destino} se cerró (ssh_disconnect) durante la ");
            if (direccion == "subida")
                _ = fin.Salida.Should().Contain("ssh_status no lo lista");
        }
    }
}
