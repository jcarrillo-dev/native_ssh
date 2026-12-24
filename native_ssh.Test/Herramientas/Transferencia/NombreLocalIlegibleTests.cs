using System.Diagnostics.CodeAnalysis;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // El nombreLocal de ssh_download_file (y de ssh_upload_file, que resuelve igual dentro de su bandeja) que no se puede ver ni
    // citar: solo de espacios (o de puntos y espacios, que se confunden con '.' y '..'), o con un carácter de control o un
    // separador de línea o de párrafo de Unicode, en cualquiera de sus partes. Se rechaza antes de crear nada en la bandeja, con
    // un texto que dice por qué y que no repite el carácter. Antes, ' ', '. ' y '.\u2028' creaban un archivo con ese nombre.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed class NombreLocalIlegibleTests : IAsyncLifetime
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_nombrelocal_{Guid.NewGuid():N}")).FullName;
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
            Directory.Delete(_directorio, recursive: true);
        }

        public static TheoryData<string, string> Nombres => new()
        {
            { " ", "espacios" },
            { "   ", "espacios" },
            { ". ", "espacios" },
            { " ..", "espacios" },
            { "sub/ /x.bin", "espacios" },
            { "a\u2028b.bin", "U+2028" },
            { ".\u2028", "U+2028" },
            { "a\u2029b.bin", "U+2029" },
            { "a\nb.bin", "U+000A" },
            { "a\rb.bin", "U+000D" },
            { "a\u001b[31mb.bin", "U+001B" },
            { "a\u0085b.bin", "U+0085" },
            { "sub\u0007/x.bin", "U+0007" }
        };

        [Theory]
        [MemberData(nameof(Nombres))]
        public async Task Bajada_ConUnNombreLocalQueNoSeVe_SeRechazaSinCrearNada(string nombre, string motivo)
        {
            // Arrange
            HerramientasSsh h = Crear(out OpcionesNativeSsh opciones);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => h.BajarArchivoAsync("ana@servidor", "/srv/x.bin", nombre, esperarSegundos: 0))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            using (new AssertionScope())
            {
                _ = error.Message.Should().Contain("'nombreLocal'").And.Contain(motivo);
                _ = error.Message.Should().NotContain("\u2028").And.NotContain("\u2029").And.NotContain("\n").And.NotContain("\r").And.NotContain("\u001b").And.NotContain("\u0085").And.NotContain("\u0007");
                string recepcion = Path.Combine(opciones.RutaBandeja!, "recv");
                _ = (Directory.Exists(recepcion) ? Directory.GetFileSystemEntries(recepcion) : []).Should().BeEmpty("no se crea nada en la bandeja");
            }
        }

        [Theory]
        [MemberData(nameof(Nombres))]
        public async Task Subida_ConUnNombreLocalQueNoSeVe_SeRechazaConElMismoMotivo(string nombre, string motivo)
        {
            // Arrange
            HerramientasSsh h = Crear(out _);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => h.SubirArchivoAsync("ana@servidor", nombre, "/srv/x.bin", esperarSegundos: 0))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("'nombreLocal'").And.Contain(motivo).And.NotContain("no se encuentra");
        }

        [Theory]
        [InlineData("a b.bin")]
        [InlineData(" a.bin")]
        [InlineData("ñ.bin")]
        [InlineData(".oculto")]
        public async Task Bajada_ConUnNombreConEspaciosOPuntosQueSeVe_NoSeRechazaPorElNombre(string nombre)
        {
            // Arrange
            HerramientasSsh h = Crear(out _);

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.BajarArchivoAsync("ana@servidor", "/srv/x.bin", nombre, esperarSegundos: 0));

            // Assert
            _ = (error?.Message ?? string.Empty).Should().NotContain("'nombreLocal'", "el nombre se ve y se puede citar: no se rechaza por él, con ninguno de los dos motivos");
        }

        // El carácter que no se ve se dice con su posición (en caracteres, no en unidades UTF-16: «ñ» cuenta uno).
        [Theory]
        [InlineData("a\u2028b.bin", "U+2028", 2)]
        [InlineData("sub\u0007/x.bin", "U+0007", 4)]
        [InlineData("ñé\u0085.bin", "U+0085", 3)]
        public async Task Bajada_ConUnCaracterQueNoSeVe_DiceEnQueCaracter(string nombre, string codigo, int posicion)
        {
            // Arrange
            HerramientasSsh h = Crear(out _);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => h.BajarArchivoAsync("ana@servidor", "/srv/x.bin", nombre, esperarSegundos: 0))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain($"({codigo}, en su carácter {posicion})");
        }


        // Una parte hecha solo de espacios y puntos, con espacios en medio o un punto de más («. .», «... »), también se rechaza:
        // es lo que dice el texto (docs/herramientas.md, «Bandejas locales»), y en Windows sus puntos y espacios finales se
        // quitan y se confundiría con la propia bandeja o con el directorio de arriba.
        [Theory]
        [InlineData(". .")]
        [InlineData("...")]
        [InlineData("... ")]
        [InlineData(" . .")]
        [InlineData("sub/. ./x.bin")]
        public async Task Bajada_ConUnaParteSoloDeEspaciosYPuntos_SeRechaza(string nombre)
        {
            // Arrange
            HerramientasSsh h = Crear(out OpcionesNativeSsh opciones);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => h.BajarArchivoAsync("ana@servidor", "/srv/x.bin", nombre, esperarSegundos: 0))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Message.Should().Contain("'nombreLocal'").And.Contain("espacios");
            string recepcion = Path.Combine(opciones.RutaBandeja!, "recv");
            _ = (Directory.Exists(recepcion) ? Directory.GetFileSystemEntries(recepcion) : []).Should().BeEmpty("no se crea nada en la bandeja");
        }


        // «.» y «..» siguen sin rechazarse por el nombre: se resuelven dentro de la bandeja (lo que haga después la bajada con ellos
        // es otra cosa, y no cambia).
        [Theory]
        [InlineData(".")]
        [InlineData("..")]
        [InlineData("sub/../x.bin")]
        public async Task Bajada_ConPuntoOPuntoPunto_NoSeRechazaPorSerSoloPuntos(string nombre)
        {
            // Arrange
            HerramientasSsh h = Crear(out _);

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.BajarArchivoAsync("ana@servidor", "/srv/x.bin", nombre, esperarSegundos: 0));

            // Assert
            _ = (error?.Message ?? string.Empty).Should().NotContain("hecha solo de espacios");
        }

        private HerramientasSsh Crear(out OpcionesNativeSsh opciones)
        {
            opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns")
            };
            _ = Directory.CreateDirectory(Path.GetDirectoryName(opciones.PrefijoParciales)!);
            _gestor = new(new FabricaFalsa(static c => new($"eco:{c}\n", 0)), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }
    }
}
