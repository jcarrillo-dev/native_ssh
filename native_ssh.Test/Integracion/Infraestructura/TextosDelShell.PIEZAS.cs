using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Las piezas de TextosDelShell que dependen de la firma de su constructor (la red y guardarSalida).
    internal static partial class TextosDelShell
    {
        private static string TextoRed(Guid centinela) => ConstructorComando.TextoRed(centinela, Guid.NewGuid(), Identidad, Rutas);

        private static IEnumerable<(string Origen, string Texto)> Guardados()
        {
            yield return ("SalidaGuardada", Comando(SalidaGuardada.Envolver(ComandoCliente, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("N"), "/tmp/native_ssh", Rutas, "/usr/bin:/bin"), "/srv/app"));
            yield return ("SalidaGuardadaSinCupo", Comando(SalidaGuardada.EnvolverSinCupoShells(Guid.NewGuid(), 8, Rutas, "/usr/bin:/bin"), "/srv/app"));
        }
    }
}
