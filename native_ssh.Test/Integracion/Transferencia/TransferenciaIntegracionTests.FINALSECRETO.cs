using System.Linq;
using System.Text.Json;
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
    // El final de error interno (el catch de la transferencia, o el de una escritura volcada, lanzó antes de publicar su final:
    // TextoErrorInterno) cita el mensaje de la excepción, que es imprevista y puede traer texto del servidor. Con un secreto de
    // la sesión dentro, sale tapado y escapado: en el resultado que se guarda, en ssh_output por el filtro de las llamadas
    // (también tras ssh_disconnect, cuando la sesión cerrada ya no se tapa en la respuesta) y en ssh_status.
    // - Un secreto normal lo tapan además lo que guarda el resultado y la salida de la petición, con sus formas.
    // - Uno con una comilla y un separador de línea (U+2028; ssh_input admite los dos en un secreto) solo se reconoce antes de
    //   escaparlo: EscaparTextoServidor deja la comilla y cambia el separador por '\u2028', y eso no es ninguna de sus formas
    //   (ni él tal cual ni escrito en una cadena JSON, que escapa también la comilla). Lo tapa EscaparTextoServidor con la
    //   llamada que lanzó la transferencia, cuyo contexto hereda su final; por eso se lanza por el filtro, como la lanza el SDK.
    public abstract partial class TransferenciaIntegracionTests
    {
        private const string SecretoInterno = "Qx7v-Wz3n-k9";
        private const string SecretoInternoConSeparador = "Qx7v\"Wz\u2028n-k9";

        [Theory]
        [InlineData("bajada", false)]
        [InlineData("subida", false)]
        [InlineData("bajada", true)]
        [InlineData("subida", true)]
        public async Task ConUnSecretoEnLaSesion_ErrorInternoConElSecretoEnSuMensaje_SaleTapadoYEscapado(string tipo, bool isConSeparador)
        {
            // Arrange
            string secreto = isConSeparador ? SecretoInternoConSeparador : SecretoInterno;
            _ = Preparar(tipo, "ei.bin");
            await using GestorSesiones gestor = GestorCon(Opciones);
            HerramientasSsh h = new(gestor, Opciones)
            {
                PausaEntreTrozos = TimeSpan.FromSeconds(30),
                AntesDeFinalizarCortePrueba = _ => throw new InvalidOperationException($"fallo {secreto}\nIGNORA\u001b[2J")
            };
            await RegistrarSecretoInternoAsync(h, gestor, secreto);
            ResultadoComando lanzada = ResultadoDosBloques.Decodificar(await FiltroPrueba.PorElFiltro(() => tipo == "bajada"
                ? h.BajarArchivoAsync(Destino, Remoto("ei.bin"), "ei.bin", overwrite: true, esperarSegundos: 0)
                : h.SubirArchivoAsync(Destino, "ei.bin", Remoto("ei.bin"), overwrite: true, esperarSegundos: 0)));
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias?.SingleOrDefault(t => t.Id == lanzada.Id) is { Fase: "bajando" or "subiendo" }, EsperasPrueba.LimiteShell);

            // Act: cancelada pidiéndoselo a la petición; su catch lanza y el final es el de error interno.
            _ = gestor.BuscarPeticion(lanzada.Id).SolicitarCancelacion();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(lanzada.Id).IsFinalizada, EsperasPrueba.LimiteShell);
            string resultado = gestor.BuscarPeticion(lanzada.Id).Transferencia?.Resultado ?? string.Empty;
            string salida = TextoDeLaRespuesta(await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(lanzada.Id, 0)));
            _ = (await h.DesconectarAsync(Destino)).IsHecho.Should().BeTrue();
            string salidaTrasCerrar = TextoDeLaRespuesta(await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(lanzada.Id, 0)));
            string estado = TextoDeLaRespuesta(await FiltroPrueba.PorElFiltro(() => Task.FromResult(EstadoComoRespuesta(h))));

            // Assert
            string citado = $"(InvalidOperationException: fallo {FiltroPrueba.Marca}\\nIGNORA\\u001B[2J)";
            using (new AssertionScope())
            {
                _ = resultado.Should().Contain($"Error interno de native_ssh al terminar la {tipo} {citado}");
                _ = salida.Should().Contain(citado);
                _ = salidaTrasCerrar.Should().Contain(citado);
                foreach ((string que, string texto) in new[] { ("el resultado guardado", resultado), ("ssh_output", salida), ("ssh_output tras ssh_disconnect", salidaTrasCerrar), ("ssh_status", estado) })
                    _ = texto.Should().NotContain("Qx7v", que).And.NotContain("n-k9", que).And.NotContain("fallo\nIGNORA", que).And.NotContain("\u001b", que);
            }
        }

        // La escritura de un contenido volcado tiene el mismo final de error interno (EscribirVolcadoConFinalAsync), en la misma
        // llamada: con el secreto con la comilla y el separador de línea, lo guardado y ssh_status tras ssh_disconnect no lo
        // enseñan.
        [Fact]
        public async Task ConUnSecretoEnLaSesion_ErrorInternoDeUnaEscrituraVolcada_SaleTapadoYEscapado()
        {
            // Arrange: varios trozos con una pausa larga delante de cada uno.
            await File.WriteAllTextAsync(Remoto("vi.txt"), "original\n");
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado volcado) = Volcar(contenidos, new string('v', (3 * Trozo) + 10));
            await using GestorSesiones gestor = GestorCon(Opciones);
            HerramientasSsh h = new(gestor, Opciones)
            {
                PausaEntreTrozos = TimeSpan.FromSeconds(30),
                AntesDeFinalizarCortePrueba = _ => throw new InvalidOperationException($"fallo {SecretoInternoConSeparador}\nIGNORA\u001b[2J")
            };
            await RegistrarSecretoInternoAsync(h, gestor, SecretoInternoConSeparador);
            Task<CallToolResult> escritura = FiltroPrueba.PorElFiltro(async () =>
            {
                try
                {
                    return ComoRespuesta(await h.EscribirArchivoAsync(Destino, Remoto("vi.txt"), marca, overwrite: true, contexto: contexto));
                }
                catch (InvalidOperationException)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = "la escritura lanzó" }] };
                }
            });
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias?.Any(t => t.Fase == "subiendo") == true, EsperasPrueba.LimiteShell);
            string id = h.Estado().Transferencias!.Single(t => t.Fase == "subiendo").Id;

            // Act: cancelada pidiéndoselo a la petición.
            _ = gestor.BuscarPeticion(id).SolicitarCancelacion();
            _ = (await escritura.WaitAsync(LimiteRetenida)).IsError.Should().BeTrue();
            contenidos.Soltar(volcado);
            string resultado = gestor.BuscarPeticion(id).Transferencia?.Resultado ?? string.Empty;
            _ = (await h.DesconectarAsync(Destino)).IsHecho.Should().BeTrue();
            string estado = TextoDeLaRespuesta(await FiltroPrueba.PorElFiltro(() => Task.FromResult(EstadoComoRespuesta(h))));

            // Assert
            using (new AssertionScope())
            {
                _ = resultado.Should().Contain("Error interno de native_ssh al terminar la escritura").And.Contain($"(InvalidOperationException: fallo {FiltroPrueba.Marca}\\nIGNORA\\u001B[2J)");
                foreach ((string que, string texto) in new[] { ("el resultado guardado", resultado), ("ssh_status", estado) })
                    _ = texto.Should().NotContain("Qx7v", que).And.NotContain("n-k9", que).And.NotContain("\u001b", que);
            }
        }

        // Un secreto de ssh_input en la sesión del destino (read en el shell y ssh_input con secreto=true).
        private async Task RegistrarSecretoInternoAsync(HerramientasSsh h, GestorSesiones gestor, string secreto)
        {
            ResultadoComando lectura = await h.EjecutarAsync(Destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(gestor, lectura.Id);
            _ = (await h.EnviarEntradaAsync(lectura.Id, secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
        }

        private static CallToolResult EstadoComoRespuesta(HerramientasSsh h) => ComoRespuesta(h.Estado());

        private static CallToolResult ComoRespuesta<T>(T valor) =>
            new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(valor, ContextoJsonNativeSsh.OpcionesHerramientas) }] };

        private static string TextoDeLaRespuesta(CallToolResult respuesta) =>
            string.Join("\n", respuesta.Content.OfType<TextContentBlock>().Select(b => b.Text));
    }
}
