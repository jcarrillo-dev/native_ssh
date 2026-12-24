using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using FluentAssertions.Execution;

namespace NativeSsh.Test.Utilidades
{
    // Un programa que la prueba escribe y ejecuta mientras otros hilos lanzan procesos sin parar (como en la suite, con las
    // pruebas en paralelo) nunca da ETXTBSY: lo escribe install (ArchivoEjecutable.Reinstalar), y el proceso de pruebas no
    // tiene nunca abierto para escribir el que se ejecuta, así que ningún hijo que otro hilo lanza a la vez lo hereda. Escrito por el propio proceso
    // (File.WriteAllText y SetUnixFileMode), de 199 a 232 ejecuciones de 3000 fallaban así con el mismo ruido.
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ArchivoEjecutableTests : IDisposable
    {
        private const UnixFileMode Modo = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_ejecutable_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        [Fact]
        public void Reinstalar_ConProcesosLanzandoseALaVez_SeEjecutaSinETXTBSY()
        {
            // Arrange: cuatro hilos lanzan /usr/bin/true sin parar mientras dure la prueba.
            using CancellationTokenSource fin = new();
            int lanzados = 0;
            Exception? fallo = null;
            Thread[] ruido = [.. Enumerable.Range(0, 4).Select(_ => new Thread(() =>
            {
                try
                {
                    while (!fin.IsCancellationRequested)
                    {
                        using Process proceso = Process.Start(new ProcessStartInfo("/usr/bin/true") { UseShellExecute = false })!;
                        proceso.WaitForExit();
                        _ = Interlocked.Increment(ref lanzados);
                    }
                }
                catch (Exception ex)
                {
                    fallo = ex;
                }
            }))];
            foreach (Thread hilo in ruido)
                hilo.Start();
            int ocupados = 0;
            int bien = 0;

            // Act
            try
            {
                for (int i = 0; i < 300; i++)
                {
                    string ruta = Path.Combine(_directorio, $"s{i % 20}");
                    File.WriteAllText(ruta, $"#!/bin/sh\nexit 0\n# {i}\n");
                    ArchivoEjecutable.Reinstalar(ruta, Modo);
                    try
                    {
                        using Process proceso = Process.Start(new ProcessStartInfo(ruta) { UseShellExecute = false })!;
                        proceso.WaitForExit();
                        bien++;
                    }
                    catch (Win32Exception ex) when (ex.NativeErrorCode == 26)
                    {
                        ocupados++;
                    }
                }
            }
            finally
            {
                fin.Cancel();
                foreach (Thread hilo in ruido)
                    hilo.Join();
            }

            // Assert
            using AssertionScope condiciones = new();
            _ = fallo.Should().BeNull("el ruido no falla");
            _ = lanzados.Should().BePositive("precondición: hubo procesos lanzándose a la vez");
            _ = ocupados.Should().Be(0, "el proceso de pruebas nunca tiene abierto para escribir lo que ejecuta");
            _ = bien.Should().Be(300);
        }

        [Fact]
        public void Reinstalar_DejaElContenidoYElModoSinNadaMas()
        {
            // Arrange
            string ruta = Path.Combine(_directorio, "programa");

            File.WriteAllText(ruta, "#!/bin/sh\necho hola\n");

            // Act
            ArchivoEjecutable.Reinstalar(ruta, Modo);

            // Assert
            using AssertionScope condiciones = new();
            _ = File.ReadAllText(ruta).Should().Be("#!/bin/sh\necho hola\n");
            _ = File.GetUnixFileMode(ruta).Should().Be(Modo);
            _ = Directory.EnumerateFileSystemEntries(_directorio).Should().ContainSingle("el escrito apartado se borra");
        }
    }
}
