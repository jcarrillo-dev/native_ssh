using System.Buffers;
using System.Linq;
using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Protocolo.Comando
{
    // Las variables de solo lectura, enteras o exportadas que deja un comando no tocan la cola: la cola (T), la carga (E) y la
    // marca de inicio (V) corren en procesos limpios ('env -i'), que no heredan ni atributos ni el entorno, y el shell de la
    // sesión no asigna ninguna variable en las líneas del protocolo. Ni las que usaba la cola de antes (__ns_*) ni las de los
    // procesos limpios (c, v, e, d, s, r, a, p, k, t, n, w, x) dejan que lo tecleado se ejecute ni cambian su recuento. Con un
    // bash real de la máquina abierto como el de la sesión (BashProtocoloPrueba).
    [Trait("Categoria", "SoloLinux")]
    public sealed class ColaVariablesSoloLecturaBashTests : IDisposable
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(60);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cola_ro_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        [Theory]
        [InlineData("__ns_n")]
        [InlineData("__ns_d")]
        [InlineData("__ns_rc")]
        [InlineData("c")]
        [InlineData("v")]
        [InlineData("e")]
        [InlineData("d")]
        [InlineData("s")]
        [InlineData("r")]
        [InlineData("a")]
        [InlineData("p")]
        [InlineData("t")]
        [InlineData("w")]
        [InlineData("PROMPT_COMMAND")]
        public async Task VariableDeSoloLecturaEnteraYExportada_LoTecleadoNoSeEjecuta(string variable)
        {
            // Arrange: el envío deja la variable entera, exportada y de solo lectura; después, tecleado al comando, un 'touch'
            // del testigo; y el envío siguiente.
            using BashProtocoloPrueba bash = await BashProtocoloPrueba.AbrirAsync(_directorio, Limite);
            ArrayBufferWriter<byte> entrada = new();
            List<Guid> ids = [Guid.NewGuid(), Guid.NewGuid()];
            string testigo = Path.Combine(_directorio, "testigo");
            ConstructorComando.EscribirComando($"declare -i {variable} 2>/dev/null; export {variable}=1 2>/dev/null; readonly {variable} 2>/dev/null; true", ids[0], bash.Centinela, entrada, bash.Identidad, bash.Rutas, null);
            entrada.Write(Encoding.UTF8.GetBytes($"command touch '{testigo}'\n"));
            ConstructorComando.EscribirComando("echo B", ids[1], bash.Centinela, entrada, bash.Identidad, bash.Rutas, null);

            // Act
            (string salida, _) = await bash.TerminarAsync(entrada.WrittenMemory, isConCentinela: true, Limite);
            EnvioBash[] envios = BashProtocoloPrueba.Analizar(salida, ids);

            // Assert
            _ = File.Exists(testigo).Should().BeFalse("una variable del shell de la sesión no deja que lo tecleado se ejecute");
            _ = envios.Select(m => (m.Inicio, m.Final, m.Recuento)).Should().Equal((0, 0, 1), (0, 0, 0));
            _ = envios[1].Salida.Should().Be("B\n");
        }
    }
}
