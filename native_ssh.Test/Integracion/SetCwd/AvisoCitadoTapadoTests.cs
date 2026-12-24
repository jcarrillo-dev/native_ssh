using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;
using Xunit.Abstractions;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Integracion.SetCwd
{
    // El aviso final de una petición se guarda con los secretos de la sesión tapados, y toda respuesta que lo cite lleva la
    // marca y el aviso de la marca, una vez. Y lo que la cola del shell cita del servidor en ese aviso (con Citar: recortado,
    // sin «») se tapa antes de transformarlo, con los secretos que la sesión conoce entonces: también uno que llegó con
    // ssh_input mientras la petición esperaba en la cola. Aquí el aviso cita el directorio de partida de la cuenta, que lleva
    // el secreto y ya no existe (un bash local como servidor: ServidorBashLocal), y lo citan el error de una escritura (el de
    // su petición interna), ssh_output sobre el id de esa petición interna y ssh_exec (el de su comando).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class AvisoCitadoTapadoTests(ITestOutputHelper salida) : IDisposable
    {
        private const string Secreto = "Rk4Tz8Wq2Mn6Xv9Lb3";
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_citado_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        // Ningún trozo del secreto de 4 bytes o más.
        private static void SinTrozo(string texto, string secreto, string que)
        {
            for (int i = 0; i + 4 <= secreto.Length; i++)
                _ = texto.Should().NotContain(secreto.Substring(i, 4), que);
        }

        // Con la marca, el aviso una vez; sin ella, ninguno.
        private static void ConAvisoSiLlevaLaMarca(string texto) =>
            _ = Veces(texto, AvisoMarca).Should().Be(texto.Replace(AvisoMarca, string.Empty, StringComparison.Ordinal).Contains(Marca, StringComparison.Ordinal) ? 1 : 0, texto);

        // Prepara la sesión con 'secreto' y su directorio de partida borrado, y da lo que responde ssh_exec después (su aviso cita
        // ese directorio con Citar, desde el bucle de la cola del shell).
        private async Task<ResultadoComando> AvisoDeLaColaAsync(string casa, string secreto)
        {
            _ = Directory.CreateDirectory(casa);
            await using ServidorBashLocal servidor = new(casa, casa);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));
            ResultadoComando lectura = await h.EjecutarAsync(ServidorBashLocal.Destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(servidor.Gestor, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = (await h.EjecutarAsync(ServidorBashLocal.Destino, "cd / && rmdir \"$HOME\"", 20, 20).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            ResultadoComando comando = ResultadoDosBloques.Decodificar(await PorElFiltro(() => h.EjecutarAsync(ServidorBashLocal.Destino, "pwd", 20, 20)));
            salida.WriteLine($"aviso: {comando.Aviso}");
            return comando;
        }

        // El aviso que compone la cola cita el directorio de partida recortado a 200 caracteres (Sanear): el secreto, partido
        // por el corte, no deja su principio.
        [Fact]
        public async Task AvisoDeLaCola_SecretoPartidoPorElRecorte_NoDejaSuPrincipio()
        {
            // Arrange
            const string Secreto = "Pz3Ql8Vb5Nr2Kt7Hx4Wm";
            int relleno = HerramientasSsh.MaxCaracteresValorServidor - 6 - (_directorio.Length + "/".Length + "/x_".Length);
            string casa = Path.Combine(_directorio, new string('d', relleno), $"x_{Secreto}");

            // Act
            ResultadoComando comando = await AvisoDeLaColaAsync(casa, Secreto);

            // Assert
            string aviso = comando.Aviso ?? string.Empty;
            _ = aviso.Should().Contain("el directorio de partida de la conexión");
            SinTrozo(aviso, Secreto, "el aviso recortado de la cola");
            ConAvisoSiLlevaLaMarca(aviso);
        }

        // El aviso que compone la cola quita las comillas «» de lo que cita (Sanear): un secreto que las lleva no sale sin
        // ellas.
        [Fact]
        public async Task AvisoDeLaCola_SecretoConComillasAngulares_NoSaleSinEllas()
        {
            // Arrange
            const string Secreto = "Mn«Bv»Cx7Zq4Wp9Lk2";
            string casa = Path.Combine(_directorio, $"casa_{Secreto}");

            // Act
            ResultadoComando comando = await AvisoDeLaColaAsync(casa, Secreto);

            // Assert
            string aviso = comando.Aviso ?? string.Empty;
            _ = aviso.Should().Contain("el directorio de partida de la conexión").And.NotContain("MnBvCx7Zq4Wp9Lk2").And.NotContain(Secreto).And.Contain(Marca);
            ConAvisoSiLlevaLaMarca(aviso);
        }

        [Fact]
        public async Task AvisoConElSecreto_CadaRespuestaQueLoCitaLlevaLaMarcaYElAvisoUnaVez()
        {
            // Arrange
            string casa = Directory.CreateDirectory(Path.Combine(_directorio, $"casa_{Secreto}")).FullName;
            await using ServidorBashLocal servidor = new(casa, casa);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));
            ResultadoComando lectura = await h.EjecutarAsync(ServidorBashLocal.Destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(servidor.Gestor, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = (await h.EjecutarAsync(ServidorBashLocal.Destino, "cd / && rmdir \"$HOME\"", 20, 20).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            Exception? escritura = await Record.ExceptionAsync(() => PorElFiltro(async () =>
            {
                _ = await h.EscribirArchivoAsync(ServidorBashLocal.Destino, "rel.txt", "x\n", overwrite: true);
                return new CallToolResult { Content = [] };
            }));
            string interna = h.Estado().Peticiones.First(p => p.Comando.Contains("ssh_write_file", StringComparison.Ordinal)).Id;
            Exception? deLaInterna = await Record.ExceptionAsync(() => PorElFiltro(() => h.LeerSalidaAsync(interna, 0)));
            CallToolResult respuestaComando = await PorElFiltro(() => h.EjecutarAsync(ServidorBashLocal.Destino, "pwd", 20, 20));
            ResultadoComando comando = ResultadoDosBloques.Decodificar(respuestaComando);
            salida.WriteLine($"escritura: {escritura?.Message}\ninterna: {deLaInterna?.Message}\ncomando: {comando.Aviso}");

            // Assert
            string textoEscritura = escritura.Should().BeOfType<NativeSshException>().Which.Message;
            string textoInterna = deLaInterna.Should().BeOfType<NativeSshException>().Which.Message;
            (string Texto, string Que)[] respuestas = [(textoEscritura, "el error de la escritura"), (textoInterna, "ssh_output de la petición interna"), (comando.Aviso ?? string.Empty, "el aviso del control de ssh_exec")];
            foreach ((string texto, string que) in respuestas)
            {
                _ = texto.Should().NotContain(Secreto, que).And.Contain("el directorio de partida de la conexión", que).And.Contain($"casa_{Marca}", que);
                _ = Veces(texto, AvisoMarca).Should().Be(1, $"{que}: lleva la marca y el aviso, una vez");
            }

            _ = Veces(string.Join('\n', respuestaComando.Content.OfType<TextContentBlock>().Select(b => b.Text)), AvisoMarca).Should().Be(1, "ssh_exec entero: solo en el control");
        }

        // La petición se encola antes de que la sesión conozca el secreto, y el secreto llega con ssh_input mientras espera en
        // la cola: lo que la cola compone de ella al ejecutarla lo tapa igual (el contexto de la cola lleva la sesión, no una
        // copia de sus secretos al encolarla). Con «» en el secreto, que Citar quita: sin tapar antes, saldría sin ellas y la
        // frontera no lo reconocería.
        [Fact]
        public async Task AvisoDeLaCola_SecretoLlegadoMientrasEsperabaEnLaCola_SeTapaAntesDeQuitarLasComillas()
        {
            // Arrange
            const string Secreto = "Hq«Ty»Ws4Nm8Pc6Lb3";
            string casa = Directory.CreateDirectory(Path.Combine(_directorio, $"casa_{Secreto}")).FullName;
            await using ServidorBashLocal servidor = new(casa, casa);
            HerramientasSsh h = servidor.Herramientas(TimeSpan.FromSeconds(20));
            ResultadoComando lectura = await h.EjecutarAsync(ServidorBashLocal.Destino, "read -r PW; cd / && rmdir \"$HOME\"; echo leida", esperarSegundos: 2).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(servidor.Gestor, lectura.Id);
            ResultadoComando encolado = await h.EjecutarAsync(ServidorBashLocal.Destino, "pwd", esperarSegundos: 0).ComoComando();
            _ = encolado.Estado.Should().Be(EstadoPeticionEnum.Encolado, "espera detrás del read");
            _ = (await h.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando comando = ResultadoDosBloques.Decodificar(await PorElFiltro(() => h.LeerSalidaAsync(encolado.Id, 0, esperarSegundos: 20)));
            salida.WriteLine($"aviso: {comando.Aviso}");

            // Assert
            string aviso = comando.Aviso ?? string.Empty;
            _ = aviso.Should().Contain("el directorio de partida de la conexión").And.NotContain("HqTyWs4Nm8Pc6Lb3").And.NotContain(Secreto).And.Contain($"casa_{Marca}");
            _ = Veces(aviso, AvisoMarca).Should().Be(1);
        }
    }
}
