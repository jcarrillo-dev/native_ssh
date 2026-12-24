using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Un secreto que el servidor escribe partido por un carácter que native_ssh cambia al citarlo (el escape de un error, de un
    // nombre o de una línea del log) o que quita (el saneado) sale como la marca: se busca a través de los mismos caracteres. Con
    // dos conjuntos distintos, uno partido por un separador de línea salía en sus dos mitades, con «\u2028» en medio, que nada
    // reconocía después. El codificador del JSON escapa más que ese escape (un espacio duro sale «\u00A0»): a través de lo que solo
    // cambia él no se busca, y uno partido por un espacio duro sale en sus dos mitades.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class BusquedaATravesDelEscapePropiedadTests
    {
        private const string Primera = "Clave";
        private const string Segunda = "Admin99";
        private const string IdMarca = "0123456789abcdef0123456789abcdef";

        // Todos los caracteres del plano básico (sin los sustitutos, que no son un carácter).
        private static IEnumerable<char> PlanoBasico => Enumerable.Range(0, char.MaxValue + 1).Select(static codigo => (char)codigo).Where(static c => !char.IsSurrogate(c));

        private static string Buscar(string registros, SecretosSesion? secretos = null) =>
            HerramientasSsh.InterpretarBusquedaNombre(registros, IdMarca, "*", "/srv", 3, 100, isCruzarMontajes: true, secretos: secretos);

        private static SecretosSesion Sesion(params string[] secretos)
        {
            SecretosSesion sesion = new();
            foreach (string secreto in secretos)
                _ = sesion.Registrar(Encoding.UTF8.GetBytes(secreto));
            return sesion;
        }

        // Carácter a carácter: el escape de un error, el de un nombre de un listado y el de una línea del log cambian los mismos, y
        // son exactamente aquellos a través de los que se busca un secreto, en un texto entero y en un trozo suyo.
        [Fact]
        public void PlanoBasico_LoQueCambiaElEscapeEsATravesDeLoQueSeBusca()
        {
            // Arrange
            SecretosSesion sesion = Sesion(Primera + Segunda);
            List<string> distintos = [];
            int cambiados = 0;
            try
            {
                // Act
                foreach (char c in PlanoBasico)
                {
                    string texto = $"a{c}b";
                    string partido = Primera + c + Segunda;
                    bool isEscapado = EscapeControles.Escapar(texto) != texto;
                    // Un NUL no cabe en un nombre (separa los registros), y el log deja el tabulador y el salto de línea.
                    bool isEscapadoElNombre = c == '\0' ? isEscapado : Buscar(texto + "\0") != texto;
                    bool isEscapadoEnElLog = c is '\t' or '\n' ? isEscapado : EscapeControles.EscaparLineaDeLog(texto, "\n") != texto;
                    bool isEncontrado = FiltroTapado.TaparCon(partido, sesion) == TapadoSecretos.Marca;
                    bool isEncontradoElTrozo = FiltroTapado.TaparTrozo(partido, 0, partido.Length, sesion) == TapadoSecretos.Marca;
                    cambiados += isEscapado ? 1 : 0;
                    if (isEscapadoElNombre != isEscapado || isEscapadoEnElLog != isEscapado || isEncontrado != isEscapado || isEncontradoElTrozo != isEscapado)
                        distintos.Add($"U+{(int)c:X4}: escape={isEscapado}, nombre={isEscapadoElNombre}, log={isEscapadoEnElLog}, buscado={isEncontrado}, trozo={isEncontradoElTrozo}");
                }
            }
            finally
            {
                sesion.Liberar();
            }

            // Assert
            using AssertionScope condiciones = new();
            _ = distintos.Should().BeEmpty($"los primeros:\n{string.Join("\n", distintos.Take(8))}");
            _ = cambiados.Should().Be(67, "los 32 de C0, DEL, los 32 de C1, U+2028 y U+2029");
        }

        // Y donde lo que se cita no se escapa, sino que se sanea (la clave de una línea ilegible de un sondeo), a través de lo que
        // quita el saneado, también si el secreto sigue detrás del '=': de él, la cita solo llevaría su principio, que el saneado ya no
        // reconoce. De los demás caracteres, uno de cada 16.
        [Fact]
        public void PlanoBasico_LaClaveIlegibleDeUnSondeoSeBuscaATravesDeLoQueQuitaElSaneado()
        {
            // Arrange
            SecretosSesion sesion = Sesion($"{Primera}{Segunda}=w4Q");
            List<string> distintos = [];
            int quitados = 0;
            try
            {
                // Act
                foreach (char c in PlanoBasico)
                {
                    bool isQuitado = HerramientasSsh.Sanear($"a{c}b") == "ab";
                    // El salto y el '=' son la sintaxis del sondeo: parten la línea o la clave.
                    if (c is '\n' or '=' || (!isQuitado && c % 16 != 0))
                        continue;

                    quitados += isQuitado ? 1 : 0;
                    Exception? error = Record.Exception(() => HerramientasSsh.InterpretarSondeo($"{Primera}{c}{Segunda}=w4Q%%%no_base64%%%\n"));
                    bool isEncontrado = error is NativeSshException && error.Message.Contains($"en '{TapadoSecretos.Marca}'", StringComparison.Ordinal);
                    if (isEncontrado != isQuitado)
                        distintos.Add($"U+{(int)c:X4}: saneado={isQuitado}, buscado={isEncontrado}: {error?.Message}");
                }
            }
            finally
            {
                sesion.Liberar();
            }

            // Assert
            using AssertionScope condiciones = new();
            _ = distintos.Should().BeEmpty($"los primeros:\n{string.Join("\n", distintos.Take(8))}");
            _ = quitados.Should().BeGreaterThan(67, "el saneado quita más que el escape");
        }

        // Cada sitio que cita texto del servidor escapado o en un JSON, con el secreto de otra sesión abierta partido por un separador,
        // solo o junto a un control o a un color.
        [Theory]
        [InlineData("\u2028")]
        [InlineData("\u2029")]
        [InlineData("\u2028\u001b[0m")]
        [InlineData("\t\u2029")]
        [InlineData("\u001b\u2028")]
        public async Task LoQueSeCita_SecretoDeOtraSesionPartidoPorUnSeparador_SaleComoLaMarca(string enMedio)
        {
            // Arrange
            string partido = Primera + enMedio + Segunda;
            SecretosSesion otra = Sesion(Primera + Segunda);
            Captura captura = new();
            using ProveedorLogsTapado registros = new(captura);
            try
            {
                // Act
                string nombre = Buscar($"{partido}.txt\0");
                string aviso = Buscar($"ok.txt\0__NS_FIND_AVISO_{IdMarca}__\nfind: './{partido}': Permission denied\0");
                Exception? errorDeFind = Record.Exception(() => Buscar($"__NS_FIND_FALLO_{IdMarca}__2 \nfind: './{partido}': No such file or directory\0"));
                string listado = await ListarAsync($"{partido}\0");
                string metadatos = await ConsultarAsync($"enlace simbólico|12|777|2026-10-05 01:00:00|{partido}:devs:\n{{DESTINO}}/srv/{partido}\n");
                string tamano = await ConsultarAsync($"archivo regular|{partido}|644|2026-10-05 01:00:00|ana:devs:\n");
                string estado = Peticion.CitarEnJson($"/remoto/{partido}", null)!;
                registros.CreateLogger("prueba").Log(LogLevel.Warning, default, $"línea de {partido}", null, static (t, _) => t);

                // Assert: un nombre que empieza por la marca sale entre comillas, como todo el que empieza por '['.
                using AssertionScope condiciones = new();
                _ = nombre.Should().Be($"\"{TapadoSecretos.Marca}.txt\"", "un nombre de ssh_find");
                _ = aviso.Should().Be($"ok.txt\n\n{HerramientasSsh.InicioAvisoFind}: find: './{TapadoSecretos.Marca}': Permission denied]", "el aviso de ssh_find y de ssh_list_dir");
                _ = errorDeFind.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain($"find: './{TapadoSecretos.Marca}': No such file or directory", "el error de ssh_find");
                _ = listado.Should().StartWith($"\"{TapadoSecretos.Marca}\"", "un nombre de ssh_list_dir").And.NotContain(Segunda);
                _ = metadatos.Should().Contain($"\"propietario\":\"{TapadoSecretos.Marca}\"").And.Contain($"\"destinoEnlace\":\"/srv/{TapadoSecretos.Marca}\"").And.NotContain(Segunda);
                _ = tamano.Should().Contain($"no es un número entero ('{TapadoSecretos.Marca}'", "el trozo que cita un error de ssh_stat").And.NotContain(Segunda);
                _ = estado.Should().Be($"/remoto/{TapadoSecretos.Marca}", "un campo de ssh_status");
                _ = captura.Lineas.Should().Equal($"línea de {TapadoSecretos.Marca}");
            }
            finally
            {
                otra.Liberar();
            }
        }

        // El secreto que lleva él mismo un separador: partido por otro (lo que se recompone es él sin ninguno) o por un control (él
        // entero).
        [Theory]
        [InlineData("C\u2029la\u2028ve99")]
        [InlineData("C\u001b[0mla\u2028ve99")]
        [InlineData("C\u0085la\u2028ve99")]
        public void LoQueSeCita_SecretoConUnSeparadorPartidoPorOtroOPorUnControl_SaleComoLaMarca(string partido)
        {
            // Arrange
            SecretosSesion sesion = Sesion("Cla\u2028ve99");
            try
            {
                // Act
                string entero = FiltroTapado.TaparCon($"ruta {partido} fin", sesion);
                string trozo = FiltroTapado.TaparTrozo($"ruta {partido} fin", 5, partido.Length, sesion);

                // Assert
                using AssertionScope condiciones = new();
                _ = entero.Should().Be($"ruta {TapadoSecretos.Marca} fin");
                _ = trozo.Should().Be(TapadoSecretos.Marca);
            }
            finally
            {
                sesion.Liberar();
            }
        }

        // Lo que se cita es un trozo del texto (lo de detrás de un '|', lo de delante de un '='), y el secreto sigue fuera de él: se
        // busca en el texto entero, también si lo que lo parte cae fuera del trozo, y, con lo que se va a sanear, por su forma sin lo
        // que quita el saneado (el secreto lleva «» y el servidor lo escribe sin ellas y partido por otra cosa que también quita).
        [Theory]
        [InlineData("Cla|veAdmin99", "C\u2028la|", "veAdmin99 fin", "", QuitadoEnum.AlLimpiar, TapadoSecretos.Marca + " fin")]
        [InlineData("C«lave»=Admin99", "", "Cla\u200Bve", "=Admin99", QuitadoEnum.AlSanear, TapadoSecretos.Marca)]
        public void TaparTrozo_SecretoPartidoQueSigueFueraDelTrozo_SaleComoLaMarca(string secreto, string delante, string trozo, string detras, QuitadoEnum quitado, string esperado)
        {
            // Arrange
            SecretosSesion sesion = Sesion(secreto);
            try
            {
                // Act
                string citado = FiltroTapado.TaparTrozo(delante + trozo + detras, delante.Length, trozo.Length, sesion, quitado);

                // Assert
                _ = citado.Should().Be(esperado);
            }
            finally
            {
                sesion.Liberar();
            }
        }

        // Un texto sin nada que cambie el escape no paga la búsqueda a través de ello: los mismos búferes que uno en ASCII, también con
        // los signos y las comillas del español, que en UTF-8 empiezan por el mismo byte que los controles C1. Con un separador, más.
        [Theory]
        [InlineData("¿Qué pasó? «No se encontró» el archivo nº 5 — ¡ojo!", false)]
        [InlineData("El año pasado… 25 °C · «sí»", false)]
        [InlineData("El año\u2028pasado", true)]
        [InlineData("El año\u0085pasado", true)]
        public void TextoCitado_SinNadaQueCambieElEscape_NoPagaLaBusquedaATraves(string texto, bool isConAlgoQueCambia)
        {
            // Arrange
            SecretosSesion sesion = Sesion(Primera + Segunda);
            try
            {
                // Act
                int suyos = Alquilados(texto, sesion);
                int enAscii = Alquilados(new string('a', texto.Length), sesion);

                // Assert
                _ = isConAlgoQueCambia ? suyos.Should().BeGreaterThan(enAscii) : suyos.Should().Be(enAscii);
            }
            finally
            {
                sesion.Liberar();
            }
        }

        // Los búferes que alquila tapar 'texto' entero y como un trozo.
        private static int Alquilados(string texto, SecretosSesion sesion)
        {
            int alquilados = 0;
            PoolFijado.AlAlquilarPrueba.Value = _ => alquilados++;
            try
            {
                _ = FiltroTapado.TaparCon(texto, sesion);
                _ = FiltroTapado.TaparTrozo(texto, 0, texto.Length, sesion);
                return alquilados;
            }
            finally
            {
                PoolFijado.AlAlquilarPrueba.Value = null;
            }
        }

        private static async Task<string> ListarAsync(string registros)
        {
            FabricaFalsa fabrica = new(comando => FabricaFalsa.IdBloqueHome(comando) is not null ? new RespuestaFalsa(string.Empty, 0) : new RespuestaFalsa(registros, 0));
            await using GestorSesiones gestor = Gestor(fabrica, out HerramientasSsh herramientas);
            return await herramientas.ListarDirectoriosAsync("servidor", "/srv");
        }

        private static async Task<string> ConsultarAsync(string datos)
        {
            FabricaFalsa fabrica = new(comando => FabricaFalsa.IdBloqueHome(comando) is not null || !MetadatosFalsos.IsScript(comando) ? new RespuestaFalsa(string.Empty, 0) : MetadatosFalsos.Responder(comando, _ => (datos, 0)));
            await using GestorSesiones gestor = Gestor(fabrica, out HerramientasSsh herramientas);
            string texto = string.Empty;
            Exception? error = await Record.ExceptionAsync(async () => texto = ((TextContentBlock)(await FiltroPrueba.PorElFiltro(() => herramientas.ConsultarMetadatosHerramientaAsync("servidor", "/srv/x"))).Content[0]).Text);
            return error?.Message ?? texto;
        }

        private static GestorSesiones Gestor(FabricaFalsa fabrica, out HerramientasSsh herramientas)
        {
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            herramientas = new HerramientasSsh(gestor, opciones);
            return gestor;
        }

        // Lo que llega al destino del log, ya tapado y escapado.
        private sealed class Captura : ILoggerProvider, ILogger
        {
            public List<string> Lineas { get; } = [];

            public ILogger CreateLogger(string categoryName) => this;

            public void Dispose() { }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lineas.Add(formatter(state, exception));
        }
    }
}
