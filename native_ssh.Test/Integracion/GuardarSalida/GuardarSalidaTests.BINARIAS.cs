using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    public sealed partial class GuardarSalidaTests
    {
        // Buscar en el directorio del shell: la salida con un byte NUL no aparece (el motor la toma por binaria) y la respuesta
        // dice cuál se omitió (antes solo avisaba de que podía pasar, sin decir cuál); buscando por la ruta del .out
        // binario, el motor dice que casa, también con contexto y una línea delante de la coincidencia (con rg, no decía nada).
        [Fact]
        public async Task BuscarEnElDirectorio_UnaSalidaBinariaSeOmiteYLaRespuestaDiceCual()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando binaria = await GuardarAsync(h, "printf 'antes\\nclave\\0binaria\\n'");
            ResultadoComando texto = await GuardarAsync(h, "echo clave texto");
            string directorio = Path.GetDirectoryName(texto.Archivo!)!;

            // Act
            string enDirectorio = await h.BuscarAsync(Destino, "clave", directorio);
            string enArchivo = await h.BuscarAsync(Destino, "clave", binaria.Archivo!);
            string conContexto = await h.BuscarAsync(Destino, "clave", binaria.Archivo!, contexto: 1);

            // Assert
            _ = enDirectorio.Should().Contain(Path.GetFileName(texto.Archivo!) + ":1:clave texto")
                .And.Contain($"[1 archivo casa con el patrón y pueden faltarle líneas: {directorio}/{Path.GetFileName(binaria.Archivo!)}. Es binario (lleva un byte NUL");
            _ = enDirectorio.Split('\n')[^1].Should().StartWith("[motor: ");
            _ = enArchivo.Should().Contain("binary file matches").And.NotContain("pueden faltarle");
            _ = conContexto.Should().Be(enArchivo);
        }
    }
}
