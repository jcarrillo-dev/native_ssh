using System.Linq;
using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Test.Integracion.Sesion
{
    // ssh_disconnect en un turno que empieza SIN sesión con el destino, por el binario y stdio: '[1] ssh_exec' (o
    // ssh_set_cwd), '[2] ssh_disconnect' y '[3] ssh_exec', al mismo texto de destino y en una sola escritura. ssh_disconnect no
    // espera a lo que llegó antes (es la vía para abortar), así que puede terminar antes de que [1] se ate a una sesión; lo de
    // detrás de él es para una conexión nueva y no corre nunca en la que abra [1] después de ese corte. Antes [2] veía el gestor
    // vacío, no contaba el corte y respondía «No había conexión»; [1] abría la conexión después y [3] corría en ella, con la
    // variable que había dejado [1] (medido con el binario contra un servidor falso, 10 de 10, y aquí contra el sshd de la
    // suite). Cada turno deja su desenlace en la salida («DESENLACE …»), para contar cuántas veces pasa cada cosa.
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        private const int TurnosCorte = 10;

        [Theory]
        [InlineData("ssh_exec")]
        [InlineData("ssh_set_cwd")]
        public async Task SinSesion_LoDeDelanteDisconnectYUnExecDetras_ElDeDetrasNoCorreEnLoQueAbrioElDeDelante(string delante)
        {
            // Arrange
            List<string> desenlaces = [];
            Dictionary<string, int> deDelanteContados = new(StringComparer.Ordinal);

            // Un sshd y un binario por turno: el turno empieza sin sesión, y sus conexiones no cuentan para el límite de
            // conexiones por destino del turno siguiente (4 cada 30 s).
            for (int turno = 0; turno < TurnosCorte; turno++)
            {
                await using Entorno e = await Entorno.CrearAsync(string.Empty);
                string directorio = e.Sshd.Directorio;
                // Lejos de los ids de ssh_status de EsperarRespuestasAsync (desde 9100, uno por consulta).
                const int idDelante = 40000;
                const int idCorte = idDelante + 1;
                const int idDetras = idDelante + 2;
                // La huella de [1] en el servidor: el ssh_exec de delante crea este archivo si llega a ejecutarse.
                string huella = Path.Combine(directorio, $"huella_delante_{turno}");
                JsonObject argumentosDelante = delante == "ssh_exec"
                    ? new JsonObject { ["destino"] = e.Destino, ["comando"] = $"touch '{huella}'; export NS_DE_DELANTE=turno{turno}; echo delante_pid=$$", ["esperarSegundos"] = 30 }
                    : new JsonObject { ["destino"] = e.Destino, ["ruta"] = directorio };
                JsonObject argumentosDetras = new() { ["destino"] = e.Destino, ["comando"] = "echo detras_pid=$$ marca=${NS_DE_DELANTE:-ninguna} dir=$PWD home=$HOME", ["esperarSegundos"] = 30 };

                // Las que el sshd ya aceptó antes del turno (las comprobaciones con que arranca sshd-local.sh).
                int conexionesAntes = e.Sshd.Sshd.ConexionesAceptadas();

                // Act: las tres llamadas del turno, en una sola escritura (como las lanza el cliente a la vez).
                await e.Cliente.EnviarLineasJuntasAsync(
                    Entorno.Linea(idDelante, delante, argumentosDelante),
                    Entorno.Linea(idCorte, "ssh_disconnect", new JsonObject { ["destino"] = e.Destino }),
                    Entorno.Linea(idDetras, "ssh_exec", argumentosDetras));
                await e.EsperarRespuestasAsync(idDelante, idCorte, idDetras);

                // Assert (por turno, al final): [3] corrió y no lleva nada de [1]: ni su variable, ni su shell, ni su directorio.
                (bool isErrorDelante, string textoDelante) = e.Respuesta(idDelante);
                (bool isErrorDetras, string textoDetras) = e.Respuesta(idDetras);
                string pidDelante = RegexPid().Match(textoDelante).Groups["pid"].Value;
                string pidDetras = RegexPid().Match(textoDetras).Groups["pid"].Value;
                string estado = RegexEstado().Match(textoDetras).Groups["estado"].Value;
                string desenlace = isErrorDetras && textoDetras.Length == 0 ? "sin_respuesta"
                    : isErrorDetras || estado != "Completado" ? $"detras_{(isErrorDetras ? "error" : estado)}"
                    : textoDetras.Contains($"marca=turno{turno}", StringComparison.Ordinal) ? "contaminada_variable"
                    : pidDelante.Length > 0 && pidDelante == pidDetras ? "contaminada_shell"
                    : textoDetras.Contains($"dir={directorio}", StringComparison.Ordinal) ? "contaminada_directorio"
                    : textoDetras.Contains("marca=ninguna", StringComparison.Ordinal) && RegexDirHome().Match(textoDetras) is { Success: true } dirHome && dirHome.Groups["dir"].Value == dirHome.Groups["home"].Value ? "nueva"
                    : "otro";
                // Lo de delante, en uno de tres desenlaces, cada uno con lo que lo prueba en el servidor:
                // - «cortada»: llegó antes del ssh_disconnect y no se había atado (MensajeLlegadaAntesDelCorte);
                // - «descartada»: se había atado a la sesión, aún sin conectar, y el ssh_disconnect la descartó antes de enviar
                //   nada: solo con el texto de la sesión descartada (SesionShell.MensajeDescartadaSinConectar), no con los de una
                //   sesión que se cerró antes de enviar («No se ha enviado», «no llegó al servidor»), que son los de otra causa;
                // - «hecha»: terminó antes del corte, en su propia conexión.
                // Que no se envió nada lo dice el servidor: el ssh_exec de delante no dejó su huella, y [1] no tuvo conexión
                // propia (en el turno, el sshd solo aceptó una, la de [3]). El ssh_set_cwd no deja huella en el servidor (valida y exporta el
                // directorio en su shell): para él lo prueba solo eso, que no hubo otra conexión que la de [3].
                // «hecha», al revés: la huella (en ssh_exec) y dos conexiones.
                bool isHuella = File.Exists(huella);
                int conexiones = e.Sshd.Sshd.ConexionesAceptadas() - conexionesAntes;
                bool isSinEnvio = conexiones == 1 && !isHuella;
                string estadoDelante = RegexEstado().Match(textoDelante).Groups["estado"].Value;
                string deDelante = textoDelante.Contains("cortó ese destino antes de que esta llamada se conectara", StringComparison.Ordinal)
                        ? isSinEnvio ? "cortada" : "cortada_con_envio"
                    : textoDelante.Contains(SesionShell.MensajeDescartadaSinConectar(e.Destino), StringComparison.Ordinal)
                        ? isSinEnvio ? "descartada" : "descartada_con_envio"
                    : (delante == "ssh_exec" ? !isErrorDelante && estadoDelante == "Completado" && textoDelante.Contains("delante_pid=", StringComparison.Ordinal) && isHuella : !isErrorDelante && textoDelante.Contains("fijado", StringComparison.Ordinal)) && conexiones == 2
                        ? "hecha"
                    : "otro";
                _salida.WriteLine($"DESENLACE caso=corte_sin_sesion delante={delante} turno={turno} desenlace={desenlace} delante_error={isErrorDelante} de_delante={deDelante} conexiones={conexiones} huella={isHuella}");
                // La respuesta de lo de delante (la del primer turno, y la de cada «descartada»), para leer el texto que recibe el modelo.
                if (turno == 0 || deDelante.StartsWith("descartada", StringComparison.Ordinal))
                    _salida.WriteLine($"DELANTE {delante}: {textoDelante}");
                desenlaces.Add($"turno {turno}: {desenlace} {deDelante} delante='{textoDelante}' corte='{e.Respuesta(idCorte).Texto}' detras='{textoDetras}'");
                deDelanteContados[deDelante] = deDelanteContados.GetValueOrDefault(deDelante) + 1;
            }

            string recuento = string.Join(", ", deDelanteContados.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"));
            _salida.WriteLine($"RECUENTO delante={delante} {recuento}");

            // Assert: lo de detrás va a la conexión nueva, en su $HOME (también detrás de un ssh_set_cwd que el corte no dejó
            // fijar: tras el ssh_disconnect el directorio es el $HOME de la conexión nueva, no el anterior); lo de delante, cortado
            // o descartado sin enviar nada (con su prueba en el servidor), o hecho antes del corte.
            _ = desenlaces.Should().OnlyContain(d => d.Contains(": nueva ", StringComparison.Ordinal) && (d.Contains(" cortada ", StringComparison.Ordinal) || d.Contains(" descartada ", StringComparison.Ordinal) || d.Contains(" hecha ", StringComparison.Ordinal)), $"lo que llega detrás de ssh_disconnect va a la conexión nueva, en $HOME, y nunca corre en la conexión, el shell o el directorio que abrió lo que llegó antes que él; y lo de delante se cortó o se descartó sin enviar nada, o terminó antes del corte (de delante: {recuento})");
        }

        // Como la de arriba, con sesión antes del turno y [1] un ssh_exec con un comando de varios MiB (un comentario de bash al
        // final): su herramienta empieza más tarde que la de [2] (el SDK enlaza ese argumento en su propia tarea), y [2] cierra la
        // sesión antes de que [1] entre. Antes [1] entraba sin sesión y con el recuento de cierres ya subido, abría otra conexión
        // y [3] corría en ella, con la variable de [1]. La variable de la sesión previa tampoco llega a [3].
        [Fact]
        public async Task ConSesionPrevia_LoDeDelanteLargoEntraTrasElCorte_ElDeDetrasNoCorreEnLoQueAbre()
        {
            // Arrange
            List<string> desenlaces = [];
            string relleno = new('#', 4 * 1024 * 1024);
            for (int turno = 0; turno < TurnosCorte; turno++)
            {
                await using Entorno e = await Entorno.CrearAsync(string.Empty);
                (bool isErrorPrevia, string previa) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "export NS_PREVIA=si", ["esperarSegundos"] = 30 });
                _ = isErrorPrevia.Should().BeFalse(previa);
                const int idDelante = 40000;
                const int idCorte = idDelante + 1;
                const int idDetras = idDelante + 2;
                JsonObject argumentosDelante = new() { ["destino"] = e.Destino, ["comando"] = $"export NS_DE_DELANTE=turno{turno}; echo delante_pid=$$ {relleno}", ["esperarSegundos"] = 60 };
                JsonObject argumentosDetras = new() { ["destino"] = e.Destino, ["comando"] = "echo detras_pid=$$ marca=${NS_DE_DELANTE:-ninguna} previa=${NS_PREVIA:-no}", ["esperarSegundos"] = 30 };

                // Act
                await e.Cliente.EnviarLineasJuntasAsync(
                    Entorno.Linea(idDelante, "ssh_exec", argumentosDelante),
                    Entorno.Linea(idCorte, "ssh_disconnect", new JsonObject { ["destino"] = e.Destino }),
                    Entorno.Linea(idDetras, "ssh_exec", argumentosDetras));
                await e.EsperarRespuestasAsync(idDelante, idCorte, idDetras);

                // Assert (por turno, al final)
                (bool isErrorDelante, string textoDelante) = e.Respuesta(idDelante);
                (bool isErrorDetras, string textoDetras) = e.Respuesta(idDetras);
                string estado = RegexEstado().Match(textoDetras).Groups["estado"].Value;
                string desenlace = isErrorDetras && textoDetras.Length == 0 ? "sin_respuesta"
                    : isErrorDetras || estado != "Completado" ? $"detras_{(isErrorDetras ? "error" : estado)}"
                    : textoDetras.Contains($"marca=turno{turno}", StringComparison.Ordinal) ? "contaminada_variable"
                    : textoDetras.Contains("previa=si", StringComparison.Ordinal) ? "contaminada_previa"
                    : textoDetras.Contains("marca=ninguna", StringComparison.Ordinal) ? "nueva"
                    : "otro";
                // Lo que pasó con [1]: corrió (en la previa, antes del corte, o en otra), o lo rechazó el corte o el cierre.
                string delante = !isErrorDelante && RegexEstado().Match(textoDelante).Groups["estado"].Value is { Length: > 0 } estadoDelante ? $"delante_{estadoDelante}" : textoDelante.Contains("cortó ese destino antes de que esta llamada se conectara", StringComparison.Ordinal) ? "delante_cortada" : "delante_otro";
                _salida.WriteLine($"DESENLACE caso=corte_con_previa turno={turno} desenlace={desenlace} {delante}");
                desenlaces.Add($"turno {turno}: {desenlace} {delante} delante='{(textoDelante.Length > 400 ? textoDelante[..400] : textoDelante)}' corte='{e.Respuesta(idCorte).Texto}' detras='{textoDetras}'");
            }

            // Assert
            _ = desenlaces.Should().OnlyContain(d => d.Contains(": nueva ", StringComparison.Ordinal), "lo que llega detrás de ssh_disconnect nunca corre en lo que abrió lo que llegó antes que él, ni en la sesión que cerró");
        }

        [System.Text.RegularExpressions.GeneratedRegex(" dir=(?<dir>[^ \\n]+) home=(?<home>[^ \\n]+)")]
        private static partial System.Text.RegularExpressions.Regex RegexDirHome();

        [System.Text.RegularExpressions.GeneratedRegex("_pid=(?<pid>[0-9]+)")]
        private static partial System.Text.RegularExpressions.Regex RegexPid();
    }
}
