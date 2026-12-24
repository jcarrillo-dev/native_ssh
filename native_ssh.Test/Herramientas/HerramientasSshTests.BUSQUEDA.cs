using FluentAssertions;
using System.Text;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        // Sin grep de GNU el recorrido con find sale con 0 aunque no encuentre nada: una salida vacía es «sin coincidencias»
        // (nunca un resultado en blanco ni un error).
        [Fact]
        public async Task Buscar_SalidaVaciaConCodigoCero_SinCoincidencias()
        {
            // Act
            string resultado = await _herramientas.BuscarAsync("servidor", "vacio_con_find");

            // Assert
            _ = resultado.Should().Be("No se encontraron coincidencias para el patrón: 'vacio_con_find' en '.'.\n\n[motor: grep -E]");
        }

        [Theory]
        [InlineData("")]
        public async Task Search_PatronVacio_LanzaExcepcion(string patron)
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.BuscarAsync("servidor", patron)).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("patrón de búsqueda no puede estar vacío");
        }

        [Fact]
        public async Task Search_SinCoincidencias_DevuelveMensajeInformativoSinError()
        {
            // Act
            string resultado = await _herramientas.BuscarAsync("servidor", "sin_coincidencias");

            // Assert
            _ = resultado.Should().Be("No se encontraron coincidencias para el patrón: 'sin_coincidencias' en '.'.\n\n[motor: grep -P]");
        }

        [Fact]
        public async Task Search_ConCoincidencias_DevuelveTextoFiltrado()
        {
            // Act
            string resultado = await _herramientas.BuscarAsync("servidor", "algo");

            // Assert
            _ = resultado.Should().Be("archivo.txt:1:coincidencia encontrada\n\n[motor: grep -P]");
        }

        [Fact]
        public async Task Search_LimiteAlcanzado_AnexaAviso()
        {
            // Act
            string resultado = await _herramientas.BuscarAsync("servidor", "muchas_coincidencias", maxResultados: 3);

            // Assert
            _ = resultado.Should().Contain("[Límite alcanzado: se muestran 3 coincidencias.");
            _ = resultado.Should().Contain("coincidencia 3");
            _ = resultado.Should().NotContain("coincidencia 4");
            _ = resultado.Should().EndWith("Refina el patrón o subdirectorio para acotar la búsqueda.]\n[motor: grep -P]");
        }

        [Fact]
        public async Task Search_RutaInexistente_LanzaExcepcion()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.BuscarAsync("servidor", "algo", "ruta_inexistente")).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("la ruta de búsqueda no existe");
        }

        [Fact]
        public async Task Search_FalloGrep_LanzaExcepcion()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.BuscarAsync("servidor", "error_fatal")).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("error de sintaxis");
            _ = error.Message.Should().Contain("[motor: grep -P]");
            _ = error.Message.Should().NotContain("__NS_");
        }

        // Código 2 con resultados y con stderr: el motor falló en parte del árbol. Se dan los resultados con un aviso de que
        // pueden faltar coincidencias y el error, en vez de descartarlo.
        [Fact]
        public async Task Search_ErrorConResultados_AvisaDeQueElResultadoPuedeSerParcial()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "algo", "parcial_con_error");

            // Assert
            _ = salida.Should().StartWith("archivo.txt:1:coincidencia encontrada\n")
                .And.Contain("pueden faltar coincidencias")
                .And.Contain("grep: sub/x.txt: Input/output error")
                .And.EndWith("[motor: grep -P]");
        }

        // Un 2 sin stderr (los errores que -s/--no-messages callan, como archivos ilegibles) también avisa, sin detalle: algo
        // no se pudo leer y pueden faltar coincidencias.
        [Fact]
        public async Task Search_CodigoDosSinErroresConResultados_AvisaSinDetalle()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "algo", "parcial_sin_error");

            // Assert
            _ = salida.Should().Be($"archivo.txt:1:coincidencia encontrada\n\n{AvisoCodigoDosSinDetalle}\n[motor: grep -P]");
        }

        [Fact]
        public async Task Search_CodigoDosSinErroresNiResultados_DiceQueNoHayCoincidenciasYAvisaSinDetalle()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "algo", "vacio_codigo_dos");

            // Assert
            _ = salida.Should().Be($"No se encontraron coincidencias para el patrón: 'algo' en 'vacio_codigo_dos'.\n\n{AvisoCodigoDosSinDetalle}\n[motor: grep -P]");
        }

        private const string AvisoCodigoDosSinDetalle = "[Aviso: el motor terminó con código 2 sin mostrar el error (calla así los archivos o directorios que no puede leer, p. ej. por permisos), así que pueden faltar coincidencias.]";

        // El stderr del aviso se acota a sus primeros 1000 caracteres, con «…».
        [Fact]
        public async Task Search_ErrorLargoConResultados_AcotaElErrorA1000Caracteres()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "algo", "parcial_error_largo");

            // Assert
            _ = salida.Should().Be($"archivo.txt:1:coincidencia encontrada\n\n[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: {ErrorLargo[..1000]}…]\n[motor: grep -P]");
        }

        // Si el carácter 1000 es la primera mitad de un par sustituto, el corte se queda en 999 (no deja medio emoji).
        [Fact]
        public async Task Search_ErrorConUnEmojiEnElCorte_NoParteElParSustituto()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "algo", "parcial_error_emoji");

            // Assert
            _ = salida.Should().Be($"archivo.txt:1:coincidencia encontrada\n\n[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: {ErrorConEmojiEnElCorte[..999]}…]\n[motor: grep -P]");
            _ = salida.EnumerateRunes().Should().NotContain(Rune.ReplacementChar);
        }

        // Con el límite alcanzado y errores, salen los dos avisos.
        [Fact]
        public async Task Search_ErrorConElLimiteAlcanzado_DaLosDosAvisos()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "algo", "parcial_limite", maxResultados: 2);

            // Assert
            _ = salida.Should().Be("a.txt:1:uno\nb.txt:2:dos\n\n[Límite alcanzado: se muestran 2 coincidencias. Refina el patrón o subdirectorio para acotar la búsqueda.]\n[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: grep: sub/x.txt: Input/output error]\n[motor: grep -P]");
        }

        [Theory]
        [InlineData("py", "--include='*.py'")]
        [InlineData(".ts", "--include='*.ts'")]
        [InlineData("*.json", "--include='*.json'")]
        public async Task Search_ConExtension_IncluyeFlagInclude(string extension, string esperado)
        {
            // Act
            _ = await _herramientas.BuscarAsync("servidor", "patron", extension: extension);

            // Assert
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains(esperado));
        }

        [Fact]
        public async Task Busqueda_ContarConContexto_ErrorSinEnviar()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.BuscarAsync("servidor", "x", contexto: 2, contar: true)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith("contexto no se combina con contar=true");
            _ = _fabrica.Ultima.Should().BeNull();
        }

        [Fact]
        public async Task Busqueda_ContextoYTopePorArchivoFueraDeRango_SeAcotan()
        {
            // Act
            _ = await _herramientas.BuscarAsync("servidor", "x", maxPorArchivo: 999, contexto: 25);

            // Assert
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains("-C 10 -m 200", StringComparison.Ordinal));
        }

        // La extensión no se recorta: un CR, NEL, LS, tabulador o espacio en un extremo forma parte del filtro, y una
        // extensión de solo blancos también es un filtro.
        [Theory]
        [InlineData("txt\r")]
        [InlineData("txt ")]
        [InlineData(" txt")]
        [InlineData("txt\t")]
        [InlineData("txt\u2028")]
        [InlineData("\u0085txt")]
        [InlineData(" ")]
        public void Search_ExtensionConBlancosOSeparadoresEnLosExtremos_LlegaTalCualAlFiltro(string extension)
        {
            // Act
            string comando = HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, "patron", ".", extension, 50);

            // Assert
            _ = comando.Should().Contain($"-g '*.{extension}' ").And.Contain($"--include='*.{extension}' ");
        }
    }
}
