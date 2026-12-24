using System.Diagnostics;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas
{
    // Lo que el guion de ssh_search pide a los motores (solo se compila para Linux). Se ejecuta con bash el que mandó la herramienta, con
    // programas que apuntan lo que reciben: qué motor elige, qué patrón, ruta y filtros le llegan y con qué topes. No miran cómo está
    // escrito, así que no se rompen cuando cambia de forma.
    public sealed partial class HerramientasSshTests
    {
        private const string FinDeLlamada = "\u0001";

        // Los servidores: con rg (y grep), con el grep de GNU con PCRE y sin él, y con el de busybox.
        private static readonly string[] Servidores = ["rg", "grep -P", "grep -E", "busybox"];

        public static TheoryData<string, int, bool> ServidoresYModos
        {
            get
            {
                TheoryData<string, int, bool> casos = [];
                foreach (string servidor in Servidores)
                {
                    casos.Add(servidor, 0, false);
                    casos.Add(servidor, 2, false);
                    casos.Add(servidor, 0, true);
                }

                return casos;
            }
        }

        // Un separador de línea dentro del patrón, la ruta y la extensión; o los tres, solo blancos.
        public static TheoryData<string, string, string, string> ValoresLiterales
        {
            get
            {
                TheoryData<string, string, string, string> casos = [];
                foreach (string servidor in Servidores)
                {
                    foreach (string separador in (string[])["\r", "\r\n", "\f", "\t", "\u0085", "\u2028", "\u2029"])
                        casos.Add(servidor, $"p{separador}q", $"x{separador}y", $"t{separador}xt");
                    casos.Add(servidor, "  ", " ", " ");
                }

                return casos;
            }
        }

        // Ejecuta el último guion de búsqueda que mandó la herramienta en un directorio con lo que deja 'preparar'. Cada llamada a rg, a un
        // grep, a find o a head: el programa y sus argumentos.
        [SupportedOSPlatform("linux")]
        private (int Codigo, string Salida, string Errores, string[][] Llamadas) EjecutarUltimaBusqueda(string servidor, Action<string> preparar)
        {
            string raiz = Directory.CreateTempSubdirectory("ns_llamadas_").FullName;
            string datos = Directory.CreateDirectory(Path.Combine(raiz, "datos")).FullName;
            string bin = Directory.CreateDirectory(Path.Combine(raiz, "bin")).FullName;
            string registro = Directory.CreateDirectory(Path.Combine(raiz, "llamadas")).FullName;
            try
            {
                foreach (string programa in (string[])["bash", "cat", "timeout"])
                    _ = File.CreateSymbolicLink(Path.Combine(bin, programa), $"/usr/bin/{programa}");

                // Los grep que no son el de GNU con PCRE rechazan lo que no conocen: así los distingue el guion.
                string rechazar = servidor switch
                {
                    "grep -E" => "for a do case $a in -e) break ;; -P|-qP) exit 2 ;; esac; done",
                    "busybox" => "for a do case $a in -e|--) break ;; --*|-*[IP]*) echo 'grep: unrecognized option' >&2; exit 2 ;; esac; done",
                    _ => string.Empty
                };
                string[] programas = servidor == "rg" ? ["grep", "find", "head", "rg"] : ["grep", "find", "head"];
                foreach (string programa in programas)
                {
                    string cuerpo = programa switch
                    {
                        "rg" => "exit 1",
                        "grep" => $"{rechazar}\nexec /usr/bin/grep \"$@\"",
                        _ => $"exec /usr/bin/{programa} \"$@\""
                    };
                    string ruta = Path.Combine(bin, programa);
                    // Un archivo por llamada: los programas de una tubería corren a la vez, y bash escribe un registro con un salto de línea
                    // (el find de busybox lleva uno en sus argumentos) en dos trozos.
                    File.WriteAllText(ruta, $"#!/usr/bin/bash\nprintf '%s\\0' {programa} \"$@\" $'\\001' >> '{registro}'/$$\n{cuerpo}\n");
                    ArchivoEjecutable.Reinstalar(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }

                preparar(datos);
                // El guion entra en el directorio de la sesión, que en la conexión falsa es /home/ana.
                string guion = UltimaBusqueda().Replace("/home/ana", datos, StringComparison.Ordinal);
                ProcessStartInfo inicio = new("/usr/bin/timeout", ["-k", "2", "60", "/usr/bin/bash", "-c", guion]) { RedirectStandardOutput = true, RedirectStandardError = true };
                inicio.Environment["PATH"] = bin;
                using Process proceso = Process.Start(inicio)!;
                Task<string> errores = proceso.StandardError.ReadToEndAsync();
                string salida = proceso.StandardOutput.ReadToEnd();
                proceso.WaitForExit();
                string[][] llamadas = [.. Directory.EnumerateFiles(registro).SelectMany(archivo => File.ReadAllText(archivo).Split($"{FinDeLlamada}\0", StringSplitOptions.RemoveEmptyEntries)).Select(llamada => llamada.Split('\0')[..^1])];
                return (proceso.ExitCode, salida, errores.Result, llamadas);
            }
            finally
            {
                foreach (string entrada in Directory.EnumerateFileSystemEntries(datos))
                    File.SetUnixFileMode(entrada, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Directory.Delete(raiz, recursive: true);
            }
        }

        // Las llamadas a los motores que buscan: las que llevan una ruta. No las que solo miran qué motor hay o si el patrón es válido.
        private static string[][] Busquedas(string[][] llamadas) => [.. llamadas.Where(llamada => llamada[0] is "rg" or "grep" && llamada.Contains("--"))];

        // Los valores que da a una opción cada llamada que la lleva, sin repetir.
        private static string Valores(string[][] llamadas, string opcion) =>
            string.Join(',', llamadas.Where(llamada => llamada.Contains(opcion)).Select(llamada => llamada[Array.IndexOf(llamada, opcion) + 1]).Distinct().Order(StringComparer.Ordinal));

        // Sin poder leer lo pedido, un «sin coincidencias» engañaría: es un error, y no se llega a buscar ni a mirar qué motor hay.
        [Theory]
        [InlineData(true, UnixFileMode.UserWrite | UnixFileMode.UserExecute)]
        [InlineData(true, UnixFileMode.UserRead | UnixFileMode.UserWrite)]
        [InlineData(false, UnixFileMode.UserWrite)]
        [SupportedOSPlatform("linux")]
        [Trait("Categoria", "SoloLinux")]
        public async Task Search_CompruebaQueLaRutaPedidaSeLeeAntesDeBuscar(bool isDirectorio, UnixFileMode modo)
        {
            // Act
            _ = await _herramientas.BuscarAsync("servidor", "patron", "src");
            (int codigo, string salida, string errores, string[][] llamadas) = EjecutarUltimaBusqueda("rg", datos =>
            {
                string src = Path.Combine(datos, "src");
                if (isDirectorio)
                    _ = Directory.CreateDirectory(src);
                else
                    File.WriteAllText(src, "patron\n");
                File.SetUnixFileMode(src, modo);
            });

            // Assert
            _ = (codigo, salida, errores).Should().Be((1, string.Empty, "Error: sin permiso de lectura en la ruta de búsqueda: src\n"));
            _ = llamadas.Should().BeEmpty();
        }

        [Theory]
        [InlineData("rg", "rg")]
        [InlineData("grep -P", "grep -P")]
        [InlineData("grep -E", "grep -E")]
        [InlineData("busybox", "grep -E")]
        [SupportedOSPlatform("linux")]
        [Trait("Categoria", "SoloLinux")]
        public async Task Search_EligeRgLuegoGrepPYComoUltimoRecursoGrepE(string servidor, string anunciado)
        {
            // Act
            _ = await _herramientas.BuscarAsync("servidor", "patron", extension: "py", maxResultados: 7);
            (_, string salida, string errores, string[][] llamadas) = EjecutarUltimaBusqueda(servidor, datos =>
            {
                foreach (string ruta in (string[])["a.py", "a.txt", "node_modules/b.py", ".git/c.py"])
                {
                    _ = Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(datos, ruta))!);
                    File.WriteAllText(Path.Combine(datos, ruta), "patron\n");
                }
            });

            // Assert
            _ = errores.Should().BeEmpty();
            _ = salida.Should().MatchRegex($"^__NS_MOTOR_[0-9a-f]{{32}}:{anunciado}\n");
            string[][] busquedas = Busquedas(llamadas);
            _ = busquedas.Should().NotBeEmpty();
            if (servidor == "rg")
            {
                _ = busquedas.Should().OnlyContain(b => b[0] == "rg" && b[1] == "--no-config" && b.Contains("*.py") && b.Any(a => a.StartsWith("!{.git,node_modules,", StringComparison.Ordinal)));
                return;
            }

            _ = busquedas.Should().OnlyContain(b => b[0] == "grep" && b.Contains(servidor == "grep -P" ? "-P" : "-E"));
            _ = salida.Replace('\0', ':').Should().Contain("a.py:1:patron\n").And.NotContain("a.txt").And.NotContain("b.py").And.NotContain("c.py");
        }

        // Un patrón que empieza por un guion no es una opción del motor: va siempre detrás de -e, y se encuentra.
        [Theory]
        [MemberData(nameof(ServidoresYModos))]
        [SupportedOSPlatform("linux")]
        [Trait("Categoria", "SoloLinux")]
        public async Task Search_PatronConGuion_UsaFlagEParaProtegerPatron(string servidor, int contexto, bool isContar)
        {
            // Act
            string resultado = await _herramientas.BuscarAsync("servidor", "--version", contexto: contexto, contar: isContar);
            (_, string salida, string errores, string[][] llamadas) = EjecutarUltimaBusqueda(servidor, datos => File.WriteAllText(Path.Combine(datos, "a.txt"), "antes\nuso: --version\n"));

            // Assert
            if (!isContar)
                _ = resultado.Should().StartWith("archivo.txt:1:coincidencia encontrada");
            _ = errores.Should().BeEmpty();
            _ = Busquedas(llamadas).Should().NotBeEmpty().And.OnlyContain(b => b[Array.IndexOf(b, "--version") - 1] == "-e");
            // Tampoco antes de buscar: el recorrido de busybox comprueba primero el patrón.
            _ = llamadas.Where(llamada => llamada[0] is "rg" or "grep" && llamada.Contains("--version")).Should().OnlyContain(llamada => llamada[Array.IndexOf(llamada, "--version") - 1] == "-e");
            if (servidor != "rg")
                _ = salida.Replace('\0', ':').Should().Contain(isContar ? "a.txt:1\n" : "a.txt:2:uso: --version\n");
        }

        // El patrón, la ruta y la extensión llegan al motor tal cual: ni un separador de línea se cambia ni un blanco se recorta.
        [Theory]
        [MemberData(nameof(ValoresLiterales))]
        [SupportedOSPlatform("linux")]
        [Trait("Categoria", "SoloLinux")]
        public async Task Search_PatronRutaYExtension_LleganTalCualAlMotor(string servidor, string patron, string ruta, string extension)
        {
            // Act
            _ = await _herramientas.BuscarAsync("servidor", patron, ruta, extension);
            string[][] llamadas = EjecutarUltimaBusqueda(servidor, datos =>
            {
                _ = Directory.CreateDirectory(Path.Combine(datos, ruta));
                File.WriteAllText(Path.Combine(datos, ruta, $"f.{extension}"), "nada\n");
            }).Llamadas;

            // Assert
            string[][] busquedas = Busquedas(llamadas);
            _ = busquedas.Should().NotBeEmpty().And.OnlyContain(b => b[Array.IndexOf(b, "-e") + 1] == patron && b.Last().StartsWith(ruta, StringComparison.Ordinal));
            _ = llamadas.Should().Contain(llamada => llamada.Any(a => a == $"*.{extension}" || a == $"--include=*.{extension}"));
        }

        // Los topes de cada modo, en lo que reciben el motor y head. 'topes': los -m de las llamadas que buscan (con grep, el de las líneas
        // que se escriben y el de las que se cuentan antes, que con contexto suma las de alrededor); 'lineas': las que deja pasar head.
        [Theory]
        [InlineData("rg", null, 0, false, "50", "52")]
        [InlineData("rg", 3, 0, false, "3", "52")]
        [InlineData("rg", 3, 2, false, "3", "307")]
        [InlineData("rg", 3, 0, true, "", "")]
        [InlineData("grep -P", null, 0, false, "50", "52")]
        [InlineData("grep -P", 3, 0, false, "3", "52")]
        [InlineData("grep -P", 3, 2, false, "3,5", "307")]
        [InlineData("grep -P", 3, 0, true, "", "")]
        [InlineData("busybox", null, 0, false, "50", "52")]
        [InlineData("busybox", 3, 0, false, "3", "52")]
        [InlineData("busybox", 3, 0, true, "", "")]
        [SupportedOSPlatform("linux")]
        [Trait("Categoria", "SoloLinux")]
        public async Task Search_TopePorArchivoContextoYRecuento_LleganAlMotor(string servidor, int? porArchivo, int contexto, bool isContar, string topes, string lineas)
        {
            // Act
            _ = await _herramientas.BuscarAsync("servidor", "x", maxResultados: 50, maxPorArchivo: porArchivo, contexto: contexto, contar: isContar);
            (_, _, string errores, string[][] llamadas) = EjecutarUltimaBusqueda(servidor, datos => File.WriteAllText(Path.Combine(datos, "a.txt"), "x\ny\nx\nx\nx\n"));

            // Assert
            _ = errores.Should().BeEmpty();
            string[][] busquedas = Busquedas(llamadas);
            _ = busquedas.Should().NotBeEmpty();
            _ = (Valores(busquedas, "-m"), Valores(busquedas, "-C")).Should().Be((topes, contexto > 0 ? "2" : string.Empty));
            _ = Valores([.. llamadas.Where(llamada => llamada[0] == "head")], "-n").Should().Be(lineas);
        }
    }
}
