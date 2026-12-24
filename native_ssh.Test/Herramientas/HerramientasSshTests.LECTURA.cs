using FluentAssertions;
using System.Linq;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        [Fact]
        public async Task ReadFile_ConMetadatos_DevuelveCabeceraConTotalLineas()
        {
            // Act
            // Simula comando que devuelve cabecera y contenido
            string contenido = await _herramientas.LeerArchivoAsync("servidor", "fichero.txt", lineaInicio: 1, lineaFin: 2);

            // Assert
            _ = contenido.Should().StartWith("[Líneas 1-2 de ");
        }

        [Fact]
        public async Task ReadFile_LecturaExitosa_DevuelveTextoPlano()
        {
            // Act
            string texto = await _herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3);

            // Assert
            _ = texto.Should().Be("[Líneas 1-3 de 10]\nlinea 1\nlinea 2\nlinea 3\n");
        }

        // B.iii: el código 137 (SIGKILL) es «tiempo agotado» solo si de verdad pasó el plazo; antes, un programa que el OOM killer
        // o un 'kill -9' mataban al momento se daba por «no terminó en 60 s».
        [Fact]
        public async Task ReadFile_MuerePorSigkillAntesDelPlazo_NoDiceTiempoAgotado()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", "sigkill.txt"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("SIGKILL").And.Contain("137").And.NotContain("tiempo agotado").And.NotContain("linea 1");
        }

        // El código 143 (SIGTERM) antes del plazo: lo paró otro (un 'kill', la parada del servidor). El error lo dice, como con
        // SIGKILL; antes salía el stderr tal cual, que en ese caso es solo el aviso de bash con el texto interno de la orden.
        [Fact]
        public async Task ReadFile_TerminaPorSigtermAntesDelPlazo_LoDiceYNoDiceTiempoAgotado()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", "sigterm.txt"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("SIGTERM").And.Contain("143").And.NotContain("tiempo agotado").And.NotContain("linea 1");
        }

        // Con el aviso de bash en stderr, el error dice por qué no lo devuelve, en una frase bien cerrada.
        [Fact]
        public async Task ReadFile_TerminaPorSigtermConAvisoEnStderr_NoLoDevuelveYLoDice()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", "sigterm_aviso.txt"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("SIGTERM").And.Contain("Su stderr tampoco").And.NotContain("Terminated").And.NotContain(" .");
        }

        [Fact]
        public async Task ReadFile_TiempoAgotado_CierraElCanalExecYLanzaSinSalidaParcial()
        {
            // Arrange
            HerramientasSsh herramientas = HerramientasConTimeoutCorto();

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync("servidor", "colgado_lectura.txt"))
                .Should().ThrowAsync<NativeSshException>()).Which;
            string siguiente = await herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3);

            // Assert
            _ = error.Message.Should().Contain("tiempo agotado");
            _ = error.Message.Should().NotContain("parcial");
            _ = siguiente.Should().StartWith("[Líneas 1-3 de 10]");
            await EsperasPrueba.EsperarHastaAsync(() => _herramientas.Estado().Sesiones.Single().CanalesExecActivos == 0);
        }

        [Fact]
        public async Task ReadFile_ConComandoColgadoEnElShell_NoEsperaDetras()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(colgado.Id).Salida.Longitud > 0);

            // Act
            string texto = await _herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3).WaitAsync(TimeSpan.FromSeconds(5));
            string busqueda = await _herramientas.BuscarAsync("servidor", "algo").WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = texto.Should().Be("[Líneas 1-3 de 10]\nlinea 1\nlinea 2\nlinea 3\n");
            _ = busqueda.Should().StartWith("archivo.txt:1:coincidencia encontrada");
            _ = _gestor.BuscarPeticion(colgado.Id).Estado.Should().Be(EstadoPeticionEnum.Ejecutando);
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = (await _herramientas.CancelarAsync(colgado.Id).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Cancelado);
        }

        [Fact]
        public async Task ReadFile_DevuelveLaSalidaTalCualConLosRetornosDeCarro()
        {
            // Act
            string texto = await _herramientas.LeerArchivoAsync("servidor", "crlf.txt");

            // Assert
            _ = texto.Should().Be("[Líneas 1-2 de 2]\nuno\r\ndos\r\n");
        }

        [Fact]
        public async Task ReadFile_ContenidoNoUtf8_LoSustituyeYAnadeUnAvisoVisible()
        {
            // Act
            string texto = await _herramientas.LeerArchivoAsync("servidor", "latin1_lectura.txt");
            string valido = await _herramientas.LeerArchivoAsync("servidor", "crlf.txt");

            // Assert
            _ = texto.Should().Be("[Líneas 1-1 de 1]\na\uFFFDo\n[aviso: contenido no UTF-8; bytes inválidos sustituidos por U+FFFD]");
            _ = valido.Should().NotContain("[aviso:");
        }

        [Fact]
        public async Task ReadFile_SalidaConDatosDescartados_LanzaErrorSinDevolverLaCola()
        {
            // Arrange
            (_, GestorSesiones gestor, HerramientasSsh herramientas) = CrearConSalidaPequena();
            await using GestorSesiones gestorLiberable = gestor;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync("servidor", "archivo_enorme.txt", 1, 5000))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("superó");
            _ = error.Message.Should().NotContain("linea 00");
        }

        [Fact]
        public async Task ReadFile_InicioNegativoConLineaFin_LanzaErrorClaro()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", "archivo.txt", -5, 10))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("lineaFin");
            _ = error.Message.Should().Contain("negativo");
        }

        [Fact]
        public async Task ReadFile_InicioNegativo_LeeLasUltimasLineasConTail()
        {
            // Act
            _ = await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", "archivo.txt", -3)).Should().ThrowAsync<NativeSshException>();

            // Assert: el guion falso no simula tail (responde con código 2); basta con el comando enviado.
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains("tail -n 3 -- './archivo.txt'", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("")]
        public async Task ReadFile_RutaVacia_LanzaExcepcion(string ruta)
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", ruta)).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("vacía");
        }

        [Fact]
        public async Task ReadFile_FinMenorQueInicio_LanzaExcepcion()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", "archivo.txt", lineaInicio: 10, lineaFin: 5)).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("no puede ser menor");
        }

        [Fact]
        public async Task ReadFile_FalloCodigoDistintoDeCero_LanzaExcepcion()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", "error.txt")).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Be("Error: el archivo no existe: error.txt");
        }

        // Un fallo de una herramienta de lectura sin nada en stderr: el error (que va también al log) no lleva la salida del
        // script, que puede ser contenido del archivo, sino el código. Antes, sin stderr, el mensaje era el stdout.
        [Fact]
        public async Task LecturaQueFallaSinStderr_ElErrorNoLlevaLaSalida()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.LeerArchivoAsync("servidor", "fallo_sin_stderr.txt")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().NotContain("CONTENIDO_DEL_ARCHIVO").And.Contain("(código 3)");
        }
    }
}
