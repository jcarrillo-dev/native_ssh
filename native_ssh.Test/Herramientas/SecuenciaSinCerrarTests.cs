using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas
{
    // Un límite medido, no un arreglo: una secuencia de terminal sin cerrar justo delante de un secreto que además va partido
    // por otra secuencia. Al quitar las secuencias, la que no se cerró se come el principio del secreto y lo que queda ya no es
    // ninguna de sus formas: sale en claro, en la salida de un comando y en la vista previa de guardarSalida, como si el
    // servidor lo hubiera escrito así por su cuenta. Lo que se come depende de la secuencia (ConversorTexto.SaltarEscape):
    // - una CSI a medias ('\e[1;'), hasta el primer byte que la cierra (una letra o uno de @[\]^_`{|}~), uno o varios;
    // - una designación de juego de caracteres ('\e(') o un ESC suelto (una de dos bytes), un byte;
    // - una OSC ('\e]0;'), hasta su BEL o su ESC \: con uno en medio del secreto, sale lo que lo sigue; si no lo hay (un código
    //   de color en medio no la cierra), se come todo lo que sigue y no sale nada del secreto.
    // Entero, sin partir, se tapa en crudo antes de quitar las secuencias y la que no se cerró acaba delante de la marca.
    //
    // En medio de un secreto, lo mismo, la corte otra secuencia, un ESC suelto o nada: se come el principio de la segunda mitad
    // (una CSI que corta otra, solo su ESC y su '[', y queda «0m» en medio) y salen las dos. En el texto del servidor que native_ssh
    // cita, donde se escapa no se quita nada y salen enteras. Con las secuencias bien formadas (uno o dos colores), la marca.
    // Y dos límites de las páginas con ESC sueltos dentro de un secreto, que solo se buscan enteros (abajo, los dos Pagina_).
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    public sealed class SecuenciaSinCerrarTests : IAsyncLifetime
    {
        private const string Destino = "ana@10.0.0.5";

        private const string Secreto = "Pq9Zt4Lm2Wx7";

        // El secreto partido por un código de color: su primera mitad, '\e[0m' y la segunda.
        private const string Partido = "Pq9Zt4\u001b[0mLm2Wx7";

        // Lo que queda de él al comerse la secuencia sin cerrar su 'P', que la cierra.
        private const string Resto = "q9Zt4Lm2Wx7";

        // Otro secreto de la sesión, que empieza por cifras: una CSI a medias no se cierra con ellas.
        private const string SecretoCifras = "42qZt4Lm2Wx8";

        // Las demás medidas, por su nombre en el comando del bash falso ('fijo <nombre>'): lo que imprime el programa.
        private static readonly Dictionary<string, string> Fijas = new(StringComparer.Ordinal)
        {
            ["csi_cifras"] = "antes \u001b[1;42qZt4\u001b[0mLm2Wx8 después\n",
            ["osc_bel"] = "antes \u001b]0;Pq9Zt4\u0007Lm2Wx7 después\n",
            ["osc_st"] = "antes \u001b]0;Pq9Zt4\u001b\\Lm2Wx7 después\n",
            ["osc_color"] = "antes \u001b]0;Pq9Zt4\u001b[0mLm2Wx7 después\n",
            ["osc_entero"] = "antes \u001b]0;" + Secreto + " después\n",
            // En medio del secreto: bien formadas, y sin cerrar.
            ["un_color"] = "antes Pq9Zt4\u001b[31mLm2Wx7 después\n",
            ["dos_colores"] = "antes Pq9Zt4\u001b[31m\u001b[0mLm2Wx7 después\n",
            ["csi_y_otra"] = "antes Pq9Zt4\u001b[31\u001b[0mLm2Wx7 después\n",
            ["csi_y_esc"] = "antes Pq9Zt4\u001b[31\u001bLm2Wx7 después\n",
            ["csi_sola"] = "antes Pq9Zt4\u001b[31Lm2Wx7 después\n",
            ["juego_en_medio"] = "antes Pq9Zt4\u001b(Lm2Wx7 después\n",
            ["osc_en_medio"] = "antes Pq9Zt4\u001b]0;Lm2Wx7 después\n",
            ["csi_color"] = "antes \u001b[1;" + Partido + " después\n",
            ["csi_bel"] = "antes \u001b[1;Pq9Zt4\u0007Lm2Wx7 después\n",
        };

        // Lo que da cada una en la salida de un comando.
        public static TheoryData<string, string> MedidasComando => new()
        {
            { "csi_cifras", "antes Zt4Lm2Wx8 después\n" },
            { "osc_bel", "antes Lm2Wx7 después\n" },
            { "osc_st", "antes Lm2Wx7 después\n" },
            { "osc_color", "antes " },
            { "osc_entero", "antes " + FiltroPrueba.Marca + " después\n" },
            { "un_color", "antes " + FiltroPrueba.Marca + " después\n" },
            { "dos_colores", "antes " + FiltroPrueba.Marca + " después\n" },
            { "csi_y_otra", "antes Pq9Zt40mLm2Wx7 después\n" },
            { "csi_y_esc", "antes Pq9Zt4m2Wx7 después\n" },
            { "csi_sola", "antes Pq9Zt4m2Wx7 después\n" },
            { "juego_en_medio", "antes Pq9Zt4m2Wx7 después\n" },
            { "osc_en_medio", "antes " + FiltroPrueba.Marca },
            { "csi_bel", "antes " + Resto + " después\n" },
        };

        // Y en la vista previa, que pone su salto a cada línea que lo tiene (también a la que la OSC se comió hasta el final).
        public static TheoryData<string, string> MedidasVista => new()
        {
            { "csi_cifras", "antes Zt4Lm2Wx8 después\n" },
            { "osc_bel", "antes Lm2Wx7 después\n" },
            { "osc_st", "antes Lm2Wx7 después\n" },
            { "osc_color", "antes \n" },
            { "osc_entero", "antes " + FiltroPrueba.Marca + " después\n" },
            { "un_color", "antes " + FiltroPrueba.Marca + " después\n" },
            { "dos_colores", "antes " + FiltroPrueba.Marca + " después\n" },
            { "csi_y_otra", "antes Pq9Zt40mLm2Wx7 después\n" },
            { "csi_y_esc", "antes Pq9Zt4m2Wx7 después\n" },
            { "csi_sola", "antes Pq9Zt4m2Wx7 después\n" },
            { "juego_en_medio", "antes Pq9Zt4m2Wx7 después\n" },
            { "osc_en_medio", "antes Pq9Zt4\n" },
            { "csi_bel", "antes " + Resto + " después\n" },
        };

        // Lo que da cada una en el texto del servidor que native_ssh cita: donde lo escapa (un error, un nombre, una ruta, una línea del
        // log) y donde quita las secuencias (un valor de ssh_info, lo último que escribió el login).
        public static TheoryData<string, string, string> MedidasCitado => new()
        {
            { "un_color", "antes " + FiltroPrueba.Marca + " después", "antes " + FiltroPrueba.Marca + " después" },
            { "dos_colores", "antes " + FiltroPrueba.Marca + " después", "antes " + FiltroPrueba.Marca + " después" },
            { "csi_y_otra", "antes Pq9Zt4\\u001B[31\\u001B[0mLm2Wx7 después", "antes Pq9Zt40mLm2Wx7 después" },
            { "csi_y_esc", "antes Pq9Zt4\\u001B[31\\u001BLm2Wx7 después", "antes Pq9Zt4m2Wx7 después" },
            { "csi_sola", "antes Pq9Zt4\\u001B[31Lm2Wx7 después", "antes Pq9Zt4m2Wx7 después" },
            { "juego_en_medio", "antes Pq9Zt4\\u001B(Lm2Wx7 después", "antes Pq9Zt4m2Wx7 después" },
            { "osc_en_medio", "antes Pq9Zt4\\u001B]0;Lm2Wx7 después", "antes Pq9Zt4" },
            { "csi_color", "antes \\u001B[1;Pq9Zt4\\u001B[0mLm2Wx7 después", "antes " + Resto + " después" },
            { "osc_color", "antes \\u001B]0;Pq9Zt4\\u001B[0mLm2Wx7 después", "antes" },
            { "csi_bel", "antes \\u001B[1;" + FiltroPrueba.Marca + " después", "antes " + FiltroPrueba.Marca + " después" },
            { "osc_bel", "antes \\u001B]0;" + FiltroPrueba.Marca + " después", "antes " + FiltroPrueba.Marca + " después" },
        };

        private readonly FabricaFalsa _fabrica = new(Guion);
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
        }

        // Las secuencias sin cerrar, por su nombre en el comando del bash falso (un comando no lleva caracteres de control).
        private static readonly Dictionary<string, string> Introductores = new(StringComparer.Ordinal)
        {
            ["csi"] = "\u001b[1;",
            ["juego"] = "\u001b(",
            ["esc"] = "\u001b",
        };

        public static TheoryData<string> SinCerrar => ["csi", "juego", "esc"];

        // 'partido <nombre>' imprime la secuencia sin cerrar delante del secreto partido; 'entero <nombre>', delante del entero.
        private static RespuestaFalsa Guion(string comando) =>
            comando == "pregunta" ? new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada)
            : comando.StartsWith("partido ", StringComparison.Ordinal) ? new("antes " + Introductores[comando["partido ".Length..]] + Partido + " después\n", 0)
            : comando.StartsWith("entero ", StringComparison.Ordinal) ? new("antes " + Introductores[comando["entero ".Length..]] + Secreto + " después\n", 0)
            : comando.StartsWith("fijo ", StringComparison.Ordinal) ? new(Fijas[comando["fijo ".Length..]], 0)
            : new($"eco:{comando}\n", 0);

        private HerramientasSsh Crear()
        {
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(resolver: static (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)))
            };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        private async Task RegistrarSecretoAsync(HerramientasSsh h)
        {
            ResultadoComando pregunta = await h.EjecutarAsync(Destino, "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, pregunta.Id, "¿Nombre?");
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, Secreto, esperarSegundos: 5, secreto: true));
            ResultadoComando otra = await h.EjecutarAsync(Destino, "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, otra.Id, "¿Nombre?");
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(otra.Id, SecretoCifras, esperarSegundos: 5, secreto: true));
        }

        // La salida de un comando, como la ve el modelo (por la frontera): el resto del secreto partido sale en claro.
        [Theory]
        [MemberData(nameof(SinCerrar))]
        public async Task SalidaDeUnComando_ConUnaSecuenciaSinCerrarDelanteDeUnSecretoPartido_DaSuResto(string sinCerrar)
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);

            // Act
            CallToolResult respuesta = await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(Destino, "partido " + sinCerrar, esperarSegundos: 5));
            string salida = respuesta.Content.OfType<TextContentBlock>().ElementAt(1).Text;

            // Assert
            using (new AssertionScope())
            {
                _ = salida.Should().Be("antes " + Resto + " después\n");
                _ = salida.Should().NotContain(FiltroPrueba.Marca);
            }
        }

        // Entero, sin partir, se tapa: la secuencia sin cerrar acaba delante de la marca.
        [Theory]
        [MemberData(nameof(SinCerrar))]
        public async Task SalidaDeUnComando_ConUnaSecuenciaSinCerrarDelanteDeUnSecretoEntero_LoTapa(string sinCerrar)
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);

            // Act
            CallToolResult respuesta = await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(Destino, "entero " + sinCerrar, esperarSegundos: 5));
            string salida = respuesta.Content.OfType<TextContentBlock>().ElementAt(1).Text;

            // Assert
            using (new AssertionScope())
            {
                _ = salida.Should().Be("antes " + FiltroPrueba.Marca + " después\n");
                _ = salida.Should().NotContain("q9Zt4");
            }
        }

        // La vista previa de guardarSalida (compuesta como la compone la sesión al leerla): lo mismo.
        [Theory]
        [MemberData(nameof(SinCerrar))]
        public void VistaPrevia_ConUnaSecuenciaSinCerrarDelanteDeUnSecretoPartido_DaSuResto(string sinCerrar)
        {
            // Arrange
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            byte[] linea = Encoding.UTF8.GetBytes("antes " + Introductores[sinCerrar] + Partido + " después\n");

            // Act
            string vista = SalidaGuardada.ComponerVistaPrevia(linea, 1, isSinSaltoFinal: false, isCortadaAlFinal: false, sesion);

            // Assert: la línea con su salto, como la da la vista previa.
            _ = vista.Should().Be("antes " + Resto + " después\n");
        }

        // Las demás secuencias sin cerrar, en la salida de un comando, por la frontera: una CSI delante de un secreto que empieza
        // por cifras se come hasta su primera letra; una OSC, hasta su BEL o su ESC \ (y sin ninguno, todo lo que sigue); con
        // el secreto entero, la marca.
        [Theory]
        [MemberData(nameof(MedidasComando))]
        public async Task SalidaDeUnComando_OtrasSecuenciasSinCerrarDelanteDeUnSecreto_DaLoMedido(string nombre, string esperada)
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);

            // Act
            CallToolResult respuesta = await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(Destino, "fijo " + nombre, esperarSegundos: 5));
            string salida = respuesta.Content.OfType<TextContentBlock>().ElementAt(1).Text;

            // Assert
            _ = salida.Should().Be(esperada);
        }

        // Las mismas, en la vista previa de guardarSalida.
        [Theory]
        [MemberData(nameof(MedidasVista))]
        public void VistaPrevia_OtrasSecuenciasSinCerrarDelanteDeUnSecreto_DaLoMedido(string nombre, string esperada)
        {
            // Arrange
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(SecretoCifras));
            byte[] linea = Encoding.UTF8.GetBytes(Fijas[nombre]);

            // Act
            string vista = SalidaGuardada.ComponerVistaPrevia(linea, 1, isSinSaltoFinal: false, isCortadaAlFinal: false, sesion);

            // Assert
            _ = vista.Should().Be(esperada);
        }

        // El texto del servidor que native_ssh cita, con el secreto de otra sesión abierta: se tapa igual que el de la propia.
        [Theory]
        [MemberData(nameof(MedidasCitado))]
        public void LoCitadoDelServidor_ConUnaSecuenciaSinCerrarEnMedioODelanteDeUnSecreto_DaLoMedido(string nombre, string escapado, string limpio)
        {
            // Arrange
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(Secreto));
            string texto = Fijas[nombre].TrimEnd('\n');
            Captura captura = new();
            using ProveedorLogsTapado registros = new(captura);

            // Act
            registros.CreateLogger("prueba").Log(LogLevel.Warning, default, texto, null, static (t, _) => t);

            // Assert
            using (new AssertionScope())
            {
                _ = HerramientasSsh.EscaparTextoServidor(texto).Should().Be(escapado, "un error, un nombre o una ruta");
                _ = captura.Lineas.Should().Equal(escapado);
                _ = HerramientasSsh.Sanear(texto).Should().Be(limpio, "un valor de ssh_info");
                _ = RespuestaSinBash.Limpiar(texto).Should().Be(limpio, "lo último que escribió el login");
            }
        }

        // Un secreto entero que se queda al final de lo que lleva escrito una salida en curso, y cuyo final puede ser el principio de un
        // secreto (aquí, de él mismo): la página acaba delante de ese final y, con un ESC suelto dentro, lo que queda ya no es ninguna de
        // sus formas y sale (sin el carácter que se lleva el ESC). La siguiente da la marca. Con un color en su lugar, sin nada en medio
        // o con la salida terminada, no sale nada de él.
        [Theory]
        [InlineData("\u001b", false, "tok=Pq9Zt4m2Wx7", FiltroPrueba.Marca + "\nfin\n")]
        [InlineData("\u001b[0m", false, "tok=", FiltroPrueba.Marca + "\nfin\n")]
        [InlineData("", false, "tok=", FiltroPrueba.Marca + "\nfin\n")]
        [InlineData("\u001b", true, "tok=" + FiltroPrueba.Marca, "")]
        public void Pagina_SecretoEnteroAlFinalDeLoEscritoCuyoFinalPuedeEmpezarOtro_DaLoMedido(string enMedio, bool isFinalizada, string primera, string segunda)
        {
            // Arrange
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto + "P"));
            BufferSalida salida = new(1 << 20, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            salida.Escribir(Encoding.UTF8.GetBytes("tok=Pq9Zt4" + enMedio + "Lm2Wx7P"));
            if (isFinalizada)
                salida.Cerrar();

            // Act
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, 65536, isFinalizada, isComoTerminal: true);
            if (!isFinalizada)
            {
                salida.Escribir("\nfin\n"u8);
                salida.Cerrar();
            }

            PaginaSalida siguiente = PaginadorSalida.Leer(salida, pagina.Siguiente, 65536, isFinalizada: true, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = pagina.Texto.Should().Be(primera);
                _ = siguiente.Texto.Should().Be(segunda);
            }
        }

        // El tope de una página entre los primeros caracteres de un secreto con ESC sueltos dentro. La página lee detrás de su tope lo que
        // ocupa el secreto menos un byte: con tantos ESC dentro como caracteres quedaron delante del tope, o más, no lo ve entero y puede
        // acabar con ellos (no si lo leído, ya limpio, sigue siendo el principio del secreto, como con 3 ESC y un carácter: ese se
        // retiene). Con un carácter más que ESC delante del tope, no sale nada. La siguiente empieza por la marca en todos los casos.
        [Theory]
        [InlineData(1, 1, "P")]
        [InlineData(1, 2, "")]
        [InlineData(3, 1, "")]
        [InlineData(3, 2, "Pq")]
        [InlineData(3, 3, "Pq9")]
        [InlineData(3, 4, "")]
        public void Pagina_ConElTopeEntreLosPrimerosCaracteresDeUnSecretoConEscSueltos_DaLoMedido(int escSueltos, int delanteDelTope, string salen)
        {
            // Arrange
            const int MaxBytes = 100;
            string partido = string.Concat(Secreto.Select((c, i) => i >= 5 && i < 5 + escSueltos ? $"{c}\u001b" : c.ToString()));
            string relleno = new('.', MaxBytes - delanteDelTope);
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            BufferSalida salida = new(1 << 20, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            salida.Escribir(Encoding.UTF8.GetBytes(relleno + partido + " fin\n"));
            salida.Cerrar();

            // Act
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, MaxBytes, isFinalizada: true, isComoTerminal: true);
            PaginaSalida siguiente = PaginadorSalida.Leer(salida, pagina.Siguiente, MaxBytes, isFinalizada: true, isComoTerminal: true);

            // Assert
            using (new AssertionScope())
            {
                _ = pagina.Texto.Should().Be(relleno + salen);
                _ = siguiente.Texto.Should().Be(FiltroPrueba.Marca + " fin\n");
            }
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
