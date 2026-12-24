using FluentAssertions;
using System.Linq;
using NativeSsh.Comun;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public async Task Find_PatronVacio_LanzaExcepcion(string? patron)
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.BuscarPorNombreAsync("servidor", patron!)).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("El patrón de búsqueda no puede estar vacío");
        }

        [Fact]
        public async Task Find_SinResultados_DevuelveMensajeInformativo()
        {
            // Act
            string resultado = await _herramientas.BuscarPorNombreAsync("servidor", "sin_coincidencias");

            // Assert
            _ = resultado.Should().Be("No se encontraron elementos que coincidan con 'sin_coincidencias' en '.'.");
        }

        [Fact]
        public async Task Find_ConResultados_DevuelveRutasOrdenadas()
        {
            // Act
            string resultado = await _herramientas.BuscarPorNombreAsync("servidor", "*.service");

            // Assert
            _ = resultado.Should().Be("app.service\nnginx.conf");
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains("-name '*.service'"));
        }

        [Theory]
        [InlineData(".git", ".git")]
        [InlineData("node_modules", "node_modules")]
        [InlineData("__pycache__", "__pycache__")]
        [InlineData(".venv", ".venv")]
        public async Task Find_CarpetasExcluidas_DevuelveCarpetaYComandoContienePrintPrune(string patron, string esperado)
        {
            // Act
            string resultado = await _herramientas.BuscarPorNombreAsync("servidor", patron, tipo: "dir");

            // Assert
            _ = resultado.Should().Be(esperado);
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains("-print0 -prune"));
        }

        [Fact]
        public async Task Find_ArchivosNormales_ExcluyeCarpetasPodadas()
        {
            // Act
            string resultado = await _herramientas.BuscarPorNombreAsync("servidor", "*.cs", tipo: "file");

            // Assert
            _ = resultado.Should().Contain("Program.cs");
            _ = resultado.Should().NotContain("node_modules");
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains("-print0 -prune"));
        }

        // Un tipo que no es 'file', 'dir' (o 'directory') ni 'all' es un error, no una búsqueda de archivos.
        [Theory]
        [InlineData("directorio")]
        [InlineData("f")]
        [InlineData(" dir")]
        public async Task Find_TipoDesconocido_LanzaErrorSinBuscar(string tipo)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.BuscarPorNombreAsync("servidor", "*.txt", tipo: tipo))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"Tipo '{tipo}' no válido: usa 'file', 'dir' (o 'directory') o 'all', sin distinguir mayúsculas.");
            _ = _fabrica.Ultima.Should().BeNull();
        }

        // El tipo no distingue mayúsculas y admite 'directory' como sinónimo de 'dir': la descripción del parámetro lo dice,
        // igual que el valor por defecto y que cualquier otro valor da error.
        [Theory]
        [InlineData("FILE", "-type f ")]
        [InlineData("Dir", "-type d ")]
        [InlineData("directory", "-type d ")]
        [InlineData("ALL", null)]
        public async Task Find_TipoEnMayusculasOSinonimo_SeAceptaComoDiceSuDescripcion(string tipo, string? filtro)
        {
            // Act
            _ = await _herramientas.BuscarPorNombreAsync("servidor", "*.service", tipo: tipo);
            string descripcion = typeof(HerramientasSsh).GetMethod(nameof(HerramientasSsh.BuscarPorNombreAsync))!.GetParameters().Single(p => p.Name == "tipo")
                .GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false).Cast<System.ComponentModel.DescriptionAttribute>().Single().Description;

            // Assert
            string comando = _fabrica.Ultima!.Comandos.Single(c => c.Contains("-name '*.service'", StringComparison.Ordinal));
            _ = filtro is null
                ? comando.Should().NotContain("-type ")
                : comando.Should().Contain(filtro);
            _ = descripcion.Should().Contain("'directory'").And.Contain("sin distinguir mayúsculas").And.Contain("Por defecto (o vacío), 'file'").And.Contain("Otro valor").And.Contain("da error");
        }
    }
}
