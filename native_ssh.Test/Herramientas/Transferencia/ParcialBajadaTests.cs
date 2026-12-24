using FluentAssertions;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Transferencia;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // Lo de cada sistema del temporal local de una bajada (ParcialBajada.Linux/.Unix/.Windows): reconocer que otro lo tiene
    // abierto y con qué nombres se compara en las bajadas en curso.
    public sealed class ParcialBajadaTests : IDisposable
    {
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_parcialbajada_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        // Como lo abre ParcialBajada (FileShare.None): un segundo intento mientras el primero lo tiene falla, y ese fallo es «en uso».
        [Fact]
        public void IsEnUso_ConElTemporalAbiertoPorOtro_EsTrue()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".a.bin.ns_parcial");
            using SafeFileHandle primero = File.OpenHandle(temporal, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

            // Act
            IOException? error = null;
            try
            {
                using SafeFileHandle segundo = File.OpenHandle(temporal, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                error = ex;
            }

            // Assert
            _ = error.Should().NotBeNull("FileShare.None no deja abrirlo dos veces a la vez");
            _ = ParcialBajada.IsEnUso(error!).Should().BeTrue($"HResult {error!.HResult}");
            _ = ParcialBajada.IsEnUso(new FileNotFoundException("no está")).Should().BeFalse("que no exista no es que esté en uso");
        }

        // Borrar y Colocar no sueltan el bloqueo antes de borrar o renombrar el nombre: justo antes, otro que intente abrirlo
        // como lo abre una bajada (FileShare.None) no puede (otro proceso lo tomaba en ese hueco como el temporal de una bajada
        // anterior). En Windows se cierra antes (no se puede borrar ni renombrar abierto) y el bloqueo obligatorio hace que
        // falle si otro lo abre en ese hueco: allí no aplica.
#if !NATIVE_SSH_WINDOWS
        [Fact]
        public void Borrar_ConElTemporalAbierto_LoBorraSinSoltarAntesSuBloqueo()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".b.bin.ns_parcial");
            SafeFileHandle local = ParcialBajada.Abrir(temporal, 0, out _, out _);
            bool? isTomadoAlBorrar = null;
            ParcialBajada.AntesDeBorrarPrueba.Value = ruta => isTomadoAlBorrar = IsTomadoPorOtro(ruta);

            // Act
            ParcialBajada.Borrar(local, temporal);

            // Assert
            _ = isTomadoAlBorrar.Should().BeTrue("el nombre se borra con el bloqueo aún tomado");
            _ = File.Exists(temporal).Should().BeFalse();
            _ = local.IsClosed.Should().BeTrue("Borrar cierra el temporal");
        }

        [Fact]
        public void Colocar_RenombraElTemporalSinSoltarAntesSuBloqueo()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".g.bin.ns_parcial");
            string final = Path.Combine(_directorio, "g.bin");
            SafeFileHandle local = ParcialBajada.Abrir(temporal, 0, out _, out _);
            RandomAccess.Write(local, [7, 8, 9], 0);
            bool? isTomadoAlRenombrar = null;
            ParcialBajada.AntesDeRenombrarPrueba.Value = ruta => isTomadoAlRenombrar = IsTomadoPorOtro(ruta);

            // Act
            ParcialBajada.Colocar(local, temporal, final, isSobrescribir: false);

            // Assert
            _ = isTomadoAlRenombrar.Should().BeTrue("el temporal se renombra con el bloqueo aún tomado");
            _ = File.ReadAllBytes(final).Should().Equal([7, 8, 9]);
            _ = File.Exists(temporal).Should().BeFalse();
            _ = local.IsClosed.Should().BeTrue("Colocar cierra el temporal");
        }

        // Un sistema de archivos sin flock (ENOTSUP, simulado: aquí no se puede montar uno): no hay bloqueo y se dice por qué.
        [Fact]
        public void TomarBloqueo_SinFlockEnElSistemaDeArchivos_DiceElPorque()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".h.bin.ns_parcial");
            using SafeFileHandle local = File.OpenHandle(temporal, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            ParcialBajada.ErrorBloqueoPrueba.Value = 95; // ENOTSUP

            // Act
            string? sinBloqueo = ParcialBajada.TomarBloqueo(local, temporal);

            // Assert
            _ = sinBloqueo.Should().StartWith("flock: ").And.NotBeNullOrWhiteSpace();
        }

        // El flock propio con el bloqueo de otro (EWOULDBLOCK, simulado: en este proceso .NET ya no deja abrirlo sin bloqueo): es
        // «en uso», como al abrir.
        [Fact]
        public void TomarBloqueo_ConElBloqueoDeOtro_EsEnUso()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".i.bin.ns_parcial");
            using SafeFileHandle local = File.OpenHandle(temporal, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            ParcialBajada.ErrorBloqueoPrueba.Value = 11; // EWOULDBLOCK

            // Act
            IOException? error = Record.Exception(() => ParcialBajada.TomarBloqueo(local, temporal)) as IOException;

            // Assert
            _ = error.Should().NotBeNull();
            _ = ParcialBajada.IsEnUso(error!).Should().BeTrue();
        }

        // El descriptor y el nombre: el mismo archivo; renombrado; y otro archivo con el nombre (solo Linux compara inodos).
