using System.Diagnostics;
using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using static NativeSsh.Test.Utilidades.LoQueCasa;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // Los plazos de la búsqueda: el del recuento que dice, con el grep de GNU, qué archivos llevan un NUL, y el de los nombres de los
    // binarios. Agotados, salen todas las líneas igual, y la respuesta dice lo que no se ha mirado.
    public sealed partial class MotoresBusquedaTests
    {
        // Una coincidencia al principio y, lejos, un NUL dentro de otra línea que casa y otra coincidencia detrás.
        private static readonly byte[] NulEnLaLinea = [.. "aguja uno\n"u8, .. Relleno(200), .. "aguja\0dos\n"u8, .. Relleno(1), .. "aguja tres\n"u8];

        // El recuento no acaba en su plazo (un log de varios GiB en un servidor lento; 'timeout' sale con 124, y el de busybox, que mata la
        // orden con TERM, con 143), o el servidor no tiene 'timeout' (127): las líneas salen todas sin contarlas antes, también las de
        // detrás de un NUL, su archivo no se nombra y no hay ningún aviso. Un NUL dentro de una línea no parte el registro: sale en
        // ella, como los demás caracteres de control.
        [Theory]
        [InlineData("grep -P", ModoLineas, 124)]
        [InlineData("grep -P", ModoContexto, 124)]
        [InlineData("grep -E", ModoLineas, 124)]
        [InlineData("grep -P", ModoLineas, 127)]
        [InlineData("grep -P", ModoLineas, 143)]
        [InlineData("grep -P", ModoContexto, 143)]
        [InlineData("grep -E", ModoLineas, 143)]
        public void SiElRecuentoNoAcaba_SalenTodasLasLineasTambienLasDeDetrasDelNul(string motor, string modo, int codigo)
        {
            // Arrange
            Instalar(motor);
            Dictionary<string, byte[]> archivos = EscribirRaros("raros", "limpio.log", "primera.csv", "apagon.log", "un_nul.log");
            archivos.Add("raros/dentro.log", NulEnLaLinea);
            File.WriteAllBytes(Path.Combine(_datos, "raros", "dentro.log"), NulEnLaLinea);
            string corte = codigo == 143 ? "kill -TERM $$" : $"exit {codigo}";
            Sustituir("timeout", $"case \" $* \" in *' -cHsIZ '*|*' -csI '*) {corte} ;; esac\nexec {Ruta("timeout")} \"$@\"");

            using (new AssertionScope())
            {
                // Act
                string enDirectorio = BuscarOError("aguja", "raros", modo);

                // Assert
                ComprobarQueSaleOSeNombra(enDirectorio, "aguja", modo, archivos);
                _ = enDirectorio.Should().Contain(":aguja\0dos\n").And.NotContain("pueden faltarle").And.NotContain("[Aviso");
                foreach ((string ruta, byte[] datos) in archivos)
                {
                    string pedido = BuscarOError("aguja", ruta, modo);
                    ComprobarQueSaleOSeNombra(pedido, "aguja", modo, new Dictionary<string, byte[]> { [ruta] = datos });
                    _ = pedido.Should().NotContain("binary file").And.NotContain("pueden faltarle").And.NotContain("[Aviso");
                }

                _ = BuscarOError("aguja", "src/a.py", modo).Should().StartWith("No se encontraron coincidencias").And.NotContain("[Aviso");
            }
        }

        // El recuento de un archivo pedido acaba con un código que no dice nada del archivo: 'timeout' no puede arrancar (125, 126), al grep
        // lo mata una señal (137, el OOM killer) o falla (2). Es como si no diera tiempo: salen todas sus líneas, también las que no son
        // UTF-8 y las de detrás de un NUL, sin ningún error.
        [Theory]
        [InlineData(2, ModoLineas)]
        [InlineData(125, ModoLineas)]
        [InlineData(126, ModoLineas)]
        [InlineData(137, ModoLineas)]
        [InlineData(137, ModoContexto)]
        public void SiFallaElRecuentoDeUnArchivoPedido_SalenTodasSusLineas(int codigo, string modo)
        {
            // Arrange
            Instalar("grep -P");
            Dictionary<string, byte[]> archivos = EscribirRaros("raros", "limpio.log", "primera.csv", "ambos.log", "un_nul.log", "nada.log");
            string corte = codigo == 137 ? "kill -KILL $$" : $"exit {codigo}";
            Sustituir("timeout", $"case \" $* \" in *' -csI '*) {corte} ;; esac\nexec {Ruta("timeout")} \"$@\"");

            using (new AssertionScope())
                foreach ((string ruta, byte[] datos) in archivos)
                {
                    // Act
                    string respuesta = BuscarOError("aguja", ruta, modo);

                    // Assert
                    ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, new Dictionary<string, byte[]> { [ruta] = datos });
                    _ = respuesta.Should().NotStartWith("ERROR").And.NotContain("[Aviso").And.NotContain("[Puede haber").And.NotContain("pueden faltarle");
                }
        }

        // Si el archivo pedido no se puede leer, o ya no está, el recuento sale también con 2, y el grep de las líneas: la respuesta lo dice
        // una vez, y no dice que el archivo case.
        [Theory]
        [InlineData("no se puede leer", ModoLineas)]
        [InlineData("no se puede leer", ModoContexto)]
        [InlineData("no se puede leer", ModoContar)]
        [InlineData("ya no está", ModoLineas)]
        [InlineData("ya no está", ModoContexto)]
        [InlineData("ya no está", ModoContar)]
        public void UnArchivoPedidoQueNoSeLlegaALeer_NoSeDiceQueCase(string caso, string modo)
        {
            // Arrange: /proc/self/mem se abre, y leerlo desde el principio da un error.
            Instalar("grep -P");
            bool isBorrado = caso == "ya no está";
            string ruta = isBorrado ? "cambia.log" : "/proc/self/mem";
            if (isBorrado)
                CambiarAntesDe("-csI", "borrado", ruta);

            // Act
            string respuesta = BuscarOError("aguja", ruta, modo);

            // Assert
            _ = respuesta.Should().Be($"No se encontraron coincidencias para el patrón: 'aguja' en '{ruta}'.\n\n[Aviso: el motor terminó con código 2 sin mostrar el error (calla así los archivos o directorios que no puede leer, p. ej. por permisos), así que pueden faltar coincidencias.]");
        }

        // El 'timeout' de busybox (Alpine) deja un vigilante que, hasta 1 s después de acabar la orden, conserva los descriptores que heredó
        // por encima del 2. Si alguno es del guion (una tubería suya o la salida de la orden entera), la respuesta espera ese segundo en
        // cada pasada. Aquí, los que recibe 'timeout' en cada una: ninguno, aparte de los que ya tuviera la orden al empezar.
        [Theory]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg", "-l --null -e|-l --null --binary")]
        [InlineData("grep -P", "-cHsIZ|-csI|-rlsZ")]
        [InlineData("grep -E", "-cHsIZ|-csI|-rlsZ")]
        public void Timeout_NoHeredaNingunDescriptorDelGuion(string motor, string pasadas)
        {
            // Arrange: el 255 es el que usa bash para leer el guion del falso.
            const string Abiertos = "d=; for f in /proc/$$/fd/*; do case ${f##*/} in [012]|255) ;; *) [ ! -e \"$f\" ] || d+=\"${f##*/} \" ;; esac; done";
            Instalar(motor);
            _ = EscribirRaros("raros", "limpio.log", "primera.csv", "apagon.log", "pronto.log");
            string registro = Path.Combine(_raiz, "descriptores");
            Sustituir("timeout", $"{Abiertos}\nprintf '%s\\n' \"$d| $*\" >> '{registro}'\nexec {Ruta("timeout")} \"$@\"");
            (_, string alEmpezar, _) = EjecutarConErrores($"{Abiertos}; printf '%s' \"$d\"");

            // Act
            foreach (string modo in (string[])[ModoLineas, ModoContexto, ModoContar])
                foreach (string ruta in (string[])["raros", "raros/limpio.log"])
                    _ = BuscarOError("aguja", ruta, modo);

            // Assert
            string[] llamadas = File.ReadAllLines(registro);
            using (new AssertionScope())
            {
                foreach (string pasada in pasadas.Split('|'))
                    _ = llamadas.Should().Contain(l => l.Contains(pasada, StringComparison.Ordinal), "esa pasada va con 'timeout'");
                _ = llamadas.Where(l => !l.StartsWith($"{alEmpezar}| ", StringComparison.Ordinal)).Should().BeEmpty("delante de '|' van los descriptores de más");
            }
        }

        // Pasados los segundos del recuento (la lista de archivos tardó), ya no se empieza ninguno. En el segundo justo tampoco: 'timeout 0' es
        // no tener plazo, y el recuento de un archivo que no acaba se quedaría en el servidor.
        [Theory]
        [InlineData(ModoLineas, 10)]
        [InlineData(ModoLineas, 11)]
        [InlineData(ModoContexto, 11)]
        public void PasadoElPlazoDelRecuento_NoSeCuentaMas(string modo, int segundo)
        {
            // Arrange
            Instalar("grep -P");
            Dictionary<string, byte[]> archivos = EscribirRaros("raros", "limpio.log", "primera.csv", "apagon.log");
            string llamadas = AnotarLlamadas("grep");

            // Act
            string respuesta = BuscarDesdeElSegundo(segundo, "aguja", "raros", modo);

            // Assert
            using (new AssertionScope())
            {
                ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, archivos);
                _ = respuesta.Should().NotContain("pueden faltarle");
                _ = Llamadas(llamadas).Should().Contain("-nHsaZ").And.NotContain("-cHsIZ");
            }
        }

        // El recuento de un archivo pedido tiene también su plazo, los mismos 10 s: sin él, contar un log de varios GiB agotaría el de la búsqueda
        // y no saldría nada.
        [Theory]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        public void ElRecuentoDeUnArchivoPedido_TieneElMismoPlazo(string modo)
        {
            // Arrange
            Instalar("grep -P");
            _ = EscribirRaros("raros", "limpio.log");
            string llamadas = AnotarLlamadas("timeout");

            // Act
            string respuesta = BuscarOError("aguja", "raros/limpio.log", modo);

            // Assert
            _ = respuesta.Should().Contain("aguja uno");
            _ = File.ReadAllLines(llamadas).Should().ContainSingle().Which.Should().StartWith("10 grep -csI ");
        }

        // Sin contar antes, la búsqueda para igual al llegar al límite: es head quien cierra, y grep muere por SIGPIPE o, si el servidor
        // la ignora, sale con un aviso que no llega a la respuesta.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SinContar_ParaAlLlegarAlLimite(bool isSigpipePorDefecto)
        {
            // Arrange
            Instalar("grep -P");
            for (int i = 0; i < 300; i++)
                Escribir($"muchos/{i:D3}.log", string.Concat(Enumerable.Repeat("aguja con texto de relleno detrás para llenar la tubería\n", 200)));
            Sustituir("timeout", $"case \" $* \" in *' -cHsIZ '*) exit 124 ;; esac\nexec {Ruta("timeout")} \"$@\"");
            string llamadas = AnotarLlamadas("grep");

            // Act
            (int codigo, string salida, string errores) = EjecutarConErrores(HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, "aguja", "muchos", null, 5), IdiomaUtf8, isSigpipePorDefecto);
            string respuesta = Interpretar(codigo, salida, errores, "aguja", "muchos", 5, 0, isContar: false);

            // Assert
            using (new AssertionScope())
            {
                _ = respuesta.Should().Contain("[Límite alcanzado: se muestran 5 coincidencias.").And.NotContain("Aviso").And.NotContain("Broken pipe");
                _ = Llamadas(llamadas).Count(a => a == "-nHsaZ").Should().BeLessThan(10, "no se escriben los 300 archivos");
            }
        }

        // Un recuento que se deja a medias, porque lo contado ya llena el límite, sigue por su cuenta hasta su plazo: la respuesta no
        // lo espera.
        [Fact]
        public void ElRecuentoQueSeDejaAMedias_NoRetieneLaRespuesta()
        {
            // Arrange: cuenta todo lo que se le da y se queda esperando. La lista los da de una vez: los de un lote más corto no llenan el
            // límite, y el recuento sí se espera.
            Instalar("grep -P");
            foreach (string nombre in (string[])["a", "b", "c", "d"])
                Escribir($"dir/{nombre}.log", "aguja 1\naguja 2\naguja 3");
            string bloqueo = CrearFifo("bloqueo");
            Sustituir("grep", $"case $1 in -rlsIZ) printf 'dir/%s.log\\0' a b c d; exit 0 ;; -cHsIZ) {Ruta("grep")} \"$@\"; exec {Ruta("cat")} '{bloqueo}' ;; esac\nexec {Ruta("grep")} \"$@\"");
            Stopwatch reloj = Stopwatch.StartNew();

            // Act
            string respuesta = BuscarOError("aguja", "dir", ModoLineas, limite: 2);

            // Assert
            _ = respuesta.Should().Contain("[Límite alcanzado: se muestran 2 coincidencias.");
            _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8), "el plazo del recuento son 10 s");
        }

        // Si queda poco para el plazo de la búsqueda, los nombres no se empiezan a buscar: las líneas salen, y se dice.
        [Theory]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg")]
        [InlineData("grep -P")]
        public void CercaDelPlazoDeLaBusqueda_NoSeBuscanLosNombresYSeDice(string motor)
        {
            // Arrange
            Instalar(motor);
            Dictionary<string, byte[]> archivos = EscribirRaros("raros", "limpio.log", "primera.csv", "pronto.log");
            string llamadas = AnotarLlamadas(motor == "rg" ? "rg" : "grep");

            using (new AssertionScope())
                foreach (string modo in (string[])[ModoLineas, ModoContexto, ModoContar])
                {
                    // Act
                    string respuesta = BuscarDesdeElSegundo(81, "aguja", "raros", modo);

                    // Assert
                    ComprobarQueSaleOSeNombra(respuesta, "aguja", modo, archivos);
                    _ = respuesta.Should().Contain(PuedeHaberOtros, modo).And.NotContain("pueden faltarle", modo);
                    _ = File.ReadAllText(llamadas).Should().NotContain("-rlsZ").And.NotContain("--binary");
                }
        }

        // La pasada de rg que dice cuáles han salido ya (todos los que no son binarios) también tiene su plazo: sin ella no se sabe
        // cuáles nombrar, y no se nombra ninguno que no lo sea.
        [FactRequisito(RequisitoEnum.Rg)]
        public void SiRgNoAcabaDeDecirLosQueYaHanSalido_NoSeNombraNingunoYSeDice()
        {
            // Arrange
            Instalar("rg");
            Dictionary<string, byte[]> archivos = EscribirRaros("raros", "limpio.log", "primera.csv", "pronto.log");
            string bloqueo = CrearFifo("bloqueo");
            Sustituir("rg", $"case \" $* \" in *' --binary '*) ;; *' -l '*) {Ruta("rg")} \"$@\"; exec {Ruta("cat")} '{bloqueo}' ;; esac\nexec {Ruta("rg")} \"$@\"");

            // Act
            string respuesta = BuscarOError("aguja", "raros", ModoLineas, segundos: 20);

            // Assert
            using (new AssertionScope())
            {
                ComprobarQueSaleOSeNombra(respuesta, "aguja", ModoLineas, archivos);
                _ = respuesta.Should().Contain(PuedeHaberOtros).And.NotContain("pueden faltarle");
            }
        }

        // Al llegar al límite, la respuesta ya dice que hay más: no se recorre el árbol entero para nombrar los binarios.
        [Theory]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg", ModoLineas)]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg", ModoContexto)]
        [InlineData("grep -P", ModoLineas)]
        [InlineData("grep -P", ModoContexto)]
        [InlineData("grep -E", ModoLineas)]
        public void AlLlegarAlLimite_NoSeBuscanLosNombres(string motor, string modo)
        {
            // Arrange: las líneas (más de 1 MiB) no caben en una tubería, y rg no ha acabado cuando head cierra.
            Instalar(motor);
            _ = EscribirRaros("muchos", "pronto.log");
            for (int i = 0; i < 20; i++)
                Escribir($"muchos/{i:D2}.log", string.Concat(Enumerable.Repeat($"aguja {new string('x', 300)}\n", 200)));
            string llamadas = AnotarLlamadas(motor == "rg" ? "rg" : "grep");

            // Act
            string respuesta = BuscarOError("aguja", "muchos", modo, limite: 5, porArchivo: 200);

            // Assert
            using (new AssertionScope())
            {
                _ = respuesta.Should().Contain("[Límite alcanzado: se muestran 5 coincidencias.").And.NotContain(PuedeHaberOtros);
                _ = File.ReadAllText(llamadas).Should().NotContain("-rlsZ").And.NotContain("--binary");
            }
        }

        // Igual si las líneas que llegan al límite son las de antes del NUL de archivos binarios. Los que se han visto se nombran, y el
        // recuento no se da por completo.
        [Fact]
        public void AlLlegarAlLimiteConLasLineasDeLosBinarios_SeParaIgual()
        {
            // Arrange: en cada uno, 100 coincidencias que no caben en una tubería, y un NUL lejos.
            Instalar("grep -P");
            _ = Directory.CreateDirectory(Path.Combine(_datos, "muchos"));
            byte[] binario = [.. Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat($"aguja {new string('x', 700)}\n", 100))), .. Relleno(200), 0];
            for (int i = 0; i < 40; i++)
                File.WriteAllBytes(Path.Combine(_datos, "muchos", $"{i:D2}.log"), binario);
            string llamadas = AnotarLlamadas("grep");

            // Act
            string respuesta = BuscarOError("aguja", "muchos", ModoLineas, limite: 5, porArchivo: 200);

            // Assert
            using (new AssertionScope())
            {
                _ = respuesta.Should().Contain("[Límite alcanzado: se muestran 5 coincidencias.").And.NotContain("Aviso").And.MatchRegex(@"casan? con el patrón y pueden faltarles? líneas: muchos/\d\d\.log").And.Contain("[Puede haber otros " + PuedeHaberOtros);
                _ = Llamadas(llamadas).Should().Contain("-nHsIZ").And.NotContain("-rlsZ");
                _ = Llamadas(llamadas).Count(a => a == "-nHsIZ").Should().Be(1, "al cerrarse la salida no se escriben los demás lotes");
            }
        }

        // Con rg, que sale con 2 si algo del árbol no se puede leer también cuando head cierra, la respuesta dice las dos cosas.
        [TheoryRequisito(RequisitoEnum.Rg)]
        [InlineData(ModoLineas, false)]
        [InlineData(ModoLineas, true)]
        [InlineData(ModoContexto, false)]
        [InlineData(ModoContexto, true)]
        public void AlLlegarAlLimiteConAlgoIlegible_RgLoDice(string modo, bool isSigpipePorDefecto)
        {
            // Arrange
            Instalar("rg");
            _ = EscribirRaros("muchos", "pronto.log");
            for (int i = 0; i < 20; i++)
                Escribir($"muchos/{i:D2}.log", string.Concat(Enumerable.Repeat($"aguja {new string('x', 300)}\n", 200)));
            Sustituir("rg", $"{Ruta("rg")} \"$@\"; exit 2");
            string llamadas = AnotarLlamadas("rg");

            // Act
            string respuesta = BuscarOError("aguja", "muchos", modo, limite: 5, porArchivo: 200, isSigpipePorDefecto: isSigpipePorDefecto);

            // Assert
            using (new AssertionScope())
            {
                _ = respuesta.Should().Contain("[Límite alcanzado: se muestran 5 coincidencias.").And.Contain("\n[Aviso: el motor terminó con código 2 sin mostrar el error").And.NotContain(PuedeHaberOtros);
                _ = File.ReadAllText(llamadas).Should().NotContain("--binary");
            }
        }

        // El máximo por archivo no es ese límite: los demás archivos salen, y los binarios se nombran.
        [Theory]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg")]
        [InlineData("grep -P")]
        [InlineData("grep -E")]
        public void ConElMaximoPorArchivo_LosBinariosSeNombran(string motor)
        {
            // Arrange
            Instalar(motor);
            Dictionary<string, byte[]> archivos = EscribirRaros("raros", "primera.csv", "utf8.csv", "pronto.log");

            // Act
            string respuesta = BuscarOError("aguja", "raros", ModoLineas, porArchivo: 1);

            // Assert
            _ = archivos.Keys.Where(ruta => !respuesta.Contains(ruta, StringComparison.Ordinal)).Should().BeEmpty(respuesta);
            _ = respuesta.Should().Contain("pueden faltarle líneas: raros/pronto.log.").And.NotContain("Límite alcanzado");
        }

        // Con un tope de memoria más bajo que el de la búsqueda, que la cuenta no puede subir, sigue con el que hay y no dice nada de más.
        [Theory]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        [InlineData(ModoContar)]
        public void ConUnTopeDeMemoriaMasBajo_LaMismaRespuesta(string modo)
        {
            // Arrange
            Instalar("grep -P");
            _ = EscribirRaros("raros", "limpio.log", "primera.csv", "apagon.log", "pronto.log");

            foreach (string ruta in (string[])["raros", "raros/primera.csv", "raros/apagon.log", "raros/pronto.log"])
            {
                // Act
                string respuesta = BuscarOError("aguja", ruta, modo, limites: "-v 262144");
                string conElDeSiempre = BuscarOError("aguja", ruta, modo);

                // Assert: de un archivo pedido, lo mismo y en el mismo orden. De un directorio, las mismas líneas y cada una las mismas veces:
                // el orden de los archivos depende de cómo lleguen sus nombres (van por lotes y, en cada uno, los que llevan un NUL, detrás).
                _ = respuesta.Should().NotContain("No se").And.NotStartWith("ERROR");
                if (ruta == "raros")
                    _ = respuesta.Split('\n').Order(StringComparer.Ordinal).Should().Equal(conElDeSiempre.Split('\n').Order(StringComparer.Ordinal), modo);
                else
                    _ = respuesta.Should().Be(conElDeSiempre);
            }
        }

        // Un grep que puede encontrarse con cientos de GiB de ceros va siempre con su tope de memoria: el de CentOS 7 los guarda enteros
        // aunque no lleve -a. No lo llevan la lista de un directorio, que deja cada archivo en su primera coincidencia, ni el recuento de
        // contar=true, que es la única pasada que los cuenta.
        [Theory]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        [InlineData(ModoContar)]
        public void LosGrepQueSeEncuentranConUnTramoDeCeros_LlevanTopeDeMemoria(string modo)
        {
            // Arrange
            Instalar("grep -P");
            _ = EscribirRaros("raros", "limpio.log", "primera.csv", "apagon.log", "pronto.log");
            string topes = Path.Combine(_raiz, "topes");
            Sustituir("grep", $"printf '%s %s\\n' \"$1\" \"$(ulimit -v)\" >> '{topes}'\nexec {Ruta("grep")} \"$@\"");

            // Act
            foreach (string ruta in (string[])["raros", "raros/primera.csv", "raros/apagon.log", "raros/pronto.log"])
                _ = BuscarOError("aguja", ruta, modo).Should().NotContain("No se").And.NotStartWith("ERROR");

            // Assert
            string[] lanzados = File.ReadAllLines(topes);
            using (new AssertionScope())
                foreach (string pasada in modo == ModoContar ? (string[])["-rlsZ", "-ls"] : ["-cHsIZ", "-nHsaZ", "-nHsIZ", "-rlsZ", "-csI", "-ls"])
                    _ = lanzados.Where(linea => linea.StartsWith(pasada + " ", StringComparison.Ordinal)).Should().NotBeEmpty(pasada).And.OnlyContain(linea => linea == pasada + " 524288");
        }

        // contar=true en un archivo pedido: su recuento sale de leerlo una vez.
        [Theory]
        [InlineData("grep -P")]
        [InlineData("grep -E")]
        public void ContarEnUnArchivoPedido_LoLeeUnaVez(string motor)
        {
            // Arrange
            Instalar(motor);
            _ = EscribirRaros("raros", "primera.csv");
            string llamadas = AnotarLlamadas("grep");

            // Act
            string respuesta = BuscarOError("aguja", "raros/primera.csv", ModoContar);

            // Assert
            _ = respuesta.Should().StartWith("raros/primera.csv:3\n");
            _ = File.ReadAllLines(llamadas).Count(linea => linea.EndsWith("raros/primera.csv ", StringComparison.Ordinal)).Should().Be(1);
        }

        // Una tubería con nombre (o un dispositivo) pedida como ruta se lee una sola vez: lo que se lee para contar ya no está para
        // enseñarlo, y volver a abrirla espera a otro que escriba.
        [Theory]
        [InlineData("grep -P", ModoLineas)]
        [InlineData("grep -P", ModoContexto)]
        [InlineData("grep -P", ModoContar)]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg", ModoLineas)]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg", ModoContexto)]
        [InlineDataRequisito(RequisitoEnum.Rg, "rg", ModoContar)]
        public void UnaTuberiaPedida_SeLeeUnaVez(string motor, string modo)
        {
            // Arrange
            Instalar(motor);
            string tuberia = CrearFifo("tuberia");

            foreach (string patron in (string[])["aguja", "no_esta"])
            {
                using Process escribe = Process.Start("/usr/bin/timeout", ["10", "/bin/bash", "-c", "printf 'nada\\naguja uno\\nnada\\n' > \"$1\"", "ns", tuberia]);

                // Act
                string respuesta = BuscarOError(patron, tuberia, modo, segundos: 10);

                // Assert
                escribe.WaitForExit();
                _ = patron == "aguja"
                    ? respuesta.Should().Contain(modo == ModoContar ? $"{tuberia}:1\n" : $"{tuberia}:2:aguja uno")
                    : respuesta.Should().StartWith("No se encontraron coincidencias");
            }
        }

        // Si además lleva un NUL, no se puede leer otra vez para saber si casa detrás de él: salen todas sus líneas, o el recuento de todas,
        // y «No se encontraron coincidencias» solo si no casa ninguna.
        [Theory]
        [InlineData("grep -P", ModoLineas)]
        [InlineData("grep -P", ModoContexto)]
        [InlineData("grep -P", ModoContar)]
        [InlineData("grep -E", ModoLineas)]
        public void UnaTuberiaPedidaConUnNul_DaTodoLoQueCasa(string motor, string modo)
        {
            // Arrange
            Instalar(motor);
            string tuberia = CrearFifo("tuberia");
            string[] todo = modo == ModoContar ? [$"{tuberia}:2\n"] : [$"{tuberia}:1:aguja uno\n", $"{tuberia}:3:aguja dos\n"];

            foreach (string patron in (string[])["aguja", "no_esta"])
            {
                using Process escribe = Process.Start("/usr/bin/timeout", ["10", "/bin/bash", "-c", "printf 'aguja uno\\nx\\0y\\naguja dos\\n' > \"$1\"", "ns", tuberia]);

                // Act
                string respuesta = BuscarOError(patron, tuberia, modo, segundos: 10);

                // Assert
                escribe.WaitForExit();
                _ = patron == "aguja" ? respuesta.Should().ContainAll(todo) : respuesta.Should().StartWith("No se encontraron coincidencias").And.NotContain("[");
            }
        }

        // /dev/zero no se acaba y es una sola línea: la corta el tope de memoria de grep, y la respuesta es ese error, no que no case. El
        // tope de fuera (1 GiB) es solo para que una búsqueda sin el suyo no llene la memoria.
        [Theory]
        [InlineData(ModoLineas)]
        [InlineData(ModoContexto)]
        [InlineData(ModoContar)]
        public void UnDispositivoQueNoSeAcaba_DaElErrorDeGrepConSuTopeDeMemoria(string modo)
        {
            // Arrange
            Instalar("grep -P");
            string topes = Path.Combine(_raiz, "topes");
            Sustituir("grep", $"case \" $* \" in *' /dev/zero ') ulimit -v >> '{topes}' ;; esac\nexec {Ruta("grep")} \"$@\"");

            // Act
            string respuesta = BuscarOError("aguja", "/dev/zero", modo, limites: "-v 1048576", segundos: 30);

            // Assert
            _ = respuesta.Should().StartWith("ERROR: ").And.Contain("memory exhausted").And.NotContain("No se encontraron");
            _ = File.ReadAllLines(topes).Should().Equal("524288");
        }

        // Los archivos van a los grep por lotes de los que ya han llegado: la búsqueda no lanza un par de procesos por archivo.
        [Fact]
        public void MuchosArchivos_PocosProcesos()
        {
            // Arrange
            Instalar("grep -P");
            for (int i = 0; i < 150; i++)
                Escribir($"muchos/{i:D3}.log", $"aguja {i}");
            string llamadas = AnotarLlamadas("grep");

            // Act
            string respuesta = BuscarOError("aguja", "muchos", ModoLineas);

            // Assert
            _ = Enumerable.Range(0, 150).Where(i => !respuesta.Contains($"muchos/{i:D3}.log:1:aguja {i}\n", StringComparison.Ordinal)).Should().BeEmpty();
            _ = Llamadas(llamadas).Length.Should().BeLessThan(60);
        }

        // Con contexto, el tope de la salida son líneas, no coincidencias: un archivo con un tramo de ceros detrás de otros con muchas
        // coincidencias seguidas también se cuenta, y sus ceros no salen.
        [Fact]
        public void ConContextoYCoincidenciasSeguidas_LosCerosDeOtroArchivoNoSalen()
        {
            // Arrange: seis coincidencias en dos archivos, con pocas líneas alrededor.
            Instalar("grep -P");
            Escribir("dir/a.log", "aguja 1\naguja 2\naguja 3");
            Escribir("dir/b.log", "aguja 4\naguja 5\naguja 6");
            byte[] ceros = [.. Relleno(200), .. "aguja 7\n"u8, .. new byte[200 * 1024], .. "\n"u8];
            File.WriteAllBytes(Path.Combine(_datos, "dir", "c.log"), ceros);
            // En un lote solo, y en este orden.
            Sustituir("grep", $"if [ \"$1\" = -rlsIZ ]; then printf 'dir/a.log\\0dir/b.log\\0dir/c.log\\0'; exit 0; fi\nexec {Ruta("grep")} \"$@\"");

            // Act
            string respuesta = BuscarOError("aguja", "dir", ModoContexto, limite: 6, porArchivo: 3);

            // Assert
            _ = respuesta.Should().StartWith("dir/a.log:1:aguja 1\n").And.Contain("dir/b.log:3:aguja 6").And.Contain("pueden faltarle líneas: dir/c.log").And.NotContain("\0");
        }

        // La búsqueda como si el guion llevara ya esos segundos en marcha.
        private string BuscarDesdeElSegundo(int segundo, string patron, string ruta, string modo, string? limites = null)
        {
            int contexto = modo == ModoContexto ? 1 : 0;
            bool isContar = modo == ModoContar;
            string guion = HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, patron, ruta, null, 200, null, contexto, isContar);
            string retrasado = guion.Replace("SECONDS=0 ", $"SECONDS={segundo} ", StringComparison.Ordinal);
            _ = retrasado.Should().NotBe(guion);
            (int codigo, string salida, string errores) = EjecutarConErrores(retrasado, IdiomaUtf8, limites: limites);
            try
            {
                return Interpretar(codigo, salida, errores, patron, ruta, 200, contexto, isContar);
            }
            catch (NativeSshException ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        // El programa instalado, que además apunta sus argumentos en un archivo, una línea por llamada.
        private string AnotarLlamadas(string programa)
        {
            string registro = Path.Combine(_raiz, $"llamadas_{programa}");
            string real = Path.Combine(_raiz, $"real_{programa}");
            File.Move(Path.Combine(_bin, programa), real);
            CrearPrograma(programa, $"printf '%s ' \"$@\" | {Ruta("tr")} '\\n' ' ' >> '{registro}'; echo >> '{registro}'\nexec '{real}' \"$@\"");
            File.WriteAllText(registro, string.Empty);
            return registro;
        }

        // El primer argumento de cada llamada.
        private static string[] Llamadas(string registro) => [.. File.ReadAllLines(registro).Select(linea => linea.Split(' ')[0])];
    }
}
