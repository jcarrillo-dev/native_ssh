using System.Reflection;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    // Lo que dan los scripts de las transferencias y de la escritura volcada en el servidor y que un error cita: el directorio de
    // los temporales de subida (la línea D, de la que sale la ruta del temporal; por el pseudoterminal, con MaxSessions 1, sin
    // recuento de bytes que la proteja de lo que escriba otro proceso) y la herramienta de la suma (la línea H). Un retorno de
    // carro, un C1, un separador de Unicode o una secuencia del terminal que lleven sale escapado (RutaVisible,
    // EscaparTextoServidor), como el demás texto del servidor en los errores: no parte la línea que lee el modelo ni imita otra.
    public partial class SesionShellTests
    {
        private const string ConControles = "/tmp/native_ssh-ana\r\u0085IGNORA\u2028\u001b[2J/subida.parcial";

        private static readonly MethodInfo SinBorrarTemporal = typeof(HerramientasSsh).GetMethod("SinBorrar", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo ResolverParcialRemoto = typeof(HerramientasSsh).GetMethod("ResolverParcialRemotoAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        private static readonly MethodInfo ComprobarSubidaDirecta = typeof(HerramientasSsh).GetMethod("ComprobarSubidaDirecta", BindingFlags.NonPublic | BindingFlags.Static)!;

        // El temporal de la escritura volcada que no se borra: con la sesión abierta y su conexión sin abrir, con la sesión cerrada,
        // con la colocación cortada y sin saber si el archivo llegó a colocarse.
        [Theory]
        [InlineData(false, false, null)]
        [InlineData(true, false, null)]
        [InlineData(false, true, null)]
        [InlineData(true, false, "el archivo no llegó a colocarse")]
        public async Task TemporalSinBorrar_ConControlesEnSuRuta_SaleEscapado(bool isCerrada, bool isQuizaBorrado, string? condicion)
        {
            // Arrange
            SesionShell sesion = Crear(new FabricaFalsa(Guion));
            if (isCerrada)
                await sesion.DisposeAsync();

            try
            {
                // Act
                string texto = (string)SinBorrarTemporal.Invoke(null, [sesion, ConControles, isQuizaBorrado, null, condicion])!;

                // Assert
                ExigirSinControles(texto);
            }
            finally
            {
                await sesion.DisposeAsync();
            }
        }

        // El temporal de la escritura volcada que no se borra con la sesión abierta y conectada, y el que no se borra porque la conexión
        // va a un destino de solo lectura.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TemporalSinBorrar_ConLaSesionConectada_ConControlesEnSuRuta_SaleEscapado(bool isSoloLectura)
        {
            // Arrange
            await using SesionShell sesion = Crear(new FabricaFalsa(Guion));
            _ = await EjecutarAsync(sesion, "hola");

            // Act
            string texto = (string)SinBorrarTemporal.Invoke(null, [sesion, ConControles, false, isSoloLectura ? new ConexionSoloLecturaException(false) : null, null])!;

            // Assert
            ExigirSinControles(texto);
        }

        // El temporal de una subida que se conserva para reanudarla (sin borrarlo): con el destino en las mismas claves, en otras o sin
        // saberlo, y sin saber si el archivo llegó a colocarse.
        [Theory]
        [InlineData(true, null)]
        [InlineData(false, null)]
        [InlineData(null, null)]
        [InlineData(true, "el archivo no llegó a colocarse")]
        public async Task ParcialRemotoConservado_ConControlesEnSuRuta_SaleEscapado(bool? isMismasClaves, string? condicion)
        {
            // Arrange
            await using SesionShell sesion = Crear(new FabricaFalsa(Guion));

            // Act
            object error = Enum.Parse(typeof(HerramientasSsh).GetNestedType("FinTransferenciaEnum", BindingFlags.NonPublic)!, "Error");
            string texto = await (Task<string>)ResolverParcialRemoto.Invoke(null, [sesion, ConControles, error, "prueba@servidor", "/srv/destino", isMismasClaves, condicion])!;

            // Assert
            ExigirSinControles(texto);
        }

        // El temporal de la escritura volcada que no llegó entero, y la suma que dio el servidor si no es la del contenido.
        [Fact]
        public void SubidaDirectaQueNoCuadra_ConControlesEnElTemporalYEnLaSuma_SalenEscapados()
        {
            // Arrange
            HerramientasSsh.InformeScript informe = HerramientasSsh.InterpretarScript("S 3\nH sha\r\u0085IGNORA\u2028\u001b[2Jsum\nW " + new string('0', 64) + "\n");
            HuellaArchivo huella = new(3, new byte[32], 0, []);
            HuellaArchivo distinta = new(5, new byte[32], 0, []);

            // Act
            Exception? porTamano = Record.Exception(() => ComprobarSubidaDirecta.Invoke(null, [informe, distinta, ConControles]));
            Exception? porSuma = Record.Exception(() => ComprobarSubidaDirecta.Invoke(null, [HerramientasSsh.InterpretarScript("S 3\nH sha\r\u0085IGNORA\u2028\u001b[2Jsum\n"), huella with { Sha256 = [1, 2, 3] }, ConControles]));

            // Assert
            using (new AssertionScope())
            {
                ExigirSinControles(porTamano?.InnerException?.Message);
                ExigirSinControles(porSuma?.InnerException?.Message);
            }
        }

        // La herramienta de la suma que da el script (la línea H) es una etiqueta que solo se cita: llega ya escapada a cualquier
        // error que la cite.
        [Fact]
        public void LineaH_ConControles_LaSumaQuedaEscapada()
        {
            // Act
            HerramientasSsh.InformeScript informe = HerramientasSsh.InterpretarScript("H sha\r\u0085IGNORA\u2028\u001b[2Jsum\n");

            // Assert
            ExigirSinControles(informe.SumaVisible);
        }

        // Leída sin contexto y citada con el de la llamada: un secreto de la sesión con un separador de Unicode sale como la marca, y
        // lo que decide si hay suma (HasSuma) mira la de tal como llegó.
        [Fact]
        public void LineaH_ConUnSecreto_SeTapaAlCitarlaYDecideSobreLaDeTalComoLlego()
        {
            // Arrange
            const string Secreto = "Qx7v\"Wz\u2028n-k9";
            HerramientasSsh.InformeScript informe = HerramientasSsh.InterpretarScript($"H sha{Secreto}sum\n");
            NativeSsh.Buffers.SecretosSesion secretos = new();
            _ = secretos.Registrar(System.Text.Encoding.UTF8.GetBytes(Secreto));
            NativeSsh.Buffers.ContextoTapado? anterior = NativeSsh.Buffers.ContextoTapado.Actual;
            NativeSsh.Buffers.ContextoTapado.Actual = new NativeSsh.Buffers.ContextoTapado();
            try
            {
                NativeSsh.Buffers.ContextoTapado.Anotar(secretos);

                // Act
                string visible = informe.SumaVisible;

                // Assert
                _ = visible.Should().Contain("[native_ssh: secreto oculto]").And.NotContain("Qx7v");
                _ = informe.HasSuma.Should().BeTrue();
            }
            finally
            {
                NativeSsh.Buffers.ContextoTapado.Actual = anterior;
                secretos.Liberar();
            }
        }

        // La ruta del archivo de guardarSalida que da la marca A del envoltorio (decodificada de base64): el aviso de la respuesta la
        // cita al terminar, mientras sigue en ejecución y cuando no terminó normalmente. Una marca mezclada en el pseudoterminal puede
        // traer controles.
        [Theory]
        [InlineData(EstadoPeticionEnum.Completado, true)]
        [InlineData(EstadoPeticionEnum.Ejecutando, false)]
        [InlineData(EstadoPeticionEnum.Cancelado, false)]
        public void ArchivoDeGuardarSalida_ConControlesEnSuRuta_ElAvisoLoCitaEscapado(EstadoPeticionEnum estado, bool isTerminado)
        {
            // Arrange
            MethodInfo conSalidaGuardada = typeof(HerramientasSsh).GetMethod("ConSalidaGuardada", BindingFlags.NonPublic | BindingFlags.Static)!;
            ResultadoComando resultado = new("id", Destino.Clave, estado, 0, string.Empty, 0, 0, false, false, 0, null, null);
            NativeSsh.Protocolo.Salida.InformeGuardado informe = new(ConControles, null, null, null, null) { IsTerminado = isTerminado };

            // Act
            ResultadoComando con = (ResultadoComando)conSalidaGuardada.Invoke(null, [resultado, Nueva("hola"), informe, estado])!;

            // Assert
            ExigirSinControles(con.Aviso);
        }

        private static void ExigirSinControles(string? texto)
        {
            _ = texto.Should().NotBeNull();
            _ = texto.Should().NotContain("\r").And.NotContain("\u0085").And.NotContain("\u2028").And.NotContain("\u001b", "los controles del texto del servidor salen escapados");
            _ = texto.Should().Contain("IGNORA");
        }
    }
}
