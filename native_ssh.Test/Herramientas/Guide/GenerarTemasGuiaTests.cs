using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using Xunit.Abstractions;

namespace NativeSsh.Test.Herramientas.Guide
{
    // La tarea de MSBuild que convierte skill/native-ssh/temas/*.md en los temas de ssh_guide
    // (msbuild/GenerarTemasGuia.cs) rompe el build con cualquier tema mal formado. Se ejecuta la tarea ya compilada por el
    // build (obj/nsguia) con 'dotnet msbuild' sobre un proyecto mínimo y una carpeta de temas de la prueba: cada regla, en
    // rojo con un tema que la incumple, y un juego válido en verde con el fuente que genera.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    public sealed class GenerarTemasGuiaTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_guia_{Guid.NewGuid():N}")).FullName;

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync()
        {
            Directory.Delete(_directorio, recursive: true);
            return Task.CompletedTask;
        }

        private static string Tarea()
        {
            for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                string candidato = Path.Combine(dir.FullName, "native_ssh", "obj", "nsguia", "NativeSsh.GenerarTemasGuia.dll");
                if (File.Exists(candidato))
                    return candidato;
            }

            throw new InvalidOperationException("No se encontró native_ssh/obj/nsguia/NativeSsh.GenerarTemasGuia.dll (la compila el build de native_ssh).");
        }

        private void Tema(string carpeta, string nombre, byte[] contenido)
        {
            string ruta = Path.Combine(_directorio, carpeta);
            _ = Directory.CreateDirectory(ruta);
            File.WriteAllBytes(Path.Combine(ruta, nombre + ".md"), contenido);
        }

        private void Tema(string nombre, string contenido) => Tema("temas", nombre, Encoding.UTF8.GetBytes(contenido));

        // Ejecuta la tarea con los temas de 'carpetas' y devuelve el código de salida, lo que escribió MSBuild y el fuente generado
        // (null si no lo hay).
        private async Task<(int Codigo, string Texto, string? Fuente)> GenerarAsync(params string[] carpetas)
        {
            string proyecto = Path.Combine(_directorio, "guia.proj");
            string generado = Path.Combine(_directorio, "obj", "TemasGuia.g.cs");
            StringBuilder temas = new();
            foreach (string carpeta in carpetas)
                _ = temas.Append(CultureInfo.InvariantCulture, $"<Tema Include=\"{Path.Combine(_directorio, carpeta)}/*.md\" />");
            await File.WriteAllTextAsync(proyecto, $"""
                <Project>
                  <UsingTask TaskName="NativeSshGenerarTemasGuia" TaskFactory="TaskHostFactory" AssemblyFile="{Tarea()}" />
                  <Target Name="Generar">
                    <ItemGroup>{temas}</ItemGroup>
                    <NativeSshGenerarTemasGuia Temas="@(Tema)" Salida="{generado}" />
                  </Target>
                </Project>
                """);
            ProcessStartInfo inicio = new("dotnet", ["msbuild", proyecto, "-t:Generar", "-nologo", "-noAutoResponse", "-nodeReuse:false", "-v:m"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = _directorio
            };
            inicio.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string texto = await proceso.StandardOutput.ReadToEndAsync() + await errores;
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(120));
            await proceso.WaitForExitAsync(plazo.Token);
            salida.WriteLine(texto);
            return (proceso.ExitCode, texto, File.Exists(generado) ? await File.ReadAllTextAsync(generado) : null);
        }

        [Fact]
        public async Task TemasValidos_GeneraElFuenteOrdenadoYEnAscii()
        {
            // Arrange
            Tema("zeta", "# Último\r\nTexto con «comillas» y \"dobles\" y \\.\r\n");
            Tema("alfa-2", "# Primero\nTexto.\n");

            // Act
            (int codigo, string texto, string? fuente) = await GenerarAsync("temas");

            // Assert
            _ = codigo.Should().Be(0, texto);
            _ = fuente.Should().NotBeNull();
            _ = fuente!.IndexOf("\"alfa-2\"", StringComparison.Ordinal).Should().BeLessThan(fuente.IndexOf("\"zeta\"", StringComparison.Ordinal), "ordenados por nombre");
            _ = fuente.Should().Contain("\"\\u00DAltimo\"", "el resumen es la primera línea sin '# '").And.Contain("\\u00ABcomillas\\u00BB").And.Contain("\\\"dobles\\\"").And.Contain("y \\\\.");
            _ = fuente.Should().NotContain("\\r", "los CRLF pasan a LF");
            _ = fuente.All(c => c < 0x80).Should().BeTrue("el fuente generado es ASCII puro");
        }

        [Theory]
        [InlineData("Mayus")]
        [InlineData("1tema")]
        [InlineData("tema-")]
        [InlineData("con_guion_bajo")]
        [InlineData("con.punto")]
        public async Task NombreNoValido_RompeElBuild(string nombre)
        {
            // Arrange
            Tema(nombre, "# Resumen\nTexto.\n");

            // Act
            (int codigo, string texto, string? fuente) = await GenerarAsync("temas");

            // Assert
            _ = codigo.Should().NotBe(0);
            _ = texto.Should().Contain("NSGUIA").And.Contain($"Nombre de tema no válido: '{nombre}'");
            _ = fuente.Should().BeNull();
        }

        [Fact]
        public async Task TemaRepetido_RompeElBuild()
        {
            // Arrange
            Tema("a", "uno", "# Uno\nTexto.\n"u8.ToArray());
            Tema("b", "uno", "# Otro\nTexto.\n"u8.ToArray());

            // Act
            (int codigo, string texto, string? _) = await GenerarAsync("a", "b");

            // Assert
            _ = codigo.Should().NotBe(0);
            _ = texto.Should().Contain("NSGUIA").And.Contain("Tema repetido: 'uno'");
        }

        [Fact]
        public async Task Utf8NoValido_RompeElBuild()
        {
            // Arrange
            Tema("temas", "roto", [.. "# Resumen\nTexto "u8, 0xC3, 0x28, .. "\n"u8]);

            // Act
            (int codigo, string texto, string? _) = await GenerarAsync("temas");

            // Assert
            _ = codigo.Should().NotBe(0);
            _ = texto.Should().Contain("NSGUIA").And.Contain("No se pudo leer el tema como UTF-8");
        }

        // Lo que no se ve o cambia cómo se ve: control (también '\t', '\r' suelto, DEL y NEL), formato (U+200B, U+202E, U+FEFF
        // dentro del texto, una etiqueta fuera del plano básico) y los separadores de línea y de párrafo.
        [Theory]
        [InlineData("\t", "0009")]
        [InlineData("\r", "000D")]
        [InlineData("\u007F", "007F")]
        [InlineData("\u0085", "0085")]
        [InlineData("\u200B", "200B")]
        [InlineData("\u202E", "202E")]
        [InlineData("\uFEFF", "FEFF")]
        [InlineData("\U000E0041", "E0041")]
        [InlineData("\u2028", "2028")]
        [InlineData("\u2029", "2029")]
        public async Task CaracterInvisibleODeControl_RompeElBuild(string caracter, string punto)
        {
            // Arrange
            Tema("oculto", $"# Resumen\nTexto{caracter}oculto.\n");

            // Act
            (int codigo, string texto, string? _) = await GenerarAsync("temas");

            // Assert
            _ = codigo.Should().NotBe(0);
            _ = texto.Should().Contain("NSGUIA").And.Contain($"El tema 'oculto' lleva un carácter invisible o de control (U+{punto})");
        }

        [Theory]
        [InlineData("Resumen sin almohadilla\nTexto.\n")]
        [InlineData("#Resumen\nTexto.\n")]
        [InlineData("# Solo la primera línea\n")]
        [InlineData("# Sin salto de línea")]
        public async Task PrimeraLineaQueNoEsElResumen_RompeElBuild(string contenido)
        {
            // Arrange
            Tema("tema", contenido);

            // Act
            (int codigo, string texto, string? _) = await GenerarAsync("temas");

            // Assert
            _ = codigo.Should().NotBe(0);
            _ = texto.Should().Contain("NSGUIA").And.Contain("La primera línea del tema 'tema' debe ser '# <resumen>'");
        }

        [Theory]
        [InlineData("# \nTexto.\n")]
        [InlineData("#  Resumen\nTexto.\n")]
        [InlineData("# Resumen \nTexto.\n")]
        public async Task ResumenVacioOConEspacios_RompeElBuild(string contenido)
        {
            // Arrange
            Tema("tema", contenido);

            // Act
            (int codigo, string texto, string? _) = await GenerarAsync("temas");

            // Assert
            _ = codigo.Should().NotBe(0);
            _ = texto.Should().Contain("NSGUIA").And.Contain("El resumen del tema 'tema'");
        }

        [Fact]
        public async Task SinTemas_RompeElBuild()
        {
            // Arrange
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "vacia"));

            // Act
            (int codigo, string texto, string? _) = await GenerarAsync("vacia");

            // Assert
            _ = codigo.Should().NotBe(0);
            _ = texto.Should().Contain("NSGUIA").And.Contain("No hay ningún tema");
        }
    }
}
