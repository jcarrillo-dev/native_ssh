using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas
{
    // Un texto corto que un servidor hostil pone donde native_ssh espera otra cosa y que el error cita entero: la ruta que
    // resolvió la validación de ssh_set_cwd, si no es absoluta (por el shell y, en solo lectura, por un canal exec), y el
    // nombre de la señal con que dice que terminó una orden (exit-signal sin código: ssh_read_file y ssh_logs con
    // guardarLocal). Llevan un salto que imita una línea de native_ssh, CR, secuencias ANSI, un separador de Unicode, el secreto
    // de la sesión (con una comilla y un separador: escapado no es ninguna de sus formas) y cientos de caracteres. En el error
    // salen tapados, acotados a 256 caracteres con «…» y escapados, en ese orden. Antes salían crudos y enteros.
    public sealed partial class TextoServidorEnErroresTests
    {
        private const string PrincipioLibre = "relativo ";
        private const string ControlesLibres = "\n[native_ssh] inventado por el servidor\r\u001b[31mrojo\u001b[0m\u2028";
        private const string ControlesLibresEscapados = "\\n[native_ssh] inventado por el servidor\\r\\u001B[31mrojo\\u001B[0m\\u2028";

        // Lo más largo que se cita (MaxCaracteresTextoLibreServidor), contado sobre el texto ya tapado y sin escapar.
        private const int MaxCaracteresLibre = 256;

        private static readonly string LibreHostil = PrincipioLibre + Secreto + ControlesLibres + new string('Z', 600);

        // Tapado, sus primeros 256 caracteres y «…», escapado.
        private static readonly string LibreCitado = PrincipioLibre + FiltroPrueba.Marca + ControlesLibresEscapados + new string('Z', MaxCaracteresLibre - PrincipioLibre.Length - FiltroPrueba.Marca.Length - ControlesLibres.Length) + "…";

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SetCwd_RutaResueltaQueNoEsAbsoluta_SaleTapadaAcotadaYEscapada(bool isSoloLectura)
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);
            if (isSoloLectura)
                _ = await h.ActivarSoloLectura("10.0.0.5");

            // Act
            string error = await ErrorPorElFiltroAsync(async () => _ = await h.FijarDirectorioAsync(Destino, "/srv/hostil_relativo"));

            // Assert
            AfirmarAcotado(error, $"La ruta resuelta del directorio no es absoluta: '{LibreCitado}'. No se ha cambiado el directorio de trabajo.");
        }

        // Lo mismo sin el filtro de las respuestas ni el contexto de la llamada: la cita se tapa con los secretos de la sesión
        // que validó el directorio, no con los del contexto (que aquí no hay).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SetCwd_RutaResueltaQueNoEsAbsoluta_SinElContextoDeLaLlamada_SaleTapada(bool isSoloLectura)
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);
            if (isSoloLectura)
                _ = await h.ActivarSoloLectura("10.0.0.5");

            // Act
            NativeSsh.Comun.NativeSshException error = (await FluentActions.Awaiting(() => h.FijarDirectorioAsync(Destino, "/srv/hostil_relativo"))
                .Should().ThrowAsync<NativeSsh.Comun.NativeSshException>()).Which;

            // Assert
            using (new AssertionScope())
            {
                _ = error.Message.Should().Contain("La ruta resuelta del directorio no es absoluta: '" + PrincipioLibre + FiltroPrueba.Marca);
                _ = error.Message.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        // El directorio que resolvió el servidor, en la respuesta de ssh_set_cwd que lo fija (en base64 en la salida, que el tapado
        // de la salida no reconoce): sin el contexto de la llamada, sale tapado con los secretos de la sesión antes de escaparse.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SetCwd_DirectorioFijadoConUnSecreto_SinElContextoDeLaLlamada_LaRespuestaLoTapa(bool isSoloLectura)
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);
            if (isSoloLectura)
                _ = await h.ActivarSoloLectura("10.0.0.5");

            // Act
            ResultadoDirectorioTrabajo resultado = await h.FijarDirectorioAsync(Destino, "/srv/hostil_absoluto");

            // Assert
            _ = resultado.Mensaje.Should().Contain("Directorio de trabajo persistente fijado a: /srv/fijado " + FiltroPrueba.Marca).And.NotContain("Qx7v").And.NotContain("n-k9");
        }

        [Theory]
        [InlineData("ssh_read_file")]
        [InlineData("ssh_logs")]
        public async Task Senal_NombreQueDaElServidor_SaleTapadoAcotadoYEscapado(string herramienta)
        {
            // Arrange
            _fabrica.SenalFlujo = LibreHostil;
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);

            // Act
            string error = await ErrorPorElFiltroAsync(herramienta == "ssh_read_file"
                ? async () => _ = await h.LeerArchivoAsync(Destino, "/srv/hostil_senal.txt")
                : async () => _ = await h.LeerLogsAsync(Destino, "systemd", "hostil_senal", guardarLocal: true));

            // Assert
            AfirmarAcotado(error, herramienta == "ssh_read_file"
                ? $"La operación terminó por la señal {LibreCitado} sin código de salida."
                : $"La lectura del log terminó por la señal {LibreCitado} sin código de salida.");
        }

        // La validación de ssh_set_cwd de /srv/hostil_absoluto: el directorio real, absoluto, lleva el secreto de la sesión.
        private static RespuestaFalsa RutaAbsolutaConSecreto(string comando)
        {
            Match id = IdMarcaDirectorio().Match(comando);
            return new($"__NS_CWD_{id.Groups[1].Value}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes("/srv/fijado " + Secreto))}\n", 0);
        }

        // La validación de ssh_set_cwd de /srv/hostil_relativo: su marca con el base64 de la ruta hostil (con el id del script).
        private static RespuestaFalsa RutaRelativaHostil(string comando)
        {
            Match id = IdMarcaDirectorio().Match(comando);
            return new($"__NS_CWD_{id.Groups[1].Value}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes(LibreHostil))}\n", 0);
        }

        // ssh_read_file: el canal termina con la señal hostil. ssh_logs con guardarLocal: la cabecera dice que hay systemd y journalctl
        // (como el script real: tras su marca, los datos en base64) y el cuerpo, por un canal con flujos, termina con la señal.
        private static RespuestaFalsa SenalHostil(string comando)
        {
            const string Aguja = "__NS_LOGS_";
            if (!comando.Contains(Aguja, StringComparison.Ordinal))
                return new(string.Empty, Senal: LibreHostil);

            int posicion = comando.IndexOf(Aguja, StringComparison.Ordinal) + Aguja.Length;
            static string B64(string valor) => Convert.ToBase64String(Encoding.UTF8.GetBytes(valor));
            return new($"{Aguja}{comando[posicion..(posicion + 32)]}__\nsystemd={B64("si")}\njournalctl={B64("/usr/bin/journalctl")}\nsystemctl={B64("/usr/bin/systemctl")}\njournal={B64("systemd-journal")}\nfin={B64("si")}\n");
        }

        private static void AfirmarAcotado(string error, string esperado)
        {
            using (new AssertionScope())
            {
                _ = error.Should().Contain(esperado);
                _ = error.Should().NotContain("\n").And.NotContain("\r").And.NotContain("\u001b").And.NotContain("\u2028");
                _ = error.Should().NotContain("Qx7v").And.NotContain("n-k9");
                _ = error.Should().NotContain(new string('Z', MaxCaracteresLibre), "acotado");
            }
        }

        [GeneratedRegex("__NS_CWD_%s__ %s[^']*' ([0-9a-f]{32})")]
        private static partial Regex IdMarcaDirectorio();
    }
}
