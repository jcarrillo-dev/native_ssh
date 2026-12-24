using System.Text;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Integracion.Sesion
{
    [Collection(ColeccionSshdAislado.Nombre)]
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    public partial class SesionShellIntegracionTests(SshdLocalAislado aislado)
    {
        // Prepara en C# archivos que la sesión lee y escribe: el sshd propio aislado (la cuenta de pruebas no puede
        // escribir en el temporal de las pruebas).
        private readonly SshdLocal sshd = aislado.Sshd;

        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(30);

        private async Task<Peticion> EjecutarAsync(SesionShell sesion, string comando, double timeoutSegundos = 15)
        {
            Peticion peticion = new(sshd.Destino, comando, TimeSpan.FromSeconds(timeoutSegundos), 4 << 20, TimeProvider.System);
            sesion.Encolar(peticion);
            await peticion.Finalizacion.WaitAsync(Limite);
            return peticion;
        }

        private static string Texto(Peticion peticion)
        {
            byte[] destino = new byte[(int)peticion.Salida.Longitud];
            int copiados = peticion.Salida.Leer(0, destino).Copiados;
            return Encoding.UTF8.GetString(destino, 0, copiados);
        }
    }
}
