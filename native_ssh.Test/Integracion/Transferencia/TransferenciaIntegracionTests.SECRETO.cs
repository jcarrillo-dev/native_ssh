using System.Linq;
using System.Text.Json;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Transferencia
{
    public abstract partial class TransferenciaIntegracionTests
    {
        // ssh_disconnect corta una bajada de una sesión en la que se envió un secreto con ssh_input: ssh_output de la bajada,
        // por el filtro de las llamadas como en el binario, da su control y el error con la ruta para reanudar (antes, los dos
        // bloques enteros salían como la marca del secreto durante los 30 min que se conserva la petición).
        [Fact]
        public async Task ConUnSecretoEnLaSesion_DisconnectCortaLaBajada_SshOutputDaLaRutaParaReanudar()
        {
            // Arrange
            await File.WriteAllBytesAsync(Remoto("secreto.bin"), Aleatorio(4 * Trozo));
            HerramientasSsh h = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromHours(1));
            ResultadoComando lectura = await h.EjecutarAsync(Destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, "Transferencia-5c1d", esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("secreto.bin"), "secreto.bin", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == r.Id) is { Fase: "bajando", Via: not null }, TimeSpan.FromSeconds(30));
            _ = (await h.DesconectarAsync(Destino)).IsHecho.Should().BeTrue();
            await _gestor.BuscarPeticion(r.Id).Finalizacion.WaitAsync(TimeSpan.FromSeconds(60));

            // Act
            CallToolResult respuesta = await FiltroTapado.Filtro(async (_, token) => await h.LeerSalidaAsync(r.Id, 0, 1, token))(null!, CancellationToken.None);

            // Assert
            ResultadoComando fin = ResultadoDosBloques.Decodificar(respuesta);
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Error, fin.Salida);
            _ = fin.Salida.Should().Contain($"repite la llamada con la ruta '{Remoto("secreto.bin")}' para reanudar").And.NotContain("[native_ssh: secreto oculto]");
        }

        // El resultado de una transferencia lleva lo que dio el servidor (aquí, el sha256 que calculó del archivo): un secreto
        // de la sesión que aparezca en él (aquí, uno que coincide con un trozo de ese sha256) se tapa al escribirse el
        // resultado, así que ssh_output lo da tapado también tras ssh_disconnect, con su control.
        [Fact]
        public async Task ConUnSecretoEnLaSesion_ElResultadoDeLaTransferenciaSigueTapadoTrasDisconnect()
        {
            // Arrange
            byte[] datos = Aleatorio(Trozo);
            await File.WriteAllBytesAsync(Remoto("hash.bin"), datos);
            string secreto = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(datos))[8..24];
            HerramientasSsh h = Herramientas();
            ResultadoComando lectura = await h.EjecutarAsync(Destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("hash.bin"), "hash.bin", esperarSegundos: 60).ComoComando();
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = (await h.DesconectarAsync(Destino)).IsHecho.Should().BeTrue();

            // Act
            CallToolResult respuesta = await FiltroTapado.Filtro(async (_, token) => await h.LeerSalidaAsync(r.Id, 0, cancellationToken: token))(null!, CancellationToken.None);

            // Assert
            ResultadoComando fin = ResultadoDosBloques.Decodificar(respuesta);
            _ = fin.Salida.Should().NotContain(secreto).And.Contain("[native_ssh: secreto oculto]");
        }

        // ssh_status da de una transferencia su resultado, que lleva lo que dio el servidor (aquí, el sha256 que calculó del
        // archivo) y se conserva como la petición, también tras ssh_disconnect, cuando la sesión cerrada ya no se tapa en la
        // respuesta: un secreto de la sesión que aparezca en él no sale.
        [Fact]
        public async Task ConUnSecretoEnLaSesion_SshStatusTrasDisconnect_DaLaTransferenciaTapada()
        {
            // Arrange
            byte[] datos = Aleatorio(Trozo);
            await File.WriteAllBytesAsync(Remoto("estado.bin"), datos);
            string secreto = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(datos))[8..24];
            HerramientasSsh h = Herramientas();
            ResultadoComando lectura = await h.EjecutarAsync(Destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            ResultadoComando r = await h.BajarArchivoAsync(Destino, Remoto("estado.bin"), "estado.bin", esperarSegundos: 60).ComoComando();
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = (await h.DesconectarAsync(Destino)).IsHecho.Should().BeTrue();

            // Act
            CallToolResult respuesta = await FiltroTapado.Filtro((_, token) => ValueTask.FromResult(new CallToolResult { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(h.Estado(cancellationToken: token), ContextoJsonNativeSsh.OpcionesHerramientas) }] }))(null!, CancellationToken.None);

            // Assert
            string texto = respuesta.Content.OfType<TextContentBlock>().First().Text;
            _ = texto.Should().Contain(r.Id).And.NotContain(secreto);
            _ = respuesta.Content.OfType<TextContentBlock>().Last().Text.Should().Be($"[{FiltroPrueba.AvisoMarca}]", "la respuesta enseña la marca");
            ResumenTransferencia transferencia = h.Estado().Transferencias!.Single(t => t.Id == r.Id);
            _ = transferencia.Resultado.Should().Contain("[native_ssh: secreto oculto]", "el resultado cita el sha256 del servidor");
        }
    }
}
