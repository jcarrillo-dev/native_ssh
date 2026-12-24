using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using static NativeSsh.Test.Utilidades.LoQueCasa;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // Archivos que cambian mientras se busca. Con el grep de GNU, las líneas de un directorio salen de tres lecturas (cuáles casan, si
    // llevan un NUL y sus líneas): lo que vio la primera y no enseña la última se nombra, y nunca es «no se encontró nada».
    public sealed partial class MotoresBusquedaTests
    {
        // Justo antes del recuento o de escribir las líneas, y una sola vez, el archivo se borra, se vacía, pasa a decir otra cosa, a
        // ser un binario o una tubería con nombre, crece o se alarga con cientos de GiB de ceros. Solo en su directorio y con otros
        // al lado: las líneas de los otros salen todas, y de él, sus líneas o su nombre.
        [Theory]
        [InlineData("-cHsIZ", "borrado")]
        [InlineData("-cHsIZ", "vaciado")]
        [InlineData("-cHsIZ", "otro")]
        [InlineData("-cHsIZ", "binario")]
        [InlineData("-cHsIZ", "tubería")]
        [InlineData("-cHsIZ", "crecido")]
        [InlineData("-cHsIZ", "alargado")]
        [InlineData("-nHsaZ", "borrado")]
        [InlineData("-nHsaZ", "vaciado")]
        [InlineData("-nHsaZ", "otro")]
        [InlineData("-nHsaZ", "binario")]
        [InlineData("-nHsaZ", "tubería")]
        [InlineData("-nHsaZ", "crecido")]
        [InlineData("-nHsaZ", "alargado")]
        public void UnArchivoQueCambiaMientrasSeBusca_SaleOSeNombra(string pasada, string cambio)
        {
            // Arrange
            Instalar("grep -P");
            using (new AssertionScope())
                foreach (string modo in (string[])[ModoLineas, ModoContexto])
                    foreach (bool isSolo in (bool[])[true, false])
                    {
                        string directorio = $"{modo}_{isSolo}";
                        Dictionary<string, byte[]> otros = isSolo ? [] : EscribirRaros(directorio, "limpio.log", "primera.csv", "utf8.csv");
                        CambiarAntesDe(pasada, cambio, $"{directorio}/cambia.log");

                        // Act
                        string respuesta = BuscarOError("aguja", directorio, modo);

                        // Assert
                        string caso = $"{modo}, {(isSolo ? "solo" : "con otros")}. Respuesta:\n{respuesta}";
                        _ = respuesta.Should().NotContain("No se encontraron coincidencias", caso).And.NotStartWith("ERROR", caso);
                        // Vaciado, o con otro contenido, justo antes de escribir sus líneas y con otros al lado, ya no las tiene: no sale.
                        if (isSolo || pasada == "-cHsIZ" || cambio is not ("vaciado" or "otro"))
                            _ = respuesta.Should().Contain($"{directorio}/cambia.log", caso);
                        if (cambio == "crecido")
                            _ = respuesta.Should().Contain(":3:aguja última", caso).And.NotContain("pueden faltarle", caso);
                        // Sin memoria para los ceros, grep deja también los archivos que le quedan: se nombran, y sale su error. Por uno que
                        // ya no está, en cambio, no se nombra ningún otro.
                        bool isGrepParado = cambio == "alargado" && pasada == "-nHsaZ";
                        if (isGrepParado)
                            _ = respuesta.Should().Contain("así que pueden faltar coincidencias: ", caso).And.Contain("memory exhausted", caso);
                        if (cambio is "borrado" or "tubería")
                            _ = respuesta.Should().Contain($"[1 archivo casa con el patrón y pueden faltarle líneas: {directorio}/cambia.log.", caso);
                        if (!isSolo)
                            ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, otros, isGrepParado);
                        // Ninguna línea sale con el nombre de otro archivo.
                        _ = respuesta.Split('\n').Where(linea => linea.StartsWith($"{directorio}/cambia.log:", StringComparison.Ordinal) && !linea.Contains(":aguja ", StringComparison.Ordinal)).Should().BeEmpty(caso);
                    }
        }

        // Lo que al llegar de la lista ya no es un archivo corriente se nombra, y no es un error: ni se cuenta ni se lee.
        [Theory]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        public void LoQueYaNoEsUnArchivoAlLlegarDeLaLista_SeNombraSinMas(string modo)
        {
            // Arrange
            Instalar("grep -P");
            Escribir("dir/a.log", "aguja uno");
            _ = Directory.CreateDirectory(Path.Combine(_datos, "dir", "carpeta.log"));
            File.Move(CrearFifo("tuberia"), Path.Combine(_datos, "dir", "tuberia.log"));
            Sustituir("grep", $"if [ \"$1\" = -rlsIZ ]; then printf 'dir/%s.log\\0' borrado tuberia a carpeta; exit 0; fi\nexec {Ruta("grep")} \"$@\"");

            // Act
            string respuesta = BuscarOError("aguja", "dir", modo, segundos: 20);

            // Assert
            _ = respuesta.Should().StartWith("dir/a.log:1:aguja uno\n").And.Contain("[3 archivos casan con el patrón y pueden faltarles líneas: dir/borrado.log, dir/tuberia.log, dir/carpeta.log.").And.NotContain("Aviso");
        }

        // Un grep que no acaba de escribir las líneas de un lote puede no haber llegado a cualquiera de sus archivos: salen las que dio, se
        // nombran todos y la respuesta dice que pueden faltar. Aquí deja el último: lo mata una señal, sale sin decir por qué o se
        // queda sin memoria, porque el primero se alarga con cientos de GiB de ceros después de contarlo. Que falte otro no lo explica.
        [Theory]
        [InlineData(ModoLineas, "señal")]
        [InlineData(ModoContexto, "señal")]
        [InlineData(ModoLineas, "callado")]
        [InlineData(ModoLineas, "memoria")]
        [InlineData(ModoContexto, "memoria")]
        [InlineData(ModoLineas, "señal y uno borrado")]
        [InlineData(ModoLineas, "memoria y uno borrado")]
        public void SiElGrepDeLasLineasNoAcaba_SeNombranTodosLosDelLote(string modo, string final)
        {
            // Arrange: la lista los da de una vez, para que vayan juntos.
            Instalar("grep -P");
            Escribir("dir/a.log", "aguja uno");
            Escribir("dir/b.log", "aguja dos");
            Escribir("dir/c.log", "aguja tres");
            string borrar = final.EndsWith("borrado", StringComparison.Ordinal) ? $"{Ruta("rm")} '{Path.Combine(_datos, "dir", "b.log")}'; " : string.Empty;
            string orden = final.Split(' ')[0] switch
            {
                "señal" => $"{Ruta("grep")} \"${{@:1:$#-1}}\"; kill -KILL $$",
                "callado" => $"{Ruta("grep")} \"${{@:1:$#-1}}\"; exit 2",
                "memoria" => $"{Ruta("truncate")} -s 300G '{Path.Combine(_datos, "dir", "a.log")}'",
                _ => throw new ArgumentOutOfRangeException(nameof(final))
            };
            Sustituir("grep", $"case $1 in -rlsIZ) printf 'dir/%s.log\\0' a b c; exit 0 ;; -nHsaZ) {borrar}{orden} ;; esac\nexec {Ruta("grep")} \"$@\"");

            // Act
            string respuesta = BuscarOError("aguja", "dir", modo);

            // Assert
            _ = respuesta.Should().StartWith("dir/a.log:1:aguja uno\n").And.NotContain("aguja tres").And.MatchRegex(@"\[3 archivos casan con el patrón y pueden faltarles líneas: (dir/[abc]\.log(, |\. )){3}")
                .And.Contain(final.StartsWith("memoria", StringComparison.Ordinal) ? "así que pueden faltar coincidencias: " : "[Aviso: el motor terminó con código 2 sin mostrar el error");
        }

        // Si ningún archivo del lote conserva sus líneas al ir a escribirlas, grep sale con el código de «no casa nada»: se nombran todos.
        [Theory]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        public void SiSeVacianTodosLosDelLote_SeNombranTodos(string modo)
        {
            // Arrange: la lista los da de una vez, para que vayan juntos.
            Instalar("grep -P");
            Escribir("dir/a.log", "aguja uno");
            Escribir("dir/b.log", "aguja dos");
            string directorio = Path.Combine(_datos, "dir");
            Sustituir("grep", $"""
                case $1 in
                  -rlsIZ) printf 'dir/%s.log\0' a b; exit 0 ;;
                  -nHsaZ) : > '{directorio}/a.log'; : > '{directorio}/b.log' ;;
                esac
                exec {Ruta("grep")} "$@"
                """);

            // Act
            string respuesta = BuscarOError("aguja", "dir", modo);

            // Assert
            _ = respuesta.Should().StartWith("Ninguna línea que mostrar").And.Contain("[2 archivos casan con el patrón y pueden faltarles líneas: dir/a.log, dir/b.log.");
        }

        // Lo mismo en un archivo pedido, entre su recuento y sus líneas.
        [Theory]
        [InlineData("borrado")]
        [InlineData("vaciado")]
        [InlineData("otro")]
        [InlineData("binario")]
        [InlineData("crecido")]
        [InlineData("alargado")]
        public void UnArchivoPedidoQueCambiaMientrasSeBusca_SaleOSeNombra(string cambio)
        {
            // Arrange
            Instalar("grep -P");
            using (new AssertionScope())
                foreach (string modo in (string[])[ModoLineas, ModoContexto])
                {
                    CambiarAntesDe("-nHsaZ", cambio, $"{modo}/cambia.log");

                    // Act
                    string respuesta = BuscarOError("aguja", $"{modo}/cambia.log", modo);

                    // Assert
                    string caso = $"{modo}. Respuesta:\n{respuesta}";
                    // Si sus líneas ya no están, o grep no puede acabarlas, se nombra. Lo que gana sale.
                    _ = respuesta.Should().NotContain("No se encontraron coincidencias", caso).And.NotStartWith("ERROR", caso)
                        .And.Contain(cambio is "binario" or "crecido" ? $"{modo}/cambia.log:2:aguja " : $"[1 archivo casa con el patrón y pueden faltarle líneas: {modo}/cambia.log.", caso);
                    if (cambio == "crecido")
                        _ = respuesta.Should().Contain(":3:aguja última", caso).And.NotContain("pueden faltarle", caso);
                }
        }

        // Un archivo con dos coincidencias que cambia justo antes de que grep empiece la pasada que se da por su primer argumento.
        private void CambiarAntesDe(string pasada, string cambio, string ruta)
        {
            Escribir(ruta, "aguja primera\naguja segunda");
            string archivo = Path.Combine(_datos, ruta);
            string hecho = Path.Combine(_raiz, $"hecho_{Guid.NewGuid():N}");
            string orden = cambio switch
            {
                "borrado" => $"{Ruta("rm")} '{archivo}'",
                "vaciado" => $": > '{archivo}'",
                "otro" => $"printf 'nada\\n' > '{archivo}'",
                "binario" => $"printf '\\0\\naguja en un binario\\n' > '{archivo}'",
                "tubería" => $"{Ruta("rm")} '{archivo}'; {Ruta("mkfifo")} '{archivo}'",
                "crecido" => $"printf 'aguja última\\n' >> '{archivo}'",
                "alargado" => $"{Ruta("truncate")} -s 300G '{archivo}'",
                _ => throw new ArgumentOutOfRangeException(nameof(cambio))
            };
            Sustituir("grep", $"if [ \"$1\" = {pasada} ] && [ ! -e '{hecho}' ]; then : > '{hecho}'; {orden}; fi\nexec {Ruta("grep")} \"$@\"");
        }
    }
}
