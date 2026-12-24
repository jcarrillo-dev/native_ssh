using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Un archivo con líneas CRLF y LF, con un cambio puntual en la zona CRLF y otro en la LF: sin 'saltos', error y el archivo
    // intacto; con saltos='crlf', el archivo entero pasa a CRLF y se aplican las dos ediciones, en una escritura. En la
    // aceptación, un modelo reescribió un archivo así sin ningún '\r' tras el rechazo de entonces. Va en esta clase porque es
    // la de las otras distribuciones (Debian, Alpine con busybox, CentOS y UBI), no solo la de sudo; la segunda prueba lo
    // repite con sudo real sobre un archivo de root.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Reemplazar_ArchivoConSaltosMixtos_ErrorSinSaltosYConversionConSaltos(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string archivo = $"{entorno.DirectorioUsuario}/mixto.ini";
            _ = entorno.Servidor.ComoUsuario("printf '[win]\\r\\nclave=1\\r\\n[unix]\\nvalor=a\\n' > \"$1\"", archivo);
            string shaOriginal = Sha256Remoto(entorno, archivo);
            EdicionTexto[] ediciones = [new EdicionTexto("clave=1", "clave=2"), new EdicionTexto("valor=a\n", "valor=b\nnuevo=si\n")];

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync(entorno.Destino, archivo, ediciones: ediciones))
                .Should().ThrowAsync<NativeSshException>()).Which;
            string shaTrasError = Sha256Remoto(entorno, archivo);
            ResultadoEscritura resultado = await herramientas.ReemplazarContenidoArchivoAsync(entorno.Destino, archivo, ediciones: ediciones, saltos: "crlf");
            salida.WriteLine(resultado.Mensaje);

            // Assert
            string esperado = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("[win]\r\nclave=2\r\n[unix]\r\nvalor=b\r\nnuevo=si\r\n")));
            _ = error.Message.Should().Contain("(2 CRLF y 2 LF)").And.Contain("CRLF en 2 líneas (1-2)").And.Contain("LF en 2 líneas (3-4)").And.Contain("No se ha escrito nada.");
            _ = shaTrasError.Should().Be(shaOriginal);
            _ = Sha256Remoto(entorno, archivo).Should().Be(esperado);
            _ = resultado.Mensaje.Should().Contain("(2 ediciones, 2 reemplazo(s) realizado(s); salto de línea: CRLF, 2 saltos LF convertidos a CRLF)");
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task ReemplazarConSudo_ArchivoDeRootConSaltosMixtos_ErrorSinSaltosYConversionConSaltos(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            await entorno.AutenticarSudoAsync(herramientas);
            string archivo = $"{entorno.DirectorioRoot}/mixto.ini";
            _ = entorno.Root("printf '[win]\\r\\nclave=1\\r\\n[unix]\\nvalor=a\\n' > \"$1\" && chown root:adm \"$1\" && chmod 0640 \"$1\"", archivo);
            string shaOriginal = Sha256Remoto(entorno, archivo);
            EdicionTexto[] ediciones = [new EdicionTexto("clave=1", "clave=2"), new EdicionTexto("valor=a\n", "valor=b\nnuevo=si\n")];

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync(entorno.Destino, archivo, sudo: true, ediciones: ediciones))
                .Should().ThrowAsync<NativeSshException>()).Which;
            string shaTrasError = Sha256Remoto(entorno, archivo);
            ResultadoEscritura resultado = await herramientas.ReemplazarContenidoArchivoAsync(entorno.Destino, archivo, sudo: true, ediciones: ediciones, saltos: "crlf");
            salida.WriteLine(resultado.Mensaje);

            // Assert
            string esperado = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("[win]\r\nclave=2\r\n[unix]\r\nvalor=b\r\nnuevo=si\r\n")));
            _ = error.Message.Should().Contain("(2 CRLF y 2 LF)").And.Contain("No se ha escrito nada.");
            _ = shaTrasError.Should().Be(shaOriginal);
            _ = Sha256Remoto(entorno, archivo).Should().Be(esperado);
            string atributos = Atributos(entorno, archivo);
            _ = atributos[..atributos.LastIndexOf(' ')].Should().Be("root:adm 640");
            _ = resultado.Mensaje.Should().Contain("salto de línea: CRLF, 2 saltos LF convertidos a CRLF)");
        }

        // El mismo archivo, con un cambio en la zona CRLF y otro en la LF sin saltos en los textos: se edita sin 'saltos' y
        // cada salto queda igual (sha256 esperado), con el sed, base64 y sha256sum (o cksum) de cada distribución.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Reemplazar_ArchivoConSaltosMixtos_SinSaltosEnLosTextos_ConservaCadaSalto(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string archivo = $"{entorno.DirectorioUsuario}/mixto_f2.ini";
            _ = entorno.Servidor.ComoUsuario("printf '[win]\\r\\nclave=1\\r\\n[unix]\\nvalor=a\\n' > \"$1\"", archivo);

            // Act
            ResultadoEscritura resultado = await herramientas.ReemplazarContenidoArchivoAsync(entorno.Destino, archivo, ediciones: [new EdicionTexto("clave=1", "clave=2"), new EdicionTexto("valor=a", "valor=b")]);
            salida.WriteLine(resultado.Mensaje);

            // Assert
            string esperado = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("[win]\r\nclave=2\r\n[unix]\nvalor=b\n")));
            _ = Sha256Remoto(entorno, archivo).Should().Be(esperado);
            _ = resultado.Mensaje.Should().Contain("(2 ediciones, 2 reemplazo(s) realizado(s); salto de línea: sin cambios (el archivo mezcla CRLF y LF");
        }

        private static string Sha256Remoto(Entorno entorno, string archivo) => entorno.Root("sha256sum \"$1\"", archivo).Split(' ')[0];
    }
}
