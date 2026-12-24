using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Seguridad.Permisos;

namespace NativeSsh.Test.Herramientas
{
    // Lo de Linux de los cortes sin partir un par (solo se compila para Linux): el error de un programa de los permisos, que
    // lanza PermisosArchivo.TryEjecutar (solo existe en PermisosArchivo.Linux.cs).
    public sealed partial class CortesSinParSustitutoTests
    {
        [Fact]
        [SupportedOSPlatform("linux")]
        [Trait("Categoria", "SoloLinux")]
        public void ErrorDeUnProgramaDeLosPermisos_UnEmojiEnElCorte_NoLoParte()
        {
            // Act: cita los primeros 200 caracteres de su stderr; el 200 es la segunda mitad del emoji.
            bool isHecho = PermisosArchivo.TryEjecutar("/bin/sh", ["-c", "printf '%s' \"$1\" >&2; exit 3", "sh", new string('a', 199) + "😀zz"], TimeSpan.FromSeconds(30), CancellationToken.None, out _, out string? error);

            // Assert
            _ = isHecho.Should().BeFalse();
            _ = error.Should().StartWith("terminó con el código 3: ");
            _ = HasSustitutoSuelto(error!).Should().BeFalse();
        }
    }
}
