using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Por las herramientas, contra el sshd confinado y con la frontera de las respuestas (como las llama el SDK), secretos que el
    // servidor escribe con secuencias de terminal en medio. Las órdenes no llevan nada de los secretos: los trocean de las
    // variables que leyó 'read' (lo que el modelo envió con ssh_input y secreto=true). Ningún trozo de un secreto sale:
    // - dos secretos relacionados (una contraseña y su variante) y grep --color pintando el largo, también con un patrón que no
    //   lleva nada del secreto;
    // - un secreto que acaba como empieza, con un color en medio, al final de la salida;
    // - dos apariciones pegadas, la segunda partida por colores, leídas mientras la salida sigue (parada dentro de una OSC);
    // - tras ssh_cancel, el principio de un secreto que el programa escribe al recibir la señal, con más saltos de línea
    //   detrás de los que caben en la ventana de la primera página.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class SecretoRecompuestoTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_recompuesto_{Guid.NewGuid():N}")).FullName;
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private HerramientasSsh Herramientas()
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        // 'secreto' en la variable 'variable' del shell, enviado con ssh_input y secreto=true cuando el comando ya empezó.
        private async Task GuardarAsync(HerramientasSsh herramientas, string destino, string variable, string secreto)
        {
            ResultadoComando lectura = await herramientas.EjecutarAsync(destino, $"read -r {variable}; echo \"leida:${{#{variable}}}\"", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, lectura.Id);
            ResultadoComando entrada = await FiltroPrueba.PorElFiltro(() => herramientas.EnviarEntradaAsync(lectura.Id, secreto, esperarSegundos: 10, secreto: true)).ComoComando();
            _ = entrada.Estado.Should().Be(EstadoPeticionEnum.Completado, entrada.Salida);
        }

        // Ninguna mayúscula de los secretos fuera de las marcas (los secretos de estas pruebas solo llevan mayúsculas, dígitos y
        // '!', y lo demás de la salida no).
        private static bool HasTrozo(string texto, string secreto)
        {
            string sinMarcas = texto.Replace(FiltroPrueba.Marca, string.Empty, StringComparison.Ordinal);
            for (int largo = Math.Min(3, secreto.Length); largo <= secreto.Length; largo++)
                for (int i = 0; i + largo <= secreto.Length; i++)
                    if (sinMarcas.Contains(secreto.Substring(i, largo), StringComparison.Ordinal))
                        return true;
            return false;
        }

        private static string Visible(string texto) => texto.Replace("\u001b", "\\e", StringComparison.Ordinal).Replace("\u0007", "\\a", StringComparison.Ordinal);

        // grep --color=always pinta lo que casa: con '!db', el largo sale como «Base2024» + color + «!db»; con '.{3}$', que no
        // lleva nada del secreto, igual. El archivo lo escribe la orden con la variable leída.
        [Theory]
        [InlineData("-- '!db'")]
        [InlineData("-E '.{3}$'")]
        public async Task DosSecretosRelacionados_GrepPintaElLargo_NoSaleNingunTrozo(string patron)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarAsync(h, destino, "PW", "Base2024");
            await GuardarAsync(h, destino, "PW2", "Base2024!db");
            string archivo = Path.Combine(_directorio, "app.conf");

            // Act
            ResultadoComando con = await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(destino, $"printf 'password=%s\\n' \"$PW2\" > '{archivo}'; grep --color=always {patron} '{archivo}'; echo fin", esperarSegundos: 10)).ComoComando();
            ResultadoComando leida = await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(con.Id, 0)).ComoComando();
            salida.WriteLine($"ssh_exec: «{Visible(con.Salida)}» ssh_output: «{Visible(leida.Salida)}»");

            // Assert
            _ = con.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = con.Salida.Should().Be($"password={FiltroPrueba.Marca}\nfin\n");
            _ = leida.Salida.Should().Be(con.Salida);
        }

        // Un secreto que repite su primera letra al final, con un color en medio, justo al final de una salida terminada.
        [Fact]
        public async Task SecretoQueAcabaComoEmpieza_ConUnColorEnMedio_AlFinalDeLaSalida_SaleComoLaMarca()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarAsync(h, destino, "PW", "aXYZ12a");

            // Act
            ResultadoComando con = await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(destino, "printf 'token=%s\\033[31m%s' \"${PW:0:4}\" \"${PW:4}\"", esperarSegundos: 10)).ComoComando();
            ResultadoComando leida = await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(con.Id, 0)).ComoComando();
            salida.WriteLine($"ssh_exec: «{Visible(con.Salida)}» ssh_output: «{Visible(leida.Salida)}»");

            // Assert
            _ = con.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = con.Salida.Should().Be($"token={FiltroPrueba.Marca}");
            _ = leida.Salida.Should().Be(con.Salida);
        }

        // 'BBBBB' con una OSC en medio y, pegado, 'BABAAABBAB' partido por colores; el programa se para dentro de una OSC sin
        // cerrar hasta que la prueba lo suelta. Leído en orden mientras sigue, y entero al final: ninguna respuesta da un trozo.
        [Fact]
        public async Task AparicionesPegadas_LeidasMientrasSigue_NingunaRespuestaDaUnTrozo()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarAsync(h, destino, "PA", "BBBBB");
            await GuardarAsync(h, destino, "PB", "BABAAABBAB");
            string parado = Path.Combine(_directorio, "parado");
            string suelta = Path.Combine(_directorio, "suelta");
            string orden = $"printf 'x %s\\033]0;t\\007%s' \"${{PA:0:2}}\" \"${{PA:2}}\"; printf '%s%s\\033[0m%s\\033[0m%s\\033]0;' \"${{PB:0:1}}\" \"${{PB:1:2}}\" \"${{PB:3:1}}\" \"${{PB:4:2}}\"; : > '{parado}'; while [ ! -e '{suelta}' ]; do sleep 0.05; done; printf 'ttt\\007%s fin\\n' \"${{PB:6}}\"";

            // Act: la primera parte, ya escrita entera (el programa lo dice) y llegada entera a la salida (sus bytes, también lo
            // retenido por si es el principio de un secreto).
            long primeraParte = System.Text.Encoding.UTF8.GetByteCount("x BB\u001b]0;t\u0007BBB" + "BAB\u001b[0mA\u001b[0mAA\u001b]0;");
            ResultadoComando lanzado = await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(destino, orden, esperarSegundos: 0)).ComoComando();
            Peticion peticion = _gestor!.BuscarPeticion(lanzado.Id);
            await EsperasPrueba.EsperarHastaAsync(() => File.Exists(parado) && peticion.Salida.Recibidos >= primeraParte, EsperasPrueba.LimiteShell);
            ResultadoComando primera = await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(lanzado.Id)).ComoComando();
            ResultadoComando segunda = await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(lanzado.Id)).ComoComando();
            await File.WriteAllTextAsync(suelta, string.Empty);
            ResultadoComando tercera = await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(lanzado.Id, esperarSegundos: 20)).ComoComando();
            ResultadoComando entera = await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(lanzado.Id, 0)).ComoComando();
            salida.WriteLine($"en curso: «{Visible(primera.Salida)}» «{Visible(segunda.Salida)}»; hasta el final: «{Visible(tercera.Salida)}»; entera: «{Visible(entera.Salida)}»");

            // Assert
            _ = tercera.Estado.Should().Be(EstadoPeticionEnum.Completado);
            foreach (ResultadoComando respuesta in (ResultadoComando[])[lanzado, primera, segunda, tercera, entera])
            {
                _ = HasTrozo(respuesta.Salida, "BABAAABBAB").Should().BeFalse($"«{Visible(respuesta.Salida)}»");
                _ = HasTrozo(respuesta.Salida, "BBBBB").Should().BeFalse($"«{Visible(respuesta.Salida)}»");
            }

            _ = entera.Salida.Should().Be($"x {FiltroPrueba.Marca} fin\n");
        }

        // ssh_cancel manda el Ctrl+C con 65 529 bytes ya escritos; el programa, al recibirlo, escribe el principio del secreto y
        // 40 saltos de línea, más de los que caben en la ventana de la primera página (lo que ocupa el secreto menos uno).
        [Fact]
        public async Task TrasSshCancel_PrincipioConMasSaltosQueLaVentana_NoSaleEnNingunaPagina()
        {
            // Arrange
            const string Secreto = "Zq8mK3vR7tLp";
            HerramientasSsh h = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            await GuardarAsync(h, destino, "PW", Secreto);
            // En una subshell: la trampa y su exit son suyos, no del shell de la sesión.
            string orden = "( trap 'printf %s \"${PW:0:6}\"; printf \"\\n%.0s\" $(seq 40); exit 130' INT; head -c 65529 /dev/zero | tr '\\0' x; while :; do sleep 1; done )";
            ResultadoComando lanzado = await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(destino, orden, esperarSegundos: 0)).ComoComando();
            Peticion peticion = _gestor!.BuscarPeticion(lanzado.Id);
            await EsperasPrueba.EsperarHastaAsync(() => peticion.Salida.Longitud >= 65529, EsperasPrueba.LimiteShell);

            // Act
            ResultadoComando cancelada = await FiltroPrueba.PorElFiltro(() => h.CancelarAsync(lanzado.Id)).ComoComando();
            List<string> paginas = [cancelada.Salida];
            long siguiente = cancelada.SiguienteByte;
            for (int i = 0; i < 4 && cancelada.Estado.IsFinal(); i++)
            {
                ResultadoComando pagina = await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(lanzado.Id, siguiente)).ComoComando();
                paginas.Add(pagina.Salida);
                if (!pagina.HasMasSalida)
                    break;
                siguiente = pagina.SiguienteByte;
            }

            salida.WriteLine($"estado={cancelada.Estado}; final de la primera página: «{Visible(cancelada.Salida[^Math.Min(40, cancelada.Salida.Length)..])}»");

            // Assert
            _ = cancelada.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            foreach (string pagina in paginas)
                _ = HasTrozo(pagina, Secreto).Should().BeFalse($"«…{Visible(pagina[^Math.Min(40, pagina.Length)..])}»");
            _ = string.Concat(paginas).Should().Contain(FiltroPrueba.Marca);
        }
    }
}
