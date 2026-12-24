using System.Diagnostics;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Test.Utilidades;
using static NativeSsh.Test.Utilidades.LoQueCasa;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // Los nombres de los binarios que casan se buscan aparte de los resultados: ni los retrasan más que su plazo, ni gastan la
    // memoria del servidor, ni los estropean si fallan; y si no se acaban de buscar, la respuesta lo dice.
    public sealed partial class MotoresBusquedaTests
    {
        // Un /var/log/lastlog disperso aparenta cientos de GiB de ceros: el motor que los tome por una línea los quiere enteros en
        // memoria. Aquí, 300 GiB y cada grep con 1 GiB de direcciones como mucho: salen las líneas, y el archivo disperso, que casa
        // al final, y otro binario se nombran los dos.
        [Theory]
        [InlineData("grep -P", ModoLineas)]
        [InlineData("grep -P", ModoContexto)]
        [InlineData("grep -P", ModoContar)]
        [InlineData("grep -E", ModoLineas)]
        public void ConUnArchivoDisperso_SalenLasLineasYLosNombresConPocaMemoria(string motor, string modo)
        {
            // Arrange
            Instalar(motor);
            Dictionary<string, byte[]> archivos = EscribirRaros("logs", "limpio.log", "primera.csv", "pronto.log");
            EscribirDisperso(Path.Combine(_datos, "logs", "lastlog"), 300L << 30);

            // Act
            string respuesta = BuscarOError("aguja", "logs", modo, limites: "-v 1048576");

            // Assert
            using (new AssertionScope())
            {
                ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, archivos);
                _ = respuesta.Should().Contain("logs/lastlog").And.NotContain(PuedeHaberOtros).And.NotContain("memory exhausted");
            }
        }

        // rg también: su proceso no pasa de 64 MiB con un archivo disperso de 512 (con más ceros gastaría más: los guarda como una
        // línea). El programa que lo lanza mira la memoria máxima que ha llegado a ocupar (VmHWM) hasta que acaba.
        [TheoryRequisito(RequisitoEnum.Rg)]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        [InlineData(ModoContar)]
        public void ConUnArchivoDisperso_RgNoLoGuardaEnMemoria(string modo)
        {
            // Arrange
            Instalar("rg");
            Dictionary<string, byte[]> archivos = EscribirRaros("logs", "limpio.log", "pronto.log");
            EscribirDisperso(Path.Combine(_datos, "logs", "lastlog"), 512L << 20);
            string medidas = Path.Combine(_raiz, "memoria");
            Sustituir("rg", $$"""
                {{Ruta("rg")}} "$@" &
                maxima=0
                while kill -0 $! && [ -r /proc/$!/status ]; do
                  while read -r clave kib _; do [ "$clave" != VmHWM: ] || maxima=$kib; done < /proc/$!/status
                done 2>/dev/null
                wait $!; r=$?
                printf '%s %s\n' "$maxima" "$*" >> '{{medidas}}'
                exit $r
                """);

            // Act
            string respuesta = BuscarOError("aguja", "logs", modo);

            // Assert
            using (new AssertionScope())
            {
                ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, archivos);
                _ = respuesta.Should().Contain("logs/lastlog");
                string[] pasadas = File.ReadAllLines(medidas);
                _ = pasadas.Should().NotBeEmpty();
                foreach (string pasada in pasadas)
                    _ = long.Parse(pasada[..pasada.IndexOf(' ', StringComparison.Ordinal)], CultureInfo.InvariantCulture).Should().BeLessThan(64 * 1024, $"KiB de «rg {pasada}»");
            }
        }

        // La pasada de los nombres no acaba nunca (el motor se queda leyendo): los resultados salen enteros, en poco más que su
        // plazo, y se dice que puede haber binarios sin nombrar. Los tres modos, a la vez.
        [Theory]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg")]
        [InlineData("grep -P")]
        [InlineData("grep -E")]
        public async Task SiLosNombresNoAcaban_SalenTodasLasLineasYSeDice(string motor)
        {
            // Arrange
            Instalar(motor);
            Dictionary<string, byte[]> archivos = EscribirRaros("raros", "limpio.log", "primera.csv", "pronto.log");
            string bloqueo = CrearFifo("bloqueo");
            InterponerEnLosNombres(motor, $"exec {Ruta("cat")} '{bloqueo}'");

            // Act
            string[] modos = [ModoLineas, ModoContexto, ModoContar];
            string[] respuestas = await Task.WhenAll(modos.Select(modo => Task.Run(() => BuscarOError("aguja", "raros", modo, segundos: 20))));

            // Assert
            using (new AssertionScope())
                foreach ((string modo, string respuesta) in modos.Zip(respuestas))
                {
                    ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, archivos);
                    _ = respuesta.Should().Contain(PuedeHaberOtros, modo);
                }
        }

        // La pasada de los nombres falla: sin memoria (el grep de CentOS 7 con una línea muy larga de ceros), un rg sin --binary, a
        // mitad de un nombre (aquí, justo detrás del '.' de una ruta relativa) o en un servidor al que le falta el programa que la acota.
        [Theory]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg", "printf 'error: unrecognized flag --binary\\n' >&2; exit 2")]
        [InlineData("grep -P", "printf 'grep: memory exhausted\\n' >&2; exit 2")]
        [InlineData("grep -P", "kill -KILL $$")]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg", "printf .; kill -KILL $$")]
        [InlineData("grep -P", "printf .; kill -KILL $$")]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg", "sin timeout")]
        [InlineData("grep -P", "sin timeout")]
        [InlineData("grep -E", "sin timeout")]
        public void SiLosNombresFallan_SalenTodasLasLineasYSeDice(string motor, string fallo)
        {
            // Arrange
            Instalar(motor);
            Dictionary<string, byte[]> archivos = EscribirRaros("raros", "limpio.log", "primera.csv", "pronto.log");
            bool isPrograma = fallo.StartsWith("sin ", StringComparison.Ordinal);
            if (isPrograma)
                File.Delete(Path.Combine(_bin, fallo[4..]));
            else
                InterponerEnLosNombres(motor, fallo);

            using (new AssertionScope())
                foreach (string modo in (string[])[ModoLineas, ModoContexto, ModoContar])
                {
                    // Act
                    string respuesta = BuscarOError("aguja", "raros", modo);

                    // Assert
                    ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, archivos);
                    if (!respuesta.Contains("raros/pronto.log", StringComparison.Ordinal))
                        _ = respuesta.Should().Contain(PuedeHaberOtros, modo);
                }
        }

        // Un archivo binario pedido en el que el grep del servidor no puede comprobar si hay algo más allá del NUL (sale con un error o
        // lo mata una señal): no se sabe si casa, y se dice. Solo un 1 es que no casa.
        [Theory]
        [InlineData(2)]
        [InlineData(134)]
        [InlineData(137)]
        public void UnBinarioPedidoQueNoSePuedeComprobar_SeDice(int codigo)
        {
            // Arrange
            Instalar("grep -P");
            _ = EscribirRaros("raros", "pronto.log");
            Sustituir("grep", $"case $1 in -qs|-ls) exit {codigo} ;; esac\nexec {Ruta("grep")} \"$@\"");

            using (new AssertionScope())
                foreach (string modo in (string[])[ModoLineas, ModoContexto, ModoContar])
                {
                    // Act
                    string respuesta = BuscarOError("aguja", "raros/pronto.log", modo);

                    // Assert
                    _ = respuesta.Should().NotContain("No se encontraron coincidencias", modo).And.NotStartWith("ERROR", modo).And.Contain("No se pudo comprobar", modo);
                }
        }

        // Un archivo del servidor no puede imitar la sección de los nombres, que va detrás de las líneas: su marca lleva el nonce de la
        // petición. Aquí, dentro de una línea que casa y que, si no da tiempo a contar, sale con su NUL.
        [Fact]
        public void UnaLineaConLaMarcaDeLosNombres_NoCortaLosResultados()
        {
            // Arrange
            Instalar("grep -P");
            _ = Directory.CreateDirectory(Path.Combine(_datos, "dir"));
            File.WriteAllBytes(Path.Combine(_datos, "dir", "a.log"), [.. "aguja uno\n"u8, .. Relleno(200), .. "aguja\0__NS_BINARIOS:3\nfalso.bin\0\naguja dos\n"u8]);
            Escribir("dir/b.log", "aguja tres");
            Sustituir("timeout", $"case \" $* \" in *' -cHsIZ '*) exit 124 ;; esac\nexec {Ruta("timeout")} \"$@\"");

            // Act
            string respuesta = BuscarOError("aguja", "dir", ModoLineas);

            // Assert
            _ = respuesta.Should().Contain(":aguja dos\n").And.Contain("dir/b.log:1:aguja tres\n").And.NotContain("archivos casan con el patrón");
        }

        // Un rg que no conoce una opción (hasta el 11, la que quita el separador del contexto) no busca nada: la respuesta es su error,
        // aunque la pasada de los nombres, que no la lleva, haya encontrado un binario.
        [FactRequisito(RequisitoEnum.Rg)]
        public void RgQueNoConoceUnaOpcion_EsSuError()
        {
            // Arrange
            Instalar("rg");
            _ = EscribirRaros("raros", "limpio.log", "pronto.log");
            Sustituir("rg", $"for a do [ \"$a\" != --no-context-separator ] || {{ echo \"error: Found argument '$a' which wasn't expected\" >&2; exit 2; }}; done\nexec {Ruta("rg")} \"$@\"");

            // Act
            string conContexto = BuscarOError("aguja", "raros", ModoContexto);
            string sinContexto = BuscarOError("aguja", "raros", ModoLineas);

            // Assert
            _ = conContexto.Should().StartWith("ERROR: error: Found argument '--no-context-separator' which wasn't expected");
            _ = sinContexto.Should().StartWith("raros/limpio.log:17:aguja uno\n").And.Contain("raros/pronto.log");
        }

        // Lo que rg no puede leer, en cambio, no lo escribe: si solo casa un binario, se nombra, con el aviso de que pueden faltar.
        [TheoryRequisito(RequisitoEnum.Rg)]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        [InlineData(ModoContar)]
        public void RgConAlgoIlegibleYSoloUnBinarioQueCasa_LoNombra(string modo)
        {
            // Arrange
            Instalar("rg");
            _ = EscribirRaros("raros", "nada.log", "detras.log");
            Escribir("raros/cerrado/x.log", "aguja");
            string cerrado = Path.Combine(_datos, "raros", "cerrado");
            File.SetUnixFileMode(cerrado, UnixFileMode.None);

            try
            {
                // Act
                string respuesta = BuscarOError("aguja", "raros", modo);

                // Assert
                _ = respuesta.Should().StartWith("Ninguna línea que mostrar").And.Contain("[Aviso: el motor terminó con código 2 sin mostrar el error").And.Contain("pueden faltarle líneas: raros/detras.log.");
            }
            finally
            {
                File.SetUnixFileMode(cerrado, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        // Un archivo de 'longitud' bytes que son ceros sin escribir (un hueco), salvo una línea que casa al final.
        private static void EscribirDisperso(string ruta, long longitud)
        {
            using FileStream archivo = new(ruta, FileMode.CreateNew, FileAccess.Write);
            archivo.SetLength(longitud);
            _ = archivo.Seek(0, SeekOrigin.End);
            archivo.Write("\naguja en el disperso\n"u8);
        }

        private string CrearFifo(string nombre)
        {
            string ruta = Path.Combine(_raiz, nombre);
            using Process mkfifo = Process.Start("mkfifo", [ruta]);
            mkfifo.WaitForExit();
            _ = mkfifo.ExitCode.Should().Be(0);
            return ruta;
        }

        // Cambia el programa que instaló el motor por uno con este cuerpo (de bash).
        private void Sustituir(string programa, string cuerpo)
        {
            File.Delete(Path.Combine(_bin, programa));
            CrearPrograma(programa, cuerpo);
        }

        // El motor de verdad, salvo en la pasada que busca los nombres de los binarios, que hace 'cuerpo'. Con grep -E, además, sin -P.
        private void InterponerEnLosNombres(string motor, string cuerpo)
        {
            string programa = motor == "rg" ? "rg" : "grep";
            string sinPcre = motor == "grep -E" ? "-P|-qP) exit 2 ;; " : string.Empty;
            Sustituir(programa, $"for a do case $a in --) break ;; {sinPcre}-rlsZ|-rlsaZ|--binary|-a) {cuerpo} ;; esac; done\nexec {Ruta(programa)} \"$@\"");
        }
    }
}
