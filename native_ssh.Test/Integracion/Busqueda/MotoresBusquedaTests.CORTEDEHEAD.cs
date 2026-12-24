using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // head cuenta líneas, no coincidencias. Con nombres de varias líneas, puede cortar justo al final de un registro:
    // la salida pasa del tope aunque el último registro esté entero, y la respuesta tiene que decir que hay más
    // (aviso de límite), igual con los cuatro motores. Y un nombre que imita el aviso de rg y cae en el corte no se toma
    // por el aviso: se descarta como un trozo cortado.
    public sealed partial class MotoresBusquedaTests
    {
        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void CorteDeHeadAlFinalDeUnRegistro_AvisaDelLimite(string motor)
        {
            // Arrange: cuatro archivos con un salto en el nombre (dos líneas cada uno); limite 4 (tope 5 líneas; head deja pasar
            // 6, justo tres registros enteros).
            Instalar(motor);
            Escribir(Path.Combine("h3", "a\nb"), "ERROR 1");
            Escribir(Path.Combine("h3", "c\nd"), "ERROR 2");
            Escribir(Path.Combine("h3", "e\nf"), "ERROR 3");
            Escribir(Path.Combine("h3", "g\nh"), "ERROR 4");
            (int codigo, string salida, string errores) = EjecutarConErrores(HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, "ERROR", "h3", null, 4));

            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(codigo, salida, errores), MarcasLecturaFalsas.IdPrueba, "ERROR", "h3", 4, tope: HerramientasSsh.TopeLineas(4, 0, false));

            // Assert: se ven tres (seis líneas de head) y el aviso de límite lo dice.
            string[] lineas = texto[..texto.IndexOf("\n\n", StringComparison.Ordinal)].Split('\n');
            _ = lineas.Should().HaveCount(3).And.OnlyContain(l => l.StartsWith("\"h3/", StringComparison.Ordinal));
            _ = texto.Should().Contain("\n\n[Puede haber más coincidencias de las 3 que se muestran:");
        }

        // Con menos coincidencias que el límite, una salida que llega justo al tope de head por los nombres
        // de varias líneas no puede distinguirse de una cortada; la respuesta no dice «Límite alcanzado» (falso: no se llegó al
        // límite de coincidencias), sino que puede haber más.
        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void SalidaJustoEnElTopeConMenosCoincidenciasQueElLimite_NoDiceLimiteAlcanzado(string motor)
        {
            // Arrange: tres archivos con un salto en el nombre (seis líneas, justo las que deja pasar head con limite 4) y nada más.
            Instalar(motor);
            Escribir(Path.Combine("h4", "a\nb"), "ERROR 1");
            Escribir(Path.Combine("h4", "c\nd"), "ERROR 2");
            Escribir(Path.Combine("h4", "e\nf"), "ERROR 3");
            (int codigo, string salida, string errores) = EjecutarConErrores(HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, "ERROR", "h4", null, 4));

            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(codigo, salida, errores), MarcasLecturaFalsas.IdPrueba, "ERROR", "h4", 4, tope: HerramientasSsh.TopeLineas(4, 0, false));

            // Assert
            string[] lineas = texto[..texto.IndexOf("\n\n", StringComparison.Ordinal)].Split('\n');
            _ = lineas.Should().HaveCount(3);
            _ = texto.Should().NotContain("Límite alcanzado").And.Contain("\n\n[Puede haber más coincidencias de las 3 que se muestran:");
        }

        [Fact]
        public void AvisoDeRgImitadoJustoEnElTope_SeDescartaYAvisaDelLimite()
        {
            // Arrange: lo que deja head (tope 4; deja pasar 5 líneas) de 'r3/x⏎y' y del nombre 'r3/x⏎y: WARNING …⏎zzz⏎www',
            // cortado en su tercera línea.
            const string Salida = MarcasLecturaFalsas.MotorPrueba + "rg\nr3/x\ny\u00001:ERROR x\nr3/x\ny: WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 3)\nzzz\n";

            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, Salida, string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", "r3", 3, tope: HerramientasSsh.TopeLineas(3, 0, false));

            // Assert
            _ = texto.Should().Be("\"r3/x\\ny\":1:ERROR x\n\n[Puede haber más coincidencias de las 1 que se muestran: la salida del servidor llegó a su tope de líneas (los nombres con saltos de línea y los avisos de rg también ocupan líneas). Refina el patrón o subdirectorio para acotar la búsqueda.]\n[motor: rg]");
        }

        // Con la salida en el tope, el código 1 es el corte de head solo si stderr está vacío o trae solo el aviso de la
        // tubería rota (rg sale con 1, callado, cuando head cierra). Otro texto en stderr no se descarta: sale en la respuesta.
        // Ningún motor real da 1 con salida y otro aviso en stderr, así que se le da a InterpretarBusqueda directamente.
        [Fact]
        public void CodigoUnoEnElTopeConOtroAvisoEnStderr_ElAvisoSaleEnLaRespuesta()
        {
            // Arrange: lo que deja head con limite 4 (tope 5; deja pasar 6 líneas) y una línea de stderr de otra cosa.
            const string Salida = MarcasLecturaFalsas.MotorPrueba + "rg\nt/a\u00001:valor 1\nt/a\u00002:valor 2\nt/a\u00003:valor 3\nt/a\u00004:valor 4\nt/a\u00005:valor 5\nt/a\u00006:valor 6\n";
            const string Errores = "rg: t/b: Input/output error (os error 5)\n";

            // Act
            string respuesta;
            try
            {
                respuesta = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(1, Salida, Errores), MarcasLecturaFalsas.IdPrueba, "valor", "t", 4, tope: HerramientasSsh.TopeLineas(4, 0, false));
            }
            catch (NativeSshException ex)
            {
                respuesta = ex.Message;
            }

            // Assert
            _ = respuesta.Should().Contain("t/b: Input/output error (os error 5)");
        }

        // La otra mitad: con solo el aviso de la tubería rota en stderr, el código 1 en el tope sí es el corte del límite.
        [Fact]
        public void CodigoUnoEnElTopeConSoloLaTuberiaRota_EsElCorteDelLimite()
        {
            // Arrange: lo que deja head con limite 4 (tope 5; deja pasar 6 líneas) y solo el aviso de la tubería rota.
            const string Salida = MarcasLecturaFalsas.MotorPrueba + "rg\nt/a\u00001:valor 1\nt/a\u00002:valor 2\nt/a\u00003:valor 3\nt/a\u00004:valor 4\nt/a\u00005:valor 5\nt/a\u00006:valor 6\n";
            const string Errores = "rg: write error: Broken pipe\n";

            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(1, Salida, Errores), MarcasLecturaFalsas.IdPrueba, "valor", "t", 4, tope: HerramientasSsh.TopeLineas(4, 0, false));

            // Assert
            _ = texto.Should().Contain("[Límite alcanzado: se muestran 4 coincidencias.").And.NotContain("Broken pipe").And.NotContain("[Aviso: la búsqueda terminó con errores");
        }
    }
}
