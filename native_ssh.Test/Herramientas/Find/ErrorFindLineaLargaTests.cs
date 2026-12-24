using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Find
{
    // Del error de find, el script solo guarda el final (sus últimos 1000 bytes), y native_ssh quita la línea que quedó a medias:
    // puede empezar por el final de un secreto partido por el corte, que nadie reconocería. Si no queda nada (la última línea ya
    // pasa de ahí: un directorio cerrado a más de 1000 bytes de la raíz de la búsqueda), la respuesta dice que el error no se cita y
    // por qué, en lugar de dejar el aviso sin causa o decir que find no dio ningún mensaje. Y, sin ningún texto de error, el aviso
    // sale igual.
    public sealed class ErrorFindLineaLargaTests
    {
        private const string IdMarca = "0123456789abcdef0123456789abcdef";
        private const string Destino = "ana@127.0.0.1";
        private const string Secreto = "k9Wq2-Clave-de-Otra";

        // Lo que deja el recorte del script: el final de la línea, a partir de la mitad de un secreto, y su salto.
        private const string FinalDeLinea = "Clave-de-Otra/aaaa/bbbb': Permission denied\n";

        private static string Buscar(string registros, SecretosSesion? secretos = null) =>
            HerramientasSsh.InterpretarBusquedaNombre(registros, IdMarca, "objetivo.txt", "/srv", 3, 100, isCruzarMontajes: true, secretos: secretos);

        [Theory]
        [InlineData("find")]
        [InlineData("list_dir")]
        public async Task AvisoDeFind_ErrorQueAcabaEnUnaLineaCortada_DiceQueNoLoCitaYPorQue(string herramienta)
        {
            // Act
            string respuesta = await AvisarAsync(herramienta, FinalDeLinea);

            // Assert
            _ = respuesta.Should().Be($"objetivo.txt\n\n{HerramientasSsh.InicioAvisoFind}. Su error no se cita: acaba en una línea de más de 1000 bytes.]");
        }

        [Theory]
        [InlineData("2")]
        [InlineData("126")]
        public void FalloDeFind_ErrorQueAcabaEnUnaLineaCortada_DiceQueNoLoCitaYPorQue(string codigo)
        {
            // Act
            Action buscar = () => Buscar($"__NS_FIND_FALLO_{IdMarca}__{codigo} {FinalDeLinea}\0");

            // Assert
            _ = buscar.Should().Throw<NativeSshException>().Which.Message.Should().StartWith($"Error en búsqueda por nombre: find no terminó bien (código {codigo}) y su lista no es fiable, así que no se devuelve ninguna: su error no se cita (acaba en una línea de más de 1000 bytes). ")
                .And.NotContain("sin mensaje").And.NotContain("Permission denied");
        }

        // Con más líneas detrás de la cortada, se citan ellas; sin cortar, el error entero.
        [Theory]
        [InlineData("aaa': Permission denied\nfind: './b': Permission denied\n", ": …find: './b': Permission denied]")]
        [InlineData("\nfind: './a': Permission denied\nfind: './b': Permission denied\n", ": find: './a': Permission denied\\nfind: './b': Permission denied]")]
        public async Task AvisoDeFind_ErrorConLineasEnteras_LasCita(string error, string citado)
        {
            // Act
            string enFind = await AvisarAsync("find", error);
            string enListDir = await AvisarAsync("list_dir", error);

            // Assert
            _ = enFind.Should().Be($"objetivo.txt\n\n{HerramientasSsh.InicioAvisoFind}{citado}");
            _ = enListDir.Should().Be(enFind);
        }

        // find sale con 1 y no escribe nada (un perfil o un envoltorio que tira su stderr): el aviso sale igual, sin causa que citar.
        [Theory]
        [InlineData("find", "")]
        [InlineData("find", "\n")]
        [InlineData("list_dir", "")]
        [InlineData("list_dir", "\n")]
        public async Task AvisoDeFind_SinTextoDeError_SaleIgual(string herramienta, string error)
        {
            // Act
            string respuesta = await AvisarAsync(herramienta, error);

            // Assert
            _ = respuesta.Should().Be($"objetivo.txt\n\n{HerramientasSsh.InicioAvisoFind}.]");
        }

        // El error de find se tapa con los secretos de la sesión que lo recibió, también si ya los soltó (un ssh_disconnect mientras
        // listaba): ya no se pueden buscar en él, así que sale entero como la marca.
        [Fact]
        public async Task AvisoDeListDir_SesionQueSueltaSusSecretosMientrasLista_ElErrorSaleComoLaMarca()
        {
            // Arrange
            SecretosSesion? secretos = null;

            // Act
            string respuesta = await AvisarAsync("list_dir", $"\nfind: './{Secreto}': Permission denied\n", sesion => secretos = sesion.Secretos, () => secretos!.Liberar());

            // Assert
            using AssertionScope condiciones = new();
            _ = respuesta.Should().Be($"objetivo.txt\n\n{HerramientasSsh.InicioAvisoFind}: {TapadoSecretos.Marca}]");
            _ = respuesta.Should().NotContain(Secreto);
        }

        // La respuesta de ssh_find o de ssh_list_dir con un nombre y find saliendo con 1 con 'error' en su registro, como lo deja el
        // script. alAbrir: con la sesión del destino, antes de listar (con su secreto puesto); alResponder: cuando el servidor
        // contesta.
        private static async Task<string> AvisarAsync(string herramienta, string error, Action<SesionShell>? alAbrir = null, Action? alResponder = null)
        {
            const string Marca = "__NS_FIND_AVISO_";
            if (herramienta == "find")
                return Buscar($"objetivo.txt\0{Marca}{IdMarca}__{error}\0");

            FabricaFalsa fabrica = new(comando =>
            {
                int marca = comando.IndexOf(Marca, StringComparison.Ordinal);
                if (marca < 0)
                    return new RespuestaFalsa(string.Empty);

                alResponder?.Invoke();
                return new RespuestaFalsa($"objetivo.txt\0{comando.Substring(marca, Marca.Length + IdMarca.Length + 2)}{error}\0");
            });
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            if (alAbrir is not null)
            {
                SesionDeLlamada llamada = gestor.Atar(Destino);
                _ = llamada.Sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
                alAbrir(llamada.Sesion);
            }

            return await new HerramientasSsh(gestor, opciones).ListarDirectoriosAsync(Destino, "/srv");
        }
    }
}
