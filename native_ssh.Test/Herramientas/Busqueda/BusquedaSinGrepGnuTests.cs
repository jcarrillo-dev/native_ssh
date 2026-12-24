using System.Diagnostics;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Busqueda
{
    // El recorrido sin grep de GNU con un archivo pedido, con bash real y un grep sustituido; y qué patrones se buscan en bytes.
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class BusquedaSinGrepGnuTests
    {
        // Da 'ok' a la comprobación del patrón (lee de la entrada, sin archivo) y falla al buscar en el archivo.
        private const string GrepRoto = "#!/bin/bash\ncase \" $* \" in\n  *' -- '*) echo 'grep: se rompió' >&2; exit 3 ;;\nesac\nexit 0\n";

        private const string GrepSinCoincidencias = "#!/bin/bash\ncase \" $* \" in\n  *' -- '*) exit 1 ;;\nesac\nexit 0\n";

        private static (int Codigo, string Salida, string Errores) Buscar(string grep, bool isContar, int contexto)
        {
            string directorio = Directory.CreateTempSubdirectory("ns_grep_").FullName;
            try
            {
                string bin = Path.Combine(directorio, "bin");
                _ = Directory.CreateDirectory(bin);
                string falso = Path.Combine(bin, "grep");
                File.WriteAllText(falso, grep);
                ArchivoEjecutable.Reinstalar(falso, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                string archivo = Path.Combine(directorio, "f.txt");
                File.WriteAllText(archivo, "valor\n");
                string comando = HerramientasSsh.ConstruirComandoBusqueda("0123456789abcdef0123456789abcdef", "valor", archivo, null, 50, contexto: contexto, isContar: isContar, motorGuardado: "busybox");
                ProcessStartInfo inicio = new("/usr/bin/bash", ["-c", comando]) { RedirectStandardOutput = true, RedirectStandardError = true };
                inicio.Environment["PATH"] = $"{bin}:/usr/bin:/bin";
                using Process proceso = Process.Start(inicio)!;
                Task<string> errores = proceso.StandardError.ReadToEndAsync();
                string salida = proceso.StandardOutput.ReadToEnd();
                proceso.WaitForExit();
                return (proceso.ExitCode, salida, errores.Result);
            }
            finally
            {
                Directory.Delete(directorio, recursive: true);
            }
        }

        // Un grep roto no es «sin coincidencias»: da error, como en un directorio.
        [Theory]
        [InlineData(false, 0)]
        [InlineData(false, 2)]
        [InlineData(true, 0)]
        public void ArchivoPedido_GrepRoto_EsUnError(bool isContar, int contexto)
        {
            // Act
            (int codigo, _, string errores) = Buscar(GrepRoto, isContar, contexto);

            // Assert
            _ = codigo.Should().Be(3);
            _ = errores.Should().Contain("se rompió");
        }

        [Theory]
        [InlineData(false, 0)]
        [InlineData(false, 2)]
        [InlineData(true, 0)]
        public void ArchivoPedido_SinCoincidencias_SigueSiendoCeroSinErrores(bool isContar, int contexto)
        {
            // Act
            (int codigo, _, string errores) = Buscar(GrepSinCoincidencias, isContar, contexto);

            // Assert
            _ = (codigo, errores).Should().Be((0, string.Empty));
        }

        [Theory]
        [InlineData("fin", true)]
        [InlineData("ERROR|WARN", true)]
        [InlineData("^inicio.*", false)]
        [InlineData("^inicio$", true)]
        [InlineData("a+b", true)]
        [InlineData("ñ", true)]
        [InlineData("ñ|ü", true)]
        [InlineData("ñ+", false)]
        [InlineData("ñ?", false)]
        [InlineData("ñ*", false)]
        [InlineData("ñ{2}", false)]
        [InlineData("a.o", false)]
        [InlineData("a[bc]", false)]
        [InlineData(@"\w+", false)]
        public void PatronesQueNoDependenDeLaCodificacion(string patron, bool esperado) =>
            _ = HerramientasSsh.IsPatronIgualEnBytes(patron).Should().Be(esperado);

        [Fact]
        public void Motor_SoloElLiteralSeBuscaEnBytes()
        {
            // Act
            string literal = HerramientasSsh.ConstruirComandoBusqueda("0123456789abcdef0123456789abcdef", "fin", "/srv", null, 50, motorGuardado: "busybox");
            string conPunto = HerramientasSsh.ConstruirComandoBusqueda("0123456789abcdef0123456789abcdef", "f.n", "/srv", null, 50, motorGuardado: "busybox");

            // Assert
            _ = literal.Should().Contain("export LC_ALL=C");
            _ = conPunto.Should().NotContain("export LC_ALL=C");
        }
    }
}
