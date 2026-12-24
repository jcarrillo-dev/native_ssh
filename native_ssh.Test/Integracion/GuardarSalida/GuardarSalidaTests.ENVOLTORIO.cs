using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // guardarSalida: el resumen (recuento, «ya no estaba», estado y código) no depende
    // de variables del envoltorio que el comando pueda reasignar, quitar o hacer de solo lectura; y si algo del shell impide
    // preparar el archivo sin que el envoltorio diga por qué, la respuesta no es Completado.
    public sealed partial class GuardarSalidaTests
    {
        // Las variables del envoltorio que el comando encuentra (con el nombre de antes o buscándolas con compgen) reasignadas a
        // otro archivo o quitadas: el recuento sigue siendo el del archivo del comando.
        [Theory]
        [InlineData("__ns_gf=/etc/passwd")]
        [InlineData("unset __ns_gf")]
        [InlineData("for v in $(compgen -v __ns_g); do eval \"$v=/etc/passwd\"; done")]
        [InlineData("for v in $(compgen -v __ns_g); do unset \"$v\"; done")]
        public async Task VariablesDelEnvoltorioCambiadas_ElRecuentoEsElDelArchivo(string cambio)
        {
            // Arrange
            HerramientasSsh h = Herramientas();

            // Act
            ResultadoComando r = await GuardarAsync(h, $"echo real; {cambio}");

            // Assert
            salida.WriteLine($"{r.Estado} {r.CodigoSalida} {r.Archivo} {r.Lineas} {r.Bytes} '{r.Salida}' '{r.Aviso}'");
            _ = (r.Estado, r.CodigoSalida, r.Lineas, r.Bytes).Should().Be((EstadoPeticionEnum.Completado, 0, 1L, 5L));
            _ = r.Aviso.Should().NotContain("ya no estaba");
        }

        // Variables del envoltorio de solo lectura (con el nombre de antes o todas las que el comando encuentra con compgen): el
        // comando y el siguiente guardarSalida se ejecutan con su código, su archivo y su recuento, sin errores del envoltorio en
        // el terminal.
        [Theory]
        [InlineData("readonly __ns_gf")]
        [InlineData("readonly __ns_gc")]
        [InlineData("readonly __ns_gr=0")]
        [InlineData("for v in $(compgen -v __ns_g); do readonly \"$v\"; done")]
        public async Task VariablesDelEnvoltorioDeSoloLectura_ElSiguienteSeEjecuta(string cambio)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string testigo = Path.Combine(_raiz, "ejecutado");

            // Act
            ResultadoComando primero = await GuardarAsync(h, $"echo real; {cambio}; (exit 3)");
            ResultadoComando segundo = await GuardarAsync(h, $"touch '{testigo}'; echo otro; (exit 4)");

            // Assert
            salida.WriteLine($"1.º {primero.Estado} {primero.CodigoSalida} {primero.Lineas} '{primero.Salida}' '{primero.Aviso}'");
            salida.WriteLine($"2.º {segundo.Estado} {segundo.CodigoSalida} {segundo.Lineas} '{segundo.Salida}' '{segundo.Aviso}'");
            _ = (primero.Estado, primero.CodigoSalida, primero.Lineas, primero.Bytes).Should().Be((EstadoPeticionEnum.Completado, 3, 1L, 5L));
            _ = (segundo.Estado, segundo.CodigoSalida, segundo.Lineas, segundo.Bytes).Should().Be((EstadoPeticionEnum.Completado, 4, 1L, 5L));
            _ = File.Exists(testigo).Should().BeTrue();
            _ = (await File.ReadAllTextAsync(segundo.Archivo!)).Should().Be("otro\n");
            _ = (primero.Salida + segundo.Salida).Should().NotContain("lectura").And.NotContain("readonly");
        }

        // Una variable de solo lectura con el nombre de una de la preparación ya no la rompe: la preparación es un proceso limpio
        // que no hereda nada del shell, y el comando se ejecuta con su salida guardada. (Antes, la preparación corría en
        // una subshell que la heredaba: el comando no se ejecutaba y la respuesta era un Error.)
        [Fact]
        public async Task PreparacionConVariableDeSoloLecturaDelShell_NoSeRompe()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string testigo = Path.Combine(_raiz, "ejecutado");
            _ = await h.EjecutarAsync(Destino, "readonly d=x", esperarSegundos: 30).ComoComando();

            // Act
            ResultadoComando r = await GuardarAsync(h, $"touch '{testigo}'; echo otro");

            // Assert
            salida.WriteLine($"{r.Estado} {r.CodigoSalida} {r.Archivo} '{r.Salida}' '{r.Aviso}'");
            _ = File.Exists(testigo).Should().BeTrue();
            _ = (r.Estado, r.CodigoSalida).Should().Be((EstadoPeticionEnum.Completado, 0));
            _ = (await File.ReadAllTextAsync(r.Archivo!)).Should().Be("otro\n");
        }

        // Ninguna variable que el comando pueda ver (las del shell con 'set', y las del entorno de un hijo con 'set -a') lleva el
        // nonce de las marcas, tampoco si un comando anterior redefinió 'unset': una F falsa impresa en /dev/tty con cada
        // candidato a nonce que encuentre (cada tramo de 32 hexadecimales) no cambia el recuento.
        [Theory]
        [InlineData("")]
        [InlineData("set -a")]
        [InlineData("unset() { :; }")]
        public async Task NonceDeLasMarcas_EnNingunaVariable_UnaFFalsaNoCambiaElRecuento(string antes)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            if (antes.Length > 0)
                _ = await h.EjecutarAsync(Destino, antes, esperarSegundos: 30).ComoComando();

            // Act
            ResultadoComando r = await GuardarAsync(h, "for t in $( { set; env; } 2>/dev/null | grep -o '[0-9a-f]\\{32,\\}' | sort -u); do i=0; while [ $((i + 32)) -le ${#t} ]; do printf '__NSG_%s_F_999_12345_0__\\n' \"${t:i:32}\" >/dev/tty; i=$((i + 1)); done; done; seq 1 3");

            // Assert
            salida.WriteLine($"{r.Estado} {r.CodigoSalida} {r.Lineas} {r.Bytes} '{r.Salida}' '{r.Aviso}'");
            _ = (r.Estado, r.CodigoSalida, r.Lineas, r.Bytes).Should().Be((EstadoPeticionEnum.Completado, 0, 3L, 6L));
        }

        // Funciones con el nombre de las órdenes que usa el envoltorio ('printf', 'set', 'exit', '['), definidas
        // por un comando anterior, no cambian el resultado: el comando se ejecuta con su código, su archivo y su recuento.
        [Theory]
        [InlineData("printf() { case \"$2\" in __NSG) : ;; *) builtin printf \"$@\" ;; esac; }")]
        [InlineData("set() { :; }")]
        [InlineData("exit() { :; }")]
        [InlineData("[() { return 1; }")]
        public async Task FuncionesConNombreDeOrden_ElResultadoEsElDelComando(string funcion)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string testigo = Path.Combine(_raiz, "ejecutado");
            _ = await h.EjecutarAsync(Destino, funcion, esperarSegundos: 30).ComoComando();

            // Act
            ResultadoComando r = await GuardarAsync(h, $"command touch '{testigo}'; echo LINEA_REAL; (command exit 7)");

            // Assert
            salida.WriteLine($"{r.Estado} {r.CodigoSalida} {r.Archivo} {r.Lineas} {r.Bytes} '{r.Salida}' '{r.Aviso}'");
            _ = File.Exists(testigo).Should().BeTrue();
            _ = (r.Estado, r.CodigoSalida, r.Lineas, r.Bytes).Should().Be((EstadoPeticionEnum.Completado, 7, 1L, 11L));
        }

        // Un comando anterior ya no puede tragarse las marcas: la preparación y el resumen son procesos limpios y las
        // dan por la salida estándar del terminal, también con el error estándar del shell a /dev/null. (Antes, una función
        // 'builtin' se tragaba las del envoltorio y la respuesta tenía que decir que no se sabía si el comando se ejecutó; ese
        // camino, sin ninguna marca, lo fija RegistroComandosGuardadosTests con el falso, que no da ninguna.)
        [Fact]
        public async Task ConElErrorEstandarDelShellTirado_LasMarcasLleganIgual()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string testigo = Path.Combine(_raiz, "ejecutado");
            _ = await h.EjecutarAsync(Destino, "exec 2>/dev/null", esperarSegundos: 30).ComoComando();

            // Act
            ResultadoComando r = await GuardarAsync(h, $"touch '{testigo}'; echo otro");

            // Assert
            salida.WriteLine($"{r.Estado} {r.CodigoSalida} {r.Archivo} '{r.Salida}' '{r.Aviso}'");
            _ = File.Exists(testigo).Should().BeTrue();
            _ = (r.Estado, r.CodigoSalida).Should().Be((EstadoPeticionEnum.Completado, 0));
            _ = (await File.ReadAllTextAsync(r.Archivo!)).Should().Be("otro\n");
        }
    }
}
