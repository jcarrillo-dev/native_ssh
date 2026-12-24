using System.Buffers;
using System.Linq;
using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using Xunit.Abstractions;

namespace NativeSsh.Test.Protocolo.Comando
{
    // La cota de las líneas que el shell lee enteras: LineaMasLarga, con las rutas medidas y todas las grafías en su
    // máximo, no la supera ninguna línea compuesta con esas rutas (las grafías son aleatorias); con el bash del sistema queda
    // muy por debajo de MaxBytesLineaTerminal, con uno en una ruta de spack también, y con uno de 40 componentes la pasa (y
    // el shell no abre: RutaBashLargaTests). Y el guardián del PTY rechaza toda línea de más.
    public sealed class LongitudLineasTests(ITestOutputHelper salida)
    {
        private const string Stty = "500:5:bf:8a3b:3:1c:7f:15:4:0:1:0:11:13:1a:0:12:f:17:16:0:0:0:0:0:0:0:0:0:0:0:0:0:0:0:0";
        private static readonly IdentidadShell Identidad = new(4194303, 4194302, IdentidadShell.NuevoTestigo());

        private static RutasShell Rutas(string bash) => new(bash, "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", Stty, "/usr/bin/sudo", "ana");

        private static int Maxima(ArrayBufferWriter<byte> escritor) =>
            Encoding.UTF8.GetString(escritor.WrittenSpan).Split('\n').Max(Encoding.UTF8.GetByteCount);

        [Theory]
        [InlineData("/usr/bin/bash")]
        [InlineData("/opt/spack/opt/spack/linux-debian13-x86_64/gcc-14.2.0/bash-5.2.37-abcdefabcdefabcdefabcdefabcdefab/bin/bash")]
        [InlineData("/home/usuario/.local/share/mise/installs/bash/5.2/bin/bash")]
        public void LineaMasLarga_NingunaLineaCompuestaLaPasa(string bash)
        {
            // Arrange
            RutasShell rutas = Rutas(bash);
            int cota = ConstructorComando.LineaMasLarga(rutas, Identidad);
            int medida = 0;

            // Act
            for (int i = 0; i < 200; i++)
            {
                ArrayBufferWriter<byte> escritor = new();
                Guid centinela = Guid.NewGuid();
                ConstructorComando.EscribirComando("echo hola", Guid.NewGuid(), centinela, escritor, Identidad, rutas, "/srv/app");
                ConstructorComando.EscribirComando(":", Guid.NewGuid(), centinela, escritor, Identidad, rutas, null, new ScriptHerramienta("echo x", [1, 2], [65], isSudo: true), new EntornoHerramienta(EntornoHerramienta.PathPorDefecto, "/home/ana"), isHerramienta: true);
                ConstructorComando.EscribirRecuperacion(Guid.NewGuid(), centinela, escritor, Identidad, rutas);
                ConstructorComando.EscribirRed(Guid.NewGuid(), centinela, escritor, Identidad, rutas, ConstructorComando.TextoRed(centinela, Guid.NewGuid(), Identidad, rutas));
                medida = Math.Max(medida, Maxima(escritor));
            }

            // Assert
            salida.WriteLine($"LONGITUD bash={bash} ({bash.Length} caracteres) cota={cota} medida_max_200={medida}");
            _ = medida.Should().BeLessThanOrEqualTo(cota);
            _ = cota.Should().BeLessThanOrEqualTo(ConstructorComando.MaxBytesLineaTerminal, "una ruta así tiene que caber");
        }

