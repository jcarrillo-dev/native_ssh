using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Exec;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // La anotación de las salidas guardadas ('<id>.out') es la misma con los cuatro motores, en los tres modos, aunque
    // den los archivos en otro orden: los recordados por orden de ejecución y los demás por id.
    public sealed partial class MotoresBusquedaTests
    {
        private const string IdUno = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        private const string IdDos = "0123456789abcdef0123456789abcdef";
        private const string IdOlvidado = "fedcba9876543210fedcba9876543210";
        private const string DestinoDePrueba = "ana@srv:22";

        private static readonly string AnotacionGuardadas =
            "[Salidas guardadas en estos resultados: cada <id>.out con comando es la salida de un ssh_exec con guardarSalida=true en este destino; su comando, recortado a 120 caracteres y con los saltos de línea pasados a espacios:\n" +
            $"{IdDos}.out: \"journalctl -u nginx --no-pager\"\n" +
            $"{IdUno}.out: \"psql -c \\\"select * from t\\\"\"\n" +
            $"native_ssh no recuerda el comando de {IdOlvidado}.out: no se sabe qué comando la generó: puede ser de otro proceso de native_ssh (otra conversación o cliente, o de antes de que se reiniciara), de un ssh_exec en otro destino, haber quedado fuera de los 8 comandos con guardarSalida más recientes que recuerda o no ser de un ssh_exec de native_ssh. Si anotaste id → comando al lanzarlos, usa tu nota.]\n";

        // El directorio de un shell (/tmp/native_ssh-<usuario>/<shell>) con tres salidas y un archivo de texto que nombra otra
        // salida en su contenido (no cuenta: no es su ruta).
        private string CrearSalidasGuardadas()
        {
            string shell = Path.Combine("native_ssh-ana", "0f0f0f0f0f0f0f0f0f0f0f0f0f0f0f0f");
            Escribir(Path.Combine(shell, IdUno + ".out"), "inicio\nERROR uno\nfin");
            Escribir(Path.Combine(shell, IdDos + ".out"), "ERROR dos\nERROR tres");
            Escribir(Path.Combine(shell, IdOlvidado + ".out"), "nada\nERROR cuatro");
            Escribir(Path.Combine(shell, "notas.txt"), $"ERROR visto en {IdUno}.out:2: y en /x/{IdUno}.out-1-");
            return Path.Combine(_datos, shell);
        }

        private static ComandosGuardados GuardadosDePrueba()
        {
            ComandosGuardados guardados = new(8);
            guardados.Recordar(IdDos, DestinoDePrueba, "journalctl -u nginx --no-pager");
            guardados.Recordar(IdUno, DestinoDePrueba, "psql -c \"select * from t\"");
            return guardados;
        }

        private string BuscarAnotado(string ruta, int contexto = 0, bool isContar = false)
        {
            (int codigo, string salida, string errores) = EjecutarConErrores(HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, "ERROR", ruta, null, 50, null, contexto, isContar));
            HerramientasSsh.ModoBusquedaEnum modo = isContar ? HerramientasSsh.ModoBusquedaEnum.Recuento : contexto > 0 ? HerramientasSsh.ModoBusquedaEnum.Contexto : HerramientasSsh.ModoBusquedaEnum.Lineas;
            return HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(codigo, salida, errores), MarcasLecturaFalsas.IdPrueba, "ERROR", ruta, 50, modo, GuardadosDePrueba(), DestinoDePrueba, tope: HerramientasSsh.TopeLineas(50, contexto, isContar));
        }

        // La anotación, de su primera línea a la del motor (sin ella).
        private static string Anotacion(string texto)
        {
            int inicio = texto.IndexOf("[Salidas guardadas", StringComparison.Ordinal);
            int motor = texto.LastIndexOf("[motor: ", StringComparison.Ordinal);
            return inicio < 0 ? string.Empty : texto[inicio..motor];
        }

        public static TheoryData<string, int, bool> MotoresYModos()
        {
            TheoryData<string, int, bool> casos = [];
            foreach (string motor in (string[])["rg", "grep -P", "grep -E", "find"])
            {
                casos.Add(motor, 0, false);
                casos.Add(motor, 1, false);
                casos.Add(motor, 0, true);
            }

            return casos;
        }

        [Theory]
        [FilasMotor(nameof(MotoresYModos), isRg: false)]
        [FilasMotor(nameof(MotoresYModos), isRg: true)]
        public void SalidasGuardadas_LaMismaAnotacionConLosCuatroMotores(string motor, int contexto, bool isContar)
        {
            // Arrange
            Instalar(motor);
            string shell = CrearSalidasGuardadas();

            // Act
            string absoluta = BuscarAnotado(shell, contexto, isContar);
            string relativa = BuscarAnotado("./native_ssh-ana", contexto, isContar);

            // Assert
            _ = Anotacion(absoluta).Should().Be(AnotacionGuardadas, absoluta);
            _ = Anotacion(relativa).Should().Be(AnotacionGuardadas, relativa);
            _ = absoluta.Should().EndWith("]\n" + $"[motor: {(motor is "rg" or "grep -P" ? motor : "grep -E")}]");
        }
    }
}
