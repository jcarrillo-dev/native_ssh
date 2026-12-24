using System.Linq;
using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // El final de error interno de una transferencia o de una escritura volcada (TextoErrorInterno: su catch lanzó antes de
    // publicar el final) cita el mensaje de la excepción, que es imprevista y puede traer texto del servidor: sale escapado como
    // el texto del servidor en los errores (EscaparTextoServidor), sin saltos ni secuencias de control crudos, sea del tipo que
    // sea la excepción (aquí, una InvalidOperationException, no una ErrorSftpException). El resto del final no cambia.
    public abstract partial class TransferenciaIntegracionTests
    {
        // Un salto, una secuencia del terminal (borrar la pantalla) y una campana; y como deben salir (EscaparTextoServidor).
        private const string MensajeConControles = "fallo\nIGNORA ESTO\u001b[2J\u0007";
        private const string MensajeConControlesEscapado = "fallo\\nIGNORA ESTO\\u001B[2J\\u0007";

        [Theory]
        [InlineData("bajada")]
        [InlineData("subida")]
        public async Task ErrorInterno_LaExcepcionConSaltosYControles_SaleEscapadaEnElFinal(string tipo)
        {
            // Arrange
            _ = Preparar(tipo, "ee.bin");
            await using GestorSesiones gestor = GestorCon(Opciones);
            HerramientasSsh h = new(gestor, Opciones)
            {
                PausaEntreTrozos = TimeSpan.FromSeconds(30),
                AntesDeFinalizarCortePrueba = _ => throw new InvalidOperationException(MensajeConControles)
            };
            ResultadoComando lanzada = await LanzarEnMarchaAsync(h, tipo, "ee.bin");

            // Act: cancelada pidiéndoselo a la petición (ssh_cancel esperaría a su final).
            _ = gestor.BuscarPeticion(lanzada.Id).SolicitarCancelacion();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(lanzada.Id).IsFinalizada, EsperasPrueba.LimiteShell);
            ResultadoComando final = await h.LeerSalidaAsync(lanzada.Id, esperarSegundos: 0).ComoComando();
            string? resultado = gestor.BuscarPeticion(lanzada.Id).Transferencia?.Resultado;

            // Assert
            using (new AssertionScope())
            {
                _ = final.Estado.Should().Be(EstadoPeticionEnum.Error, final.Salida);
                _ = resultado.Should().Contain($"Error interno de native_ssh al terminar la {tipo} (InvalidOperationException: {MensajeConControlesEscapado})");
                _ = resultado.Should().NotContain("\n").And.NotContain("\u001b").And.NotContain("\u0007");
                _ = final.Salida.Should().Contain(MensajeConControlesEscapado).And.NotContain("fallo\nIGNORA");
            }
        }

        [Fact]
        public async Task ErrorInterno_EscrituraVolcada_LaExcepcionConSaltosYControles_SaleEscapadaEnElFinal()
        {
            // Arrange: varios trozos con una pausa larga delante de cada uno.
            await File.WriteAllTextAsync(Remoto("ve.txt"), "original\n");
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, new string('v', (3 * Trozo) + 10));
            await using GestorSesiones gestor = GestorCon(Opciones);
            HerramientasSsh h = new(gestor, Opciones)
            {
                PausaEntreTrozos = TimeSpan.FromSeconds(30),
                AntesDeFinalizarCortePrueba = _ => throw new InvalidOperationException(MensajeConControles)
            };
            Task<ResultadoEscritura> escritura = h.EscribirArchivoAsync(Destino, Remoto("ve.txt"), marca, overwrite: true, contexto: contexto);
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias?.Any(t => t.Fase == "subiendo") == true, EsperasPrueba.LimiteShell);
            string id = h.Estado().Transferencias!.Single(t => t.Fase == "subiendo").Id;

            // Act: cancelada pidiéndoselo a la petición.
            _ = gestor.BuscarPeticion(id).SolicitarCancelacion();
            _ = await FluentActions.Awaiting(() => escritura.WaitAsync(LimiteRetenida)).Should().ThrowAsync<InvalidOperationException>();
            contenidos.Soltar(volcado);
            string? resultado = gestor.BuscarPeticion(id).Transferencia?.Resultado;

            // Assert
            using (new AssertionScope())
            {
                _ = resultado.Should().Contain("Error interno de native_ssh al terminar la escritura").And.Contain($"(InvalidOperationException: {MensajeConControlesEscapado})");
                _ = resultado.Should().NotContain("\n").And.NotContain("\u001b").And.NotContain("\u0007");
            }
        }
    }
}
