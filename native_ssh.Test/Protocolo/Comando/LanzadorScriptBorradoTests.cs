using System.Buffers;
using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Protocolo.Comando
{
    // Si ScriptHerramienta.Borrar ya corrió cuando la sesión compone el envío (p. ej. la petición se canceló en otro hilo),
    // EscribirLineasHerramienta solo emite la línea de fin '#<nonce>!' sin líneas '%', '&' ni '=' de ceros, y el lanzador en bash
    // sale con CodigoEnvioHerramientaIncompleto (79) sin ejecutar nada.
    [SupportedOSPlatform("linux")]
    public sealed class LanzadorScriptBorradoTests : IDisposable
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(10);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_scriptborrado_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task EscribirComando_ConScriptHerramientaYaBorrado_NoMandaLineasDeCargaYElLanzadorSaleCon79()
        {
            // Arrange
            string testigo = Path.Combine(_directorio, "no_tocar");
            ScriptHerramienta script = ScriptHerramienta.Crear(
                $"touch {ConstructorComando.Q(testigo)}",
                isSudo: false,
                "'arg_secreto'",
                "contenido_secreto_1234"u8);
            script.Borrar();

            using BashProtocoloPrueba bash = await BashProtocoloPrueba.AbrirAsync(_directorio, Limite);
            Guid id = Guid.NewGuid();
            ArrayBufferWriter<byte> escritor = new();

            // Act
            ConstructorComando.EscribirComando(
                script.Script,
                id,
                bash.Centinela,
                escritor,
                bash.Identidad,
                bash.Rutas,
                esperado: null,
                herramienta: script,
                entorno: new EntornoHerramienta(EntornoHerramienta.PathPorDefecto, _directorio),
                isHerramienta: true);

            string textoEnviado = Encoding.UTF8.GetString(escritor.WrittenSpan);
            await bash.EscribirAsync(escritor.WrittenMemory);
            (_, int codigo) = await bash.LeerHastaMarcadorAsync(id, Limite);
            _ = await bash.TerminarAsync(ReadOnlyMemory<byte>.Empty, isConCentinela: true, Limite);

            // Assert
            _ = textoEnviado.Split('\n').Should().NotContain(l => l.Length > 34 && l[0] == '#' && (l[33] == '%' || l[33] == '&' || l[33] == '='),
                "un ScriptHerramienta ya borrado no emite líneas de script, argumentos ni datos llenas de ceros");
            _ = codigo.Should().Be(ConstructorComando.CodigoEnvioHerramientaIncompleto);
            _ = File.Exists(testigo).Should().BeFalse();
        }
    }
}
