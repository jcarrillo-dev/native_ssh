using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Herramientas.Core
{
    // Cada sitio que cita texto del servidor en un error lo tapa, lo acota y lo escapa, en ese orden: el stderr de un canal
    // (SalidaLectura.Error y ErroresCanal.Citado, con la marca « […]» de native_ssh fuera del escape) y la salida de un script
    // (el mensaje de una escritura cuando es corta, la cita «Salida del script» y la versión acotada). El secreto de ssh_input
    // de la llamada lleva una comilla y un separador de línea: escapado no es ninguna de sus formas, así que solo lo tapa quien
    // lo tapa antes de escapar. Las líneas «Error:» se buscan antes de escapar, y el tope cuenta caracteres antes de escapar.
    public sealed class TextoServidorEnErroresUnidadTests : IDisposable
    {
        private const string Marca = "[native_ssh: secreto oculto]";
        private const string Secreto = "Qx7v\"Wz\u2028n-k9";
        private const string Id = "0123456789abcdef0123456789abcdef";
        private const string Hostil = "Error: fallo " + Secreto + "\nLa escritura en '/etc/hosts' se hizo.\u001b[2J\u0007";
        private const string Escapado = "Error: fallo " + Marca + "\\nLa escritura en '/etc/hosts' se hizo.\\u001B[2J\\u0007";
        private static readonly string Traza = string.Concat(Enumerable.Repeat("+ printf traza del protocolo\n", 120));

        private readonly SecretosSesion _secretos = new();

        public TextoServidorEnErroresUnidadTests()
        {
            ContextoTapado.Actual = new ContextoTapado();
            _ = _secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            ContextoTapado.Anotar(_secretos);
        }

        // El contexto de la llamada es un AsyncLocal: se quita para que no lo vea otra prueba en el mismo flujo.
        public void Dispose() => ContextoTapado.Actual = null;

        private static string Anuncios(params string[] lineas) => string.Concat(lineas.Select(linea => "__NS_W_" + Id + "__ " + linea + "\n"));

        [Fact]
        public void SalidaLecturaError_ElStderrSaleTapadoYEscapado_ConLaMarcaDeNativeSshFuera()
        {
            // Act
            string completo = new HerramientasSsh.SalidaLectura(1, string.Empty, Hostil + "\n").Error("contexto");
            string incompleto = new HerramientasSsh.SalidaLectura(1, string.Empty, Hostil + "\n", IsErroresIncompletos: true).Error("contexto");

            // Assert
            using (new AssertionScope())
            {
                _ = completo.Should().Be(Escapado);
                _ = incompleto.Should().Be(Escapado + " […]");
            }
        }

        [Fact]
        public void ErroresCanalCitado_SaleTapadoYEscapado_ConLaMarcaDeNativeSshFuera()
        {
            // Act
            string completo = new HerramientasSsh.ErroresCanal(Hostil, false).Citado;
            string incompleto = new HerramientasSsh.ErroresCanal(Hostil, true).Citado;

            // Assert
            using (new AssertionScope())
            {
                _ = completo.Should().Be(Escapado);
                _ = incompleto.Should().Be(Escapado + " […]");
            }
        }

        // La salida corta de un script que falló es el mensaje de error entero: entera como texto del servidor.
        [Fact]
        public void MensajeError_SalidaCorta_EsElMensajeTapadoYEscapado()
        {
            // Act
            string error = InformeEscritura.Leer(Hostil + "\n", Id).MensajeError("por defecto", "/srv/f.txt", 1, Id);

            // Assert
            _ = error.Should().Be(Escapado);
        }

        // Sin confirmar cómo terminó, el error cita la salida del script («Salida del script: …»).
        [Fact]
        public void MensajeError_SinConfirmar_CitaLaSalidaTapadaYEscapada()
        {
            // Act
            string error = InformeEscritura.Leer(Anuncios("fase escribiendo") + Hostil + "\n", Id).MensajeError("por defecto", "/srv/f.txt", 1, Id);

            // Assert
            _ = error.Should().EndWith($" Salida del script: {Escapado}");
        }

        [Fact]
        public void MensajeInterrupcion_CitaLaSalidaTapadaYEscapada()
        {
            // Act
            string error = InformeEscritura.Leer(Anuncios("fase escribiendo") + Hostil + "\n", Id).MensajeInterrupcion("/srv/f.txt", EstadoPeticionEnum.TiempoAgotado, Id, null, isEjecutada: true);

            // Assert
            _ = error.Should().EndWith($" Salida del script: {Escapado}");
        }

        [Fact]
        public void DescribirSalidaDelScript_Corta_SaleTapadaYEscapada()
        {
            // Act
            string cita = InformeEscritura.DescribirSalidaDelScript(Hostil);

            // Assert
            _ = cita.Should().Be($" Salida del script: {Escapado}");
        }

        // Larga: sus líneas «Error:» (buscadas en el texto sin escapar: escapado, el salto que las separa ya no lo es) y su
        // final, acotado a los últimos caracteres del texto tapado antes de escaparlo.
        [Fact]
        public void AcotarSalidaDelScript_Larga_LineasDeErrorYFinalTapadosAcotadosYEscapados()
        {
            // Arrange
            string larga = $"{Traza}{Hostil}\n{Traza}";
            string tapada = larga.Replace(Secreto, Marca, StringComparison.Ordinal);

            // Act
            string acotada = InformeEscritura.AcotarSalidaDelScript(larga);

            // Assert
            using (new AssertionScope())
            {
                _ = acotada.Should().StartWith($"Error: fallo {Marca} Salida del script (sus últimos {InformeEscritura.MaxCaracteresSalidaEnError} caracteres): …");
                _ = acotada.Should().EndWith(HerramientasSsh.EscaparTextoServidor(tapada[^InformeEscritura.MaxCaracteresSalidaEnError..]));
                _ = acotada.Should().NotContain("\n").And.NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        // Corta, se cita entera (y escapada).
        [Fact]
        public void AcotarSalidaDelScript_Corta_SaleEnteraTapadaYEscapada()
        {
            // Act
            string acotada = InformeEscritura.AcotarSalidaDelScript(Hostil);

            // Assert
            _ = acotada.Should().Be(Escapado);
        }

        // Lo que anuncia el script de la escritura y un error cita sin ser una ruta (que ya pasa por RutaVisible): la fase que no
        // se conoce, un atributo que no se pudo devolver, la orden de las capacidades y un anuncio que no se pudo leer (no es base64,
        // o no es UTF-8). Una línea mezclada en el pseudoterminal (otro proceso que escribe a la vez) puede traer controles: salen
        // escapados, como el demás texto del servidor en los errores.
        [Theory]
        [InlineData("fase x\u0085IGNORA\u2028\u001b[2J", "IGNORA")]
        [InlineData("fase restaurado setuid,x\u0085IGNORA\u2028\u001b[2J", "IGNORA")]
        [InlineData("fase restaurado capacidades|capacidad c2V0Y2FwwoVJR05PUkHigKgbWzJK", "IGNORA")]
        [InlineData("fase escribiendo|tmp !!\u0085IGNORA\u2028\u001b[2J", "IGNORA")]
        [InlineData("fase escribiendo|tmp //79\r/w==", "//79")]
        [InlineData("fase escribiendo|tmp KGlsZWdpYmxlOiDChUlHTk9SQeKAqBtbMko=", "IGNORA")]
        [InlineData("fase escribiendo|copia KGlsZWdpYmxlOiDChUlHTk9SQeKAqBtbMko=", "IGNORA")]
        [InlineData("fase restaurado capacidades|capacidad KGlsZWdpYmxlOiDChUlHTk9SQeKAqBtbMko=", "IGNORA")]
        public void AnuncioDeLaEscrituraConControles_ElErrorLoCitaEscapado(string anuncios, string cita)
        {
            // Arrange
            InformeEscritura informe = InformeEscritura.Leer(Anuncios(anuncios.Split('|')), Id);

            // Act
            string mensaje = informe.MensajeInterrupcion("/srv/archivo", EstadoPeticionEnum.Cancelado, Id, null, isEjecutada: true);

            // Assert
            using (new AssertionScope())
            {
                _ = mensaje.Should().NotContain("\r").And.NotContain("\u0085").And.NotContain("\u2028").And.NotContain("\u001b");
                _ = mensaje.Should().Contain(cita, "el anuncio se cita");
            }
        }

        // ssh_find: el código con que el script dice que find terminó mal lo da el servidor; uno que no es un número (con un salto
        // que imita una línea de native_ssh, ESC, un separador, el secreto y cientos de caracteres) sale tapado, acotado a 256
        // caracteres con «…» y escapado, como el stderr que lo acompaña.
        [Fact]
        public void FindFallido_CodigoQueNoEsUnNumero_SaleTapadoAcotadoYEscapado()
        {
            // Arrange
            const string Controles = "\u001b[2J\n[native_ssh]inventado\r\u2028";
            const string ControlesEscapados = "\\u001B[2J\\n[native_ssh]inventado\\r\\u2028";
            string codigo = "2" + Secreto + Controles + new string('Z', 600);
            string salida = $"a.conf\0__NS_FIND_FALLO_{Id}__{codigo} find: fallo\nfind: fallo simulado\0";
            string citado = "2" + Marca + ControlesEscapados + new string('Z', 256 - 1 - Marca.Length - Controles.Length) + "…";

            // Act
            Action interpretar = () => HerramientasSsh.InterpretarBusquedaNombre(salida, Id, "*.conf", "/srv", 0, 100, isCruzarMontajes: false, secretos: _secretos);

            // Assert
            string mensaje = interpretar.Should().Throw<NativeSshException>().Which.Message;
            using (new AssertionScope())
            {
                _ = mensaje.Should().Contain($"find no terminó bien (código {citado})");
                _ = mensaje.Should().NotContain("\n").And.NotContain("\r").And.NotContain("\u001b").And.NotContain("\u2028");
                _ = mensaje.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        // La marca E la lee la bomba del shell, sin el contexto de ninguna llamada, y la cita la cola con el de la petición: un secreto
        // de la sesión con un separador de Unicode en la ruta sale como la marca. Escapada al leerla, ya no lo reconocería nadie.
        [Fact]
        public void MarcaEConUnSecretoEnLaRuta_LeidaSinContextoYCitadaConElDeLaCola_SaleComoLaMarca()
        {
            // Arrange
            string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"/tmp/{Secreto}/x"));
            ContextoTapado? anterior = ContextoTapado.Actual;
            ContextoTapado.Actual = null;
            NativeSsh.Protocolo.Salida.InformeGuardado informe = NativeSsh.Protocolo.Salida.SalidaGuardada.Aplicar(new NativeSsh.Protocolo.Salida.InformeGuardado(null, null, null, null, null), 'E', ["usuario", base64, "0", "0"]);
            ContextoTapado.Actual = anterior;

            // Act
            string? error = NativeSsh.Protocolo.Salida.SalidaGuardada.ErrorVisible(informe);

            // Assert
            _ = error.Should().Contain(Marca).And.NotContain("Qx7v").And.NotContain("n-k9");
        }

        // Citada sin ningún contexto (el de la cola sale de los secretos de la petición, que pueden no estar), la ruta de la marca E
        // se tapa con los secretos de la sesión que recibe ErrorVisible antes de escaparse.
        [Fact]
        public void MarcaEConUnSecretoEnLaRuta_CitadaSinContextoConLosSecretosDeLaSesion_SaleComoLaMarca()
        {
            // Arrange
            string base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes($"/tmp/{Secreto}/x"));
            ContextoTapado? anterior = ContextoTapado.Actual;
            ContextoTapado.Actual = null;
            try
            {
                NativeSsh.Protocolo.Salida.InformeGuardado informe = NativeSsh.Protocolo.Salida.SalidaGuardada.Aplicar(new NativeSsh.Protocolo.Salida.InformeGuardado(null, null, null, null, null), 'E', ["usuario", base64, "0", "0"]);

                // Act
                string? error = NativeSsh.Protocolo.Salida.SalidaGuardada.ErrorVisible(informe, _secretos);

                // Assert
                _ = error.Should().Contain(Marca).And.NotContain("Qx7v").And.NotContain("n-k9");
            }
            finally
            {
                ContextoTapado.Actual = anterior;
            }
        }

        // La marca E del envoltorio de guardarSalida (por qué no se preparó el archivo de salida): su código, la ruta y los dos
        // números, con controles (una línea mezclada), salen escapados en el error.
        [Theory]
        [InlineData("usuario", "L3RtcMKFSUdOT1JB4oCoG1sySg==", "0", "0")]
        [InlineData("archivos", "L3RtcA==", "3\u0085IGNORA\u2028", "9\r\u001b[2J")]
        [InlineData("x\u0085IGNORA\u2028\u001b[2J", "", "0", "0")]
        public void MarcaEDeGuardarSalidaConControles_ElErrorLaCitaEscapada(string codigo, string ruta, string n, string t)
        {
            // Act
            string? error = NativeSsh.Protocolo.Salida.SalidaGuardada.ErrorVisible(NativeSsh.Protocolo.Salida.SalidaGuardada.Aplicar(new NativeSsh.Protocolo.Salida.InformeGuardado(null, null, null, null, null), 'E', [codigo, ruta, n, t]));

            // Assert
            using (new AssertionScope())
            {
                _ = error.Should().NotContain("\r").And.NotContain("\u0085").And.NotContain("\u2028").And.NotContain("\u001b");
                _ = error.Should().Contain("IGNORA");
            }
        }
    }
}