#if NATIVE_SSH_LINUX
        [Fact]
        public void IsMismoArchivo_DistingueElArchivoDelNombre()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".j.bin.ns_parcial");
            using SafeFileHandle local = File.OpenHandle(temporal, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

            // Act
            bool isMismo = ParcialBajada.IsMismoArchivo(local, temporal);
            File.Move(temporal, Path.Combine(_directorio, "j.bin"));
            bool isTrasRenombrar = ParcialBajada.IsMismoArchivo(local, temporal);
            File.WriteAllBytes(temporal, [1]);
            bool isConOtro = ParcialBajada.IsMismoArchivo(local, temporal);

            // Assert
            _ = isMismo.Should().BeTrue();
            _ = isTrasRenombrar.Should().BeFalse("el nombre ya no existe");
            _ = isConOtro.Should().BeFalse("el nombre es ahora otro archivo");
        }

        // Justo antes de colocar o de borrar, otra bajada borró el temporal por su nombre y puso otro archivo con él: no se
        // coloca ni se borra el ajeno (el de esta bajada ya no tiene nombre), y Colocar lo dice con TemporalAjenoException.
        [Fact]
        public void Colocar_SiElNombreEsYaOtroArchivo_NoLoColoca()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".m.bin.ns_parcial");
            string final = Path.Combine(_directorio, "m.bin");
            SafeFileHandle local = ParcialBajada.Abrir(temporal, 0, out _, out _);
            RandomAccess.Write(local, [1, 2, 3], 0);
            ParcialBajada.AntesDeRenombrarPrueba.Value = ruta =>
            {
                File.Delete(ruta);
                File.WriteAllBytes(ruta, [9]);
            };

            // Act
            Action colocar = () => ParcialBajada.Colocar(local, temporal, final, isSobrescribir: false);

            // Assert
            _ = colocar.Should().Throw<ParcialBajada.TemporalAjenoException>();
            _ = File.Exists(final).Should().BeFalse("no se coloca el archivo de otra bajada");
            _ = File.ReadAllBytes(temporal).Should().Equal([9]);
            _ = local.IsClosed.Should().BeTrue("Colocar cierra el temporal también cuando no coloca");
        }

        [Fact]
        public void Borrar_SiElNombreEsYaOtroArchivo_NoLoBorra()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".n.bin.ns_parcial");
            SafeFileHandle local = ParcialBajada.Abrir(temporal, 0, out _, out _);
            ParcialBajada.AntesDeBorrarPrueba.Value = ruta =>
            {
                File.Delete(ruta);
                File.WriteAllBytes(ruta, [9]);
            };

            // Act
            ParcialBajada.Borrar(local, temporal);

            // Assert
            _ = File.ReadAllBytes(temporal).Should().Equal([9], "el archivo que otra bajada puso con ese nombre no se borra");
            _ = local.IsClosed.Should().BeTrue("Borrar cierra el temporal");
        }
#endif

        // Al borrar un temporal libre (cancelación, barrido), el que abrió cambia de archivo antes de tener su bloqueo: otra bajada
        // lo colocó y una tercera tiene ya uno nuevo con el nombre, bloqueado. No se borra el de la tercera (solo Linux compara
        // inodos).
#if NATIVE_SSH_LINUX
        [Fact]
        public void BorrarSiLibre_SiElTemporalCambiaDeArchivoAlAbrirlo_NoBorraElQueTieneOtra()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".k.bin.ns_parcial");
            File.WriteAllBytes(temporal, [1]);
            SafeFileHandle? deLaTercera = null;
            ParcialBajada.DespuesDeAbrirPrueba.Value = ruta =>
            {
                if (deLaTercera is not null)
                    return;

                File.Move(ruta, Path.Combine(_directorio, "k.bin"));
                deLaTercera = File.OpenHandle(ruta, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            };

            try
            {
                // Act
                ParcialBajada.BorradoEnum borrado = ParcialBajada.BorrarSiLibre(temporal);

                // Assert
                _ = borrado.Should().Be(ParcialBajada.BorradoEnum.EnUso, "el nombre es ya el temporal de otra bajada, que lo tiene abierto");
                _ = File.Exists(temporal).Should().BeTrue();
                _ = File.Exists(Path.Combine(_directorio, "k.bin")).Should().BeTrue("el colocado por la otra no se toca");
            }
            finally
            {
                deLaTercera?.Dispose();
            }
        }
