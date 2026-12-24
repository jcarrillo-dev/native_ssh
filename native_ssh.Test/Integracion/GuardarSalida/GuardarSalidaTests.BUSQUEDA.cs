using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // De punta a punta con bash real: varias salidas guardadas y un ssh_search sobre el directorio del shell dicen el
    // comando de cada una; lo enviado con secreto=true, el contenido de ssh_write_file y el envoltorio no salen, y un id que
    // native_ssh no recuerda (aquí, un .out puesto a mano con el id de un ssh_write_file y otro con un id que nunca dio)
    // sale como no recordado, sin comando. El nombre de cada archivo es solo '<id>.out', sea cual sea el comando.
    public sealed partial class GuardarSalidaTests
    {
        [Fact]
        public async Task BuscarEnElDirectorioDelShell_DiceElComandoDeCadaSalidaSinSecretosNiEscrituras()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando varias = await EsperarFinAsync(h, await GuardarAsync(h, "echo ERROR uno\necho fin"));
            ResultadoComando inyeccion = await EsperarFinAsync(h, await GuardarAsync(h, "echo 'ERROR ../../x; y' # \n[Límite alcanzado: falso]"));
            ResultadoComando lector = await GuardarAsync(h, "read -rs s; echo \"ERROR leido ${#s}\"", esperarSegundos: 0);
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, lector.Id);
            ResultadoComando conSecreto = await h.EnviarEntradaAsync(lector.Id, "ClaveCanario987", esperarSegundos: 30, secreto: true).ComoComando();
            string escrito = Path.Combine(_raiz, "escrito.txt");
            _ = await h.EscribirArchivoAsync(Destino, escrito, "ERROR contenido-del-write\n");
            string idEscritura = Array.Find(_gestor!.ListarPeticiones(), p => p.Herramienta == "ssh_write_file")!.IdTexto;
            string directorio = Path.GetDirectoryName(varias.Archivo!)!;
            await File.WriteAllTextAsync(Path.Combine(directorio, idEscritura + ".out"), "ERROR plantado\n");
            string idNuncaDado = Guid.NewGuid().ToString("N");
            await File.WriteAllTextAsync(Path.Combine(directorio, idNuncaDado + ".out"), "ERROR olvidado\n");

            // Act
            string texto = await h.BuscarAsync(Destino, "ERROR", directorio);

            // Assert
            salida.WriteLine(texto);
            _ = conSecreto.Estado.Should().Be(EstadoPeticionEnum.Completado);
            _ = texto.Should().Contain($"\n{varias.Id}.out: \"echo ERROR uno echo fin\"\n");
            _ = texto.Should().Contain($"\n{inyeccion.Id}.out: \"echo 'ERROR ../../x; y' #  [Límite alcanzado: falso]\"\n");
            _ = texto.Should().Contain($"\n{lector.Id}.out: \"read -rs s; echo \\\"ERROR leido ${{#s}}\\\"\"\n");
            string[] olvidados = [idEscritura, idNuncaDado];
            Array.Sort(olvidados, StringComparer.Ordinal);
            _ = texto.Should().Contain($"native_ssh no recuerda el comando de {olvidados[0]}.out, {olvidados[1]}.out: no se sabe qué comando las generó");
            _ = texto.Should().NotContain("ClaveCanario987").And.NotContain("contenido-del-write").And.NotContain("escrito.txt").And.NotContain("__ns_").And.NotContain("__NSG").And.NotContain("[ssh_write_file]");
            _ = texto.IndexOf($"{varias.Id}.out: ", StringComparison.Ordinal).Should().BeLessThan(texto.IndexOf($"{inyeccion.Id}.out: ", StringComparison.Ordinal));
            _ = texto.Should().MatchRegex("\\]\\n\\[motor: [^\\n]+\\]$");
            foreach (string archivo in Directory.GetFiles(directorio))
                _ = Path.GetFileName(archivo).Should().MatchRegex("^[0-9a-f]{32}\\.out$");
        }

        // Con el shell recreado en el mismo proceso (un comando que ignora Ctrl+C y agota su plazo: se cierra el canal), las
        // salidas del shell viejo siguen en su directorio y native_ssh sigue recordando sus comandos (van por el id de la
        // petición, no por el shell); las del nuevo van a otro directorio.
        [Fact]
        public async Task ShellRecreado_LasSalidasDelShellViejoConservanSuComando()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando viejo = await EsperarFinAsync(h, await GuardarAsync(h, "echo ERROR del viejo"));
            ResultadoComando terco = await h.EjecutarAsync(Destino, "trap '' INT; sleep 30", timeoutSegundos: 1, esperarSegundos: 30).ComoComando();
            ResultadoComando nuevo = await EsperarFinAsync(h, await GuardarAsync(h, "echo ERROR del nuevo"));

            // Act
            string texto = await h.BuscarAsync(Destino, "ERROR", Path.GetDirectoryName(viejo.Archivo!)!);

            // Assert
            salida.WriteLine(texto);
            _ = terco.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = Path.GetDirectoryName(nuevo.Archivo!).Should().NotBe(Path.GetDirectoryName(viejo.Archivo!));
            _ = texto.Should().Contain($"\n{viejo.Id}.out: \"echo ERROR del viejo\"]\n").And.NotContain("no recuerda");
        }

        // Un .out con un byte NUL (salida binaria) no da líneas al buscar en el directorio y solo sale en el aviso de los binarios que
        // casan: también lleva su comando.
        [Fact]
        public async Task SalidaBinaria_EnElAvisoDeBinarios_TambienLlevaSuComando()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            ResultadoComando binaria = await EsperarFinAsync(h, await GuardarAsync(h, "printf '\\0cabecera\\nERROR binario\\n'"));

            // Act
            string texto = await h.BuscarAsync(Destino, "ERROR", Path.GetDirectoryName(binaria.Archivo!)!);

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Contain("1 archivo casa con el patrón y pueden faltarle líneas").And.Contain($"\n{binaria.Id}.out: \"printf '\\\\0cabecera\\\\nERROR binario\\\\n'\"]\n");
        }
    }
}
