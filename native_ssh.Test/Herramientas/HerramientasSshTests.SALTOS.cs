using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Herramientas
{
    // Saltos de línea de ssh_replace_file_content y ssh_write_file. Sin 'saltos', el reemplazo lleva el salto del archivo
    // (CRLF si todos lo son; LF si ninguno, o si no tiene saltos) y un archivo que mezcla los dos da error sin escribir: antes,
    // un solo CRLF hacía CRLF todo el archivo y el reemplazo metía '\r\n' en la zona LF sin avisar. Con 'saltos' (crlf o lf),
    // el archivo entero pasa a ese salto y después se aplica el reemplazo, en la misma escritura.
    public sealed partial class HerramientasSshTests
    {
        // ContenidoMixto = "a\nb\nc\r\nd\ne\n": CRLF en la línea 3; LF en la 1, 2, 4 y 5.
        [Theory]
        [InlineData("target")]
        [InlineData("rango")]
        [InlineData("ediciones")]
        public async Task ReplaceFileContent_ArchivoMixtoSinSaltos_LanzaSinEscribirConRecuentosYLineas(string modo)
        {
            // Arrange
            Func<Task> llamada = modo switch
            {
                "target" => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", "a\nb", "x\ny"),
                "rango" => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", "d", "x\ny", lineaInicio: 4, lineaFin: 4),
                _ => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", ediciones: [new EdicionTexto("b", "x\ny")])
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(llamada).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("'/home/ana/archivo_mixto.txt'").And.Contain("CRLF en 1 línea (la 3)").And.Contain("LF en 4 líneas (1-2, 4-5)")
                .And.Contain("No se ha escrito nada.").And.Contain("saltos='crlf'").And.Contain("saltos='lf'").And.Contain("convierte todo el archivo")
                .And.Contain("díselo al usuario antes").And.Contain("Para conservar los dos saltos con un cambio que los toca, reescríbelo entero con ssh_write_file").And.Contain("Si el cambio no toca ningún salto, repítelo con textos sin saltos de línea");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        // El error por saltos mixtos dice en qué líneas va cada tipo (las primeras, en tramos, con tope)
        // y cuántas hay en total. Una última línea sin salto no cuenta.
        [Theory]
        [InlineData("a\r\nb\r\nc\r\nd\ne\r\nf\n", "CRLF en 4 líneas (1-3, 5)", "LF en 2 líneas (4, 6)")]
        [InlineData("a\nb\r\nsin salto", "CRLF en 1 línea (la 2)", "LF en 1 línea (la 1)")]
        public void SaltosMixtos_DiceLasLineasDeCadaTipo(string contenido, string crlf, string lf)
        {
            // Act
            string mensaje = HerramientasSsh.DescribirSaltosMixtos(contenido, "x.txt");

            // Assert
            _ = mensaje.Should().Contain(crlf).And.Contain(lf);
        }

        // Con muchos tramos se dan los primeros y cuántos quedan: el mensaje no crece con el archivo.
        [Fact]
        public void SaltosMixtos_ConMuchosTramos_TopeYTotal()
        {
            // Arrange
            StringBuilder contenido = new();
            for (int i = 1; i <= 1000; i++)
                _ = contenido.Append(i % 2 == 0 ? "x\r\n" : "x\n");

            // Act
            string mensaje = HerramientasSsh.DescribirSaltosMixtos(contenido.ToString(), "x.txt");

            // Assert
            _ = mensaje.Should().Contain($"CRLF en 500 líneas (2, 4, 6, 8, 10, 12, 14, 16, 18, 20 y otras 490)").And.Contain("LF en 500 líneas (1, 3, 5, 7, 9, 11, 13, 15, 17, 19 y otras 490)");
            _ = mensaje.Length.Should().BeLessThan(1500);
        }

        [Theory]
        [InlineData("crlf", "x\r\ny\r\nc\r\nd\r\ne\r\n", "salto de línea: CRLF, 4 saltos LF convertidos a CRLF")]
        [InlineData("lf", "x\ny\nc\nd\ne\n", "salto de línea: LF, 1 salto CRLF convertido a LF")]
        public async Task ReplaceFileContent_ArchivoMixtoConSaltos_ConvierteTodoYReemplaza(string saltos, string esperado, string enMensaje)
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", "a\r\nb", "x\ny", saltos: saltos);

            // Assert
            _ = PayloadUltimaEscritura().Should().Be(esperado);
            _ = resultado.Reemplazos.Should().Be(1);
            _ = resultado.Mensaje.Should().Be($"Archivo modificado quirúrgicamente con éxito: /home/ana/archivo_mixto.txt (1 reemplazo(s) realizado(s); {enMensaje}).");
        }

        // Las líneas se numeran como en ssh_read_file (partidas por '\n'): la conversión no cambia cuántas hay.
        [Fact]
        public async Task ReplaceFileContent_ArchivoMixtoConSaltosYRango_NumeraComoSshReadFile()
        {
            // Act: la línea 4 es "d" (la 3, "c", termina en CRLF).
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", "d", "D1\nD2", lineaInicio: 4, lineaFin: 4, saltos: "lf");

            // Assert
            _ = PayloadUltimaEscritura().Should().Be("a\nb\nc\nD1\nD2\ne\n");
        }

        [Fact]
        public async Task ReplaceFileContent_ArchivoMixtoConSaltosYEdiciones_SaltosPorLlamada()
        {
            // Act: una edición en la zona CRLF y otra en la LF.
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", ediciones: [new EdicionTexto("c\nd", "C\nD"), new EdicionTexto("e", "E")], saltos: "crlf");

            // Assert
            _ = PayloadUltimaEscritura().Should().Be("a\r\nb\r\nC\r\nD\r\nE\r\n");
            _ = resultado.Mensaje.Should().Be("Archivo modificado quirúrgicamente con éxito: /home/ana/archivo_mixto.txt (2 ediciones, 2 reemplazo(s) realizado(s); salto de línea: CRLF, 4 saltos LF convertidos a CRLF).");
        }

        // Un archivo uniforme con el otro salto: conversión explícita.
        [Fact]
        public async Task ReplaceFileContent_ArchivoCrlfConSaltosLf_LoConvierte()
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_windows.txt", "dos", "x\r\ny", saltos: "lf");

            // Assert
            _ = PayloadUltimaEscritura().Should().Be("uno\nx\ny\ntres\n");
            _ = resultado.Mensaje.Should().EndWith("(1 reemplazo(s) realizado(s); salto de línea: LF, 3 saltos CRLF convertidos a LF).");
        }

        // Con el salto que ya tiene el archivo, el resultado es el mismo que sin 'saltos'.
        [Theory]
        [InlineData("archivo_windows.txt", "crlf", "uno\ndos", "a\nb", "a\r\nb\r\ntres\r\n", "CRLF")]
        [InlineData("archivo_prueba.txt", "lf", "linea 5", "x\r\ny", "linea 1\nlinea 2\nlinea 3\nlinea 4\nx\ny\n", "LF")]
        public async Task ReplaceFileContent_SaltosIgualAlDelArchivo_ComoSinSaltos(string ruta, string saltos, string target, string reemplazo, string esperado, string salto)
        {
            // Act
            ResultadoEscritura sin = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", ruta, target, reemplazo);
            string payloadSin = PayloadUltimaEscritura();
            ResultadoEscritura con = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", ruta, target, reemplazo, saltos: saltos);

            // Assert
            _ = payloadSin.Should().Be(esperado);
            _ = PayloadUltimaEscritura().Should().Be(esperado);
            _ = sin.Mensaje.Should().EndWith($"(1 reemplazo(s) realizado(s); salto de línea: {salto}).");
            _ = con.Mensaje.Should().Be(sin.Mensaje);
        }

        // Un '\r' suelto es contenido: la conversión no lo toca.
        [Fact]
        public async Task ReplaceFileContent_ConversionConCrSuelto_NoLoToca()
        {
            // Act
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_crlf_cr.txt", "uno", "UNO", saltos: "lf");

            // Assert
            _ = PayloadUltimaEscritura().Should().Be("UNO\ndos\rmas\ntres\n");
        }

        // Con saltos='lf', un '\r' de contenido justo antes de un CRLF ('\r\r\n') quedaría delante del '\n' y la línea seguiría
        // terminando en CRLF: error sin escribir, con esas líneas, que remite a ssh_write_file (conservarlo) y a ssh_exec
        // (quitarlo a propósito). Antes, la respuesta decía LF y el archivo quedaba con un CRLF.
        // ContenidoCrAntesDeCrlf = "x\r\r\ny\nz\r\r\n": '\r\r\n' en las líneas 1 y 3.
        [Fact]
        public async Task ReplaceFileContent_CrAntesDeCrlfConSaltosLf_LanzaSinEscribirConLasLineas()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_cr_antes.txt", "y", "Y", saltos: "lf"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("'/home/ana/archivo_cr_antes.txt'").And.Contain("2 líneas (1, 3)").And.Contain("No se ha escrito nada.")
                .And.Contain("ssh_write_file").And.Contain("ssh_exec");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        // La descripción del parámetro no promete la conversión a LF en ese caso.
        [Fact]
        public void ParametroSaltos_DiceElErrorDeLfConCrAntesDeCrlf()
        {
            // Act
            string descripcion = typeof(HerramientasSsh).GetMethod(nameof(HerramientasSsh.ReemplazarContenidoArchivoAsync))!.GetParameters()
                .Single(p => p.Name == "saltos").GetCustomAttribute<DescriptionAttribute>()!.Description;

            // Assert
            _ = descripcion.Should().Contain("(un '\\r' suelto no se toca; con 'lf', un '\\r' justo antes de un CRLF da error sin escribir)");
        }

        // Con saltos='crlf' ese '\r' sigue delante de su CRLF: se convierte el resto y se conserva.
        [Fact]
        public async Task ReplaceFileContent_CrAntesDeCrlfConSaltosCrlf_LoConserva()
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_cr_antes.txt", "y", "Y", saltos: "crlf");

            // Assert
            _ = PayloadUltimaEscritura().Should().Be("x\r\r\nY\r\nz\r\r\n");
            _ = resultado.Mensaje.Should().EndWith("; salto de línea: CRLF, 1 salto LF convertido a CRLF).");
        }

        // Sin saltos en el archivo y sin 'saltos': LF, como hasta ahora.
        [Fact]
        public async Task ReplaceFileContent_ArchivoSinSaltos_UsaLf()
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_sin_saltos.txt", "uno", "a\r\nb");

            // Assert
            _ = PayloadUltimaEscritura().Should().Be("a\nb dos");
            _ = resultado.Mensaje.Should().EndWith("; salto de línea: LF).");
        }

        // Un '\r' de contenido de los textos (o del archivo, junto a la coincidencia) puede formar un salto CRLF en un resultado
        // LF: la respuesta diría LF sin serlo. Se comprueba el texto final y se rechaza sin escribir, con las líneas del
        // resultado. ContenidoLfConCr = "a\rb\nc\n".
        [Theory]
        [InlineData("c", "x\r\r\ny", "1 línea (la 2)")]
        [InlineData("b", "B\r", "1 línea (la 1)")]
        [InlineData("b", "\nB", "1 línea (la 1)")]
        [InlineData("b", "", "1 línea (la 1)")]
        public async Task ReplaceFileContent_SaltoLfConCrQueFormaCrlf_LanzaSinEscribirConLasLineas(string target, string reemplazo, string lineas)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_lf_cr.txt", target, reemplazo))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("'/home/ana/archivo_lf_cr.txt'").And.Contain("con salto de línea LF").And.Contain($"un CRLF ('\\r\\n') en {lineas}")
                .And.Contain("formó un salto CRLF").And.Contain("No se ha escrito nada.").And.Contain("ssh_write_file");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        // CRLF: un targetContent que termina en '\r' encaja con el '\r' de un CRLF del archivo y, al reemplazarlo, su '\n' queda
        // suelto (LF). ContenidoCrlf = "uno\r\ndos\r\ntres\r\n".
        [Fact]
        public async Task ReplaceFileContent_SaltoCrlfConTargetQueTerminaEnCr_LanzaSinEscribirConLasLineas()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_windows.txt", "dos\r", "x"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("'/home/ana/archivo_windows.txt'").And.Contain("con salto de línea CRLF").And.Contain("un LF ('\\n' sin '\\r' delante) en 1 línea (la 2)")
                .And.Contain("deshizo ese salto").And.Contain("No se ha escrito nada.").And.Contain("ssh_write_file");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        // Lo que se comprueba es el texto final: vale para el rango, allowMultiple, 'ediciones' y con 'saltos'.
        [Theory]
        [InlineData("rango", "con salto de línea LF", "1 línea (la 1)")]
        [InlineData("allowMultiple", "con salto de línea LF", "2 líneas (2-3)")]
        [InlineData("ediciones", "con salto de línea LF", "1 línea (la 1)")]
        [InlineData("edicionesCrlf", "con salto de línea CRLF", "1 línea (la 1)")]
        [InlineData("saltosLf", "con salto de línea LF", "1 línea (la 2)")]
        [InlineData("saltosCrlf", "con salto de línea CRLF", "1 línea (la 1)")]
        public async Task ReplaceFileContent_SaltoFormadoODeshecho_LanzaEnCadaModo(string modo, string salto, string lineas)
        {
            // Arrange
            Func<Task> llamada = modo switch
            {
                "rango" => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_lf_cr.txt", "b", "B\r", lineaInicio: 1, lineaFin: 1),
                "allowMultiple" => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_multiples.txt", "repetido", "R\r", allowMultiple: true),
                "ediciones" => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_lf_cr.txt", ediciones: [new EdicionTexto("c", "C"), new EdicionTexto("b", "B\r")]),
                "edicionesCrlf" => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_windows.txt", ediciones: [new EdicionTexto("tres", "TRES"), new EdicionTexto("uno\r", "UNO")]),
                "saltosLf" => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", "b", "B\r", saltos: "lf"),
                _ => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", "a\r", "A", saltos: "crlf")
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(llamada).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain(salto).And.Contain($") en {lineas} (numeradas sobre el resultado").And.Contain("No se ha escrito nada.");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        // Un '\r' de contenido que no forma ni deshace ningún salto se sigue escribiendo tal cual, también pegado a un CRLF.
        [Theory]
        [InlineData("archivo_lf_cr.txt", "c", "x\ry", "a\rb\nx\ry\n", "; salto de línea: LF).")]
        [InlineData("archivo_lf_cr.txt", "b", "\rB", "a\r\rB\nc\n", "; salto de línea: LF).")]
        [InlineData("archivo_windows.txt", "dos", "d\ros", "uno\r\nd\ros\r\ntres\r\n", "; salto de línea: CRLF).")]
        [InlineData("archivo_windows.txt", "dos", "dos\r", "uno\r\ndos\r\r\ntres\r\n", "; salto de línea: CRLF).")]
        public async Task ReplaceFileContent_CrQueNoTocaNingunSalto_SeEscribeTalCual(string archivo, string target, string reemplazo, string esperado, string final)
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", archivo, target, reemplazo);

            // Assert
            _ = PayloadUltimaEscritura().Should().Be(esperado);
            _ = resultado.Mensaje.Should().EndWith(final);
        }

        // Un archivo mixto se edita sin 'saltos' si ningún texto (targetContent, replacementContent ni los de 'ediciones')
        // lleva '\n': no hay ambigüedad; cada salto del archivo queda igual byte a byte y la respuesta lo dice.
        // ContenidoMixto = "a\nb\nc\r\nd\ne\n": CRLF en la línea 3; LF en la 1, 2, 4 y 5.
        [Theory]
        [InlineData("target", "a\nb\nC\r\nd\ne\n", "1 reemplazo(s)")]
        [InlineData("rango", "a\nb\nc\r\nd\nE\n", "1 reemplazo(s)")]
        [InlineData("ediciones", "a\nb\nC\r\nD\ne\n", "2 ediciones, 2 reemplazo(s)")]
        [InlineData("crSuelto", "a\nb\nc\rx\r\nd\ne\n", "1 reemplazo(s)")]
        public async Task ReplaceFileContent_ArchivoMixtoSinSaltosEnLosTextos_EditaConservandoCadaSalto(string modo, string esperado, string reemplazos)
        {
            // Arrange
            Func<Task<ResultadoEscritura>> llamada = modo switch
            {
                "target" => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", "c", "C"),
                "rango" => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", "e", "E", lineaInicio: 5, lineaFin: 5),
                "ediciones" => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", ediciones: [new EdicionTexto("c", "C"), new EdicionTexto("d", "D")]),
                _ => () => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", "c", "c\rx")
            };

            // Act
            ResultadoEscritura resultado = await llamada();

            // Assert
            _ = PayloadUltimaEscritura().Should().Be(esperado);
            _ = resultado.Mensaje.Should().Be($"Archivo modificado quirúrgicamente con éxito: /home/ana/archivo_mixto.txt ({reemplazos} realizado(s); salto de línea: sin cambios (el archivo mezcla CRLF y LF y los textos no llevan saltos de línea: se conserva el de cada línea)).");
        }

        // Con un texto que lleva salto (en cualquier edición), el error de saltos mixtos sigue igual.
        [Fact]
        public async Task ReplaceFileContent_ArchivoMixtoConSaltoEnUnaEdicion_SigueElError()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", ediciones: [new EdicionTexto("c", "C"), new EdicionTexto("d", "D1\r\nD2")]))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("CRLF en 1 línea (la 3)").And.Contain("No se ha escrito nada.");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        // Un '\r' de los textos (o del archivo junto a la coincidencia) que forma o deshace un salto en un archivo mixto editado
        // sin 'saltos': error sin escribir, con las líneas cuyo salto cambiaría.
        [Theory]
        [InlineData("c\r", "C", "1 línea (la 3)")]
        [InlineData("b", "B\r", "1 línea (la 2)")]
        public async Task ReplaceFileContent_ArchivoMixtoSinSaltos_UnCrQueCambiaUnSalto_LanzaSinEscribir(string target, string reemplazo, string lineas)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_mixto.txt", target, reemplazo))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("'/home/ana/archivo_mixto.txt'").And.Contain($"cambiaría el salto de línea de {lineas}").And.Contain("No se ha escrito nada.").And.Contain("ssh_write_file");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("CRLF")]
        [InlineData("windows")]
        [InlineData("")]
        [InlineData("\\r\\n")]
        public async Task ReplaceFileContent_SaltosInvalido_LanzaConLosValidosSinEnviarNada(string saltos)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "linea 1", "x", saltos: saltos))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("'crlf'").And.Contain("'lf'").And.Contain("No se ha enviado nada.");
            _ = _fabrica.Ultima.Should().BeNull();
        }

        // ssh_write_file con overwrite=true sobre un archivo que existía avisa si los saltos cambian de tipo y uno de los
        // dos lados lleva CRLF (perderlos, ganarlos, de mixto a uniforme o de uniforme a mixto), con los dos recuentos.
        [Theory]
        [InlineData("previo_4_2.txt", "a\nb\n", "antes tenía 4 CRLF y 2 LF")]
        [InlineData("previo_3_0.txt", "a\nb\n", "antes tenía 3 CRLF y 0 LF")]
        [InlineData("previo_0_3.txt", "a\r\nb\n", "antes tenía 0 CRLF y 3 LF")]
        [InlineData("previo_4_2.txt", "a\r\nb\r\n", "antes tenía 4 CRLF y 2 LF")]
        [InlineData("previo_2_0.txt", "a\r\nb\n", "antes tenía 2 CRLF y 0 LF")]
        [InlineData("previo_0_0.txt", "a\r\n", "antes tenía 0 CRLF y 0 LF")]
        [InlineData("previo_2_0.txt", "sin saltos", "antes tenía 2 CRLF y 0 LF")]
        public async Task WriteFile_SobrescribirCambiandoElTipoDeSaltos_LoDiceConLosDosRecuentos(string ruta, string contenido, string antes)
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.EscribirArchivoAsync("servidor", ruta, contenido, overwrite: true);

            // Assert
            _ = resultado.Mensaje.Should().Contain($"; saltos de línea: ").And.Contain($"). ATENCIÓN: {antes}; has cambiado sus saltos de línea. Si el usuario no lo pidió, díselo (o vuelve a escribirlo con el salto que tenía cada línea).");
        }

        // Mismo tipo (aunque cambien los recuentos), o sin CRLF a ningún lado: sin aviso.
        [Theory]
        [InlineData("previo_4_0.txt", "a\r\nb\r\n")]
        [InlineData("previo_0_4.txt", "a\nb\n")]
        [InlineData("previo_3_2.txt", "a\r\nb\n")]
        [InlineData("previo_0_0.txt", "a\nb\n")]
        [InlineData("previo_0_5.txt", "sin saltos")]
        [InlineData("previo_0_0.txt", "sin saltos")]
        public async Task WriteFile_SobrescribirSinCambiarElTipoDeSaltos_SinAviso(string ruta, string contenido)
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.EscribirArchivoAsync("servidor", ruta, contenido, overwrite: true);

            // Assert
            _ = resultado.Mensaje.Should().NotContain("ATENCIÓN").And.NotContain("saltos que tenía");
        }

        // Si el script no pudo contar los saltos del archivo anterior, lo dice: no se sabe si cambiaron.
        [Theory]
        [InlineData("previo_sinleer.txt", "No se pudieron contar los saltos de línea que tenía el archivo (sin permiso de lectura): no se sabe si han cambiado.")]
        [InlineData("previo_raro.txt", "No se pudieron contar los saltos de línea que tenía el archivo (el servidor dio «x 3»): no se sabe si han cambiado.")]
        public async Task WriteFile_SobrescribirSinRecuentoPrevio_LoDice(string ruta, string aviso)
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.EscribirArchivoAsync("servidor", ruta, "a\n", overwrite: true);

            // Assert
            _ = resultado.Mensaje.Should().Contain($"). {aviso}");
        }

        // El recuento previo solo se pide al sobrescribir: sin overwrite (creación exclusiva) y al anexar, el script no lo hace.
        [Theory]
        [InlineData(true, false, true)]
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        public async Task WriteFile_RecuentoPrevioSoloAlSobrescribir(bool isOverwrite, bool isAppend, bool isEsperado)
        {
            // Act
            _ = await _herramientas.EscribirArchivoAsync("servidor", "x.txt", "a\n", overwrite: isOverwrite, append: isAppend);

            // Assert
            _ = _fabrica.Ultima!.Comandos.Any(c => c.Contains("anunciar saltos_previos", StringComparison.Ordinal)).Should().Be(isEsperado);
        }

        // La respuesta de ssh_write_file dice cuántos saltos CRLF y LF tiene lo escrito (un '\r' suelto no cuenta).
        [Theory]
        [InlineData("a\r\nb\nc\rd\r\n", false, "Archivo escrito correctamente: /home/ana/x.txt (10 bytes; saltos de línea: 2 CRLF y 1 LF).")]
        [InlineData("sin saltos", false, "Archivo escrito correctamente: /home/ana/x.txt (10 bytes; saltos de línea: 0 CRLF y 0 LF).")]
        [InlineData("\n\n", true, "Contenido anexado correctamente a: /home/ana/x.txt (2 bytes; saltos de línea: 0 CRLF y 2 LF).")]
        public async Task WriteFile_RespuestaCuentaSaltosCrlfYLf(string contenido, bool isAppend, string mensaje)
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.EscribirArchivoAsync("servidor", "x.txt", contenido, append: isAppend);

            // Assert
            _ = resultado.Mensaje.Should().Be(mensaje);
        }
    }
}
