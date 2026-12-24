using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    // Las pruebas corren a la vez en un proceso y los almacenes de secretos abiertos son de todo él: la cola de una sesión, que
    // no lleva el ámbito de su prueba, busca también en los de las demás al componer un texto.
    public partial class SesionShellTests
    {
        // El aviso que compone la cola mientras otra prueba tiene su almacén abierto, con el gancho que lo libera a mitad de una
        // búsqueda (GanchoSecretos.Una): sale entero, y el almacén de la otra sigue abierto. Si el gancho actuaba en la búsqueda
        // de esta cola, el almacén se liberaba desde dentro, ya no se podía buscar en él y el aviso salía como la marca.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AvisoDeLaCola_ConElGanchoDeOtraPruebaPuesto_SaleEntero(bool isConSecretoPropio)
        {
            // Arrange
            SecretosSesion ajeno = await Task.Run(() =>
            {
                _ = AmbitoSecretosPrueba.Empezar();
                SecretosSesion almacen = new();
                _ = almacen.Registrar(Encoding.UTF8.GetBytes("GanchoAjeno-4d2a"));
                almacen.ConsultaPrueba = GanchoSecretos.Una("buscar", almacen.Liberar);
                return almacen;
            });
            try
            {
                FabricaFalsa fabrica = new(Guion) { IsServidorWindows = true, RespuestaConPty = TerminalCmd };
                await using SesionShell sesion = Crear(fabrica, Opciones(timeoutInicializacionSegundos: 15));
                if (isConSecretoPropio)
                    _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes("propio-de-la-prueba-7c"));

                // Act
                Peticion peticion = await EjecutarAsync(sesion, "echo hola");

                // Assert
                _ = peticion.Aviso.Should().Be(RespuestaWindows.DescribirServidor(sesion.Destino.Clave));
                _ = ajeno.IsLiberado.Should().BeFalse("lo libera la búsqueda de su prueba, no la de esta");
            }
            finally
            {
                ajeno.Liberar();
            }
        }
    }
}