#endif

        // Sin poder tomar el bloqueo (un sistema de archivos sin flock, simulado), un temporal que esta bajada no tiene abierto
        // no se borra: podría tenerlo otra, y el bloqueo era lo único que lo decía.
        [Fact]
        public void BorrarSiLibre_SinPoderTomarElBloqueo_NoLoBorra()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".l.bin.ns_parcial");
            File.WriteAllBytes(temporal, [1]);
            ParcialBajada.ErrorBloqueoPrueba.Value = 95; // ENOTSUP

            // Act
            ParcialBajada.BorradoEnum borrado = ParcialBajada.BorrarSiLibre(temporal);

            // Assert
            _ = borrado.Should().Be(ParcialBajada.BorradoEnum.SinBloqueo);
            _ = File.Exists(temporal).Should().BeTrue("sin bloqueo no se sabe si es de otra bajada");
        }

        // Si el temporal cambia de archivo cada vez que se abre, la apertura se rinde a la tercera con su error: ni se queda con
        // un descriptor que no es el del nombre ni lo intenta sin fin (solo Linux compara inodos).
#if NATIVE_SSH_LINUX
        [Fact]
        public void Abrir_SiElTemporalCambiaDeArchivoCadaVez_SeRindeALaTerceraConSuError()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".m.bin.ns_parcial");
            File.WriteAllBytes(temporal, [1]);
            int aperturas = 0;
            ParcialBajada.DespuesDeAbrirPrueba.Value = ruta =>
            {
                aperturas++;
                File.Move(ruta, Path.Combine(_directorio, $"m{aperturas}.bin"));
                File.WriteAllBytes(ruta, [2]);
            };

            // Act
            IOException? error = Record.Exception(() => ParcialBajada.Abrir(temporal, 0, out _, out _)) as IOException;

            // Assert
            _ = aperturas.Should().Be(3);
            _ = error.Should().NotBeNull();
            _ = error!.Message.Should().Contain("cambió de archivo mientras se abría, 3 veces seguidas").And.EndWith("No se ha bajado nada: espera a que termine y repite la llamada.");
        }
#endif

        // Si otro, como una bajada, puede abrir ahora el archivo: false si lo abre, true si su bloqueo se lo impide.
        private static bool IsTomadoPorOtro(string ruta)
        {
            try
            {
                using SafeFileHandle otro = File.OpenHandle(ruta, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false;
            }
            catch (IOException ex) when (ParcialBajada.IsEnUso(ex))
            {
                return true;
            }
        }
#endif

        [Fact]
        public void BorrarSiLibre_ConElTemporalAbiertoPorOtraBajada_NoLoBorra()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".c.bin.ns_parcial");
            using SafeFileHandle deOtra = File.OpenHandle(temporal, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

            // Act
            ParcialBajada.BorradoEnum borrado = ParcialBajada.BorrarSiLibre(temporal);

            // Assert
            _ = borrado.Should().Be(ParcialBajada.BorradoEnum.EnUso);
            _ = File.Exists(temporal).Should().BeTrue("lo tiene abierto otra bajada");
        }

        [Fact]
        public void BorrarSiLibre_SinNadieQueLoTenga_LoBorra()
        {
            // Arrange
            string temporal = Path.Combine(_directorio, ".d.bin.ns_parcial");
            File.WriteAllBytes(temporal, [1, 2, 3]);

            // Act
            ParcialBajada.BorradoEnum borrado = ParcialBajada.BorrarSiLibre(temporal);

            // Assert
            _ = borrado.Should().Be(ParcialBajada.BorradoEnum.Borrado);
            _ = File.Exists(temporal).Should().BeFalse();
        }

        [Fact]
        public void BorrarSiLibre_SinTemporal_NoEstaba() =>
            ParcialBajada.BorrarSiLibre(Path.Combine(_directorio, ".e.bin.ns_parcial")).Should().Be(ParcialBajada.BorradoEnum.NoEstaba);

        // Un enlace simbólico en su sitio no se sigue: se borra el enlace y lo que apunta se queda.
        [Fact]
        public void BorrarSiLibre_ConUnEnlace_BorraElEnlaceYNoLoQueApunta()
        {
            // Arrange
            string destino = Path.Combine(_directorio, "destino.bin");
            File.WriteAllBytes(destino, [1]);
            string temporal = Path.Combine(_directorio, ".f.bin.ns_parcial");
            _ = File.CreateSymbolicLink(temporal, destino);

            // Act
            ParcialBajada.BorradoEnum borrado = ParcialBajada.BorrarSiLibre(temporal);

            // Assert
            _ = borrado.Should().Be(ParcialBajada.BorradoEnum.Borrado);
            _ = new FileInfo(temporal).LinkTarget.Should().BeNull("el enlace se borró");
            _ = File.Exists(destino).Should().BeTrue("lo que apunta no se toca");
        }

        // Nombres que no caben con '.' y '.ns_parcial' (el temporal lleva el sha256 del nombre: NombreTemporalLocal) y que solo
        // cambian en las mayúsculas: 250 letras ASCII, y 120 'Ñ' (2 bytes cada una en UTF-8: el temporal pasaría de 255 bytes).
        public static TheoryData<string, string> NombresLargosConOtrasMayusculas() => new()
        {
            { new string('A', 246) + ".bin", new string('a', 246) + ".bin" },
            { new string('Ñ', 120) + ".BIN", new string('ñ', 120) + ".bin" }
        };

