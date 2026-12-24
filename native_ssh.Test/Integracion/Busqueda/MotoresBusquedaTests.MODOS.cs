using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // Recuento, contexto y tope por archivo dan lo mismo con los cuatro motores (rg, grep -P,
    // grep -E y el recorrido con find y el grep de busybox), una vez interpretados como los ve el cliente; los binarios
    // que casan los nombran rg y el grep de GNU (busybox los busca como texto).
    public sealed partial class MotoresBusquedaTests
    {
        // El motor del caso.
        private void Instalar(string motor) => _ = InstalarMotor(motor);

        // Lo que vería el cliente: la salida del script interpretada por ssh_search, sin la última línea (el motor).
        private string Buscar(string patron, string ruta, int limite, int? porArchivo = null, int contexto = 0, bool isContar = false, string? extension = null, string? lcAll = null, string? limites = null, int segundos = 60, bool isSigpipePorDefecto = false)
        {
            (int codigo, string salida, string errores) = EjecutarConErrores(HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, patron, ruta, extension, limite, porArchivo, contexto, isContar), lcAll, isSigpipePorDefecto, limites, segundos);
            return Interpretar(codigo, salida, errores, patron, ruta, limite, contexto, isContar);
        }

        private static string Interpretar(int codigo, string salida, string errores, string patron, string ruta, int limite, int contexto, bool isContar)
        {
            HerramientasSsh.ModoBusquedaEnum modo = isContar ? HerramientasSsh.ModoBusquedaEnum.Recuento : contexto > 0 ? HerramientasSsh.ModoBusquedaEnum.Contexto : HerramientasSsh.ModoBusquedaEnum.Lineas;
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(codigo, salida, errores), MarcasLecturaFalsas.IdPrueba, patron, ruta, limite, modo, tope: HerramientasSsh.TopeLineas(limite, contexto, isContar));
            return texto[..texto.LastIndexOf("\n[motor: ", StringComparison.Ordinal)];
        }

        // Rutas con ':' y con '-<número>-' (un log con fecha), coincidencias seguidas y separadas, y un archivo sin ninguna.
        private void CrearArbolDeModos()
        {
            _ = Directory.CreateDirectory(Path.Combine(_datos, "logs"));
            _ = Directory.CreateDirectory(Path.Combine(_datos, "dir:raro"));
            File.WriteAllText(Path.Combine(_datos, "logs", "app-2026-10-19.log"), "inicio\nERROR uno\nERROR dos\nnada\nnada\nnada\nERROR tres\nfin\n");
            File.WriteAllText(Path.Combine(_datos, "dir:raro", "x:1:y.txt"), "ERROR a\nb\nc\n");
            File.WriteAllText(Path.Combine(_datos, "logs", "limpio.log"), "todo bien\n");
        }

        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void Recuento_IgualEnLosCuatroMotores(string motor)
        {
            // Arrange
            Instalar(motor);
            CrearArbolDeModos();

            // Act
            string resultado = Buscar("ERROR", ".", 1, isContar: true);

            // Assert: ordenado por ruta, sin los que no casan y sin tope (maxResultados = 1 no corta).
            _ = resultado.Should().Be("./dir:raro/x:1:y.txt:1\n./logs/app-2026-10-19.log:3\n\n[Total: 4 líneas que casan en 2 archivos; recuento sin tope]");
        }

        // contar=true cuenta todas las líneas: ni maxResultados ni maxPorArchivo lo cortan, tampoco en un archivo pedido, que con el grep de GNU
        // se cuenta por otro camino.
        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void Recuento_SinMaximoTampocoEnUnArchivoPedido(string motor)
        {
            // Arrange
            Instalar(motor);
            Escribir("logs/muchas.log", string.Concat(Enumerable.Repeat("ERROR\n", 500)));

            foreach (string ruta in (string[])["logs", "logs/muchas.log"])
            {
                // Act
                string resultado = Buscar("ERROR", ruta, 1, porArchivo: 2, isContar: true);

                // Assert
                _ = resultado.Should().Be("logs/muchas.log:500\n\n[Total: 500 líneas que casan en 1 archivo; recuento sin tope]");
            }
        }

        // Un binario pedido como ruta, con cada motor de verdad: rg y busybox dan su recuento, y sale con su total; el grep de GNU lo
        // calla (-I), y entonces la respuesta dice que casa y que sus líneas no se cuentan, sin un total de 0. Uno que no casa, en
        // los cuatro, «No se encontraron coincidencias».
        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void Recuento_BinarioPedidoComoRuta_ConSuTotalOSinNinguno(string motor)
        {
            // Arrange
            Instalar(motor);
            File.WriteAllText(Path.Combine(_datos, "casa.bin"), "ERROR uno\nERROR dos\n\0x\n");
            File.WriteAllText(Path.Combine(_datos, "nocasa.bin"), "nada\n\0nada\n");

            // Act
            string queCasa = Buscar("ERROR", "casa.bin", 1, isContar: true);
            string queNoCasa = Buscar("ERROR", "nocasa.bin", 1, isContar: true);

            // Assert
            using (new AssertionScope())
            {
                _ = queCasa.Should().Be(motor is "grep -P" or "grep -E"
                    ? "casa.bin: binary file matches\n\n[Sin total: es un archivo binario que casa con el patrón, y sus líneas no se cuentan.]"
                    : "casa.bin:2\n\n[Total: 2 líneas que casan en 1 archivo; recuento sin tope]");
                _ = queNoCasa.Should().StartWith("No se encontraron coincidencias").And.NotContain("Total").And.NotContain("binary file").And.NotContain("pueden faltarle");
            }
        }

        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void Contexto_IgualEnLosCuatroMotores(string motor)
        {
            // Arrange
            Instalar(motor);
            CrearArbolDeModos();

            // Act
            string resultado = Buscar("ERROR", ".", 50, contexto: 1);

            // Assert
            _ = resultado.Should().Be(
                "./dir:raro/x:1:y.txt:1:ERROR a\n./dir:raro/x:1:y.txt-2-b\n--\n" +
                "./logs/app-2026-10-19.log-1-inicio\n./logs/app-2026-10-19.log:2:ERROR uno\n./logs/app-2026-10-19.log:3:ERROR dos\n./logs/app-2026-10-19.log-4-nada\n--\n" +
                "./logs/app-2026-10-19.log-6-nada\n./logs/app-2026-10-19.log:7:ERROR tres\n./logs/app-2026-10-19.log-8-fin\n");
        }

        // El tope global cuenta coincidencias, no líneas: la segunda coincidencia lleva su contexto y no sale la tercera.
        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void ContextoConTope_CuentaCoincidenciasYDejaElContextoDeLaUltima(string motor)
        {
            // Arrange
            Instalar(motor);
            CrearArbolDeModos();

            // Act
            string resultado = Buscar("ERROR", "logs/app-2026-10-19.log", 2, contexto: 1);

            // Assert
            _ = resultado.Should().StartWith("logs/app-2026-10-19.log-1-inicio\nlogs/app-2026-10-19.log:2:ERROR uno\nlogs/app-2026-10-19.log:3:ERROR dos\nlogs/app-2026-10-19.log-4-nada\n\n[Límite alcanzado: se muestran 2 coincidencias.");
        }

        // El tope por archivo, aparte del global.
        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void TopePorArchivo_IgualEnLosCuatroMotores(string motor)
        {
            // Arrange
            Instalar(motor);
            CrearArbolDeModos();

            // Act
            string resultado = Buscar("ERROR", ".", 50, porArchivo: 1);

            // Assert
            _ = resultado.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().BeEquivalentTo("./dir:raro/x:1:y.txt:1:ERROR a", "./logs/app-2026-10-19.log:2:ERROR uno");
        }

        // Un nombre con un salto de línea y ':N' no falsifica el recuento ni el contexto: la ruta
        // llega terminada en NUL con los cuatro motores y sale escapada como una cadena JSON.
        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void NombreHostil_NoFalsificaElRecuentoNiElContexto(string motor)
        {
            // Arrange
            Instalar(motor);
            File.WriteAllText(Path.Combine(_datos, "z:500\nq"), "ERROR uno\nERROR dos\n");

            // Act
            string recuento = Buscar("ERROR", ".", 50, isContar: true);
            string contexto = Buscar("ERROR", ".", 50, contexto: 1);

            // Assert
            _ = recuento.Should().Be("\"./z:500\\nq\":2\n\n[Total: 2 líneas que casan en 1 archivo; recuento sin tope]");
            _ = contexto.Should().Be("\"./z:500\\nq\":1:ERROR uno\n\"./z:500\\nq\":2:ERROR dos\n");
        }

        // rg y el grep de GNU nombran un binario que casa (en los tres modos); busybox lo busca como texto y da sus líneas.
        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void BinarioQueCasa_SeNombra(string motor)
        {
            // Arrange
            Instalar(motor);
            CrearArbolDeModos();
            File.WriteAllBytes(Path.Combine(_datos, "logs", "volcado.bin"), [.. "\0cabecera\nERROR binario\n"u8]);
            const string Aviso = "[1 archivo casa con el patrón y pueden faltarle líneas: ./logs/volcado.bin. Es binario (lleva un byte NUL: como mucho sale lo de antes, y contar=true no lo cuenta), cambió durante la búsqueda o el motor falló antes de acabarlo. Para verlo, ssh_read_file.]";

            // Act
            string lineas = Buscar("ERROR", ".", 50);
            string contexto = Buscar("ERROR", ".", 50, contexto: 1);
            string recuento = Buscar("ERROR", ".", 50, isContar: true);

            // Assert
            if (motor == "find")
            {
                _ = lineas.Should().Contain("./logs/volcado.bin:").And.NotContain("pueden faltarle");
                _ = recuento.Should().Contain("./logs/volcado.bin:1").And.NotContain("pueden faltarle");
                return;
            }

            foreach (string resultado in new[] { lineas, contexto, recuento })
                _ = resultado.Should().Contain(Aviso).And.NotContain("./logs/volcado.bin:");
        }

        // Más de MaxBinariosEnAviso: los primeros por nombre y cuántos más.
        [Theory]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg")]
        [InlineData("grep -P")]
        public void MuchosBinarios_LosPrimerosYCuantosMas(string motor)
        {
            // Arrange
            Instalar(motor);
            for (int i = 0; i < HerramientasSsh.MaxBinariosEnAviso + 3; i++)
                File.WriteAllBytes(Path.Combine(_datos, $"b{i:D2}.dat"), [0, .. "X\n"u8]);

            // Act
            string resultado = Buscar("X", ".", 50);

            // Assert
            _ = resultado.Should().Contain($"[{HerramientasSsh.MaxBinariosEnAviso + 3} archivos casan con el patrón y pueden faltarles líneas: ").And.Contain(" (y 3 más). Son binarios (llevan un byte NUL");
        }
    }
}
