using FluentAssertions;
using System.Linq;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public async Task Stat_RutaVacia_LanzaExcepcion(string? ruta)
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.ConsultarMetadatosAsync("servidor", ruta!)).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("La ruta no puede estar vacía");
        }

        [Fact]
        public async Task Stat_ArchivoInexistente_DevuelveExisteFalse()
        {
            // Act
            ResultadoMetadatos resultado = await _herramientas.ConsultarMetadatosAsync("servidor", "no_existe.txt");

            // Assert
            _ = resultado.Existe.Should().BeFalse();
            _ = resultado.Ruta.Should().Be("no_existe.txt");
            _ = resultado.Mensaje.Should().Contain("no existe");
        }

        // Un tamaño que no es un número no pasa por 0 bytes: es un error con lo que dio stat.
        [Fact]
        public async Task Stat_ConUnTamanoIlegible_DaErrorConLoQueDioStat()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.ConsultarMetadatosAsync("servidor", "tamano_ilegible")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("'12x'").And.Contain("archivo regular|12x|644|2026-10-05 01:00:00|ana:devs:");
        }

        // Dueño y grupo con '|' (y la fecha de 'stat -f', con ':'), de un enlace: cada uno entero en su campo, y su destino
        // detrás, también entero.
        [Fact]
        public async Task Stat_DuenoYGrupoConBarra_SalenEnterosEnSuCampo()
        {
            // Act
            ResultadoMetadatos resultado = await _herramientas.ConsultarMetadatosAsync("servidor", "nombres_con_barra");

            // Assert
            _ = (resultado.Tipo, resultado.TamanoBytes, resultado.Permisos, resultado.UltimaModificacion).Should().Be(("enlace simbólico", 12L, "777", "Dec 11 00:02:54 2026"));
            _ = (resultado.Propietario, resultado.Grupo, resultado.DestinoEnlace).Should().Be(("an|a x", "de|vs|", "/etc/x|y:z"));
        }

        // Lo que no se puede separar sin ambigüedad (un ':' de más, un salto de línea que corta el grupo, sin el ':' del final:
        // nombres de otra fuente de cuentas, como LDAP) es un error que lo dice y cita lo que dio stat, nunca campos corridos.
        [Theory]
        [InlineData("dueno_ambiguo", "'a:b:c:'")]
        [InlineData("grupo_cortado", "'ana:de'")]
        [InlineData("sin_terminador", "'ana:devs'")]
        public async Task Stat_DuenoYGrupoAmbiguos_DaUnErrorQueLoDice(string ruta, string cita)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.ConsultarMetadatosAsync("servidor", ruta)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("stat dio un dueño y un grupo que no se pueden separar sin ambigüedad").And.Contain(cita);
        }

        // Lo que sigue a la línea de stat no casa con el tipo (un enlace sin su destino: sin la marca del destino, o con ella y
        // sin la línea de readlink detrás; un destino en algo que no es un enlace; un readlink que falló): es un error que lo dice
        // y manda volver a consultar la ruta, nunca un destino null o a medias dado por bueno. Pasa si la ruta cambia entre las
        // comprobaciones del script (una carrera).
        [Theory]
        [InlineData("enlace_sin_destino", "es un enlace simbólico, pero no llegó su destino. Puede que lo cambiaran mientras se consultaba: vuelve a consultar la ruta.")]
        [InlineData("destino_sin_enlace", "su tipo es 'archivo regular', pero detrás llegó '/etc/x\\n', que no corresponde a ese tipo. Puede que lo cambiaran mientras se consultaba: vuelve a consultar la ruta.")]
        [InlineData("readlink_fallido", "es un enlace simbólico, pero no se pudo leer su destino ('readlink: /srv/x: No such file or directory\\n'). Puede que lo cambiaran o lo borraran mientras se consultaba: vuelve a consultar la ruta.")]
        [InlineData("marca_sin_destino", "es un enlace simbólico, pero no se pudo leer su destino (''). Puede que lo cambiaran o lo borraran mientras se consultaba: vuelve a consultar la ruta.")]
        public async Task Stat_EnlaceAMedias_DaUnErrorQueLoDice(string ruta, string esperado)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.ConsultarMetadatosAsync("servidor", ruta)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"Error al consultar metadatos de '{ruta}': {esperado}");
        }

        // Un nombre de otra fuente de cuentas con ':' y un salto de línea detrás pasa la comprobación de la primera línea (acaba en
        // ':' con dos ':'), pero stat da más de una línea: es un error que lo dice. Antes lo de detrás del salto se tomaba por el
        // resto, y llegaba a falsificar el destino de un enlace.
        [Theory]
        [InlineData("grupo_con_destino")]
        [InlineData("dueno_con_salto")]
        [InlineData("enlace_con_grupo_falso")]
        public async Task Stat_NombreConSaltoDeLinea_DaUnErrorQueLoDice(string ruta)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.ConsultarMetadatosAsync("servidor", ruta)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith($"Error al consultar metadatos de '{ruta}': stat dio más de una línea (");
        }

        // stat acaba su línea con un salto: sin él, la línea no es la que da stat (cortada, o de otro programa), y es el error del
        // formato. Antes se daba por buena.
        [Fact]
        public async Task Stat_LineaSinSuSalto_DaElErrorDelFormato()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.ConsultarMetadatosAsync("servidor", "linea_sin_salto")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be("Error al consultar metadatos de 'linea_sin_salto': stat no dio los metadatos en el formato esperado (puede que no exista en el servidor o que fallara: sus errores no se recogen).");
        }

        [Fact]
        public async Task Stat_ArchivoExistente_DevuelveMetadatosJson()
        {
            // Act
            ResultadoMetadatos resultado = await _herramientas.ConsultarMetadatosAsync("servidor", "archivo.txt");

            // Assert: contrato estructurado (no un JSON serializado dentro de un string).
            _ = resultado.Should().Be(new ResultadoMetadatos("archivo.txt", true, null, "archivo regular", 2048, "2 KiB", "644", "2026-10-05 01:00:00", "ana", "devs", null));
            string json = JsonSerializer.Serialize(resultado, ContextoJsonNativeSsh.OpcionesHerramientas);
            _ = json.Should().Contain("\"tamanoBytes\":2048").And.Contain("\"propietario\":\"ana\"").And.NotContain("destinoEnlace");

            // El tipo lo calcula el script con test (valores fijos), no sale del texto de stat (%F, %HT), que depende del idioma.
            string comando = _fabrica.Ultima!.Comandos.Single(c => c.Contains("stat -c", StringComparison.Ordinal));
            _ = comando.Should().Contain("elif [ -f \"$1\" ]; then tipo='archivo regular'").And.Contain("printf '%s|' \"$tipo\"").And.Contain("metadatos './archivo.txt' 'archivo.txt' 2>&1");
            _ = comando.Should().NotContain("%F").And.NotContain("%HT");
        }

        // Sin los metadatos de 'stat' (no existe o falló en el servidor, con sus errores a
        // /dev/null) la función del script sigue saliendo con 0; el error no dice que stat «terminó bien», que era falso.
        [Fact]
        public async Task Stat_SinLosMetadatosDeStat_ElErrorNoDiceQueTerminoBien()
        {
            // Act
            CallToolResult respuesta = await _herramientas.ConsultarMetadatosHerramientaAsync("servidor", rutas: ["sin_stat"]);

            // Assert
            string texto = string.Join("\n", respuesta.Content.OfType<TextContentBlock>().Select(b => b.Text));
            _ = texto.Should().Contain("stat no dio los metadatos").And.NotContain("terminó bien").And.NotContain("código 0");
        }

        // Punto 3 de la v2.5: ssh_stat con 'rutas' da una entrada por ruta en el orden pedido, en un solo canal; la de una ruta
        // que falla lleva 'error' y las demás siguen.
        [Fact]
        public async Task Stat_VariasRutas_UnaEntradaPorRutaEnOrdenYElErrorDeUnaNoCortaLasDemas()
        {
            // Act
            CallToolResult respuesta = await _herramientas.ConsultarMetadatosHerramientaAsync("servidor", rutas: ["enlace.txt", "no_existe.txt", "fichero_invalido", "archivo.txt", "archivo.txt"]);

            // Assert
            _ = respuesta.IsError.Should().NotBe(true);
            string texto = ((TextContentBlock)respuesta.Content.Single()).Text;
            ResultadoMetadatosVarios varios = JsonSerializer.Deserialize<ResultadoMetadatosVarios>(texto, ContextoJsonNativeSsh.OpcionesHerramientas)!;
            _ = varios.Entradas.Select(e => e.Ruta).Should().Equal("enlace.txt", "no_existe.txt", "fichero_invalido", "archivo.txt", "archivo.txt");
            _ = varios.Entradas[0].DestinoEnlace.Should().Be("/etc/real.conf");
            _ = varios.Entradas[1].Existe.Should().BeFalse();
            _ = varios.Entradas[1].Error.Should().BeNull();
            _ = varios.Entradas[2].Existe.Should().BeNull();
            _ = varios.Entradas[2].Error.Should().Be("error en stat");
            _ = varios.Entradas[3].Should().Be(new ResultadoMetadatos("archivo.txt", true, null, "archivo regular", 2048, "2 KiB", "644", "2026-10-05 01:00:00", "ana", "devs", null));
            _ = texto.Should().StartWith("{\"entradas\":[");
            _ = _fabrica.Ultima!.Comandos.Count(c => c.Contains("stat -c", StringComparison.Ordinal)).Should().Be(1, "un solo canal para todas");
        }

        // Con 'ruta', la respuesta de siempre: el mismo JSON que ResultadoMetadatos, y un error de la ruta es un error.
        [Fact]
        public async Task Stat_UnaRuta_ElMismoJsonDeSiempre()
        {
            // Act
            CallToolResult respuesta = await _herramientas.ConsultarMetadatosHerramientaAsync("servidor", "archivo.txt");

            // Assert
            _ = ((TextContentBlock)respuesta.Content.Single()).Text.Should().Be(JsonSerializer.Serialize(new ResultadoMetadatos("archivo.txt", true, null, "archivo regular", 2048, "2 KiB", "644", "2026-10-05 01:00:00", "ana", "devs", null), ContextoJsonNativeSsh.OpcionesHerramientas));
            _ = await FluentActions.Awaiting(() => _herramientas.ConsultarMetadatosHerramientaAsync("servidor", "fichero_invalido")).Should().ThrowAsync<NativeSshException>().WithMessage("error en stat");
        }

        [Theory]
        [InlineData(0)]
        [InlineData(51)]
        public async Task Stat_RutasFueraDelTope_ErrorSinEnviar(int cuantas)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ConsultarMetadatosHerramientaAsync("servidor", rutas: [.. Enumerable.Repeat("a", cuantas)])).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("entre 1 y 50");
            _ = _fabrica.Ultima.Should().BeNull("no se ha conectado");
        }

        [Fact]
        public async Task Stat_RutaYRutas_ErrorSinEnviar()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ConsultarMetadatosHerramientaAsync("servidor", "a", ["b"])).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith("Pasa 'ruta' (una) o 'rutas' (varias), no las dos.");
        }

        [Fact]
        public async Task Stat_RutasConUnaVacia_ErrorSinEnviar() =>
            _ = (await FluentActions.Awaiting(() => _herramientas.ConsultarMetadatosHerramientaAsync("servidor", rutas: ["a", ""])).Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("La ruta 2 de 'rutas' está vacía");

        [Fact]
        public async Task Stat_EnlaceSimbolico_DevuelveDestinoEnlace()
        {
            // Act
            ResultadoMetadatos resultado = await _herramientas.ConsultarMetadatosAsync("servidor", "enlace.txt");

            // Assert
            _ = resultado.Tipo.Should().Be("enlace simbólico");
            _ = resultado.DestinoEnlace.Should().Be("/etc/real.conf");
            _ = resultado.Propietario.Should().Be("ana");
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains("readlink --", StringComparison.Ordinal));
        }
    }
}