        // Las líneas que no dependen de las rutas tampoco pasan del límite: la del directorio de V con el directorio más largo
        // que admite ssh_set_cwd (y el 'cd' que va con él en la carga, que va en trozos) y las de los datos de una herramienta.
        [Fact]
        public void DirectorioMasLargoYDatos_NingunaLineaPasaDelLimite()
        {
            // Arrange
            ArrayBufferWriter<byte> escritor = new();
            string directorio = "/" + string.Join('/', Enumerable.Repeat(new string('d', 100), SesionShell.MaxBytesDirectorioTrabajo / 101));

            // Act
            ConstructorComando.EscribirComando(":", Guid.NewGuid(), Guid.NewGuid(), escritor, Identidad, Rutas("/usr/bin/bash"), directorio, new ScriptHerramienta("echo x", new byte[9000], [.. Enumerable.Repeat((byte)'A', 90000)], isSudo: false), new EntornoHerramienta(EntornoHerramienta.PathPorDefecto, directorio), isHerramienta: true);

            // Assert
            _ = Maxima(escritor).Should().BeLessThanOrEqualTo(ConstructorComando.MaxBytesLineaTerminal);
        }

        [Fact]
        public void LineaMasLarga_ConUnBashDe40Componentes_PasaDelLimite()
        {
            // Arrange
            string bash = "/" + string.Join('/', Enumerable.Range(0, 38).Select(i => $"d{i:D2}xxxxx")) + "/bin/bash";

            // Act
            int cota = ConstructorComando.LineaMasLarga(Rutas(bash), Identidad);

            // Assert
            salida.WriteLine($"LONGITUD bash={bash} ({bash.Length} caracteres) cota={cota}");
            _ = cota.Should().BeGreaterThan(ConstructorComando.MaxBytesLineaTerminal);
        }

        // Ninguna línea que pueda llevar otra detrás mide un múltiplo de 64 (la regla, en GramaticaPty; el porqué, en
        // ConstructorComando.EscribirLineaDelShell). La grafía de las rutas mueve la longitud solo unos bytes alrededor de su media, y basta tocar el
        // texto del protocolo para que caiga en un múltiplo. Por eso se barren 64 largos seguidos del 'stty -g', que va una vez en cada línea: las del
        // shell pasan por todos los restos, mida lo que mida hoy ese texto, y se exige que salgan los otros 63.
        [Theory]
        [InlineData("Comando", true)]
        [InlineData("ComandoLibre", true)]
        [InlineData("Herramienta", true)]
        [InlineData("Recuperacion", true)]
        [InlineData("Red", false)]
        [InlineData("Rutas", false)]
        [InlineData("CapturaPath", false)]
        [InlineData("Inicializacion", false)]
        [InlineData("ReenvioInicializacion", false)]
        [InlineData("Sincronizacion", false)]
        public void LineaQuePuedeLlevarOtraDetras_NuncaMideUnMultiploDe64(string envio, bool isLineaDelShell)
        {
            // Arrange
            SesionShell.EscrituraEnum origen = envio is "ComandoLibre" or "Herramienta" ? SesionShell.EscrituraEnum.Comando : Enum.Parse<SesionShell.EscrituraEnum>(envio);
            HashSet<int> restos = [];
            List<GramaticaPty.Violacion> multiplos = [];

            // Act
            for (int i = 0; i < 64 * 40; i++)
            {
                RutasShell rutas = Rutas("/usr/bin/bash") with { SttyG = new string('0', i % 64) + Stty };
                ArrayBufferWriter<byte> escritor = new();
                Guid centinela = Guid.NewGuid();
                switch (envio)
                {
                    case "Comando": ConstructorComando.EscribirComando("echo hola", Guid.NewGuid(), centinela, escritor, Identidad, rutas, "/srv/app"); break;
                    case "ComandoLibre": ConstructorComando.EscribirComando("echo hola", Guid.NewGuid(), centinela, escritor, Identidad, rutas, null); break;
                    case "Herramienta": ConstructorComando.EscribirComando(":", Guid.NewGuid(), centinela, escritor, Identidad, rutas, "/srv/app", new ScriptHerramienta("echo x", new byte[1 + (i % 100)], [.. Enumerable.Repeat((byte)'A', 4 * (i % 1500))], isSudo: true), new EntornoHerramienta(EntornoHerramienta.PathPorDefecto, "/home/ana"), isHerramienta: true); break;
                    case "Recuperacion": ConstructorComando.EscribirRecuperacion(Guid.NewGuid(), centinela, escritor, Identidad, rutas); break;
                    case "Red": ConstructorComando.EscribirRed(Guid.NewGuid(), centinela, escritor, Identidad, rutas, ConstructorComando.TextoRed(centinela, Guid.NewGuid(), Identidad, rutas)); break;
                    case "Rutas": ConstructorComando.EscribirRutas(Guid.NewGuid(), centinela, escritor, ["/usr/bin/sudo"]); break;
                    case "CapturaPath": ConstructorComando.EscribirCapturaPath(Guid.NewGuid(), Guid.NewGuid(), centinela, escritor, new string('a', 1 + (i % 64))); break;
                    case "Inicializacion": ConstructorComando.EscribirInicializacion(Guid.NewGuid(), escritor); break;
                    case "ReenvioInicializacion": ConstructorComando.EscribirReenvioInicializacion(Guid.NewGuid(), centinela, escritor); break;
                    default: ConstructorComando.EscribirSincronizacion(Guid.NewGuid(), centinela, escritor); break;
                }

                multiplos.AddRange(GramaticaPty.Comprobar(origen, escritor.WrittenSpan, null).Where(v => v.Sitio == "múltiplo"));
                foreach (string linea in Encoding.UTF8.GetString(escritor.WrittenSpan).Split('\n').Where(l => l.StartsWith("\"trap\"", StringComparison.Ordinal)))
                    _ = restos.Add(Encoding.UTF8.GetByteCount(linea) % 64);
            }

            // Assert
            _ = multiplos.Should().BeEmpty("en algunos núcleos bash se lleva con esa línea la de detrás");
            if (isLineaDelShell)
                _ = restos.Should().BeEquivalentTo(Enumerable.Range(1, 63), "si el barrido no pasara por todos los restos, no diría nada de las que caen en el múltiplo");
        }

