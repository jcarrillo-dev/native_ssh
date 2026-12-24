using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Comun
{
    // La salida de los scripts de las herramientas por el shell se descarta al cerrar su sesión, por los secretos que pueda llevar
    // (GestorSesiones.SoltarSalidasInternas), y con carga el cierre puede adelantarse a la herramienta que iba a leerla. Entonces no se
    // sabe qué hizo ni qué anunció el script: la respuesta lo dice con esa causa, pide comprobarlo y da dónde pueden haber quedado la
    // copia de seguridad y el temporal. Antes la tomaba por una que pasó del máximo de bytes por petición («… y se descartó su
    // principio»), o decía que no constaba ninguna modificación o que la validación no dio su ruta. El gancho
    // TrasFinalizarHerramientaPrueba retiene a la herramienta, con su petición ya terminada, hasta que la salida está descartada.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync: xUnit 2 no llama a IAsyncDisposable en las clases de prueba.")]
    public sealed class SalidaDescartadaAlCerrarTests : IAsyncLifetime
    {
        private const string Destino = "ana@uno";
        private const string Ruta = "/srv/app/f.txt";
        private const string PorElCierre = "el cierre de la sesión (ssh_disconnect) descartó su salida antes de que se leyera";
        private const string PorLaPoda = "native_ssh descartó su salida antes de leerla (tenía demasiadas peticiones en curso)";
        private const string DondeQuedan = "Si el script deja un temporal o la copia de seguridad del original, estará en la carpeta del archivo ('.f.txt.tmp.*' o '.f.txt.orig.*'; con un enlace simbólico, la carpeta y el nombre de su destino) o en /tmp ('.ns_*').";
        private static readonly TimeSpan Limite = EsperasPrueba.LimiteShell;
        private readonly FabricaFalsa _fabrica;
        private OpcionesNativeSsh _opciones = new() { UsuarioPorDefecto = "ana", EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300) };
        private GestorSesiones _gestor = null!;
        private byte[] _archivo = "linea 1\nlinea 2\n"u8.ToArray();

        // Lo que hace el script de la escritura, con el id de sus anuncios, y el código de la validación de ssh_set_cwd.
        private Func<string, RespuestaFalsa> _escritura = id => new RespuestaFalsa(Anuncios(id, "candado tomado", "fase colocado"));
        private int _codigoValidacion;

        public SalidaDescartadaAlCerrarTests() =>
            _fabrica = new FabricaFalsa(comando =>
                comando.Contains("colgado", StringComparison.Ordinal) ? new RespuestaFalsa("empezando\n", 130, ComportamientoFalsoEnum.Colgado) :
                comando.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal) ? Lectura(comando) :
                comando.Contains("__NS_CWD_", StringComparison.Ordinal) ? Validacion(comando) :
                comando.Contains("marca=", StringComparison.Ordinal) ? _escritura(IdTras(comando, "marca=")) :
                new RespuestaFalsa("ok\n"), tamanoTrozo: 4096);

        public Task InitializeAsync()
        {
            _gestor = NuevoGestor();
            return Task.CompletedTask;
        }

        public async Task DisposeAsync() => await _gestor.DisposeAsync();

        private GestorSesiones NuevoGestor() =>
            new(_fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);

        private async Task ConOpcionesAsync(OpcionesNativeSsh opciones)
        {
            await _gestor.DisposeAsync();
            _opciones = opciones;
            _gestor = NuevoGestor();
        }

        private static string IdTras(string comando, string aguja)
        {
            int posicion = comando.IndexOf(aguja, StringComparison.Ordinal) + aguja.Length;
            return comando[posicion..(posicion + 32)];
        }

        private static string Anuncios(string id, params string[] anuncios) => string.Concat(anuncios.Select(a => $"__NS_W_{id}__ {a}\n"));

        private RespuestaFalsa Lectura(string comando)
        {
            string id = IdTras(comando, "INICIO ");
            return new RespuestaFalsa($"__NS_B64_INICIO_{id}__\n{Convert.ToBase64String(_archivo)}\n__NS_B64_FIN_{id}__ {_archivo.Length}\n");
        }

        private RespuestaFalsa Validacion(string comando) => _codigoValidacion == 0
            ? new RespuestaFalsa($"__NS_CWD_{IdTras(comando, "__NS_CWD_%s__ %s\\n' ")}__ {Convert.ToBase64String("/srv/app"u8)}\n")
            : new RespuestaFalsa("Error: la ruta no existe: /srv/app\n", _codigoValidacion);

        private async Task DesconectarAsync() => _ = await _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino(Destino)).ConfigureAwait(false);

        private static Task<ResultadoEscritura> EscribirAsync(HerramientasSsh h, string herramienta) => herramienta switch
        {
            "ssh_write_file" => h.EscribirArchivoAsync(Destino, Ruta, "linea nueva\n", overwrite: true),
            "anexado" => h.EscribirArchivoAsync(Destino, Ruta, "linea nueva\n", append: true),
            "ssh_replace_file_content" => h.ReemplazarContenidoArchivoAsync(Destino, Ruta, "linea 2", "linea dos"),
            _ => throw new ArgumentOutOfRangeException(nameof(herramienta), herramienta, null)
        };

        // La petición que escribe el archivo, no la lectura previa de un reemplazo.
        private static bool IsEscritura(Peticion peticion) => !peticion.Descripcion.Contains("(lectura)", StringComparison.Ordinal);

        private Peticion? PeticionEscritura() => _gestor.ListarPeticiones().SingleOrDefault(IsEscritura);

        // El cierre corta la escritura y, antes de que la herramienta lea su salida, la descarta. Con lo que el script llegó a
        // anunciar (dónde están la copia y el temporal) y sin nada (la salida vacía se tomaba por una que llegó entera). Con un secreto en
        // la sesión, la salida se lee de una vez y tapada, no por páginas (HerramientasSsh.ReconstruirTapada).
        [Theory]
        [InlineData("ssh_write_file", true, false)]
        [InlineData("ssh_write_file", false, false)]
        [InlineData("ssh_write_file", true, true)]
        [InlineData("ssh_write_file", false, true)]
        [InlineData("anexado", true, false)]
        [InlineData("ssh_replace_file_content", true, false)]
        [InlineData("ssh_replace_file_content", false, false)]
        public async Task EscrituraQueCortaElCierre_ConSuSalidaYaDescartada_DiceEsaCausaYDondeMirar(string herramienta, bool isConAnuncios, bool isConSecreto)
        {
            // Arrange
            _escritura = id => new RespuestaFalsa(isConAnuncios
                ? Anuncios(id, "candado tomado", $"tmp {Convert.ToBase64String("/srv/app/.f.txt.tmp.111111"u8)}", $"copia {Convert.ToBase64String("/srv/app/.f.txt.orig.222222"u8)}", "fase escribiendo")
                : string.Empty, 130, ComportamientoFalsoEnum.Colgado);
            TaskCompletionSource cerrada = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh h = new(_gestor, _opciones) { TrasFinalizarHerramientaPrueba = p => IsEscritura(p) ? cerrada.Task : Task.CompletedTask };
            Task<ResultadoEscritura> escritura = EscribirAsync(h, herramienta);
            await EsperasPrueba.EsperarHastaAsync(() => PeticionEscritura() is { IsInicioVisto: true } p && (p.Salida.Longitud > 0) == isConAnuncios, Limite);
            Peticion peticion = PeticionEscritura()!;
            if (isConSecreto)
                _ = _gestor.ListarSesiones().Single().Secretos.Registrar("un-secreto-cualquiera"u8);

            // Act
            await DesconectarAsync();
            cerrada.SetResult();
            Exception? error = await Record.ExceptionAsync(() => escritura.WaitAsync(Limite));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(
                $"La escritura en '{Ruta}' no terminó (estado: Cancelado; petición {peticion.IdTexto}). No se sabe si '{Ruta}' se modificó: no se pudo leer lo que anunció el script, porque {PorElCierre}. Compruébalo con ssh_stat o ssh_read_file antes de repetirla. El script puede seguir un momento en el servidor (si sobrescribía en el sitio, restaura el original). {DondeQuedan} La sesión se cerró durante la ejecución.");
        }

        // El script terminó y el cierre descarta su salida antes de que la herramienta la lea: el código no basta para saber cómo
        // quedó el archivo, tampoco un 0. Con un código que no es de los que solo da el lanzador o el script antes de tocar nada.
        [Theory]
        [InlineData("ssh_write_file", 0, "")]
        [InlineData("ssh_write_file", 1, "")]
        [InlineData("ssh_write_file", 143, " (la señal 15)")]
        [InlineData("anexado", 0, "")]
        [InlineData("ssh_replace_file_content", 0, "")]
        public async Task EscrituraTerminada_ConSuSalidaYaDescartada_DiceEsaCausaYNoComoQuedoElArchivo(string herramienta, int codigo, string senal)
        {
            // Arrange
            _escritura = id => new RespuestaFalsa(Anuncios(id, "candado tomado", "fase colocado"), codigo);
            string? idPeticion = null;
            HerramientasSsh h = new(_gestor, _opciones)
            {
                TrasFinalizarHerramientaPrueba = p =>
                {
                    if (!IsEscritura(p))
                        return Task.CompletedTask;
                    idPeticion = p.IdTexto;
                    return DesconectarAsync();
                }
            };

            // Act
            Exception? error = await Record.ExceptionAsync(() => EscribirAsync(h, herramienta).WaitAsync(Limite));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(
                $"La escritura en '{Ruta}' terminó con el código {codigo}{senal} (petición {idPeticion}). No se sabe si '{Ruta}' se modificó: no se pudo leer lo que anunció el script, porque {PorElCierre}. Compruébalo con ssh_stat o ssh_read_file antes de repetirla. {DondeQuedan}");
        }

        // Los códigos que solo da el lanzador (79: no le llegó entero el envío) o el script antes de tocar el archivo (90: el
        // contenido no llegó íntegro) dicen por sí solos lo que pasó: descartar la salida no se lo quita a la respuesta.
        [Theory]
        [InlineData(79)]
        [InlineData(90)]
        public async Task EscrituraConUnCodigoQueLoDiceTodo_ConSuSalidaYaDescartada_SigueDandoEsaCausa(int codigo)
        {
            // Arrange
            _escritura = _ => new RespuestaFalsa("algo\n", codigo);
            HerramientasSsh h = new(_gestor, _opciones) { TrasFinalizarHerramientaPrueba = _ => DesconectarAsync() };

            // Act
            Exception? error = await Record.ExceptionAsync(() => EscribirAsync(h, "ssh_write_file").WaitAsync(Limite));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(codigo == 79
                ? HerramientasSsh.MensajeEnvioHerramientaIncompleto(Ruta, isAnexar: false)
                : HerramientasSsh.MensajeContenidoNoIntegro(Ruta, 12, isAnexar: false));
        }

        // La lectura previa de un reemplazo: no se escribió nada y no se envía la escritura.
        [Fact]
        public async Task LecturaPreviaDeUnReemplazo_ConSuSalidaYaDescartada_DiceEsaCausaYQueNoSeEscribioNada()
        {
            // Arrange
            HerramientasSsh h = new(_gestor, _opciones) { TrasFinalizarHerramientaPrueba = _ => DesconectarAsync() };

            // Act
            Exception? error = await Record.ExceptionAsync(() => EscribirAsync(h, "ssh_replace_file_content").WaitAsync(Limite));

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(
                $"No se ha escrito nada en '{Ruta}': no se pudo leer lo que dio la lectura previa, porque {PorElCierre}. Repite la llamada con la ruta '{Ruta}'.");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("marca=", StringComparison.Ordinal), "la escritura no se envía");
        }

        // La validación de ssh_set_cwd: también con el código de un rechazo, cuyo motivo se perdía sin decirlo.
        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        public async Task ValidacionDeSetCwd_ConSuSalidaYaDescartada_DiceEsaCausaYQueNoSeFijo(int codigo)
        {
            // Arrange
            _codigoValidacion = codigo;
            HerramientasSsh h = new(_gestor, _opciones) { TrasFinalizarHerramientaPrueba = _ => DesconectarAsync() };

            // Act
            Exception? error = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(Destino, "/srv/app").WaitAsync(Limite));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(
                $"No se ha fijado el directorio de trabajo: la validación terminó con el código {codigo}, pero {PorElCierre}. La sesión con ana@uno:22 se cerró mientras tanto (ssh_disconnect) y con ella se olvidó el directorio de trabajo: la próxima herramienta abrirá una conexión nueva en $HOME (~).");
        }

        // El registro también descarta la salida de una petición terminada, con la sesión abierta, si hay en curso más de las que
        // conserva (RegistroPeticiones.Podar): la causa es otra, y no se culpa a un ssh_disconnect que no hubo.
        [Theory]
        [InlineData("ssh_write_file")]
        [InlineData("ssh_replace_file_content")]
        [InlineData("ssh_set_cwd")]
        public async Task ConLaSesionAbierta_SiElRegistroDescartaLaSalida_NoCulpaAlCierre(string herramienta)
        {
            // Arrange: una sola conservada, y un comando de otro destino en curso que ocupa su sitio.
            await ConOpcionesAsync(_opciones with { MaxPeticionesRetenidas = 1 });
            string? idPeticion = null;
            HerramientasSsh h = new(_gestor, _opciones)
            {
                TrasFinalizarHerramientaPrueba = p =>
                {
                    idPeticion = p.IdTexto;
                    return EsperasPrueba.EsperarHastaAsync(() => !_gestor.ListarPeticiones().Contains(p), Limite);
                }
            };
            _ = await h.EjecutarAsync("ana@dos", "colgado", esperarSegundos: 0);

            // Act
            Exception? error = await Record.ExceptionAsync(() => (herramienta == "ssh_set_cwd" ? (Task)h.FijarDirectorioAsync(Destino, "/srv/app") : EscribirAsync(h, herramienta)).WaitAsync(Limite));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(herramienta switch
            {
                "ssh_write_file" => $"La escritura en '{Ruta}' terminó con el código 0 (petición {idPeticion}). No se sabe si '{Ruta}' se modificó: no se pudo leer lo que anunció el script, porque {PorLaPoda}. Compruébalo con ssh_stat o ssh_read_file antes de repetirla. {DondeQuedan}",
                "ssh_set_cwd" => $"No se ha fijado el directorio de trabajo: la validación terminó con el código 0, pero {PorLaPoda}. El directorio de trabajo sigue siendo $HOME (~).",
                _ => $"No se ha escrito nada en '{Ruta}': no se pudo leer lo que dio la lectura previa, porque {PorLaPoda}. Repite la llamada con la ruta '{Ruta}'."
            });
        }

        // Descartada mientras se lee por páginas, no da lo ya leído: sin lo demás no dice cómo acabó el script (un «colocado» de
        // delante daría por hecha una escritura que después se restauró). Cada página pregunta por el secreto más largo de la sesión
        // antes de leer (como en TapadoTrasLiberarTests): a mitad de las páginas, la salida se descarta ahí.
        [Fact]
        public async Task SalidaDescartadaAMitadDeLeerla_NoDaLoYaLeido()
        {
            // Arrange
            await ConOpcionesAsync(_opciones with { MaxBytesPorRespuesta = 64 });
            HerramientasSsh h = new(_gestor, _opciones);
            SecretosSesion secretos = new();
            try
            {
                _ = secretos.Registrar("un-secreto-cualquiera"u8);
                Peticion peticion = new(_gestor.ParsearDestino(Destino), "x", TimeSpan.FromSeconds(10), 1024 * 1024, TimeProvider.System);
                peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
                string entera = string.Concat(Enumerable.Range(0, 1000).Select(i => $"linea {i}\n"));
                peticion.Salida.Escribir(Encoding.ASCII.GetBytes(entera));
                int consultas = 0;
                secretos.ConsultaPrueba = consulta => consultas += consulta == "maxbytes" ? 1 : 0;
                string antes = h.ReconstruirSalida(peticion, out SalidaLeidaEnum leidaAntes);
                int mitad = consultas / 2;
                consultas = 0;
                secretos.ConsultaPrueba = consulta =>
                {
                    if (consulta == "maxbytes" && ++consultas == mitad)
                        peticion.Salida.Liberar();
                };

                // Act
                string texto = h.ReconstruirSalida(peticion, out SalidaLeidaEnum leida);

                // Assert
                using AssertionScope condiciones = new();
                _ = (antes == entera && leidaAntes == SalidaLeidaEnum.Entera).Should().BeTrue("precondición: sin descartarla se lee entera");
                _ = mitad.Should().BeGreaterThan(10, "precondición: se descarta con páginas ya leídas");
                _ = leida.Should().Be(SalidaLeidaEnum.Descartada);
                _ = texto.Should().BeEmpty();
            }
            finally
            {
                secretos.ConsultaPrueba = null;
                secretos.Liberar();
            }
        }

        // La salida que pasa de verdad del máximo por petición, con la sesión abierta, sigue diciendo lo de siempre.
        [Fact]
        public async Task EscrituraCuyaSalidaPasaDelMaximo_SigueDiciendoQueSeDescartoSuPrincipio()
        {
            // Arrange
            await ConOpcionesAsync(_opciones with { MaxBytesSalidaPorPeticion = 64 * 1024 });
            _escritura = id => new RespuestaFalsa(Anuncios(id, "candado tomado", "fase colocando") + new string('x', 300 * 1024) + "\n", 1);
            string? idPeticion = null;
            HerramientasSsh h = new(_gestor, _opciones)
            {
                TrasFinalizarHerramientaPrueba = p =>
                {
                    idPeticion = p.IdTexto;
                    return Task.CompletedTask;
                }
            };

            // Act
            Exception? error = await Record.ExceptionAsync(() => EscribirAsync(h, "ssh_write_file").WaitAsync(Limite));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(
                $"La escritura en '{Ruta}' terminó con el código 1 sin que el script confirmara cómo terminó (petición {idPeticion}). No se sabe si '{Ruta}' se modificó. Compruébalo con ssh_stat o ssh_read_file antes de repetirla. La salida del script superó el máximo de bytes por petición y se descartó su principio: puede faltar parte de lo que anunció. Salida del script (sus últimos 2000 caracteres): …{new string('x', 2000)}");
        }

        [Fact]
        public async Task LecturaPreviaCuyaSalidaPasaDelMaximo_SigueDiciendoQueSeDescartoSuPrincipio()
        {
            // Arrange
            await ConOpcionesAsync(_opciones with { MaxBytesSalidaPorPeticion = 64 * 1024 });
            _archivo = Encoding.ASCII.GetBytes(new string('x', 200 * 1024));
            HerramientasSsh h = new(_gestor, _opciones);

            // Act
            Exception? error = await Record.ExceptionAsync(() => EscribirAsync(h, "ssh_replace_file_content").WaitAsync(Limite));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Be(
                $"La salida superó el máximo de 65536 bytes por petición y se descartó su principio. No se ha escrito nada en '{Ruta}'.");
        }
    }
}
