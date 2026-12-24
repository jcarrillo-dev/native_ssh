using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Una petición que el shell recibe y rechaza en la puerta del protocolo, antes de ejecutarla (992–997: el eval que no es
    // el de bash, el shell fuera del directorio, el directorio de trabajo perdido o sin paso, lo recibido que no era lo
    // enviado), no se ejecutó: el error lo dice una vez y sin contradecirse. No dice que el script pudo interrumpirse ni manda a comprobar el archivo, una
    // subida no «se cortó durante la colocación» y ssh_set_cwd no dice que el shell pudo pasar al directorio nuevo.
    public sealed partial class SoloLecturaConexionTests
    {
        [Theory]
        [InlineData(MarcadorFin.CodigoDirectorioInexistente, false)]
        [InlineData(MarcadorFin.CodigoDirectorioSinPaso, false)]
        [InlineData(MarcadorFin.CodigoFueraDelDirectorio, true)]
        [InlineData(MarcadorFin.CodigoEnvioIncompleto, false)]
        [InlineData(MarcadorFin.CodigoFueraDelDirectorio, false)]
        [InlineData(MarcadorFin.CodigoEvalNoFiable, false)]
        public async Task EscrituraNoEjecutadaEnLaPuerta_ElErrorDiceQueNoSeHizo(int codigo, bool isEnLaMarcaDeInicio)
        {
            // Arrange: el código como lo da el marcador o, con isEnLaMarcaDeInicio, como lo da V de verdad (en la marca de
            // inicio, y el marcador con 1). Esa fila sustituye a la del 996 (el shell no pudo fijar __NS_CWD), que ya no existe:
            // el directorio no vive en el shell.
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/borrado")).Directorio.Should().Be("/proyecto/borrado");
            _guionExtra = comando => !comando.Contains("rel.txt", StringComparison.Ordinal) ? null
                : isEnLaMarcaDeInicio ? new RespuestaFalsa(string.Empty, 0, CodigoInicio: codigo)
                : new RespuestaFalsa(string.Empty, codigo);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("web", "rel.txt", "hola", overwrite: true)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith("La escritura en '/proyecto/borrado/rel.txt' no se hizo y '/proyecto/borrado/rel.txt' no se ha modificado. El comando NO se ejecutó")
                .And.NotContain("pudo interrumpirse").And.NotContain("compruébalo");
        }

        // La fijación de ssh_set_cwd rechazada en la puerta (997: un lector del terminal se comió parte del envío): no se
        // ejecutó, así que el directorio sigue siendo el anterior, con certeza.
        [Fact]
        public async Task SetCwd_ExportRechazadoEnLaPuerta_DiceQueSigueEnElAnterior()
        {
            // Arrange
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/viejo")).Directorio.Should().Be("/viejo");
            _alRecibir = comando =>
            {
                if (comando.Contains("ruta='/nuevo'", StringComparison.Ordinal))
                    _fabrica.Ultima!.CanalActual!.ComerSiguienteLineaDelBase64();
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("web", "/nuevo")).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("El comando NO se ejecutó").And.EndWith("El directorio de trabajo sigue siendo /viejo.").And.NotContain("puede haber pasado");
            _ = _gestor!.ObtenerSesion("web").DirectorioTrabajo.Should().Be("/viejo");
        }

        // La colocación de ssh_upload_file que el shell rechaza en la puerta: no se cortó, no empezó. El error no dice que se
        // cortó durante la colocación y lo subido se conserva para reanudar. La colocación (ruta absoluta) no depende del
        // directorio, así que la única causa que V puede dar es la del eval (992, en la marca de inicio); antes, el 996 del
        // prefijo que fijaba __NS_CWD, que ya no existe.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task Subida_ColocacionRechazadaEnLaPuerta_NoDiceQueSeCorto()
        {
            // Arrange
            _ = Crear("");
            string rutaBandeja = Path.Combine(_directorio, "bandeja_puerta");
            NativeSsh.Configuracion.OpcionesNativeSsh opciones = _opciones! with { RutaBandeja = rutaBandeja };
            await using GestorSesiones gestor = new(new FabricaConFlujoDeCanal(_fabrica), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance, new NativeSsh.Ssh.ResolutorConfiguracionSsh(opciones, Microsoft.Extensions.Logging.Abstractions.NullLogger<NativeSsh.Ssh.ResolutorConfiguracionSsh>.Instance));
            HerramientasSsh herramientas = new(gestor, opciones);
            string envio = Path.Combine(rutaBandeja, NativeSsh.Seguridad.Bandeja.BandejaLocal.NombreEnvio);
            _ = Directory.CreateDirectory(envio);
            File.SetUnixFileMode(rutaBandeja, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(envio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllBytesAsync(Path.Combine(envio, "subida.bin"), []);
            string sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData([]));
            _guionExtra = comando =>
            {
                const string Aguja = "printf 'D %s %s\\n' '";
                int idx = comando.IndexOf(Aguja, StringComparison.Ordinal);
                return idx >= 0
                    ? new RespuestaFalsa($"D {comando[(idx + Aguja.Length)..(idx + Aguja.Length + 32)]} /tmp/ns-ana/subidas\nH sha256sum\nS 0\n", 0)
                    : comando.Contains("W %s", StringComparison.Ordinal) && comando.Contains("/tmp/ns-ana/subidas/", StringComparison.Ordinal)
                    ? new RespuestaFalsa($"H sha256sum\nS 0\nW {sha256}\n", 0)
                    : comando.Contains("verificar_contenido", StringComparison.Ordinal) && comando.Contains("/tmp/destino.bin", StringComparison.Ordinal)
                    ? new RespuestaFalsa(string.Empty, 0, CodigoInicio: MarcadorFin.CodigoEvalNoFiable)
                    : null;
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.SubirArchivoAsync("web", "subida.bin", "/tmp/destino.bin", esperarSegundos: 10)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain($"La colocación de '/tmp/destino.bin' no se hizo y '/tmp/destino.bin' no se ha modificado. {NativeSsh.Sesion.Shell.SesionShell.MensajeEvalNoFiable}")
                .And.NotContain("se cortó durante la colocación").And.NotContain("pudo interrumpirse")
                .And.Contain("repite la llamada con la ruta '/tmp/destino.bin' para reanudar");
        }
    }
}
