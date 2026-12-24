using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Logs
{
    public sealed partial class LogsScriptsTests
    {
        // Dos apps cuyos nombres comparten prefijo: '1' y '1-out-1'. El error de la instancia 0 de '1-out-1' es
        // 1-out-1-error-0.log, que también encaja en el patrón de las instancias de '1' (1-out-[0-9]*.log). Con los dos recortes
        // seguidos sobre el mismo nombre (primero '1-out-', después '1-error-') quedaba '0', solo cifras, y el archivo de la otra
        // app se leía como si fuera de '1'. Cada forma (-out-N o -error-N) es una rama aparte: de '1-out-1-error-0' solo se quita
        // '1-out-', y lo que queda no son cifras.
        [Fact]
        public void Pm2_DosAppsConPrefijoComun_NoMezclaLosLogsDeLaOtra()
        {
            // Arrange
            string home = Path.Combine(_directorio, "pm2home");
            string logs = Directory.CreateDirectory(Path.Combine(home, "logs")).FullName;
            File.WriteAllText(Path.Combine(logs, "1-out.log"), "propia-out\n");
            File.WriteAllText(Path.Combine(logs, "1-out-0.log"), "propia-out-0\n");
            File.WriteAllText(Path.Combine(logs, "1-error-2.log"), "propia-error-2\n");
            File.WriteAllText(Path.Combine(logs, "1-out-1-error-0.log"), "AJENA-1-out-1\n");
            File.WriteAllText(Path.Combine(logs, "1-error-1-out-3.log"), "AJENA-1-error-1\n");

            // Act
            (int codigo, string salida, string errores) = Ejecutar(HerramientasSsh.ConstruirCuerpoLogs(HerramientasSsh.FuenteLogsEnum.Pm2, "1", 5, null, null, null), home);
            (int codigoCabecera, string cabecera, _) = Ejecutar(HerramientasSsh.ConstruirCabeceraLogs(HerramientasSsh.FuenteLogsEnum.Pm2, "1", "0123456789abcdef0123456789abcdef"), home);

            // Assert
            _ = codigo.Should().Be(0, errores);
            _ = salida.Should().Be("==> «1-out.log» <==\npropia-out\n==> «1-out-0.log» <==\npropia-out-0\n==> «1-error-2.log» <==\npropia-error-2\n");
            _ = codigoCabecera.Should().Be(0);
            _ = Datos(cabecera)["pm2archivos"].Should().Be("3");
        }
    }
}
