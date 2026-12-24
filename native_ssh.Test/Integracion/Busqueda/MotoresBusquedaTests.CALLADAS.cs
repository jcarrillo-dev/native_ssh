using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Comun;
using NativeSsh.Test.Utilidades;
using static NativeSsh.Test.Utilidades.LoQueCasa;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // Lo que casa sale o se nombra, con los cuatro motores y en los tres modos: si un archivo tiene líneas que casan y la
    // respuesta no las enseña (o no las cuenta) todas, lo nombra, y «No se encontraron coincidencias» solo sale si no casa nada
    // (LoQueCasa). Todo en un idioma UTF-8, el de casi cualquier servidor: ahí el grep de GNU (desde 3.5) no escribe una línea que
    // casa y lleva bytes que no son UTF-8, ni avisa, y de un archivo con un NUL lejos del principio da lo de antes y se calla lo
    // demás.
    public sealed partial class MotoresBusquedaTests
    {
        private const string IdiomaUtf8 = "C.UTF-8";

        public static TheoryData<string, string> FilasDirectorio()
        {
            TheoryData<string, string> filas = [];
            foreach (string motor in (string[])["rg", "grep -P", "grep -E", "find"])
                foreach (string modo in (string[])[ModoLineas, ModoContexto, ModoContar])
                    filas.Add(motor, modo);
            return filas;
        }

        [Theory]
        [FilasMotor(nameof(FilasDirectorio), isRg: false)]
        [FilasMotor(nameof(FilasDirectorio), isRg: true)]
        public void EnUnDirectorio_LoQueCasaSaleOSeNombra(string motor, string modo)
        {
            // Arrange
            Instalar(motor);
            Dictionary<string, byte[]> archivos = EscribirRaros("raros");

            using (new AssertionScope())
                foreach (string patron in PatronesAguja)
                {
                    // Act
                    string respuesta = BuscarOError(patron, "raros", modo);

                    // Assert
                    ComprobarQueSaleOSeNombra(respuesta, patron, modo, archivos);
                }
        }

        // El único archivo que casa de su directorio: sin otras líneas al lado, callarlo es decir que no hay coincidencias (o dar un
        // error, con el código 1 del grep de GNU al llegar a un NUL después de haber escrito una línea).
        [Theory]
        [FilasMotor(nameof(FilasDirectorio), isRg: false)]
        [FilasMotor(nameof(FilasDirectorio), isRg: true)]
        public void ElUnicoQueCasaDeSuDirectorio_SaleOSeNombra(string motor, string modo)
        {
            // Arrange
            Instalar(motor);

            using (new AssertionScope())
                foreach (string nombre in ArchivosRaros.Keys)
                {
                    Dictionary<string, byte[]> archivos = EscribirRaros($"solo_{nombre}", nombre);

                    // Act
                    string respuesta = BuscarOError("aguja", $"solo_{nombre}", modo);

                    // Assert
                    ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, archivos);
                }
        }

        [Theory]
        [FilasMotor(nameof(FilasDirectorio), isRg: false)]
        [FilasMotor(nameof(FilasDirectorio), isRg: true)]
        public void UnArchivoPedido_SaleOSeNombra(string motor, string modo)
        {
            // Arrange
            Instalar(motor);
            Dictionary<string, byte[]> archivos = EscribirRaros("raros");

            using (new AssertionScope())
                foreach ((string ruta, byte[] datos) in archivos)
                    foreach (string patron in PatronesAguja)
                    {
                        // Act
                        string respuesta = BuscarOError(patron, ruta, modo);

                        // Assert
                        ComprobarQueSaleOSeNombra(respuesta, patron, modo, new Dictionary<string, byte[]> { [ruta] = datos });
                    }
        }

        // De un archivo pedido con un NUL en lo primero que lee (64 KiB), rg solo dice que casa. Con contexto, y una línea que enseñar
        // delante de la coincidencia, ni eso: no escribe nada y sale con 1, como si no casara. «vaciado» es el log que logrotate vacía
        // (copytruncate) mientras el programa lo tiene abierto: empieza por ceros.
        [TheoryRequisito(RequisitoEnum.Rg)]
        [InlineData("vaciado", 1)]
        [InlineData("vaciado", 3)]
        [InlineData("cortado", 1)]
        [InlineData("cortado", 3)]
        [InlineData("no casa", 1)]
        public void ArchivoPedidoConUnNul_ConContextoRgDiceLoMismoQueSinEl(string archivo, int contexto)
        {
            // Arrange
            Instalar("rg");
            byte[] buscada = Encoding.UTF8.GetBytes(archivo == "no casa" ? "nada\n" : "aguja uno\n");
            byte[] lineas = [.. Relleno(1), .. buscada, .. Relleno(1)];
            File.WriteAllBytes(Path.Combine(_datos, "app.log"), archivo == "cortado" ? [.. lineas, .. new byte[4096]] : [.. new byte[4096], .. lineas]);

            // Act
            string sinContexto = Buscar("aguja", "app.log", 50, lcAll: IdiomaUtf8);
            string conContexto = Buscar("aguja", "app.log", 50, contexto: contexto, lcAll: IdiomaUtf8);

            // Assert
            _ = sinContexto.Should().StartWith(archivo == "no casa" ? "No se encontraron coincidencias" : "app.log: binary file matches");
            _ = conContexto.Should().Be(sinContexto);
        }

        private Dictionary<string, byte[]> EscribirRaros(string directorio, params string[] nombres)
        {
            Dictionary<string, byte[]> archivos = [];
            _ = Directory.CreateDirectory(Path.Combine(_datos, directorio));
            foreach (string nombre in nombres is [] ? [.. ArchivosRaros.Keys] : nombres)
            {
                File.WriteAllBytes(Path.Combine(_datos, directorio, nombre), ArchivosRaros[nombre]);
                archivos.Add($"{directorio}/{nombre}", ArchivosRaros[nombre]);
            }

            return archivos;
        }

        // Lo que vería el cliente en un idioma UTF-8, con el mensaje si es un error.
        private string BuscarOError(string patron, string ruta, string modo, int limite = 200, int? porArchivo = null, string? limites = null, int segundos = 60, bool isSigpipePorDefecto = false)
        {
            try
            {
                return Buscar(patron, ruta, limite, porArchivo, contexto: modo == ModoContexto ? 1 : 0, isContar: modo == ModoContar, lcAll: IdiomaUtf8, limites: limites, segundos: segundos, isSigpipePorDefecto: isSigpipePorDefecto);
            }
            catch (NativeSshException ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }
    }
}
