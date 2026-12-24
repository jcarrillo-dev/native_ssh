using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Archivos
{
    // Una escritura interrumpida con el archivo ya puesto y sin anunciar: el 'mv' (el 'ln', si es nuevo) ha hecho su trabajo, pero el script
    // aún no ha seguido. La respuesta decía «tiene su contenido anterior… o el nuevo completo», y repetir un reemplazo que inserta una
    // línea la insertaba dos veces.
    public sealed partial class HerramientasArchivoIntegracionTests
    {
        // Interrumpe la operación (con 'senal' al bash del script o, sin ella, cancelándola) cuando el archivo ya está puesto. Devuelve su
        // error y lo que hay en el archivo, "uno\ndos\n" si está puesto de verdad.
        private async Task<(string Error, string Contenido)> InterrumpirConElArchivoPuestoAsync(HerramientasSsh herramientas, string operacion, string archivo, string? senal = null)
        {
            string marca = Ruta("puesto");
            string programa = operacion == "nuevo" ? "ln" : "mv";
            if (operacion != "nuevo")
                await File.WriteAllTextAsync(archivo, "uno\n");
            await SustituirComandoAsync(herramientas, programa, $"/usr/bin/{programa} \"$@\" || exit\n: > '{marca}'\n{EsperaInterrumpible()}");
            using CancellationTokenSource cancelacion = new();
            Task<ResultadoEscritura> escritura = operacion == "reemplazo"
                ? herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "uno", "uno\ndos", cancellationToken: cancelacion.Token)
                : herramientas.EscribirArchivoAsync(Destino, archivo, "uno\ndos\n", overwrite: operacion != "nuevo", cancellationToken: cancelacion.Token);
            await EsperasPrueba.EsperarHastaAsync(() => File.Exists(marca), TimeSpan.FromSeconds(20));
            if (senal is null)
                await cancelacion.CancelAsync();
            else
            {
                SenalesComprobadas.Mandar(senal, _sshd.MaestroAnotado(), [new(ScriptDelFalso(programa).Script)]);
                SoltarEspera();
            }

            Exception? error = await Record.ExceptionAsync(() => escritura);
            return (error?.Message ?? "ningún error", Bash($"cat -- '{archivo}'"));
        }

        [Theory]
        [InlineData("reemplazo", null)]
        [InlineData("reemplazo", "TERM")]
        [InlineData("reemplazo", "INT")]
        [InlineData("sobrescribir", null)]
        [InlineData("sobrescribir", "TERM")]
        [InlineData("nuevo", null)]
        [InlineData("nuevo", "TERM")]
        public async Task Escritura_InterrumpidaConElArchivoYaPuesto_LoDice(string operacion, string? senal)
        {
            // Arrange
            string archivo = Ruta("puesto.txt");

            // Act
            (string error, string contenido) = await InterrumpirConElArchivoPuestoAsync(Herramientas(timeout: TimeSpan.FromSeconds(40)), operacion, archivo, senal);

            // Assert
            _ = contenido.Should().Be("uno\ndos", "precondición: ya estaba puesto");
            _ = error.Should().Contain($"'{archivo}' ya tiene el contenido nuevo completo (renombrado atómico).").And.NotContain("nunca una mezcla");
            _ = Directory.GetFiles(_directorio, ".puesto.txt.*").Should().BeEmpty();
        }

        // Sin /proc, bash no puede comparar el archivo con el temporal que tiene abierto: lo hace stat de GNU, python3 o perl, el que haya. Sin
        // ninguno no se sabe, y la respuesta pide comprobarlo antes de repetir.
        [Theory]
        [InlineData("stat")]
        [InlineData("python3")]
        [InlineData("perl")]
        [InlineData("ninguna")]
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        public async Task SinProc_InterrumpidaConElArchivoYaPuesto_LoDiceConCadaHerramienta(string herramienta)
        {
            // Arrange
            HerramientasSsh herramientas = await SinProcAsync(TimeSpan.FromSeconds(40));
            string archivo = Ruta("puesto.txt");
            await DejarSoloComparadorDeInodosAsync(herramientas, herramienta);

            // Act
            (string error, string contenido) = await InterrumpirConElArchivoPuestoAsync(herramientas, "reemplazo", archivo);

            // Assert
            _ = contenido.Should().Be("uno\ndos", "precondición: ya estaba puesto");
            _ = error.Should().Contain(herramienta == "ninguna"
                ? $"'{archivo}' tiene su contenido anterior (o no existe, si era nuevo) o el nuevo completo, nunca una mezcla. Compruébalo con ssh_stat o ssh_read_file antes de repetirla."
                : $"'{archivo}' ya tiene el contenido nuevo completo (renombrado atómico).");
        }

        // Esa comparación es solo para cuando se interrumpe: una escritura que va bien no lanza nada para ella. Al sobrescribir, la única es la
        // que ya hacía el candado.
        [Theory]
        [InlineData("nuevo", 0)]
        [InlineData("sobrescribir", 1)]
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        public async Task SinProc_EscrituraQueVaBien_NoComparaElTemporal(string operacion, int comparaciones)
        {
            // Arrange
            HerramientasSsh herramientas = await SinProcAsync(TimeSpan.FromSeconds(40));
            string archivo = Ruta("puesto.txt");
            string usos = Ruta("usos");
            await File.WriteAllTextAsync(usos, string.Empty);
            if (operacion != "nuevo")
                await File.WriteAllTextAsync(archivo, "uno\n");
            await DejarSoloComparadorDeInodosAsync(herramientas, "python3");
            await SustituirComandoAsync(herramientas, "python3", $"echo uso >> '{usos}'\nexec /usr/bin/python3 \"$@\"");

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(Destino, archivo, "uno\ndos\n", overwrite: operacion != "nuevo");

            // Assert
            _ = resultado.IsAtomica.Should().BeTrue();
            _ = File.ReadAllLines(usos).Should().HaveCount(comparaciones);
        }
    }
}
