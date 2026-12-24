using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Sesion.Shell
{
    public partial class SesionShellTests
    {
        // El bloque fijado del lector del shell (Bombear) vuelve al pool a cero también cuando la lectura termina en una
        // excepción con datos ya en el bloque (el canal cae a mitad de una lectura; una excepción al procesar lo leído sigue el
        // mismo camino). El lector es un hilo propio que no hereda el contexto de la prueba, así que la captura del pool se pone
        // desde el propio hilo: el canal falso la fija justo antes de fallar.
        [Fact]
        public async Task LecturaQueFallaConDatosEnElBloque_ElBloqueVuelveAlPoolACero()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion);
            await using SesionShell sesion = Crear(fabrica);
            _ = await EjecutarAsync(sesion, "true");
            CanalFalso canal = fabrica.Ultima!.CanalActual!;
            List<(int Longitud, bool IsACero)> devueltos = [];
            Lock candado = new();
            canal.FalloSiguienteLectura = new CanalFalso.FalloLectura(Encoding.ASCII.GetBytes($"CONTENIDO_DEL_BLOQUE_{Guid.NewGuid():N}"), new IOException("sonda: el canal cae a mitad de una lectura"), () =>
                PoolFijado.AlDevolverPrueba.Value = array =>
                {
                    bool isACero = !array.AsSpan().ContainsAnyExcept((byte)0);
                    lock (candado)
                        devueltos.Add((array.Length, isACero));
                });

            // Act: la salida del comando despierta la lectura, que falla con datos en el bloque.
            sesion.Encolar(Nueva("eco-tras-el-fallo"));
            await EsperasPrueba.EsperarHastaAsync(() =>
            {
                lock (candado)
                    return devueltos.Count > 0;
            }, Limite);

            // Assert: lo primero que se devuelve en ese hilo tras el fallo es el bloque (el finally de la lectura, antes de cerrar
            // el canal).
            lock (candado)
                _ = devueltos[0].Should().Be((SesionShell.TamanoBloqueLectura, true));
        }
    }
}
