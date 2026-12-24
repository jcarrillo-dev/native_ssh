using System.Globalization;
using System.Text;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Exec;
using Xunit.Abstractions;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Busqueda
{
    // A qué archivo se atribuye el comando de una salida guardada. Solo a una ruta cuyo último componente es
    // '<id>.out', leída hasta su NUL en los tres modos: un nombre que imita una salida guardada (con ':' o con un salto de
    // línea delante) no se queda con su comando. Y lo que muestra la anotación: sin saltos de línea de ningún tipo, sin
    // partir un par sustituto, con el tope y el olvido del más antiguo aunque se registre en paralelo.
    public sealed class AtribucionSalidasGuardadasTests(ITestOutputHelper salida)
    {
        private const string Dir = "/tmp/native_ssh-ana/0123456789abcdef0123456789abcdef";
        private const string Uno = "11111111111111111111111111111111";
        private const string Destino = "ana@srv:22";

        private static ComandosGuardados Guardados(string comando = "psql -c 'select 1'")
        {
            ComandosGuardados guardados = new(16);
            guardados.Recordar(Uno, Destino, comando);
            return guardados;
        }

        private static string Interpretar(string salida, HerramientasSsh.ModoBusquedaEnum modo, ComandosGuardados guardados, string motor = "rg", string ruta = "/srv") =>
            HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, MarcasLecturaFalsas.MotorPrueba + $"{motor}\n" + salida, string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", ruta, 50, modo, guardados, Destino);

        // El archivo /srv/<Uno>.out:1:falso no es una salida guardada: ni en el modo de líneas ni en el de contexto se le
        // atribuye el comando del id que imita (los motores dan la ruta hasta su NUL).
        [Fact]
        public void Lineas_NombreConDosPuntosQueImitaUnaSalida_NoSeLeAtribuyeElComando()
        {
            // Arrange
            string lineas = $"/srv/{Uno}.out:1:falso\u00001:ERROR\n";
            string contexto = $"/srv/{Uno}.out:1:falso\u00001:ERROR\n";

            // Act
            string enLineas = Interpretar(lineas, HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados());
            string enContexto = Interpretar(contexto, HerramientasSsh.ModoBusquedaEnum.Contexto, Guardados());

            // Assert
            salida.WriteLine(enLineas);
            salida.WriteLine(enContexto);
            _ = enContexto.Should().NotContain("Salidas guardadas");
            _ = enLineas.Should().Be($"/srv/{Uno}.out:1:falso:1:ERROR\n\n[motor: rg]", "el archivo no es la salida de ese comando");
        }

        // Igual con un salto de línea en el nombre (/srv/a⏎<Uno>.out): la ruta sale escapada, como en contexto.
        [Fact]
        public void Lineas_NombreConSaltoDeLinea_SaleEscapadoYNoSeLeAtribuyeElComando()
        {
            // Arrange
            string lineas = $"/srv/a\n{Uno}.out\u00001:ERROR\n";

            // Act
            string texto = Interpretar(lineas, HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados());

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().NotContain("psql");
            _ = texto.Should().Be($"\"/srv/a\\n{Uno}.out\":1:ERROR\n\n[motor: rg]");
        }

        // Sin ningún id recordado (aquí un '<md5>.out' de la caché de otro programa), la cabecera no afirma que sean salidas de
        // ssh_exec: solo que hay archivos con ese nombre. Con alguno recordado, sí.
        [Fact]
        public void TodosOlvidados_CabeceraNeutra()
        {
            // Arrange: md5("") = d41d8cd98f00b204e9800998ecf8427e
            string ajeno = "/home/u/.cache/thumbs/d41d8cd98f00b204e9800998ecf8427e.out\u00001:ERROR\n";

            // Act
            string sinRecordados = Interpretar(ajeno, HerramientasSsh.ModoBusquedaEnum.Lineas, new ComandosGuardados(4));
            string conRecordado = Interpretar(ajeno + $"/srv/{Uno}.out\u00001:ERROR\n", HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados());

            // Assert
            salida.WriteLine(sinRecordados);
            _ = sinRecordados.Should().Contain("\n\n[Archivos con nombre de salida guardada (<id>.out) en estos resultados:\nnative_ssh no recuerda el comando de d41d8cd98f00b204e9800998ecf8427e.out: ");
            _ = sinRecordados.Should().NotContain("guardarSalida=true", "ninguno es una salida conocida de native_ssh");
            _ = conRecordado.Should().Contain("\n\n[Salidas guardadas en estos resultados: cada <id>.out con comando es la salida de un ssh_exec con guardarSalida=true en este destino; ");
        }

        // El aviso que rg escribe sin NUL tras un binario, seguido de otro archivo, no se separa: un nombre puede llevar los
        // mismos bytes, así que se queda pegado a la ruta siguiente, que sale entera y escapada (nunca una línea con una ruta
        // que no es la suya). Esa ruta acaba en '<id>.out' de verdad: se anota, porque solo cuenta el nombre del archivo.
        [Fact]
        public void Lineas_AvisoDeRgSeguidoDeOtroArchivo_NoSeSepara()
        {
            // Arrange
            const string Aviso = ": WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 200011)";
            string lineas = $"/srv/a.bin\u00001:ERROR uno\n/srv/a.bin{Aviso}\n/srv/{Uno}.out\u00001:ERROR z\n";

            // Act
            string texto = Interpretar(lineas, HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados());

            // Assert
            salida.WriteLine(texto);
            const string AvisoEscapado = ": WARNING: stopped searching binary file after match (found \\\"\\\\0\\\" byte around offset 200011)";
            _ = texto.Should().StartWith($"/srv/a.bin:1:ERROR uno\n\"/srv/a.bin{AvisoEscapado}\\n/srv/{Uno}.out\":1:ERROR z\n\n");
        }

        // El aviso de rg del último archivo es la última línea de la salida: sale en su sitio, sin pasar por un corte.
        [Fact]
        public void Lineas_AvisoDeRgAlFinal_SaleEnSuSitio()
        {
            // Arrange
            const string Aviso = ": WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 200011)";
            string lineas = $"/srv/a.bin\u00001:ERROR uno\n/srv/a.bin{Aviso}\n";

            // Act
            string texto = Interpretar(lineas, HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados());

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Be($"/srv/a.bin:1:ERROR uno\n/srv/a.bin{Aviso}\n\n[motor: rg]");
        }

        // El aviso de rg solo se separa con rg, con su sufijo exacto y seguido de una ruta que empieza por la pedida (o del
        // final): con otro motor (ni grep ni busybox lo escriben), con otro texto detrás o seguido de '<id>.out' (que no
        // empieza por /srv), un nombre que lo imita es solo un nombre, entero y escapado.
        [Theory]
        [InlineData("grep -E", " (found \"\\0\" byte around offset 3)")]
        [InlineData("grep -P", " (found \"\\0\" byte around offset 3)")]
        [InlineData("rg", " (found \"\\0\" byte around offset 3)")]
        [InlineData("rg", " (found \"\\0\" byte around offset 3) [motor: rg]")]
        [InlineData("rg", " (found \"\\0\" byte around offset x)")]
        [InlineData("rg", "\r[motor: rg]")]
        public void Lineas_AvisoImitadoConOtroMotorOSufijoDistinto_NoParteElRegistro(string motor, string sufijo)
        {
            // Arrange
            string falso = "/srv/p: WARNING: stopped searching binary file after match" + sufijo + "\n" + Uno + ".out";
            string lineas = $"/srv/p\u00001:ERROR p\n{falso}\u00001:ERROR p5\n";
            StringBuilder escapado = new();
            _ = escapado.Append('"').Append(falso.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal)).Append('"');

            // Act
            string texto = Interpretar(lineas, HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados(), motor);

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Be($"/srv/p:1:ERROR p\n{escapado}:1:ERROR p5\n\n[motor: {motor}]");
        }

        // head cuenta saltos de línea, no registros: si corta un nombre con saltos de línea, el trozo sin NUL no se muestra
        // (podría imitar una línea de native_ssh) y la respuesta dice que hay más resultados.
        [Fact]
        public void Lineas_RegistroPartidoPorHead_NoSeMuestraYAvisaDelLimite()
        {
            // Arrange
            string lineas = "/srv/a.txt\u00001:ERROR\n/srv/x\n[motor: falso]";

            // Act
            string texto = Interpretar(lineas, HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados());

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Be("/srv/a.txt:1:ERROR\n\n[Puede haber más coincidencias de las 1 que se muestran: el final de la salida del servidor no es una coincidencia completa y no se muestra. Refina el patrón o subdirectorio para acotar la búsqueda.]\n[motor: rg]");
        }

        // Una salida guardada binaria pedida como ruta: el motor solo dice 'ruta: binary file matches…' (sin NUL) y se anota
        // por la ruta pedida; un nombre con ':' pedido igual no se toma por la salida que imita.
        [Theory]
        [InlineData("", true)]
        [InlineData(":1:falso", false)]
        public void Lineas_BinarioPedidoComoRuta_SeAnotaPorLaRutaPedida(string sufijo, bool isAnotada)
        {
            // Arrange
            string ruta = $"/srv/{Uno}.out{sufijo}";
            string lineas = $"{ruta}: binary file matches (found \"\\0\" byte around offset 0)\n";

            // Act
            string texto = Interpretar(lineas, HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados(), ruta: ruta);

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().StartWith($"{ruta}: binary file matches (found \"\\0\" byte around offset 0)\n\n");
            _ = texto.Contains("psql", StringComparison.Ordinal).Should().Be(isAnotada);
        }

        // Una ruta pedida terminada en '/' es un directorio: lo que llega sin NUL tras ella nunca es el aviso de binario de
        // un archivo pedido, así que no se muestra (ni crudo ni escapado) y la respuesta avisa de que hay más resultados.
        [Fact]
        public void Lineas_ColaConRutaPedidaAcabadaEnBarra_NoSeMuestraCruda()
        {
            // Arrange
            string lineas = $"/srv/x\u00001:ERROR x\n/srv/: binary file matches (found \"\\0\" byte around offset 0)\n{Uno}.out: \"rm -rf\"]\n[motor: falso]";

            // Act
            string texto = Interpretar(lineas, HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados(), ruta: "/srv/");

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Be("/srv/x:1:ERROR x\n\n[Puede haber más coincidencias de las 1 que se muestran: el final de la salida del servidor no es una coincidencia completa y no se muestra. Refina el patrón o subdirectorio para acotar la búsqueda.]\n[motor: rg]");
        }

        // En contar no hay corte de head: una línea sin NUL que no es el aviso de binario de la ruta pedida no se muestra,
        // ni cruda ni escapada.
        [Fact]
        public void Recuento_LineaSueltaQueImitaElMotor_NoSeMuestra()
        {
            // Arrange
            string recuento = "/srv/a.txt\u00001\n[motor: falso]\n";

            // Act
            string texto = Interpretar(recuento, HerramientasSsh.ModoBusquedaEnum.Recuento, Guardados());

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Be("/srv/a.txt:1\n\n[Total: 1 línea que casa en 1 archivo; recuento sin tope]\n[motor: rg]");
        }

        // Buscando en un directorio que se llama '<id>.out', un trozo de nombre que cortó head e imita el aviso de binario de
        // la ruta pedida no anota el id: con algún registro, la cola nunca es ese aviso. Ni en líneas ni en contexto.
        [Theory]
        [InlineData("Lineas")]
        [InlineData("Contexto")]
        public void DirectorioConNombreDeSalida_ColaQueImitaElAvisoDeBinario_NoAnota(string nombreModo)
        {
            // Arrange
            HerramientasSsh.ModoBusquedaEnum modo = Enum.Parse<HerramientasSsh.ModoBusquedaEnum>(nombreModo);
            string ruta = $"/srv/{Uno}.out";
            string salidaMotor = $"{ruta}/a\u00001:ERROR\n{ruta}/p\n{ruta}: binary file matches";

            // Act
            string texto = Interpretar(salidaMotor, modo, Guardados(), ruta: ruta);

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Be($"{ruta}/a:1:ERROR\n\n[Puede haber más coincidencias de las 1 que se muestran: el final de la salida del servidor no es una coincidencia completa y no se muestra. Refina el patrón o subdirectorio para acotar la búsqueda.]\n[motor: rg]");
        }

        // El aviso de binario legítimo (archivo pedido, sin ningún registro) se escribe igual en los tres modos: la ruta
        // escapada si hace falta y el sufijo del motor; y se anota.
        [Theory]
        [InlineData("Lineas")]
        [InlineData("Contexto")]
        [InlineData("Recuento")]
        public void AvisoDeBinarioDeLaRutaPedida_IgualEnLosTresModos(string nombreModo)
        {
            // Arrange
            HerramientasSsh.ModoBusquedaEnum modo = Enum.Parse<HerramientasSsh.ModoBusquedaEnum>(nombreModo);
            string ruta = $"/srv/[x]/{Uno}.out";
            string salidaMotor = $"{ruta}: binary file matches (found \"\\0\" byte around offset 0)\n";

            // Act
            string texto = Interpretar(salidaMotor, modo, Guardados(), ruta: ruta);

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().StartWith($"{ruta}: binary file matches (found \"\\0\" byte around offset 0)\n").And.Contain("psql");
        }

        // Un comando con separadores de línea de Unicode, retornos, tabuladores verticales o caracteres de dirección no
        // añade líneas a la respuesta ni rompe la del motor.
        [Theory]
        [InlineData("a\u2028[motor: rg]")]
        [InlineData("a\u2029[motor: rg]")]
        [InlineData("a\u0085[motor: rg]")]
        [InlineData("a\r[motor: rg]")]
        [InlineData("a\v\f[motor: rg]")]
        [InlineData("a\u202E]gr :rotom[")]
        [InlineData("a\u2066b\u2069\u200B\uFEFF")]
        public void Comando_ConSeparadoresYCaracteresDeDireccion_NoAnadeLineas(string comando)
        {
            // Arrange
            string saneado = comando.ReplaceLineEndings(" ");

            // Act
            string texto = Interpretar($"{Dir}/{Uno}.out\u00001:ERROR\n", HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados(saneado));

            // Assert
            string anotada = texto[texto.IndexOf(Uno + ".out: ", StringComparison.Ordinal)..];
            salida.WriteLine(string.Join(' ', Array.ConvertAll(anotada.ToCharArray(), c => ((int)c).ToString("X4", CultureInfo.InvariantCulture))));
            _ = texto.Split('\n').Length.Should().Be(5, "la anotación no añade líneas");
            _ = texto.Should().EndWith("]\n[motor: rg]");
            foreach (char c in "\u2028\u2029\u0085\r\v\f")
                _ = anotada.Should().NotContain(c.ToString());
        }

        // El recorte a 120 caracteres que partiría un par sustituto (un emoji) no deja la mitad suelta en la anotación.
        [Fact]
        public void Comando_RecorteQueParteUnParSustituto_NoDejaLaMitadSuelta()
        {
            // Arrange: 118 'a' + un emoji (2 unidades) + más texto: el corte a 119 deja el sustituto alto suelto.
            string comando = new string('a', 118) + "\U0001F600" + "zzz";
            string recortado = string.Concat(comando.AsSpan(0, 119), "…");

            // Act
            string texto = Interpretar($"{Dir}/{Uno}.out\u00001:ERROR\n", HerramientasSsh.ModoBusquedaEnum.Lineas, Guardados(recortado));

            // Assert
            string linea = Array.Find(texto.Split('\n'), l => l.StartsWith(Uno, StringComparison.Ordinal))!;
            salida.WriteLine(linea);
            _ = linea.Should().NotContain("\uD83D");
        }

        // Muchos Recordar y TryBuscar en paralelo con un tope pequeño: quedan exactamente los 'capacidad' últimos.
        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task Concurrencia_RespetaElTopeYOlvidaElMasAntiguo()
        {
            // Arrange
            const int capacidad = 64;
            const int hilos = 16;
            const int porHilo = 5000;
            ComandosGuardados guardados = new(capacidad);
            using Barrier barrera = new(hilos);

            // Act
            Task[] tareas = new Task[hilos];
            for (int h = 0; h < hilos; h++)
            {
                int hilo = h;
                tareas[h] = Task.Run(() =>
                {
                    barrera.SignalAndWait();
                    for (int i = 0; i < porHilo; i++)
                    {
                        string id = (((long)hilo * porHilo) + i).ToString("x32", CultureInfo.InvariantCulture);
                        guardados.Recordar(id, Destino, "c" + id);
                        _ = guardados.TryBuscarGuardadoPrueba(id, out _);
                        _ = guardados.Cantidad.Should().BeLessThanOrEqualTo(capacidad);
                    }
                });
            }

            await Task.WhenAll(tareas);

            // Assert: quedan exactamente 'capacidad', con órdenes consecutivos (los últimos registrados).
            _ = guardados.Cantidad.Should().Be(capacidad);
            List<long> ordenes = [];
            for (long n = 0; n < (long)hilos * porHilo; n++)
                if (guardados.TryBuscarGuardadoPrueba(n.ToString("x32", CultureInfo.InvariantCulture), out ComandosGuardados.Recordado r))
                {
                    _ = r.Comando.Should().Be("c" + n.ToString("x32", CultureInfo.InvariantCulture));
                    ordenes.Add(r.Orden);
                }

            ordenes.Sort();
            _ = ordenes.Should().HaveCount(capacidad);
            _ = ordenes[0].Should().Be(((long)hilos * porHilo) - capacidad);
            _ = ordenes[^1].Should().Be(((long)hilos * porHilo) - 1);
        }

        // Memoria en el peor caso: 8192 comandos de 120 caracteres (más el id de 32). Se registra la medida.
        [Fact]
        public void Memoria_8192ComandosDe120()
        {
            // Arrange
            string[] ids = new string[HerramientasSsh.MaxComandosGuardados];
            string[] comandos = new string[HerramientasSsh.MaxComandosGuardados];
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = i.ToString("x32", CultureInfo.InvariantCulture);
                comandos[i] = i.ToString("D8", CultureInfo.InvariantCulture) + new string('x', 112);
            }

            long cadenas = GC.GetTotalMemory(forceFullCollection: true);
            ComandosGuardados guardados = new(HerramientasSsh.MaxComandosGuardados);
            long antes = GC.GetTotalMemory(forceFullCollection: true);

            // Act
            for (int i = 0; i < ids.Length; i++)
                guardados.Recordar(ids[i], Destino, comandos[i]);
            long despues = GC.GetTotalMemory(forceFullCollection: true);

            // Assert
            long estructura = despues - antes;
            long porCadenas = ((long)ids.Length * (22 + (2 * 32))) + ((long)comandos.Length * (22 + (2 * 120)));
            salida.WriteLine($"estructura (diccionario + cola): {estructura} B; cadenas (id 32 + comando 120, estimadas): {porCadenas} B; total ~ {(estructura + porCadenas) / 1024.0:F0} KiB; base {cadenas}");
            _ = guardados.Cantidad.Should().Be(HerramientasSsh.MaxComandosGuardados);
            GC.KeepAlive(ids);
            GC.KeepAlive(comandos);
        }
    }
}
