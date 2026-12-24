using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Logs
{
    // La vista previa de ssh_logs con guardarLocal (las últimas líneas del archivo local) da lo mismo que daba cuando pasaba a
    // string el último trozo entero, también con líneas largas, multibyte, UTF-8 no válido y archivos de más de 64 KiB: la
    // referencia es aquel código, copiado aquí. Ahora solo pasa a texto lo que enseña.
    public sealed class VistaPreviaLogLocalTests : IDisposable
    {
        private const int LineasVistaPreviaLogs = 10;
        private const int MaxCaracteresLineaVistaPrevia = 512;

        private static readonly MethodInfo Vista = typeof(HerramientasSsh).GetMethod("VistaPreviaLogLocal", BindingFlags.NonPublic | BindingFlags.Static)!;

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_vistalog_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        public static TheoryData<string> Casos() => ["cortas", "vacias", "largas", "multibyte", "emoji", "invalidas", "una-enorme", "mayor-que-el-trozo", "solo-saltos", "sin-salto-final", "largas-multibyte-al-corte"];

        [Theory]
        [MemberData(nameof(Casos))]
        public void VistaPrevia_DaLoMismoQuePasandoElTrozoEnteroATexto(string caso)
        {
            // Arrange
            byte[] contenido = Contenido(caso);
            string ruta = Path.Combine(_directorio, caso + ".log");
            File.WriteAllBytes(ruta, contenido);

            // Act
            string vista = (string)Vista.Invoke(null, [ruta, (long)contenido.Length, null])!;

            // Assert
            _ = vista.Should().Be(Referencia(contenido, contenido.Length));
        }

        private static byte[] Contenido(string caso)
        {
            Random azar = new(caso.Length);
            StringBuilder texto = new();
            switch (caso)
            {
                case "cortas":
                    for (int i = 0; i < 40; i++)
                        _ = texto.Append(CultureInfo.InvariantCulture, $"linea {i}\n");
                    break;
                case "vacias":
                    for (int i = 0; i < 30; i++)
                        _ = texto.Append(i % 3 == 0 ? "\n" : string.Create(CultureInfo.InvariantCulture, $"x{i}\n"));
                    break;
                case "largas":
                    for (int i = 0; i < 15; i++)
                        _ = texto.Append(new string((char)('a' + i), 400 + (i * 37))).Append('\n');
                    break;
                case "multibyte":
                    for (int i = 0; i < 15; i++)
                        _ = texto.Append(new string('ñ', 300 + (i * 41))).Append('\n');
                    break;
                case "emoji":
                    for (int i = 0; i < 12; i++)
                        _ = texto.Append(string.Concat(Enumerable.Repeat("😀a", 200 + (i * 13)))).Append('\n');
                    break;
                case "invalidas":
                    return NoValidas();
                case "una-enorme":
                    _ = texto.Append(string.Concat(Enumerable.Repeat("ñ😀b", 30_000))).Append('\n');
                    break;
                case "mayor-que-el-trozo":
                    for (int i = 0; i < 3000; i++)
                        _ = texto.Append(CultureInfo.InvariantCulture, $"entrada {i} ").Append(new string('z', azar.Next(0, 90))).Append('\n');
                    break;
                case "solo-saltos":
                    _ = texto.Append('\n', 25);
                    break;
                case "sin-salto-final":
                    for (int i = 0; i < 12; i++)
                        _ = texto.Append(CultureInfo.InvariantCulture, $"l{i}\n");
                    _ = texto.Append("ultima sin salto");
                    break;
                case "largas-multibyte-al-corte":
                    // Caracteres de 2, 3 y 4 bytes justo alrededor de los 512 caracteres y de los 64 KiB del final.
                    for (int i = 0; i < 20; i++)
                        _ = texto.Append(new string('a', 510 + (i % 4))).Append("ñ€😀").Append(new string('b', 30)).Append('\n');
                    _ = texto.Append(string.Concat(Enumerable.Repeat("€", 23_000)));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(caso), caso, null);
            }

            return Encoding.UTF8.GetBytes(texto.ToString());
        }

        // Líneas con bytes que no son UTF-8 (0xFF y un 0xC3 sin su continuación).
        private static byte[] NoValidas()
        {
            List<byte> bytes = [];
            for (int i = 0; i < 14; i++)
            {
                for (int j = 0; j < 600 + (i * 50); j++)
                    bytes.Add((byte)(j % 7 == 0 ? 0xFF : j % 11 == 0 ? 0xC3 : 'q'));
                bytes.Add((byte)'\n');
            }

            return [.. bytes];
        }

        // El código de antes (el de HerramientasSsh.LOGS.LOCAL.cs), sin el FileStream: la referencia.
        private static string Referencia(byte[] contenido, long tamano)
        {
            if (tamano == 0)
                return string.Empty;

            int leer = (int)Math.Min(tamano, 64 * 1024);
            byte[] bytes = contenido.AsSpan((int)(tamano - leer), leer).ToArray();
            string[] lineas = Encoding.UTF8.GetString(bytes).TrimEnd('\n').Split('\n');
            if (leer < tamano && lineas.Length == 1)
                return $"[…]{(lineas[0].Length > MaxCaracteresLineaVistaPrevia ? lineas[0][^MaxCaracteresLineaVistaPrevia..] : lineas[0])}\n";

            int desde = Math.Max(leer < tamano ? 1 : 0, lineas.Length - LineasVistaPreviaLogs);
            StringBuilder vista = new();
            for (int i = desde; i < lineas.Length; i++)
            {
                string linea = lineas[i];
                _ = vista.Append(linea.Length > MaxCaracteresLineaVistaPrevia ? linea[..MaxCaracteresLineaVistaPrevia] + " […]" : linea).Append('\n');
            }

            return vista.ToString();
        }
    }
}
