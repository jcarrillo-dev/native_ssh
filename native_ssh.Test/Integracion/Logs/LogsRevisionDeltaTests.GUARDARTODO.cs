using System.Linq;
using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Logs
{
    // guardarLocal sin 'lineas' guarda todo lo que cae en la selección; el único límite es el cupo (64 MiB por
    // archivo, 256 MiB por sesión). Si se alcanza, la respuesta dice que quedó cortado, dónde (qué se guardó y qué falta) y
    // por qué; nunca en silencio.
    public sealed partial class LogsRevisionDeltaTests
    {
        [Fact]
        public async Task D62_GuardarLocalSinLineas_Cortado_DiceDondeYPorQue()
        {
            // Arrange: 100 000 líneas de 701 bytes (70,1 MB, más que los 64 MiB de un archivo).
            string pm2 = Dir("pm2");
            string logs = Dir("pm2/logs");
            string linea = new string('x', 700) + "\n";
            await using (StreamWriter w = new(Path.Combine(logs, "big-out.log")))
                for (int i = 0; i < 100_000; i++)
                    await w.WriteAsync(linea);
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PM2_HOME={pm2}");

            // Act
            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "big", guardarLocal: true);

            // Assert
            string resumen = texto.Split('\n').First(l => l.Contains(" bytes", StringComparison.Ordinal));
            salida.WriteLine(resumen);
            _ = resumen.Should().MatchRegex($"CORTADO: llegaron [0-9]+ bytes y solo se guardaron los primeros {HerramientasSsh.MaxBytesLogLocal} \\(hasta la línea [0-9]+ del archivo\\)")
                .And.Contain("son las más antiguas de la selección y faltan las más recientes, porque es el máximo de un archivo de guardarLocal (64 MiB)")
                .And.Contain("Para el resto, acota con desde y hasta, usa filtro o pide las últimas 'lineas'");
        }

        // Sin 'lineas' ni acotador se guardan las últimas 100000; si había más, se dice sin llamarlas «pedidas» (el modelo
        // no pidió ninguna).
        [Fact]
        public async Task D65_GuardarLocalSinLineasNiAcotador_MasDe100000_DiceQueHabiaMasSinPedidas()
        {
            // Arrange: 100 005 líneas cortas (cabe de sobra en los 64 MiB).
            string pm2 = Dir("pm2");
            string logs = Dir("pm2/logs");
            await using (StreamWriter w = new(Path.Combine(logs, "big-out.log")))
                for (int i = 1; i <= 100_005; i++)
                    await w.WriteAsync($"l{i}\n");
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PM2_HOME={pm2}");

            // Act
            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "big", guardarLocal: true);

            // Assert
            string resumen = texto.Split('\n').First(l => l.Contains(" bytes", StringComparison.Ordinal));
            salida.WriteLine(resumen);
            _ = resumen.Should().Contain("; TRUNCADO: había más de 100000 líneas en «big-out.log» y se guardaron sus últimas 100000; para revisar más a fondo, repite con desde y hasta o con filtro")
                .And.NotContain("pedidas");
        }
    }
}
