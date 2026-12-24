using System.Security.Cryptography;
using System.Text;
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
        // ssh_upload_file y ssh_download_file copian el contenido tal cual: un secreto de ssh_input (secreto=true) de la sesión
        // dentro del archivo (un .env) llega intacto al servidor y de vuelta a la bandeja, porque taparlo lo corrompería; el
        // contenido no vuelve en la respuesta, que da su sha256 (comprobado contra el del servidor) sin el secreto.
        [Fact]
        public async Task ConUnSecretoEnLaSesion_SubidaYBajada_CopianElContenidoSinTapar()
        {
            // Arrange
            const string Secreto = "EnvSinTapar-4Qm8Zr";
            byte[] datos = Encoding.UTF8.GetBytes($"USUARIO=app\nCLAVE={Secreto}\nOTRA=valor\n");
            string sha256 = Convert.ToHexStringLower(SHA256.HashData(datos));
            _ = EnEnvio("app.env", datos);
            HerramientasSsh h = Herramientas();
            ResultadoComando lectura = await h.EjecutarAsync(Destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act: por el filtro de las llamadas, como el binario.
            ResultadoComando subida = await PorElFiltroAsync(token => h.SubirArchivoAsync(Destino, "app.env", Remoto("app.env"), sudo: false, timeoutSegundos: 600, esperarSegundos: 120, cancellationToken: token));
            ResultadoComando bajada = await PorElFiltroAsync(token => h.BajarArchivoAsync(Destino, Remoto("app.env"), "app.env", timeoutSegundos: 600, esperarSegundos: 120, cancellationToken: token));

            // Assert
            _ = subida.Estado.Should().Be(EstadoPeticionEnum.Completado, subida.Salida);
            _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, bajada.Salida);
            _ = (await File.ReadAllBytesAsync(Remoto("app.env"))).Should().Equal(datos, "en el servidor, el contenido tal cual, con el secreto");
            _ = (await File.ReadAllBytesAsync(Path.Combine(Recepcion, "app.env"))).Should().Equal(datos, "en la bandeja, el contenido tal cual, con el secreto");
            foreach (ResultadoComando r in new[] { subida, bajada })
                _ = (r.Salida + r.Aviso).Should().Contain(sha256, "la respuesta da el sha256 del archivo").And.NotContain(Secreto).And.NotContain("[native_ssh: secreto oculto]", "no cita nada del contenido");

            async Task<ResultadoComando> PorElFiltroAsync(Func<CancellationToken, Task<CallToolResult>> llamada)
            {
                ResultadoComando r = ResultadoDosBloques.Decodificar(await FiltroTapado.Filtro(async (_, token) => await llamada(token))(null!, CancellationToken.None));
                return r.Estado.IsFinal() ? r : await EsperarFinAsync(h, r.Id);
            }
        }
    }
}
