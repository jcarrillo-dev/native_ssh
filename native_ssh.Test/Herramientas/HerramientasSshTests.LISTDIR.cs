using FluentAssertions;
using NativeSsh.Comun;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        [Fact]
        public async Task ListDir_RutaInexistente_LanzaExcepcion()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.ListarDirectoriosAsync("servidor", "ruta_inexistente")).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("la ruta de exploración no existe");
        }

        [Fact]
        public async Task ListDir_SinSubdirectorios_DevuelveMensajeInformativo()
        {
            // Act
            string resultado = await _herramientas.ListarDirectoriosAsync("servidor", "vacio");

            // Assert
            _ = resultado.Should().Be("No se encontraron subdirectorios en 'vacio'.");
        }

        [Fact]
        public async Task ListDir_ConDirectorios_DevuelveListadoOrdenado()
        {
            // Act
            string resultado = await _herramientas.ListarDirectoriosAsync("servidor", "proyecto");

            // Assert
            _ = resultado.Should().Be("src\nsrc/models\nsrc/views");
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains("find -L . -maxdepth 3 -mindepth 1"));
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains(@"\( -name __pycache__ -o -name .cache \) -prune"));
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains(@"-o \( -name .git -o -name node_modules"));
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains("-o -type d -print"));
        }

        [Fact]
        public async Task ListDir_ConIncluirArchivos_DevuelveArchivosYDirectorios()
        {
            // Act
            string resultado = await _herramientas.ListarDirectoriosAsync("servidor", "proyecto", incluirArchivos: true);

            // Assert
            _ = resultado.Should().Contain("Program.cs");
            _ = resultado.Should().Contain("src");
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains(@"\( -name __pycache__ -o -name .cache \) -prune"));
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains(@"-o \( -name .git -o -name node_modules"));
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains("-o -print0 2>&8"));
            _ = _fabrica.Ultima!.Comandos.Should().NotContain("-type d -print");
        }

        [Fact]
        public async Task ListDir_ConMarcadores_MuestraMarcadoresYPrune()
        {
            // Act
            string resultado = await _herramientas.ListarDirectoriosAsync("servidor", "marcadores");

            // Assert
            _ = resultado.Should().Contain(".git");
            _ = resultado.Should().Contain("node_modules");
            _ = resultado.Should().Contain("src");
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains(@"-o \( -name .git -o -name node_modules -o -name .venv"));
        }

        [Fact]
        public async Task ListDir_ConIncluirArchivos_VacioDevuelveElementos()
        {
            // Act
            string resultado = await _herramientas.ListarDirectoriosAsync("servidor", "vacio", incluirArchivos: true);

            // Assert
            _ = resultado.Should().Be("No se encontraron elementos en 'vacio'.");
        }
    }
}
