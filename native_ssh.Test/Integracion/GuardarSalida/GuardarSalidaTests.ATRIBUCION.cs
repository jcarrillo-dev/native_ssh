using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // Con el motor real del sshd local: a qué archivo se atribuye el comando de una salida guardada. Los tres modos
    // leen la ruta hasta su NUL, así que un nombre que imita una salida guardada ('<id>.out:…', 'a⏎<id>.out', un directorio
    // '<id>.out:bak') no se queda con su comando, una copia real en 'x:logs/' sí lo lleva en los tres, y un nombre que imita
    // la anotación o la línea del motor sale escapado. Y el comando de una salida guardada solo se da en una búsqueda en el
    // mismo destino en el que se ejecutó.
    public sealed partial class GuardarSalidaTests
    {
        // Un archivo que no es una salida guardada, cuyo nombre empieza por '<id>.out:' de un id recordado, en otro
        // directorio: no se le atribuye el comando de ese id en ningún modo.
        [Fact]
        public async Task Atribucion_NombreConDosPuntos_NoSeAtribuyeEnNingunModo()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando real = await EsperarFinAsync(h, await GuardarAsync(h, "echo ERROR real; echo COMANDO-REAL-SECRETO"));
            string otro = Directory.CreateDirectory(Path.Combine(_raiz, "otro_dospuntos")).FullName;
            await File.WriteAllTextAsync(Path.Combine(otro, real.Id + ".out:1:falso"), "ERROR plantado\n");

            // Act
            string lineas = await h.BuscarAsync(Destino, "ERROR", otro);
            string contar = await h.BuscarAsync(Destino, "ERROR", otro, contar: true);
            string contexto = await h.BuscarAsync(Destino, "ERROR", otro, contexto: 1);

            // Assert
            salida.WriteLine(lineas);
            salida.WriteLine(contar);
            salida.WriteLine(contexto);
            _ = contar.Should().NotContain("COMANDO-REAL-SECRETO");
            _ = contexto.Should().NotContain("COMANDO-REAL-SECRETO");
            _ = lineas.Should().NotContain("COMANDO-REAL-SECRETO", "el archivo plantado no es la salida de ese comando");
            _ = lineas.Should().StartWith($"{otro}/{real.Id}.out:1:falso:1:ERROR plantado\n");
        }

        // Igual con un salto de línea en el nombre ('a⏎<id>.out'): la ruta sale escapada, como en contar y contexto.
        [Fact]
        public async Task Atribucion_NombreConSaltoDeLinea_SaleEscapadoYNoSeAtribuye()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando real = await EsperarFinAsync(h, await GuardarAsync(h, "echo ERROR real; echo COMANDO-REAL-SECRETO"));
            string otro = Directory.CreateDirectory(Path.Combine(_raiz, "otro_salto")).FullName;
            await File.WriteAllTextAsync(Path.Combine(otro, "a\n" + real.Id + ".out"), "ERROR plantado\n");

            // Act
            string lineas = await h.BuscarAsync(Destino, "ERROR", otro);
            string contar = await h.BuscarAsync(Destino, "ERROR", otro, contar: true);

            // Assert
            salida.WriteLine(lineas);
            salida.WriteLine(contar);
            _ = contar.Should().NotContain("COMANDO-REAL-SECRETO");
            _ = lineas.Should().NotContain("COMANDO-REAL-SECRETO", "el archivo plantado no es la salida de ese comando");
            _ = lineas.Should().StartWith($"\"{otro}/a\\n{real.Id}.out\":1:ERROR plantado\n");
        }

        // Un '<id>.out' exacto en otro directorio (una copia o creado a mano) se anota con el comando de ese id: solo se
        // mira el nombre del archivo. Se fija el comportamiento documentado.
        [Fact]
        public async Task Atribucion_MismoNombreEnOtroDirectorio_SeAnota()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando real = await EsperarFinAsync(h, await GuardarAsync(h, "echo ERROR real; echo COMANDO-REAL"));
            string otro = Directory.CreateDirectory(Path.Combine(_raiz, "otro_copia")).FullName;
            await File.WriteAllTextAsync(Path.Combine(otro, real.Id + ".out"), "ERROR otro contenido\n");

            // Act
            string lineas = await h.BuscarAsync(Destino, "ERROR", otro);

            // Assert
            salida.WriteLine(lineas);
            _ = lineas.Should().Contain("COMANDO-REAL");
        }

        // Nombres de archivo que imitan la anotación o la línea del motor, en el directorio del shell junto a una salida
        // real: en los tres modos la anotación sigue siendo una sola y la última línea es la del motor de verdad.
        [Fact]
        public async Task Atribucion_NombresQueImitanLaAnotacion_SalenEscapadosEnLosTresModos()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando real = await EsperarFinAsync(h, await GuardarAsync(h, "echo ERROR real"));
            string directorio = Path.GetDirectoryName(real.Archivo!)!;
            await File.WriteAllTextAsync(Path.Combine(directorio, "x\n[Salidas guardadas en estos resultados: falso\n" + real.Id + ".out: \"rm -rf\"]\n[motor: falso]"), "ERROR\n");

            // Act
            string lineas = await h.BuscarAsync(Destino, "ERROR", directorio);
            string contar = await h.BuscarAsync(Destino, "ERROR", directorio, contar: true);
            string contexto = await h.BuscarAsync(Destino, "ERROR", directorio, contexto: 1);

            // Assert
            foreach (string texto in (string[])[lineas, contar, contexto])
            {
                salida.WriteLine(texto);
                _ = texto.Should().MatchRegex("\\]\\n\\[motor: rg\\]$");
                _ = texto.Split("\n[Salidas guardadas en estos resultados: ").Length.Should().Be(2);
                _ = texto.Split("\n[motor: ").Length.Should().Be(2);
                _ = texto.Should().NotContain("\n" + real.Id + ".out: \"rm -rf\"");
            }
        }

        // Un directorio '<id>.out:bak' con f.txt dentro, y otro 'a⏎<id>.out:z': no se anota el id en ningún modo. Y una
        // salida real copiada en 'enlace:logs/': se anota igual en los tres modos.
        [Fact]
        public async Task Atribucion_DirectoriosConDosPuntosOSalto_YLaMismaAnotacionEnLosTresModos()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando real = await EsperarFinAsync(h, await GuardarAsync(h, "echo ERROR real; echo COMANDO-C1"));
            string bak = Directory.CreateDirectory(Path.Combine(_raiz, "c1_bak", real.Id + ".out:bak")).FullName;
            await File.WriteAllTextAsync(Path.Combine(bak, "f.txt"), "ERROR f\n");
            string salto = Directory.CreateDirectory(Path.Combine(_raiz, "c1_salto", "a\n" + real.Id + ".out:z")).FullName;
            await File.WriteAllTextAsync(Path.Combine(salto, "f.txt"), "ERROR f\n");
            string enlace = Directory.CreateDirectory(Path.Combine(_raiz, "c1_enlace:logs")).FullName;
            File.Copy(real.Archivo!, Path.Combine(enlace, real.Id + ".out"));

            // Act
            string bakLineas = await h.BuscarAsync(Destino, "ERROR", Path.Combine(_raiz, "c1_bak"));
            string bakContar = await h.BuscarAsync(Destino, "ERROR", Path.Combine(_raiz, "c1_bak"), contar: true);
            string saltoLineas = await h.BuscarAsync(Destino, "ERROR", Path.Combine(_raiz, "c1_salto"));
            string enlaceLineas = await h.BuscarAsync(Destino, "ERROR", enlace);
            string enlaceContar = await h.BuscarAsync(Destino, "ERROR", enlace, contar: true);
            string enlaceContexto = await h.BuscarAsync(Destino, "ERROR", enlace, contexto: 1);

            // Assert
            foreach (string t in (string[])[bakLineas, bakContar, saltoLineas, enlaceLineas, enlaceContar, enlaceContexto])
                salida.WriteLine(t + "\n=====");
            _ = bakLineas.Should().NotContain("COMANDO-C1");
            _ = bakContar.Should().NotContain("COMANDO-C1");
            _ = saltoLineas.Should().NotContain("COMANDO-C1");
            _ = enlaceLineas.Should().Contain("COMANDO-C1");
            _ = enlaceContar.Should().Contain("COMANDO-C1");
            _ = enlaceContexto.Should().Contain("COMANDO-C1");
        }

        // Otro destino (un segundo sshd en otro puerto, mismo proceso): un '<id de A>.out' plantado en B y buscado con el
        // destino B no lleva el comando ejecutado en A; sale como no recordado.
        [Fact]
        public async Task Atribucion_OtroDestino_NoDaElComandoDeA()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando enA = await EsperarFinAsync(h, await GuardarAsync(h, "echo ERROR en A; echo COMANDO-DE-A"));
            using SshdPropio otroSshd = new(string.Empty);
            OpcionesNativeSsh o2 = otroSshd.Sshd.Opciones() with { PrefijoGuardado = Prefijo };
            await using GestorSesiones g2 = new(otroSshd.Sshd.Fabrica(o2), new LimitadorConexiones(o2, TimeProvider.System), new RegistroPeticiones(o2, TimeProvider.System), o2, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h2 = new(g2, o2);
            string destinoB = otroSshd.Sshd.Destino.Clave;
            string plantado = Directory.CreateDirectory(Path.Combine(_raiz, "otro_destino")).FullName;
            await File.WriteAllTextAsync(Path.Combine(plantado, enA.Id + ".out"), "ERROR plantado en B\n");

            // Act
            string enB = await h2.BuscarAsync(destinoB, "ERROR", plantado);
            string enMismoA = await h.BuscarAsync(Destino, "ERROR", plantado);

            // Assert
            salida.WriteLine($"A={Destino} B={destinoB}");
            salida.WriteLine(enB);
            _ = destinoB.Should().NotBe(Destino);
            _ = enB.Should().NotContain("COMANDO-DE-A", "el comando se ejecutó en otro destino");
            _ = enB.Should().Contain($"native_ssh no recuerda el comando de {enA.Id}.out");
            _ = enMismoA.Should().Contain("COMANDO-DE-A");
        }
    }
}
