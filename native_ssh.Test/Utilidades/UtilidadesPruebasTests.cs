using FluentAssertions;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Utilidades
{
    // Las utilidades de las pruebas no esconden un dato raro: lo que no entienden es un error con el valor.
    public sealed class UtilidadesPruebasTests
    {
        [Theory]
        [InlineData(null, PuertosPruebas.PuertoPruebasPorDefecto)]
        [InlineData("", PuertosPruebas.PuertoPruebasPorDefecto)]
        [InlineData("21022", 21022)]
        public void PuertoPruebas_SinDefinirOConUnNumero(string? valor, int esperado) =>
            _ = PuertosPruebas.PuertoPruebasDe(valor).Should().Be(esperado);

        // Antes, int.TryParse lo cambiaba en silencio por 22022, el bloque que comparten las demás copias.
        [Theory]
        [InlineData("21022 ")]
        [InlineData("2l022")]
        [InlineData("-21022")]
        [InlineData("0")]
        [InlineData("70000")]
        [InlineData("99999999999999999999")]
        public void PuertoPruebas_ValorQueNoEsUnPuerto_ErrorConElValor(string valor)
        {
            // Act
            Action leer = () => PuertosPruebas.PuertoPruebasDe(valor);

            // Assert
            _ = leer.Should().Throw<InvalidOperationException>().WithMessage($"*'{valor}'*");
        }

        [Theory]
        [InlineData("otro:1:2\nana:100000:65536\n", "100000:65533")]
        [InlineData("1000:100000:10\n", "100000:10")]
        [InlineData("ana:100000:0\n", null)]
        [InlineData("otro:x:y\n", null)]
        public void BuscarRango_LaLineaDelUsuario(string contenido, string? esperado) =>
            _ = SudoSimulado.BuscarRango(contenido, "ana", "1000", 65534).Should().Be(esperado);

        // Antes se saltaba la línea y la simulación pasaba a 'unshare -r' sin decir por qué.
        [Theory]
        [InlineData("ana:cien:65536\n")]
        [InlineData("ana:100000:\n")]
        [InlineData("1000:100000:99999999999999999999\n")]
        public void BuscarRango_LineaDelUsuarioQueNoSeEntiende_ErrorConLaLinea(string contenido)
        {
            // Act
            Action buscar = () => SudoSimulado.BuscarRango(contenido, "ana", "1000", 65534);

            // Assert
            _ = buscar.Should().Throw<InvalidOperationException>().WithMessage($"*{contenido.Trim()}*");
        }

        [Fact]
        public void LeerDesbordamiento_SinArchivo65534_ConContenidoQueNoEsUnNumeroError()
        {
            // Arrange
            string ruta = Path.Combine(Path.GetTempPath(), $"ns_desbordamiento_{Guid.NewGuid():N}");

            // Act & Assert
            _ = SudoSimulado.LeerDesbordamiento(ruta).Should().Be(65534);
            try
            {
                File.WriteAllText(ruta, "abc\n");
                Action leer = () => SudoSimulado.LeerDesbordamiento(ruta);
                _ = leer.Should().Throw<InvalidOperationException>().WithMessage("*abc*");
            }
            finally
            {
                File.Delete(ruta);
            }
        }

        // 'unshare --map-users' lanza, antes de crear el espacio de nombres, un proceso auxiliar que espera a que exista. Si
        // el núcleo no deja crearlo (un sandbox que bloquea la llamada), unshare termina con error y el auxiliar queda vivo
        // con la salida heredada: quien la lee hasta el final no termina nunca. Por eso, sin espacios de nombres de usuario,
        // la sonda con rangos no se lanza.
        [Fact]
        public void ElegirMapeo_SinEspaciosDeNombresDeUsuario_ErrorSinLanzarLaSondaConRangos()
        {
            // Arrange
            List<string> sondas = [];

            // Act
            Action elegir = () => SudoSimulado.ElegirMapeo("100000:65533", "100000:65533", argumentos =>
            {
                sondas.Add(string.Join(' ', argumentos));
                return 1;
            });

            // Assert
            _ = elegir.Should().Throw<InvalidOperationException>().WithMessage("*espacios de nombres de usuario sin privilegios*");
            _ = sondas.Should().Equal("-r");
        }

        [Theory]
        [InlineData("100000:65533", "100000:1000", 0, "--map-root-user --map-users 1:100000:65533 --map-groups 1:100000:1000")]
        [InlineData("100000:65533", "100000:1000", 1, "-r")]
        [InlineData(null, "100000:1000", 0, "-r")]
        [InlineData("100000:65533", null, 0, "-r")]
        public void ElegirMapeo_ConEspaciosDeNombresDeUsuario_LosRangosSoloSiLosHayYSuSondaPasa(string? rangoUid, string? rangoGid, int codigoConRangos, string esperado)
        {
            // Act
            string[] mapeo = SudoSimulado.ElegirMapeo(rangoUid, rangoGid, argumentos => argumentos is ["-r"] ? 0 : codigoConRangos);

            // Assert
            _ = string.Join(' ', mapeo).Should().Be(esperado);
        }

        // Un comando que falla ya no devuelve una salida vacía o a medias: excepción con el código y stderr.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void BashLocal_ComandoQueFalla_ErrorConCodigoYStderr()
        {
            // Act
            Action ejecutar = () => BashLocal.Ejecutar("echo salida; echo fallo >&2; exit 3");

            // Assert
            _ = ejecutar.Should().Throw<InvalidOperationException>().WithMessage("*código 3*salida*fallo*");
            _ = BashLocal.EjecutarConCodigo("exit 4").Codigo.Should().Be(4);
            _ = BashLocal.Ejecutar(" echo hola ").Should().Be("hola");
        }
    }
}
