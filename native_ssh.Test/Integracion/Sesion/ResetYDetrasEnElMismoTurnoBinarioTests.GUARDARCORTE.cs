using System.Text.Json.Nodes;
using FluentAssertions;

namespace NativeSsh.Test.Integracion.Sesion
{
    // Por el binario y stdio: con la sesión abierta, un ssh_exec con guardarSalida y un ssh_disconnect en la misma escritura.
    // Si el corte llega antes de que el comando cree nada en el servidor, ssh_disconnect no dice que no pudo comprobar si
    // quedaban archivos de salida (no los hay: el directorio base no está). Antes lo decía (medido: 4 de 30
    // turnos) y proponía revisar un directorio que no existía. Cuando sí hay algo, lo borra y lo dice, como siempre.
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        private const int TurnosGuardarYCorte = 20;

        [Fact]
        public async Task GuardarSalidaYDisconnectEnElMismoTurno_SinNadaEnElServidor_NoAvisaDeQueNoPudoComprobar()
        {
            // Arrange
            List<string> desenlaces = [];
            for (int turno = 0; turno < TurnosGuardarYCorte; turno++)
            {
                await using Entorno e = await Entorno.CrearAsync(string.Empty);
                (bool isErrorAbre, string abre) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "true", ["esperarSegundos"] = 30 });
                _ = isErrorAbre.Should().BeFalse(abre);
                const int idExec = 42000;
                const int idCorte = idExec + 1;
                JsonObject exec = new() { ["destino"] = e.Destino, ["comando"] = $"echo datos_{turno}", ["esperarSegundos"] = 30, ["guardarSalida"] = true };

                // Act
                await e.Cliente.EnviarLineasJuntasAsync(Entorno.Linea(idExec, "ssh_exec", exec), Entorno.Linea(idCorte, "ssh_disconnect", new JsonObject { ["destino"] = e.Destino }));
                await e.EsperarRespuestasAsync(idExec, idCorte);

                // Assert (por turno, al final): lo que dijo ssh_disconnect, frente a lo que hay en el servidor.
                (_, string textoCorte) = e.Respuesta(idCorte);
                string raiz = e.Sshd.Sshd.RutaEnLasSesiones($"/tmp/native_ssh-{Environment.UserName}");
                bool isBase = Directory.Exists(raiz);
                int restos = isBase ? Directory.GetFiles(raiz, "*.out", SearchOption.AllDirectories).Length : 0;
                bool isSinComprobar = textoCorte.Contains("No se pudo comprobar", StringComparison.Ordinal);
                string desenlace = isSinComprobar && !isBase ? "falsa_alarma"
                    : isSinComprobar ? "sin_comprobar_con_base"
                    : restos > 0 ? "quedan_salidas"
                    : textoCorte.Contains("guardarSalida", StringComparison.Ordinal) ? "borrado_dicho" : "nada_que_decir";
                _salida.WriteLine($"DESENLACE caso=guardar_y_corte turno={turno} desenlace={desenlace} base={isBase} restos={restos}");
                desenlaces.Add($"turno {turno}: {desenlace} corte='{textoCorte}'");
            }

            // Assert
            _ = desenlaces.Should().OnlyContain(d => d.Contains(": borrado_dicho ", StringComparison.Ordinal) || d.Contains(": nada_que_decir ", StringComparison.Ordinal), "ssh_disconnect solo avisa de que no pudo comprobar la limpieza si de verdad pudo quedar algo, y no deja salidas en el servidor");
        }
    }
}
