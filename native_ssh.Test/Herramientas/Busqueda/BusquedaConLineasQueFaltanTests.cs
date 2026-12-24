using System.ComponentModel;
using System.Reflection;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Busqueda
{
    // Un archivo que casa y del que no salen todas las líneas (lleva un NUL), en salidas fabricadas: la respuesta enseña las que
    // llegaron, dice por qué faltan las demás y nunca que no se encontró nada.
    public sealed class BusquedaConLineasQueFaltanTests
    {
        private static string Interpretar(int codigo, string salida, string ruta, string nombreModo, string motor = "grep -P", string errores = "") =>
            HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(codigo, MarcasLecturaFalsas.MotorPrueba + $"{motor}\n" + salida, errores), MarcasLecturaFalsas.IdPrueba, "ERROR", ruta, 50, Enum.Parse<HerramientasSsh.ModoBusquedaEnum>(nombreModo));

        // Un archivo pedido con líneas delante del NUL: el motor las da y detrás dice que es un binario que casa (rg, con el sitio del
        // NUL; con grep lo escribe el script). Las dos cosas llegan a la respuesta: antes, el aviso se tomaba por el trozo de un
        // nombre cortado, y la causa que se daba era falsa.
        [Theory]
        [InlineData("grep -P", "", "Lineas")]
        [InlineData("grep -P", "", "Contexto")]
        [InlineData("rg", " (found \"\\0\" byte around offset 70011)", "Lineas")]
        [InlineData("rg", " (found \"\\0\" byte around offset 70011)", "Contexto")]
        public void ArchivoPedidoConLineasDelanteDelNul_SalenLasLineasYElAvisoDeBinario(string motor, string detalle, string modo)
        {
            // Act
            string texto = Interpretar(0, $"/srv/b.log\u00003:ERROR uno\n/srv/b.log\u00009:ERROR dos\n/srv/b.log: binary file matches{detalle}\n", "/srv/b.log", modo, motor);

            // Assert
            _ = texto.Should().StartWith("/srv/b.log:3:ERROR uno\n").And.Contain("/srv/b.log:9:ERROR dos\n").And.Contain($"/srv/b.log: binary file matches{detalle}\n")
                .And.NotContain("no es una coincidencia completa");
        }

        // En un directorio en el que solo casa un binario: no hay ninguna línea que enseñar, pero algo casa.
        [Theory]
        [InlineData("grep -P", 0, "Lineas")]
        [InlineData("grep -P", 0, "Contexto")]
        [InlineData("grep -P", 0, "Recuento")]
        [InlineData("rg", 1, "Lineas")]
        [InlineData("rg", 1, "Contexto")]
        [InlineData("rg", 1, "Recuento")]
        public void SoloCasaUnBinario_SeNombraYNoDiceQueNoSeEncontroNada(string motor, int codigo, string modo)
        {
            // Act
            string texto = Interpretar(codigo, MarcasLecturaFalsas.BinariosPrueba + "1\n/srv/b.bin\0", "/srv", modo, motor);

            // Assert
            _ = texto.Should().Be($"Ninguna línea que mostrar para el patrón: 'ERROR' en '/srv'.\n\n[1 archivo casa con el patrón y pueden faltarle líneas: /srv/b.bin. Es binario (lleva un byte NUL: como mucho sale lo de antes, y contar=true no lo cuenta), cambió durante la búsqueda o el motor falló antes de acabarlo. Para verlo, ssh_read_file.]\n[motor: {motor}]");
        }

        // La búsqueda de los binarios que casan no acabó ('+' tras el total): los que se encontraron, si hay, y que puede haber otros.
        // Sin ninguna línea tampoco se dice que no se encontró nada: no se sabe.
        [Theory]
        [InlineData("Lineas")]
        [InlineData("Contexto")]
        [InlineData("Recuento")]
        public void BinariosSinAcabarDeBuscar_SeDiceQuePuedeHaberOtros(string modo)
        {
            // Arrange
            string linea = modo == "Recuento" ? "/srv/a.log\u00001\n" : "/srv/a.log\u00003:ERROR uno\n";
            const string Final = "archivos binarios que casan con el patrón y no se nombran: no se acabó de buscarlos (se llegó al límite, más de 5 s, un error o un programa que falta en el servidor). Para acotar, un subdirectorio o extension.]\n[motor: grep -P]";

            // Act
            string conDos = Interpretar(0, linea + MarcasLecturaFalsas.BinariosPrueba + "2+\n/srv/b.bin\0/srv/c.bin\0", "/srv", modo);
            string sinNombres = Interpretar(0, linea + MarcasLecturaFalsas.BinariosPrueba + "0+\n", "/srv", modo);
            string sinNada = Interpretar(1, MarcasLecturaFalsas.BinariosPrueba + "0+\n", "/srv", modo);

            // Assert
            _ = conDos.Should().Contain("[2 archivos casan con el patrón y pueden faltarles líneas: /srv/b.bin, /srv/c.bin. Son binarios (llevan un byte NUL: como mucho sale lo de antes, y contar=true no los cuenta), cambiaron durante la búsqueda o el motor falló antes de acabarlos. Para verlos, ssh_read_file.]\n[Puede haber otros " + Final);
            _ = sinNombres.Should().Contain("\n[Puede haber " + Final).And.NotContain("pueden faltarle");
            _ = sinNada.Should().Be("Ninguna línea que mostrar para el patrón: 'ERROR' en '/srv'.\n\n[Puede haber " + Final);
        }

        // La descripción de la herramienta dice qué es un binario y cita los dos avisos con las palabras con que salen.
        [Fact]
        public void LaDescripcion_CitaLosAvisosComoSalen()
        {
            // Arrange
            const string Nombres = " archivos casan con el patrón y pueden faltarles líneas: ";
            const string SinAcabar = " archivos binarios que casan con el patrón y no se nombran";
            string descripcion = typeof(HerramientasSsh).GetMethod(nameof(HerramientasSsh.BuscarAsync))!.GetCustomAttribute<DescriptionAttribute>()!.Description;

            // Act
            string texto = Interpretar(0, MarcasLecturaFalsas.BinariosPrueba + "2+\n/srv/b.bin\0/srv/c.bin\0", "/srv", "Lineas");

            // Assert
            _ = texto.Should().Contain("[2" + Nombres).And.Contain("[Puede haber otros" + SinAcabar);
            _ = descripcion.Should().Contain("'[N" + Nombres + "…]'").And.Contain("'[Puede haber" + SinAcabar + "…]'").And.Contain("un byte NUL")
                .And.NotContain("omitidos").And.NotContain("codificación del servidor");
        }

        // Un archivo pedido que lleva un NUL y en el que el grep del servidor no pudo buscar más allá ('?' tras el total).
        [Theory]
        [InlineData("Lineas")]
        [InlineData("Contexto")]
        [InlineData("Recuento")]
        public void ArchivoPedidoSinPoderComprobarlo_SeDice(string modo)
        {
            // Act
            string texto = Interpretar(1, MarcasLecturaFalsas.BinariosPrueba + "0?\n", "/srv/b.bin", modo);

            // Assert
            _ = texto.Should().Be("Ninguna línea que mostrar para el patrón: 'ERROR' en '/srv/b.bin'.\n\n[No se pudo comprobar si el archivo casa: el grep del servidor falló al buscar en él como binario (p. ej., sin memoria para un tramo muy largo de ceros). Para verlo, ssh_read_file.]\n[motor: grep -P]");
        }

        // Sin ninguna línea, con un error del motor y con archivos que casan: salen el error y los nombres. El 1 con un aviso de grep
        // (una '\' que sobra) no es un error.
        [Theory]
        [InlineData(2, "grep: memory exhausted", "[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: grep: memory exhausted]\n", "Lineas")]
        [InlineData(2, "grep: memory exhausted", "[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: grep: memory exhausted]\n", "Contexto")]
        [InlineData(2, "grep: memory exhausted", "[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: grep: memory exhausted]\n", "Recuento")]
        [InlineData(1, "grep: warning: stray \\ before d", "[Aviso: el motor terminó sin error, pero escribió esto en su salida de errores: grep: warning: stray \\ before d]\n", "Lineas")]
        public void ErrorDelMotorConArchivosQueCasan_SalenElErrorYLosNombres(int codigo, string errores, string aviso, string modo)
        {
            // Act
            string texto = Interpretar(codigo, MarcasLecturaFalsas.BinariosPrueba + "1\n/srv/b.bin\0", "/srv", modo, errores: errores + "\n");

            // Assert
            _ = texto.Should().StartWith($"Ninguna línea que mostrar para el patrón: 'ERROR' en '/srv'.\n\n{aviso}[1 archivo casa con el patrón y pueden faltarle líneas: /srv/b.bin. ");
        }

        // Con un error del motor y ningún nombre (una regex que no compila tampoco deja buscar los binarios), la respuesta es el error.
        [Theory]
        [InlineData("Lineas")]
        [InlineData("Contexto")]
        [InlineData("Recuento")]
        public void ErrorDelMotorSinNombres_EsElError(string modo)
        {
            // Act
            Action act = () => _ = Interpretar(2, MarcasLecturaFalsas.BinariosPrueba + "0+\n", "/srv", modo, errores: "grep: Unmatched ( or \\(\n");

            // Assert
            _ = act.Should().Throw<NativeSshException>().WithMessage("grep: Unmatched ( or \\(\n[motor: grep -P]");
        }

        // rg escribe un error, y ninguna línea, cuando no llega a buscar (una opción que no conoce): la respuesta es ese error aunque otra
        // pasada haya encontrado archivos que casan. Lo que no puede leer no lo escribe: con el mismo código, salen los nombres.
        [Theory]
        [InlineData("Lineas")]
        [InlineData("Contexto")]
        [InlineData("Recuento")]
        public void RgQueNoLlegaABuscar_EsElErrorAunqueHayaNombres(string modo)
        {
            // Act
            Action sinBuscar = () => _ = Interpretar(2, MarcasLecturaFalsas.BinariosPrueba + "1\n/srv/b.bin\0", "/srv", modo, "rg", "error: Found argument '--no-context-separator' which wasn't expected\n");
            string conAlgoIlegible = Interpretar(2, MarcasLecturaFalsas.BinariosPrueba + "1\n/srv/b.bin\0", "/srv", modo, "rg");

            // Assert
            _ = sinBuscar.Should().Throw<NativeSshException>().WithMessage("error: Found argument '--no-context-separator' which wasn't expected\n[motor: rg]");
            _ = conAlgoIlegible.Should().StartWith("Ninguna línea que mostrar para el patrón: 'ERROR' en '/srv'.\n\n[Aviso: el motor terminó con código 2 sin mostrar el error").And.Contain("pueden faltarle líneas: /srv/b.bin. ");
        }

        // Una marca de la sección de los nombres sin el nonce de la petición es texto de un archivo: no corta los resultados.
        [Fact]
        public void MarcaDeLosNombresSinElNonce_EsTexto()
        {
            // Act
            string texto = Interpretar(0, "/srv/a.log\u00001:ERROR uno\0__NS_BINARIOS:3\n/srv/b.log\u00002:ERROR dos\n", "/srv", "Lineas");

            // Assert
            _ = texto.Should().Contain("/srv/b.log:2:ERROR dos\n").And.NotContain("archivos casan con el patrón");
        }

        // El grep de GNU escribe el mismo aviso en su salida de errores una vez por cada proceso, y la búsqueda lanza varios: sale una
        // vez. Dos distintos salen los dos.
        [Fact]
        public void ErroresRepetidos_SalenUnaVez()
        {
            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, MarcasLecturaFalsas.MotorPrueba + "grep -E\n/srv/a.log\u00001:ERROR d\n", "grep: warning: stray \\ before d\ngrep: warning: stray \\ before d\ngrep: warning: stray \\ before e\n"), MarcasLecturaFalsas.IdPrueba, "ERROR", "/srv", 50, HerramientasSsh.ModoBusquedaEnum.Lineas);

            // Assert
            _ = texto.Should().Contain("salida de errores: grep: warning: stray \\ before d\\ngrep: warning: stray \\ before e]");
        }

        // Al llegar al límite, el script deja de leer la lista de archivos, y el grep que la escribe avisa de la tubería rota si el
        // servidor ignora SIGPIPE, aunque la salida no llegue a su tope de líneas (con contexto): no es un error que contar.
        [Fact]
        public void TuberiaRotaConCodigoCero_NoSale()
        {
            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, MarcasLecturaFalsas.MotorPrueba + "grep -P\n/srv/a.log\u00001:ERROR uno\n", "grep: write error: Broken pipe\n"), MarcasLecturaFalsas.IdPrueba, "ERROR", "/srv", 50, HerramientasSsh.ModoBusquedaEnum.Contexto);

            // Assert
            _ = texto.Should().NotContain("Broken pipe").And.NotContain("Aviso");
        }
    }
}
