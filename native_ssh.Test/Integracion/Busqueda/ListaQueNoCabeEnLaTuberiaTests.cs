using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // ssh_find y ssh_list_dir con más nombres de los que se devuelven y de los que caben en la tubería: quien recorta la lista ya
    // tiene los suyos y 'sort' aún está escribiendo el resto. Con SIGPIPE por defecto, sort moría ahí por la señal, que se da por
    // buena; con ella ignorada en el servidor (un perfil con «trap '' PIPE»), fallaba al escribir, con el mismo código que con el
    // disco lleno, y la herramienta daba un error en lugar de la lista. Con bash local; en servidores de verdad, ContenedorSudoTests.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class ListaQueNoCabeEnLaTuberiaTests : IDisposable
    {
        // 600 nombres de 200 caracteres: bastante más que los 64 KiB de una tubería, también sin los que se devuelven.
        private const int Nombres = 600;
        private const int LargoNombre = 200;

        // Un programa falso que muere sin escribir nada más, como con el OOM killer o un 'kill -9'.
        private const string SeMata = "kill -KILL \"$$\"";

        private readonly ITestOutputHelper _salida;
        private readonly string _raiz = Path.Combine(Path.GetTempPath(), $"ns_lista_larga_{Guid.NewGuid():N}");

        public ListaQueNoCabeEnLaTuberiaTests(ITestOutputHelper salida)
        {
            _salida = salida;
            Crear(_raiz, Nombres);
        }

        public void Dispose()
        {
            if (Directory.Exists(_raiz))
                Directory.Delete(_raiz, recursive: true);
        }

        private static string Nombre(int i) => $"f{i:0000}_".PadRight(LargoNombre, 'x');

        // La línea de la lista con ese nombre: por tamaño, lo lleva delante.
        private static string Linea(string cual, int i) => (cual == "tamano" ? "0 B\t" : "") + Nombre(i);

        // Los primeros nombres, como archivos en 'raiz'/archivos y como directorios en 'raiz'/carpetas.
        private static void Crear(string raiz, int cuantos)
        {
            string archivos = Directory.CreateDirectory(Path.Combine(raiz, "archivos")).FullName;
            string carpetas = Directory.CreateDirectory(Path.Combine(raiz, "carpetas")).FullName;
            for (int i = 0; i < cuantos; i++)
            {
                File.WriteAllBytes(Path.Combine(archivos, Nombre(i)), []);
                _ = Directory.CreateDirectory(Path.Combine(carpetas, Nombre(i)));
            }
        }

        // Las cuatro listas: por nombre, por nombre y tamaño (otra tubería), los directorios y los directorios con los archivos (otro
        // recorte). Sin 'raiz', de todos los nombres.
        private Func<HerramientasSsh, Task<string>> Lista(string cual, int maximo, string? raiz = null)
        {
            string archivos = Path.Combine(raiz ?? _raiz, "archivos");
            string carpetas = Path.Combine(raiz ?? _raiz, "carpetas");
            return cual switch
            {
                "nombre" => h => h.BuscarPorNombreAsync(HerramientasEnBashLocal.Destino, "f*", archivos, maxResultados: maximo),
                "tamano" => h => h.BuscarPorNombreAsync(HerramientasEnBashLocal.Destino, "f*", archivos, maxResultados: maximo, tamanoMax: "0"),
                "directorios" => h => h.ListarDirectoriosAsync(HerramientasEnBashLocal.Destino, carpetas, maxResultados: maximo),
                "con_archivos" => h => h.ListarDirectoriosAsync(HerramientasEnBashLocal.Destino, archivos, maxResultados: maximo, incluirArchivos: true),
                _ => throw new ArgumentOutOfRangeException(nameof(cual), cual, null)
            };
        }

        [Theory]
        [InlineData("nombre", 5)]
        [InlineData("nombre", 200)]
        [InlineData("tamano", 5)]
        [InlineData("tamano", 200)]
        [InlineData("directorios", 5)]
        [InlineData("directorios", 200)]
        [InlineData("con_archivos", 5)]
        [InlineData("con_archivos", 200)]
        public async Task AlLlegarAlMaximo_LaMismaRespuestaConSigpipeIgnoradaQuePorDefecto(string cual, int maximo)
        {
            // Arrange
            await using HerramientasEnBashLocal porDefecto = new();
            await using HerramientasEnBashLocal ignorada = new(isSigpipeIgnorada: true);

            // Act
            string conLaSenal = await porDefecto.PedirAsync(Lista(cual, maximo));
            string sinLaSenal = await ignorada.PedirAsync(Lista(cual, maximo));

            // Assert: SIGPIPE (la 13) llega a lo que ejecuta cada script como se pidió. Solo se mira ella: las demás señales vienen como
            // las tenga quien lanzó las pruebas (con nohup, SIGHUP ignorada).
            _salida.WriteLine($"por defecto: {Final(conLaSenal)}\nignorada: {Final(sinLaSenal)}");
            _ = IsSigpipeIgnorada(await porDefecto.PedirAsync(Estado)).Should().BeFalse();
            _ = IsSigpipeIgnorada(await ignorada.PedirAsync(Estado)).Should().BeTrue();
            _ = conLaSenal.Split('\n').Take(maximo).Should().Equal(Enumerable.Range(0, maximo).Select(i => Linea(cual, i)));
            _ = conLaSenal.Should().Contain($"[Límite alcanzado: se muestran {maximo} ");
            _ = sinLaSenal.Should().Be(conLaSenal);

            static Task<string> Estado(HerramientasSsh h) => h.LeerArchivoAsync(HerramientasEnBashLocal.Destino, "/proc/self/status");
            static bool IsSigpipeIgnorada(string estado) =>
                (ulong.Parse(estado.Split('\n').Single(l => l.StartsWith("SigIgn:\t", StringComparison.Ordinal))["SigIgn:\t".Length..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) & (1UL << (13 - 1))) != 0;
            static string Final(string respuesta) => respuesta[^Math.Min(300, respuesta.Length)..].Replace("\n", "\\n", StringComparison.Ordinal);
        }

        // Con tantos nombres como el máximo no falta ninguno: salen todos, y la respuesta no dice que se llegó al límite.
        [Theory]
        [InlineData("nombre")]
        [InlineData("tamano")]
        [InlineData("directorios")]
        [InlineData("con_archivos")]
        public async Task TantosNombresComoElMaximo_SalenTodosYNadaMas(string cual)
        {
            // Arrange
            string raiz = Path.Combine(_raiz, "justos");
            Crear(raiz, 5);
            await using HerramientasEnBashLocal bash = new();

            // Act
            string respuesta = await bash.PedirAsync(Lista(cual, 5, raiz));

            // Assert
            _ = respuesta.Should().Be(string.Join('\n', Enumerable.Range(0, 5).Select(i => Linea(cual, i))));
        }

        // Un sort que falla de verdad (con el disco lleno sale con 2) o que muere por una señal deja la lista sin comprobar aunque
        // quien la recorta ya tenga los suyos: sigue siendo un error.
        [Theory]
        [InlineData("nombre", "exit 2", "la ordenación de la lista terminó con el código 2")]
        [InlineData("nombre", SeMata, "la ordenación de la lista murió en el servidor por la señal 9")]
        [InlineData("tamano", "exit 2", "la ordenación de la lista terminó con el código 2")]
        [InlineData("tamano", SeMata, "la ordenación de la lista murió en el servidor por la señal 9")]
        [InlineData("directorios", "exit 2", "sort terminó con el código 2")]
        [InlineData("directorios", SeMata, "sort murió en el servidor por la señal 9")]
        [InlineData("con_archivos", "exit 2", "sort terminó con el código 2")]
        [InlineData("con_archivos", SeMata, "sort murió en el servidor por la señal 9")]
        public async Task SortQueFallaConElMaximoYaLeido_SigueSiendoUnError(string cual, string final, string esperado)
        {
            // Arrange
            await using HerramientasEnBashLocal bash = new(Falso("sort", $"/usr/bin/sort \"$@\"\n{final}"));

            // Act
            string respuesta = await bash.PedirAsync(Lista(cual, 5));

            // Assert
            _ = respuesta.Should().StartWith("ERROR: ").And.Contain(esperado).And.Contain("no se devuelve");
        }

        // Un 'read' cortado antes del máximo (aquí, un TMOUT con un sort que tarda) tampoco es el fin de la lista.
        [Theory]
        [InlineData("nombre")]
        [InlineData("tamano")]
        [InlineData("directorios")]
        [InlineData("con_archivos")]
        public async Task ReadCortadoAntesDelMaximo_SigueSiendoUnError(string cual)
        {
            // Arrange
            await using HerramientasEnBashLocal bash = new(Falso("sort", "sleep 0.5\nexec /usr/bin/sort \"$@\""), entorno: ("TMOUT", "0.1"));

            // Act
            string respuesta = await bash.PedirAsync(Lista(cual, 5));

            // Assert
            _ = respuesta.Should().StartWith("ERROR: ").And.Contain("se cortó en el servidor (read salió con el código 142").And.Contain("no se devuelve");
        }

        // Si lo que sobra no se puede leer (aquí, un cat que sale sin leer), los nombres que ya se tenían valen: sort muere por
        // SIGPIPE, que está por defecto, y eso no es un fallo suyo.
        [Theory]
        [InlineData("nombre")]
        [InlineData("directorios")]
        [InlineData("con_archivos")]
        public async Task SinPoderLeerLoQueSobra_ConSigpipePorDefecto_LaListaVale(string cual)
        {
            // Arrange
            await using HerramientasEnBashLocal bash = new(Falso("cat", "exit 1"));

            // Act
            string respuesta = await bash.PedirAsync(Lista(cual, 5));

            // Assert
            _ = respuesta.Split('\n').Take(5).Should().Equal(Enumerable.Range(0, 5).Select(Nombre));
            _ = respuesta.Should().Contain("[Límite alcanzado: se muestran 5 ");
        }

        // Un directorio con 'programa' como script de bash con ese cuerpo.
        private string Falso(string programa, string cuerpo)
        {
            string directorio = Directory.CreateDirectory(Path.Combine(_raiz, "falsos")).FullName;
            string ruta = Path.Combine(directorio, programa);
            File.WriteAllText(ruta, $"#!/bin/bash\n{cuerpo}\n");
            ArchivoEjecutable.Reinstalar(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return directorio;
        }
    }
}
