using FluentAssertions;
using FluentAssertions.Execution;
using static NativeSsh.Test.Utilidades.LoQueCasa;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // El grep de GNU se para en el primer archivo que no puede acabar: una línea que no le cabe en memoria (un volcado en una sola
    // línea; en CentOS 7, también un tramo largo de ceros) o que agota el límite de PCRE. Los archivos de un directorio se le dan por
    // lotes: los que van detrás en el suyo salen igual.
    public sealed partial class MotoresBusquedaTests
    {
        // Un texto con una línea que grep no puede acabar, detrás de una coincidencia: sale la coincidencia y se nombra él. De los que van
        // detrás no falta nada, y no se nombran.
        [Theory]
        [InlineData(ModoLineas, true)]
        [InlineData(ModoLineas, false)]
        [InlineData(ModoContexto, true)]
        [InlineData(ModoContexto, false)]
        public void UnArchivoQueGrepNoAcaba_NoDejaSinSalirALosDemas(string modo, bool isPorMemoria)
        {
            // Arrange: con un cuarto de la memoria de la búsqueda, una línea de 80 MiB no le cabe a ningún grep (la mayor, 70 a los 3.4 y 3.6).
            Instalar("grep -P");
            Dictionary<string, byte[]> otros = EscribirRaros("dir", "limpio.log", "primera.csv", "apagon.log", "utf8.csv");
            byte[] linea = new byte[isPorMemoria ? 80 * 1024 * 1024 : 60];
            Array.Fill(linea, (byte)'a');
            using (FileStream volcado = File.Create(Path.Combine(_datos, "dir", "volcado.json")))
            {
                volcado.Write("aguja en el volcado\nnada\n"u8);
                volcado.Write(linea);
                volcado.Write("b\n"u8);
            }

            DarEnLaLista("dir/limpio.log", "dir/volcado.json", "dir/primera.csv", "dir/apagon.log", "dir/utf8.csv");

            // Act: con tiempo de sobra para el recuento, que aquí no se mide. En una máquina muy cargada no acababa en sus 10 s, y sin
            // contar los binarios salen enteros y no se nombran.
            string respuesta = BuscarDesdeElSegundo(-40, isPorMemoria ? "aguja" : "aguja|^(a+)+$", "dir", modo, isPorMemoria ? "-v 131072" : null);

            // Assert
            using (new AssertionScope())
            {
                ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, otros);
                _ = respuesta.Should().Contain("dir/volcado.json:1:aguja en el volcado\n").And.MatchRegex($"así que pueden faltar coincidencias: [^\n]*{(isPorMemoria ? "memory exhausted" : "exceeded PCRE's backtracking limit")}]")
                    .And.Contain("[2 archivos casan con el patrón y pueden faltarles líneas: dir/volcado.json, dir/apagon.log.");
            }
        }

        // Con contexto, grep guarda además las líneas de delante, y una línea que le cabe al contar no le cabe al escribir: 61 MiB, con un cuarto
        // de la memoria de la búsqueda (medido con grep 2.20, 3.1, 3.4, 3.6, 3.11 y 3.12).
        [Fact]
        public void ConContextoUnaLineaQueSoloCabeAlContar_NoDejaSinSalirALosDemas()
        {
            // Arrange: todo en ASCII, porque con otros caracteres el grep 3.12 gasta más y esa línea no le cabe ni al contar.
            const string UnCuarto = "-v 131072";
            Instalar("grep -P");
            foreach (string nombre in (string[])["a", "b", "c"])
                Escribir($"dir/{nombre}.log", $"aguja en {nombre}");
            byte[] linea = new byte[61 * 1024 * 1024];
            Array.Fill(linea, (byte)'a');
            using (FileStream volcado = File.Create(Path.Combine(_datos, "dir", "volcado.json")))
            {
                volcado.Write("aguja en el volcado\nnada\n"u8);
                volcado.Write(linea);
                volcado.Write("b\n"u8);
            }

            const string Lote = "dir/a.log dir/volcado.json dir/b.log dir/c.log";
            _ = EjecutarConErrores($"grep -cHsIZ -m 201 -P -e aguja -- {Lote}", IdiomaUtf8, limites: UnCuarto).Codigo.Should().Be(0, "la línea tiene que caber al contar sin contexto");
            DarEnLaLista(Lote.Split(' '));

            // Act
            string respuesta = BuscarDesdeElSegundo(-40, "aguja", "dir", ModoContexto, UnCuarto);

            // Assert
            using (new AssertionScope())
            {
                foreach (string nombre in (string[])["a", "b", "c"])
                    _ = respuesta.Should().Contain($"dir/{nombre}.log:1:aguja en {nombre}\n");
                _ = respuesta.Should().Contain("dir/volcado.json:1:aguja en el volcado\n").And.MatchRegex("así que pueden faltar coincidencias: [^\n]*memory exhausted]")
                    .And.Contain("[1 archivo casa con el patrón y pueden faltarle líneas: dir/volcado.json.");
            }
        }

        // Lo mismo con los que se quedan sin contar, que van con -a: los segundos del recuento ya han pasado, o el servidor no tiene
        // 'timeout'. Aquí, un registro preasignado: su texto y cientos de GiB de ceros.
        [Theory]
        [InlineData(ModoLineas, true)]
        [InlineData(ModoLineas, false)]
        [InlineData(ModoContexto, true)]
        [InlineData(ModoContexto, false)]
        public void SinRecuento_UnArchivoQueNoCabeEnMemoriaNoDejaSinSalirALosDemas(string modo, bool isConTimeout)
        {
            // Arrange
            Instalar("grep -P");
            Dictionary<string, byte[]> otros = EscribirRaros("dir", "limpio.log", "primera.csv", "utf8.csv");
            using (FileStream registro = File.Create(Path.Combine(_datos, "dir", "registro.log")))
            {
                registro.Write([.. "aguja en el registro\n"u8, .. Relleno(200)]);
                registro.SetLength(300L * 1024 * 1024 * 1024);
            }

            DarEnLaLista("dir/limpio.log", "dir/registro.log", "dir/primera.csv", "dir/utf8.csv");
            if (!isConTimeout)
                File.Delete(Path.Combine(_bin, "timeout"));

            // Act
            string respuesta = isConTimeout ? BuscarDesdeElSegundo(11, "aguja", "dir", modo) : BuscarOError("aguja", "dir", modo);

            // Assert
            using (new AssertionScope())
            {
                ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, otros);
                _ = respuesta.Should().Contain("dir/registro.log:1:aguja en el registro\n").And.MatchRegex("así que pueden faltar coincidencias: [^\n]*grep: memory exhausted]")
                    .And.Contain("[1 archivo casa con el patrón y pueden faltarle líneas: dir/registro.log.");
            }
        }

        // Con contar=true el grep que cuenta es uno solo: si se para, los archivos que no llegó a contar se nombran, y la respuesta no
        // dice que sean binarios ni que hayan cambiado.
        [Fact]
        public void ContarConUnGrepQueSePara_NombraLosQueFaltanYPorQue()
        {
            // Arrange
            Instalar("grep -P");
            Escribir("dir/a.log", "aguja uno");
            Escribir("dir/b.log", $"aguja dos\n{new string('a', 60)}b");
            Escribir("dir/c.log", "aguja tres");
            Sustituir("grep", $"if [ \"$1\" = -rcIHsZ ]; then exec {Ruta("grep")} -cIHsZ -P -e 'aguja|^(a+)+$' -- dir/a.log dir/b.log dir/c.log; fi\nexec {Ruta("grep")} \"$@\"");

            // Act
            string respuesta = BuscarOError("aguja|^(a+)+$", "dir", ModoContar);

            // Assert
            _ = respuesta.Should().StartWith("dir/a.log:1\n").And.Contain("PCRE's backtracking limit").And.Contain("[2 archivos casan con el patrón y pueden faltarles líneas: ")
                .And.Contain("dir/b.log").And.Contain("dir/c.log").And.Contain("o el motor falló antes de acabarlos.");
        }

        // La lista de los archivos que casan, en este orden (el de un directorio no se puede fijar).
        private void DarEnLaLista(params string[] rutas) =>
            Sustituir("grep", $"if [ \"$1\" = -rlsIZ ]; then printf '%s\\0' {string.Join(' ', rutas)}; exit 0; fi\nexec {Ruta("grep")} \"$@\"");
    }
}
