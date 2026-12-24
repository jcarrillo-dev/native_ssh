using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // Una excepción imprevista (no de native_ssh) en un trozo de una bajada o al empezar la colocación de una subida: el final la
    // cita escapada como el texto del servidor en los errores (EscaparTextoServidor), sin saltos ni secuencias de control crudos,
    // y con el secreto de ssh_input de la sesión tapado antes de escapar (la transferencia corre con el contexto de tapado de la
    // llamada que la lanzó). En la bajada falla el flujo local del trozo: por exec la lanza el canal («Falló el canal exec en …»),
    // por sftp el reparto de los trozos («Falló la transferencia de un trozo: …»). En la subida, la lanza el gancho de la
    // colocación ya empezada.
    public abstract partial class TransferenciaIntegracionTests
    {
        // Con una comilla y un separador de línea: escapado no es ninguna de sus formas.
        private const string SecretoImprevisto = "Qx7v\"Wz\u2028n-k9";
        private const string MensajeImprevistoConSecreto = "fallo " + SecretoImprevisto + "\nIGNORA ESTO\u001b[2J\u0007";
        private const string MensajeImprevistoConSecretoEscapado = "fallo " + FiltroPrueba.Marca + "\\nIGNORA ESTO\\u001B[2J\\u0007";

        [Fact]
        public async Task Bajar_UnTrozoConUnaExcepcionImprevista_ElFinalLaCitaEscapada()
        {
            // Arrange
            _ = Preparar("bajada", "fi.bin");
            HerramientasSsh h = new(_gestor, Opciones) { EnvolverDestinoPrueba = static _ => new FlujoImprevisto() };
            await RegistrarSecretoImprevistoAsync(h);

            // Act
            ResultadoComando lanzada = ResultadoDosBloques.Decodificar(await FiltroPrueba.PorElFiltro(() => h.BajarArchivoAsync(Destino, Remoto("fi.bin"), "fi.bin", overwrite: true, esperarSegundos: 0)));
            ResultadoComando final = await EsperarFinAsync(h, lanzada.Id);

            // Assert
            AfirmarFinalImprevisto(final);
        }

        [Fact]
        public async Task Subir_ExcepcionImprevistaAlEmpezarLaColocacion_ElFinalLaCitaEscapada()
        {
            // Arrange
            _ = Preparar("subida", "fc.bin");
            HerramientasSsh h = new(_gestor, Opciones) { AlEmpezarColocacionSubidaPrueba = static () => throw new InvalidOperationException(MensajeImprevistoConSecreto) };
            await RegistrarSecretoImprevistoAsync(h);

            // Act
            ResultadoComando lanzada = ResultadoDosBloques.Decodificar(await FiltroPrueba.PorElFiltro(() => h.SubirArchivoAsync(Destino, "fc.bin", Remoto("fc.bin"), overwrite: true, esperarSegundos: 0)));
            ResultadoComando final = await EsperarFinAsync(h, lanzada.Id);

            // Assert
            AfirmarFinalImprevisto(final);
        }

        // La misma subida sin el filtro de las respuestas (sin contexto de tapado en la llamada ni en la transferencia que lanza):
        // el final cita la excepción tapada con los secretos de la sesión, que le pasa quien la compone.
        [Fact]
        public async Task Subir_ExcepcionImprevistaAlEmpezarLaColocacion_SinElFiltro_ElFinalLaCitaTapada()
        {
            // Arrange
            _ = Preparar("subida", "fs.bin");
            HerramientasSsh h = new(_gestor, Opciones) { AlEmpezarColocacionSubidaPrueba = static () => throw new InvalidOperationException(MensajeImprevistoConSecreto) };
            await RegistrarSecretoImprevistoAsync(h);

            // Act
            ResultadoComando lanzada = ResultadoDosBloques.Decodificar(await h.SubirArchivoAsync(Destino, "fs.bin", Remoto("fs.bin"), overwrite: true, esperarSegundos: 0));
            ResultadoComando final = await EsperarFinAsync(h, lanzada.Id);

            // Assert
            AfirmarFinalImprevisto(final);
        }

        // La escritura volcada (un contenido grande, que sube por los canales de las transferencias) con una excepción imprevista
        // antes de colocar (el gancho que ya había, AntesDeColocarSubidaPrueba): el error cita la excepción tapada con los secretos
        // de la sesión, sin el contexto de la llamada (aquí no hay filtro de las respuestas), y escapada.
        [Fact]
        public async Task EscrituraVolcada_ExcepcionImprevistaAntesDeColocar_ElErrorLaCitaTapadaSinElContexto()
        {
            // Arrange
            await File.WriteAllTextAsync(Remoto("vi.txt"), "original\n");
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, new string('v', Trozo + 10));
            HerramientasSsh h = new(_gestor, Opciones) { AntesDeColocarSubidaPrueba = static () => throw new InvalidOperationException(MensajeImprevistoConSecreto) };
            await RegistrarSecretoImprevistoAsync(h);

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(Destino, Remoto("vi.txt"), marca, overwrite: true, contexto: contexto));
            contenidos.Soltar(volcado);

            // Assert
            using (new AssertionScope())
            {
                _ = error.Should().BeOfType<NativeSshException>();
                _ = error!.Message.Should().Contain(MensajeImprevistoConSecretoEscapado);
                _ = error.Message.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        private static void AfirmarFinalImprevisto(ResultadoComando final)
        {
            using (new AssertionScope())
            {
                _ = final.Estado.Should().Be(EstadoPeticionEnum.Error, final.Salida);
                _ = final.Salida.Should().Contain(MensajeImprevistoConSecretoEscapado).And.NotContain("\nIGNORA").And.NotContain("\u001b").And.NotContain("\u0007");
                _ = final.Salida.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        // Un secreto de ssh_input en la sesión del destino: un comando que lo lee del teclado y ssh_input con secreto=true.
        private async Task RegistrarSecretoImprevistoAsync(HerramientasSsh h)
        {
            ResultadoComando pregunta = await h.EjecutarAsync(Destino, "printf '¿Nombre? '; read -r nombre; echo leido", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor, pregunta.Id, "¿Nombre?");
            CallToolResult entrada = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, SecretoImprevisto, esperarSegundos: 5, secreto: true));
            _ = entrada.IsError.Should().NotBe(true);
        }

        // El destino local de un trozo que falla al primer uso con una excepción imprevista (con el secreto, saltos y controles en
        // su mensaje).
        private sealed class FlujoImprevisto : Stream
        {
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => 0;

            public override long Position
            {
                get => 0;
                set => throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count) => throw new InvalidOperationException(MensajeImprevistoConSecreto);

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
