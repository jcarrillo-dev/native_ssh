using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Integracion.Escritura
{
    // Saltos de línea de ssh_replace_file_content contra el sshd local: un archivo que mezcla CRLF y LF da error sin 'saltos'
    // y, con 'saltos', se convierte entero y se reemplaza en la misma escritura; las líneas del rango se numeran como en
    // ssh_read_file; sin conversión, nada fuera de la coincidencia cambia, byte a byte; saltos='lf' no deja un CRLF por un '\r'
    // de contenido delante; la respuesta avisa si el resultado supera el límite de edición. Y el recuento de saltos de
    // ssh_write_file al anexar tras un '\r' final.
    [Collection(ColeccionSshdAislado.Nombre)]
    [Trait("Categoria", "Integracion")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ReemplazoSaltosTests : IAsyncLifetime
    {
        private static readonly byte[] Bom = [0xEF, 0xBB, 0xBF];

        private readonly SshdLocal _sshd;
        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;
        private readonly string _directorio = Path.Combine(Path.GetTempPath(), $"ns_saltos_{Guid.NewGuid():N}");

        public ReemplazoSaltosTests(SshdLocalAislado aislado)
        {
            SshdLocal sshd = aislado.Sshd;
            _sshd = sshd;
            _ = Directory.CreateDirectory(_directorio);
            OpcionesNativeSsh opciones = sshd.Opciones();
            _gestor = new GestorSesiones(sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        private string Destino => _sshd.Destino.Clave;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                await _gestor.DisposeAsync();
            }
            finally
            {
                if (Directory.Exists(_directorio))
                    Directory.Delete(_directorio, recursive: true);
            }
        }

        private string Crear(string nombre, byte[] contenido)
        {
            string ruta = Path.Combine(_directorio, nombre);
            File.WriteAllBytes(ruta, contenido);
            return ruta;
        }

        private static byte[] ConBom(string texto) => [.. Bom, .. Encoding.UTF8.GetBytes(texto)];

        // Sin conversión (archivo uniforme CRLF, con BOM, un '\r' suelto, separadores raros y sin salto final), lo de fuera de
        // la coincidencia queda igual byte a byte.
        [Fact]
        public async Task SinSaltos_ArchivoCrlf_FueraDeLaCoincidenciaNadaCambia()
        {
            // Arrange
            const string Antes = "cabecera\r\nuno \u0085 dos\rsuelto\r\n";
            const string Despues = "\r\ncola\f\u2028fin sin salto";
            string archivo = Crear("crlf.txt", ConBom(Antes + "objetivo" + Despues));

            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "objetivo", "nuevo\nvarias");

            // Assert
            _ = File.ReadAllBytes(archivo).Should().Equal(ConBom(Antes + "nuevo\r\nvarias" + Despues));
            _ = resultado.Mensaje.Should().Contain("salto de línea: CRLF)");
        }

        // Archivo mixto con BOM y sin salto final: sin 'saltos', error y el archivo intacto; con 'saltos', todo el archivo pasa
        // a ese salto (el '\r' suelto no se toca) y se reemplaza, en una escritura.
        [Theory]
        [InlineData("crlf", "a\r\nB1\r\nB2\r\nc\rx\r\nd sin salto", "2 saltos LF convertidos a CRLF")]
        [InlineData("lf", "a\nB1\nB2\nc\rx\nd sin salto", "1 salto CRLF convertido a LF")]
        public async Task ArchivoMixto_SinSaltosError_ConSaltosConvierteYReemplaza(string saltos, string esperado, string conversion)
        {
            // Arrange
            byte[] original = ConBom("a\r\nb\nc\rx\nd sin salto");
            string archivo = Crear("mixto.txt", original);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "b", "B1\nB2"))
                .Should().ThrowAsync<NativeSshException>()).Which;
            byte[] trasError = File.ReadAllBytes(archivo);
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "b", "B1\nB2", saltos: saltos);

            // Assert
            _ = error.Message.Should().Contain("(1 CRLF y 2 LF)").And.Contain("CRLF en 1 línea (la 1)").And.Contain("LF en 2 líneas (2-3)");
            _ = SHA256.HashData(trasError).Should().Equal(SHA256.HashData(original));
            _ = File.ReadAllBytes(archivo).Should().Equal(ConBom(esperado));
            _ = resultado.Mensaje.Should().Contain(conversion);
        }

        // El caso de la aceptación: archivo mixto, una palabra cambiada en una línea CRLF y otra en una LF, sin 'saltos'
        // (dos llamadas y con 'ediciones'): cada salto se conserva y el sha256 es el esperado.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ArchivoMixto_SinSaltosEnLosTextos_CambiaUnaPalabraEnCadaZona_ShaEsperado(bool isEdiciones)
        {
            // Arrange
            const string Original = "Notas de la version\r\nestado: borrador\r\nlinea unix\nrevision: borrador\nfin\r\nultima\n";
            const string Esperado = "Notas de la version\r\nestado: final\r\nlinea unix\nrevision: final\nfin\r\nultima\n";
            string archivo = Crear("notas_windows.txt", Encoding.UTF8.GetBytes(Original));

            // Act
            ResultadoEscritura resultado;
            if (isEdiciones)
                resultado = await _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, ediciones: [new EdicionTexto("estado: borrador", "estado: final"), new EdicionTexto("revision: borrador", "revision: final")]);
            else
            {
                _ = await _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "estado: borrador", "estado: final");
                resultado = await _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "revision: borrador", "revision: final");
            }

            // Assert
            _ = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archivo))).Should().Be(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Esperado))));
            _ = resultado.Mensaje.Should().Contain("salto de línea: sin cambios (el archivo mezcla CRLF y LF");
        }

        // En un archivo mixto sin 'saltos', un targetContent terminado en el '\r' de un CRLF deshace ese salto: error sin
        // escribir y el archivo intacto.
        [Fact]
        public async Task ArchivoMixto_SinSaltos_TargetQueDeshaceUnCrlf_ErrorSinEscribir()
        {
            // Arrange
            byte[] bytes = Encoding.UTF8.GetBytes("uno\r\ndos\ntres\r\n");
            string archivo = Crear("mixto_cr.txt", bytes);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "uno\r", "UNO"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("cambiaría el salto de línea de 1 línea (la 1)").And.Contain("No se ha escrito nada.");
            _ = File.ReadAllBytes(archivo).Should().Equal(bytes);
        }

        // lineaInicio/lineaFin cuentan las líneas como ssh_read_file sobre el archivo original (partidas por '\n').
        [Fact]
        public async Task ArchivoMixto_RangoNumeradoComoSshReadFile()
        {
            // Arrange: "x" está en las líneas 2 y 4; la 3 termina en CRLF.
            string archivo = Crear("rango.txt", Encoding.UTF8.GetBytes("uno\nx\r\ndos\r\nx\nfin"));
            string leida = await _herramientas.LeerArchivoAsync(Destino, archivo, 4, 4);

            // Act
            _ = await _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "x", "X", lineaInicio: 4, lineaFin: 4, saltos: "lf");

            // Assert
            _ = leida.Should().Be("[Líneas 4-4 de 5]\nx\n");
            _ = File.ReadAllText(archivo).Should().Be("uno\nx\ndos\nX\nfin");
        }

        // Un '\r' de contenido justo antes de un CRLF ('\r\r\n'), en un archivo uniforme CRLF o mixto: con saltos='lf' quedaría
        // delante del '\n' y la línea seguiría terminando en CRLF, así que es un error sin escribir con sus líneas (antes la
        // respuesta decía LF y la llamada siguiente sin 'saltos' daba el error de saltos mixtos). Con saltos='crlf' se conserva.
        [Theory]
        [InlineData("x\r\r\ny\r\n", "x\r\r\nY\r\n", "salto de línea: CRLF)")]
        [InlineData("x\r\r\ny\n", "x\r\r\nY\r\n", "salto de línea: CRLF, 1 salto LF convertido a CRLF)")]
        public async Task CrAntesDeCrlf_ConSaltosLfError_ConSaltosCrlfLoConserva(string original, string conCrlf, string enMensaje)
        {
            // Arrange
            byte[] bytes = Encoding.UTF8.GetBytes(original);
            string archivo = Crear("cr.txt", bytes);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "y", "Y", saltos: "lf"))
                .Should().ThrowAsync<NativeSshException>()).Which;
            byte[] trasError = File.ReadAllBytes(archivo);
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "y", "Y", saltos: "crlf");

            // Assert
            _ = error.Message.Should().Contain("en 1 línea (la 1)").And.Contain("No se ha escrito nada.").And.Contain("ssh_write_file").And.Contain("ssh_exec");
            _ = trasError.Should().Equal(bytes);
            _ = File.ReadAllBytes(archivo).Should().Equal(Encoding.UTF8.GetBytes(conCrlf));
            _ = resultado.Mensaje.Should().Contain(enMensaje);
        }

        // Rango y allowMultiple con 'saltos' sobre un archivo mixto con BOM y sin salto final: las líneas 2-3 como ssh_read_file.
        [Fact]
        public async Task ArchivoMixtoConBom_RangoYAllowMultiple_ConSaltosCrlf()
        {
            // Arrange
            string archivo = Crear("r3.txt", ConBom("k=1\nk=1\r\nk=1\nfin"));

            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "k=1", "k=2\nz", lineaInicio: 2, lineaFin: 3, allowMultiple: true, saltos: "crlf");

            // Assert
            _ = File.ReadAllBytes(archivo).Should().Equal(ConBom("k=1\r\nk=2\r\nz\r\nk=2\r\nz\r\nfin"));
            _ = resultado.Reemplazos.Should().Be(2);
        }

        // La conversión a CRLF de un archivo en el límite de edición casi duplica su tamaño: se escribe, y la respuesta dice que
        // ha quedado por encima del límite, porque la llamada siguiente ya no podrá leerlo.
        [Fact]
        public async Task ConversionQueSuperaElLimite_LaRespuestaLoDice()
        {
            // Arrange: 773184 bytes (el límite), casi todo '\n'.
            string archivo = Crear("limite.txt", Encoding.ASCII.GetBytes("a" + new string('\n', 773183)));

            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "a", "b", saltos: "crlf");
            NativeSshException siguiente = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "b", "c"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = new FileInfo(archivo).Length.Should().Be(1 + (773183L * 2));
            _ = resultado.Mensaje.Should().Contain("773183 saltos LF convertidos a CRLF").And.Contain("1546367 bytes, más que el límite de ssh_replace_file_content (773184 bytes)")
                .And.Contain("ssh_guide(edicion-grande)");
            _ = siguiente.Message.Should().Contain("773184");
        }

        // Dentro del límite, la respuesta no habla de él.
        [Fact]
        public async Task ResultadoDentroDelLimite_SinAvisoDeLimite()
        {
            // Arrange
            string archivo = Crear("pequeno.txt", Encoding.ASCII.GetBytes("a\nb\n"));

            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "a", "c", saltos: "crlf");

            // Assert
            _ = resultado.Mensaje.Should().NotContain("límite");
        }

        // Un '\r' de los textos (o del archivo, junto a la coincidencia) que forma un salto CRLF en un resultado LF, o un
        // targetContent terminado en '\r' que deshace un CRLF en un resultado CRLF: error sin escribir, con las líneas del
        // resultado, y el archivo intacto.
        [Theory]
        [InlineData("a\rb\nc\n", "b", "B\r", "con salto de línea LF, el resultado tendría un CRLF ('\\r\\n') en 1 línea (la 1)")]
        [InlineData("uno\r\ndos\r\n", "uno\r", "UNO", "con salto de línea CRLF, el resultado tendría un LF ('\\n' sin '\\r' delante) en 1 línea (la 1)")]
        public async Task SaltoFormadoODeshechoPorUnCr_ErrorSinEscribir(string original, string target, string reemplazo, string enMensaje)
        {
            // Arrange
            byte[] bytes = Encoding.UTF8.GetBytes(original);
            string archivo = Crear("invariante.txt", bytes);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, target, reemplazo))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain(enMensaje).And.Contain("No se ha escrito nada.").And.Contain("ssh_write_file");
            _ = File.ReadAllBytes(archivo).Should().Equal(bytes);
        }

        // Un '\r' de contenido que no forma ni deshace ningún salto se escribe tal cual, con los dos saltos.
        [Theory]
        [InlineData("a\rb\nc\n", "c", "x\ry", "a\rb\nx\ry\n", "salto de línea: LF)")]
        [InlineData("uno\r\ndos\r\n", "dos", "d\ros\r", "uno\r\nd\ros\r\r\n", "salto de línea: CRLF)")]
        public async Task CrQueNoTocaNingunSalto_SeEscribeTalCual(string original, string target, string reemplazo, string esperado, string enMensaje)
        {
            // Arrange
            string archivo = Crear("cr_suelto.txt", Encoding.UTF8.GetBytes(original));

            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, target, reemplazo);

            // Assert
            _ = File.ReadAllBytes(archivo).Should().Equal(Encoding.UTF8.GetBytes(esperado));
            _ = resultado.Mensaje.Should().Contain(enMensaje);
        }

        // Por el shell, con el recuento real del script sobre el archivo anterior: un CRLF también cuando el archivo termina en
        // '\r' sin '\n' (ese '\r' no es un salto), con un byte NUL, y con cada cambio de tipo; con el mismo tipo, sin aviso.
        [Theory]
        [InlineData("uno\r\ndos\r\ntres\nfin\r", "uno\ndos\n", "antes tenía 2 CRLF y 1 LF")]
        [InlineData("a\r\nb\0c\r\n", "a\nb\n", "antes tenía 2 CRLF y 0 LF")]
        [InlineData("a\nb\n", "a\r\nb\n", "antes tenía 0 CRLF y 2 LF")]
        [InlineData("a\r\nb\r\n", "a\r\nb\n", "antes tenía 2 CRLF y 0 LF")]
        [InlineData("a\r\nb\nc\n", "a\r\nb\r\n", "antes tenía 1 CRLF y 2 LF")]
        [InlineData("a\r\nb\r\n", "x\r\ny\r\nz\r\n", null)]
        [InlineData("a\nb\n", "una sola línea", null)]
        public async Task Escribir_Sobrescribir_AvisaSiCambiaElTipoDeSaltos(string antes, string contenido, string? aviso)
        {
            // Arrange
            string archivo = Crear("previo.txt", Encoding.UTF8.GetBytes(antes));

            // Act
            ResultadoEscritura resultado = await _herramientas.EscribirArchivoAsync(Destino, archivo, contenido, overwrite: true);

            // Assert
            _ = File.ReadAllText(archivo).Should().Be(contenido);
            _ = aviso is null
                ? resultado.Mensaje.Should().NotContain("ATENCIÓN")
                : resultado.Mensaje.Should().Contain($"). ATENCIÓN: {aviso}; has cambiado sus saltos de línea. Si el usuario no lo pidió, díselo (o vuelve a escribirlo con el salto que tenía cada línea).");
        }

        // Un archivo de más de 64 MiB no se lee dos veces para contar sus saltos antes de sobrescribirlo (podía
        // agotar el plazo de la escritura): la respuesta dice que no se contaron. Justo en el límite, sí se cuentan. El archivo
        // es disperso (SetLength: ceros sin saltos), así que en el anfitrión no ocupa sus 64 MiB.
        [Theory]
        [InlineData((64L * 1024 * 1024) + 1, true)]
        [InlineData(64L * 1024 * 1024, false)]
        public async Task Escribir_SobrescribirUnArchivoMayorQueElLimite_NoCuentaSusSaltosYLoDice(long tamano, bool isSinContar)
        {
            // Arrange
            string archivo = Path.Combine(_directorio, "grande.bin");
            using (FileStream grande = new(archivo, FileMode.CreateNew))
            {
                grande.Write("a\r\n"u8);
                grande.SetLength(tamano);
            }

            // Act
            ResultadoEscritura resultado = await _herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo\n", overwrite: true);

            // Assert
            _ = File.ReadAllText(archivo).Should().Be("nuevo\n");
            _ = isSinContar
                ? resultado.Mensaje.Should().Contain(" No se contaron los saltos de línea que tenía el archivo (más de 64 MiB: contarlos es leerlo entero en el servidor): no se sabe si han cambiado.").And.NotContain("ATENCIÓN")
                : resultado.Mensaje.Should().Contain("ATENCIÓN: antes tenía 1 CRLF y 0 LF; has cambiado sus saltos de línea.");
        }

        // ssh_write_file con append=true cuenta los saltos de lo anexado: si el archivo terminaba en '\r' y lo anexado empieza
        // por '\n', el archivo gana un CRLF que la respuesta cuenta como el LF anexado (medido; lo dice docs/herramientas.md).
        [Fact]
        public async Task Anexar_TrasUnCrFinal_CuentaSoloLoAnexado()
        {
            // Arrange
            string archivo = Crear("partes.txt", Encoding.ASCII.GetBytes("uno\r"));

            // Act
            ResultadoEscritura resultado = await _herramientas.EscribirArchivoAsync(Destino, archivo, "\ndos\n", append: true);

            // Assert
            _ = File.ReadAllBytes(archivo).Should().Equal(Encoding.ASCII.GetBytes("uno\r\ndos\n"));
            _ = resultado.Mensaje.Should().StartWith($"Contenido anexado correctamente a: {archivo} (5 bytes; saltos de línea: 0 CRLF y 2 LF).");
        }
    }
}
