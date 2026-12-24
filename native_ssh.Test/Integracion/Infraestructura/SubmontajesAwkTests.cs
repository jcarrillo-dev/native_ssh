using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // El filtro de los submontajes del home real que confinar.sh pone de solo lectura (pruebas/submontajes.awk), frente a un
    // mountinfo de texto escrito aquí (nunca el del anfitrión): el núcleo escribe en el campo 5 un espacio como \040, un
    // tabulador como \011, un salto de línea como \012 y una barra invertida como \134. Sin deshacerlos, un submontaje con un
    // espacio no se volvía a montar de solo lectura (mount recibía \040 tal cual) y, con un espacio en el home, no se
    // encontraba ninguno. El home va por el entorno (H), no con -v, que deshace los escapes de C de su valor.
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class SubmontajesAwkTests
    {
        [Theory]
        [InlineData("/home/ana", "/home/ana|/home/ana/datos\\040escribibles|/home/anabel/x", "/home/ana/datos escribibles")]
        [InlineData("/home/ana espacio", "/home/ana\\040espacio|/home/ana\\040espacio/sub", "/home/ana espacio/sub")]
        [InlineData("/home/ana", "/home/ana/a\\011b", "/home/ana/a\tb")]
        [InlineData("/home/ana", "/home/ana/a\\134b", "/home/ana/a\\b")]
        [InlineData("/home/a\\b", "/home/a\\134b/sub", "/home/a\\b/sub")]
        [InlineData("/home/ana", "/srv/a\\012b|/home/ana/c", "/home/ana/c")]
        [InlineData("/home/ana", "/home/ana|/home/anabel|/", "")]
        public void Submontajes_ConLosEscapesDeshechos(string home, string puntos, string esperado)
        {
            // Act
            (int codigo, string salida, string errores) = Filtrar(home, puntos.Split('|'));

            // Assert
            _ = codigo.Should().Be(0, errores);
            _ = salida.Should().Be(esperado.Length == 0 ? string.Empty : esperado + "\n");
        }

        // Un submontaje del home con un salto de línea no cabe en una salida por líneas: falla y lo dice, en vez de dejarlo
        // escribible.
        [Fact]
        public void SubmontajeConUnSaltoDeLinea_FallaYLoDice()
        {
            // Act
            (int codigo, string _, string errores) = Filtrar("/home/ana", ["/home/ana/a\\012b"]);

            // Assert
            _ = codigo.Should().NotBe(0);
            _ = errores.Should().Contain("salto de línea").And.Contain("/home/ana/a\\012b");
        }

        // awk -f pruebas/submontajes.awk con H=<home>/ (como confinar.sh, con LC_ALL=C) sobre un mountinfo con esos puntos de
        // montaje en su campo 5.
        private static (int Codigo, string Salida, string Errores) Filtrar(string home, string[] puntos)
        {
            string archivo = Path.Combine(Path.GetTempPath(), $"ns_mountinfo_{Guid.NewGuid():N}");
            StringBuilder mountinfo = new();
            for (int i = 0; i < puntos.Length; i++)
                _ = mountinfo.Append(System.Globalization.CultureInfo.InvariantCulture, $"{30 + i} 1 0:{40 + i} / {puntos[i]} rw,relatime shared:{i} - tmpfs tmpfs rw\n");
            File.WriteAllText(archivo, mountinfo.ToString());
            try
            {
                ProcessStartInfo inicio = new("awk", ["-f", Path.Combine(SshdLocal.BuscarDirectorioPruebas(), "submontajes.awk"), archivo]) { RedirectStandardOutput = true, RedirectStandardError = true };
                inicio.Environment["H"] = home + "/";
                inicio.Environment["LC_ALL"] = "C";
                using Process proceso = Process.Start(inicio)!;
                Task<string> errores = proceso.StandardError.ReadToEndAsync();
                string salida = proceso.StandardOutput.ReadToEnd();
                proceso.WaitForExit();
                return (proceso.ExitCode, salida, errores.Result);
            }
            finally
            {
                File.Delete(archivo);
            }
        }
    }
}
