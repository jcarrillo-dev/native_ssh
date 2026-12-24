using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace NativeSsh.Test.Configuracion
{
    // El texto libre del servidor que llevan las excepciones del adaptador (ITextoLibreServidor: la descripción con que el servidor
    // cierra la conexión, el mensaje de estado de sftp), en el log: el proveedor (ProveedorLogsTapado) escribe la excepción
    // entera, con las de dentro, así que el texto sale acotado como en los errores (256 caracteres y «…»), sin dejar el principio
    // de un secreto que cruce el corte; y una excepción que se registra con el contexto de su sesión ya cerrada (la cola del
    // shell) no lleva el texto en claro. Las líneas se componen mientras otras pruebas registran y liberan secretos del proceso:
    // corren sin otras a la vez (ColeccionSecretosVivos).
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class TextoLibreServidorEnElLogTests
    {
        private const int Cota = 256;

        // Lo que recibe el proveedor de dentro, ya compuesto.
        private sealed class Captura : ILoggerProvider
        {
            public List<string> Lineas { get; } = [];

            public ILogger CreateLogger(string categoryName) => new Registro(Lineas);

            public void Dispose()
            {
            }

            private sealed class Registro(List<string> lineas) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lock (lineas)
                        lineas.Add(formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception));
                }
            }
        }

        // Un servidor que cierra la conexión o falla en sftp con un texto de miles de caracteres: en el log, como mucho los 256 del
        // corte, con «…»; sola o dentro del error de native_ssh que la cita.
        [Theory]
        [InlineData("desconexion", false)]
        [InlineData("sftp", false)]
        [InlineData("desconexion", true)]
        [InlineData("sftp", true)]
        public void TextoDeMilesDeCaracteres_ElLogLoAcota(string tipo, bool isDentro)
        {
            // Arrange
            string texto = new('Z', 4000);
            Exception error = DelAdaptador(tipo, texto);
            if (isDentro)
                error = new NativeSshException("No se pudo conectar a prueba@servidor: (citado aparte)", error);

            // Act
            string linea = Registrar(error);

            // Assert
            _ = linea.Should().Contain(new string('Z', Cota) + "…").And.NotContain(new string('Z', Cota + 1), "el texto del servidor sale acotado a 256 caracteres");
        }

        // Hasta la cota, entero y sin «…», como antes.
        [Theory]
        [InlineData("desconexion")]
        [InlineData("sftp")]
        public void TextoDeLaCota_ElLogLoDejaEntero(string tipo)
        {
            // Act
            string linea = Registrar(DelAdaptador(tipo, new string('Z', Cota)));

            // Assert
            _ = linea.Should().Contain(new string('Z', Cota)).And.NotContain("Z…");
        }

        // Un secreto de una sesión abierta que cruza el carácter 256: se tapa antes de acotar, y el corte va delante de la marca.
        // Ningún trozo suyo queda en el log más que sin él (TrozosSecreto: la traza de pila lleva las rutas del árbol, y un trozo
        // como «2026» o «argo» podía salir en ellas aunque el secreto estuviera tapado).
        [Theory]
        [InlineData("desconexion")]
        [InlineData("sftp")]
        public void SecretoEnElCorte_ElLogNoDejaSuPrincipio(string tipo)
        {
            // Arrange
            const string Secreto = "PlanoLargo-Sec-5k-2026-Qw";
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            try
            {
                // Act
                string linea = Registrar(DelAdaptador(tipo, new string('x', 240) + Secreto + "/fin"));
                string control = Registrar(DelAdaptador(tipo, new string('x', 240) + TrozosSecreto.Neutro(Secreto) + "/fin"));

                // Assert
                TrozosSecreto.NingunoDeMasQueEnElControl(linea, control, Secreto, "la línea del log");
            }
            finally
            {
                sesion.Liberar();
            }
        }

        // La excepción de dentro del error con que la cola del shell termina una petición (como «No se pudo conectar»), registrada
        // con el contexto de la cola después de que la sesión se cerrara (ssh_disconnect, el tope del cierre del proceso): el
        // proveedor ya no conoce el secreto, y la de dentro no lo lleva en claro.
        [Theory]
        [InlineData("desconexion")]
        [InlineData("sftp")]
        public void DeDentro_ConLaSesionYaCerrada_NoLlevaElTextoEnClaro(string tipo)
        {
            // Arrange
            const string Secreto = "Contraseña-Cola-7Hq2";
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Exception error = new NativeSshException("No se pudo conectar a prueba@servidor: [native_ssh: secreto oculto]", DelAdaptador(tipo, $"acceso cerrado para {Secreto} por el administrador"));
            ContextoTapado? anterior = ContextoTapado.Actual;
            ContextoTapado.Actual = ContextoTapado.DeLaCola(sesion);
            try
            {
                sesion.Liberar();

                // Act
                string linea = Registrar(error);

                // Assert
                _ = linea.Should().NotContain("Cola-7Hq2", $"la sesión ya no está abierta y el texto era suyo: '{linea}'");
            }
            finally
            {
                ContextoTapado.Actual = anterior;
            }
        }

        // El secreto citado más allá del carácter 256, con su sesión ya cerrada y sin ningún contexto (lo que se registra fuera de una
        // llamada y de la cola después de liberar): el corte lo deja fuera del log (ningún trozo más que sin él: TrozosSecreto). Antes
        // el texto iba entero, y el proveedor ya no lo conocía.
        [Theory]
        [InlineData("desconexion")]
        [InlineData("sftp")]
        public void SecretoMasAllaDeLaCota_ConLaSesionYaCerradaYSinContexto_NoSaleEnElLog(string tipo)
        {
            // Arrange
            const string Secreto = "LejosDelCorte-Sec-8Rw4";
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Exception error = DelAdaptador(tipo, new string('x', 300) + Secreto + "/fin");
            Exception sinSecreto = DelAdaptador(tipo, new string('x', 300) + TrozosSecreto.Neutro(Secreto) + "/fin");
            sesion.Liberar();
            ContextoTapado? anterior = ContextoTapado.Actual;
            ContextoTapado.Actual = null;
            try
            {
                // Act
                string linea = Registrar(error);
                string control = Registrar(sinSecreto);

                // Assert
                TrozosSecreto.NingunoDeMasQueEnElControl(linea, control, Secreto, "la línea del log");
            }
            finally
            {
                ContextoTapado.Actual = anterior;
            }
        }

        // La ruta de sftp que no existe (lo de detrás del mensaje de estado, como la pone un OpenSSH sin mala fe, o el mensaje de la
        // biblioteca sin él), dentro del error con que la cola del shell termina una petición, registrada con el contexto de la cola
        // después de que la sesión se cerrara: ningún trozo del secreto sale más que sin él (TrozosSecreto). Antes lo de detrás iba
        // sin tapar (solo se tapaba el texto del servidor) y, sin mensaje del servidor, el error llevaba el de la biblioteca con la
        // ruta y la excepción de la biblioteca dentro (las pruebas de arriba usan lo de detrás vacío, y no lo veían).
        [Theory]
        [InlineData("sftp_ruta")]
        [InlineData("sftp_ruta_sin_mensaje")]
        public void RutaQueNoExiste_ConLaSesionYaCerrada_NoSaleEnElLog(string tipo)
        {
            // Arrange
            const string Secreto = "RutaSrv-Kq7Zx-9Wv";

            // Act
            string linea = RegistrarConLaColaCerrada(tipo, Secreto, Secreto);
            string control = RegistrarConLaColaCerrada(tipo, Secreto, TrozosSecreto.Neutro(Secreto));

            // Assert
            _ = linea.Should().Contain("ErrorSftpException", "precondición: la línea lleva el error de sftp");
            TrozosSecreto.NingunoDeMasQueEnElControl(linea, control, Secreto, "la línea del log");
        }

        // Sin mensaje del servidor, el error de una ruta que no existe ya no lleva dentro la excepción de la biblioteca (con la ruta
        // en su mensaje), y lo que ve el modelo no cambia: el mensaje de la biblioteca, tapado y escapado.
        [Fact]
        public void RutaQueNoExiste_SinMensajeDelServidor_SinLaDeDentroYElMismoError()
        {
            // Arrange
            const string Secreto = "RutaV2-Kq7Zx-9Wv";
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            SftpPathNotFoundException original = new(null, $"/srv/{Secreto}/x");
            try
            {
                // Act
                ErrorSftpException error = TextoServidorSshNet.ErrorSftp(original, TipoErrorSftpEnum.NoExiste);

                // Assert
                using (new AssertionScope())
                {
                    _ = error.Tipo.Should().Be(TipoErrorSftpEnum.NoExiste);
                    _ = error.InnerException.Should().BeNull("sin la excepción de la biblioteca dentro");
                    _ = HerramientasSsh.EscaparMensajeExcepcion(error, sesion).Should().Be(HerramientasSsh.EscaparTextoServidor(FiltroTapado.TaparCon(original.Message, sesion)), "el error que ve el modelo no cambia").And.Contain("[native_ssh: secreto oculto]");
                }
            }
            finally
            {
                sesion.Liberar();
            }
        }

        // Las tres partes del mensaje de un fallo con texto libre del servidor se tapan (lo de delante y lo de detrás pueden llevar lo
        // que dio el servidor, como la ruta de sftp); solo el texto del servidor se acota. Antes solo se tapaba el texto.
        [Fact]
        public void Componer_TapaLasTresPartes()
        {
            // Arrange
            const string Secreto = "TresPartes-Kq7Zx-9Wv";
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            ContextoTapado? anterior = ContextoTapado.Actual;
            ContextoTapado.Actual = ContextoTapado.DeLaCola(sesion);
            try
            {
                // Act
                string mensaje = MensajeTextoLibre.Componer($"delante {Secreto}: ", $"texto {Secreto}", $" detrás {Secreto}.");

                // Assert
                _ = mensaje.Should().Be("delante [native_ssh: secreto oculto]: texto [native_ssh: secreto oculto] detrás [native_ssh: secreto oculto].");
            }
            finally
            {
                ContextoTapado.Actual = anterior;
                sesion.Liberar();
            }
        }

        // La línea del log del error de la cola con la ruta de 'tipo' que lleva 'enLaRuta', con la sesión (que conoce 'secreto') ya
        // cerrada y el contexto de la cola.
        private static string RegistrarConLaColaCerrada(string tipo, string secreto, string enLaRuta)
        {
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(secreto));
            Exception error = new NativeSshException("No se pudo abrir el archivo remoto: [native_ssh: secreto oculto]", LogTextoRecomponibleTests.Excepcion(tipo, enLaRuta));
            ContextoTapado? anterior = ContextoTapado.Actual;
            ContextoTapado.Actual = ContextoTapado.DeLaCola(sesion);
            try
            {
                sesion.Liberar();
                return Registrar(error);
            }
            finally
            {
                ContextoTapado.Actual = anterior;
            }
        }

        // Lo que escribe el proveedor de logs con 'error' (lo que recibe la consola).
        private static string Registrar(Exception error)
        {
            using Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            proveedor.CreateLogger("NativeSsh.Sesion").Log(LogLevel.Warning, new EventId(1), "Fallo de prueba", error, static (texto, _) => texto);
            _ = captura.Lineas.Should().ContainSingle();
            return captura.Lineas[0];
        }

        // La excepción que lanza el adaptador con 'texto' del servidor: la desconexión, o el estado de sftp (como TextoServidorSshNet).
        private static Exception DelAdaptador(string tipo, string texto) => tipo == "desconexion"
            ? new ConexionCerradaPorElServidorException(texto, DisconnectReason.ByApplication)
            : new ErrorSftpException(TipoErrorSftpEnum.Otro, string.Empty, texto, string.Empty);
    }
}