        // El guardián de la suite: toda línea que pueda llevar otra detrás.
        [Theory]
        [InlineData("Comando", true)]
        [InlineData("Recuperacion", true)]
        [InlineData("Inicializacion", true)]
        [InlineData("CapturaPath", false)]
        [InlineData("Rutas", false)]
        [InlineData("Red", false)]
        public void Guardian_UltimaLineaMultiploDe64_LaRechazaSiPuedeLlevarOtraDetras(string origen, bool isRechazada)
        {
            // Arrange
            byte[] ultima = Encoding.UTF8.GetBytes(new string('a', 33) + "\n" + new string('b', 128) + "\n");
            byte[] primera = Encoding.UTF8.GetBytes(new string('b', 128) + "\n" + new string('a', 33) + "\n");

            // Act
            int enLaUltima = GramaticaPty.Comprobar(Enum.Parse<SesionShell.EscrituraEnum>(origen), ultima, null).Count(v => v.Sitio == "múltiplo");
            int enLaPrimera = GramaticaPty.Comprobar(Enum.Parse<SesionShell.EscrituraEnum>(origen), primera, null).Count(v => v.Sitio == "múltiplo");

            // Assert
            _ = enLaUltima.Should().Be(isRechazada ? 1 : 0);
            _ = enLaPrimera.Should().Be(1, "detrás de la primera siempre va otra");
        }

        [Fact]
        public void Guardian_LineaDeMasDelLimite_LaRechaza()
        {
            // Arrange
            byte[] escritura = Encoding.UTF8.GetBytes("#" + new string('a', 32) + ":" + new string('A', ConstructorComando.MaxBytesLineaTerminal) + "\n");

            // Act
            List<GramaticaPty.Violacion> violaciones = GramaticaPty.Comprobar(SesionShell.EscrituraEnum.Comando, escritura, null);

            // Assert
            _ = violaciones.Should().ContainSingle(v => v.Sitio == "longitud");
        }
    }
}
