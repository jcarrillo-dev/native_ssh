using System.Linq;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;
using static NativeSsh.Test.Utilidades.FiltroPrueba;

namespace NativeSsh.Test.Transporte
{
    // Ninguna respuesta enseña la marca de un secreto tapado sin el aviso, y el aviso sale una vez por respuesta: lo decide la
    // frontera (FiltroTapado) sobre la respuesta que sale, mirando si algún bloque de texto o el mensaje de error lleva la
    // marca, venga de donde venga (tapada al salir, guardada ya tapada o escrita tal cual). En las respuestas de dos bloques
    // (HerramientasSsh.DosBloques) va en el aviso del control, su primera línea; si el tapado deja el control sin poder
    // leerse, en un bloque aparte, al final.
    public sealed class AvisoDeLaMarcaTests
    {
        private static CallToolResult Bloques(params string[] textos) => new() { Content = [.. textos.Select(t => (ContentBlock)new TextContentBlock { Text = t })] };

        private static string Todo(CallToolResult respuesta) => string.Join('\n', respuesta.Content.OfType<TextContentBlock>().Select(b => b.Text));

        private static ResultadoComando Comando(string salida, string? aviso = null) =>
            new("c1", "usuario@servidor", EstadoPeticionEnum.Completado, 0, salida, 0, salida.Length, false, false, 0.25, null, aviso);

        private static string Control(CallToolResult respuesta) => ((TextContentBlock)respuesta.Content[0]).Text;

        [Fact]
        public async Task BloqueConLaMarca_LlevaElAvisoUnaVezEnUnBloqueAlFinal()
        {
            // Act
            CallToolResult respuesta = await PorElFiltro(() => Task.FromResult(Bloques($"valor: {Marca}", "otro bloque")));

            // Assert
            _ = respuesta.Content.Should().HaveCount(3);
            _ = Todo(respuesta).Should().StartWith($"valor: {Marca}\notro bloque\n");
            _ = ((TextContentBlock)respuesta.Content[2]).Text.Should().Be($"[{AvisoMarca}]");
            _ = Veces(Todo(respuesta), AvisoMarca).Should().Be(1);
        }

        [Fact]
        public async Task BloquesSinLaMarca_SalenIgual()
        {
            // Act
            CallToolResult respuesta = await PorElFiltro(() => Task.FromResult(Bloques("uno", "dos [native_ssh: secreto", "tres")));

            // Assert
            _ = Todo(respuesta).Should().Be("uno\ndos [native_ssh: secreto\ntres");
        }

        [Fact]
        public async Task ErrorConLaMarca_ElMensajeLlevaElAvisoUnaVez()
        {
            // Act
            Exception? error = await Record.ExceptionAsync(() => PorElFiltro(() => throw new NativeSshException($"No se pudo: {Marca} fin.")));

            // Assert
            string mensaje = error.Should().BeOfType<NativeSshException>().Which.Message;
            _ = mensaje.Should().Be($"No se pudo: {Marca} fin. {AvisoMarca}");
        }

        [Fact]
        public async Task ErrorSinLaMarca_SaleIgual()
        {
            // Act
            Exception? error = await Record.ExceptionAsync(() => PorElFiltro(() => throw new NativeSshException("Sin la marca.")));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be("Sin la marca.");
        }

        [Fact]
        public async Task DosBloquesConLaMarcaEnLaSalida_ElAvisoVaEnElControl()
        {
            // Act
            CallToolResult respuesta = await PorElFiltro(() => Task.FromResult(HerramientasSsh.DosBloques(Comando($"clave={Marca}\n", "Aviso previo."))));

            // Assert: sigue siendo de dos bloques (Decodificar lo exige) y el control es su primera línea.
            ResultadoComando comando = ResultadoDosBloques.Decodificar(respuesta);
            _ = comando.Salida.Should().Be($"clave={Marca}\n");
            _ = comando.Aviso.Should().Be($"Aviso previo. {AvisoMarca}");
            _ = Veces(Todo(respuesta), AvisoMarca).Should().Be(1);
        }

        [Fact]
        public async Task DosBloquesSinAvisoPrevio_ElAvisoDelControlEsElDeLaMarca()
        {
            // Act
            ResultadoComando comando = ResultadoDosBloques.Decodificar(await PorElFiltro(() => Task.FromResult(HerramientasSsh.DosBloques(Comando(Marca)))));

            // Assert
            _ = comando.Aviso.Should().Be(AvisoMarca);
        }

        [Fact]
        public async Task DosBloquesConLaMarcaEnElControlYEnLaSalida_UnSoloAviso()
        {
            // Act
            CallToolResult respuesta = await PorElFiltro(() => Task.FromResult(HerramientasSsh.DosBloques(Comando($"a {Marca} b {Marca}", $"El directorio /srv/{Marca} ya no existe."))));

            // Assert
            ResultadoComando comando = ResultadoDosBloques.Decodificar(respuesta);
            _ = comando.Aviso.Should().Be($"El directorio /srv/{Marca} ya no existe. {AvisoMarca}");
            _ = Veces(Todo(respuesta), AvisoMarca).Should().Be(1);
        }

        [Fact]
        public async Task DosBloquesSinLaMarca_SalenIgual()
        {
            // Arrange
            CallToolResult original = HerramientasSsh.DosBloques(Comando("nada\n", "Aviso previo."));
            string control = Control(original);

            // Act
            CallToolResult respuesta = await PorElFiltro(() => Task.FromResult(original));

            // Assert
            _ = respuesta.Content.Should().HaveCount(2);
            _ = Control(respuesta).Should().Be(control);
        }

        [Fact]
        public async Task SecretoTapadoAlSalir_LaRespuestaLlevaLaMarcaYElAviso()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar("Fr0nt3r4-Secreto-77"u8);

            // Act
            CallToolResult respuesta = await PorElFiltro(() =>
            {
                ContextoTapado.Anotar(secretos);
                return Task.FromResult(Bloques("dato Fr0nt3r4-Secreto-77 fin"));
            });

            // Assert
            _ = Todo(respuesta).Should().NotContain("Fr0nt3r4").And.StartWith($"dato {Marca} fin\n");
            _ = Veces(Todo(respuesta), AvisoMarca).Should().Be(1);
        }

        // Un secreto con la forma del JSON del control (aquí, su principio) deja el control tapado sin poder leerse: el aviso no
        // se puede poner dentro y va en un bloque aparte, una vez.
        [Fact]
        public async Task DosBloquesConElControlRotoPorElTapado_ElAvisoVaAparteUnaVez()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar("{\"id\":\""u8);

            // Act
            CallToolResult respuesta = await PorElFiltro(() =>
            {
                ContextoTapado.Anotar(secretos);
                return Task.FromResult(HerramientasSsh.DosBloques(Comando("salida\n")));
            });

            // Assert
            _ = respuesta.Content.Should().HaveCount(3);
            _ = Control(respuesta).Should().StartWith(Marca);
            _ = ((TextContentBlock)respuesta.Content[2]).Text.Should().Be($"[{AvisoMarca}]");
            _ = Veces(Todo(respuesta), AvisoMarca).Should().Be(1);
        }
    }
}
