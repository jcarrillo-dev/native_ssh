using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Todo lo que lee un mensaje entero en el transporte antes que el SDK lo lee como él (LecturaDelSdk). Si el examen y los
    // que leen después divergen, lo que el examen deja pasar hace lanzar a los demás (medido relajando el examen: 70 niveles
    // tiraban el transporte stdio y daban 500 por HTTP); si divergen del SDK, el examen deja de mirar lo que el SDK leerá.
    public sealed partial class LecturaDelSdkTests
    {
        // Un tools/call con 'valor' en sus argumentos, sin 'secreto' (con él, la forma decidiría antes de leerlo todo).
        private static string Llamada(string valor) =>
            """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ssh_status","arguments":{"destino":"a","x":""" + valor + "}}}";

        // 'niveles' objetos anidados en total, contando la raíz, 'params' y 'arguments'.
        private static string Anidado(int niveles) =>
            Llamada(string.Concat(Enumerable.Repeat("""{"a":""", niveles - 3)) + "1" + new string('}', niveles - 3));

        public static TheoryData<string, string> Sondas() => new()
        {
            { "normal", Llamada("1") },
            { "anidado_max", Anidado(LecturaDelSdk.MaxProfundidad) },
            { "anidado_max_mas_1", Anidado(LecturaDelSdk.MaxProfundidad + 1) },
            { "comentario", Llamada("1 /* c */") },
            { "coma_final", Llamada("[1,]") },
            { "coma_final_objeto", Llamada("""{"b":1,}""") }
        };

        private static bool IsLeidoPorElSdk(byte[] mensaje)
        {
            try
            {
                _ = JsonSerializer.Deserialize(mensaje, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)));
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static bool IsSinExcepcion(Action leer)
        {
            try
            {
                leer();
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        [Theory]
        [MemberData(nameof(Sondas))]
        public void Lectores_DanElMismoVeredictoQueElSdk(string variante, string mensaje)
        {
            // Arrange
            byte[] bytes = Encoding.UTF8.GetBytes(mensaje);
            DetectorClavesRepetidas.ResultadoEnum forma = DetectorClavesRepetidas.ResultadoEnum.Valido;
            ContenidosEntrantes contenidos = new(() => throw new InvalidOperationException("sin 'contenido' no se pide la bandeja"), umbral: 65);

            // Act
            bool isSdk = IsLeidoPorElSdk(bytes);
            bool isExamen = DetectorClavesRepetidas.Examinar(bytes) == DetectorClavesRepetidas.ResultadoEnum.Valido;
            _ = SecretosEntrantes.MotivoRechazo(bytes, ref forma);
            bool isApartado = IsSinExcepcion(() => _ = SecretosEntrantes.Extraer([.. bytes]));
            bool isVolcado = IsSinExcepcion(() =>
            {
                byte[] copia = [.. bytes];
                int longitud = copia.Length;
                _ = contenidos.Volcar(copia, ref longitud);
            });

            // Assert
            _ = isExamen.Should().Be(isSdk, $"el examen lee {variante} como el SDK");
            _ = (forma == DetectorClavesRepetidas.ResultadoEnum.Valido).Should().Be(isSdk, $"la forma lee {variante} como el SDK");
            _ = isApartado.Should().Be(isSdk, $"el apartado del secreto lee {variante} como el SDK");
            _ = isVolcado.Should().Be(isSdk, $"el volcado del contenido lee {variante} como el SDK");
        }

        // Las sondas cruzan el límite: si no, el veredicto igual de arriba no diría nada.
        [Fact]
        public void Sondas_TienenLoQueElSdkLeeYLoQueNo()
        {
            // Arrange
            Dictionary<string, bool> leidas = Sondas().ToDictionary(s => (string)s[0], s => IsLeidoPorElSdk(Encoding.UTF8.GetBytes((string)s[1])));

            // Assert
            _ = leidas["normal"].Should().BeTrue();
            _ = leidas["anidado_max"].Should().BeTrue();
            _ = leidas["anidado_max_mas_1"].Should().BeFalse();
        }

        // Guarda estructural: los valores por defecto de Utf8JsonReader coinciden hoy con los del SDK, así que un lector que
        // vuelva a new(mensaje) no lo nota ninguna prueba de conducta. Cada Utf8JsonReader de native_ssh lee con
        // LecturaDelSdk.Opciones o es uno de los de la lista, que no leen un mensaje entero que haya pasado el examen.
        private static readonly Dictionary<string, int> LectoresConOtrasOpciones = new(StringComparer.Ordinal)
        {
            // Un solo texto entrecomillado, construido aquí a partir de un nombre: comentarios, comas y profundidad no aplican.
            ["FiltroSecretos.cs: entrecomillado[..(crudo.Length + 2)]"] = 1,
            // El valor de un JsonElement de texto (ya leído por el SDK): un solo token.
            ["FiltroSecretos.cs: crudo"] = 1,
            // El valor de 'texto' (un token de texto del mensaje ya examinado) para copiarlo sin escapes.
            ["SecretosEntrantes.cs: crudo"] = 1,
            // La lectura en streaming de las llegadas: con su profundidad propia (256), un fallo deja la línea sin llegada, no
            // rechaza ni entrega nada.
            ["LectorLlamada.cs: _trabajo.AsSpan(0, _pendiente), isFinal, _estado"] = 1,
            // La recuperación del id de una línea ya rechazada (profundidad sin tope, como el SDK al recuperarlo).
            ["TransporteStdio.cs: linea, OpcionesRecuperacion"] = 2,
            ["TransporteStdio.cs: principio, isFinalBlock: false, new JsonReaderState(OpcionesRecuperacion)"] = 1
        };

        [GeneratedRegex(@"Utf8JsonReader\s+\w+\s*=\s*new\s*\((?<args>[^;]*)\)\s*;|new\s+Utf8JsonReader\s*\((?<args>[^;]*)\)", RegexOptions.CultureInvariant)]
        private static partial Regex Construccion();

        [Fact]
        public void LectoresDeNativeSsh_LeenConLasOpcionesDelSdkOEstanEnLaLista()
        {
            // Arrange
            string raiz = Raiz();
            Dictionary<string, int> vistos = new(StringComparer.Ordinal);
            int conLasDelSdk = 0;

            // Act
            foreach (string archivo in Directory.EnumerateFiles(raiz, "*.cs", SearchOption.AllDirectories))
            {
                string relativo = Path.GetRelativePath(raiz, archivo);
                if (relativo.StartsWith("obj", StringComparison.Ordinal) || relativo.StartsWith("bin", StringComparison.Ordinal))
                    continue;

                foreach (Match m in Construccion().Matches(File.ReadAllText(archivo)))
                {
                    string argumentos = m.Groups["args"].Value.Trim();
                    if (argumentos.Contains("LecturaDelSdk.Opciones", StringComparison.Ordinal))
                    {
                        conLasDelSdk++;
                        continue;
                    }

                    string clave = $"{Path.GetFileName(archivo)}: {argumentos}";
                    vistos[clave] = vistos.GetValueOrDefault(clave) + 1;
                }
            }

            // Assert
            _ = vistos.Should().BeEquivalentTo(LectoresConOtrasOpciones, "un lector nuevo de un mensaje entero lee con LecturaDelSdk.Opciones; si no lee uno, se añade a la lista con su porqué");
            _ = conLasDelSdk.Should().Be(4, "el examen, la forma, el apartado del secreto y el volcado del contenido");
        }

        // La carpeta native_ssh del repositorio (la del código de producción), subiendo desde la de las pruebas.
        private static string Raiz()
        {
            for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                string candidato = Path.Combine(dir.FullName, "native_ssh", "Transporte", "LecturaDelSdk.cs");
                if (File.Exists(candidato))
                    return Path.Combine(dir.FullName, "native_ssh");
            }

            throw new InvalidOperationException("No se encontró native_ssh/Transporte/LecturaDelSdk.cs subiendo desde las pruebas.");
        }
    }
}
