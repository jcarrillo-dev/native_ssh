using FluentAssertions;
using NativeSsh.Comun;

namespace NativeSsh.Test.Herramientas
{
    // A un stderr sin la línea de fin de native_ssh (IsSinFinErrores en el falso) pudo faltarle el final, y lo que lo cita
    // termina en « […]». Esa marca es de native_ssh, no del servidor: llega entera también dentro de un '[Aviso: …]' (sin el
    // escape de ']' del texto del servidor) y tras el acotado, nada que compare o analice el stderr la ve, y un stderr entero
    // que termina en « […]» se escapa como cualquier texto del servidor.
    public sealed partial class HerramientasSshTests
    {
        private const string Marca = " […]";

        [Fact]
        public async Task Search_ErrorIncompletoConResultados_LaMarcaVaEnteraYSinEscapar()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "algo", "incompleto_con_error");

            // Assert
            _ = salida.Should().Be($"archivo.txt:1:coincidencia encontrada\n\n[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: grep: sub/x.txt: Input/output error{Marca}]\n[motor: grep -P]");
        }

        [Fact]
        public async Task Search_ErrorLargoIncompleto_LaMarcaVaTrasElAcotado()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "algo", "incompleto_error_largo");

            // Assert
            _ = salida.Should().Be($"archivo.txt:1:coincidencia encontrada\n\n[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: {ErrorLargo[..1000]}…{Marca}]\n[motor: grep -P]");
        }

        [Fact]
        public async Task Search_CodigoCeroConErroresIncompletos_LaMarcaVaEnteraYSinEscapar()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "algo", "incompleto_codigo_cero");

            // Assert
            _ = salida.Should().Be($"archivo.txt:1:coincidencia encontrada\n\n[Aviso: el motor terminó sin error, pero escribió esto en su salida de errores: grep: aviso: stray \\ before d{Marca}]\n[motor: grep -P]");
        }

        [Fact]
        public async Task Search_ErrorIncompletoSinResultados_ElErrorTerminaEnLaMarca()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.BuscarAsync("servidor", "algo", "incompleto_sin_resultados")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"grep: sub/x.txt: Input/output error{Marca}\n[motor: grep -P]");
        }

        // Un stderr que llegó entero y termina en « […]»: es texto del servidor y se escapa como tal (el ']' dentro del aviso).
        [Fact]
        public async Task Search_ErrorEnteroQueTerminaEnLaMarca_SeEscapaComoTextoDelServidor()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "algo", "marca_del_servidor");

            // Assert
            _ = salida.Should().Be("archivo.txt:1:coincidencia encontrada\n\n[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: grep: sub/x.txt: Input/output error […\\u005D]\n[motor: grep -P]");
        }

        // Con el stderr entero, solo el aviso de la tubería rota en el tope es el corte del límite (no se avisa).
        [Fact]
        public async Task Search_TuberiaRotaEnteraEnElTope_EsElCorteDelLimite()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "valor", "tuberia_rota_entera", maxResultados: 4);

            // Assert
            _ = salida.Should().Contain("[Límite alcanzado: se muestran 4 coincidencias.").And.NotContain("Broken pipe").And.NotContain("[Aviso: la búsqueda terminó con errores");
        }

        // Con un stderr al que pudo faltarle el final no se puede afirmar que fuera solo la tubería rota: se avisa, con la marca.
        [Fact]
        public async Task Search_TuberiaRotaIncompletaEnElTope_AvisaConLaMarca()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "valor", "tuberia_rota_incompleta", maxResultados: 4);

            // Assert
            _ = salida.Should().Contain("[Límite alcanzado: se muestran 4 coincidencias.")
                .And.Contain($"[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: grep: write error: Broken pipe{Marca}]");
        }

        // Lo mismo con el código 1: sin afirmar que fuera solo la tubería rota, tampoco es un error del motor; como con el código
        // 2, los resultados, la línea del límite y el aviso con lo citado y la marca.
        [Fact]
        public async Task Search_TuberiaRotaIncompletaConCodigoUnoEnElTope_AvisaConLaMarca()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "valor", "tuberia_rota_codigo_uno_incompleta", maxResultados: 4);

            // Assert
            _ = salida.Should().StartWith("t1.txt:1:valor 1\n")
                .And.Contain("[Límite alcanzado: se muestran 4 coincidencias.")
                .And.Contain($"[Aviso: la búsqueda terminó con errores, así que pueden faltar coincidencias: grep: write error: Broken pipe{Marca}]");
        }

        // Código 1 en el tope sin nada en stderr, aunque pudiera faltarle el final: el corte del límite. La línea del límite ya
        // dice que puede haber más y las coincidencias que salen son reales: no se afirma nada falso.
        [Fact]
        public async Task Search_SinErroresConCodigoUnoEnElTopeYElStderrIncompleto_EsElCorteDelLimite()
        {
            // Act
            string salida = await _herramientas.BuscarAsync("servidor", "valor", "vacio_codigo_uno_incompleta", maxResultados: 4);

            // Assert
            _ = salida.Should().Contain("[Límite alcanzado: se muestran 4 coincidencias.").And.NotContain("[Aviso: la búsqueda terminó con errores");
        }

        // Con otro texto que la tubería rota en stderr, el código 1 en el tope es el error del motor.
        [Fact]
        public async Task Search_OtroErrorIncompletoConCodigoUnoEnElTope_EsElErrorDelMotor()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.BuscarAsync("servidor", "valor", "otro_error_codigo_uno_incompleta", maxResultados: 4)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"grep: sub/x.txt: Input/output error{Marca}");
        }

        [Fact]
        public async Task ReadFile_ErrorIncompleto_TerminaEnLaMarca()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", "incompleto.txt")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"Error: el archivo no existe: incompleto.txt{Marca}");
        }
    }
}
