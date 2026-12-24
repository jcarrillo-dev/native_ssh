using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Con los motores de verdad (Debian: grep de GNU; Alpine: busybox, recorrido con find): buscar en el directorio del
    // shell da el comando de cada salida guardada, el mismo bloque en los tres modos y en las dos distros.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        public async Task Buscar_SalidasGuardadas_DiceElComandoDeCadaUnaEnLosTresModos(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            ResultadoComando uno = await herramientas.EjecutarAsync(entorno.Destino, "printf 'ERROR uno\\nfin\\n'", esperarSegundos: 60, guardarSalida: true).ComoComando();
            ResultadoComando dos = await herramientas.EjecutarAsync(entorno.Destino, "echo \"ERROR dos\"", esperarSegundos: 60, guardarSalida: true).ComoComando();
            string directorio = uno.Archivo![..uno.Archivo!.LastIndexOf('/')];
            string esperado =
                "[Salidas guardadas en estos resultados: cada <id>.out con comando es la salida de un ssh_exec con guardarSalida=true en este destino; su comando, recortado a 120 caracteres y con los saltos de línea pasados a espacios:\n" +
                $"{uno.Id}.out: \"printf 'ERROR uno\\\\nfin\\\\n'\"\n" +
                $"{dos.Id}.out: \"echo \\\"ERROR dos\\\"\"]\n" +
                $"[motor: {Motor(distro)}]";

            // Act
            string lineas = await herramientas.BuscarAsync(entorno.Destino, "ERROR", directorio);
            string contexto = await herramientas.BuscarAsync(entorno.Destino, "ERROR", directorio, contexto: 1);
            string recuento = await herramientas.BuscarAsync(entorno.Destino, "ERROR", directorio, contar: true);

            // Assert
            _ = (dos.Archivo ?? string.Empty).Should().StartWith(directorio + "/");
            _ = lineas.Should().EndWith(esperado);
            _ = contexto.Should().EndWith(esperado);
            _ = recuento.Should().EndWith(esperado);
        }
    }
}
