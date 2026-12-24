using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Protocolo.Salida;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Buffers
{
    // Ninguna respuesta enseña un trozo de la marca de un secreto tapado: un trozo no lleva el aviso (la frontera busca la
    // marca entera) y pasa el rechazo de ssh_write_file y ssh_replace_file_content. Cada recorte de un texto que puede llevar
    // la marca (lo tapado antes de transformarlo, FiltroTapado.TaparAntesDeTransformar, y lo tapado en bytes) se barre con
    // la marca a caballo del corte en cada posición: sale entera o no sale. Y lo que escapa ese texto deja la marca tal cual.
    // El relleno es de 'X' delante y 'Z' detrás, letras que la marca no lleva (FiltroPrueba.IsSinTrozoTrasX e
    // IsSinTrozoAntesDeZ).
    public sealed class MarcaEnteraTests
    {
        private static string Texto(int delante, int detras) => new string('X', delante) + Marca + new string('Z', detras);

        // Un método privado estático (con ese nombre solo hay uno en su tipo).
        private static string Invocar(Type tipo, string nombre, params object?[] argumentos) =>
            (string)tipo.GetMethod(nombre, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, argumentos)!;

        // Un recorte que deja el principio en 'corte' caracteres: la marca empieza en cada posición desde la que acaba justo en
        // el corte hasta la que empieza en él.
        private static void BarrerPrincipio(int corte, Func<string, string> recortar, string que)
        {
            for (int delante = corte - Marca.Length; delante <= corte; delante++)
            {
                string recortado = recortar(Texto(delante, 60));
                _ = IsSinTrozoTrasX(recortado).Should().BeTrue($"{que}, con la marca desde el carácter {delante}: «{recortado[Math.Max(0, recortado.Length - 60)..]}»");
            }
        }

        // Un recorte que deja los últimos 'enseñados' caracteres: el corte cae en cada posición de la marca.
        private static void BarrerFinal(int ensenados, int delante, Func<string, string> recortar, string que)
        {
            for (int detras = ensenados - Marca.Length; detras <= ensenados; detras++)
            {
                string recortado = recortar(Texto(delante, detras));
                _ = IsSinTrozoAntesDeZ(recortado).Should().BeTrue($"{que}, con {detras} caracteres detrás de la marca: «{recortado[..Math.Min(recortado.Length, 120)]}»");
            }
        }

        [Fact]
        public void SalidaDelScriptEnUnError_SusUltimos2000Caracteres_NoEmpiezanEnUnTrozoDeLaMarca()
        {
            BarrerFinal(InformeEscritura.MaxCaracteresSalidaEnError, 500, InformeEscritura.DescribirSalidaDelScript, "DescribirSalidaDelScript");
            BarrerFinal(InformeEscritura.MaxCaracteresSalidaEnError, 500, InformeEscritura.AcotarSalidaDelScript, "AcotarSalidaDelScript");
        }

        [Fact]
        public void LineaDelPerfilSinBash_AcotadaA300_NoAcabaEnUnTrozoDeLaMarca() =>
            BarrerPrincipio(300, RespuestaSinBash.Limpiar, "RespuestaSinBash.Limpiar");

        [Fact]
        public void DescripcionDeUnaPeticion_RecortadaA120_NoAcabaEnUnTrozoDeLaMarca() =>
            BarrerPrincipio(119, t => Invocar(typeof(HerramientasSsh), "Recortar", t, null), "HerramientasSsh.Recortar");

        [Fact]
        public void ValorDeUnArgumentoConOtroTipo_RecortadoA40_NoAcabaEnUnTrozoDeLaMarca() =>
            BarrerPrincipio(39, t => Invocar(typeof(ValidadorArgumentos), "Recortar", t), "ValidadorArgumentos.Recortar");

        [Fact]
        public void ErroresDeLaBusqueda_AcotadosA1000_NoAcabanEnUnTrozoDeLaMarca() =>
            BarrerPrincipio(1000, t => Invocar(typeof(HerramientasSsh), "AcotarErrores", t), "AcotarErrores");

        [Fact]
        public void ValorDelServidorSaneado_RecortadoA200_NoAcabaEnUnTrozoDeLaMarca() =>
            BarrerPrincipio(HerramientasSsh.MaxCaracteresValorServidor, HerramientasSsh.Sanear, "Sanear");

        // La vista previa de ssh_logs con guardarLocal: el principio de cada línea (512 caracteres) y, de una línea de más de
        // 64 KiB, su final.
        [Fact]
        public void VistaPreviaDeGuardarLocal_LineasRecortadas_NoTienenUnTrozoDeLaMarca()
        {
            string archivo = Path.Combine(Path.GetTempPath(), $"ns_marcaentera_{Guid.NewGuid():N}.log");
            try
            {
                for (int delante = 512 - Marca.Length; delante <= 512; delante++)
                {
                    File.WriteAllText(archivo, Texto(delante, 60) + "\n");
                    string vista = Invocar(typeof(HerramientasSsh), "VistaPreviaLogLocal", archivo, new FileInfo(archivo).Length, null);
                    _ = IsSinTrozoTrasX(vista).Should().BeTrue($"principio de línea, marca desde {delante}: «{vista}»");
                }

                for (int detras = 512 - Marca.Length; detras <= 512; detras++)
                {
                    File.WriteAllText(archivo, Texto(70_000, detras) + "\n");
                    // El final de una línea de más de 64 KiB va detrás de '[…]', que no es un trozo de la marca.
                    string vista = Invocar(typeof(HerramientasSsh), "VistaPreviaLogLocal", archivo, new FileInfo(archivo).Length, null);
                    _ = vista.Should().StartWith("[…]");
                    _ = IsSinTrozoAntesDeZ(vista["[…]".Length..]).Should().BeTrue($"final de línea, {detras} detrás: «{vista[..Math.Min(vista.Length, 80)]}»");
                }
            }
            finally
            {
                File.Delete(archivo);
            }
        }

        // La vista previa de guardarSalida corta cada línea a 512 bytes: un secreto a caballo del corte no deja marca partida.
        [Fact]
        public void VistaPreviaDeGuardarSalida_SecretoEnElCorte_LaMarcaSaleEnteraONoSale()
        {
            // Arrange
            const string Secreto = "VistaPrevia-Secreto-0123";
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));

            for (int delante = SalidaGuardada.MaxBytesLineaVistaPrevia - Secreto.Length; delante <= SalidaGuardada.MaxBytesLineaVistaPrevia; delante++)
            {
                byte[] linea = Encoding.UTF8.GetBytes(new string('X', delante) + Secreto + new string('Z', 40) + "\n");

                // Act
                string vista = SalidaGuardada.ComponerVistaPrevia(linea, 1, isSinSaltoFinal: false, isCortadaAlFinal: false, secretos);

                // Assert
                _ = vista.Should().NotContain("Secreto-01");
                _ = IsSinTrozoTrasX(vista).Should().BeTrue($"secreto desde el byte {delante}: «{vista[Math.Max(0, vista.Length - 60)..]}»");
            }
        }

        // Las páginas de ssh_exec y ssh_output: una marca que no cabe en la página la deja para la siguiente, entera.
        [Fact]
        public void PaginasDeLaSalida_SecretoEnElLimite_CadaPaginaLlevaLaMarcaEnteraONada()
        {
            // Arrange
            const string Secreto = "Pagina-Secreto-0123";
            const int MaxBytes = 128;
            for (int delante = MaxBytes - Marca.Length; delante <= MaxBytes; delante++)
            {
                SecretosSesion secretos = new();
                _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
                BufferSalida salida = new(1024 * 1024, TimeProvider.System);
                salida.UsarSecretosSesion(secretos);
                salida.Escribir(Encoding.UTF8.GetBytes(new string('X', delante) + Secreto + new string('Z', 40) + "\n"));
                salida.Cerrar();

                // Act
                PaginaSalida primera = PaginadorSalida.Leer(salida, 0, MaxBytes, isFinalizada: true, isComoTerminal: true);
                PaginaSalida segunda = PaginadorSalida.Leer(salida, primera.Siguiente, MaxBytes, isFinalizada: true, isComoTerminal: true);

                // Assert
                _ = IsSinTrozoTrasX(primera.Texto).Should().BeTrue($"primera página, secreto desde {delante}: «{primera.Texto}»");
                _ = IsSinTrozoAntesDeZ(primera.Texto + segunda.Texto).Should().BeTrue($"las dos páginas, secreto desde {delante}");
                _ = (primera.Texto + segunda.Texto).Should().Be(new string('X', delante) + Marca + new string('Z', 40) + "\n");
            }
        }

        // Lo que escapa ']' para que un texto del servidor no cierre el '[…]' de native_ssh que lo contiene (el stderr de
        // ssh_search en su '[Aviso: …]' y los datos de sus marcas '[…: "…"]') no escapa el de la marca: la marca abre y cierra
        // lo suyo, y escapada no sería la marca.
        [Fact]
        public void EscapesDeCorchetes_DejanLaMarcaTalCual()
        {
            // Act
            string aviso = HerramientasSsh.EscaparTextoServidor($"stderr: {Marca} y ] suelto", isCorchete: true);
            string dato = Invocar(typeof(HerramientasSsh), "Marcar", $"linea \"{Marca}\" ] fin");

            // Assert
            _ = aviso.Should().Be($"stderr: {Marca} y \\u005D suelto");
            _ = dato.Should().Be($"\"linea \\\"{Marca}\\\" \\u005D fin\"");
        }

        // Los demás escapes y el saneado dejan la marca tal cual.
        [Fact]
        public void EscapesYSaneado_DejanLaMarcaTalCual()
        {
            // Arrange
            StringBuilder listado = new();
            _ = typeof(HerramientasSsh).GetMethod("EscaparNombre", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [listado, $"[{Marca}\"\t"]);

            // Act
            (string Texto, string Que)[] escapados =
            [
                (HerramientasSsh.EscaparTextoServidor($"a\tb {Marca}\n"), "EscaparTextoServidor"),
                (HerramientasSsh.DirectorioVisible($"/srv/{Marca}\r/x"), "DirectorioVisible"),
                (listado.ToString(), "EscaparNombre"),
                (HerramientasSsh.Sanear($"«valor» {Marca} \u200Bfin"), "Sanear")
            ];

            // Assert
            foreach ((string texto, string que) in escapados)
                _ = texto.Should().Contain(Marca, que);
        }
    }
}
