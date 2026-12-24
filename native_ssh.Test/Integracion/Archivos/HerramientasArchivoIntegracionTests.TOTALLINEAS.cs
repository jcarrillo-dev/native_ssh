using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Archivos
{
    // El total de la cabecera de ssh_read_file: de él saca el modelo hasta dónde seguir leyendo.
    public sealed partial class HerramientasArchivoIntegracionTests
    {
        public static TheoryData<string> Finales => [.. FinalesDeArchivo.Casos.Keys];

        [Theory]
        [MemberData(nameof(Finales))]
        public async Task LeerArchivo_AcabeComoAcabe_ElTotalCuentaSuUltimaLinea(string caso)
        {
            string archivo = Ruta("log.txt");
            await File.WriteAllTextAsync(archivo, FinalesDeArchivo.Casos[caso].Contenido);

            await FinalesDeArchivo.ComprobarAsync(Herramientas(), Destino, archivo, caso);
        }

        [Fact]
        public Task LeerArchivo_DeProc_ElTotalCuentaSuUnicaLinea() => FinalesDeArchivo.ComprobarUnoDeProcAsync(Herramientas(), Destino);
    }
}
