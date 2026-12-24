using System.Text.Json.Nodes;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Sesion
{
    // ssh_disconnect y ssh_set_readonly en un mismo turno con lo que va detrás, por el binario y stdio. Lo que llega después de
    // ssh_disconnect es para una sesión nueva: el ssh_exec corre en ella (no en la vieja, ni cortado por la desconexión, ni
    // rechazado porque la sesión se cerró). Lo que llega después de ssh_set_readonly no llega al servidor: un ssh_exec que
    // modifica o una escritura se rechazan sin enviar nada, también con otro texto de destino del mismo servidor (un alias).
    // Por stdio es una garantía: lo que cambia con el modo espera a que ssh_set_readonly responda, así que empieza con la marca
    // ya puesta y lo rechaza la comprobación de su herramienta. Sin esa espera empezaba con el conjunto vacío y solo lo paraba
    // la comprobación de la sesión justo antes de enviar (240 de 240 con esta IP literal, que la marca no tiene que resolver; con
    // un nombre que tarde en resolverse llegaba al servidor: SoloLecturaConLaMarcaRetenidaTests). El desenlace dice dónde se
    // paró, y solo vale el de la herramienta.
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Disconnect_YUnExecDetras_CorreEnUnaSesionNueva(bool isLento)
        {
            // Arrange: la sesión abierta, con una variable exportada en su shell (la huella de la sesión vieja).
            await using Entorno e = await Entorno.CrearAsync(string.Empty);
            (bool isErrorHuella, string huella) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "export NS_HUELLA=viejo", ["esperarSegundos"] = 30 });
            _ = isErrorHuella.Should().BeFalse(huella);
            string comando = (isLento ? "sleep 3; echo hecho; " : string.Empty) + "echo huella=${NS_HUELLA:-nueva}";

            // Act
            await e.PrimeraYDetrasAsync("ssh_disconnect", new JsonObject { ["destino"] = e.Destino }, "ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = comando, ["esperarSegundos"] = 30 });

            // Assert
            (bool isError, string exec) = e.Respuesta(IdDetras);
            string estado = RegexEstado().Match(exec).Groups["estado"].Value;
            string desenlace = isError && exec.Length == 0 ? "sin_respuesta"
                : isError ? "error"
                : estado == "Completado" && exec.Contains("huella=viejo", StringComparison.Ordinal) ? "vieja_terminado"
                : estado == "Completado" && exec.Contains("huella=nueva", StringComparison.Ordinal) && (!isLento || exec.Contains("hecho", StringComparison.Ordinal)) ? "nueva"
                : $"vieja_cortado_{estado}";
            string visto = $"desenlace={desenlace} exec='{exec}' disconnect='{e.Respuesta(IdPrimera).Texto}'";
            _salida.WriteLine($"DESENLACE caso=disconnect_exec lento={isLento} desenlace={desenlace}");
            _ = desenlace.Should().Be("nueva", "lo que llega después de ssh_disconnect es para una sesión nueva: " + visto);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task SoloLectura_YUnaModificacionDetras_SeRechazaSinEnviar(bool isEscritura, bool isAlias)
        {
            // Arrange: la sesión abierta por el texto de destino que se usará detrás.
            await using Entorno e = await Entorno.CrearAsync(string.Empty, isConAlias: true);
            string destino = isAlias ? e.Alias : e.Destino;
            (bool isErrorAbrir, string abrir) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "true", ["esperarSegundos"] = 30 });
            _ = isErrorAbrir.Should().BeFalse(abrir);
            string ruta = Path.Combine(e.Sshd.Directorio, "modificado_tras_solo_lectura");
            JsonObject detras = isEscritura
                ? new JsonObject { ["destino"] = destino, ["ruta"] = ruta, ["contenido"] = "x\n" }
                : new JsonObject { ["destino"] = destino, ["comando"] = $"touch '{ruta}'", ["esperarSegundos"] = 30 };

            // Act: ssh_set_readonly del destino (con su texto de siempre) y, detrás, la modificación (con ese texto o con el alias).
            await e.PrimeraYDetrasAsync("ssh_set_readonly", new JsonObject { ["destino"] = e.Destino }, isEscritura ? "ssh_write_file" : "ssh_exec", detras);

            // Assert
            // ssh_write_file rechaza con isError; ssh_exec, con su resultado (estado Error) y el rechazo en el aviso.
            (bool isError, string respuesta) = e.Respuesta(IdDetras);
            bool isRechazo = (isError || respuesta.Contains("\"estado\":\"Error\"", StringComparison.Ordinal))
                && respuesta.Contains("en modo solo lectura (activado en esta sesión con ssh_set_readonly", StringComparison.Ordinal)
                && respuesta.Contains("no se ha enviado", StringComparison.Ordinal);
            string momento = respuesta.Contains("justo antes de envi", StringComparison.Ordinal) ? "justo_antes_de_enviar"
                : respuesta.Contains("antes de abrir el shell", StringComparison.Ordinal) ? "antes_del_shell"
                : respuesta.Contains("no se ha ejecutado y no se ha enviado nada al servidor", StringComparison.Ordinal) ? "herramienta"
                : "sin_momento";
            string desenlace = File.Exists(ruta) ? "llego_al_servidor"
                : isRechazo ? $"rechazada_{momento}"
                : isError && respuesta.Length == 0 ? "sin_respuesta"
                : "otro";
            string visto = $"desenlace={desenlace} respuesta='{respuesta}' solo_lectura='{e.Respuesta(IdPrimera).Texto}'";
            _salida.WriteLine($"DESENLACE caso=solo_lectura escritura={isEscritura} alias={isAlias} desenlace={desenlace}");
            _ = desenlace.Should().Be("rechazada_herramienta", "lo que llega después de ssh_set_readonly espera a la marca y lo rechaza su herramienta, sin llegar al servidor: " + visto);
        }
    }
}
