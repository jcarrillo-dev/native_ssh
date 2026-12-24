using System.Linq;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // Con SIGPIPE ignorado (lo heredan los hijos de quien lo ignora: .NET, aquí; en un servidor, un perfil con «trap '' PIPE»),
    // escribir en una tubería sin lector no mata al que escribe: printf y grep avisan en su salida de errores («write error:
    // Broken pipe», traducido al idioma de los mensajes). Lo que el script de ssh_search deja en su salida de errores es un
    // error de la búsqueda, así que ese aviso no puede llegar a ella, en ningún idioma.
    public sealed partial class MotoresBusquedaTests
    {
        // Las detecciones de grep (DeteccionesServidor) le pasan una línea con printf a un grep que puede salir sin leerla (el
        // de busybox rechaza las opciones de GNU antes de leer). El orden se fuerza sin tiempos: printf es el de fuera (el
        // builtin, desactivado) y no escribe hasta que el grep falso, que cierra su entrada y sale, deja su marca.
        [Theory]
        [InlineData("C")]
        [InlineData("es_ES.UTF-8")]
        public void DeteccionesDeGrep_ConUnGrepQueSaleSinLeer_NoDejanElAvisoDeLaTuberiaRota(string idioma)
        {
            // Arrange
            string marca = Path.Combine(_raiz, "grep_salio");
            CrearPrograma("grep", "exec 0<&-\n: > \"$NS_MARCA\"\nexit 2");
            CrearPrograma("printf", $"n=0; until [ -e \"$NS_MARCA\" ] || [ $((n+=1)) -gt 5000000 ]; do :; done\nexec {Ruta("printf")} \"$@\"");
            string script = string.Join('\n',
                "enable -n printf",
                $"export NS_MARCA={marca}1",
                $"{DeteccionesServidor.CondicionGrepGnu}; echo \"gnu=$?\"",
                $"export NS_MARCA={marca}2",
                $"{DeteccionesServidor.CondicionGrepPcre}; echo \"pcre=$?\"");

            // Act
            (int codigo, string salida, string errores) = EjecutarConErrores(script, lcAll: idioma);

            // Assert
            _ = (codigo, salida).Should().Be((0, "gnu=2\npcre=2\n"));
            _ = File.Exists(marca + "1").Should().BeTrue("el grep falso salió antes de que printf escribiera");
            _ = errores.Should().BeEmpty("el aviso de la tubería rota de printf no es un error de la búsqueda");
        }

        // La búsqueda en un archivo pedido como ruta, sin grep de GNU: con más líneas por archivo que el tope total, head
        // cierra la tubería antes de que el bucle termine, y lo que avisan printf y grep de la tubería rota no puede salir como
        // error, tampoco en otro idioma que el inglés.
        [Theory]
        [InlineData("C")]
        [InlineData("es_ES.UTF-8")]
        public void ArchivoPedidoConMasLineasQueElTope_SinGrepDeGnu_NoDejaElAvisoDeLaTuberiaRota(string idioma)
        {
            // Arrange: 20 000 líneas que casan (más que lo que cabe en la tubería: el bucle se queda esperando a head).
            InstalarGrepDeBusybox();
            Escribir("muchas.txt", string.Join('\n', Enumerable.Range(0, 20000).Select(i => $"valor {i}")));

            // Act
            (int codigo, string salida, string errores) = EjecutarLineas(HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, "valor [0-9]+", "muchas.txt", null, limite: 3, porArchivo: 20000), lcAll: idioma);

            // Assert
            _ = (codigo, errores).Should().Be((0, string.Empty));
            _ = salida.Should().StartWith($"{MarcasLecturaFalsas.MotorPrueba}grep -E\n").And.Contain("muchas.txt:1:valor 0\n");
        }

        // El corte de head con una salida que no cabe en la tubería (más de 64 KiB): el motor sigue escribiendo cuando head ya
        // cerró. Con SIGPIPE ignorado (heredado de .NET aquí; en un servidor, un perfil con «trap '' PIPE»), el grep de GNU sale
        // con 2 y avisa de la tubería rota, en el idioma del servidor; rg, en un archivo pedido, sale con 1, también con SIGPIPE
        // por defecto (rg lo ignora). Lo que tiene que ver el cliente es el corte del límite: ni un error ni el aviso de que
        // pueden faltar coincidencias.
        public static TheoryData<string, bool, bool, string?> CortesGrandes()
        {
            TheoryData<string, bool, bool, string?> filas = [];
            foreach (string motor in (string[])["rg", "grep -P", "grep -E", "find"])
                foreach (bool isArchivo in (bool[])[false, true])
                    foreach (bool isSigpipePorDefecto in (bool[])[false, true])
                        filas.Add(motor, isArchivo, isSigpipePorDefecto, null);
            filas.Add("grep -E", false, false, "es_ES.UTF-8");
            filas.Add("grep -E", true, false, "es_ES.UTF-8");
            return filas;
        }

        [Theory]
        [FilasMotor(nameof(CortesGrandes), isRg: false)]
        [FilasMotor(nameof(CortesGrandes), isRg: true)]
        public void SalidaGrandeCortadaPorHead_EsElCorteDelLimiteSinAvisoDeErrores(string motor, bool isArchivo, bool isSigpipePorDefecto, string? idioma)
        {
            // Arrange: 20 000 líneas que casan (unos 250 KB) en un archivo; tope de 3 y hasta 20 000 por archivo.
            Instalar(motor);
            Escribir(Path.Combine("grande", "n.txt"), string.Join('\n', Enumerable.Range(0, 20000).Select(i => $"valor {i}")));
            string ruta = isArchivo ? "grande/n.txt" : "grande";
            (int codigo, string salida, string errores) = EjecutarConErrores(HerramientasSsh.ConstruirComandoBusqueda(MarcasLecturaFalsas.IdPrueba, "valor [0-9]+", ruta, null, 3, 20000), idioma, isSigpipePorDefecto);

            // Act
            Func<string> interpretar = () => HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(codigo, salida, errores), MarcasLecturaFalsas.IdPrueba, "valor [0-9]+", ruta, 3, tope: HerramientasSsh.TopeLineas(3, 0, false));

            // Assert
            string texto = interpretar.Should().NotThrow($"código {codigo}, stderr «{errores}»").Subject;
            _ = texto.Should().Contain("[Límite alcanzado: se muestran 3 coincidencias.").And.NotContain("[Aviso: la búsqueda terminó con errores");
        }

        private void CrearPrograma(string nombre, string cuerpo)
        {
            string ruta = Path.Combine(_bin, nombre);
            File.WriteAllText(ruta, $"#!{Ruta("bash")}\n{cuerpo}\n");
            ArchivoEjecutable.Reinstalar(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
