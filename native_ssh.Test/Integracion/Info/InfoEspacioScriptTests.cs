using System.Diagnostics;
using System.Runtime.Versioning;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Herramientas;
using NativeSsh.Test.Integracion.Busqueda;

namespace NativeSsh.Test.Integracion.Info
{
    // El sondeo de ssh_info (la sección del sistema) con bash local y el df real, en un espacio de nombres de usuario y de
    // montaje propio (unshare -rmpf), donde se montan sin privilegios dos tmpfs con espacios en el nombre del dispositivo, como
    // un recurso de red ('//nas/Mis documentos'): uno sobre /tmp y otro, el directorio de la cuenta, dentro de él, con 100 KiB
    // usados. df -P da el dispositivo tal cual, con sus espacios.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class InfoEspacioScriptTests
    {
        private const string DirectorioCuenta = "/tmp/datos con espacio";

        // Los dos tmpfs con espacios en el nombre del dispositivo: uno sobre /tmp y el directorio de la cuenta dentro de él.
        private const string MontajesConEspacios = $"""
            mount -t tmpfs -o size=2m 'tmp con espacios' /tmp
            mkdir '{DirectorioCuenta}'
            mount -t tmpfs -o size=1m 'recurso con espacios' '{DirectorioCuenta}'
            head -c 102400 /dev/zero > '{DirectorioCuenta}/relleno'
            """;

        private static Dictionary<string, string> SondearSistema(string montajes, string homeCuenta)
        {
            string script = HerramientasSsh.ConstruirSondeo(HerramientasSsh.SeccionInfoEnum.Sistema, isEscribible: false, candidatasSudo: [], homeCuenta: homeCuenta);
            ProcessStartInfo inicio = new("unshare", ["-rmpf", "bash", "-c", $"set -e\n{montajes}\nset +e\n{script}"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = proceso.StandardOutput.ReadToEnd();
            _ = proceso.WaitForExit(120_000).Should().BeTrue("el sondeo no debe colgarse");
            _ = proceso.ExitCode.Should().Be(0, errores.Result);
            return HerramientasSsh.InterpretarSondeo(salida);
        }

        // Los libres y el uso salen de sus columnas, no corridos por los espacios del dispositivo: en el directorio de la cuenta,
        // 1024 KiB con 100 usados (924 libres, un 10 %); en /tmp, 2048 libres y un 0 %, y su punto de montaje con sus opciones.
        [FactUnshare]
        public void SondeoDelSistema_DispositivoConEspacios_DaLosLibresElUsoYElMontajeDeSusColumnas()
        {
            // Act
            Dictionary<string, string> datos = SondearSistema(MontajesConEspacios, DirectorioCuenta);

            // Assert
            using (new AssertionScope())
            {
                _ = datos["dfruta0"].Should().Be(DirectorioCuenta);
                _ = datos["df0"].Should().Be("924 10%");
                _ = datos["dfruta1"].Should().Be("/tmp");
                _ = datos["df1"].Should().Be("2048 0%");
                _ = datos["tmpmontaje"].Should().Be("/tmp");
                _ = datos["tmpopciones"].Should().Contain("size=2048k");
            }
        }

        // Un sistema de archivos sin tamaño (un proc, o uno de red que da 0 bloques): df da 0 en sus columnas y '-' por uso. Sale
        // así, «0 -», no como un df que no se entiende; y el montaje de /tmp, con sus opciones.
        [FactUnshare]
        public void SondeoDelSistema_SistemaDeArchivosSinTamano_DaLosCerosYElGuionDeDf()
        {
            // Act: /tmp es un proc.
            Dictionary<string, string> datos = SondearSistema("mount -t proc proc /tmp", "/tmp");

            // Assert
            using (new AssertionScope())
            {
                _ = datos["dfruta0"].Should().Be("/tmp");
                _ = datos["df0"].Should().Be("0 -");
                _ = datos["df1"].Should().Be("0 -");
                _ = datos["tmpmontaje"].Should().Be("/tmp");
                _ = datos["tmpopciones"].Should().StartWith("rw");
            }
        }
    }
}