#if NATIVE_SSH_LINUX
        [Fact]
        public void ClaveEnUso_EnLinux_DistingueMayusculas() =>
            ParcialBajada.ClaveEnUso("/bandeja/recv.parcial/.A.bin.ns_parcial").Should().NotBe(ParcialBajada.ClaveEnUso("/bandeja/recv.parcial/.a.bin.ns_parcial"));

        // ext4, tmpfs y btrfs distinguen mayúsculas: dos nombres largos que solo cambian en ellas son dos archivos, y dos temporales.
        [Theory]
        [MemberData(nameof(NombresLargosConOtrasMayusculas))]
        public void NombreTemporalLocal_LargoConOtrasMayusculas_EnLinuxEsOtro(string uno, string otro) =>
            HerramientasSsh.NombreTemporalLocal(uno).Should().NotBe(HerramientasSsh.NombreTemporalLocal(otro));
#else
        // Windows y macOS: 'A.bin' y 'a.bin' son el mismo temporal.
        [Fact]
        public void ClaveEnUso_SinDistinguirMayusculas_EsLaMisma() =>
            ParcialBajada.ClaveEnUso("/bandeja/recv.parcial/.A.bin.ns_parcial").Should().Be(ParcialBajada.ClaveEnUso("/bandeja/recv.parcial/.a.bin.ns_parcial"));

        // También con un nombre largo (el temporal lleva el sha256 del nombre): los dos son el mismo archivo en NTFS y APFS, así
        // que dan el mismo temporal, con la misma clave en las bajadas en curso, y una bajada cortada se reanuda con el otro.
        [Theory]
        [MemberData(nameof(NombresLargosConOtrasMayusculas))]
        public void NombreTemporalLocal_LargoConOtrasMayusculas_SinDistinguirlasEsElMismo(string uno, string otro)
        {
            // Act
            string temporalUno = HerramientasSsh.NombreTemporalLocal(uno);
            string temporalOtro = HerramientasSsh.NombreTemporalLocal(otro);

            // Assert
            _ = temporalUno.Should().Be(temporalOtro);
            _ = ParcialBajada.ClaveEnUso("/bandeja/recv.parcial/sub/" + temporalUno).Should().Be(ParcialBajada.ClaveEnUso("/bandeja/recv.parcial/SUB/" + temporalOtro));
        }
#endif

        // Sea cual sea el sistema, un nombre largo da un temporal que cabe (el sha256 del nombre) y el mismo nombre, el mismo.
        [Theory]
        [MemberData(nameof(NombresLargosConOtrasMayusculas))]
        public void NombreTemporalLocal_Largo_CabeYSaleSiempreDelMismoNombre(string uno, string otro)
        {
            // Act
            string temporal = HerramientasSsh.NombreTemporalLocal(uno);

            // Assert
            _ = temporal.Should().MatchRegex("^\\.[0-9a-f]{64}\\.ns_parcial$");
            _ = HerramientasSsh.NombreTemporalLocal(uno).Should().Be(temporal);
            _ = HerramientasSsh.NombreTemporalLocal(otro).Should().MatchRegex("^\\.[0-9a-f]{64}\\.ns_parcial$");
        }
    }
}
