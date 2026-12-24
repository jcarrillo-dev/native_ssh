using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Buffers
{
    // Los casos concretos de los cortes y limpiezas de antes de tapar en que quedaba un trozo de un secreto, como pruebas
    // permanentes (el fuzz de CorteSinTrozoFuzzTests los cubre al azar; estos fijan cada uno).
    public sealed class CorteSinTrozoCasosTests
    {
        private static SecretosSesion Sesion(params string[] secretos)
        {
            SecretosSesion sesion = new();
            foreach (string secreto in secretos)
                _ = sesion.Registrar(Encoding.UTF8.GetBytes(secreto));
            return sesion;
        }

        private static string Depurado(string errores, SecretosSesion sesion) =>
            HerramientasSsh.DepurarErrores(new ResultadoCanalExec(1, null, ReadOnlyMemory<byte>.Empty, Encoding.UTF8.GetBytes(errores), false) { IsErroresIncompletos = true }, sesion).Citado;

        // La primitiva del corte, por su contrato: un corte que cae dentro de una aparición va delante de ella (o detrás, con
        // isIncluirAparicion); con el final por llegar, lo dudoso del final no se deja aunque el corte caiga antes, y una
        // aparición entera que lo contiene se queda.
        [Theory]
        [InlineData("ab hunter2-prod-2024 cd", 8, false, false, 3)]
        [InlineData("ab hunter2-prod-2024 cd", 8, false, true, 20)]
        [InlineData("ab hunter2-prod-2024 cd", 23, false, false, 23)]
        [InlineData("ab hunter2-prod-2024 hunt", 25, true, false, 21)]
        [InlineData("ab hunter2-prod-2024 hunt", 23, true, false, 21)]
        [InlineData("ab hunter2", 10, true, false, 3)]
        [InlineData("ab hunter2-pr", 13, true, false, 3)]
        public void Primitiva_CorteFueraDeLasApariciones(string datos, int corte, bool isFinalIncompleto, bool isIncluirAparicion, int esperado)
        {
            // Act
            EstadoSecretosEnum estado = TapadoSecretos.CorteSinTrozo(Encoding.UTF8.GetBytes(datos), corte, isFinalIncompleto, Sesion("hunter2", "hunter2-prod-2024"), out int fin, out List<(int Inicio, int Fin)> tramos, isIncluirAparicion);

            // Assert
            _ = estado.Should().Be(EstadoSecretosEnum.Buscados);
            _ = fin.Should().Be(esperado);
            _ = tramos.Should().NotContain(t => t.Fin > fin);
        }

        // Un stderr incompleto que acaba en un secreto ENTERO cuyo final repite su principio (o en uno que acaba como empieza
        // otro): antes se quitaba ese final como «principio de un secreto» y lo que quedaba salía en claro, sin marca.
        [Theory]
        [InlineData("Error: acceso denegado en /srv/aX9kLm7Qa\n", "aX9kLm7Qa")]
        [InlineData("Error: clave rechazada: s3cr3ts", "s3cr3ts")]
        [InlineData("Error: clave rechazada: Pf7Kd2Lq9Wv4Mn6BrP", "Pf7Kd2Lq9Wv4Mn6BrP")]
        [InlineData("Error: clave rechazada: abcXYZabc", "abcXYZabc")]
        [InlineData("Error: acceso denegado en /srv/ClaveAdminA\n", "ClaveAdminA", "AlphaKey99")]
        public void DepurarErrores_StderrIncompletoQueAcabaEnUnSecretoEntero_SaleLaMarca(string errores, params string[] secretos)
        {
            // Act
            string citado = Depurado(errores, Sesion(secretos));

            // Assert
            _ = CorteSinTrozoFuzzTests.Trozo(citado, secretos).Should().BeNull($"«{citado}»");
            _ = citado.Should().Contain(TapadoSecretos.Marca).And.EndWith(" […]");
        }

        // Un secreto dentro de otro: el stderr se corta a mitad del largo, detrás del corto entero. Antes, la cota de la última
        // aparición completa dejaba a la vista lo de delante del corto (un trozo del largo).
        [Fact]
        public void DepurarErrores_CortadoDetrasDeUnSecretoQueVaDentroDeOtro_NoDejaLoDeDelante()
        {
            // Act
            string citado = Depurado("Error: token LONGPREFIX_XYZW_ta", Sesion("LONGPREFIX_XYZW_tail", "XYZW"));

            // Assert
            _ = CorteSinTrozoFuzzTests.Trozo(citado, ["LONGPREFIX_XYZW_tail", "XYZW"]).Should().BeNull($"«{citado}»");
            _ = citado.Should().StartWith("Error: token");
        }

        // La vista previa de guardarSalida con un secreto partido por una secuencia de escape justo en el corte de 513 bytes
        // del servidor: antes lanzaba ArgumentOutOfRangeException (el comando, ya terminado con 0, quedaba en Error con -1), y
        // sin el escape detrás el secreto desaparecía sin marca. Sale la marca y la línea cortada.
        [Theory]
        [InlineData(496, "aX9k\u001b[0mLm7Qa\u001b[0m")]
        [InlineData(500, "aX9k\u001b[0mLm7Qa")]
        public void VistaPreviaGuardarSalida_SecretoPartidoPorUnEscapeEnElCorte_SaleLaMarcaSinExcepcion(int relleno, string final)
        {
            // Arrange
            byte[] linea = Encoding.UTF8.GetBytes(new string('x', relleno) + final);
            byte[] vista = [.. linea, (byte)'\n'];

            // Act
            string texto = SalidaGuardada.ComponerVistaPrevia(vista, 1, false, isCortadaAlFinal: false, Sesion("aX9kLm7Qa"));

            // Assert
            _ = linea.Length.Should().Be(SalidaGuardada.MaxBytesLineaVistaPrevia + 1);
            _ = CorteSinTrozoFuzzTests.Trozo(texto, ["aX9kLm7Qa"]).Should().BeNull($"«{texto}»");
            _ = texto.Should().Be(new string('x', relleno) + TapadoSecretos.Marca + " […]\n");
        }

        // Una línea cortada por el servidor que acaba en un escape suelto delante del principio de un secreto ('\e' + 'aX9kL'): al
        // limpiar, '\ea' es una secuencia de dos bytes que se come la primera letra, y lo de detrás ('X9kL') ya no es el principio
        // de nada. Lo dudoso del final se mide en la línea tal cual y no se enseña.
        [Fact]
        public void VistaPreviaGuardarSalida_EscapeQueSeComeElPrincipioDeUnSecretoEnElCorte_NoDejaElResto()
        {
            // Arrange
            byte[] linea = Encoding.UTF8.GetBytes(new string('x', 507) + "\u001baX9kL");
            byte[] vista = [.. linea, (byte)'\n'];

            // Act
            string texto = SalidaGuardada.ComponerVistaPrevia(vista, 1, false, isCortadaAlFinal: false, Sesion("aX9kLm7Qa"));

            // Assert
            _ = linea.Length.Should().Be(SalidaGuardada.MaxBytesLineaVistaPrevia + 1);
            _ = texto.Should().Be(new string('x', 507) + " […]\n");
        }

        private static string EscritoPorTrozos(SecretosSesion sesion, params string[] escrituras)
        {
            using MemoryStream archivo = new();
            HerramientasSsh.TopeLogLocal flujo = new(archivo, long.MaxValue, [], string.Empty, sesion);
            foreach (string escritura in escrituras)
                flujo.Write(Encoding.UTF8.GetBytes(escritura));
            flujo.Cerrar();
            string escrito = Encoding.UTF8.GetString(archivo.ToArray());
            flujo.Borrar();
            return escrito;
        }

        // El archivo local de guardarLocal con dos secretos que se solapan, partidos entre dos lecturas del canal detrás del
        // primero entero: antes se escribía la marca del primero y el resto del segundo en claro.
        [Theory]
        [InlineData("log: ClaveAdmin", "Root99\n", "log: {0}\n", "ClaveAdmin", "AdminRoot99")]
        [InlineData("linea: aba123aba", "123aba\n", "linea: {0}\n", "aba123aba")]
        public void TopeLogLocal_SolapadosPartidosEntreDosLecturas_UnaSolaMarca(string primera, string segunda, string esperado, params string[] secretos)
        {
            // Act
            string escrito = EscritoPorTrozos(Sesion(secretos), primera, segunda);

            // Assert
            _ = escrito.Should().Be(string.Format(System.Globalization.CultureInfo.InvariantCulture, esperado, TapadoSecretos.Marca));
        }

        // «PASS=hunter2-prod-2024 fin» partido en dos escrituras en cada byte, con 'hunter2' y 'hunter2-prod-2024' en la sesión
        // (la misma base en dos contraseñas): una sola marca en todos los cortes. Y con 'abcdefgh' y 'efghijkl' solapados.
        [Theory]
        [InlineData("PASS=hunter2-prod-2024 fin", "PASS={0} fin", "hunter2", "hunter2-prod-2024")]
        [InlineData("PASS=abcdefghijkl fin", "PASS={0} fin", "abcdefgh", "efghijkl")]
        public void TopeLogLocal_SolapadosPartidosEnCadaByte_UnaSolaMarca(string linea, string esperado, params string[] secretos)
        {
            for (int corte = 0; corte <= linea.Length; corte++)
            {
                // Act
                string escrito = EscritoPorTrozos(Sesion(secretos), linea[..corte], linea[corte..]);

                // Assert
                _ = escrito.Should().Be(string.Format(System.Globalization.CultureInfo.InvariantCulture, esperado, TapadoSecretos.Marca), $"con el corte en el byte {corte}");
            }
        }

        // La vista previa del archivo local de guardarLocal con un secreto de 188 bytes repetido 18 veces en una línea, en el
        // archivo tal cual (llegó con ssh_input después de escribirlo): ni el principio de la línea (cortado a 512 caracteres
        // después de pasar a texto un trozo en bytes) ni su final (un archivo de más de 64 KiB de una sola línea) dejan un
        // trozo: las marcas encogen el texto y el corte en bytes partía la siguiente aparición.
        [Theory]
        [InlineData(0)]
        [InlineData(70_000)]
        public void VistaPreviaLogLocal_SecretoLargoRepetido_SinTrozo(int delante)
        {
            // Arrange
            string secreto = "TOK_SEC_" + string.Concat(Enumerable.Range(0, 11).Select(i => $"BloqueSecreto{i:D2}_")) + "FIN!";
            string directorio = Directory.CreateTempSubdirectory("ns_vistalocal_").FullName;
            string ruta = Path.Combine(directorio, "log");
            byte[] bytes = Encoding.UTF8.GetBytes(new string('x', delante) + string.Join(' ', Enumerable.Repeat(secreto, 18)) + "\n");
            File.WriteAllBytes(ruta, bytes);
            MethodInfo vistaPrevia = typeof(HerramientasSsh).GetMethod("VistaPreviaLogLocal", BindingFlags.NonPublic | BindingFlags.Static)!;
            try
            {
                // Act
                string vista = (string)vistaPrevia.Invoke(null, [ruta, (long)bytes.Length, Sesion(secreto)])!;

                // Assert
                _ = CorteSinTrozoFuzzTests.Trozo(vista, [secreto]).Should().BeNull($"«{vista}»");
                _ = vista.Should().Contain(TapadoSecretos.Marca);
                _ = delante == 0 ? vista.Should().EndWith(" […]\n", "la línea sigue") : vista.Should().StartWith("[…]", "es el final de una línea de más de 64 KiB");
                // Las marcas encogen la línea y el corte en bytes da para lo que encogen: se enseñan los 512 caracteres (17 marcas
                // enteras y sus espacios), no menos.
                _ = (vista.Length - vista.Replace(TapadoSecretos.Marca, string.Empty, StringComparison.Ordinal).Length).Should().Be(17 * TapadoSecretos.Marca.Length);
            }
            finally
            {
                File.Delete(ruta);
                Directory.Delete(directorio);
            }
        }

        // El corte en bytes de la vista previa del archivo local cae, aun con lo que encoge la marca, dentro de una aparición: va
        // detrás de ella (sale entera, como la marca), no a mitad.
        [Fact]
        public void VistaPreviaLogLocal_CorteEnBytesDentroDeUnaAparicion_LaDejaEntera()
        {
            // Arrange: el secreto (60 bytes) empieza en el byte 2040; el corte en bytes (2052, y 32 más por lo que encoge) cae
            // dentro.
            const string Secreto = "TOK_SEC_BloqueSecreto00_BloqueSecreto01_BloqueSecreto02_FIN!";
            string directorio = Directory.CreateTempSubdirectory("ns_vistalocal_").FullName;
            string ruta = Path.Combine(directorio, "log");
            byte[] bytes = Encoding.UTF8.GetBytes(new string('x', 2040) + Secreto + " fin\n");
            File.WriteAllBytes(ruta, bytes);
            MethodInfo vistaPrevia = typeof(HerramientasSsh).GetMethod("VistaPreviaLogLocal", BindingFlags.NonPublic | BindingFlags.Static)!;
            try
            {
                // Act
                string vista = (string)vistaPrevia.Invoke(null, [ruta, (long)bytes.Length, Sesion(Secreto)])!;

                // Assert
                _ = Secreto.Length.Should().Be(60);
                _ = vista.Should().Be(new string('x', 512) + " […]\n");
            }
            finally
            {
                File.Delete(ruta);
                Directory.Delete(directorio);
            }
        }

        // Un archivo local de guardarLocal cortado por el tope a mitad de un secreto que llegó con ssh_input después de
        // escribirlo (al escribir no se conocía y no se tapó): la última línea, sin salto al final, acaba en su principio. La
        // vista previa no lo enseña y la línea lleva « […]»; antes salía tal cual. Con el salto al final la línea está entera y
        // sale igual (el secreto no llegó a escribirse entero).
        [Theory]
        [InlineData("uno\nfin: Rk4Tq8", "uno\nfin:  […]\n")]
        [InlineData("uno\nRk4Tq8", "uno\n […]\n")]
        [InlineData("uno\nfin: Rk4Tq8\n", "uno\nfin: Rk4Tq8\n")]
        public void VistaPreviaLogLocal_UltimaLineaSinSaltoQueAcabaEnElPrincipioDeUnSecreto_NoLoEnsena(string contenido, string esperada)
        {
            // Arrange
            const string Secreto = "Rk4Tq8Wz2R";
            string directorio = Directory.CreateTempSubdirectory("ns_vistalocal_").FullName;
            string ruta = Path.Combine(directorio, "log");
            byte[] bytes = Encoding.UTF8.GetBytes(contenido);
            File.WriteAllBytes(ruta, bytes);
            MethodInfo vistaPrevia = typeof(HerramientasSsh).GetMethod("VistaPreviaLogLocal", BindingFlags.NonPublic | BindingFlags.Static)!;
            try
            {
                // Act
                string vista = (string)vistaPrevia.Invoke(null, [ruta, (long)bytes.Length, Sesion(Secreto)])!;

                // Assert
                _ = vista.Should().Be(esperada);
            }
            finally
            {
                File.Delete(ruta);
                Directory.Delete(directorio);
            }
        }

        // Lo mismo con un archivo de más de 64 KiB de una sola línea (se enseña su final).
        [Fact]
        public void VistaPreviaLogLocal_LineaLargaSinSaltoQueAcabaEnElPrincipioDeUnSecreto_NoLoEnsena()
        {
            // Arrange
            const string Secreto = "Rk4Tq8Wz2R";
            string directorio = Directory.CreateTempSubdirectory("ns_vistalocal_").FullName;
            string ruta = Path.Combine(directorio, "log");
            byte[] bytes = Encoding.UTF8.GetBytes(new string('x', 70_000) + "Rk4Tq8");
            File.WriteAllBytes(ruta, bytes);
            MethodInfo vistaPrevia = typeof(HerramientasSsh).GetMethod("VistaPreviaLogLocal", BindingFlags.NonPublic | BindingFlags.Static)!;
            try
            {
                // Act
                string vista = (string)vistaPrevia.Invoke(null, [ruta, (long)bytes.Length, Sesion(Secreto)])!;

                // Assert
                _ = vista.Should().Be("[…]" + new string('x', 512) + " […]\n");
            }
            finally
            {
                File.Delete(ruta);
                Directory.Delete(directorio);
            }
        }

        // La línea de un servidor sin bash con un BEL dentro de un secreto, justo en el corte de 300 caracteres: al quitar el
        // control el secreto se recomponía en claro y el corte lo partía.
        [Fact]
        public void RespuestaSinBash_ControlDentroDeUnSecretoEnElCorte_SinTrozo()
        {
            // Arrange
            ContextoTapado? anterior = ContextoTapado.Actual;
            ContextoTapado.Actual = new ContextoTapado();
            ContextoTapado.Anotar(Sesion("S3cr3tPass99"));
            try
            {
                // Act
                string limpia = RespuestaSinBash.Limpiar("ash: bash: not found - " + new string('x', 271) + "S3cr3t\u0007Pass99");

                // Assert
                _ = CorteSinTrozoFuzzTests.Trozo(limpia, ["S3cr3tPass99"]).Should().BeNull($"«{limpia}»");
                _ = limpia.Should().StartWith("ash: bash: not found - xxx");
            }
            finally
            {
                ContextoTapado.Actual = anterior;
            }
        }
    }
}
