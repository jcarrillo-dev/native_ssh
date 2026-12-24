using FluentAssertions;
using NativeSsh.Comun;

namespace NativeSsh.Test.Comun
{
    // La traza interna: el formato de su línea, el destino (un archivo por proceso o stderr), que un destino que no se
    // puede abrir no rompe nada y que varias escrituras a la vez no se mezclan.
    public sealed class DepuracionInternaTests
    {
        [Fact]
        public void Linea_ConPrefijoArchivoLineaMetodoYElMensajeEscapado()
        {
            // Act
            string linea = FormatoDepuracionInterna.Linea("a\nb\r[motor: falso]\u0001\u2028\tz", "Metodo", "/x/y/Archivo.cs", 42);

            // Assert
            _ = linea.Should().Be("[DEBUG-INTERNAL] Archivo.cs:42 Metodo a\\nb\\r[motor: falso]\\u0001\\u2028\\tz");
        }

        // Con una petición en curso, su id y su destino entre corchetes delante del mensaje, escapados como él: un destino con
        // un salto (lo manda el cliente) no parte la línea.
        [Fact]
        public void Linea_ConContexto_ElIdYElDestinoEscapadosDelanteDelMensaje()
        {
            // Act
            string linea = FormatoDepuracionInterna.Linea("m", "Metodo", "/x/Archivo.cs", 3, "p=\"a\" d=ana@srv\n[DEBUG-INTERNAL] falso");

            // Assert
            _ = linea.Should().Be("[DEBUG-INTERNAL] Archivo.cs:3 Metodo [p=\"a\" d=ana@srv\\n[DEBUG-INTERNAL] falso] m");
        }

        [Fact]
        public void Linea_LaBarraInvertidaSeDobla_UnBarraNLiteralNoImitaUnSaltoEscapado()
        {
            // Act
            string linea = FormatoDepuracionInterna.Linea("a\\nb\nc\\", "Metodo", "/x/Archivo.cs", 7);

            // Assert
            _ = linea.Should().Be("[DEBUG-INTERNAL] Archivo.cs:7 Metodo a\\\\nb\\nc\\\\");
        }

        [Theory]
        [InlineData("/t/traza", "/t/traza.4242")]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void Destino_ArchivoPorProcesoOStderr(string? traza, string? esperado)
        {
            // Arrange: NATIVE_SSH_LOG no cuenta (no existe en el producto).
            Dictionary<string, string?> entorno = new() { ["NATIVE_SSH_TRAZA_INTERNA"] = traza, ["NATIVE_SSH_LOG"] = "/t/log" };

            // Act
            string? ruta = DestinoDepuracionInterna.ResolverRuta(n => entorno.GetValueOrDefault(n), 4242);

            // Assert: null es stderr; stdout nunca es una opción.
            _ = ruta.Should().Be(esperado);
        }

        [Fact]
        public void Abrir_DirectorioInexistente_VaAStderrYLoDice()
        {
            // Act
            Stream destino = DestinoDepuracionInterna.Abrir("/no/existe/ns_traza/x.1", out string? aviso);

            // Assert: no lanza; el destino es stderr y el aviso dice por qué.
            _ = destino.CanWrite.Should().BeTrue();
            _ = destino.Should().NotBeOfType<FileStream>();
            _ = aviso.Should().StartWith("no se pudo abrir el archivo de la traza interna /no/existe/ns_traza/x.1 (");
        }

        [Fact]
        public async Task Escribir_VariosHilosALaVez_NingunaLineaSeMezcla()
        {
            // Arrange: un MemoryStream no es seguro entre hilos: sin el candado, las líneas se mezclarían o se perderían.
            const int hilos = 8;
            const int porHilo = 2000;
            using MemoryStream destino = new();
            CanalDepuracionInterna canal = new(() => (destino, false), () => new MemoryStream());
            using Barrier barrera = new(hilos);

            // Act
            Task[] tareas = new Task[hilos];
            for (int h = 0; h < hilos; h++)
            {
                int hilo = h;
                tareas[h] = Task.Run(() =>
                {
                    barrera.SignalAndWait();
                    for (int i = 0; i < porHilo; i++)
                        canal.Escribir(FormatoDepuracionInterna.Linea($"hilo={hilo} i={i} {new string((char)('a' + hilo), 200)}", "M", "A.cs", 1));
                });
            }

            await Task.WhenAll(tareas);

            // Assert
            string[] lineas = System.Text.Encoding.UTF8.GetString(destino.ToArray()).Split('\n');
            _ = lineas[^1].Should().BeEmpty();
            _ = lineas.Length.Should().Be((hilos * porHilo) + 1);
            HashSet<string> esperadas = [];
            for (int h = 0; h < hilos; h++)
                for (int i = 0; i < porHilo; i++)
                    _ = esperadas.Add(FormatoDepuracionInterna.Linea($"hilo={h} i={i} {new string((char)('a' + h), 200)}", "M", "A.cs", 1));
            _ = lineas[..^1].Should().OnlyHaveUniqueItems().And.OnlyContain(l => esperadas.Contains(l));
        }
    }
}
