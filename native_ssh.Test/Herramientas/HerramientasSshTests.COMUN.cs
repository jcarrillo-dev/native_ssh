using System.Linq;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        private HerramientasSsh HerramientasConTimeoutCorto() =>
            new(_gestor, new OpcionesNativeSsh { UsuarioPorDefecto = "ana", MaxBytesPorRespuesta = 16, EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) }) { TimeoutForzado = TimeSpan.FromSeconds(1) };

        // El último guion de ssh_search que mandó la herramienta, reconocido por la línea con la que dice el motor.
        private string UltimaBusqueda() => _fabrica.Ultima!.Comandos.Last(c => c.Contains("__NS_MOTOR_", StringComparison.Ordinal));

        private static string DescripcionDe(string metodo) =>
            typeof(HerramientasSsh).GetMethod(metodo)!.GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false)
                .Cast<System.ComponentModel.DescriptionAttribute>().Single().Description;
    }
}
