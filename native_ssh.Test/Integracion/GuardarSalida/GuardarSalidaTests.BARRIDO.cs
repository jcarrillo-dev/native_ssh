using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // El barrido de 24 h que hace el primer guardarSalida de un shell solo borra directorios de shell (32 hexadecimales en
    // minúsculas, el nombre que les da native_ssh). Contra la propia máquina con el mismo usuario y el temporal de serie, la
    // bandeja local por defecto (<temporal>/native_ssh-<usuario>) es el mismo directorio que el base de guardarSalida
    // (/tmp/native_ssh-<usuario>): aquí se reproduce con un prefijo propio y la bandeja en su base, para no tocar los de la
    // máquina.
    public sealed partial class GuardarSalidaTests
    {
        // Nombres que no son de un shell aunque se le parezcan: 31 y 33 hexadecimales, mayúsculas y una letra que no es
        // hexadecimal. Ninguno se borra.
        private static readonly string[] CasiShell = [new string('d', 31), new string('d', 33), new string('D', 32), new string('d', 31) + "g"];

        private static readonly DateTime HaceTresDias = DateTime.UtcNow.AddDays(-3);

        // El directorio y todo lo que tiene, con la fecha de hace tres días (el barrido mira el directorio y lo de dentro).
        private static void Envejecer(string directorio)
        {
            foreach (string archivo in Directory.EnumerateFiles(directorio, "*", SearchOption.AllDirectories))
                File.SetLastWriteTimeUtc(archivo, HaceTresDias);
            foreach (string sub in Directory.EnumerateDirectories(directorio, "*", SearchOption.AllDirectories))
                Directory.SetLastWriteTimeUtc(sub, HaceTresDias);
            Directory.SetLastWriteTimeUtc(directorio, HaceTresDias);
        }

        private static string CrearConArchivo(string padre, string nombre)
        {
            string directorio = Directory.CreateDirectory(Path.Combine(padre, nombre)).FullName;
            File.WriteAllText(Path.Combine(directorio, "x.out"), nombre);
            return directorio;
        }

        // La bandeja (send, recv con lo bajado, recv.parcial, write y logs), un directorio ajeno y los casi de shell, todos de
        // hace tres días, siguen tras el primer guardarSalida de un shell; el directorio de un shell viejo se borra.
        [Fact]
        public async Task Barrido_ConLaBandejaEnElBase_SoloBorraDirectoriosDeShell()
        {
            // Arrange
            _ = Directory.CreateDirectory(Path.Combine(_raiz, "parciales"));
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { PrefijoGuardado = Prefijo, RutaBandeja = Base, PrefijoParciales = Path.Combine(_raiz, "parciales", "ns") };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            bandeja.AsegurarEscritura();
            bandeja.AsegurarLogs();
            string remoto = Path.Combine(_raiz, "remoto.txt");
            await File.WriteAllTextAsync(remoto, "bajado\n");
            ResultadoComando bajada = await h.BajarArchivoAsync(Destino, remoto, "bajado.txt", esperarSegundos: 60).ComoComando();
            _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, bajada.Salida);
            string bajado = Path.Combine(bandeja.Recepcion, "bajado.txt");
            await File.WriteAllTextAsync(Path.Combine(bandeja.Envio, "para_subir.txt"), "copia del cliente");
            await File.WriteAllTextAsync(Path.Combine(bandeja.Logs, "registro.txt"), "log");
            await File.WriteAllTextAsync(Path.Combine(bandeja.Escritura, "volcado.txt"), "volcado");
            await File.WriteAllTextAsync(Path.Combine(bandeja.ParcialesRecepcion, ".otro.ns_parcial"), "a medias");
            string[] deLaBandeja = [bandeja.Envio, bandeja.Recepcion, bandeja.ParcialesRecepcion, bandeja.Escritura, bandeja.Logs];
            string ajeno = CrearConArchivo(Base, "ajeno");
            string[] casi = [.. CasiShell.Select(n => CrearConArchivo(Base, n))];
            string shellViejo = CrearConArchivo(Base, Guid.NewGuid().ToString("N"));
            foreach (string directorio in deLaBandeja.Concat(casi).Append(ajeno).Append(shellViejo))
                Envejecer(directorio);

            // Act
            ResultadoComando r = await GuardarAsync(h, "echo hola");

            // Assert
            salida.WriteLine($"{r.Estado} {r.Archivo} aviso '{r.Aviso}'; en el base: {string.Join(", ", Directory.EnumerateFileSystemEntries(Base).Select(Path.GetFileName))}");
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Aviso);
            _ = r.Archivo.Should().StartWith(Base + "/", "el guardado va al mismo base que la bandeja");
            _ = Directory.Exists(shellViejo).Should().BeFalse("el directorio de un shell sin nada modificado en 24 h se barre");
            foreach (string directorio in deLaBandeja.Concat(casi).Append(ajeno))
                _ = Directory.Exists(directorio).Should().BeTrue($"'{Path.GetFileName(directorio)}' no es el directorio de un shell");
            _ = File.ReadAllText(bajado).Should().Be("bajado\n");
            _ = File.Exists(Path.Combine(bandeja.Envio, "para_subir.txt")).Should().BeTrue();
            _ = File.Exists(Path.Combine(bandeja.Logs, "registro.txt")).Should().BeTrue();
            _ = File.Exists(Path.Combine(bandeja.Escritura, "volcado.txt")).Should().BeTrue();
            _ = File.Exists(Path.Combine(ajeno, "x.out")).Should().BeTrue();
        }

        // Con nombre de shell pero sin ser un directorio: un enlace a un directorio y un archivo, los dos (y lo que hay tras el
        // enlace) sin tocar en tres días, siguen tras el primer guardarSalida de un shell; el directorio de un shell viejo se
        // barre. El enlace, con su propia fecha de hace tres días ('touch -h'): find no lo sigue y mira la suya.
        [Fact]
        public async Task Barrido_ConNombreDeShellSinSerUnDirectorio_NoSeBorra()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            _ = Directory.CreateDirectory(Base);
            File.SetUnixFileMode(Base, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string destino = CrearConArchivo(_raiz, "destino_del_enlace");
            Envejecer(destino);
            string enlace = Path.Combine(Base, Guid.NewGuid().ToString("N"));
            _ = Directory.CreateSymbolicLink(enlace, destino);
            _ = BashLocal.Ejecutar($"touch -h -d @{new DateTimeOffset(HaceTresDias).ToUnixTimeSeconds()} -- '{enlace}'");
            string archivo = Path.Combine(Base, Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(archivo, "no es un shell");
            File.SetLastWriteTimeUtc(archivo, HaceTresDias);
            string shellViejo = CrearConArchivo(Base, Guid.NewGuid().ToString("N"));
            Envejecer(shellViejo);

            // Act
            ResultadoComando r = await GuardarAsync(h, "echo hola");

            // Assert
            salida.WriteLine($"{r.Estado} aviso '{r.Aviso}'; en el base: {string.Join(", ", Directory.EnumerateFileSystemEntries(Base).Select(Path.GetFileName))}");
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Aviso);
            _ = Directory.Exists(shellViejo).Should().BeFalse("el barrido corrió: el directorio de un shell viejo se barre");
            _ = new FileInfo(enlace).LinkTarget.Should().Be(destino, "un enlace con nombre de shell no se barre");
            _ = File.Exists(Path.Combine(destino, "x.out")).Should().BeTrue();
            _ = File.ReadAllText(archivo).Should().Be("no es un shell", "un archivo con nombre de shell no se barre");
        }
    }
}
