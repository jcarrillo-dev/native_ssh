using System.Globalization;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Exec;

namespace NativeSsh.Test.Herramientas.Exec
{
    // El registro de los comandos de guardarSalida para ssh_search: por id, en orden de registro y con tope, olvidando
    // el más antiguo.
    public sealed class ComandosGuardadosTests
    {
        // El comando que recuerda ssh_search se cita con la sesión con que taparlo (TryBuscarParaCitar). Lo que lo da sin ella es
        // solo para las pruebas (su nombre acaba en Prueba) y ningún código de native_ssh lo llama: un llamador nuevo citaría el
        // comando sin tapar.
        [Fact]
        public void ElComandoRecordadoSinSuSesion_SoloLoLeenLasPruebas()
        {
            // Arrange
            static bool IsDe(Type tipo, Type buscado) => tipo == buscado || (tipo.IsByRef && tipo.GetElementType() == buscado);
            MethodInfo[] queLoDan = [.. typeof(ComandosGuardados).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(m => IsDe(m.ReturnType, typeof(ComandosGuardados.Recordado)) || m.GetParameters().Any(p => IsDe(p.ParameterType, typeof(ComandosGuardados.Recordado))))];
            string raiz = Raiz();

            // Act
            string[] sinSesion = [.. queLoDan.Where(m => !m.GetParameters().Any(p => IsDe(p.ParameterType, typeof(SecretosSesion)))).Select(m => m.Name)];
            string[] llamadasDeProduccion = [.. Directory.EnumerateFiles(Path.Combine(raiz, "native_ssh"), "*.cs", SearchOption.AllDirectories)
                .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                .SelectMany(f => File.ReadLines(f).Select((l, i) => (f, i, l)))
                .Where(x => sinSesion.Any(n => x.l.Contains(n + "(", StringComparison.Ordinal)) && !x.l.TrimStart().StartsWith("public ", StringComparison.Ordinal) && !x.l.TrimStart().StartsWith("internal ", StringComparison.Ordinal))
                .Select(x => $"{Path.GetRelativePath(raiz, x.f)}:{(x.i + 1).ToString(CultureInfo.InvariantCulture)}: {x.l.Trim()}")];

            // Assert
            _ = queLoDan.Should().NotBeEmpty();
            _ = sinSesion.Where(n => !n.EndsWith("Prueba", StringComparison.Ordinal)).Should().BeEmpty("lo que da el comando sin la sesión con que taparlo es solo para las pruebas y lo dice su nombre");
            _ = llamadasDeProduccion.Should().BeEmpty("ningún código de native_ssh cita el comando sin la sesión");
        }

        // La raíz del repositorio: el primer directorio hacia arriba con native_ssh.slnx.
        private static string Raiz()
        {
            for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "native_ssh.slnx")))
                    return dir.FullName;
            throw new InvalidOperationException("No se encontró native_ssh.slnx hacia arriba desde las pruebas.");
        }

        [Fact]
        public void Recordar_VariosIds_CadaUnoConSuComandoYEnOrden()
        {
            // Arrange
            ComandosGuardados comandos = new(4);

            // Act
            comandos.Recordar("a", "ana@srv:22", "uno");
            comandos.Recordar("b", "ana@srv:22", "dos");

            // Assert
            _ = comandos.TryBuscarGuardadoPrueba("a", out ComandosGuardados.Recordado a).Should().BeTrue();
            _ = comandos.TryBuscarGuardadoPrueba("b", out ComandosGuardados.Recordado b).Should().BeTrue();
            _ = (a.Comando, b.Comando).Should().Be(("uno", "dos"));
            _ = a.Orden.Should().BeLessThan(b.Orden);
            _ = comandos.TryBuscarGuardadoPrueba("c", out _).Should().BeFalse();
        }

        [Fact]
        public void Recordar_PorEncimaDelTope_OlvidaElMasAntiguo()
        {
            // Arrange
            ComandosGuardados comandos = new(2);

            // Act
            comandos.Recordar("a", "ana@srv:22", "uno");
            comandos.Recordar("b", "ana@srv:22", "dos");
            comandos.Recordar("c", "ana@srv:22", "tres");

            // Assert
            _ = comandos.TryBuscarGuardadoPrueba("a", out _).Should().BeFalse();
            _ = comandos.TryBuscarGuardadoPrueba("b", out _).Should().BeTrue();
            _ = comandos.TryBuscarGuardadoPrueba("c", out _).Should().BeTrue();
            _ = comandos.Cantidad.Should().Be(2);
        }

        [Fact]
        public void Recordar_UnIdYaRegistrado_NoCambiaNiOcupaOtroPuesto()
        {
            // Arrange
            ComandosGuardados comandos = new(2);
            comandos.Recordar("a", "ana@srv:22", "uno");

            // Act
            comandos.Recordar("a", "ana@srv:22", "otro");
            comandos.Recordar("b", "ana@srv:22", "dos");

            // Assert
            _ = comandos.TryBuscarGuardadoPrueba("a", out ComandosGuardados.Recordado a).Should().BeTrue();
            _ = a.Comando.Should().Be("uno");
            _ = comandos.Cantidad.Should().Be(2);
        }
    }
}
