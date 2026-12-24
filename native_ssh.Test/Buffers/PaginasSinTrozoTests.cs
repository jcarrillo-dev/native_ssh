using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Buffers
{
    // La salida de un comando que llegó antes de registrar un secreto con ssh_input está en claro en su búfer (se tapa lo que
    // llega desde el registro). Ninguna página que la lee después (la primera respuesta de ssh_exec, ssh_output desde
    // cualquier desdeByte) deja un trozo de un secreto de la sesión en sus extremos, y leídas seguidas no pierden ni repiten
    // nada: siguienteByte es donde empieza de verdad la siguiente. Con la salida en curso, lo que al final puede ser el
    // principio de un secreto no se da hasta saberlo, como lo retenido del búfer.
    public sealed partial class PaginasSinTrozoTests
    {
        private const string Secreto = "Pq9Zt4Lm2Wx7";
        private const string Relleno = ".~#=%+,/ ";

        private static readonly string[][] Familias =
        [
            ["s3cr3ts", "aX9kLm7Qa"],
            ["hunter2", "hunter2-prod-2024"],
            ["ClaveAdminA", "AlphaKey99"],
            ["TOK_SEC_BloqueSecreto00_BloqueSecreto01_BloqueSecreto02_FIN!"],
            ["LONGPREFIX_XYZW_tail", "XYZW"],
            ["abababab", "bababa"],
            ["aba123aba"],
            ["clave€ñandú😀Q"],
        ];

        private static byte[] Utf8(string texto) => Encoding.UTF8.GetBytes(texto);

        // Un búfer de ssh_exec con la sesión, 'antes' escrito y, después, los secretos registrados en la sesión.
        private static (BufferSalida Salida, SecretosSesion Sesion) Buffer(string antes, params string[] secretos)
        {
            SecretosSesion sesion = new();
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            salida.Escribir(Utf8(antes));
            foreach (string secreto in secretos)
                _ = sesion.Registrar(Utf8(secreto));
            return (salida, sesion);
        }

        [GeneratedRegex(@"(\[native_ssh: secreto oculto\])+")]
        private static partial Regex MarcasSeguidas();

        [Fact]
        public void PaginaQueCortaUnSecretoRegistradoDespues_AcabaDelanteYLaSiguienteLoTapaEntero()
        {
            // Arrange: el corte de 64 bytes cae a 6 bytes del principio del secreto.
            (BufferSalida salida, _) = Buffer(new string('x', 58) + Secreto + " fin\n", Secreto);
            salida.Cerrar();

            // Act
            PaginaSalida primera = PaginadorSalida.Leer(salida, 0, 64, isFinalizada: true);
            PaginaSalida segunda = PaginadorSalida.Leer(salida, primera.Siguiente, 64, isFinalizada: true);

            // Assert
            _ = primera.Texto.Should().Be(new string('x', 58));
            _ = primera.Siguiente.Should().Be(58);
            _ = primera.HasMas.Should().BeTrue();
            _ = segunda.Texto.Should().Be(TapadoSecretos.Marca + " fin\n");
            _ = segunda.HasMas.Should().BeFalse();
        }

        // Una aparición más larga que la marca que cruza el final de la página, con sitio para la marca en ella: la página acaba
        // delante y la siguiente la da entera, con una sola marca. Sin el corte, la marca iría en esta (cabe) y otra en la
        // siguiente, que empezaría a mitad del secreto.
        [Fact]
        public void PaginaQueCortaUnSecretoMasLargoQueLaMarca_LaSiguienteLoDaEnteroConUnaMarca()
        {
            // Arrange: el secreto (60 bytes) empieza en el byte 10 y la página de 64 lo corta.
            const string Largo = "TOK_SEC_BloqueSecreto00_BloqueSecreto01_BloqueSecreto02_FIN!";
            (BufferSalida salida, _) = Buffer(new string('x', 10) + Largo + " fin\n", Largo);
            salida.Cerrar();

            // Act
            PaginaSalida primera = PaginadorSalida.Leer(salida, 0, 64, isFinalizada: true);
            PaginaSalida segunda = PaginadorSalida.Leer(salida, primera.Siguiente, 64, isFinalizada: true);

            // Assert
            _ = primera.Texto.Should().Be(new string('x', 10));
            _ = primera.Siguiente.Should().Be(10);
            _ = segunda.Texto.Should().Be(TapadoSecretos.Marca + " fin");
        }

        [Fact]
        public void PaginaPedidaDesdeDentroDeUnSecreto_EmpiezaConLaMarca()
        {
            // Arrange
            (BufferSalida salida, _) = Buffer("abc " + Secreto + " fin\n", Secreto);
            salida.Cerrar();

            // Act
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 4 + 5, 64, isFinalizada: true);

            // Assert
            _ = pagina.Texto.Should().Be(TapadoSecretos.Marca + " fin\n");
            _ = pagina.Desde.Should().Be(9);
        }

        // Con la salida en curso, lo del final que puede ser el principio de un secreto no se da hasta saberlo; terminada así, sale
        // como la marca, como lo que el búfer retuvo y enmascara al cerrarse (el lado seguro). El secreto se registra después de
        // escribir la salida, y el búfer no retuvo nada: lo tapa la página, que no sabe cuándo se registró. Antes salía en claro
        // («terminada, ese final es el de verdad»), y con el mismo secreto registrado antes salía la marca.
        [Fact]
        public void FinalDeUnaSalidaEnCursoQueEsElPrincipioDeUnSecreto_NoSeDaHastaSaberloYTerminadaSaleComoLaMarca()
        {
            // Arrange
            (BufferSalida salida, _) = Buffer("abc " + Secreto[..6], Secreto);

            // Act
            PaginaSalida enCurso = PaginadorSalida.Leer(salida, 0, 64, isFinalizada: false);
            salida.Cerrar();
            PaginaSalida terminada = PaginadorSalida.Leer(salida, 0, 64, isFinalizada: true);

            // Assert
            _ = enCurso.Texto.Should().Be("abc ");
            _ = enCurso.Siguiente.Should().Be(4);
            _ = enCurso.HasMas.Should().BeFalse("lo dudoso del final se retiene, como lo retenido del búfer");
            _ = terminada.Texto.Should().Be("abc " + TapadoSecretos.Marca, "terminada, lo que al final puede ser el principio de un secreto sale como la marca");
        }

        // Fuzz con semilla fija: salidas con secretos enteros entre relleno, escritas antes de registrarlos; páginas de tamaño
        // al azar leídas seguidas desde 0 y una suelta desde un byte al azar. Ninguna deja un trozo ni parte la marca, ninguna
        // se queda sin avanzar, y seguidas (con la salida terminada) dan lo mismo que tapar la salida entera de una vez (con las
        // marcas seguidas juntas: una aparición que pasa de una página sale con una marca en cada una).
        [Fact]
        public void PaginasSeguidasYDesdeCualquierByte_SinTrozoNiPerdidaNiRepeticion()
        {
            // Arrange
            Random azar = new(19101);
            List<string> fallos = [];

            // Act
            for (int it = 0; it < 4000; it++)
            {
                string[] familia = Familias[azar.Next(Familias.Length)];
                StringBuilder generado = new();
                for (int ficha = azar.Next(1, 30); ficha > 0; ficha--)
                    _ = azar.Next(100) < 30
                        ? generado.Append(familia[azar.Next(familia.Length)])
                        : generado.Append(Relleno[azar.Next(Relleno.Length)], azar.Next(1, 40));
                string texto = generado.ToString();
                (BufferSalida salida, SecretosSesion sesion) = Buffer(texto, familia);
                bool isTerminada = azar.Next(3) != 0;
                if (isTerminada)
                    salida.Cerrar();
                int maxBytes = azar.Next(4, 150);

                StringBuilder juntas = new();
                long desde = 0;
                for (int n = 0; n < 100_000; n++)
                {
                    PaginaSalida pagina = PaginadorSalida.Leer(salida, desde, maxBytes, isFinalizada: isTerminada);
                    string? trozo = CorteSinTrozoFuzzTests.Trozo(pagina.Texto, familia);
                    if (trozo is not null || CorteSinTrozoFuzzTests.IsMarcaPartida(pagina.Texto))
                        fallos.Add($"it={it} max={maxBytes} desde={desde} trozo «{trozo}» en «{pagina.Texto}» de «{texto}»");
                    _ = juntas.Append(pagina.Texto);
                    if (!pagina.HasMas)
                        break;
                    if (pagina.Siguiente <= desde)
                    {
                        fallos.Add($"it={it} max={maxBytes} sin avanzar en {desde} de «{texto}»");
                        break;
                    }

                    desde = pagina.Siguiente;
                }

                string esperado = TapadoSecretos.ATexto(Utf8(texto), sesion, out _);
                if (isTerminada && MarcasSeguidas().Replace(juntas.ToString(), TapadoSecretos.Marca) != MarcasSeguidas().Replace(esperado, TapadoSecretos.Marca))
                    fallos.Add($"it={it} max={maxBytes} juntas «{juntas}» frente a «{esperado}»");

                long suelto = azar.Next(0, Utf8(texto).Length);
                PaginaSalida suelta = PaginadorSalida.Leer(salida, suelto, maxBytes, isFinalizada: isTerminada);
                string? trozoSuelto = CorteSinTrozoFuzzTests.Trozo(suelta.Texto, familia);
                if (trozoSuelto is not null || CorteSinTrozoFuzzTests.IsMarcaPartida(suelta.Texto))
                    fallos.Add($"it={it} max={maxBytes} desde suelto {suelto}: trozo «{trozoSuelto}» en «{suelta.Texto}» de «{texto}»");
            }

            // Assert
            _ = fallos.Should().BeEmpty($"de 4000 iteraciones, {fallos.Count} fallaron; las primeras:\n{string.Join('\n', fallos.Take(6))}");
        }
    }
}
