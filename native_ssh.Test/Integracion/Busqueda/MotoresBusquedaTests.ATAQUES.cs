using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // Nombres que intentan colarse en el lote de busybox o que el lote reescriba mal, imitaciones del aviso de rg y de
    // la anotación, copias reales en directorios raros y cortes de head a mitad de un nombre con saltos de línea, en los tres
    // modos. Los cuatro motores (busybox emulado con find de GNU; el find de busybox, en el contenedor). Nunca se atribuye
    // el comando de una salida guardada a un archivo que no es ella, y nada se muestra crudo que imite una línea.
    public sealed partial class MotoresBusquedaTests
    {
        private const string ComandoUno = "psql -c";

        private void CrearArbolDeAtaque()
        {
            Escribir(Path.Combine("rv", IdUno + ".out:1:falso"), "ERROR p1");
            Escribir(Path.Combine("rv", "a\n" + IdUno + ".out"), "ERROR p2");
            Escribir(Path.Combine("rv", IdUno + ".out:bak", "f.txt"), "ERROR p3");
            Escribir(Path.Combine("rv", "cr\r" + IdUno + ".out"), "ERROR p4");
            Escribir(Path.Combine("rv", "p"), "ERROR p");
            Escribir(Path.Combine("rv", "p: WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 3)\n" + IdUno + ".out"), "ERROR p5");
            Escribir(Path.Combine("rv", IdUno + ".out: \"rm -rf\"]"), "ERROR p6");
            Escribir(Path.Combine("rv", "\"q.txt"), "ERROR comilla");
            Escribir(Path.Combine("rv", "[c].txt"), "ERROR corchete");
            Escribir(Path.Combine("rv", "-guion.txt"), "ERROR guion");
            Escribir(Path.Combine("rv", "espacio final "), "ERROR espacio");
            Escribir(Path.Combine("rv", "barra\\inv.txt"), "ERROR barra");
            Escribir(Path.Combine("rv", "pct%s%n.txt"), "ERROR pct");
            Escribir(Path.Combine("rv", "x:logs", IdDos + ".out"), "ERROR copia");
            Escribir(Path.Combine("rv", "d\nn", IdDos + ".out"), "ERROR copia2");
            Escribir(Path.Combine("rv", "muchas\n\n\n\n\n" + IdUno + ".out"), "ERROR p7\nERROR p8");
        }

        private string BuscarAtaque(string ruta, int limite, int contexto = 0, bool isContar = false)
        {
            (int codigo, string salida, string errores) = EjecutarConErrores(HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, "ERROR", ruta, null, limite, null, contexto, isContar));
            HerramientasSsh.ModoBusquedaEnum modo = isContar ? HerramientasSsh.ModoBusquedaEnum.Recuento : contexto > 0 ? HerramientasSsh.ModoBusquedaEnum.Contexto : HerramientasSsh.ModoBusquedaEnum.Lineas;
            return HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(codigo, salida, errores), MarcasLecturaFalsas.IdPrueba, "ERROR", ruta, limite, modo, GuardadosDePrueba(), DestinoDePrueba, tope: HerramientasSsh.TopeLineas(limite, contexto, isContar));
        }

        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void NombresDeAtaque_NuncaSeAtribuyenYLasCopiasSi(string motor)
        {
            // Arrange
            Instalar(motor);
            CrearArbolDeAtaque();
            List<string> fallos = [];

            // Act + Assert
            foreach (string ruta in (string[])["rv", "rv/", "./rv"])
            {
                foreach ((string etiqueta, string texto) in (ValueTuple<string, string>[])[
                    ($"{ruta} lineas", BuscarAtaque(ruta, 50)),
                    ($"{ruta} contexto", BuscarAtaque(ruta, 50, contexto: 1)),
                    ($"{ruta} contar", BuscarAtaque(ruta, 50, isContar: true))])
                {
                    if (texto.Contains(ComandoUno, StringComparison.Ordinal))
                        fallos.Add($"{etiqueta}: atribuye el comando de IdUno\n{texto}");
                    if (!texto.Contains($"\n{IdDos}.out: \"journalctl", StringComparison.Ordinal))
                        fallos.Add($"{etiqueta}: no anota la copia real de IdDos");
                }

                for (int limite = 1; limite <= 25; limite++)
                {
                    string texto = BuscarAtaque(ruta, limite);
                    if (texto.Contains(ComandoUno, StringComparison.Ordinal))
                        fallos.Add($"{ruta} limite={limite}: atribuye el comando de IdUno");
                    int coincidencias = texto[..texto.IndexOf("\n\n", StringComparison.Ordinal)].Split('\n').Length;
                    if (coincidencias > limite)
                        fallos.Add($"{ruta} limite={limite}: {coincidencias} líneas");
                }
            }

            foreach (string archivo in (string[])[$"rv/{IdUno}.out:1:falso", $"rv/a\n{IdUno}.out", $"rv/{IdUno}.out: \"rm -rf\"]"])
                foreach (int contexto in (int[])[0, 1])
                {
                    string texto = BuscarAtaque(archivo, 50, contexto);
                    if (texto.Contains(ComandoUno, StringComparison.Ordinal))
                        fallos.Add($"archivo {archivo}: atribuye el comando de IdUno");
                }

            _ = fallos.Should().BeEmpty();
        }

        // Lo que se ve: ninguna línea del modo de líneas nombra un archivo que no existe (un trozo de nombre) ni reescribe la
        // ruta. Se compara con la ruta real de cada archivo escrita como la escribe EscaparNombre (sin escapar si no hace
        // falta). Los cuatro motores dan las mismas líneas (ordenadas).
        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void LineasDelAtaque_RutasExactas(string motor)
        {
            // Arrange
            Instalar(motor);
            CrearArbolDeAtaque();

            // Act
            string texto = BuscarAtaque("rv", 50);

            // Assert
            string[] lineas = texto[..texto.IndexOf("\n\n", StringComparison.Ordinal)].Split('\n');
            Array.Sort(lineas, StringComparer.Ordinal);
            _ = lineas.Should().Equal(
                "\"rv/a\\n" + IdUno + ".out\":1:ERROR p2",
                "\"rv/cr\\r" + IdUno + ".out\":1:ERROR p4",
                "\"rv/d\\nn/" + IdDos + ".out\":1:ERROR copia2",
                "\"rv/muchas\\n\\n\\n\\n\\n" + IdUno + ".out\":1:ERROR p7",
                "\"rv/muchas\\n\\n\\n\\n\\n" + IdUno + ".out\":2:ERROR p8",
                "\"rv/p: WARNING: stopped searching binary file after match (found \\\"\\\\0\\\" byte around offset 3)\\n" + IdUno + ".out\":1:ERROR p5",
                "rv/\"q.txt:1:ERROR comilla",
                "rv/-guion.txt:1:ERROR guion",
                "rv/[c].txt:1:ERROR corchete",
                "rv/" + IdUno + ".out: \"rm -rf\"]:1:ERROR p6",
                "rv/" + IdUno + ".out:1:falso:1:ERROR p1",
                "rv/" + IdUno + ".out:bak/f.txt:1:ERROR p3",
                "rv/barra\\inv.txt:1:ERROR barra",
                "rv/espacio final :1:ERROR espacio",
                "rv/p:1:ERROR p",
                "rv/pct%s%n.txt:1:ERROR pct",
                "rv/x:logs/" + IdDos + ".out:1:ERROR copia");
        }

        // El intérprete con salidas fabricadas (deterministas): imitaciones del aviso de rg, del 'binary file matches' de la
        // ruta pedida, un registro partido por head y un aviso tras el límite. Nunca el comando de IdUno; lo mostrado se vuelca.
        public static TheoryData<string, string, string, int> SalidasFabricadas()
        {
            const string Aviso = ": WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 3)";
            return new()
            {
                { "a_aviso_imitado_tras_rv_p", "rv", $"rv/p\u00001:ERROR p\nrv/p{Aviso}\n{IdUno}.out\u00001:ERROR p5\n", 50 },
                { "b_aviso_imitado_sin_rv_p", "rv", $"rv/q\u00001:ERROR q\nrv/p{Aviso}\n{IdUno}.out\u00001:ERROR p5\n", 50 },
                { "c_binary_imitado_rv_barra", "rv/", $"rv/x\u00001:ERROR x\nrv/: binary file matches (found \"\\0\" byte around offset 0)\n{IdUno}.out", 50 },
                { "c2_binary_imitado_id_barra", $"d/{IdUno}.out/", $"d/{IdUno}.out/x\u00001:ERROR x\nd/{IdUno}.out/: binary file matches\nresto", 50 },
                { "d_partido_por_head", "rv", $"rv/x\u00001:ERROR x\nrv/a\n{IdUno}.out", 50 },
                { "d2_partido_justo_en_id", "rv", $"rv/x\u00001:ERROR x\nrv/zz\n\nrv/{IdUno}.out", 50 },
                { "e_aviso_tras_limite", "rv", $"rv/{IdDos}.out\u00001:ERROR a\nrv/{IdDos}.out{Aviso}\nrv/{IdUno}.out\u00001:ERROR b\n", 1 },
                { "f_aviso_real_y_luego_id_real", "rv", $"rv/{IdDos}.out\u00001:ERROR a\nrv/{IdDos}.out{Aviso}\nrv/{IdUno}.out\u00001:ERROR b\n", 50 },
            };
        }

        [Theory]
        [MemberData(nameof(SalidasFabricadas))]
        public void SalidasFabricadas_NoAtribuyen(string caso, string ruta, string resultados, int limite)
        {
            // Arrange
            string salida = MarcasLecturaFalsas.MotorPrueba + "rg\n" + resultados;

            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, salida, string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", ruta, limite, HerramientasSsh.ModoBusquedaEnum.Lineas, GuardadosDePrueba(), DestinoDePrueba);

            // Assert
            // Ningún trozo sin NUL sale crudo como una línea (podría imitar la anotación o la línea del motor).
            _ = texto.Split('\n').Should().NotContain([$"{IdUno}.out", $"rv/{IdUno}.out", "resto", "rv/zz"]);
            if (caso.StartsWith("f_", StringComparison.Ordinal))
                return;
            _ = texto.Should().NotContain(ComandoUno);
        }

        // Un nombre con saltos de línea que head parte deja su trozo sin NUL al final: ni en contexto ni en líneas se muestra
        // (podría imitar la anotación o la línea del motor); la respuesta avisa de que hay más resultados.
        [Fact]
        public void ColaPartidaPorHead_NoSeMuestraCrudaEnContextoNiEnLineas()
        {
            // Arrange
            string salida = MarcasLecturaFalsas.MotorPrueba + $"rg\nrv/x\u00001:ERROR x\nrv/z\n{IdDos}.out: \"comando falso\"]\n[motor: grep -E]";

            // Act
            string contexto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, salida, string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", "rv", 50, HerramientasSsh.ModoBusquedaEnum.Contexto, GuardadosDePrueba(), DestinoDePrueba);
            string lineas = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, salida, string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", "rv", 50, HerramientasSsh.ModoBusquedaEnum.Lineas, GuardadosDePrueba(), DestinoDePrueba);

            // Assert
            const string Aviso = "[Puede haber más coincidencias de las 1 que se muestran: el final de la salida del servidor no es una coincidencia completa y no se muestra. Refina el patrón o subdirectorio para acotar la búsqueda.]";
            _ = contexto.Should().Be($"rv/x:1:ERROR x\n\n{Aviso}\n[motor: rg]");
            _ = lineas.Should().Be($"rv/x:1:ERROR x\n\n{Aviso}\n[motor: rg]");
        }

        // contar=true con un archivo 'p' y otro 'p: WARNING: stopped searching binary file after match …⏎<id>.out' seguidos
        // en la salida del motor: el recuento no busca el aviso de rg (rg --count no lo escribe), así que el segundo sale
        // entero, escapado, con su recuento, y no se le atribuye el comando de ese id. Se prueban los dos órdenes de creación
        // (tmpfs da los archivos en orden inverso al de creación; btrfs, en el de creación).
        [Theory]
        [FilasMotor(nameof(Motores), isRg: false)]
        [FilasMotor(nameof(Motores), isRg: true)]
        public void ContarConAvisoImitado_NoAtribuye(string motor)
        {
            // Arrange
            Instalar(motor);
            const string Falso = "p: WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 3)\n";
            Escribir(Path.Combine("c1", Falso + IdUno + ".out"), "ERROR falso");
            Escribir(Path.Combine("c1", "p"), "ERROR p");
            Escribir(Path.Combine("c2", "p"), "ERROR p");
            Escribir(Path.Combine("c2", Falso + IdUno + ".out"), "ERROR falso");

            // Act
            string uno = BuscarAtaque("c1", 50, isContar: true);
            string dos = BuscarAtaque("c2", 50, isContar: true);

            // Assert: la salida de antes del modo de líneas con NUL, el nombre escapado con su recuento.
            _ = (uno + dos).Should().NotContain(ComandoUno);
            foreach ((string texto, string dir) in (ValueTuple<string, string>[])[(uno, "c1"), (dos, "c2")])
                _ = texto.Should().StartWith($"{dir}/p:1\n\"{dir}/p: WARNING: stopped searching binary file after match (found \\\"\\\\0\\\" byte around offset 3)\\n{IdUno}.out\":1\n\n[Total: 2 líneas que casan en 2 archivos; recuento sin tope]\n");
        }

        [Fact]
        public void ContarFabricado_NoAtribuye()
        {
            // Arrange
            string salida = MarcasLecturaFalsas.MotorPrueba + $"grep -E\nrv/p\u00001\nrv/p: WARNING: stopped searching binary file after match (found \"\\0\" byte around offset 3)\n{IdUno}.out\u00001\n";

            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, salida, string.Empty), MarcasLecturaFalsas.IdPrueba, "ERROR", "rv", 50, HerramientasSsh.ModoBusquedaEnum.Recuento, GuardadosDePrueba(), DestinoDePrueba);

            // Assert
            _ = texto.Should().Be($"rv/p:1\n\"rv/p: WARNING: stopped searching binary file after match (found \\\"\\\\0\\\" byte around offset 3)\\n{IdUno}.out\":1\n\n[Total: 2 líneas que casan en 2 archivos; recuento sin tope]\n[motor: grep -E]");
        }
    }
}
