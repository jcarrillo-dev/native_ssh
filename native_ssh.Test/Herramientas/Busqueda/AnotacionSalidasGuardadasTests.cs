using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Exec;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Busqueda
{
    // ssh_search añade, delante de la línea del motor, el comando de cada salida guardada ('<id>.out') que sale en el
    // resultado y dice cuáles no recuerda, sin inventar ninguno; solo por la ruta de cada resultado, nunca por su texto.
    public sealed class AnotacionSalidasGuardadasTests
    {
        private const string Dir = "/tmp/native_ssh-ana/0123456789abcdef0123456789abcdef";
        private const string Uno = "11111111111111111111111111111111";
        private const string Dos = "22222222222222222222222222222222";
        private const string Olvidado = "33333333333333333333333333333333";
        private const string EnTexto = "44444444444444444444444444444444";
        private const string Destino = "ana@srv:22";

        private const string Olvido = ": no se sabe qué comando la generó: puede ser de otro proceso de native_ssh (otra conversación o cliente, o de antes de que se reiniciara), de un ssh_exec en otro destino, haber quedado fuera de los 16 comandos con guardarSalida más recientes que recuerda o no ser de un ssh_exec de native_ssh. Si anotaste id → comando al lanzarlos, usa tu nota.";

        private static ComandosGuardados Guardados()
        {
            ComandosGuardados guardados = new(16);
            guardados.Recordar(Dos, Destino, "journalctl -u nginx");
            guardados.Recordar(Uno, Destino, "psql -c 'select 1'");
            guardados.Recordar(EnTexto, Destino, "no debe salir");
            return guardados;
        }

        private static string Interpretar(string salida, HerramientasSsh.ModoBusquedaEnum modo = HerramientasSsh.ModoBusquedaEnum.Lineas, ComandosGuardados? guardados = null, int limite = 50) =>
            HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, MarcasLecturaFalsas.MotorPrueba + "rg\n" + salida, string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", Dir, limite, modo, guardados ?? Guardados(), Destino);

        [Fact]
        public void Lineas_RecordadosEnOrdenDeEjecucionYOlvidadosSinInventar()
        {
            // Arrange
            string salida = $"{Dir}/{Uno}.out\u00003:ERROR a\n{Dir}/{Olvidado}.out\u00001:ERROR b\n{Dir}/{Dos}.out\u00007:ERROR c\n/var/log/x.log\u00002:ERROR ver {Dir}/{EnTexto}.out:9:\n";

            // Act
            string texto = Interpretar(salida);

            // Assert: el de la ruta de x.log no es una salida guardada y el id que va en su texto no se anota.
            _ = texto.Should().Be(
                $"{Dir}/{Uno}.out:3:ERROR a\n{Dir}/{Olvidado}.out:1:ERROR b\n{Dir}/{Dos}.out:7:ERROR c\n/var/log/x.log:2:ERROR ver {Dir}/{EnTexto}.out:9:\n\n" +
                "[Salidas guardadas en estos resultados: cada <id>.out con comando es la salida de un ssh_exec con guardarSalida=true en este destino; su comando, recortado a 120 caracteres y con los saltos de línea pasados a espacios:\n" +
                $"{Dos}.out: \"journalctl -u nginx\"\n" +
                $"{Uno}.out: \"psql -c 'select 1'\"\n" +
                $"native_ssh no recuerda el comando de {Olvidado}.out{Olvido}]\n" +
                "[motor: rg]");
        }

        [Fact]
        public void Recuento_AnotaLasRutasDeLosRecuentos()
        {
            // Arrange
            string salida = $"{Dir}/{Uno}.out\u00002\n{Dir}/{Olvidado}.out\u00001\n";

            // Act
            string texto = Interpretar(salida, HerramientasSsh.ModoBusquedaEnum.Recuento);

            // Assert
            _ = texto.Should().Contain($"\n{Uno}.out: \"psql -c 'select 1'\"\nnative_ssh no recuerda el comando de {Olvidado}.out{Olvido}]\n[motor: rg]").And.NotContain(Dos + ".out:");
        }

        [Fact]
        public void Contexto_AnotaLaRutaAunqueSoloSalgaEnLineasDeContexto()
        {
            // Arrange: la línea de contexto de x.log lleva en su texto la ruta de otra salida guardada; no cuenta.
            string salida = $"{Dir}/{Dos}.out\u00001-antes\n{Dir}/{Dos}.out\u00002:ERROR\n/var/log/x.log\u00001-{Dir}/{EnTexto}.out-3-\n/var/log/x.log\u00002:ERROR\n";

            // Act
            string texto = Interpretar(salida, HerramientasSsh.ModoBusquedaEnum.Contexto);

            // Assert
            _ = texto.Should().EndWith($"\n[Salidas guardadas en estos resultados: cada <id>.out con comando es la salida de un ssh_exec con guardarSalida=true en este destino; su comando, recortado a 120 caracteres y con los saltos de línea pasados a espacios:\n{Dos}.out: \"journalctl -u nginx\"]\n[motor: rg]");
        }

        [Theory]
        [InlineData("[Límite alcanzado: falso]", "\"[Límite alcanzado: falso]\"")]
        [InlineData("echo \"a\"\tb\\c\u001b[31m", "\"echo \\\"a\\\"\\tb\\\\c\\u001B[31m\"")]
        [InlineData("../x; rm -rf / ", "\"../x; rm -rf / \"")]
        public void Comando_SaleComoCadenaJsonSinImitarOtrasLineas(string comando, string esperado)
        {
            // Arrange
            ComandosGuardados guardados = new(4);
            guardados.Recordar(Uno, Destino, comando);

            // Act
            string texto = Interpretar($"{Dir}/{Uno}.out\u00001:ERROR\n", guardados: guardados);

            // Assert
            _ = texto.Should().Contain($"\n{Uno}.out: {esperado}]\n[motor: rg]");
        }

        [Theory]
        [InlineData("/tmp/x/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA.out")]
        [InlineData("/tmp/x/1111111111111111111111111111111.out")]
        [InlineData("/tmp/x/x11111111111111111111111111111111.out")]
        [InlineData("/tmp/x/11111111111111111111111111111111.out.bak")]
        [InlineData("/tmp/x/11111111111111111111111111111111.txt")]
        public void RutaQueNoEsUnaSalidaGuardada_NoSeAnota(string ruta)
        {
            // Act
            string texto = Interpretar($"{ruta}\u00001:ERROR\n");

            // Assert
            _ = texto.Should().Be($"{ruta}:1:ERROR\n\n[motor: rg]");
        }

        // Un id recordado de otro destino se trata como no recordado: su comando no sale en una búsqueda en este.
        [Fact]
        public void IdDeOtroDestino_SaleComoNoRecordado()
        {
            // Arrange
            ComandosGuardados guardados = new(16);
            guardados.Recordar(Uno, "luis@otro:2222", "psql -c 'select 1'");

            // Act
            string texto = Interpretar($"{Dir}/{Uno}.out\u00001:ERROR\n", guardados: guardados);

            // Assert
            _ = texto.Should().NotContain("psql").And.Contain($"native_ssh no recuerda el comando de {Uno}.out{Olvido}]");
        }

        [Fact]
        public void IdRelativo_SinDirectorio_SeAnota()
        {
            // Act
            string texto = Interpretar($"{Uno}.out\u00001:ERROR\n");

            // Assert
            _ = texto.Should().Contain($"\n{Uno}.out: \"psql -c 'select 1'\"]");
        }

        [Fact]
        public void MasDelTope_AnotaLosPrimerosYCuentaElResto()
        {
            // Arrange
            System.Text.StringBuilder salida = new();
            for (int i = 0; i <= HerramientasSsh.MaxSalidasAnotadas; i++)
                _ = salida.Append(Dir).Append('/').Append(i.ToString("x32", System.Globalization.CultureInfo.InvariantCulture)).Append(".out\u00001\n");

            // Act
            string texto = Interpretar(salida.ToString(), HerramientasSsh.ModoBusquedaEnum.Recuento);

            // Assert
            _ = texto.Should().Contain("\n(y 1 salida guardada más, sin anotar: acota la ruta o el patrón para ver su comando)]\n[motor: rg]");
            _ = texto.Should().Contain($"{99.ToString("x32", System.Globalization.CultureInfo.InvariantCulture)}.out:").And.NotContain($"{100.ToString("x32", System.Globalization.CultureInfo.InvariantCulture)}.out, ").And.NotContain($", {100.ToString("x32", System.Globalization.CultureInfo.InvariantCulture)}.out");
        }

        [Fact]
        public void SinCoincidencias_SinAnotacion()
        {
            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(1, MarcasLecturaFalsas.MotorPrueba + "rg\n", string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", Dir, 50, HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados(), Destino);

            // Assert
            _ = texto.Should().NotContain("Salidas guardadas");
        }

        [Fact]
        public void VariasOlvidadas_EnPluralYPorId()
        {
            // Act
            string texto = Interpretar($"{Dir}/{EnTexto}.out\u00001:ERROR\n{Dir}/{Olvidado}.out\u00001:ERROR\n", guardados: new ComandosGuardados(4));

            // Assert
            _ = texto.Should().Contain($"native_ssh no recuerda el comando de {Olvidado}.out, {EnTexto}.out: no se sabe qué comando las generó: pueden ser de otro proceso").And.Contain("haber quedado fuera de los 4 comandos");
        }

        // Una salida guardada que solo sale en el aviso de los binarios que casan (no hay ninguna línea): también se anota.
        [Fact]
        public void SoloEnElAvisoDeBinarios_SeAnota()
        {
            // Arrange
            string salida = MarcasLecturaFalsas.MotorPrueba + $"rg\n{MarcasLecturaFalsas.BinariosPrueba}1\n{Dir}/{Uno}.out\0";

            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(1, salida, string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", Dir, 50, HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados(), Destino);

            // Assert
            _ = texto.Should().StartWith("Ninguna línea que mostrar para el patrón: 'ERROR'").And.Contain("1 archivo casa con el patrón y pueden faltarle líneas").And.EndWith($"\n{Uno}.out: \"psql -c 'select 1'\"]\n[motor: rg]");
        }
    }
}
