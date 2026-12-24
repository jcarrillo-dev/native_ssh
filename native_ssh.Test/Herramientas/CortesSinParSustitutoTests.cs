using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Herramientas
{
    // Los cortes de texto que van en una respuesta no parten un par sustituto (un carácter fuera del plano básico, como un
    // emoji, son dos unidades UTF-16): la vista previa de ssh_logs con guardarLocal (512 caracteres por línea, y los últimos 512
    // de una línea de más de 64 KiB) y el recorte de la descripción de una petición (Recortar, 120); y los que pasan por el corte
    // fuera de la marca (TapadoSecretos.CorteFueraDeMarca: el valor de un argumento en su error, la salida de un script en el
    // suyo, una línea citada de un login, la última línea de stderr de un shell sin programa) y los demás cortes por índice de
    // un error o de lo que se conserva (el error de 'ssh -G', el de un programa de los permisos, el comando de una petición
    // terminada). Antes quedaba medio par suelto, que no es texto válido (al escribir la respuesta sale como U+FFFD).
    public sealed partial class CortesSinParSustitutoTests : IDisposable
    {
        private static readonly MethodInfo Vista = typeof(HerramientasSsh).GetMethod("VistaPreviaLogLocal", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo RecortarMetodo = typeof(HerramientasSsh).GetMethod("Recortar", BindingFlags.NonPublic | BindingFlags.Static)!;

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cortesust_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        private static bool HasSustitutoSuelto(string texto)
        {
            for (int i = 0; i < texto.Length; i++)
                if (char.IsHighSurrogate(texto[i]) ? i + 1 >= texto.Length || !char.IsLowSurrogate(texto[i + 1]) : char.IsLowSurrogate(texto[i]) && (i == 0 || !char.IsHighSurrogate(texto[i - 1])))
                    return true;
            return false;
        }

        private string VistaDe(string contenido)
        {
            string ruta = Path.Combine(_directorio, $"{Guid.NewGuid():N}.log");
            byte[] bytes = Encoding.UTF8.GetBytes(contenido);
            File.WriteAllBytes(ruta, bytes);
            return (string)Vista.Invoke(null, [ruta, (long)bytes.Length, null])!;
        }

        [Fact]
        public void VistaPreviaDeLogs_LineaLargaConUnEmojiEnElCorte_NoLoParte()
        {
            // Act
            string vista = VistaDe(new string('a', 511) + "😀z\n");

            // Assert
            _ = HasSustitutoSuelto(vista).Should().BeFalse(vista[^20..]);
            _ = vista.Should().Contain(" […]");
        }

        [Fact]
        public void VistaPreviaDeLogs_LineaEnormeConUnEmojiAlPrincipioDeLoEnsenado_NoLoParte()
        {
            // Arrange: los últimos 512 caracteres empiezan justo en la segunda mitad del emoji.
            string contenido = new string('b', 70_000) + "😀" + new string('c', 511) + "\n";

            // Act
            string vista = VistaDe(contenido);

            // Assert
            _ = vista.Should().StartWith("[…]");
            _ = HasSustitutoSuelto(vista).Should().BeFalse(vista[..20]);
        }

        [Fact]
        public void Recortar_UnEmojiEnElCorte_NoLoParte()
        {
            // Act
            string recortado = (string)RecortarMetodo.Invoke(null, [new string('x', 118) + "😀y", null])!;

            // Assert
            _ = HasSustitutoSuelto(recortado).Should().BeFalse();
            _ = recortado.Should().EndWith("…");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CorteFueraDeMarca_UnEmojiEnElCorte_NoLoParte(bool isAlFinal)
        {
            // Arrange: el corte pedido cae entre las dos mitades del emoji.
            const string Texto = "ab😀cd";

            // Act
            int corte = TapadoSecretos.CorteFueraDeMarca(Texto, 3, isAlFinal);

            // Assert
            _ = HasSustitutoSuelto(isAlFinal ? Texto[corte..] : Texto[..corte]).Should().BeFalse($"corte en {corte}");
        }

        [Fact]
        public void ValorDeUnArgumentoEnSuError_UnEmojiEnElCorte_NoLoParte()
        {
            // Arrange: el valor se recorta a 39 caracteres y '…'; el 39 es la segunda mitad del emoji.
            MethodInfo recortar = typeof(ValidadorArgumentos).GetMethod("Recortar", BindingFlags.NonPublic | BindingFlags.Static, [typeof(string)])!;

            // Act
            string recortado = (string)recortar.Invoke(null, [new string('a', 38) + "😀zz"])!;

            // Assert
            _ = recortado.Should().EndWith("…");
            _ = HasSustitutoSuelto(recortado).Should().BeFalse();
        }

        [Fact]
        public void SalidaDelScriptEnUnError_UnEmojiAlPrincipioDeLoEnsenado_NoLoParte()
        {
            // Arrange: se enseñan sus últimos 2000 caracteres, que empiezan en la segunda mitad del emoji.
            string texto = "a😀" + new string('c', InformeEscritura.MaxCaracteresSalidaEnError - 1);

            // Act
            string descrito = InformeEscritura.DescribirSalidaDelScript(texto);

            // Assert
            _ = descrito.Should().Contain("últimos");
            _ = HasSustitutoSuelto(descrito).Should().BeFalse();
        }

        [Fact]
        public void LineaCitadaDeUnLogin_UnEmojiEnElCorte_NoLoParte()
        {
            // Act: se acota a 300 caracteres; el 300 es la segunda mitad del emoji.
            string linea = RespuestaSinBash.Limpiar(new string('a', 299) + "😀zz");

            // Assert
            _ = linea.Length.Should().BeLessThanOrEqualTo(300);
            _ = HasSustitutoSuelto(linea).Should().BeFalse();
        }

        [Fact]
        public void ComandoDeUnaPeticionTerminada_UnEmojiEnElCorte_NoLoParte()
        {
            // Arrange: terminada, la petición conserva el principio del comando (MaxCaracteresRetenidos); el corte cae en el emoji.
            _ = DestinoSsh.TryParse("ana@servidor", "x", out DestinoSsh destino);
            Peticion peticion = new(destino, new string('a', Peticion.MaxCaracteresRetenidos - 1) + "😀zz", TimeSpan.FromSeconds(10), 1024, TimeProvider.System);

            // Act
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);

            // Assert
            _ = peticion.Comando.Length.Should().BeLessThanOrEqualTo(Peticion.MaxCaracteresRetenidos);
            _ = HasSustitutoSuelto(peticion.Comando).Should().BeFalse();
        }
    }
}
