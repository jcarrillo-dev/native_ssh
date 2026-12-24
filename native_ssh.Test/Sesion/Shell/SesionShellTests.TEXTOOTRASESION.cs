using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    // Lo que la sesión cita del servidor en sus errores (lo último que escribió el perfil de un canal sin programa, la respuesta
    // de un servidor sin bash, lo último del login que se cierra, la entrada relativa del PATH del login) con el secreto de otra
    // sesión abierta dentro: tapado en bytes con los de la propia, un secreto de la otra que lleva dentro uno de la propia
    // quedaba partido por su marca; limpiado o cortado, ya no casaba con ninguna de sus formas. Salía en el error y en el log.
    public partial class SesionShellTests
    {
        private const string PropioDentroDelDeOtra = "hunter2-Qx";
        private const string DeOtraConElPropioDentro = "hunter2-Qx-prod-2024";
        private const string DeOtraConSeparador = "Qx7v\"Wz\u2028n-k9";

        // La última línea de stderr de un canal sin programa, de más de 300 caracteres, con el secreto de otra sesión cruzando el
        // corte ('dentro' caracteres antes de él): no queda su principio.
        [Theory]
        [InlineData(1)]
        [InlineData(11)]
        [InlineData(21)]
        public async Task CanalExecSinPrograma_LineaLargaConElSecretoDeOtraSesionEnElCorte_NoDejaSuPrincipio(int dentro)
        {
            // Arrange
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(SecretoDeOtraSesion));
            string Linea(string secreto) => new string('p', 300 - secreto.Length + dentro) + secreto + " cola";
            try
            {
                // Act
                string error = await ErrorDelCanalSinPrograma(Linea(SecretoDeOtraSesion));
                string control = await ErrorDelCanalSinPrograma(Linea(TrozosSecreto.Neutro(SecretoDeOtraSesion)));

                // Assert
                using AssertionScope condiciones = new();
                TrozosSecreto.NingunoDeMasQueEnElControl(error, control, SecretoDeOtraSesion, "el error");
                TrozosSecreto.NingunoDeMasQueEnElControl(EnElLog(error), EnElLog(control), SecretoDeOtraSesion, "el log");
            }
            finally
            {
                otra.Liberar();
            }
        }

        // Lo mismo con el secreto registrado en la otra sesión mientras el error tapa la línea (el gancho de la búsqueda de la
        // sesión propia, desde el tapado de antes de cortar): ese tapado ya no lo ve, y solo el corte, que mide con las abiertas,
        // lo deja fuera. El gancho mira la pila para registrarlo solo desde ese tapado (otras pruebas buscan a la vez).
        [Theory]
        [InlineData(1)]
        [InlineData(11)]
        [InlineData(21)]
        public async Task CanalExecSinPrograma_SecretoRegistradoAlTaparLaLinea_ElCorteNoDejaSuPrincipio(int dentro)
        {
            // Arrange
            SecretosSesion otra = new();
            string Linea(string secreto) => new string('p', 300 - secreto.Length + dentro) + secreto + " cola";
            int registrado = 0;
            void AlBuscar(string consulta)
            {
                string pila = Environment.StackTrace;
                if (consulta == "buscar" && pila.Contains("DescribirShellSinPrograma", StringComparison.Ordinal) && pila.Contains("TaparAntesDeTransformar", StringComparison.Ordinal) && Interlocked.Exchange(ref registrado, 1) == 0)
                    _ = otra.Registrar(Encoding.UTF8.GetBytes(SecretoDeOtraSesion));
            }

            try
            {
                // Act
                string error = await ErrorDelCanalSinPrograma(Linea(SecretoDeOtraSesion), "Propio-Lm4Vz", AlBuscar);
                string control = await ErrorDelCanalSinPrograma(Linea(TrozosSecreto.Neutro(SecretoDeOtraSesion)), "Propio-Lm4Vz");

                // Assert
                using AssertionScope condiciones = new();
                _ = registrado.Should().Be(1, "el gancho registró el secreto durante el tapado de la línea");
                TrozosSecreto.NingunoDeMasQueEnElControl(error, control, SecretoDeOtraSesion, "el error");
                TrozosSecreto.NingunoDeMasQueEnElControl(EnElLog(error), EnElLog(control), SecretoDeOtraSesion, "el log");
            }
            finally
            {
                otra.Liberar();
            }
        }

        // El secreto de otra sesión que lleva dentro uno de la propia, en la última línea de stderr de un canal sin programa.
        [Fact]
        public async Task CanalExecSinPrograma_SecretoDeOtraSesionConElPropioDentro_NoDejaSuResto()
        {
            // Arrange
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(DeOtraConElPropioDentro));
            try
            {
                // Act
                string error = await ErrorDelCanalSinPrograma("perfil " + DeOtraConElPropioDentro, PropioDentroDelDeOtra);

                // Assert
                using AssertionScope condiciones = new();
                _ = error.Should().Contain("lo último que escribió en stderr").And.NotContain("-prod-2024");
                _ = EnElLog(error).Should().NotContain("-prod-2024");
            }
            finally
            {
                otra.Liberar();
            }
        }

        // Un servidor sin bash: la respuesta del shell (127, nada en stdout) lleva el secreto de otra sesión, con el propio dentro
        // o con una comilla y un separador de línea, que la limpieza quita.
        [Theory]
        [InlineData(DeOtraConElPropioDentro, PropioDentroDelDeOtra)]
        [InlineData(DeOtraConSeparador, "Propio-Lm4Vz")]
        public async Task CanalExecSinBash_RespuestaConElSecretoDeOtraSesion_NoSaleNiEnteroNiEnParte(string deOtra, string propio)
        {
            // Arrange
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(deOtra));
            try
            {
                // Act
                string error = await ErrorDelCanal(new RespuestaFalsa(string.Empty, 127, BytesErrores: Encoding.UTF8.GetBytes("sh: 1: exec: bash: not found " + deOtra), IsSinPrograma: true), propio);
                string control = await ErrorDelCanal(new RespuestaFalsa(string.Empty, 127, BytesErrores: Encoding.UTF8.GetBytes("sh: 1: exec: bash: not found " + TrozosSecreto.Neutro(deOtra)), IsSinPrograma: true), propio);

                // Assert
                using AssertionScope condiciones = new();
                _ = error.Should().Contain("no tiene bash");
                SinNadaDe(error, control, deOtra, "el error");
            }
            finally
            {
                otra.Liberar();
            }
        }

        // El login escribe el secreto de otra sesión (con el propio dentro, o con una comilla y un separador) y se cierra.
        [Theory]
        [InlineData(DeOtraConElPropioDentro, PropioDentroDelDeOtra)]
        [InlineData(DeOtraConSeparador, "Propio-Lm4Vz")]
        public async Task LoginQueSeCierra_TrasElSecretoDeOtraSesion_NoLoCitaNiEnteroNiEnParte(string deOtra, string propio)
        {
            // Arrange
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(deOtra));
            try
            {
                // Act
                string aviso = await AvisoDelLoginQueSeCierra("perfil " + deOtra + " fin", propio);
                string control = await AvisoDelLoginQueSeCierra("perfil " + TrozosSecreto.Neutro(deOtra) + " fin", propio);

                // Assert
                using AssertionScope condiciones = new();
                _ = aviso.Should().Contain("se cerró durante la inicialización");
                SinNadaDe(aviso, control, deOtra, "el aviso");
            }
            finally
            {
                otra.Liberar();
            }
        }

        // La entrada relativa del PATH del login, en el aviso del log: con el secreto de otra sesión cruzando el corte de 256, y
        // con un secreto (de la otra o de la propia) partido por el ':' que separa las entradas.
        [Theory]
        [InlineData("corte", false)]
        [InlineData("separador", false)]
        [InlineData("separador", true)]
        public async Task CapturaPath_EntradaRelativaConUnSecreto_NoLoCitaNiEnParte(string caso, bool isPropio)
        {
            // Arrange
            string secreto = caso == "corte" ? SecretoDeOtraSesion : "Kq7Wz3Pm:9RtLx";
            string Path(string s) => caso == "corte" ? $"/usr/bin:{new string('x', 256 - s.Length + 9)}{s}{new string('y', 300)}" : $"/usr/bin:{s}/bin";
            SecretosSesion otra = new();
            if (!isPropio)
                _ = otra.Registrar(Encoding.UTF8.GetBytes(secreto));
            try
            {
                // Act
                string mensaje = await AvisoDelPath(Path(secreto), isPropio ? secreto : null);
                string control = await AvisoDelPath(Path(caso == "corte" ? TrozosSecreto.Neutro(secreto) : "~~~~~~~~:~~~~~"), isPropio ? secreto : null);

                // Assert
                using AssertionScope condiciones = new();
                _ = mensaje.Should().Contain("entrada relativa");
                TrozosSecreto.NingunoDeMasQueEnElControl(mensaje, control, secreto, "el aviso");
                TrozosSecreto.NingunoDeMasQueEnElControl(EnElLog(mensaje), EnElLog(control), secreto, "el log");
            }
            finally
            {
                otra.Liberar();
            }
        }

        private static async Task<string> ErrorDelCanalSinPrograma(string stderr, string? propio = null, Action<string>? consulta = null) =>
            await ErrorDelCanal(new RespuestaFalsa(string.Empty, 1, BytesErrores: Encoding.UTF8.GetBytes(stderr), IsSinPrograma: true), propio, consulta);

        // El error de un ssh_read_file (un canal exec) con esa respuesta del servidor, en una sesión con 'propio' registrado (y
        // 'consulta' como gancho de su búsqueda).
        private static async Task<string> ErrorDelCanal(RespuestaFalsa respuesta, string? propio, Action<string>? consulta = null)
        {
            FabricaFalsa fabrica = new(c => c.EndsWith("\nleer", StringComparison.Ordinal) ? respuesta : Guion(c));
            await using SesionShell sesion = Crear(fabrica);
            if (propio is not null)
                _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(propio));
            sesion.Secretos.ConsultaPrueba = consulta;
            NativeSshException error = (await FluentActions.Awaiting(() => sesion.EjecutarExecAsync("leer", TimeSpan.FromSeconds(10), CancellationToken.None))
                .Should().ThrowAsync<NativeSshException>()).Which;
            return error.Message;
        }

        private static async Task<string> AvisoDelLoginQueSeCierra(string login, string propio)
        {
            FabricaFalsa fabrica = new(Guion) { TextoLogin = login, IsSaleAlAbrir = true };
            await using SesionShell sesion = Crear(fabrica);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(propio));
            Peticion peticion = await EjecutarAsync(sesion, "hola");
            _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
            return peticion.Aviso!;
        }

        private static async Task<string> AvisoDelPath(string path, string? propio)
        {
            using LoggerPrueba logger = new();
            FabricaFalsa fabrica = new(Guion) { PathLogin = path };
            await using SesionShell sesion = Crear(fabrica, logger: logger);
            if (propio is not null)
                _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(propio));
            _ = await EjecutarAsync(sesion, "hola");
            return logger.Entradas.Single(e => e.Evento == 31).Mensaje;
        }

        // Ni el secreto ni un trozo suyo, tal cual o sin lo que quita la limpieza del texto del servidor, ni en 'texto' ni en su
        // línea de log, más veces que en el control.
        private static void SinNadaDe(string texto, string control, string secreto, string que)
        {
            string sinSeparadores = secreto.Replace("\u2028", string.Empty, StringComparison.Ordinal);
            foreach (string forma in new[] { secreto, sinSeparadores, EscapeControles.Escapar(secreto) }.Distinct())
            {
                TrozosSecreto.NingunoDeMasQueEnElControl(texto, control, forma, que);
                TrozosSecreto.NingunoDeMasQueEnElControl(EnElLog(texto), EnElLog(control), forma, $"{que} en el log");
            }
        }
    }
}
