using FluentAssertions;
using System.Text;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Herramientas
{
    // targetContent acabado en salto de línea, con una de sus apariciones en la última línea del archivo o del rango.
    public sealed partial class HerramientasSshTests
    {
        private const string PrefijoContenido = "contenido_";

        // Un archivo del servidor falso con el contenido que diga la prueba: va en su nombre, en hexadecimal.
        private static string ArchivoCon(string contenido) => $"{PrefijoContenido}{Convert.ToHexString(Encoding.UTF8.GetBytes(contenido))}.txt";

        private static byte[]? ContenidoEnSuNombre(string comando)
        {
            int inicio = comando.IndexOf(PrefijoContenido, StringComparison.Ordinal);
            return inicio < 0 ? null : Convert.FromHexString(comando.AsSpan(inicio + PrefijoContenido.Length, comando.IndexOf(".txt", inicio, StringComparison.Ordinal) - inicio - PrefijoContenido.Length));
        }

        private const string DosSecciones = "[a]\nv=0\np=1\n[b]\nv=0\n";
        private const string DosSeccionesYMas = "[a]\nv=0\np=1\n[b]\nv=0\n# fin\n";
        private const string DosSeccionesCrlf = "[a]\r\nv=0\r\np=1\r\n[b]\r\nv=0\r\n";

        // La de la última línea también cuenta: sin allowMultiple es ambigua, como en 'ediciones'.
        [Theory]
        [InlineData(DosSecciones, "v=0\n", null, null, 2)]
        [InlineData(DosSeccionesCrlf, "v=0\n", null, null, 2)]
        [InlineData(DosSecciones, "v=0\n", 1, 5, 2)]
        [InlineData(DosSecciones, "v=0\n", 2, 99, 2)]
        [InlineData(DosSeccionesYMas, "v=0\n", 2, 5, 2)]
        [InlineData(DosSeccionesCrlf, "v=0\r\n", 2, 5, 2)]
        [InlineData("a\nb\nx\na\nb\n", "a\nb\n", null, null, 2)]
        [InlineData("a\n\nb\n\nc\n", "\n\n", 1, 4, 2)]
        [InlineData("a\nb\n", "\n", null, null, 2)]
        public async Task ReplaceFileContent_RepetidaEnLaUltimaLinea_SinAllowMultipleEsAmbiguaYNoEscribe(string contenido, string target, int? inicio, int? fin, int apariciones)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", ArchivoCon(contenido), target, "otra\n", inicio, fin))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith($"Se encontraron {apariciones} apariciones de 'targetContent'");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        // Con allowMultiple se cambian todas, también la de la última línea, y lo de fuera del rango queda igual.
        [Theory]
        [InlineData(DosSecciones, "v=0\n", "v=1\n", null, null, "[a]\nv=1\np=1\n[b]\nv=1\n", 2)]
        [InlineData(DosSeccionesCrlf, "v=0\n", "v=1\n", null, null, "[a]\r\nv=1\r\np=1\r\n[b]\r\nv=1\r\n", 2)]
        [InlineData(DosSeccionesYMas, "v=0\n", "", 1, 5, "[a]\np=1\n[b]\n# fin\n", 2)]
        [InlineData("D=1\nA=2\nD=1\n", "D=1\n", "", null, null, "A=2\n", 2)]
        [InlineData("v=0\nv=0\nv=0\n", "v=0\n", "", 1, 2, "v=0\n", 2)]
        [InlineData("a\n\nb\n\nc\n", "\n\n", "\n", 1, 4, "a\nb\nc\n", 2)]
        [InlineData("a\nb\n", "\n", ";", null, null, "a;b;", 2)]
        public async Task ReplaceFileContent_RepetidaEnLaUltimaLinea_ConAllowMultipleLasCambiaTodas(string contenido, string target, string nuevo, int? inicio, int? fin, string esperado, int reemplazos)
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", ArchivoCon(contenido), target, nuevo, inicio, fin, allowMultiple: true);

            // Assert
            _ = PayloadUltimaEscritura().Should().Be(esperado);
            _ = resultado.Reemplazos.Should().Be(reemplazos);
        }

        // Lo que ya iba bien: una sola, en la última línea o fuera de ella, y el salto suelto en un rango, que es el de entre sus
        // líneas (el de la última la une con la siguiente, que está fuera: solo si el rango es de una línea).
        [Theory]
        [InlineData("[a]\nv=0\np=1\n[b]\nv=0", "v=0\n", "v=1\n", null, null, "[a]\nv=1\np=1\n[b]\nv=0", 1)]
        [InlineData(DosSecciones, "v=0\n", "v=1\n", 5, 5, "[a]\nv=0\np=1\n[b]\nv=1\n", 1)]
        [InlineData(DosSecciones, "v=0\n", "v=1\n", 1, 4, "[a]\nv=1\np=1\n[b]\nv=0\n", 1)]
        [InlineData(DosSecciones, "[b]\nv=0\n", "[b]\nv=1\n", null, null, "[a]\nv=0\np=1\n[b]\nv=1\n", 1)]
        [InlineData("a\nb\nc\nd\n", "\n", " ", 1, 3, "a b c\nd\n", 2)]
        [InlineData("a\r\nb\r\nc\r\nd\r\n", "\n", " ", 1, 3, "a b c\r\nd\r\n", 2)]
        [InlineData("a\nb\nc\nd\n", "\n", " ", 2, 2, "a\nb c\nd\n", 1)]
        public async Task ReplaceFileContent_UnaSolaEnLaUltimaLineaOUnSaltoSueltoEnUnRango_SigueIgual(string contenido, string target, string nuevo, int? inicio, int? fin, string esperado, int reemplazos)
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", ArchivoCon(contenido), target, nuevo, inicio, fin, allowMultiple: reemplazos > 1);

            // Assert
            _ = PayloadUltimaEscritura().Should().Be(esperado);
            _ = resultado.Reemplazos.Should().Be(reemplazos);
        }

        // Las dos formas de pedirlo cuentan lo mismo en todo el archivo.
        [Theory]
        [InlineData(DosSecciones, "v=0\n")]
        [InlineData(DosSeccionesCrlf, "v=0\n")]
        [InlineData("a\nb\n", "\n")]
        [InlineData("a\n\n\nb\n\n", "\n\n")]
        public async Task ReplaceFileContent_EnTodoElArchivo_CuentaLoMismoQueEnEdiciones(string contenido, string target)
        {
            // Act
            ResultadoEscritura simple = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", ArchivoCon(contenido), target, "x", allowMultiple: true);
            string escritoSimple = PayloadUltimaEscritura();
            ResultadoEscritura ediciones = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", ArchivoCon(contenido), ediciones: [new EdicionTexto(target, "x", AllowMultiple: true)]);

            // Assert
            _ = escritoSimple.Should().Be(PayloadUltimaEscritura());
            _ = simple.Reemplazos.Should().Be(ediciones.Reemplazos);
        }
    }
}
